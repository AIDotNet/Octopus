using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

/// <summary>
/// Expandable project group folder/capsule rendered inside <see cref="AwProjectRailView"/>.
/// Shows a 2x2 color/thumbnail preview square when collapsed and a tinted 40px capsule of child project chips when expanded.
/// 1:1 AwAUI counterpart of <c>ProjectGroupView</c>.
/// </summary>
public sealed class AwProjectGroupView : Component
{
    public AwProjectGroupItem? Group { get; set; }

    public IReadOnlyList<AwProjectChipItem> Members { get; set; } = [];

    public string? ActiveProjectId { get; set; }

    public Action<string>? OnToggleGroup { get; set; }

    public Action<string>? OnSelectProject { get; set; }

    public string? DraggingProjectId { get; set; }

    public AwRailDropPlan? DropPlan { get; set; }

    public Action<string, PointerEvent>? OnProjectPointerDown { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var group = Group;
        if (group is null)
        {
            return new Fragment([]);
        }

        var hasActive = Members.Any(m => string.Equals(m.Id, ActiveProjectId, StringComparison.Ordinal));
        var countText = Members.Count == 1
            ? AppLangResources.Get(AppLangResourceKind.GroupProjectCountOne)
            : AppLangResources.Format(AppLangResourceKind.GroupProjectCount, Members.Count);
        var tip = $"{group.Name} · {countText}";

        var groupDropKind = DropPlan is { } plan
            && string.Equals(plan.TargetGroupId, group.Id, StringComparison.Ordinal)
            && string.IsNullOrEmpty(plan.TargetProjectId)
                ? plan.Kind
                : AwRailDropKind.None;

        if (!group.IsExpanded)
        {
            var tiles = new NodeList();
            for (var i = 0; i < 4; i++)
            {
                if (i < Members.Count)
                {
                    var member = Members[i];
                    var thumb = AwSidebarStyles.TryLoadIconImage(member.IconImagePath, member.Id);
                    if (thumb is not null)
                    {
                        tiles.Add(new Div
                        {
                            Class = "octopus-rail-group-preview-cell",
                            Children =
                            [
                                new Image
                                {
                                    Source = thumb,
                                    Alt = member.Name,
                                    Class = "octopus-rail-chip-img",
                                },
                            ],
                        });
                    }
                    else
                    {
                        // 1:1 with Avalonia ProjectGroupView: clean solid color swatches (no illegible micro-letters inside 8x8 tiles).
                        tiles.Add(new Div
                        {
                            Class = "octopus-rail-group-preview-cell",
                            Style = $"background-color:{member.BackgroundHex};",
                        });
                    }
                }
                else
                {
                    tiles.Add(new Div
                    {
                        Class = "octopus-rail-group-preview-cell",
                        Style = "background-color:#8080882E;",
                    });
                }
            }

            var folderBg = AwSidebarStyles.WithAlpha(group.TintHex, 0.26);
            var folderBorder = AwSidebarStyles.WithAlpha(group.TintHex, 0.58);

            var folder = new Div
            {
                Class = hasActive ? "octopus-rail-tile active" : "octopus-rail-tile inactive",
                Style = $"background-color:{folderBg};",
                OnClick = _ => OnToggleGroup?.Invoke(group.Id),
                Children =
                [
                    new Div
                    {
                        Class = "octopus-rail-group-preview-grid",
                        Children = tiles,
                    },
                ],
            };
            folder.Attributes["data-project-group"] = group.Id;
            folder.Attributes["title"] = tip;
            folder.Attributes["aria-label"] = tip;

            var slotChildren = new NodeList();
            if (groupDropKind == AwRailDropKind.InsertBefore)
            {
                var beforeLine = new Div { Class = "octopus-rail-drop-line before" };
                beforeLine.Attributes["data-drop-mark"] = "before";
                slotChildren.Add(beforeLine);
            }
            else if (groupDropKind == AwRailDropKind.InsertAfter)
            {
                var afterLine = new Div { Class = "octopus-rail-drop-line after" };
                afterLine.Attributes["data-drop-mark"] = "after";
                slotChildren.Add(afterLine);
            }
            else if (groupDropKind == AwRailDropKind.MoveIntoGroup)
            {
                var dropRing = new Div { Class = "octopus-rail-drop-ring" };
                dropRing.Attributes["data-drop-mark"] = "into-group";
                slotChildren.Add(dropRing);
            }

            if (hasActive)
            {
                slotChildren.Add(new Div { Class = "octopus-rail-slot-ring active" });
            }
            else
            {
                slotChildren.Add(new Div
                {
                    Class = "octopus-rail-slot-ring",
                    Style = $"border:1px solid {folderBorder};",
                });
            }

            slotChildren.Add(folder);

            var groupActivity = AggregateActivity(Members);
            if (groupActivity != AwSessionActivity.Idle)
            {
                slotChildren.Add(AwProjectRailView.BuildChipActivityBadge(groupActivity));
            }

            var slot = new Div
            {
                Class = "octopus-rail-slot",
                Children = slotChildren,
            };
            slot.Attributes["data-rail-slot-kind"] = "group";
            slot.Attributes["data-rail-slot-id"] = group.Id;
            slot.Attributes["data-expanded"] = "false";
            if (hasActive)
            {
                slot.Attributes["data-rail-pill-target"] = "group:" + group.Id;
            }

            return slot;
        }

        var capsuleBg = AwSidebarStyles.WithAlpha(group.TintHex, 0.14);
        var capsuleBorder = AwSidebarStyles.WithAlpha(group.TintHex, 0.52);

        var headerBtn = new Div
        {
            Class = "octopus-rail-group-header",
            OnClick = _ => OnToggleGroup?.Invoke(group.Id),
            Children = [new Svg(ArcIcons.FolderOpen) { Style = $"width:var(--octopus-project-chip-icon-size, 14px);height:var(--octopus-project-chip-icon-size, 14px);color:{group.TintHex};" }],
        };
        headerBtn.Attributes["data-rail-group-header"] = group.Id;
        headerBtn.Attributes["title"] = tip;
        headerBtn.Attributes["aria-label"] = tip;

        var capsuleChildren = new NodeList { headerBtn };
        foreach (var member in Members)
        {
            var isMemberActive = string.Equals(member.Id, ActiveProjectId, StringComparison.Ordinal);
            var isMemberDragging = string.Equals(member.Id, DraggingProjectId, StringComparison.Ordinal);
            var memberDropKind = DropPlan is { } memberPlan
                && string.Equals(memberPlan.TargetProjectId, member.Id, StringComparison.Ordinal)
                    ? memberPlan.Kind
                    : AwRailDropKind.None;
            capsuleChildren.Add(AwProjectRailView.BuildProjectSlot(
                member,
                isMemberActive,
                OnSelectProject,
                isMemberDragging,
                memberDropKind,
                OnProjectPointerDown));
        }

        if (groupDropKind == AwRailDropKind.MoveIntoGroup)
        {
            var dropRing = new Div { Class = "octopus-rail-drop-ring group-capsule" };
            dropRing.Attributes["data-drop-mark"] = "into-group";
            capsuleChildren.Add(dropRing);
        }
        else if (groupDropKind == AwRailDropKind.InsertBefore)
        {
            var beforeLine = new Div { Class = "octopus-rail-drop-line before" };
            beforeLine.Attributes["data-drop-mark"] = "before";
            capsuleChildren.Add(beforeLine);
        }
        else if (groupDropKind == AwRailDropKind.InsertAfter)
        {
            var afterLine = new Div { Class = "octopus-rail-drop-line after" };
            afterLine.Attributes["data-drop-mark"] = "after";
            capsuleChildren.Add(afterLine);
        }

        var capsule = new Div
        {
            Class = "octopus-rail-group-capsule",
            Style = $"background-color:{capsuleBg};border:1px solid {capsuleBorder};",
            Children = capsuleChildren,
        };
        capsule.Attributes["data-project-group"] = group.Id;
        capsule.Attributes["data-rail-slot-kind"] = "group";
        capsule.Attributes["data-rail-slot-id"] = group.Id;
        capsule.Attributes["data-expanded"] = "true";
        return capsule;
    }

