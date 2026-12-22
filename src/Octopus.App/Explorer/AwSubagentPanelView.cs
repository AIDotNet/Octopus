using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Localization;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>SubagentPanelView</c>: compact single-line header with status icon, sibling switcher dropdown,
/// elapsed time and close button; shared <see cref="AwAgentTimelineMessageRow"/> message stream; minimal footer
/// with metadata and copy-conclusion action.
/// </summary>
public sealed class AwSubagentPanelView : Component
{
    private AwSubagentPanelState? _subscribed;

    public AwSubagentPanelState State { get; set; } = new();

    public Action<string>? OnLinkClicked { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        AwAgentGuiStyles.EnsureRegistered();
        Subscribe(State);
    }

    protected override void OnUnmount() => Unsubscribe();

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        AwAgentGuiStyles.EnsureRegistered();
        Subscribe(State);

        var bodyChildren = new NodeList();
        if (State.Messages.Count == 0)
        {
            var emptyChildren = new NodeList();
            if (State.IsRunning)
            {
                emptyChildren.Add(new ProgressRing { Indeterminate = true, Size = 14f });
            }

            emptyChildren.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Children = { new Text(AppLangResources.Get(AppLangResourceKind.SubagentPanelNoMessages)) },
            });
            bodyChildren.Add(new Div
            {
                Class = "octopus-subagent-empty",
                Attributes = { ["data-slot"] = "subagent-empty-hint" },
                Children = emptyChildren,
            });
        }
        else
        {
            var rows = new NodeList();
            foreach (var msg in State.Messages)
            {
                rows.Add(new AwAgentTimelineMessageRow
                {
                    Key = msg.Id,
                    Item = msg,
                    Services = AwMarkdownServicesFactory.Shared,
                    WorkingDirectory = State.WorkingDirectory,
                    OnLinkClicked = OnLinkClicked,
                });
            }

            bodyChildren.Add(new ScrollArea
            {
                Orientation = ScrollOrientation.Vertical,
                ShowFadeMask = false,
                Class = "flex-1 min-h-0",
                Children = new NodeList
                {
                    new Div
                    {
                        Class = "octopus-subagent-stream",
                        Attributes = { ["data-slot"] = "subagent-timeline-stream" },
                        Children = rows,
                    },
                },
            });
        }

        if (State.IsSwitcherOpen && State.Siblings.Count > 0)
        {
            bodyChildren.Add(BuildSwitcherOverlay());
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "subagent-panel-view",
                ["data-subagent-id"] = State.SubagentId ?? string.Empty,
                ["data-status"] = State.Status,
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children =
            {
                BuildHeader(),
                new Div
                {
                    Style = "position: relative; display: flex; flex-direction: column; flex: 1; min-height: 0; overflow: hidden;",
                    Children = bodyChildren,
                },
                BuildFooter(),
            },
        };
    }

    private Div BuildHeader()
    {
        var closeTip = AppLangResources.Get(AppLangResourceKind.SubagentPanelCloseTooltip);
        var switcherChildren = new NodeList
        {
            BuildStatusIcon(State.Status, size: 12),
            new Span
            {
                Class = "octopus-explorer-project-title",
                Style = "flex: 1; min-width: 0;",
                Attributes = { ["title"] = State.DisplayTitle },
                Children = { new Text(State.DisplayTitle) },
            },
        };
        if (State.HasMultipleSiblings)
        {
            switcherChildren.Add(new Icon { Document = ArcIcons.ChevronDown, Size = "12px" });
        }

        var switcher = new Div
        {
            Class = State.HasMultipleSiblings ? "octopus-subagent-switcher clickable" : "octopus-subagent-switcher",
            Attributes =
            {
                ["data-action"] = "subagent-switcher-toggle",
                ["title"] = State.DisplayTitle,
            },
            OnClick = _ =>
            {
                if (State.HasMultipleSiblings)
                {
                    State.IsSwitcherOpen = !State.IsSwitcherOpen;
                    Invalidate();
                }
            },
            Children = switcherChildren,
        };

        return new Div
        {
            Class = "octopus-explorer-header",
            Attributes = { ["data-slot"] = "subagent-panel-header" },
            Children =
            {
                switcher,
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "font-family: var(--arc-font-mono); font-size: 11px;",
                            Attributes = { ["data-slot"] = "subagent-elapsed" },
                            Children = { new Text(State.ElapsedText) },
                        },
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["data-action"] = "subagent-panel-close",
                                ["title"] = closeTip,
                                ["aria-label"] = closeTip,
                            },
                            OnClick = _ => State.Close(),
                            Children = [new Icon { Document = ArcIcons.X, Size = "13px" }],
                        },
                    },
                },
            },
        };
    }

    private Div BuildSwitcherOverlay()
    {
        var items = new NodeList();
        foreach (var sibling in State.Siblings)
        {
            var captured = sibling;
            items.Add(new Div
            {
                Key = captured.Id,
                Class = captured.IsSelected ? "octopus-subagent-sibling selected" : "octopus-subagent-sibling",
                Attributes =
                {
                    ["data-subagent-sibling"] = captured.Id,
                    ["data-selected"] = captured.IsSelected ? "true" : "false",
                },
                OnClick = _ => State.SelectSibling(captured.Id),
                Children =
                {
                    BuildStatusIcon(captured.Status, size: 11),
                    new Span
                    {
                        Class = "octopus-ex-chip",
                        Style = "flex-shrink: 0;",
                        Children = { new Text(captured.AgentType) },
                    },
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Style = "flex: 1; min-width: 0; font-size: 11.5px;",
                        Children = { new Text(captured.Title) },
                    },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Style = "font-family: var(--arc-font-mono); font-size: 10.5px; flex-shrink: 0;",
                        Children = { new Text(captured.MetaText) },
                    },
                },
            });
        }

        return new Div
        {
            Class = "octopus-subagent-switcher-overlay",
            Attributes = { ["data-slot"] = "subagent-switcher-menu" },
            Children = items,
        };
    }

    private Div BuildFooter()
    {
        var left = new NodeList
        {
            new Span
            {
                Style = "font-family: var(--arc-font-mono); font-size: 11px; color: var(--arc-accent-strong);",
                Children = { new Text(State.AgentType) },
            },
        };

        void AppendPart(string text)
        {
            left.Add(new Span { Class = "octopus-explorer-hint", Children = { new Text("·") } });
            left.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Style = "font-family: var(--arc-font-mono); font-size: 11px;",
                Children = { new Text(text) },
            });
        }

        if (State.HasModel)
        {
            AppendPart(State.Model!);
        }

        if (State.HasToolsText)
        {
            AppendPart(State.ToolsText);
        }

        if (State.HasWorktree)
        {
            AppendPart(State.WorktreeIsolation!);
        }

        var right = new NodeList();
        if (State.HasCopyableConclusion)
        {
            var copyTip = AppLangResources.Get(AppLangResourceKind.SubagentPanelCopyConclusion);
            right.Add(new Div
            {
                Class = "octopus-explorer-icon-btn",
                Attributes =
                {
                    ["data-action"] = "subagent-copy-conclusion",
                    ["title"] = copyTip,
                    ["aria-label"] = copyTip,
                },
                OnClick = _ => State.CopyConclusion(),
                Children = [new Icon { Document = ArcIcons.Copy, Size = "12px" }],
            });
        }

        return new Div
        {
            Class = "octopus-subagent-footer",
            Attributes = { ["data-slot"] = "subagent-panel-footer" },
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0; overflow: hidden;",
                    Children = left,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children = right,
                },
            },
        };
    }

    private static Node BuildStatusIcon(string status, int size) => status switch
    {
        "done" => new Span
        {
            Style = "display: inline-flex; color: var(--arc-success); flex-shrink: 0;",
            Children = [new Icon { Document = ArcIcons.Check, Size = $"{size}px" }],
        },
        "failed" => new Span
        {
            Style = "display: inline-flex; color: var(--arc-danger); flex-shrink: 0;",
            Children = [new Icon { Document = ArcIcons.X, Size = $"{size}px" }],
        },
        "interrupted" => new Span
        {
            Style = "display: inline-flex; color: var(--arc-text-muted); flex-shrink: 0;",
            Children = [new Icon { Document = ArcIcons.Minus, Size = $"{size}px" }],
        },
        _ => new ProgressRing { Indeterminate = true, Size = Math.Max(10f, size - 1f) },
    };

    private void Subscribe(AwSubagentPanelState target)
    {
        if (ReferenceEquals(_subscribed, target))
        {
            return;
        }

        Unsubscribe();
        _subscribed = target;
        _subscribed.PropertyChanged += OnStatePropertyChanged;
        _subscribed.Messages.CollectionChanged += OnCollectionChanged;
        _subscribed.Siblings.CollectionChanged += OnCollectionChanged;
    }

    private void Unsubscribe()
    {
        if (_subscribed is null)
        {
            return;
        }

        _subscribed.PropertyChanged -= OnStatePropertyChanged;
        _subscribed.Messages.CollectionChanged -= OnCollectionChanged;
        _subscribed.Siblings.CollectionChanged -= OnCollectionChanged;
        _subscribed = null;
    }

    private void OnStatePropertyChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSubagentPanelView)other;
        State = o.State;
        OnLinkClicked = o.OnLinkClicked;
        Subscribe(State);
    }
}
