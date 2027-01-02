using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Sidebar;

public enum AwRailDropKind
{
    None,
    InsertBefore,
    InsertAfter,
    GroupWith,
    MoveIntoGroup,
    UngroupToRail,
    InsertGroupBefore,
    InsertGroupAfter,
}

public sealed record AwRailDropPlan(
    AwRailDropKind Kind,
    string? TargetProjectId = null,
    string? TargetGroupId = null,
    int? InsertIndex = null);

/// <summary>
/// Pointer-capture drag of a project in a list: onto another project to group them, between projects to reorder, and into
/// or out of a group. The list marks its entries with <c>data-rail-slot-kind</c>, <c>data-rail-slot-id</c>,
/// <c>data-rail-group-id</c> and <c>data-expanded</c>; the drop plan is worked out from their bounds, so the icon rail and
/// the inset sidebar share it although they draw projects differently.
/// </summary>
internal sealed class AwProjectDragController
{
    /// <summary>Pointer travel distance in pixels before a press enters drag mode.</summary>
    public const double DragThreshold = 6.0;

    /// <summary>Top/bottom edge fraction of a project or group slot that inserts before/after instead of grouping.</summary>
    public const double EdgeZoneRatio = 0.28;

    private readonly Func<AwSidebarState?> _state;
    private readonly Ref<Element> _rootRef;
    private readonly Ref<Element> _hostRef;
    private readonly Action _invalidate;
    private readonly Action? _onDropped;
    private readonly bool _defaultUngroupedAtEnd;
    private string? _pressedProjectId;
    private string? _pressedGroupSlotId;
    private long _pressPointerId;
    private double _pressStartX;
    private double _pressStartY;
    private string? _suppressNextClickProjectId;
    private string? _suppressNextClickGroupSlotId;

    /// <param name="state">The sidebar state the drop is applied to.</param>
    /// <param name="rootRef">Element that captures the pointer and takes the keyboard focus during a drag.</param>
    /// <param name="hostRef">Element that contains the project entries.</param>
    /// <param name="invalidate">Redraws the list.</param>
    /// <param name="onDropped">Called after a finished drag.</param>
    /// <param name="defaultUngroupedAtEnd">True for inset sidebar where ungrouped sits after groups by default; false for icon rail.</param>
    public AwProjectDragController(
        Func<AwSidebarState?> state,
        Ref<Element> rootRef,
        Ref<Element> hostRef,
        Action invalidate,
        Action? onDropped = null,
        bool defaultUngroupedAtEnd = true)
    {
        _state = state;
        _rootRef = rootRef;
        _hostRef = hostRef;
        _invalidate = invalidate;
        _onDropped = onDropped;
        _defaultUngroupedAtEnd = defaultUngroupedAtEnd;
    }

    public bool IsDragging { get; private set; }

    public string? DraggingProjectId { get; private set; }

    public string? DraggingGroupSlotId { get; private set; }

    public bool IsDraggingGroup => IsDragging && DraggingGroupSlotId is not null;

    public AwRailDropPlan? DropPlan { get; private set; }

    /// <summary>Window Y of the pointer, for the ghost that follows it.</summary>
    public double PointerY { get; private set; }

    /// <summary>True for the click that ends a drag of the project, which must not also open it.</summary>
    public bool ConsumeSuppressedClick(string projectId)
    {
        var suppressed = string.Equals(_suppressNextClickProjectId, projectId, StringComparison.Ordinal);
        _suppressNextClickProjectId = null;
        return suppressed;
    }

    /// <summary>True for the click that ends a drag of a group header, which must not also toggle it (#624).</summary>
    public bool ConsumeSuppressedGroupClick(string groupSlotId)
    {
        var suppressed = string.Equals(_suppressNextClickGroupSlotId, groupSlotId, StringComparison.Ordinal);
        _suppressNextClickGroupSlotId = null;
        return suppressed;
    }

    public void ClearSuppressedClick()
    {
        _suppressNextClickProjectId = null;
        _suppressNextClickGroupSlotId = null;
    }

    public void Begin(string projectId, PointerEvent e)
    {
        if (AwSidebarStyles.IsContextMenuGesture(e))
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse
            && !e.Buttons.HasFlag(PointerButtons.Left)
            && e.Button != PointerButtons.Left)
        {
            return;
        }

