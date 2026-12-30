using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class BotSchedulePanelTests
{
    [Fact]
    public void Home_has_one_switch_per_built_in_task_and_changes_survive_settings_sync()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        shell.Runtime.ThemeService.SetTheme("dark");
        var bot = bridge.CreateBot(new NewBotRequest("Pilot", "claude", "#905afa", "product", "", Surface: "gui",
            LookAroundEnabled: false, TidyUpMemoryEnabled: false));
        AwAppHost.Get<BotScheduler>().Start();
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        if (!shell.Runtime.LayoutState.ShowSecondarySidebar) shell.Click(shell.Need(null, "data-action", "bot-top-avatar"));

        Workbench.Capture(shell.Need("bot-right-panel"), "bot-schedules");
        var home = shell.Need("bot-right-home");
        Assert.Equal(2, shell.FindAll("bot-schedule-row").Count);
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.BotHomeAutomationsHeading), home.TextContent, StringComparison.Ordinal);
        Assert.Equal(2, shell.FindAll("arc-switch").Count(e => Workbench.HasAncestorAttribute(e, "data-slot", "bot-right-home")));
        Assert.Equal(2, shell.FindAll(null, "data-action", "schedule-run-now").Count);
        Assert.Equal(2, shell.FindAll(null, "data-action", "schedule-logs").Count);

        Element Toggle(string kind) => Assert.Single(shell.FindAll("arc-switch"), e => Workbench.HasAncestorAttribute(e, "data-schedule-id", kind));
        shell.Click(Toggle(BotScheduleKinds.LookAround));
        shell.Click(Toggle(BotScheduleKinds.MemoryMaintenance));
        shell.Click(Toggle(BotScheduleKinds.LookAround));
        bridge.UpdateBotSettings(bot.Id, b => b.LookAroundIntervalHours = 8);
        shell.Pump();

        var updated = Assert.Single(bridge.Bots);
        Assert.False(updated.LookAroundEnabled);
        Assert.True(updated.TidyUpMemoryEnabled);
        Assert.Null(Assert.Single(updated.Schedules, s => s.Kind == BotScheduleKinds.LookAround).NextRunAt);
        Assert.NotNull(Assert.Single(updated.Schedules, s => s.Kind == BotScheduleKinds.MemoryMaintenance).NextRunAt);
        Assert.Equal("checked", Toggle(BotScheduleKinds.MemoryMaintenance).GetAttribute("data-state"));
        shell.Click(shell.Need(null, "data-action", "schedule-logs"));
        Assert.Single(shell.FindAll("bot-schedule-runs-log"));
    }

    [Fact]
    public void Missing_built_in_is_shown_once_and_a_custom_task_with_the_same_title_keeps_its_actions()
    {
        using var session = AwTestApp.Fresh();
        var custom = new BotSchedule { Title = AppLangResources.Get(AppLangResourceKind.BotSettingsMemoryMaintenance), Cron = "0 8 * * *" };
        var patrol = new BotSchedule { Id = "patrol", Kind = BotScheduleKinds.LookAround, Cron = "0 */4 * * *" };
        var bot = new BotDefinition { Name = "Pilot", Schedules = [custom, patrol] };
        using var mounted = session.MountNode(new AwBotRightPanelView { Bot = bot }, new Size(300, 800));
        session.PumpFrames(3);

        var tasks = mounted.FindByAttribute("data-slot", "bot-schedules-section");
        Assert.NotNull(tasks);
        var rows = TestElements.Find(tasks, "data-slot", "bot-quick-info");
        Assert.NotNull(rows);
        Assert.Null(TestElements.Find(rows, "data-schedule-id", BotScheduleKinds.LookAround));
        var memory = TestElements.Find(rows, "data-schedule-id", BotScheduleKinds.MemoryMaintenance);
        Assert.NotNull(memory);
        Assert.Null(TestElements.Find(memory, "data-action", "schedule-run-now"));
        var toggle = TestElements.Find(memory, "data-slot", "arc-switch");
        Assert.NotNull(toggle);
        mounted.Click(toggle);
        Assert.False(bot.TidyUpMemoryEnabled);
        Assert.True(custom.Enabled);
        Assert.Equal([custom, patrol], bot.Schedules);

        var customRow = mounted.FindByAttribute("data-schedule-id", custom.Id);
        Assert.NotNull(customRow);
        Assert.NotNull(TestElements.Find(customRow, "data-action", "schedule-edit"));
        Assert.NotNull(TestElements.Find(customRow, "data-action", "schedule-delete"));
        var patrolRow = mounted.FindByAttribute("data-schedule-id", patrol.Id);
        Assert.NotNull(patrolRow);
        var run = TestElements.Find(patrolRow, "data-action", "schedule-run-now");
        Assert.NotNull(run);
        mounted.Click(run);
        Assert.Single(patrol.RecentRuns);
        Assert.Empty(custom.RecentRuns);
        Assert.NotNull(mounted.FindByAttribute("data-slot", "bot-schedule-runs-log"));
    }

    [Fact]
    public async Task Share_and_import_count_only_enabled_automations_in_the_bundle()
    {
        using var host = await LiveRuntimeTestHost.StartAsync(TestContext.Current.CancellationToken);
        var bridge = host.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var bot = bridge.CreateBot(new NewBotRequest("Pilot", "claude", "#905afa", "blank", "", LookAroundEnabled: false));
        AwAppHost.Get<BotScheduler>().Start();
        bridge.CreateSchedule(bot.Id, "Review open items", "0 9 * * *", runAt: null);
        var exported = bridge.ExportShareBundle(bot.Id);
        Assert.NotNull(exported);
        Assert.Equal(1, exported.ScheduleCount);
        var imported = bridge.PreviewImport(exported.ShareUri).Bundle;
        Assert.NotNull(imported);
        Assert.Equal(exported.ScheduleCount, imported.ScheduleCount);
    }
}
