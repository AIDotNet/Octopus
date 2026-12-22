using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Projects;

namespace Octopus.App.Sidebar;

/// <summary>
/// Compact 24px/28px sidebar session row supporting Agent (<see cref="AgentIcon"/> 15px SVG logo),
/// Terminal (<c>SquareTerminal</c> 14px), File, Plugin, and WebPreview kinds, full-width ellipsis title
/// (zero horizontal space reserved for hover actions), Calm Activity Indicators (PulseDot / ShimmerBar),
/// overlay hover-revealed popout &amp; close actions, progressive Line 2 metadata, spawned child rows,
/// and nested <see cref="AwSubagentListView"/>.
/// 1:1 AwAUI counterpart of <c>ItemRowView</c>.
/// </summary>
public sealed class AwItemRowView : Component
{
    private bool _isSpawnedExpanded;

    public AwSessionRowItem? Item { get; set; }

    public AwSidebarState? State { get; set; }

    public bool IsActive { get; set; }

    public bool IsSubagentsExpanded { get; set; }

    public bool IsFinishedSubagentsExpanded { get; set; }

    /// <summary>True for top-level session rows (false for nested spawned child rows).</summary>
    public bool IsTopLevel { get; set; } = true;

    /// <summary>True when this row participates in drag-and-drop reordering and should reveal a hover drag grip.</summary>
    public bool CanReorder { get; set; }

    /// <summary>True while this row is actively lifted and dragged.</summary>
    public bool IsDragging { get; set; }

