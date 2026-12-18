using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Shell;
using Octopus.Core.Projects;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Sidebar session row supporting Agent (<see cref="AgentIcon"/>), Terminal, File, Plugin, and WebPreview kinds,
/// activity badges, progressive Line 2 metadata (host, branch, origin, sync), popout &amp; close actions,
/// spawned child rows, and nested <see cref="AwSubagentListView"/>.
/// 1:1 AwAUI counterpart of <c>ItemRowView</c>.
/// </summary>
public sealed class AwItemRowView : Component
{
    public AwSessionRowItem? Item { get; set; }

    public AwSidebarState? State { get; set; }

    public bool IsActive { get; set; }

    public bool IsSubagentsExpanded { get; set; }

    public bool IsFinishedSubagentsExpanded { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        var item = Item;
        if (item is null)
        {
            return new Fragment([]);
        }

        var rowClass = "octopus-session-row";
        if (IsActive)
        {
            rowClass += " selected";
        }
        else if (item.Activity == AwSessionActivity.Waiting)
        {
            rowClass += " waiting";
        }

        Node iconNode = item.Kind switch
        {
            ProjectItemKind.Agent => new AgentIcon { AgentId = item.AgentId, AgentName = item.Title, Size = 15 },
            ProjectItemKind.Terminal => new Svg(ArcIcons.Terminal) { Style = "width:14px;height:14px;flex-shrink:0;" },
            ProjectItemKind.File => new Svg(ArcIcons.FileText) { Style = "width:14px;height:14px;flex-shrink:0;" },
            ProjectItemKind.Plugin => new Svg(ArcIcons.LayoutGrid) { Style = "width:14px;height:14px;flex-shrink:0;" },
            _ => new Svg(ArcIcons.Globe) { Style = "width:14px;height:14px;flex-shrink:0;" },
        };

        var statusNodes = new NodeList();
        if (item.Subagents is { Count: > 0 } subagents)
        {
            var runningCount = subagents.Count(static s => s.Status == AwSubagentStatus.Running);
            var pill = new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = e =>
                {
                    e.StopPropagation();
                    State?.ToggleSubagentsExpanded(item.Id);
                },
                Children =
                [
                    new Badge
                    {
                        Variant = runningCount > 0 ? BadgeVariant.Accent : BadgeVariant.Secondary,
                        Children = [new Text($"{subagents.Count - runningCount}/{subagents.Count}")],
                    },
                ],
            };
            statusNodes.Add(pill);
        }

        if (!string.IsNullOrWhiteSpace(item.ModelName))
        {
            statusNodes.Add(new Text(item.ModelName) { Style = "font-size:10.5px;color:var(--arc-text-muted);" });
        }

        if (item.Activity != AwSessionActivity.Idle)
        {
            var dotClass = item.Activity switch
            {
                AwSessionActivity.Working => "octopus-status-dot working",
                AwSessionActivity.Waiting => "octopus-status-dot waiting",
                AwSessionActivity.Error => "octopus-status-dot danger",
                _ => "octopus-status-dot online",
            };
            statusNodes.Add(new Div { Class = dotClass });
        }

        if (item.IsPinned)
        {
            statusNodes.Add(new Svg(ArcIcons.Pin) { Style = "width:11px;height:11px;color:var(--arc-text-muted);" });
        }

