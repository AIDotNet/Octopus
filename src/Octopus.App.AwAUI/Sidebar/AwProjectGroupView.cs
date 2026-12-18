using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Shell;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Expandable project group folder/capsule rendered inside <see cref="AwProjectRailView"/>.
/// Shows a 2x2 color preview square when collapsed and a tinted capsule of child project chips when expanded.
/// 1:1 AwAUI counterpart of <c>ProjectGroupView</c>.
/// </summary>
public sealed class AwProjectGroupView : Component
{
    public AwProjectGroupItem? Group { get; set; }

    public IReadOnlyList<AwProjectChipItem> Members { get; set; } = [];

    public string? ActiveProjectId { get; set; }

    public Action<string>? OnToggleGroup { get; set; }

    public Action<string>? OnSelectProject { get; set; }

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
        if (!group.IsExpanded)
        {
            var tiles = new NodeList();
            for (var i = 0; i < 4; i++)
            {
                var bg = i < Members.Count ? Members[i].BackgroundHex : "var(--arc-surface-muted)";
                tiles.Add(new Div
                {
                    Style = $"width:10px;height:10px;border-radius:3px;background-color:{bg};",
                });
            }

            var folder = new Div
            {
                Class = hasActive ? "octopus-rail-tile active" : "octopus-rail-tile inactive",
                OnClick = _ => OnToggleGroup?.Invoke(group.Id),
                Style = "padding:3px;",
                Children =
                [
                    new Div
                    {
                        Style = "display:flex;flex-wrap:wrap;width:22px;height:22px;gap:2px;align-items:center;justify-content:center;",
                        Children = tiles,
                    },
                ],
            };
            folder.Attributes["data-project-group"] = group.Id;
            folder.Attributes["title"] = group.Name;

            var slotChildren = new NodeList();
            if (hasActive)
            {
                slotChildren.Add(new Div { Class = "octopus-rail-active-pill" });
            }

            slotChildren.Add(folder);
            return new Div
            {
                Class = "octopus-rail-slot",
                Children = slotChildren,
            };
        }

        var capsuleChildren = new NodeList
        {
            new Div
            {
                Class = "octopus-row",
                Style = "width:30px;height:22px;justify-content:center;",
                OnClick = _ => OnToggleGroup?.Invoke(group.Id),
                Children = [new Svg(ArcIcons.FolderOpen) { Style = $"width:14px;height:14px;color:{group.TintHex};" }],
            },
        };

        foreach (var member in Members)
        {
            capsuleChildren.Add(AwProjectRailView.BuildProjectChip(member, string.Equals(member.Id, ActiveProjectId, StringComparison.Ordinal), OnSelectProject));
        }

        var capsule = new Div
        {
            Class = "octopus-rail-group-capsule",
            Children = capsuleChildren,
        };
        capsule.Attributes["data-project-group"] = group.Id;
        capsule.Attributes["data-expanded"] = "true";
        return capsule;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectGroupView o
        && Equals(o.Group, Group)
        && ReferenceEquals(o.Members, Members)
        && string.Equals(o.ActiveProjectId, ActiveProjectId, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectGroupView)other;
        Group = o.Group;
        Members = o.Members;
        ActiveProjectId = o.ActiveProjectId;
        OnToggleGroup = o.OnToggleGroup;
        OnSelectProject = o.OnSelectProject;
    }
}
