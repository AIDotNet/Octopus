using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Common.Icons;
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
                        Node miniInner;
                        if (member.Pixel is { } pixel)
                        {
                            miniInner = new PixelIconView { Icon = pixel, Size = 8, Foreground = Color.White };
                        }
                        else if (AwSidebarStyles.ResolveProjectLucideIcon(member.EffectiveLucideIconName) is { } lucideSvg)
                        {
                            miniInner = new Svg(lucideSvg) { Style = "width:7px;height:7px;color:#FFFFFF;flex-shrink:0;" };
                        }
                        else
                        {
                            miniInner = new Text(member.Initial)
                            {
                                Style = "font-size:7px;font-weight:700;line-height:1;color:#FFFFFF;",
                            };
                        }

                        tiles.Add(new Div
                        {
                            Class = "octopus-rail-group-preview-cell",
                            Style = $"background-color:{member.BackgroundHex};",
                            Children = [miniInner],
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
        headerBtn.Attributes["title"] = tip;
        headerBtn.Attributes["aria-label"] = tip;

        var capsuleChildren = new NodeList { headerBtn };
        foreach (var member in Members)
        {
            var isMemberActive = string.Equals(member.Id, ActiveProjectId, StringComparison.Ordinal);
            capsuleChildren.Add(AwProjectRailView.BuildProjectSlot(member, isMemberActive, OnSelectProject));
        }

        var capsule = new Div
        {
            Class = "octopus-rail-group-capsule",
            Style = $"background-color:{capsuleBg};border:1px solid {capsuleBorder};",
            Children = capsuleChildren,
        };
        capsule.Attributes["data-project-group"] = group.Id;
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
