using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Deterministic animation tests for expanding and collapsing groups and project sessions in the left sidebar.
/// </summary>
public sealed class SidebarCollapseAnimationTests
{
    [Fact]
    public void Inset_sidebar_groups_animate_expand_and_collapse_and_unmount_lazy_body_when_settled()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = CreateGroupedState(groupAExpanded: true, groupBExpanded: false);

        using var mounted = session.MountNode(
            new AwInsetSidebarView
            {
                State = state,
                ClockOverride = clock,
                MotionLevelOverride = static () => ArcMotionLevel.Full,
            },
            new Size(260, 640));
        session.PumpFrames(2);

        // Initial mount snaps cleanly with no pending timers.
        Assert.Equal(0, clock.PendingCount);
        Assert.NotNull(FindProjectRow(mounted.Root.RootElement, "p-a1"));
        Assert.Null(FindProjectRow(mounted.Root.RootElement, "p-b1"));

        var collapseA = FindGroupCollapse(mounted.Root.RootElement, "g-a");
        var collapseB = FindGroupCollapse(mounted.Root.RootElement, "g-b");
        Assert.Equal("true", collapseA.GetAttribute("data-expanded"));
        Assert.Equal("false", collapseB.GetAttribute("data-expanded"));
        Assert.Contains("overflow:visible;", collapseA.GetAttribute("style") ?? string.Empty, StringComparison.Ordinal);

        // Toggle group B open (accordion closes group A simultaneously).
        state.ToggleGroupExpanded("g-b");
        session.PumpFrames(2);

        // Group B lazily mounted its body and both groups are mid-animation.
        Assert.NotNull(FindProjectRow(mounted.Root.RootElement, "p-b1"));
        Assert.NotNull(FindProjectRow(mounted.Root.RootElement, "p-a1"));
        Assert.True(clock.PendingCount > 0);

        var openHeightTarget = FindGroupCollapse(mounted.Root.RootElement, "g-b").FirstChild is Element innerB
            ? innerB.GetBoundingRect().Height
            : 0.0;
        Assert.True(openHeightTarget > 20.0);

        // Mid-animation (~80ms): both containers have intermediate animated heights.
        AdvanceClock(session, clock, steps: 5, stepMs: 16);
        var midHeightA = FindGroupCollapse(mounted.Root.RootElement, "g-a").GetBoundingRect().Height;
        var midHeightB = FindGroupCollapse(mounted.Root.RootElement, "g-b").GetBoundingRect().Height;
        Assert.True(midHeightA > 1.0, $"Expected group A to still be collapsing, height={midHeightA}.");
        Assert.InRange(midHeightB, 1.0, openHeightTarget);

        // Settle past 200ms: group A unmounts its lazy body, group B settles at full height and overflow:visible.
        AdvanceClock(session, clock, steps: 14, stepMs: 16);
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(FindProjectRow(mounted.Root.RootElement, "p-a1"));
        Assert.NotNull(FindProjectRow(mounted.Root.RootElement, "p-b1"));
        var settledB = FindGroupCollapse(mounted.Root.RootElement, "g-b");
        Assert.Equal("true", settledB.GetAttribute("data-expanded"));
        Assert.Equal("1", settledB.GetAttribute("data-collapse-progress"));
        Assert.Contains("overflow:visible;", settledB.GetAttribute("style") ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Inset_sidebar_project_sessions_animate_expand_collapse_and_mid_flight_reversal()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = CreateUngroupedState();
        state.SetProjectOpen("p-1", false);

        using var mounted = session.MountNode(
            new AwInsetSidebarView
            {
                State = state,
                ClockOverride = clock,
                MotionLevelOverride = static () => ArcMotionLevel.Full,
            },
            new Size(260, 640));
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-1"));

        // Expand project p-1 sessions.
        state.SetProjectOpen("p-1", true);
        session.PumpFrames(2);

        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-1"));
        Assert.True(clock.PendingCount > 0);

        AdvanceClock(session, clock, steps: 4, stepMs: 16);
        var midExpandHeight = FindProjectCollapse(mounted.Root.RootElement, "p-1").GetBoundingRect().Height;
        Assert.True(midExpandHeight > 1.0);

        // Reverse mid-flight back to collapsed before the 200ms expand completes.
        state.SetProjectOpen("p-1", false);
        session.PumpFrames(1);
        Assert.True(clock.PendingCount > 0);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-1"));

        AdvanceClock(session, clock, steps: 16, stepMs: 16);
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-1"));
        Assert.Equal("0", FindProjectCollapse(mounted.Root.RootElement, "p-1").GetAttribute("data-collapse-progress"));
    }

