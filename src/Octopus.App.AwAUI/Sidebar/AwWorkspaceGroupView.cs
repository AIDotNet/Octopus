using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Git worktree / default workspace group header and nested session items inside <see cref="AwProjectPanelView"/>.
/// 1:1 AwAUI counterpart of <c>WorkspaceGroupView</c>.
/// </summary>
public sealed class AwWorkspaceGroupView : Component
{
    public AwWorkspaceGroupItem? Workspace { get; set; }

    public IReadOnlyList<AwSessionRowItem> Sessions { get; set; } = [];

    public AwSidebarState? State { get; set; }

    public bool IsExpanded { get; set; } = true;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        var workspace = Workspace;
        if (workspace is null)
        {
            return new Fragment([]);
        }

        var isExpanded = IsExpanded;
        var headerLine1 = new NodeList
        {
            new Svg(workspace.IsDefault ? ArcIcons.Folder : ArcIcons.GitBranch)
            {
                Style = workspace.IsDefault
                    ? "width:13px;height:13px;color:var(--arc-text-muted);flex-shrink:0;"
                    : "width:13px;height:13px;color:var(--arc-accent-strong);flex-shrink:0;",
            },
            new Text(workspace.DisplayName)
            {
                Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);flex:1;min-width:0;",
            },
        };

        if (workspace.IsPinned)
        {
            headerLine1.Add(new Svg(ArcIcons.Pin) { Style = "width:11px;height:11px;color:var(--arc-text-muted);" });
        }

        if (!string.IsNullOrWhiteSpace(workspace.TaskKey))
        {
            headerLine1.Add(new Badge
            {
                Variant = BadgeVariant.Accent,
                Children = [new Text(workspace.TaskKey)],
            });
        }

        headerLine1.Add(new Svg(isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight)
        {
            Style = "width:12px;height:12px;color:var(--arc-text-muted);",
        });

        var headerRows = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;width:100%;",
                Children = headerLine1,
            },
        };

        var hasSubline = !string.IsNullOrWhiteSpace(workspace.DeviceName)
            || !string.IsNullOrWhiteSpace(workspace.OriginBadge)
            || !string.IsNullOrWhiteSpace(workspace.SyncBadge)
            || !string.IsNullOrWhiteSpace(workspace.SandboxBadge);
        if (hasSubline)
        {
            var meta = new NodeList();
            if (!string.IsNullOrWhiteSpace(workspace.DeviceName))
            {
                meta.Add(new Text(workspace.DeviceName)
                {
                    Style = workspace.IsDeviceCloud
                        ? "font-size:10px;font-weight:600;color:var(--octopus-cloud-foreground);"
                        : "font-size:10px;font-weight:600;color:var(--arc-accent-strong);",
                });
            }

            if (!string.IsNullOrWhiteSpace(workspace.OriginBadge))
            {
                meta.Add(new Text(workspace.OriginBadge) { Style = "font-size:10px;color:var(--arc-warning);" });
            }

            if (!string.IsNullOrWhiteSpace(workspace.SyncBadge))
            {
                meta.Add(new Text(workspace.SyncBadge) { Style = "font-size:10px;color:var(--arc-text-secondary);" });
            }

            if (!string.IsNullOrWhiteSpace(workspace.SandboxBadge))
            {
                meta.Add(new Text(workspace.SandboxBadge) { Style = "font-size:10px;color:var(--arc-text-secondary);" });
            }

            headerRows.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;padding-left:18px;",
                Children = meta,
            });
        }

        var headerBar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;",
            Children =
            [
                new Div
                {
                    Class = "octopus-row",
                    Style = "flex-direction:column;align-items:stretch;flex:1;padding:4px 6px;gap:2px;",
                    OnClick = _ => State?.ToggleWorkspaceExpanded(workspace.Id),
                    Children = headerRows,
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State?.RequestNewSession(workspace.Id),
                    Children = [new Svg(ArcIcons.Plus) { Style = "width:12px;height:12px;" }],
                },
            ],
        };

        var groupChildren = new NodeList { headerBar };

        if (isExpanded)
        {
            var itemsList = new NodeList();
            if (Sessions.Count == 0)
            {
                itemsList.Add(new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceEmpty))
                {
                    Style = "font-size:11px;color:var(--arc-text-muted);padding:4px 8px;",
                });
            }
            else
            {
                foreach (var session in Sessions)
                {
                    itemsList.Add(new AwItemRowView
                    {
                        Item = session,
                        State = State,
                        IsActive = string.Equals(State?.ActiveSessionId, session.Id, StringComparison.Ordinal),
                        IsSubagentsExpanded = State?.AreSubagentsExpanded(session.Id) == true,
                        IsFinishedSubagentsExpanded = State?.AreFinishedSubagentsExpanded(session.Id) == true,
                    });
                }
            }

            groupChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:column;gap:2px;margin-left:10px;padding-left:6px;border-left:1px solid var(--arc-border-subtle);",
                Children = itemsList,
            });
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;",
            Children = groupChildren,
        };
        root.Attributes["data-workspace-group"] = workspace.Id;
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwWorkspaceGroupView o
        && Equals(o.Workspace, Workspace)
        && ReferenceEquals(o.Sessions, Sessions)
        && ReferenceEquals(o.State, State)
        && o.IsExpanded == IsExpanded;

    protected override void AdoptProps(Component other)
    {
        var o = (AwWorkspaceGroupView)other;
        Workspace = o.Workspace;
        Sessions = o.Sessions;
        State = o.State;
        IsExpanded = o.IsExpanded;
    }
}
