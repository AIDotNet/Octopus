using Avalonia.Headless.XUnit;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Runtime.Services;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Services;

public sealed class SleepPreventionServiceTests
{
    [AvaloniaFact]
    public void Off_mode_never_inhibits_even_while_agent_is_working()
    {
        var inhibitor = new FakeSleepInhibitor();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var activity = AppHost.Get<IItemActivityService>();

        var project = projects.AddProject("/tmp/sleep-off-project");
        var item = new ProjectItem { Id = "sleep-off-agent", Kind = ProjectItemKind.Agent, Title = "Claude", AgentId = "claude" };
        projects.AddItem(project, item);

        using var service = new SleepPreventionService(inhibitor, settings, activity, projects);
        service.Start();

        Assert.Equal(PreventSleepModes.Off, settings.Current.Power.EffectivePreventSleep());
        Assert.False(inhibitor.IsActive);

        activity.ReportStatus(item.Id, ItemActivity.Working);
        Assert.False(inhibitor.IsActive);
    }

    [AvaloniaFact]
    public void On_mode_inhibits_immediately_and_releases_on_off_or_dispose()
    {
        var inhibitor = new FakeSleepInhibitor();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var activity = AppHost.Get<IItemActivityService>();

        using var service = new SleepPreventionService(inhibitor, settings, activity, projects);
        service.Start();

        settings.Update(s => s.Power.PreventSleep = PreventSleepModes.On);
        Assert.True(inhibitor.IsActive);
        Assert.True(service.IsInhibiting);

        settings.Update(s => s.Power.PreventSleep = PreventSleepModes.Off);
        Assert.False(inhibitor.IsActive);

        settings.Update(s => s.Power.PreventSleep = PreventSleepModes.On);
        Assert.True(inhibitor.IsActive);

        service.Dispose();
        Assert.False(inhibitor.IsActive);
    }

    [AvaloniaFact]
    public void Agent_mode_tracks_local_agent_working_subagents_and_bot_activity_and_ignores_remote_hosts()
    {
        var inhibitor = new FakeSleepInhibitor();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var activity = AppHost.Get<IItemActivityService>();
        var subagents = AppHost.Get<ISubagentService>();
        var bots = AppHost.Get<IBotService>();

        var localProject = projects.AddProject("/tmp/sleep-local-project");
        var localAgent = new ProjectItem { Id = "sleep-local-agent", Kind = ProjectItemKind.Agent, Title = "Claude", AgentId = "claude" };
        projects.AddItem(localProject, localAgent);
        var remoteProject = projects.AddRemoteProject("remote-host-1", "remote-proj-1", "/srv/remote-project", "Remote");
        var remoteAgent = new ProjectItem { Id = "sleep-remote-agent", Kind = ProjectItemKind.Agent, Title = "Remote Claude", AgentId = "claude" };
        projects.AddItem(remoteProject, remoteAgent);

        settings.Update(s => s.Power.PreventSleep = PreventSleepModes.Agent);

        using var service = new SleepPreventionService(inhibitor, settings, activity, projects, subagents, () => bots);
        service.Start();

        // Idle at startup -> no sleep lock.
        Assert.False(inhibitor.IsActive);

        // Remote Octopus host working does NOT prevent this local computer from sleeping.
        activity.ReportRemote(remoteAgent.Id, ItemActivity.Working);
        Assert.False(inhibitor.IsActive);

        // Local agent starts working -> sleep inhibited.
        activity.ReportStatus(localAgent.Id, ItemActivity.Working);
        Assert.True(inhibitor.IsActive);

        // Waiting for user input releases sleep lock.
        activity.ReportStatus(localAgent.Id, ItemActivity.Waiting);
        Assert.False(inhibitor.IsActive);

        // Running subagent keeps sleep inhibited even while parent tab is idle.
        activity.ReportStatus(localAgent.Id, ItemActivity.Idle);
        subagents.ReportExternal(
            localAgent.Id,
            [SubagentRun.CreateExternal("sub-1", "research", "Explore", SubagentState.Running, DateTimeOffset.UtcNow, null, 1, null, true)]);
        Assert.True(inhibitor.IsActive);

        subagents.ReportExternal(
            localAgent.Id,
            [SubagentRun.CreateExternal("sub-1", "research", "Explore", SubagentState.Done, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, true)]);
        Assert.False(inhibitor.IsActive);

        // Removing a working item releases the lock cleanly.
        activity.ReportStatus(localAgent.Id, ItemActivity.Working);
        Assert.True(inhibitor.IsActive);
        projects.RemoveItem(localAgent.Id);
        Assert.False(inhibitor.IsActive);

        // Remote bot working on another host does NOT prevent this local computer from sleeping.
        var remoteBot = bots.CreateBot(new NewBotRequest("Remote Helper", "claude", "#0EA5E9", null, null, HostDeviceKey: "remote:host-1"));
        var remoteBotChat = bots.CreateChat(remoteBot.Id, "claude", "Remote task")!;
        activity.ReportStatus(remoteBotChat.Id, ItemActivity.Working);
        Assert.False(inhibitor.IsActive);

        // Active local bot chat also inhibits sleep.
        var bot = bots.CreateBot(new NewBotRequest("Helper", "claude", "#6366F1", null, null));
        var chat = bots.CreateChat(bot.Id, "claude", "Long task")!;
        activity.ReportStatus(chat.Id, ItemActivity.Working);
        Assert.True(inhibitor.IsActive);

        activity.ReportStatus(chat.Id, ItemActivity.Idle);
        Assert.False(inhibitor.IsActive);
    }
}
