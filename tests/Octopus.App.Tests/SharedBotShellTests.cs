using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SharedBotShellTests
{
    [AvaloniaFact]
    public void Remote_bot_mode_hides_local_workspace_and_preserves_local_settings()
    {
        var bots = AppHost.Get<IBotService>();
        var local = bots.CreateBot(new NewBotRequest("Local bot", "claude", "#3b82d6", "blank", "Local instructions"));
        var shell = AppHost.Get<ShellViewModel>();
        var projects = AppHost.Get<IProjectService>();
        var workspace = AppHost.Get<WorkspaceViewModel>();
        shell.IsRightPanelOpen = true;
        var localChatCount = local.Chats.Count;

        projects.SetActiveDevice(DeviceKeys.Remote("unpaired-test-host"));
        bots.SetBotMode(true);
        Dispatcher.UIThread.RunJobs();
        // Device selection no longer hides local Bots: only choosing an actual shared Bot changes the workspace.
        Assert.False(shell.IsSharedBotMode);
        AppHost.Get<SharedBotsViewModel>().SelectedBot = new SharedBotRowViewModel("unpaired-test-host", new BotMessage { Id = "remote-bot", Name = "Host bot" });
        Dispatcher.UIThread.RunJobs();

        Assert.True(shell.IsSharedBotMode);
        Assert.True(workspace.IsSharedBotMode);
        Assert.False(shell.ShowLocalBotPanel);
        Assert.True(shell.ShowSingleBotRightPanel);
        Assert.Equal("Host bot", shell.BotRightPanel!.BotName);
        Assert.True(shell.IsRightPanelOpen);
        shell.Execute(AppCommand.ToggleRightPanel);
        Assert.False(shell.IsRightPanelOpen);
        AppHost.Get<SharedBotsViewModel>().ShowSettingsCommand.Execute(null);
        Assert.True(shell.IsRightPanelOpen);
        Assert.False(workspace.ShowDockLayout);
        Assert.False(workspace.ShowNoBotEmpty);
        Assert.Null(workspace.CurrentLayout);

        // The shared workspace's shortcuts must not create a conversation on the controller.
        shell.Execute(AppCommand.NewTerminal);
        shell.Execute(AppCommand.NewDefaultAgent);
        Assert.Equal(localChatCount, local.Chats.Count);
        Assert.Single(bots.Bots);
        Assert.Same(local, bots.CurrentBot);

        // Even clicking the already-current local Bot must return from the shared workspace.
        AppHost.Get<BotPanelViewModel>().BotNodes.Single().ToggleCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(shell.IsSharedBotMode);
        Assert.False(workspace.IsSharedBotMode);
        Assert.True(shell.ShowLocalBotPanel);
        Assert.True(shell.IsRightPanelOpen);
        Assert.True(workspace.ShowDockLayout);
        Assert.Empty(AppHost.Get<SharedBotsViewModel>().Bots);
    }

    [AvaloniaFact]
    public void Leaving_bot_mode_does_not_hide_the_remote_project_workspace()
    {
        var shell = AppHost.Get<ShellViewModel>();
        var bots = AppHost.Get<IBotService>();
        var projects = AppHost.Get<IProjectService>();
        projects.SetActiveDevice(DeviceKeys.Remote("unpaired-test-host"));
        bots.SetBotMode(true);
        AppHost.Get<SharedBotsViewModel>().SelectedBot = new SharedBotRowViewModel("unpaired-test-host", new BotMessage { Id = "remote-bot", Name = "Host bot" });
        Dispatcher.UIThread.RunJobs();
        Assert.True(shell.IsSharedBotMode);

        bots.SetBotMode(false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(shell.IsSharedBotMode);
        Assert.False(shell.Workspace.IsSharedBotMode);
        Assert.True(shell.Workspace.ShowNoProjectEmpty);
    }

    [AvaloniaFact]
    public void Deleting_remote_bot_chat_while_not_operable_closes_pane_and_keeps_other_chats_and_bots_renderable()
    {
        AppHost.Get<IBotService>().SetBotMode(true);
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var peer = DeviceIdentity.Create();
        runtime.Hosts.Add(peer.PublicKey, new DeviceDescription("Cloud Host", DeviceKind.Desktop), []);
        var hostId = peer.Id;
        var shared = AppHost.Get<SharedBotsViewModel>();
        Dispatcher.UIThread.RunJobs();

        var bot1Before = new BotMessage
        {
            Id = "bot-1",
            Name = "Bot One",
            HomeChatId = "chat-home",
            Chats =
            [
                new BotChatMessage { Id = "chat-home", Kind = "home", Title = "Home", IsOpen = true, Surface = ItemSurfaces.Gui },
                new BotChatMessage { Id = "chat-extra", Kind = "chat", Title = "Disposable", IsOpen = true, Surface = ItemSurfaces.Gui },
            ],
        };
        var bot2 = new BotMessage
        {
            Id = "bot-2",
            Name = "Bot Two",
            HomeChatId = "bot2-home",
            Chats =
            [
                new BotChatMessage { Id = "bot2-home", Kind = "home", Title = "Bot Two Home", IsOpen = true, Surface = ItemSurfaces.Gui },
            ],
        };

        shared.ApplyHostSnapshot(hostId, [bot1Before, bot2]);
        shared.SelectedBot = shared.Bots.Single(b => b.Id == "bot-1");
        shared.SelectedChat = shared.Chats.Single(c => c.Id == "chat-extra");
        // Simulate disconnected/busy state where CanOperate == false (exact condition during DeleteChatAsync).
        Assert.False(shared.CanOperate);

        var view = new SharedBotWorkspaceView { DataContext = shared };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            var layout = view.GetVisualDescendants().OfType<DockLayout>().Single();
            Assert.NotNull(layout.Workspace.FindPane("chat:chat-extra"));
            Assert.NotNull(layout.Workspace.FindPane("chat:chat-home"));
            Assert.IsType<RemoteBotConversationView>(layout.Workspace.FindPane("chat:chat-extra")!.Content);

            // Host snapshot removes the deleted chat while CanOperate is still false.
            var bot1After = new BotMessage
            {
                Id = "bot-1",
                Name = "Bot One",
                HomeChatId = "chat-home",
                Chats = [new BotChatMessage { Id = "chat-home", Kind = "home", Title = "Home", IsOpen = true, Surface = ItemSurfaces.Gui }],
            };
            shared.ApplyHostSnapshot(hostId, [bot1After, bot2]);
            Frames.Pump();

            // Deleted pane must be gone (not orphaned with CanClose = false) and remaining chat must mount the conversation view.
            Assert.Null(layout.Workspace.FindPane("chat:chat-extra"));
            var homePane = layout.Workspace.FindPane("chat:chat-home");
            Assert.NotNull(homePane);
            Assert.IsType<RemoteBotConversationView>(homePane!.Content);

            // Switching to another Bot must also mount the shared conversation view without duplicate-parent errors.
            shared.SelectedBot = shared.Bots.Single(b => b.Id == "bot-2");
            shared.SelectedChat = shared.Chats.Single(c => c.Id == "bot2-home");
            Frames.Pump();

            var bot2Layout = view.GetVisualDescendants().OfType<DockLayout>().Single();
            var bot2HomePane = bot2Layout.Workspace.FindPane("chat:bot2-home");
            Assert.NotNull(bot2HomePane);
            Assert.IsType<RemoteBotConversationView>(bot2HomePane!.Content);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Periodic_host_snapshot_refresh_does_not_steal_focus_from_remote_bot_composer()
    {
        AppHost.Get<IBotService>().SetBotMode(true);
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var peer = DeviceIdentity.Create();
        runtime.Hosts.Add(peer.PublicKey, new DeviceDescription("Cloud Host", DeviceKind.Desktop), []);
        var hostId = peer.Id;
        var shared = AppHost.Get<SharedBotsViewModel>();
        Dispatcher.UIThread.RunJobs();

        BotMessage Snapshot() => new()
        {
            Id = "bot-focus",
            Name = "Focus Bot",
            HomeChatId = "chat-home",
            Chats = [new BotChatMessage { Id = "chat-home", Kind = "home", Title = "Home", IsOpen = true, Surface = ItemSurfaces.Gui }],
        };

        shared.ApplyHostSnapshot(hostId, [Snapshot()]);
        shared.SelectedBot = shared.Bots.Single(b => b.Id == "bot-focus");
        shared.SelectedChat = shared.Chats.Single(c => c.Id == "chat-home");

        var view = new SharedBotWorkspaceView { DataContext = shared };
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            var composer = view.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "ComposerInput");
            composer.IsEnabled = true;
            Assert.True(composer.Focus());
            Frames.Pump();
            Assert.True(composer.IsFocused);

            // Simulate periodic host workspace/changed refresh returning the same active bot and chat.
            shared.ApplyHostSnapshot(hostId, [Snapshot()]);
            Frames.Pump();

            Assert.True(composer.IsFocused);
        }
        finally
        {
            window.Close();
        }
    }
}