    [Fact]
    public void Workspace_group_sessions_animate_expand_and_collapse()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p-1", "Octopus", "/octopus")], []);
        state.ActiveProjectId = "p-1";
        state.SetProjectWorkspaces(
            "p-1",
            [
                new AwWorkspaceGroupItem("ws-main", "main", IsDefault: true),
                new AwWorkspaceGroupItem("ws-feat", "feat/anim", IsDefault: false),
            ]);
        state.SetProjectSessions(
            "p-1",
            [
                new AwSessionRowItem("s-main", "p-1", "Main session", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-main"),
                new AwSessionRowItem("s-feat-1", "p-1", "Feature session 1", ProjectItemKind.Agent, AgentId: "codex", WorkspaceId: "ws-feat"),
                new AwSessionRowItem("s-feat-2", "p-1", "Feature session 2", ProjectItemKind.Terminal, WorkspaceId: "ws-feat"),
            ]);

        using var mounted = session.MountNode(
            new AwProjectPanelView
            {
                State = state,
                ClockOverride = clock,
                MotionLevelOverride = static () => ArcMotionLevel.Full,
            },
            new Size(260, 600));
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-feat-1"));

        // Collapse worktree group.
        state.ToggleWorkspaceExpanded("ws-feat");
        session.PumpFrames(1);
        Assert.True(clock.PendingCount > 0);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-feat-1"));

        AdvanceClock(session, clock, steps: 16, stepMs: 16);
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-feat-1"));

        // Expand worktree group again.
        state.ToggleWorkspaceExpanded("ws-feat");
        session.PumpFrames(2);
        Assert.True(clock.PendingCount > 0);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-feat-1"));

        AdvanceClock(session, clock, steps: 16, stepMs: 16);
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-session-row", "s-feat-1"));
    }

    [Fact]
    public void Inset_sidebar_snaps_immediately_under_reduced_motion()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = CreateGroupedState(groupAExpanded: true, groupBExpanded: false);

        using var mounted = session.MountNode(
            new AwInsetSidebarView
            {
                State = state,
                ClockOverride = clock,
                MotionLevelOverride = static () => ArcMotionLevel.Reduced,
            },
            new Size(260, 640));
        session.PumpFrames(2);

