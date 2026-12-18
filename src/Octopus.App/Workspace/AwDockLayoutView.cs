using System.Globalization;
using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Workspace;

/// <summary>
/// 1:1 Avalonia-parity multi-group dock layout view backed by <see cref="DockWorkspace"/> / <see cref="DockSplit"/> /
/// <see cref="DockGroup"/> / <see cref="DockPane"/>.
/// The top tab strip reaches the window's top edge directly (<c>var(--octopus-top-row-height, 34px)</c>) with flat
/// inactive tabs, subtly raised rounded active tabs with inline close (<c>×</c>), an inline <c>+</c> launcher button
/// right after the last tab, draggable caption space, per-group <c>...</c> split/close menu, and optional
/// <see cref="TopLeading"/> / <see cref="TopTrailing"/> chrome slots for collapsed-sidebar lead capsule and toolbar controls.
/// </summary>
public sealed class AwDockLayoutView : Component
{
    private string? _openMenuGroupId;
    private DockSplit? _draggingSplit;
    private int _draggingIndex;
    private double _dragLastCoord;
    private long _lastCaptionDownMs;
    private int _renderVersion;

    public DockWorkspace? Workspace { get; set; }

    public Node? TopLeading { get; set; }

    public Node? TopTrailing { get; set; }

    public Node? EmptyContent { get; set; }

    public Action<DockPane>? OnActivatePane { get; set; }

    public Action<DockPane>? OnClosePane { get; set; }

    public Action<DockGroup, double>? OnAddTabRequested { get; set; }

    public Action<DockGroup>? OnSplitRight { get; set; }

    public Action<DockGroup>? OnSplitDown { get; set; }

    public Action<DockGroup>? OnCloseOtherPanes { get; set; }

    public Action<DockGroup>? OnCloseAllPanes { get; set; }

    public Action? OnDragStart { get; set; }

    public Action? OnTitleDoubleClick { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        if (Workspace is not null)
        {
            Workspace.Changed += OnWorkspaceChanged;
            Workspace.ActivePaneChanged += OnActivePaneChanged;
        }
    }

    protected override void OnUnmount()
    {
        if (Workspace is not null)
        {
            Workspace.Changed -= OnWorkspaceChanged;
            Workspace.ActivePaneChanged -= OnActivePaneChanged;
        }
    }

    protected override Node Build()
    {
        _ = _renderVersion;
        var rootNode = UnwrapRoot(Workspace?.Root);
        if (rootNode is null)
        {
            return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
        }

        var container = new Div
        {
            Class = "octopus-dock-layout",
            Attributes = { ["data-slot"] = "octopus-dock-layout" },
            OnPointerMove = HandleSplitterPointerMove,
            OnPointerUp = HandleSplitterPointerUp,
            Children = [RenderDockNode(rootNode, isTopLeft: true, isTopRight: true)],
        };

        if (!string.IsNullOrEmpty(_openMenuGroupId))
        {
            container.Children.Add(new Div
            {
                Style = "position: absolute; inset: 0; z-index: 38; background-color: transparent;",
                OnPointerDown = _ =>
                {
                    _openMenuGroupId = null;
                    Bump();
                },
            });
        }

        return container;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwDockLayoutView)other;
        if (!ReferenceEquals(Workspace, o.Workspace))
        {
            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed -= OnWorkspaceChanged;
                Workspace.ActivePaneChanged -= OnActivePaneChanged;
            }

