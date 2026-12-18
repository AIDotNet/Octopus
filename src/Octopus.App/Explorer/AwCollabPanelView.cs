using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>CollabDiagnosticsView</c>: header with Fan-Out + Refresh actions, 3-column runtime
/// counter strip (Running / Pending / Wakeups), and empty state or live approvals/batches/tasks cards.
/// </summary>
public sealed class AwCollabPanelView : Component
{
    public AwCollabPanelState State { get; set; } = new();

    public Action? OnOpenFanOut { get; set; }

    public Action? OnOpenConvergence { get; set; }

    public Action? OnRefresh { get; set; }

    public Action<AwCollabApprovalRow, bool>? OnApprovalDecision { get; set; }

    public Action<AwCollabTaskRow>? OnFocusTask { get; set; }

    public Action<AwCollabTaskRow>? OnCancelTask { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var refreshTip = AppLangResources.Get(AppLangResourceKind.CollabDiagRefreshTip);

        var headerActions = new NodeList();
        if (State.CanOpenFanOut)
        {
            headerActions.Add(new Div
            {
                Class = "octopus-explorer-tab-btn",
                Style = "height: 22px; min-height: 22px; padding: 0 6px; font-size: 11px;",
                OnClick = _ => OnOpenFanOut?.Invoke(),
                Children =
                {
                    new Icon { Document = AwExplorerIcons.GitFork, Size = "12px" },
                    new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagOpenFanOut)),
                },
            });
        }

        if (State.CanOpenConvergence)
        {
            headerActions.Add(new Div
            {
                Class = "octopus-explorer-tab-btn",
                Style = "height: 22px; min-height: 22px; padding: 0 6px; font-size: 11px;",
                OnClick = _ => OnOpenConvergence?.Invoke(),
                Children =
                {
                    new Icon { Document = AwExplorerIcons.GitMerge, Size = "12px" },
                    new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagOpenConvergence)),
                },
            });
        }

        headerActions.Add(new Div
        {
            Class = "octopus-explorer-icon-btn",
            Attributes = { ["title"] = refreshTip, ["aria-label"] = refreshTip },
            OnClick = _ => OnRefresh?.Invoke(),
            Children = [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
        });

        var header = new Div
        {
            Class = "octopus-explorer-header",
            Children =
            {
                new Span
                {
                    Class = "octopus-explorer-caption",
                    Style = "flex: 1;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagHeader)) },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 3px; flex-shrink: 0;",
                    Children = headerActions,
                },
            },
        };

        var metricsStrip = new Div
        {
            Class = "octopus-collab-metrics",
            Attributes = { ["data-slot"] = "collab-metrics-strip" },
            Children =
            {
                BuildMetricColumn(AppLangResources.Get(AppLangResourceKind.CollabDiagActiveTasks), State.ActiveTaskCount),
                BuildMetricColumn(AppLangResources.Get(AppLangResourceKind.CollabDiagPendingDeliveries), State.PendingExpectationCount),
                BuildMetricColumn(AppLangResources.Get(AppLangResourceKind.CollabDiagActiveWakeups), State.ActiveWakeupCount),
            },
        };

        Node content;
        if (State.IsEmpty)
        {
            content = new Div
            {
                Class = "octopus-ex-empty-wrap",
                Attributes = { ["data-slot"] = "collab-empty-state" },
                Children =
                {
                    new Div
                    {
                        Class = "octopus-ex-empty-icon",
                        Children = { new Icon { Document = ArcIcons.Layers, Size = "18px" } },
                    },
                    new Span
                    {
                        Class = "octopus-ex-empty-title",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagEmptyTitle)) },
                    },
                    new Span
                    {
                        Class = "octopus-ex-empty-desc",
                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagEmptyDesc)) },
                    },
                },
            };
        }
        else
        {
            var sections = new NodeList();
            if (State.PendingApprovals.Count > 0)
            {
                sections.Add(BuildApprovalsSection());
            }

            if (State.Batches.Count > 0)
            {
                sections.Add(BuildBatchesSection());
            }

            if (State.StandaloneTasks.Count > 0)
            {
                sections.Add(BuildStandaloneTasksSection());
            }

            content = new ScrollArea
            {
                Orientation = ScrollOrientation.Vertical,
                ShowFadeMask = false,
                Class = "flex-1 min-h-0",
                Children = new NodeList
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: column; gap: 10px; padding: 8px;",
                        Children = sections,
                    },
                },
            };
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "collab-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children = { header, metricsStrip, content },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwCollabPanelView)other;
        State = o.State;
        OnOpenFanOut = o.OnOpenFanOut;
        OnOpenConvergence = o.OnOpenConvergence;
        OnRefresh = o.OnRefresh;
        OnApprovalDecision = o.OnApprovalDecision;
        OnFocusTask = o.OnFocusTask;
        OnCancelTask = o.OnCancelTask;
    }

    private static Node BuildMetricColumn(string label, int count) => new Div
    {
        Class = "octopus-collab-metric-col",
        Children =
        {
            new Span
            {
                Class = "octopus-explorer-hint",
                Children = { new Text(label) },
            },
            new Span
            {
                Style = "font-size: 13px; font-weight: 600; color: var(--arc-foreground);",
                Children = { new Text(count.ToString(CultureInfo.InvariantCulture)) },
            },
        },
    };

    private Node BuildApprovalsSection()
    {
        var cards = new NodeList
        {
            new Span
            {
                Class = "octopus-explorer-caption",
                Children = { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagApprovalsSection)) },
            },
        };

        foreach (var approval in State.PendingApprovals)
        {
            var captured = approval;
            cards.Add(new Div
            {
                Key = approval.Id,
                Class = "octopus-collab-card",
                Style = "border-color: var(--arc-warning);",
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                        Children =
                        {
                            new Span
                            {
                                Class = "octopus-tree-name",
                                Style = "font-weight: 600;",
                                Children = { new Text(approval.ChildTitle) },
                            },
                            new Badge
                            {
                                Variant = BadgeVariant.Warning,
                                Children = new NodeList { new Text(approval.ChildAgentId) },
                            },
                        },
                    },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(approval.Detail) },
                    },
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; gap: 6px;",
                        Children =
                        {
                            new ArcButton
                            {
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                OnClick = _ => OnApprovalDecision?.Invoke(captured, true),
                                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagAllow)) },
                            },
                            new ArcButton
                            {
                                Variant = ButtonVariant.Secondary,
                                Size = ControlSize.Small,
                                OnClick = _ => OnApprovalDecision?.Invoke(captured, false),
                                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagDeny)) },
                            },
                        },
                    },
                },
            });
        }

        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
            Children = cards,
        };
    }

    private Node BuildBatchesSection()
    {
        var cards = new NodeList
        {
            new Span
            {
                Class = "octopus-explorer-caption",
                Children = { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagBatchesSection)) },
            },
        };

        foreach (var batch in State.Batches)
        {
            var memberCards = new NodeList();
            foreach (var member in batch.Members)
            {
                memberCards.Add(BuildTaskCard(member));
            }

            cards.Add(new Div
            {
                Key = batch.BatchId,
                Class = "octopus-collab-card",
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                        Children =
                        {
                            new Span
                            {
                                Class = "octopus-tree-name",
                                Style = "font-weight: 600;",
                                Children = { new Text(batch.Title) },
                            },
                            new Span { Class = "octopus-ex-chip", Children = { new Text(batch.StateLabel) } },
                        },
                    },
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; flex-wrap: wrap; gap: 4px;",
                        Children =
                        {
                            new Span { Class = "octopus-ex-chip", Children = { new Text(batch.ProgressText) } },
                            new Span { Class = "octopus-ex-chip", Children = { new Text(batch.JoinPolicyText) } },
                        },
                    },
                    new Div
                    {
                        Style = "display: flex; flex-direction: column; gap: 4px;",
                        Children = memberCards,
                    },
                },
            });
        }

        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
            Children = cards,
        };
    }

    private Node BuildStandaloneTasksSection()
    {
        var cards = new NodeList
        {
            new Span
            {
                Class = "octopus-explorer-caption",
                Children = { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagTasksSection)) },
            },
        };

        foreach (var task in State.StandaloneTasks)
        {
            cards.Add(BuildTaskCard(task));
        }

        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
            Children = cards,
        };
    }

    private Node BuildTaskCard(AwCollabTaskRow task)
    {
        var captured = task;
        var children = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children =
                {
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Style = "font-weight: 500;",
                        Children = { new Text(task.Title) },
                    },
                    new Span { Class = "octopus-ex-chip", Children = { new Text(task.StatusLabel) } },
                },
            },
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 5px;",
                Children = { new Span { Class = "octopus-ex-chip", Children = { new Text(task.AgentId) } } },
            },
        };

        if (!string.IsNullOrWhiteSpace(task.SummaryPreview))
        {
            children.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Children = { new Text(task.SummaryPreview!) },
            });
        }

        if (task.CanFocus || task.CanCancel)
        {
            var actions = new NodeList();
            if (task.CanFocus)
            {
                actions.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnFocusTask?.Invoke(captured),
                    Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagFocusSession)) },
                });
            }

            if (task.CanCancel)
            {
                actions.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnCancelTask?.Invoke(captured),
                    Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagCancelTask)) },
                });
            }

            children.Add(new Div
            {
                Style = "display: flex; flex-direction: row; gap: 4px;",
                Children = actions,
            });
        }

        return new Div
        {
            Key = task.TaskId,
            Class = "octopus-collab-card",
            Style = "background-color: var(--arc-surface-muted); padding: 6px 8px;",
            Children = children,
        };
    }
}
