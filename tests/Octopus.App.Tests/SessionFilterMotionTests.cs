using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class SessionFilterMotionTests
{
    [Theory]
    [InlineData("zh-CN", 268)]
    [InlineData("zh-CN", 200)]
    [InlineData("en-US", 268)]
    [InlineData("en-US", 320)]
    public void Selection_glides_between_measured_buttons_in_both_directions(string language, int width)
    {
        var original = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage(language);
            var capture = width == 268 && language == "zh-CN" && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OCTOPUS_INSET_SHOT"));
            VerifySelectionGlide(width, capture);
        }
        finally
        {
            AppLangResources.SetLanguage(original);
        }
    }

    private static void VerifySelectionGlide(int width, bool capture)
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = new AwSidebarState();
        state.SetProjects([new("project", "Octopus", session.Paths.Root)]);
        state.SetProjectOpen("project", false);
        state.SetProjectSessions("project", Enumerable.Range(1, 8).Select(i =>
            new AwSessionRowItem($"s{i}", "project", $"Session {i}", ProjectItemKind.Agent, Activity: AwSessionActivity.Idle)));
        using var view = session.MountNode(new AwInsetSidebarView
        {
            State = state,
            SplitPanelWidth = width == 320 ? null : width,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        }, new Size(width, 460));
        session.PumpFrames(5);
        var bar = Need(view, "data-slot", "inset-status-filter");
        var indicator = Need(view, "data-slot", "status-filter-indicator");
        Assert.Equal(Pill(view, SessionStatusFilter.All).GetBoundingClientRect(), indicator.GetBoundingClientRect());
        var frame = 0;
        if (capture) Workbench.Capture(bar, $"filter-motion-{frame:D3}");

        foreach (var next in new[] { SessionStatusFilter.Working, SessionStatusFilter.Completed, SessionStatusFilter.All })
        {
            var start = indicator.GetBoundingClientRect();
            var before = Pill(view, next).GetBoundingClientRect();
            state.SetStatusFilter(next);
            session.PumpFrames(2);
            var target = Pill(view, next);
            var finish = target.GetBoundingClientRect();
            Assert.Equal(before, finish);
            Assert.Equal("true", target.GetAttribute("aria-pressed"));
            Assert.True(clock.PendingCount > 0);
            Assert.Equal(start, indicator.GetBoundingClientRect());

            for (var step = 1; step <= (capture ? 18 : 2); step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1000d / 30));
                session.PumpFrames(2);
                if (capture) Workbench.Capture(bar, $"filter-motion-{++frame:D3}");
                if (step != 2) continue;
                var mid = indicator.GetBoundingClientRect();
                Assert.InRange(mid.Left, Math.Min(start.Left, finish.Left) + 1, Math.Max(start.Left, finish.Left) - 1);
                if (Math.Abs(start.Width - finish.Width) > 4)
                {
                    Assert.InRange(mid.Width, Math.Min(start.Width, finish.Width) + 1, Math.Max(start.Width, finish.Width) - 1);
                }
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            session.PumpFrames(2);
            Assert.Equal(finish, indicator.GetBoundingClientRect());
            Assert.Equal(0, clock.PendingCount);
        }
    }

    [Fact]
    public void Keyboard_selection_in_the_classic_panel_moves_the_same_indicator_and_updates_the_filter()
    {
        using var session = AwTestApp.Fresh();
        session.UseClassicLayout();
        var clock = new ManualUIClock();
        var state = new AwSidebarState();
        state.SetProjects([new("project", "Octopus", session.Paths.Root)]);
        state.SetProjectSessions("project", [new("s1", "project", "Session", ProjectItemKind.Agent, Activity: AwSessionActivity.Waiting)]);
        using var view = session.MountNode(new AwProjectPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        }, new Size(300, 480));
        session.PumpFrames(5);
        var indicator = Need(view, "data-slot", "status-filter-indicator");
        var start = indicator.GetBoundingClientRect();
        var target = Pill(view, SessionStatusFilter.Working);
        _ = target.Focus();
        view.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.None, false, 0, TimeSpan.Zero));
        session.PumpFrames(2);
        Assert.Equal(SessionStatusFilter.Working, state.StatusFilter);
        var finish = target.GetBoundingClientRect();
        clock.Advance(TimeSpan.FromMilliseconds(80));
        session.PumpFrames(2);
        Assert.InRange(indicator.GetBoundingClientRect().Left, start.Left + 1, finish.Left - 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        session.PumpFrames(2);
        Assert.Equal(finish, indicator.GetBoundingClientRect());
    }

    [Fact]
    public void Rapid_reselection_starts_from_the_current_position_and_unmount_cancels_the_motion()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwSidebarState();
        var clock = new ManualUIClock();
        using var view = session.MountNode(new AwInsetSidebarView
        {
            State = state,
            SplitPanelWidth = 268,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        }, new Size(268, 480));
        session.PumpFrames(5);
        var indicator = Need(view, "data-slot", "status-filter-indicator");
        state.SetStatusFilter(SessionStatusFilter.Completed);
        session.PumpFrames(2);
        clock.Advance(TimeSpan.FromMilliseconds(80));
        session.PumpFrames(2);
        var mid = indicator.GetBoundingClientRect();
        Assert.True(mid.Left > Pill(view, SessionStatusFilter.All).GetBoundingClientRect().Left);
        state.SetStatusFilter(SessionStatusFilter.All);
        session.PumpFrames(2);
        Assert.Equal(mid, indicator.GetBoundingClientRect());
        Assert.True(clock.PendingCount > 0);
        view.Dispose();
        Assert.Equal(0, clock.PendingCount);
    }

    [Theory]
    [InlineData(ArcMotionLevel.Reduced)]
    [InlineData(ArcMotionLevel.Off)]
    public void Reduced_motion_or_disabled_animations_place_the_selection_immediately(ArcMotionLevel level)
    {
        using var session = AwTestApp.Fresh();
        var state = new AwSidebarState();
        var clock = new ManualUIClock();
        using var view = session.MountNode(new AwInsetSidebarView
        {
            State = state,
            SplitPanelWidth = 268,
            ClockOverride = clock,
            MotionLevelOverride = () => level,
        }, new Size(268, 460));
        session.PumpFrames(5);
        state.SetStatusFilter(SessionStatusFilter.Working);
        session.PumpFrames(2);
        var indicator = Need(view, "data-slot", "status-filter-indicator");
        Assert.Equal(Pill(view, SessionStatusFilter.Working).GetBoundingClientRect(), indicator.GetBoundingClientRect());
        Assert.Equal(0, clock.PendingCount);
    }

    private static Element Pill(AwMountedNodeHandle view, SessionStatusFilter filter) => Need(view, "data-status-filter", filter.ToString());

    private static Element Need(AwMountedNodeHandle view, string key, string value)
    {
        var match = view.FindByAttribute(key, value);
        Assert.NotNull(match);
        return match;
    }
}