    /// <summary>Optional guard invoked before activating the row on click (suppresses stray clicks after drag release).</summary>
    public Func<bool>? ShouldSuppressClick { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var item = Item;
        if (item is null)
        {
            return new Fragment([]);
        }

        var hasMeta = !string.IsNullOrWhiteSpace(item.HostBadge)
            || !string.IsNullOrWhiteSpace(item.BranchLabel)
            || !string.IsNullOrWhiteSpace(item.OriginText)
            || !string.IsNullOrWhiteSpace(item.SyncStatusText);

        var rowClass = "octopus-session-row octopus-session-row-compact";
        if (hasMeta)
        {
            rowClass += " twoline";
        }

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
            ProjectItemKind.Terminal => new Svg(AwSidebarStyles.SquareTerminalIcon) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);flex-shrink:0;" },
            ProjectItemKind.File => new Svg(ArcIcons.FileText) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);flex-shrink:0;" },
            ProjectItemKind.Plugin => new Svg(ArcIcons.LayoutGrid) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);flex-shrink:0;" },
            _ => new Svg(ArcIcons.Globe) { Style = "width:14px;height:14px;color:var(--arc-text-secondary);flex-shrink:0;" },
        };

        var showSubagents = IsSubagentsExpanded || State?.AreSubagentsExpanded(item.Id) == true;
        var statusNodes = new NodeList();
        if (item.Subagents is { Count: > 0 } subagents)
        {
            var runningCount = subagents.Count(static s => s.Status == AwSubagentStatus.Running);
            var chevronClass = showSubagents ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron";
            var pill = new Div
            {
                Style = "display:inline-flex;align-items:center;gap:3px;height:17px;padding:0 5px;border-radius:999px;background-color:var(--arc-surface-muted);border:1px solid var(--arc-border-subtle);font-family:var(--arc-font-mono);font-size:10px;font-weight:600;color:var(--arc-text-secondary);cursor:pointer;flex-shrink:0;",
                OnClick = e =>
                {
                    if (AwSidebarStyles.IsContextMenuGesture(e))
                    {
                        return;
                    }

                    e.StopPropagation();
                    State?.ToggleSubagentsExpanded(item.Id);
                },
                Children =
                [
                    new Svg(AwSidebarStyles.BotIcon)
                    {
                        Style = runningCount > 0
                            ? "width:10px;height:10px;color:var(--arc-accent-strong);"
                            : "width:10px;height:10px;color:var(--arc-success);",
                    },
                    new Text(string.Create(CultureInfo.InvariantCulture, $"{subagents.Count - runningCount}/{subagents.Count}")),
                    new Div
                    {
                        Class = chevronClass,
                        Children = [new Svg(ArcIcons.ChevronDown) { Style = "width:10px;height:10px;color:var(--arc-text-muted);" }],
                    },
                ],
            };
            pill.Attributes["data-slot"] = "session-subagents-toggle";
            statusNodes.Add(pill);
        }

        if (!string.IsNullOrWhiteSpace(item.DecorationBadge))
        {
            var decColor = item.DecorationColor?.Trim().ToLowerInvariant() switch
            {
                "danger" or "error" => "var(--arc-danger)",
                "warning" or "warn" => "var(--arc-warning)",
                "success" => "var(--arc-success)",
                "accent" or "info" => "var(--arc-accent)",
                _ => "var(--arc-text-secondary)",
            };
            var decPill = new Span
            {
                Attributes =
                {
                    ["data-slot"] = "plugin-item-decoration",
                },
                Style = $"display:inline-flex;align-items:center;height:16px;padding:0 5px;border-radius:999px;background-color:var(--arc-surface-muted);border:1px solid {decColor};font-family:var(--arc-font-mono);font-size:10px;font-weight:600;color:{decColor};flex-shrink:0;",
                Children = { new Text(item.DecorationBadge) },
            };
            if (!string.IsNullOrWhiteSpace(item.DecorationTooltip))
            {
                statusNodes.Add(new Tooltip
                {
                    Content = item.DecorationTooltip,
                    Children = new NodeList { decPill },
                });
            }
            else
            {
                statusNodes.Add(decPill);
            }
        }

        if (!string.IsNullOrWhiteSpace(item.ModelName))
        {
            statusNodes.Add(new Text(item.ModelName)
            {
                Style = "font-size:10.5px;color:var(--arc-text-muted);max-width:64px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
            });
        }

        // Attention-tiered Calm Activity Indicators
        switch (item.Activity)
        {
            case AwSessionActivity.Working:
                statusNodes.Add(IsActive
                    ? AwSidebarStyles.BuildCalmPulseDot(isWaiting: false)
                    : AwSidebarStyles.BuildCalmShimmerBar());
                break;
            case AwSessionActivity.Waiting:
                statusNodes.Add(AwSidebarStyles.BuildCalmPulseDot(isWaiting: true));
                break;
            case AwSessionActivity.Error:
                var errDot = new Div { Class = "octopus-status-dot danger" };
                errDot.Attributes["data-activity"] = "error";
                statusNodes.Add(errDot);
                break;
            case AwSessionActivity.Done:
                var doneDot = new Div { Class = "octopus-status-dot online" };
                doneDot.Attributes["data-activity"] = "done";
                statusNodes.Add(doneDot);
                break;
        }

        if (item.IsPinned)
        {
            statusNodes.Add(new Svg(ArcIcons.Pin) { Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;" });
        }

        var titleNode = new Text(item.Title) { Class = "octopus-session-row-title" };
        titleNode.Attributes["title"] = item.Title;

        var iconSlotChildren = new NodeList { iconNode };
        if (IsTopLevel && CanReorder)
        {
            var dragHandle = new Div
            {
                Class = "octopus-item-drag-handle",
                Children = [new Svg(AwSidebarStyles.GripVerticalIcon) { Style = "width:12px;height:12px;" }],
            };
            dragHandle.Attributes["data-slot"] = "session-drag-handle";
            dragHandle.Attributes["title"] = AppLangResources.Get(AppLangResourceKind.DragToReorder);
            iconSlotChildren.Add(dragHandle);
        }

        var iconSlot = new Div
        {
            Class = "octopus-session-icon-slot",
            Children = iconSlotChildren,
        };

        var line1Children = new NodeList { iconSlot, titleNode };
        if (statusNodes.Count > 0)
        {
            line1Children.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;",
                Children = statusNodes,
            });
        }

        var line1 = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;width:100%;",
            Children = line1Children,
        };

        var rowChildren = new NodeList { line1 };

        // Progressive Line 2 metadata (host / branch / origin / sync)
        if (hasMeta)
        {
            var metaNodes = new NodeList();
            if (!string.IsNullOrWhiteSpace(item.HostBadge))
            {
                metaNodes.Add(new Text(item.HostBadge)
                {
                    Style = item.IsCloudHost
                        ? "font-size:10px;font-weight:600;color:var(--octopus-cloud-foreground);white-space:nowrap;"
                        : "font-size:10px;font-weight:600;color:var(--arc-accent-strong);white-space:nowrap;",
                });
            }

            if (!string.IsNullOrWhiteSpace(item.BranchLabel))
            {
                metaNodes.Add(new Text(item.BranchLabel)
                {
                    Style = "font-size:10px;font-family:var(--arc-font-mono);color:var(--arc-text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                });
            }

            if (!string.IsNullOrWhiteSpace(item.OriginText))
            {
                metaNodes.Add(new Text(item.OriginText)
                {
                    Style = "font-size:10px;color:var(--arc-warning);white-space:nowrap;",
                });
            }

            if (!string.IsNullOrWhiteSpace(item.SyncStatusText))
            {
                metaNodes.Add(new Text(item.SyncStatusText)
                {
                    Style = "font-size:10px;color:var(--arc-text-muted);white-space:nowrap;",
                });
            }

            rowChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding-left:21px;min-width:0;overflow:hidden;",
                Children = metaNodes,
            });
        }

        // Overlay hover-revealed action buttons (popout + close "x"): zero permanent horizontal reservation at rest
        var popoutBtn = new Div
        {
            Class = item.IsDetached ? "octopus-row-action-btn detached" : "octopus-row-action-btn",
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e))
                {
                    return;
                }

                e.StopPropagation();
                State?.RequestPopout(item);
            },
            Children = [new Svg(ArcIcons.ExternalLink) { Style = "width:11px;height:11px;" }],
        };
        popoutBtn.Attributes["data-slot"] = "session-row-popout";

        var closeLabel = AppLangResources.Get(AppLangResourceKind.CloseItem);
        var closeBtn = new Div
        {
            Class = "octopus-row-action-btn close",
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e))
                {
                    return;
                }

                e.StopPropagation();
                State?.CloseSession(item);
            },
            Children = [new Svg(ArcIcons.X) { Style = "width:11px;height:11px;" }],
        };
        closeBtn.Attributes["data-slot"] = "session-row-close";
        closeBtn.Attributes["title"] = closeLabel;
        closeBtn.Attributes["aria-label"] = closeLabel;

        rowChildren.Add(new Div
        {
            Class = item.IsDetached ? "octopus-row-hover-actions always-visible" : "octopus-row-hover-actions",
            Children = [popoutBtn, closeBtn],
        });

        var row = new Div
        {
            Class = rowClass,
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e) || ShouldSuppressClick?.Invoke() == true)
                {
                    return;
                }

                State?.ActivateSession(item);
            },
            OnDoubleClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e) || ShouldSuppressClick?.Invoke() == true)
                {
                    return;
                }

                e.StopPropagation();
                State?.RequestRenameSession(item);
            },
            Children = rowChildren,
        };
        row.Attributes["data-session-row"] = item.Id;
        if (IsTopLevel)
        {
            row.Attributes["data-session-top-row"] = item.Id;
        }

        Node rowNode = State is null
            ? row
            : new ContextMenu
            {
                Key = $"session-ctx-{item.Id}",
                Items = BuildSessionContextMenuItems(State, item),
                Children = [row],
            };

        var wrapperChildren = new NodeList { rowNode };

        if (item.SpawnedChildren is { Count: > 0 } children)
        {
            var hasWaitingChild = children.Any(static c => c.Activity == AwSessionActivity.Waiting);
            var toggleChildren = new NodeList
            {
                new Svg(_isSpawnedExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight)
                {
                    Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;",
                },
                new Text(string.Create(CultureInfo.InvariantCulture, $"{children.Count}"))
                {
                    Style = "font-size:10px;color:var(--arc-text-muted);font-weight:500;",
                },
            };
            if (hasWaitingChild)
            {
                toggleChildren.Add(new Div
                {
                    Style = "width:5px;height:5px;border-radius:999px;background-color:var(--arc-warning);flex-shrink:0;",
                });
            }

            var togglePill = new Div
            {
                Style = "display:inline-flex;flex-direction:row;align-items:center;gap:3px;align-self:flex-start;margin-left:20px;padding:1px 6px;border-radius:999px;cursor:pointer;background:var(--arc-surface-subtle,transparent);border:1px solid var(--arc-border-subtle);",
                OnClick = e =>
                {
                    e.StopPropagation();
                    _isSpawnedExpanded = !_isSpawnedExpanded;
                    Invalidate();
                },
                Children = toggleChildren,
            };
            togglePill.Attributes["data-slot"] = "session-spawned-toggle";
            togglePill.Attributes["aria-expanded"] = _isSpawnedExpanded ? "true" : "false";
            wrapperChildren.Add(togglePill);

            if (_isSpawnedExpanded)
            {
                var childNodes = new NodeList();
                foreach (var child in children)
                {
                    childNodes.Add(new AwItemRowView
                    {
                        Key = $"session-child-{child.Id}",
                        Item = child,
                        State = State,
                        IsActive = string.Equals(State?.ActiveSessionId, child.Id, StringComparison.Ordinal),
                        IsSubagentsExpanded = State?.AreSubagentsExpanded(child.Id) == true,
                        IsFinishedSubagentsExpanded = State?.AreFinishedSubagentsExpanded(child.Id) == true,
                        IsTopLevel = false,
                        CanReorder = false,
                    });
                }

                wrapperChildren.Add(new Div
                {
                    Style = "display:flex;flex-direction:column;gap:1px;margin-left:14px;padding-left:6px;border-left:1px solid var(--arc-border-subtle);",
                    Children = childNodes,
                });
            }
        }

        if (item.Subagents is { Count: > 0 } subs && showSubagents)
        {
            wrapperChildren.Add(new AwSubagentListView
            {
                Subagents = subs,
                IsFinishedExpanded = IsFinishedSubagentsExpanded || State?.AreFinishedSubagentsExpanded(item.Id) == true,
                OnToggleFinished = () => State?.ToggleFinishedSubagentsExpanded(item.Id),
                OnActivateSubagent = subagent => State?.ActivateSubagent(item, subagent),
            });
        }

        if (!IsTopLevel)
        {
            return new Div
            {
                Style = "display:flex;flex-direction:column;gap:1px;",
                Children = wrapperChildren,
            };
        }

        var liftBackdrop = new Div { Class = "octopus-item-lift-backdrop" };
        liftBackdrop.Attributes["data-slot"] = "session-lift-backdrop";

        var content = new Div
        {
            Class = "octopus-session-row-content",
            Children = wrapperChildren,
        };

        var root = new Div
        {
            Class = IsDragging ? "octopus-session-row-root dragging" : "octopus-session-row-root",
            Children = [liftBackdrop, content],
        };
        root.Attributes["data-session-drag-slot"] = item.Id;
        root.Attributes["data-draggable"] = CanReorder ? "true" : "false";
        if (IsDragging)
        {
            root.Attributes["data-dragging"] = "true";
        }

        return root;
    }

    private static IReadOnlyList<ArcMenuItem> BuildSessionContextMenuItems(AwSidebarState state, AwSessionRowItem item)
    {
        var canRestart = item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal;
        var items = new List<ArcMenuItem>
        {
            new(
                Id: "session-rename",
                Label: AppLangResources.Get(AppLangResourceKind.Rename),
                Icon: ArcIcons.Pencil,
                OnClick: () => state.RequestRenameSession(item)),
            new(
                Id: "session-close",
                Label: AppLangResources.Get(AppLangResourceKind.CloseItem),
                Icon: ArcIcons.X,
                OnClick: () => state.CloseSession(item)),
            new(
                Id: "session-restart",
                Label: AppLangResources.Get(AppLangResourceKind.Restart),
                Icon: ArcIcons.RotateCw,
                IsEnabled: canRestart,
                OnClick: () => state.RequestRestartSession(item)),
            new(
                Id: "session-popout",
                Label: AppLangResources.Get(item.IsDetached ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow),
                Icon: ArcIcons.ExternalLink,
                OnClick: () => state.RequestPopout(item)),
            ArcMenuItem.Separator("session-ctx-sep-dir"),
            new(
                Id: "session-reveal-dir",
                Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                Icon: ArcIcons.FolderOpen,
                OnClick: () => state.RequestRevealSessionDirectory(item)),
            new(
                Id: "session-copy-dir",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                Icon: ArcIcons.Copy,
                OnClick: () => state.RequestCopySessionDirectory(item)),
            ArcMenuItem.Separator("session-ctx-sep-order"),
            new(
                Id: "session-pin",
                Label: AppLangResources.Get(item.IsPinned ? AppLangResourceKind.UnpinItem : AppLangResourceKind.PinItem),
                Icon: item.IsPinned ? AwSidebarStyles.PinOffIcon : ArcIcons.Pin,
                OnClick: () => state.RequestSetSessionPinned(item.Id, !item.IsPinned)),
            new(
                Id: "session-move-top",
                Label: AppLangResources.Get(AppLangResourceKind.MoveItemToTop),
                Icon: ArcIcons.ArrowUp,
                OnClick: () => state.RequestMoveSessionToEdge(item.Id, toTop: true)),
            new(
                Id: "session-move-bottom",
                Label: AppLangResources.Get(AppLangResourceKind.MoveItemToBottom),
                Icon: ArcIcons.ArrowDown,
                OnClick: () => state.RequestMoveSessionToEdge(item.Id, toTop: false)),
        };

        if (state.ResolvePluginItemMenuItems?.Invoke(item) is { Count: > 0 } pluginItems)
        {
            items.Add(ArcMenuItem.Separator("session-ctx-sep-plugins"));
            items.AddRange(pluginItems);
        }

        return items;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwItemRowView o
        && Equals(o.Item, Item)
        && ReferenceEquals(o.State, State)
        && o.IsActive == IsActive
        && o.IsSubagentsExpanded == IsSubagentsExpanded
        && o.IsFinishedSubagentsExpanded == IsFinishedSubagentsExpanded
        && o.IsTopLevel == IsTopLevel
        && o.CanReorder == CanReorder
        && o.IsDragging == IsDragging
        && ReferenceEquals(o.ShouldSuppressClick, ShouldSuppressClick);

    protected override void AdoptProps(Component other)
    {
        var o = (AwItemRowView)other;
        Item = o.Item;
        State = o.State;
        IsActive = o.IsActive;
        IsSubagentsExpanded = o.IsSubagentsExpanded;
        IsFinishedSubagentsExpanded = o.IsFinishedSubagentsExpanded;
        IsTopLevel = o.IsTopLevel;
        CanReorder = o.CanReorder;
        IsDragging = o.IsDragging;
        ShouldSuppressClick = o.ShouldSuppressClick;
    }
}
