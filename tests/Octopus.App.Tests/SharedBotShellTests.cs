using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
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
}
