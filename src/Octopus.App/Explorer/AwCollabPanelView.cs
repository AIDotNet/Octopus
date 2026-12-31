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
    public int RenderVersion { get; set; }

    public AwCollabPanelState State { get; set; } = new();

    public Action? OnOpenFanOut { get; set; }

    public Action? OnOpenConvergence { get; set; }

    public Action? OnRefresh { get; set; }

    public Action<AwCollabApprovalRow, bool>? OnApprovalDecision { get; set; }

    public Action<AwCollabTaskRow>? OnFocusTask { get; set; }

    public Action<AwCollabTaskRow>? OnCancelTask { get; set; }

    public Action<AwCollabTaskRow>? OnVerifyLane { get; set; }

    public Action<AwCollabTaskRow>? OnViewLaneDiff { get; set; }

    public Action<AwCollabTaskRow>? OnRequestLaneReview { get; set; }

    public Action<AwCollabBatchRow>? OnVerifyIntegration { get; set; }

    public Action<AwCollabBatchRow>? OnMergeVerifiedBatch { get; set; }

    public Action<bool>? OnToggleDiagnostics { get; set; }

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
                Style = "height: 22px; min-height: 22px; padding: 0 7px; font-size: 11px; gap: 4px;",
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
            var emptyChildren = new NodeList
            {
                new Div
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
                },
            };

            if (State.HasDiagnosticsSummary)
            {
                emptyChildren.Add(new Div
                {
                    Style = "padding: 0 8px 8px 8px;",
                    Children = { BuildDiagnosticsSection() },
                });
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
                        Style = "display: flex; flex-direction: column; gap: 8px;",
                        Children = emptyChildren,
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

            if (State.HasDiagnosticsSummary)
            {
                sections.Add(BuildDiagnosticsSection());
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

    protected override bool PropsEqual(Component other) =>
        other is AwCollabPanelView o
        && RenderVersion == o.RenderVersion
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        var o = (AwCollabPanelView)other;
        RenderVersion = o.RenderVersion;
        State = o.State;
        OnOpenFanOut = o.OnOpenFanOut;
        OnOpenConvergence = o.OnOpenConvergence;
        OnRefresh = o.OnRefresh;
        OnApprovalDecision = o.OnApprovalDecision;
        OnFocusTask = o.OnFocusTask;
        OnCancelTask = o.OnCancelTask;
        OnVerifyLane = o.OnVerifyLane;
        OnViewLaneDiff = o.OnViewLaneDiff;
        OnRequestLaneReview = o.OnRequestLaneReview;
        OnVerifyIntegration = o.OnVerifyIntegration;
        OnMergeVerifiedBatch = o.OnMergeVerifiedBatch;
        OnToggleDiagnostics = o.OnToggleDiagnostics;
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
                                Key = $"agent:{approval.Id}",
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
                                Key = $"allow:{approval.Id}",
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                OnClick = _ => OnApprovalDecision?.Invoke(captured, true),
                                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabDiagAllow)) },
                            },
                            new ArcButton
                            {
                                Key = $"deny:{approval.Id}",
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

            var capturedBatch = batch;
            var batchChildren = new NodeList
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
                    Children = BuildBatchMetaChips(batch),
                },
            };

            var showIntegrate = batch.CanVerifyIntegration && OnVerifyIntegration is not null;
            var showMerge = batch.CanMergeVerified && OnMergeVerifiedBatch is not null;
            if (showIntegrate || showMerge)
            {
                var batchActions = new NodeList();
                if (showIntegrate)
                {
                    batchActions.Add(new Div
                    {
                        Attributes = { ["data-slot"] = "collab-verify-integration-btn" },
                        Children =
                        {
                            new ArcButton
                            {
                                Key = $"integrate:{batch.BatchId}",
                                Variant = ButtonVariant.Secondary,
                                Size = ControlSize.Small,
                                OnClick = _ => OnVerifyIntegration?.Invoke(capturedBatch),
                                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabVerifyRunIntegration)) },
                            },
                        },
                    });
                }

                if (showMerge)
                {
                    batchActions.Add(new Div
                    {
                        Attributes = { ["data-slot"] = "collab-merge-verified-btn" },
                        Children =
                        {
                            new ArcButton
                            {
                                Key = $"merge:{batch.BatchId}",
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                OnClick = _ => OnMergeVerifiedBatch?.Invoke(capturedBatch),
                                Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabVerifyMerge)) },
                            },
                        },
                    });
                }

                batchChildren.Add(new Div
                {
                    Style = "display: flex; flex-direction: row; flex-wrap: wrap; gap: 4px;",
                    Children = batchActions,
                });
            }

            batchChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: column; gap: 4px;",
                Children = memberCards,
            });

            cards.Add(new Div
            {
                Key = batch.BatchId,
                Class = "octopus-collab-card",
                Children = batchChildren,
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
        var metaChips = new NodeList
        {
            new Span { Class = "octopus-ex-chip", Children = { new Text(task.AgentId) } },
        };

        if (task.VerificationStatusLabel is { Length: > 0 } verificationLabel && !string.IsNullOrWhiteSpace(verificationLabel))
        {
            metaChips.Add(new Span
            {
                Class = ResolveVerificationPillClass(task.VerificationBadgeKind),
                Attributes = { ["data-slot"] = "collab-task-verification-badge" },
                Children = { new Text(verificationLabel) },
            });
        }

        if (!string.IsNullOrWhiteSpace(task.DeliveryStatusLabel))
        {
            metaChips.Add(new Span
            {
                Class = ResolveDeliveryPillClass(task.DeliveryStatusLabel!),
                Attributes = { ["data-slot"] = "collab-task-delivery-badge" },
                Children = { new Text(task.DeliveryStatusLabel!) },
            });
        }

        if (!string.IsNullOrWhiteSpace(task.MetricsText))
        {
            metaChips.Add(new Span { Class = "octopus-ex-chip", Children = { new Text(task.MetricsText!) } });
        }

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
                Style = "display: flex; flex-direction: row; align-items: center; flex-wrap: wrap; gap: 5px;",
                Children = metaChips,
            },
        };

        if (task.VerificationSummary is { Length: > 0 } verificationSummary && !string.IsNullOrWhiteSpace(verificationSummary))
        {
            children.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Attributes = { ["data-slot"] = "collab-task-verification-summary" },
                Children = { new Text(verificationSummary) },
            });
        }

        if (task.ReviewVerdictText is { Length: > 0 } reviewText && !string.IsNullOrWhiteSpace(reviewText))
        {
            var approved = task.ReviewApproved == true;
            var badgeText = AppLangResources.Get(
                approved ? AppLangResourceKind.CollabVerifyReviewApproved : AppLangResourceKind.CollabVerifyReviewChangesRequested);
            var badgeKind = approved
                ? Octopus.App.Collab.CoordinatorBadgeKinds.Ok
                : Octopus.App.Collab.CoordinatorBadgeKinds.Error;
            children.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; flex-wrap: wrap; gap: 5px;",
                Attributes =
                {
                    ["data-slot"] = "collab-task-review-verdict",
                    ["data-approved"] = approved ? "true" : "false",
                },
                Children =
                {
                    new Span
                    {
                        Class = ResolveVerificationPillClass(badgeKind),
                        Children = { new Text(badgeText) },
                    },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Children = { new Text(reviewText) },
                    },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(task.SummaryPreview))
        {
            children.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Children = { new Text(task.SummaryPreview!) },
            });
        }

        var showDiff = task.CanViewDiff && OnViewLaneDiff is not null;
        var showReview = task.CanRequestReview && OnRequestLaneReview is not null;
        if (task.CanFocus || task.CanCancel || (task.CanVerifyLane && OnVerifyLane is not null) || showDiff || showReview)
        {
            var actions = new NodeList();
            if (task.CanVerifyLane && OnVerifyLane is not null)
            {
                actions.Add(new Div
                {
                    Attributes = { ["data-slot"] = "collab-verify-lane-btn" },
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => OnVerifyLane?.Invoke(captured),
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabVerifyRunLane)) },
                        },
                    },
                });
            }

            if (showDiff)
            {
                actions.Add(new Div
                {
                    Attributes = { ["data-slot"] = "collab-view-lane-diff-btn" },
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnViewLaneDiff?.Invoke(captured),
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabVerifyViewDiff)) },
                        },
                    },
                });
            }

            if (showReview)
            {
                actions.Add(new Div
                {
                    Attributes = { ["data-slot"] = "collab-review-lane-btn" },
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnRequestLaneReview?.Invoke(captured),
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.CollabVerifyRequestReview)) },
                        },
                    },
                });
            }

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
                Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; margin-top: 2px;",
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

    private Node BuildDiagnosticsSection()
    {
        var badges = new NodeList();
        if (!string.IsNullOrWhiteSpace(State.PolicyBadgeText))
        {
            badges.Add(new Span
            {
                Class = "octopus-collab-policy-pill",
                Attributes = { ["data-slot"] = "collab-policy-badge" },
                Children = { new Text(State.PolicyBadgeText!) },
            });
        }

        badges.Add(new Span
        {
            Class = State.PendingDeliveryCount > 0 ? "octopus-collab-delivery-pill pending" : "octopus-ex-chip",
            Attributes = { ["data-slot"] = "collab-delivery-pending" },
            Children =
            {
                new Text(string.Create(CultureInfo.InvariantCulture, $"Pending {State.PendingDeliveryCount}")),
            },
        });

        badges.Add(new Span
        {
            Class = State.FailedDeliveryCount > 0 ? "octopus-collab-delivery-pill error" : "octopus-ex-chip",
            Attributes = { ["data-slot"] = "collab-delivery-failed" },
            Children =
            {
                new Text(string.Create(CultureInfo.InvariantCulture, $"Failed {State.FailedDeliveryCount}")),
            },
        });

        if (State.BotDelegationCount > 0)
        {
            badges.Add(new Span
            {
                Class = "octopus-collab-bot-pill",
                Attributes = { ["data-slot"] = "collab-bot-badge" },
                Children =
                {
                    new Text(string.Create(CultureInfo.InvariantCulture, $"Bot {State.BotDelegationCount}")),
                },
            });
        }

        var headerChildren = new NodeList
        {
            new Icon
            {
                Document = State.IsDiagnosticsExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight,
                Size = "12px",
            },
            new Span
            {
                Class = "octopus-explorer-caption",
                Style = "flex: 1;",
                Children = { new Text("Collaboration Diagnostics & Ledger") },
            },
        };

        if (State.LedgerEntries.Count > 0)
        {
            headerChildren.Add(new Span
            {
                Class = "octopus-ex-chip",
                Children = { new Text(State.LedgerEntries.Count.ToString(CultureInfo.InvariantCulture)) },
            });
        }

        var cardChildren = new NodeList
        {
            new Div
            {
                Class = "octopus-collab-diag-header",
                Attributes =
                {
                    ["data-slot"] = "collab-diagnostics-toggle",
                    ["aria-expanded"] = State.IsDiagnosticsExpanded ? "true" : "false",
                },
                OnClick = _ => ToggleDiagnostics(),
                Children = headerChildren,
            },
            new Div
            {
                Class = "octopus-collab-diag-badges",
                Attributes = { ["data-slot"] = "collab-diagnostics-badges" },
                Children = badges,
            },
        };

        if (State.IsDiagnosticsExpanded)
        {
            var ledgerRows = new NodeList();
            if (State.LedgerEntries.Count == 0)
            {
                ledgerRows.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Children = { new Text("No ledger events recorded.") },
                });
            }
            else
            {
                foreach (var entry in State.LedgerEntries)
                {
                    ledgerRows.Add(BuildLedgerRow(entry));
                }
            }

            cardChildren.Add(new Div
            {
                Class = "octopus-collab-ledger-list",
                Attributes = { ["data-slot"] = "collab-ledger-list" },
                Children = ledgerRows,
            });
        }

        return new Div
        {
            Class = "octopus-collab-diag-card",
            Attributes = { ["data-slot"] = "collab-diagnostics-section" },
            Children = cardChildren,
        };
    }

    private static Node BuildLedgerRow(AwCollabLedgerRow entry)
    {
        var metaChildren = new NodeList
        {
            new Span
            {
                Class = "octopus-collab-ledger-time",
                Children = { new Text(entry.TimestampText) },
            },
            new Span
            {
                Class = "octopus-ex-chip",
                Children = { new Text(entry.KindLabel) },
            },
        };

        if (!string.IsNullOrWhiteSpace(entry.StatusLabel))
        {
            metaChildren.Add(new Span
            {
                Class = entry.IsError ? "octopus-collab-delivery-pill error" : ResolveDeliveryPillClass(entry.StatusLabel!),
                Attributes = { ["data-slot"] = "collab-ledger-status" },
                Children = { new Text(entry.StatusLabel!) },
            });
        }

        var routeText = string.IsNullOrWhiteSpace(entry.Target)
            ? entry.Actor
            : $"{entry.Actor} -> {entry.Target}";

        return new Div
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"ledger-{entry.Sequence}"),
            Class = entry.IsError ? "octopus-collab-ledger-row error" : "octopus-collab-ledger-row",
            Attributes = { ["data-slot"] = "collab-ledger-row" },
            Children =
            {
                new Div
                {
                    Class = "octopus-collab-ledger-meta",
                    Children = metaChildren,
                },
                new Span
                {
                    Class = "octopus-collab-ledger-route",
                    Children = { new Text(routeText) },
                },
                new Span
                {
                    Class = "octopus-explorer-hint",
                    Children = { new Text(entry.Summary) },
                },
            },
        };
    }

    private void ToggleDiagnostics()
    {
        var next = !State.IsDiagnosticsExpanded;
        State.IsDiagnosticsExpanded = next;
        OnToggleDiagnostics?.Invoke(next);
        Invalidate();
    }

    private static NodeList BuildBatchMetaChips(AwCollabBatchRow batch)
    {
        var chips = new NodeList
        {
            new Span { Class = "octopus-ex-chip", Children = { new Text(batch.ProgressText) } },
            new Span { Class = "octopus-ex-chip", Children = { new Text(batch.JoinPolicyText) } },
        };

        if (batch.VerificationStatusLabel is { Length: > 0 } batchVerificationLabel
            && !string.IsNullOrWhiteSpace(batchVerificationLabel))
        {
            chips.Add(new Span
            {
                Class = ResolveVerificationPillClass(batch.VerificationBadgeKind),
                Attributes = { ["data-slot"] = "collab-batch-verification-badge" },
                Children = { new Text(batchVerificationLabel) },
            });
        }

        return chips;
    }

    private static string ResolveVerificationPillClass(string? badgeKind) => badgeKind switch
    {
        Octopus.App.Collab.CoordinatorBadgeKinds.Ok => "octopus-collab-delivery-pill ok",
        Octopus.App.Collab.CoordinatorBadgeKinds.Error => "octopus-collab-delivery-pill error",
        _ => "octopus-collab-delivery-pill pending",
    };

    private static string ResolveDeliveryPillClass(string statusLabel)
    {
        if (statusLabel.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("timed", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("denied", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("error", StringComparison.OrdinalIgnoreCase))
        {
            return "octopus-collab-delivery-pill error";
        }

        if (statusLabel.Contains("queue", StringComparison.OrdinalIgnoreCase)
            || statusLabel.Contains("pend", StringComparison.OrdinalIgnoreCase))
        {
            return "octopus-collab-delivery-pill pending";
        }

        return "octopus-collab-delivery-pill ok";
    }
}