    private static AwSessionActivity AggregateActivity(IReadOnlyList<AwProjectChipItem> members)
    {
        var hasError = false;
        var hasWorking = false;
        var hasDone = false;
        foreach (var m in members)
        {
            switch (m.Activity)
            {
                case AwSessionActivity.Waiting:
                    return AwSessionActivity.Waiting;
                case AwSessionActivity.Error:
                    hasError = true;
                    break;
                case AwSessionActivity.Working:
                    hasWorking = true;
                    break;
                case AwSessionActivity.Done:
                    hasDone = true;
                    break;
            }
        }

        if (hasError)
        {
            return AwSessionActivity.Error;
        }

        if (hasWorking)
        {
            return AwSessionActivity.Working;
        }

        return hasDone ? AwSessionActivity.Done : AwSessionActivity.Idle;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectGroupView o
        && Equals(o.Group, Group)
        && ReferenceEquals(o.Members, Members)
        && string.Equals(o.ActiveProjectId, ActiveProjectId, StringComparison.Ordinal)
        && string.Equals(o.DraggingProjectId, DraggingProjectId, StringComparison.Ordinal)
        && Equals(o.DropPlan, DropPlan);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectGroupView)other;
        Group = o.Group;
        Members = o.Members;
        ActiveProjectId = o.ActiveProjectId;
        OnToggleGroup = o.OnToggleGroup;
        OnSelectProject = o.OnSelectProject;
        DraggingProjectId = o.DraggingProjectId;
        DropPlan = o.DropPlan;
        OnProjectPointerDown = o.OnProjectPointerDown;
    }
}
