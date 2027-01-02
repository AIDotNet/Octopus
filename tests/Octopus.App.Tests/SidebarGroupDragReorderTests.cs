using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SidebarGroupDragReorderTests
{
    [Fact]
    public void Inset_sidebar_drags_group_and_ungrouped_cards_to_reorder_without_toggling_624()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = CreateTwoGroupsWithUngrouped();

        (string SourceGroupId, string TargetGroupId, bool InsertAfter)? reorderedGroup = null;
        int? updatedUngroupedIndex = null;
        state.GroupReordered += (_, e) => reorderedGroup = e;
        state.UngroupedGroupIndexChanged += (_, idx) => updatedUngroupedIndex = idx;

        using var mounted = session.MountNode(
            new AwInsetSidebarView
            {
                State = state,
                ClockOverride = clock,
                MotionLevelOverride = static () => ArcMotionLevel.Reduced,
            },
            new Size(260, 640));
        session.PumpFrames(2);

        // Initial inset order: Group A, Group B, Ungrouped.
        Assert.Equal(["g-a", "g-b", AwSidebarState.UngroupedSlotId], ReadRenderedGroupOrder(mounted.Root.RootElement));

        // 1. Drag Group B header above Group A header.
        var headerB = FindGroupHeader(mounted.Root.RootElement, "g-b");
        var headerA = FindGroupHeader(mounted.Root.RootElement, "g-a");
        DragElementToY(mounted, headerB, headerA.BoundingRect.Top + 4.0);

        Assert.Equal(["g-b", "g-a"], state.Groups.Select(static g => g.Id));
        Assert.NotNull(reorderedGroup);
        Assert.Equal("g-b", reorderedGroup!.Value.SourceGroupId);
        Assert.False(state.Groups.First(static g => g.Id == "g-b").IsExpanded);
        Assert.Equal(["g-b", "g-a", AwSidebarState.UngroupedSlotId], ReadRenderedGroupOrder(mounted.Root.RootElement));

        // 2. Drag Ungrouped card header to the top before Group B.
        var headerUngrouped = FindGroupHeader(mounted.Root.RootElement, AwSidebarState.UngroupedSlotId);
        var topHeaderB = FindGroupHeader(mounted.Root.RootElement, "g-b");
        DragElementToY(mounted, headerUngrouped, topHeaderB.BoundingRect.Top + 4.0);

        Assert.Equal(0, state.UngroupedGroupIndex);
        Assert.Equal(0, updatedUngroupedIndex);
        Assert.Equal([AwSidebarState.UngroupedSlotId, "g-b", "g-a"], ReadRenderedGroupOrder(mounted.Root.RootElement));

        // 3. Drag Ungrouped card between Group B and Group A (bottom half of Group B).
        headerUngrouped = FindGroupHeader(mounted.Root.RootElement, AwSidebarState.UngroupedSlotId);
        var cardB = FindGroupCard(mounted.Root.RootElement, "g-b");
        DragElementToY(mounted, headerUngrouped, cardB.BoundingRect.Bottom - 4.0);

        Assert.Equal(1, state.UngroupedGroupIndex);
        Assert.Equal(["g-b", AwSidebarState.UngroupedSlotId, "g-a"], ReadRenderedGroupOrder(mounted.Root.RootElement));
    }

    [Fact]
    public async Task ProjectService_persists_ungrouped_group_index_across_reload_624()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-proj-624-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new JsonProjectStore(new TempAppPaths(tempDir));
            var paths = new PathComparer(!OperatingSystem.IsLinux());

            var service = new ProjectService(store, paths);
            await service.LoadAsync();
            var p1 = service.AddProject(Path.Combine(tempDir, "p1"), "P1");
            var p2 = service.AddProject(Path.Combine(tempDir, "p2"), "P2");
            _ = service.AddProject(Path.Combine(tempDir, "p3"), "P3");
            var g1 = service.AddGroup("Alpha", [p1.Id]);
            var g2 = service.AddGroup("Beta", [p2.Id]);
            Assert.Equal([g1.Id, g2.Id], service.Groups.Select(static g => g.Id));

            service.MoveGroup(g2.Id, g1.Id, after: false);
            Assert.Equal([g2.Id, g1.Id], service.Groups.Select(static g => g.Id));
            service.SetUngroupedGroupIndex(1);
            await service.FlushAsync();

            var reloaded = new ProjectService(store, paths);
            await reloaded.LoadAsync();
            Assert.Equal([g2.Id, g1.Id], reloaded.Groups.Select(static g => g.Id));
            Assert.Equal(1, reloaded.UngroupedGroupIndex);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void ProjectRailView_honors_custom_ungrouped_group_index_624()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateTwoGroupsWithUngrouped();
        state.SetUngroupedGroupIndex(1);

        using var mounted = session.MountNode(new AwProjectRailView { State = state }, new Size(54, 480));
        session.PumpFrames(2);

        var slots = new List<(string Kind, string Id, double Top)>();
        CollectRailTopLevelSlots(mounted.Root.RootElement, slots);
        slots.Sort(static (a, b) => a.Top.CompareTo(b.Top));

        Assert.Equal(
            [("group", "g-a"), ("project", "p-u1"), ("group", "g-b")],
            slots.Select(static s => (s.Kind, s.Id)));
    }

    private static AwSidebarState CreateTwoGroupsWithUngrouped()
    {
        var state = new AwSidebarState();
        var gA = new AwProjectGroupItem("g-a", "Alpha", "#6366F1", IsExpanded: false);
        var gB = new AwProjectGroupItem("g-b", "Beta", "#10B981", IsExpanded: false);
        var pA = new AwProjectChipItem("p-a1", "AlphaApp", "/tmp/alpha", BackgroundHex: "#6366F1", GroupId: "g-a");
        var pB = new AwProjectChipItem("p-b1", "BetaApp", "/tmp/beta", BackgroundHex: "#10B981", GroupId: "g-b");
        var pU = new AwProjectChipItem("p-u1", "SoloApp", "/tmp/solo", BackgroundHex: "#F59E0B", GroupId: null);
        state.SetProjects([pA, pB, pU], [gA, gB]);
        return state;
    }

    private static void DragElementToY(AwMountedNodeHandle handle, Element source, double targetY)
    {
        var srcRect = source.BoundingRect;
        var start = new Point((float)(srcRect.X + (srcRect.Width * 0.5)), (float)(srcRect.Y + (srcRect.Height * 0.5)));
        var mid = new Point(start.X, (float)((start.Y + targetY) * 0.5));
        var end = new Point(start.X, (float)targetY);

        var down = new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Mouse, 1, start, PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var moveMid = new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Mouse, 1, mid, PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        var moveEnd = new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Mouse, 1, end, PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(30));
        var up = new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Mouse, 1, end, PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(40));

        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in moveMid);
        handle.Session.PumpFrames(1);
        handle.Window.SendPointer(in moveEnd);
        handle.Session.PumpFrames(1);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static Element FindGroupCard(Element root, string slotId)
    {
        var isUngrouped = string.Equals(slotId, AwSidebarState.UngroupedSlotId, StringComparison.Ordinal);
        var found = FindByPredicate(root, el => isUngrouped
            ? string.Equals(el.GetAttribute("data-rail-slot-kind"), "ungrouped", StringComparison.Ordinal)
            : string.Equals(el.GetAttribute("data-rail-slot-kind"), "group", StringComparison.Ordinal)
                && string.Equals(el.GetAttribute("data-rail-slot-id"), slotId, StringComparison.Ordinal));
        Assert.NotNull(found);
        return found!;
    }

    private static Element FindGroupHeader(Element root, string slotId)
    {
        var card = FindGroupCard(root, slotId);
        var header = FindByPredicate(card, el => string.Equals(el.GetAttribute("data-slot"), "inset-group-header", StringComparison.Ordinal));
        Assert.NotNull(header);
        return header!;
    }

    private static List<string> ReadRenderedGroupOrder(Element root)
    {
        var items = new List<(string Id, double Top)>();
        Collect(root, items);
        items.Sort(static (a, b) => a.Top.CompareTo(b.Top));
        return [.. items.Select(static x => x.Id)];

        static void Collect(Element node, List<(string Id, double Top)> target)
        {
            var kind = node.GetAttribute("data-rail-slot-kind");
            if (kind is "group" or "ungrouped")
            {
                var id = string.Equals(kind, "ungrouped", StringComparison.Ordinal)
                    ? AwSidebarState.UngroupedSlotId
                    : node.GetAttribute("data-rail-slot-id");
                if (!string.IsNullOrEmpty(id))
                {
                    target.Add((id, node.BoundingRect.Top));
                }

                return;
            }

            foreach (var child in node.Children)
            {
                Collect(child, target);
            }
        }
    }

    private static void CollectRailTopLevelSlots(Element node, List<(string Kind, string Id, double Top)> target)
    {
        var kind = node.GetAttribute("data-rail-slot-kind");
        if (kind is "group" or "project")
        {
            var id = node.GetAttribute("data-rail-slot-id");
            if (!string.IsNullOrEmpty(id))
            {
                target.Add((kind, id, node.BoundingRect.Top));
            }

            return;
        }

        foreach (var child in node.Children)
        {
            CollectRailTopLevelSlots(child, target);
        }
    }

    private static Element? FindByPredicate(Element root, Func<Element, bool> predicate)
    {
        if (predicate(root))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByPredicate(child, predicate) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class TempAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => Path.Combine(dir, "cache");
    }
}
