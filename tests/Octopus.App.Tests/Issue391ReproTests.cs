using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.App.Services;
using Octopus.App.Activity;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Reproduction tests for #391: closing a bot chat must keep it closed.</summary>
public sealed class Issue391ReproTests
{
    [AvaloniaFact, FreshApp]
    public async Task Sidebar_close_of_idle_home_chat_stays_closed()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var confirmation = new CloseConfirmation(tabs, new FakeDialogService { Answer = true });

        var bot = bots.CreateBot(new NewBotRequest("ReproA", "opencode", "#2f9e63", "blank", null));
        var chatId = bot.HomeChatId!;

        using var dock = new BotDockController(bot, bots, tabs, confirmation, new Border());
        var window = new Window { Width = 800, Height = 600, Content = dock.Layout };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(dock.Layout.Workspace.FindPane(chatId));

            bots.CloseChat(bot.Id, chatId);
            for (var i = 0; i < 20; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
            }
            Dispatcher.UIThread.RunJobs();

            var persisted = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chatId);
            Assert.False(persisted.IsOpen);
            Assert.Equal(BotChatStatus.Closed, persisted.Status);
            Assert.Null(dock.Layout.Workspace.FindPane(chatId));
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await tabs.ReleaseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Tab_close_of_idle_home_chat_stays_closed()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var confirmation = new CloseConfirmation(tabs, new FakeDialogService { Answer = true });

        var bot = bots.CreateBot(new NewBotRequest("ReproB", "opencode", "#2f9e63", "blank", null));
        var chatId = bot.HomeChatId!;

        using var dock = new BotDockController(bot, bots, tabs, confirmation, new Border());
        var window = new Window { Width = 800, Height = 600, Content = dock.Layout };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var pane = dock.Layout.Workspace.FindPane(chatId);
            Assert.NotNull(pane);

            _ = dock.Layout.Close(pane!);
            for (var i = 0; i < 20; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
            }
            Dispatcher.UIThread.RunJobs();

            var persisted = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chatId);
            Assert.False(persisted.IsOpen);
            Assert.Null(dock.Layout.Workspace.FindPane(chatId));
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await tabs.ReleaseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Close_active_chat_in_full_workspace_stays_closed()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bots = AppHost.Get<IBotService>();
        var projects = AppHost.Get<IProjectService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var confirmation = new CloseConfirmation(tabs, new FakeDialogService { Answer = true });
        var workspace = new WorkspaceViewModel(
            projects,
            tabs,
            AppHost.Get<IItemOpener>(),
            confirmation,
            AppHost.Get<EmptyStateViewModel>(),
            AppHost.Get<IItemActivityService>(),
            bots);

        var bot = bots.CreateBot(new NewBotRequest("ReproFull", "opencode", "#2f9e63", "blank", null));
        var chatId = bot.HomeChatId!;
        bots.SelectBot(bot.Id);
        Dispatcher.UIThread.RunJobs();

        var window = new Window { Width = 800, Height = 600 };
        try
        {
            window.Content = new global::Octopus.App.Workspace.WorkspaceView { DataContext = workspace };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(300);
            Dispatcher.UIThread.RunJobs();

            bots.CloseChat(bot.Id, chatId);
            for (var i = 0; i < 30; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
            }
            Dispatcher.UIThread.RunJobs();

            var persisted = bots.Bots.Single(b => b.Id == bot.Id).Chats.Single(c => c.Id == chatId);
            Assert.False(persisted.IsOpen);
            Assert.Equal(BotChatStatus.Closed, persisted.Status);
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await workspace.CloseAllAsync();
            await tabs.ReleaseAllAsync();
        }
    }
}