        statusNodes.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = e =>
            {
                e.StopPropagation();
                State?.RequestPopout(item);
            },
            Children = [new Svg(ArcIcons.ExternalLink) { Style = "width:11px;height:11px;" }],
        });

        statusNodes.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = e =>
            {
                e.StopPropagation();
                State?.CloseSession(item);
            },
            Children = [new Svg(ArcIcons.X) { Style = "width:11px;height:11px;" }],
        });

        var line1 = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;",
            Children =
            [
                iconNode,
                new Text(item.Title) { Style = "font-size:12.5px;flex:1;min-width:0;" },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;",
                    Children = statusNodes,
                },
            ],
        };

        var rowChildren = new NodeList { line1 };

        // Progressive Line 2 metadata (host / branch / origin / sync)
        var hasMeta = !string.IsNullOrWhiteSpace(item.HostBadge)
            || !string.IsNullOrWhiteSpace(item.BranchLabel)
            || !string.IsNullOrWhiteSpace(item.OriginText)
            || !string.IsNullOrWhiteSpace(item.SyncStatusText);
        if (hasMeta)
        {
            var metaNodes = new NodeList();
            if (!string.IsNullOrWhiteSpace(item.HostBadge))
            {
                metaNodes.Add(new Text(item.HostBadge)
                {
                    Style = item.IsCloudHost
                        ? "font-size:10px;font-weight:600;color:var(--octopus-cloud-foreground);"
                        : "font-size:10px;font-weight:600;color:var(--arc-accent-strong);",
                });
            }

            if (!string.IsNullOrWhiteSpace(item.BranchLabel))
            {
                metaNodes.Add(new Text(item.BranchLabel)
                {
                    Style = "font-size:10px;font-family:var(--arc-font-mono);color:var(--arc-text-secondary);",
                });
            }

            if (!string.IsNullOrWhiteSpace(item.OriginText))
            {
                metaNodes.Add(new Text(item.OriginText)
                {
                    Style = "font-size:10px;color:var(--arc-warning);",
                });
            }

            if (!string.IsNullOrWhiteSpace(item.SyncStatusText))
            {
                metaNodes.Add(new Text(item.SyncStatusText)
                {
                    Style = "font-size:10px;color:var(--arc-text-muted);",
                });
            }

            rowChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding-left:20px;",
                Children = metaNodes,
            });
        }

        var row = new Div
        {
            Class = rowClass,
            OnClick = _ => State?.ActivateSession(item),
            Children = rowChildren,
        };
        row.Attributes["data-session-row"] = item.Id;

        var wrapperChildren = new NodeList { row };

        if (item.SpawnedChildren is { Count: > 0 } children)
        {
            var childNodes = new NodeList();
            foreach (var child in children)
            {
                childNodes.Add(new AwItemRowView
                {
                    Item = child,
                    State = State,
                    IsActive = string.Equals(State?.ActiveSessionId, child.Id, StringComparison.Ordinal),
                    IsSubagentsExpanded = State?.AreSubagentsExpanded(child.Id) == true,
                    IsFinishedSubagentsExpanded = State?.AreFinishedSubagentsExpanded(child.Id) == true,
                });
            }

            wrapperChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:column;gap:2px;margin-left:14px;padding-left:6px;border-left:1px solid var(--arc-border-subtle);",
                Children = childNodes,
            });
        }

        var showSubagents = IsSubagentsExpanded || State?.AreSubagentsExpanded(item.Id) == true;
        if (item.Subagents is { Count: > 0 } subs && showSubagents)
        {
            wrapperChildren.Add(new AwSubagentListView
            {
                Subagents = subs,
                IsFinishedExpanded = IsFinishedSubagentsExpanded || State?.AreFinishedSubagentsExpanded(item.Id) == true,
                OnToggleFinished = () => State?.ToggleFinishedSubagentsExpanded(item.Id),
            });
        }

        return new Div
        {
            Style = "display:flex;flex-direction:column;gap:1px;",
            Children = wrapperChildren,
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is AwItemRowView o
        && Equals(o.Item, Item)
        && ReferenceEquals(o.State, State)
        && o.IsActive == IsActive
        && o.IsSubagentsExpanded == IsSubagentsExpanded
        && o.IsFinishedSubagentsExpanded == IsFinishedSubagentsExpanded;

    protected override void AdoptProps(Component other)
    {
        var o = (AwItemRowView)other;
        Item = o.Item;
        State = o.State;
        IsActive = o.IsActive;
        IsSubagentsExpanded = o.IsSubagentsExpanded;
        IsFinishedSubagentsExpanded = o.IsFinishedSubagentsExpanded;
    }
}