        state.ToggleGroupExpanded("g-b");
        session.PumpFrames(2);

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(FindProjectRow(mounted.Root.RootElement, "p-a1"));
        Assert.NotNull(FindProjectRow(mounted.Root.RootElement, "p-b1"));
    }

    [Fact]
    public void Opening_lower_group_keeps_clicked_header_in_view_across_animated_collapse_of_upper_group()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = new AwSidebarState();
        var projects = new List<AwProjectChipItem>();
        for (var i = 1; i <= 8; i++)
        {
            projects.Add(new AwProjectChipItem($"p-top-{i}", $"Top Project {i}", $"/top/{i}", GroupId: "g-top"));
        }

        projects.Add(new AwProjectChipItem("p-bot-1", "Bottom Project", "/bot/1", GroupId: "g-bot"));
        state.SetProjects(
            projects,
            [
                new AwProjectGroupItem("g-top", "Top Group", IsExpanded: true),
                new AwProjectGroupItem("g-bot", "Bottom Group", IsExpanded: false),
            ]);
        state.ActiveProjectId = "p-top-1";
        for (var i = 1; i <= 8; i++)
        {
            state.SetProjectOpen($"p-top-{i}", false);
        }

        using var mounted = session.MountNode(
            new Div
            {
                Style = "display:flex;flex-direction:column;width:260px;height:460px;min-height:0;",
                Children =
                [
                    new AwInsetSidebarView
                    {
                        State = state,
                        ClockOverride = clock,
                        MotionLevelOverride = static () => ArcMotionLevel.Full,
                    },
                ],
            },
            new Size(260, 460));
        session.PumpFrames(2);

        var bottomHeader = FindGroupHeader(mounted.Root.RootElement, "g-bot");
        var scroll = Assert.IsType<ScrollController>(bottomHeader.GetScrollContainer());
        scroll.JumpTo(0, scroll.MaxOffset.Y);
        session.PumpFrames(2);
        Assert.True(scroll.OffsetY > 40.0, $"Expected scrolled list, offset={scroll.OffsetY}.");

        // Click bottom group header while top group is open above it.
        var box = bottomHeader.GetBoundingRect();
        var clickAt = new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
        SendPointer(mounted, RawPointerEventType.Move, clickAt, PointerButtons.None, 20);
        SendPointer(mounted, RawPointerEventType.Down, clickAt, PointerButtons.Left, 40);
        SendPointer(mounted, RawPointerEventType.Up, clickAt, PointerButtons.None, 60);
        session.PumpFrames(2);

        Assert.True(clock.PendingCount > 0);
        var listBounds = FindByAttr(mounted.Root.RootElement, "data-slot", "inset-project-list")!.GetBoundingRect();

        // Advance through every frame of the animation; the clicked header must stay inside the viewport.
        for (var step = 0; step < 18; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            session.PumpFrames(2);
            var top = FindGroupHeader(mounted.Root.RootElement, "g-bot").GetBoundingRect().Top;
            Assert.True(
                top >= listBounds.Top - 1.0 && top < listBounds.Bottom,
                $"Header drifted out of view at step {step}: top={top}, list={listBounds}.");
        }

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(FindProjectRow(mounted.Root.RootElement, "p-top-1"));
        Assert.NotNull(FindProjectRow(mounted.Root.RootElement, "p-bot-1"));
    }

    private static AwSidebarState CreateGroupedState(bool groupAExpanded, bool groupBExpanded)
    {
        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p-a1", "Alpha", "/alpha", GroupId: "g-a"),
                new AwProjectChipItem("p-a2", "Beta", "/beta", GroupId: "g-a"),
                new AwProjectChipItem("p-b1", "Gamma", "/gamma", GroupId: "g-b"),
            ],
            [
                new AwProjectGroupItem("g-a", "Group A", IsExpanded: groupAExpanded),
                new AwProjectGroupItem("g-b", "Group B", IsExpanded: groupBExpanded),
            ]);
        state.ActiveProjectId = "p-a1";
        state.SetProjectSessions(
            "p-a1",
            [new AwSessionRowItem("s-a1", "p-a1", "Session A1", ProjectItemKind.Agent, AgentId: "claude")]);
        state.SetProjectSessions(
            "p-b1",
            [new AwSessionRowItem("s-b1", "p-b1", "Session B1", ProjectItemKind.Agent, AgentId: "codex")]);
        return state;
    }

    private static AwSidebarState CreateUngroupedState()
    {
        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p-1", "Octopus", "/octopus")], []);
        state.ActiveProjectId = "p-1";
        state.SetProjectSessions(
            "p-1",
            [
                new AwSessionRowItem("s-1", "p-1", "Rewrite sidebar", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s-2", "p-1", "Terminal", ProjectItemKind.Terminal),
            ]);
        return state;
    }

    private static void AdvanceClock(AwTestSession session, ManualUIClock clock, int steps, int stepMs)
    {
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(stepMs));
            session.PumpFrames(1);
        }
    }

    private static void SendPointer(AwMountedNodeHandle mounted, RawPointerEventType type, Point at, PointerButtons held, int timeMs)
    {
        var button = type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left;
        var e = new RawPointerEvent(type, PointerType.Mouse, 1, at, button, held, KeyModifiers.None, TimeSpan.FromMilliseconds(timeMs));
        mounted.Window.SendPointer(in e);
    }

    private static Element? FindProjectRow(Element root, string projectId) =>
        FindByAttr(root, "data-project-row", projectId);

    private static Element FindGroupHeader(Element root, string groupId)
    {
        var group = FindByAttr(root, "data-rail-slot-id", groupId)
            ?? throw new InvalidOperationException($"Group {groupId} not found.");
        return FindByAttr(group, "data-slot", "inset-group-header")
            ?? throw new InvalidOperationException($"Group header {groupId} not found.");
    }

    private static Element FindGroupCollapse(Element root, string groupId)
    {
        var group = FindByAttr(root, "data-rail-slot-id", groupId)
            ?? throw new InvalidOperationException($"Group {groupId} not found.");
        return FindByAttr(group, "data-slot", "inset-group-collapse")
            ?? throw new InvalidOperationException($"Group collapse {groupId} not found.");
    }

    private static Element FindProjectCollapse(Element root, string projectId)
    {
        var row = FindByAttr(root, "data-project-row", projectId)
            ?? throw new InvalidOperationException($"Project row {projectId} not found.");
        for (var at = row.Parent; at is not null; at = at.Parent)
        {
            if (at.GetAttribute("class")?.Contains("octopus-inset-project", StringComparison.Ordinal) == true)
            {
                return FindByAttr(at, "data-slot", "inset-project-collapse")
                    ?? throw new InvalidOperationException($"Project collapse {projectId} not found.");
            }
        }

        throw new InvalidOperationException($"Project container {projectId} not found.");
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        for (var child = root.FirstChild; child is not null; child = child.NextSibling)
        {
            if (child is Element element && FindByAttr(element, attr, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