            Workspace = o.Workspace;

            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed += OnWorkspaceChanged;
                Workspace.ActivePaneChanged += OnActivePaneChanged;
            }
        }

        TopLeading = o.TopLeading;
        TopTrailing = o.TopTrailing;
        EmptyContent = o.EmptyContent;
        OnActivatePane = o.OnActivatePane;
        OnClosePane = o.OnClosePane;
        OnAddTabRequested = o.OnAddTabRequested;
        OnSplitRight = o.OnSplitRight;
        OnSplitDown = o.OnSplitDown;
        OnCloseOtherPanes = o.OnCloseOtherPanes;
        OnCloseAllPanes = o.OnCloseAllPanes;
        OnDragStart = o.OnDragStart;
        OnTitleDoubleClick = o.OnTitleDoubleClick;
    }

    private void OnWorkspaceChanged(object? sender, EventArgs e) => Bump();

    private void OnActivePaneChanged(object? sender, DockPaneEventArgs e) => Bump();

    private void Bump()
    {
        _renderVersion++;
        Invalidate();
    }

    private static DockNode? UnwrapRoot(DockNode? node) =>
        node is DockDocumentArea area ? area.Root : node;

    private Node RenderDockNode(DockNode node, bool isTopLeft, bool isTopRight)
    {
        if (node is DockDocumentArea area && area.Root is not null)
        {
            return RenderDockNode(area.Root, isTopLeft, isTopRight);
        }

        if (node is DockSplit split)
        {
            return RenderSplit(split, isTopLeft, isTopRight);
        }

        if (node is DockGroup group)
        {
            return RenderGroup(group, isTopLeft, isTopRight);
        }

        return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
    }

    private Node RenderSplit(DockSplit split, bool isTopLeft, bool isTopRight)
    {
        var isHorizontal = split.Orientation == DockOrientation.Horizontal;
        var children = new NodeList();
        var count = split.Children.Count;

        for (var i = 0; i < count; i++)
        {
            var child = split.Children[i];
            var weight = i < split.Weights.Count && split.Weights[i] > 0.01 ? split.Weights[i] : 1.0;
            var childTopLeft = isTopLeft && i == 0;
            var childTopRight = isTopRight && (isHorizontal ? i == count - 1 : i == 0);

            var slot = new Div
            {
                Key = $"split-child-{child.Id}",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"display: flex; flex-direction: column; flex: {weight:0.####} 1 0px; min-width: 0; min-height: 0; overflow: hidden;"),
                Children = [RenderDockNode(child, childTopLeft, childTopRight)],
            };
            children.Add(slot);

            if (i < count - 1)
            {
                var capturedSplit = split;
                var capturedIndex = i;
                var isDragging = ReferenceEquals(_draggingSplit, capturedSplit) && _draggingIndex == capturedIndex;
                var splitterClass = isHorizontal
                    ? (isDragging ? "octopus-dock-splitter-v dragging" : "octopus-dock-splitter-v")
                    : (isDragging ? "octopus-dock-splitter-h dragging" : "octopus-dock-splitter-h");

                children.Add(new Div
                {
                    Key = $"split-div-{split.Id}-{i}",
                    Class = splitterClass,
                    Attributes = { ["data-slot"] = "octopus-dock-splitter" },
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Left)
                        {
                            return;
                        }

                        e.StopPropagation();
                        _draggingSplit = capturedSplit;
                        _draggingIndex = capturedIndex;
                        _dragLastCoord = isHorizontal ? e.Position.X : e.Position.Y;
                        Bump();
                    },
                });
            }
        }

        return new Div
        {
            Key = $"split-{split.Id}",
            Class = isHorizontal ? "octopus-dock-split-row" : "octopus-dock-split-col",
            Attributes = { ["data-slot"] = "octopus-dock-split" },
            Children = children,
        };
    }

    private Node RenderGroup(DockGroup group, bool isTopLeft, bool isTopRight)
    {
        var activePane = group.ActivePane ?? group.Panes.FirstOrDefault();
        var isMenuOpen = string.Equals(_openMenuGroupId, group.Id, StringComparison.Ordinal);

        var stripChildren = new NodeList();

        if (isTopLeft && TopLeading is not null)
        {
            stripChildren.Add(TopLeading);
        }

        // Tabs row
        var tabsRow = new NodeList();
        foreach (var pane in group.Panes)
        {
            var capturedPane = pane;
            var isSelected = activePane is not null && ReferenceEquals(activePane, pane);
            var tabClass = isSelected ? "octopus-dock-tab active" : "octopus-dock-tab";

            var tabContent = new NodeList
            {
                new Text(string.IsNullOrWhiteSpace(pane.Title) ? pane.Id : pane.Title)
                {
                    Class = "octopus-dock-tab-title",
                },
            };

            if (pane.CanClose)
            {
                var closeBtn = new Div
                {
                    Class = isSelected ? "octopus-dock-tab-close visible" : "octopus-dock-tab-close",
                    Attributes =
                    {
                        ["data-action"] = "dock-close-tab",
                        ["data-window-region"] = "client",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                    },
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        ClosePane(capturedPane);
                    },
                    Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
                };
                tabContent.Add(closeBtn);
            }

            var tabNode = new Div
            {
                Key = $"tab-{pane.Id}",
                Class = tabClass,
                Attributes =
                {
                    ["data-slot"] = "dock-tab",
                    ["data-pane-id"] = pane.Id,
                    ["data-active"] = isSelected ? "true" : "false",
                    ["data-window-region"] = "client",
                },
                OnPointerDown = e =>
                {
                    e.StopPropagation();
                    if (e.Button == PointerButtons.Middle && capturedPane.CanClose)
                    {
                        ClosePane(capturedPane);
                    }
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    ActivatePane(capturedPane);
                },
                Children = tabContent,
            };
            tabsRow.Add(tabNode);
        }

        stripChildren.Add(new Div
        {
            Class = "octopus-dock-tabs-row",
            Attributes = { ["data-window-region"] = "client" },
            Children = tabsRow,
        });

        // Inline "+" button right after the last tab
        var capturedGroup = group;
        var addButton = new Div
        {
            Class = "octopus-dock-add-btn",
            Attributes =
            {
                ["data-slot"] = "strip-add-button",
                ["data-action"] = "topbar-new-tab",
                ["data-window-region"] = "client",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.NewTab),
            },
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                _openMenuGroupId = null;
                OnAddTabRequested?.Invoke(capturedGroup, e.Position.X);
            },
            Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
        };
        stripChildren.Add(addButton);

        // Flexible empty window-drag caption region
        var dragSpacer = new Div
        {
            Class = "octopus-dock-drag-spacer",
            Attributes =
            {
                ["data-slot"] = "octopus-titlebar-drag",
                ["data-window-region"] = "caption",
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left)
                {
                    return;
                }

                var now = Environment.TickCount64;
                if (now - _lastCaptionDownMs <= 350)
                {
                    _lastCaptionDownMs = 0;
                    OnTitleDoubleClick?.Invoke();
                    return;
                }

                _lastCaptionDownMs = now;
                OnDragStart?.Invoke();
            },
        };
        stripChildren.Add(dragSpacer);

        // Right-side actions: per-group "..." split/overflow menu + TopTrailing (indicators, RunConfigs, PanelRight, captions)
        var rightActions = new NodeList
        {
            new Div
            {
                Class = isMenuOpen ? "octopus-dock-action-btn active" : "octopus-dock-action-btn",
                Attributes =
                {
                    ["data-action"] = "dock-group-menu",
                    ["data-window-region"] = "client",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.SplitRight),
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    _openMenuGroupId = isMenuOpen ? null : capturedGroup.Id;
                    Bump();
                },
                Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "14px" }],
            },
        };

        if (isTopRight && TopTrailing is not null)
        {
            rightActions.Add(TopTrailing);
        }

        stripChildren.Add(new Div
        {
            Class = "octopus-dock-strip-actions",
            Attributes = { ["data-window-region"] = "client" },
            OnPointerDown = e => e.StopPropagation(),
            Children = rightActions,
        });

        var strip = new Div
        {
            Class = "octopus-dock-strip",
            Attributes =
            {
                ["data-slot"] = isTopLeft ? "octopus-topbar" : "octopus-dock-strip",
                ["data-group-id"] = group.Id,
            },
            Children = stripChildren,
        };

        var contentChildren = new NodeList();
        if (activePane is not null)
        {
            var resolved = activePane.ResolveContent();
            if (resolved is not null)
            {
                contentChildren.Add(new Div
                {
                    Key = $"pane-host-{activePane.Id}",
                    Style = "display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0; width: 100%; height: 100%;",
                    Children = [resolved],
                });
            }
        }
        else if (EmptyContent is not null)
        {
            contentChildren.Add(EmptyContent);
        }

        var body = new Div
        {
            Class = "octopus-dock-body",
            Attributes = { ["data-slot"] = "octopus-dock-body" },
            Children = contentChildren,
        };

        var groupChildren = new NodeList { strip, body };
        if (isMenuOpen)
        {
            groupChildren.Add(BuildGroupOverflowMenu(capturedGroup, isTopRight));
        }

        return new Div
        {
            Key = $"group-{group.Id}",
            Class = "octopus-dock-group",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-group",
                ["data-group-id"] = group.Id,
            },
            Children = groupChildren,
        };
    }

    private Node BuildGroupOverflowMenu(DockGroup group, bool isTopRight)
    {
        var rightOffset = isTopRight ? "42px" : "8px";
        var hasMultiple = group.Panes.Count > 1;
        var hasAny = group.Panes.Count > 0;

        var items = new NodeList
        {
            BuildMenuItem(ArcIcons.Columns2, AppLangResources.Get(AppLangResourceKind.SplitRight), enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnSplitRight?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.Rows2, AppLangResources.Get(AppLangResourceKind.SplitRight) + " ↓", enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnSplitDown?.Invoke(group);
                Bump();
            }),
            new Div { Class = "octopus-menu-divider" },
            BuildMenuItem(ArcIcons.X, AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers), enabled: hasMultiple, () =>
            {
                _openMenuGroupId = null;
                OnCloseOtherPanes?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.X, AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll), enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnCloseAllPanes?.Invoke(group);
                Bump();
            }),
        };

        return new Div
        {
            Class = "octopus-floating-menu",
            Style = $"position: absolute; top: calc(var(--octopus-top-row-height, 34px) + 2px); right: {rightOffset}; width: 176px; z-index: 42;",
            Attributes = { ["data-slot"] = "dock-group-overflow-menu" },
            OnPointerDown = e => e.StopPropagation(),
            Children = items,
        };
    }

    private static Node BuildMenuItem(AwAUI.Svg.SvgDocument icon, string label, bool enabled, Action onClick)
    {
        return new Div
        {
            Class = enabled ? "octopus-floating-menu-item" : "octopus-floating-menu-item disabled",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled)
                {
                    onClick();
                }
            },
            Children =
            [
                new Icon { Document = icon, Size = "13px" },
                new Text(label) { Style = "flex: 1; white-space: nowrap; overflow: hidden;" },
            ],
        };
    }

    private void ActivatePane(DockPane pane)
    {
        if (OnActivatePane is not null)
        {
            OnActivatePane(pane);
        }
        else
        {
            Workspace?.ActivatePane(pane);
        }

        Bump();
    }

    private void ClosePane(DockPane pane)
    {
        if (OnClosePane is not null)
        {
            OnClosePane(pane);
        }
        else
        {
            Workspace?.ClosePane(pane);
        }

        Bump();
    }

    private void HandleSplitterPointerMove(PointerEvent e)
    {
        if (_draggingSplit is null)
        {
            return;
        }

        var isHorizontal = _draggingSplit.Orientation == DockOrientation.Horizontal;
        var current = isHorizontal ? e.Position.X : e.Position.Y;
        var delta = current - _dragLastCoord;
        if (Math.Abs(delta) < 0.5)
        {
            return;
        }

        _dragLastCoord = current;
        var totalSize = isHorizontal
            ? Math.Max(320.0, Root?.ViewportSize.Width ?? 900.0)
            : Math.Max(240.0, Root?.ViewportSize.Height ?? 640.0);
        _draggingSplit.ResizeDivider(_draggingIndex, delta, totalSize);
        Bump();
    }

    private void HandleSplitterPointerUp(PointerEvent _)
    {
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            Bump();
        }
    }
}