        _pressedProjectId = projectId;
        _pressedGroupSlotId = null;
        _pressPointerId = e.PointerId;
        _pressStartX = e.Position.X;
        _pressStartY = e.Position.Y;
        PointerY = e.Position.Y;
        IsDragging = false;
        DraggingProjectId = null;
        DraggingGroupSlotId = null;
        DropPlan = null;
        _suppressNextClickProjectId = null;
        _suppressNextClickGroupSlotId = null;
    }

    /// <summary>Starts pointer tracking to drag a group card or the ungrouped card (#624).</summary>
    public void BeginGroup(string groupSlotId, PointerEvent e)
    {
        if (AwSidebarStyles.IsContextMenuGesture(e))
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse
            && !e.Buttons.HasFlag(PointerButtons.Left)
            && e.Button != PointerButtons.Left)
        {
            return;
        }

        _pressedProjectId = null;
        _pressedGroupSlotId = groupSlotId;
        _pressPointerId = e.PointerId;
        _pressStartX = e.Position.X;
        _pressStartY = e.Position.Y;
        PointerY = e.Position.Y;
        IsDragging = false;
        DraggingProjectId = null;
        DraggingGroupSlotId = null;
        DropPlan = null;
        _suppressNextClickProjectId = null;
        _suppressNextClickGroupSlotId = null;
    }

    public void Move(PointerEvent e)
    {
        if (_pressedProjectId is null && _pressedGroupSlotId is null && !IsDragging)
        {
            return;
        }

        if (!IsDragging)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                _pressedProjectId = null;
                _pressedGroupSlotId = null;
                return;
            }

            var dx = e.Position.X - _pressStartX;
            var dy = e.Position.Y - _pressStartY;
            if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
            {
                return;
            }

            IsDragging = true;
            DraggingProjectId = _pressedProjectId;
            DraggingGroupSlotId = _pressedGroupSlotId;
            _suppressNextClickProjectId = _pressedProjectId;
            _suppressNextClickGroupSlotId = _pressedGroupSlotId;
            _rootRef.Current?.SetPointerCapture(e.PointerId);
            _rootRef.Current?.Focus();
        }

        PointerY = e.Position.Y;
        DropPlan = ComputeDropPlan(e.Position.Y);
        _invalidate();
        e.StopPropagation();
    }

    public void Release(PointerEvent e)
    {
        if (!IsDragging)
        {
            _pressedProjectId = null;
            _pressedGroupSlotId = null;
            return;
        }

        _rootRef.Current?.ReleasePointerCapture(e.PointerId);
        var sourceProjectId = DraggingProjectId;
        var sourceGroupSlotId = DraggingGroupSlotId;
        var plan = ComputeDropPlan(e.Position.Y);

        IsDragging = false;
        DraggingProjectId = null;
        DraggingGroupSlotId = null;
        _pressedProjectId = null;
        _pressedGroupSlotId = null;
        DropPlan = null;

        if (sourceGroupSlotId is not null && plan.Kind is AwRailDropKind.InsertGroupBefore or AwRailDropKind.InsertGroupAfter)
        {
            CommitGroupDropPlan(sourceGroupSlotId, plan);
        }
        else if (sourceProjectId is not null && plan.Kind != AwRailDropKind.None)
        {
            CommitDropPlan(sourceProjectId, plan);
        }

        _invalidate();
        _onDropped?.Invoke();
        e.StopPropagation();
    }

    public void Cancel(PointerEvent e) => Abort(e.PointerId);

    public void KeyDown(KeyEvent e)
    {
        if (IsDragging
            && (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal)))
        {
            Abort(_pressPointerId);
            e.StopPropagation();
        }
    }

    private void Abort(long pointerId)
    {
        if (!IsDragging && _pressedProjectId is null && _pressedGroupSlotId is null)
        {
            return;
        }

        _rootRef.Current?.ReleasePointerCapture(pointerId);
        Reset();
        _invalidate();
    }

    public void Reset()
    {
        IsDragging = false;
        DraggingProjectId = null;
        DraggingGroupSlotId = null;
        _pressedProjectId = null;
        _pressedGroupSlotId = null;
        DropPlan = null;
        _suppressNextClickProjectId = null;
        _suppressNextClickGroupSlotId = null;
    }

    private AwRailDropPlan ComputeDropPlan(double pointerY)
    {
        var state = _state();
        var host = _hostRef.Current;
        if (state is null || host is null)
        {
            return new AwRailDropPlan(AwRailDropKind.None);
        }

        if (DraggingGroupSlotId is { } sourceGroupSlotId)
        {
            return ComputeGroupDropPlan(host, sourceGroupSlotId, pointerY);
        }

        var sourceId = DraggingProjectId;
        if (sourceId is null)
        {
            return new AwRailDropPlan(AwRailDropKind.None);
        }

        var source = state.Projects.FirstOrDefault(p => string.Equals(p.Id, sourceId, StringComparison.Ordinal));
        if (source is null)
        {
            return new AwRailDropPlan(AwRailDropKind.None);
        }

        var ungroupedSlots = new List<(string Id, Rect Bounds)>();
        var groupSlots = new List<(string GroupId, bool Expanded, Rect Bounds, List<(string MemberId, Rect Bounds)> Members)>();
        Rect? ungroupedCard = null;
        CollectRailSlotBounds(host, ungroupedSlots, groupSlots, ref ungroupedCard);

        // 1. Check ungrouped project chip slots
        foreach (var (slotId, rect) in ungroupedSlots)
        {
            if (pointerY < rect.Top - 2.0 || pointerY > rect.Bottom + 2.0)
            {
                continue;
            }

            if (string.Equals(slotId, sourceId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.None);
            }

            var ratio = (pointerY - rect.Top) / Math.Max(1.0, rect.Height);
            if (ratio < EdgeZoneRatio)
            {
                return new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetProjectId: slotId);
            }

            if (ratio > 1.0 - EdgeZoneRatio)
            {
                return new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetProjectId: slotId);
            }

            return new AwRailDropPlan(AwRailDropKind.GroupWith, TargetProjectId: slotId);
        }

        // 2. Check group folders and expanded group capsules
        foreach (var (groupId, expanded, groupRect, members) in groupSlots)
        {
            if (pointerY < groupRect.Top - 2.0 || pointerY > groupRect.Bottom + 2.0)
            {
                continue;
            }

            if (expanded)
            {
                for (var i = 0; i < members.Count; i++)
                {
                    var (memberId, memberRect) = members[i];
                    if (pointerY < memberRect.Top - 1.0 || pointerY > memberRect.Bottom + 1.0)
                    {
                        continue;
                    }

                    if (string.Equals(memberId, sourceId, StringComparison.Ordinal))
                    {
                        return new AwRailDropPlan(AwRailDropKind.None);
                    }

                    var memberRatio = (pointerY - memberRect.Top) / Math.Max(1.0, memberRect.Height);
                    return memberRatio < 0.5
                        ? new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetProjectId: memberId, TargetGroupId: groupId, InsertIndex: i)
                        : new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetProjectId: memberId, TargetGroupId: groupId, InsertIndex: i + 1);
                }

                // Over expanded group header or capsule rim
                var gRatio = (pointerY - groupRect.Top) / Math.Max(1.0, groupRect.Height);
                if (string.Equals(source.GroupId, groupId, StringComparison.Ordinal))
                {
                    return gRatio < 0.15
                        ? new AwRailDropPlan(AwRailDropKind.UngroupToRail)
                        : new AwRailDropPlan(AwRailDropKind.None);
                }

                return new AwRailDropPlan(AwRailDropKind.MoveIntoGroup, TargetGroupId: groupId);
            }

            // Collapsed group folder
            var folderRatio = (pointerY - groupRect.Top) / Math.Max(1.0, groupRect.Height);
            if (folderRatio < EdgeZoneRatio)
            {
                return string.Equals(source.GroupId, groupId, StringComparison.Ordinal)
                    ? new AwRailDropPlan(AwRailDropKind.UngroupToRail)
                    : new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetGroupId: groupId, InsertIndex: 0);
            }

            if (folderRatio > 1.0 - EdgeZoneRatio)
            {
                return string.Equals(source.GroupId, groupId, StringComparison.Ordinal)
                    ? new AwRailDropPlan(AwRailDropKind.None)
                    : new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetGroupId: groupId);
            }

            return string.Equals(source.GroupId, groupId, StringComparison.Ordinal)
                ? new AwRailDropPlan(AwRailDropKind.None)
                : new AwRailDropPlan(AwRailDropKind.MoveIntoGroup, TargetGroupId: groupId);
        }

        // The card of the projects without a group, beside its projects
        if (ungroupedCard is { } card && pointerY >= card.Top - 2.0 && pointerY <= card.Bottom + 2.0)
        {
            return new AwRailDropPlan(string.IsNullOrEmpty(source.GroupId) ? AwRailDropKind.None : AwRailDropKind.UngroupToRail);
        }

        // 3. Above all slots
        var firstTop = double.PositiveInfinity;
        var lastBottom = double.NegativeInfinity;
        foreach (var (_, r) in ungroupedSlots)
        {
            firstTop = Math.Min(firstTop, r.Top);
            lastBottom = Math.Max(lastBottom, r.Bottom);
        }

        foreach (var (_, _, r, _) in groupSlots)
        {
            firstTop = Math.Min(firstTop, r.Top);
            lastBottom = Math.Max(lastBottom, r.Bottom);
        }

        if (pointerY < firstTop)
        {
            if (ungroupedSlots.Count > 0 && !string.Equals(ungroupedSlots[0].Id, sourceId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetProjectId: ungroupedSlots[0].Id);
            }

            return !string.IsNullOrEmpty(source.GroupId)
                ? new AwRailDropPlan(AwRailDropKind.UngroupToRail)
                : new AwRailDropPlan(AwRailDropKind.None);
        }

        // 4. Below all slots (empty rail space)
        if (pointerY > lastBottom)
        {
            if (!string.IsNullOrEmpty(source.GroupId))
            {
                return new AwRailDropPlan(AwRailDropKind.UngroupToRail);
            }

            if (ungroupedSlots.Count > 0 && !string.Equals(ungroupedSlots[^1].Id, sourceId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetProjectId: ungroupedSlots[^1].Id);
            }
        }

        return new AwRailDropPlan(AwRailDropKind.None);
    }

    private static AwRailDropPlan ComputeGroupDropPlan(Element host, string sourceGroupSlotId, double pointerY)
    {
        var ungroupedSlots = new List<(string Id, Rect Bounds)>();
        var groupSlots = new List<(string GroupId, bool Expanded, Rect Bounds, List<(string MemberId, Rect Bounds)> Members)>();
        Rect? ungroupedCard = null;
        CollectRailSlotBounds(host, ungroupedSlots, groupSlots, ref ungroupedCard);

        var cards = new List<(string SlotId, Rect Bounds)>(groupSlots.Count + 1);
        foreach (var (groupId, _, bounds, _) in groupSlots)
        {
            cards.Add((groupId, bounds));
        }

        if (ungroupedCard is { Height: > 0 } cardBounds)
        {
            cards.Add((AwSidebarState.UngroupedSlotId, cardBounds));
        }
        else if (ungroupedSlots.Count > 0)
        {
            var top = ungroupedSlots.Min(static s => s.Bounds.Top);
            var bottom = ungroupedSlots.Max(static s => s.Bounds.Bottom);
            var left = ungroupedSlots.Min(static s => s.Bounds.Left);
            var right = ungroupedSlots.Max(static s => s.Bounds.Right);
            cards.Add((AwSidebarState.UngroupedSlotId, new Rect(left, top, MathF.Max(1f, right - left), MathF.Max(1f, bottom - top))));
        }

        if (cards.Count < 2)
        {
            return new AwRailDropPlan(AwRailDropKind.None);
        }

        cards.Sort(static (a, b) => a.Bounds.Top.CompareTo(b.Bounds.Top));

        foreach (var (slotId, rect) in cards)
        {
            if (pointerY < rect.Top - 2.0 || pointerY > rect.Bottom + 2.0)
            {
                continue;
            }

            if (string.Equals(slotId, sourceGroupSlotId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.None);
            }

            var midY = rect.Top + (rect.Height * 0.5);
            return pointerY < midY
                ? new AwRailDropPlan(AwRailDropKind.InsertGroupBefore, TargetGroupId: slotId)
                : new AwRailDropPlan(AwRailDropKind.InsertGroupAfter, TargetGroupId: slotId);
        }

        if (pointerY < cards[0].Bounds.Top)
        {
            return string.Equals(cards[0].SlotId, sourceGroupSlotId, StringComparison.Ordinal)
                ? new AwRailDropPlan(AwRailDropKind.None)
                : new AwRailDropPlan(AwRailDropKind.InsertGroupBefore, TargetGroupId: cards[0].SlotId);
        }

        if (pointerY > cards[^1].Bounds.Bottom)
        {
            return string.Equals(cards[^1].SlotId, sourceGroupSlotId, StringComparison.Ordinal)
                ? new AwRailDropPlan(AwRailDropKind.None)
                : new AwRailDropPlan(AwRailDropKind.InsertGroupAfter, TargetGroupId: cards[^1].SlotId);
        }

        return new AwRailDropPlan(AwRailDropKind.None);
    }

    private void CommitGroupDropPlan(string sourceGroupSlotId, AwRailDropPlan plan)
    {
        var state = _state();
        if (state is null || string.IsNullOrEmpty(plan.TargetGroupId))
        {
            return;
        }

        state.ReorderGroupSlot(
            sourceGroupSlotId,
            plan.TargetGroupId,
            insertAfter: plan.Kind == AwRailDropKind.InsertGroupAfter,
            defaultUngroupedAtEnd: _defaultUngroupedAtEnd);
    }

    private void CommitDropPlan(string sourceProjectId, AwRailDropPlan plan)
    {
        var state = _state();
        if (state is null)
        {
            return;
        }

        switch (plan.Kind)
        {
            case AwRailDropKind.InsertBefore when !string.IsNullOrEmpty(plan.TargetProjectId):
                state.ReorderProject(sourceProjectId, plan.TargetProjectId, insertAfter: false);
                break;
            case AwRailDropKind.InsertAfter when !string.IsNullOrEmpty(plan.TargetProjectId):
                state.ReorderProject(sourceProjectId, plan.TargetProjectId, insertAfter: true);
                break;
            case AwRailDropKind.InsertBefore when !string.IsNullOrEmpty(plan.TargetGroupId):
                state.MoveProjectToGroup(sourceProjectId, plan.TargetGroupId, insertIndex: 0);
                break;
            case AwRailDropKind.InsertAfter when !string.IsNullOrEmpty(plan.TargetGroupId):
                state.MoveProjectToGroup(sourceProjectId, plan.TargetGroupId, insertIndex: null);
                break;
            case AwRailDropKind.GroupWith when !string.IsNullOrEmpty(plan.TargetProjectId):
                state.GroupProjects(sourceProjectId, plan.TargetProjectId);
                break;
            case AwRailDropKind.MoveIntoGroup when !string.IsNullOrEmpty(plan.TargetGroupId):
                state.MoveProjectToGroup(sourceProjectId, plan.TargetGroupId, plan.InsertIndex);
                break;
            case AwRailDropKind.UngroupToRail:
                state.UngroupProject(sourceProjectId, beforeProjectId: null);
                break;
        }
    }

    private static void CollectRailSlotBounds(
        Element node,
        List<(string Id, Rect Bounds)> ungroupedSlots,
        List<(string GroupId, bool Expanded, Rect Bounds, List<(string MemberId, Rect Bounds)> Members)> groupSlots,
        ref Rect? ungroupedCard)
    {
        var kind = node.GetAttribute("data-rail-slot-kind");
        if (string.Equals(kind, "group", StringComparison.Ordinal))
        {
            var groupId = node.GetAttribute("data-rail-slot-id") ?? string.Empty;
            var expanded = string.Equals(node.GetAttribute("data-expanded"), "true", StringComparison.Ordinal);
            var bounds = node.BoundingRect;
            var members = new List<(string MemberId, Rect Bounds)>();
            if (expanded)
            {
                CollectGroupMemberBounds(node, groupId, members);
            }

            if (!string.IsNullOrEmpty(groupId) && bounds.Height > 0)
            {
                groupSlots.Add((groupId, expanded, bounds, members));
            }

            return;
        }

        if (string.Equals(kind, "project", StringComparison.Ordinal))
        {
            var projectId = node.GetAttribute("data-rail-slot-id") ?? string.Empty;
            var groupId = node.GetAttribute("data-rail-group-id") ?? string.Empty;
            var bounds = node.BoundingRect;
            if (!string.IsNullOrEmpty(projectId) && string.IsNullOrEmpty(groupId) && bounds.Height > 0)
            {
                ungroupedSlots.Add((projectId, bounds));
            }

            return;
        }

        if (string.Equals(kind, "ungrouped", StringComparison.Ordinal))
        {
            ungroupedCard = node.BoundingRect;
        }

        var children = node.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            CollectRailSlotBounds(children[i], ungroupedSlots, groupSlots, ref ungroupedCard);
        }
    }

    private static void CollectGroupMemberBounds(Element node, string expectedGroupId, List<(string MemberId, Rect Bounds)> members)
    {
        var children = node.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (string.Equals(child.GetAttribute("data-rail-slot-kind"), "project", StringComparison.Ordinal)
                && string.Equals(child.GetAttribute("data-rail-group-id"), expectedGroupId, StringComparison.Ordinal))
            {
                var id = child.GetAttribute("data-rail-slot-id") ?? string.Empty;
                var bounds = child.BoundingRect;
                if (!string.IsNullOrEmpty(id) && bounds.Height > 0)
                {
                    members.Add((id, bounds));
                }

                continue;
            }

            CollectGroupMemberBounds(child, expectedGroupId, members);
        }
    }
}
