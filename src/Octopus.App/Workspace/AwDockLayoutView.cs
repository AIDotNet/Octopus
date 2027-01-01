using System.Globalization;
using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Common;

namespace Octopus.App.Workspace;

/// <summary>
/// 1:1 Avalonia-parity multi-group dock layout view backed by <see cref="DockWorkspace"/> / <see cref="DockSplit"/> /
/// <see cref="DockGroup"/> / <see cref="DockPane"/>.
/// The top tab strip reaches the window's top edge directly (<c>var(--octopus-top-row-height, 34px)</c>) with flat
/// inactive tabs, subtly raised rounded active tabs with inline close (<c>×</c>), an inline <c>+</c> launcher button
/// right after the last tab, draggable caption space, per-group <c>...</c> split/close menu, live tab drag-and-drop
/// reorder/cross-group dock/edge split overlays, and optional <see cref="TopLeading"/> / <see cref="TopTrailing"/>
/// chrome slots for collapsed-sidebar lead capsule and toolbar controls.
/// </summary>
public sealed class AwDockLayoutView : Component
{
    /// <summary>Pointer travel distance in pixels before a tab press enters active drag mode.</summary>
    public const double DragThreshold = 6.0;

    /// <summary>Maximum number of recently active panes kept mounted (hidden via <c>display: none</c>) per dock group for instant tab switching without LRU thrashing across 7-8 active agents.</summary>
    public const int MaxWarmMountedPanesPerGroup = 8;

    /// <summary>Horizontal breathing room (px) kept around a newly revealed tab so it clears the edge fade masks.</summary>
    public const double TabRevealEdgePadding = 24.0;

    private const float TabFadeMaskWidthPx = 22f;

    private const double GhostLiftScale = 1.03;

    private const double StripVerticalDamping = 0.22;

    private const double StripVerticalMaxPull = 7.0;

    private const double CrossGroupPartOffsetPx = 5.0;

    private const double MaxFlipDistanceX = 280.0;

    private const double MaxFlipDistanceY = 10.0;

    private static readonly ScrollAnimation TabRevealAnimation = new()
    {
        Duration = TimeSpan.FromMilliseconds(160),
        Easing = ScrollEasing.EaseOut,
    };

    private readonly Ref<Element> _layoutRootRef = new();
    private readonly Ref<Element> _tabListSearchRef = new();
    private readonly Ref<Element> _dragGhostRef = new();
    private readonly Ref<Element> _dropLineRef = new();
    private readonly Dictionary<string, Ref<Element>> _groupStripRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _groupBodyRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _tabRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GroupTabStripState> _groupStripStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _warmPaneOrderByGroup = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TabSlideMotion> _crossGroupTabMotions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FlipStartSnapshot> _pendingFlipStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TabSettleMotion> _activeSettleMotions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveGroupsScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _livePanesScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupPaneIdsScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warmSetScratch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _panesByGroupScratch = new(StringComparer.Ordinal);

    private UIRoot? _subscribedRoot;
    private DockGroup? _maximizedGroup;
    private string? _openMenuGroupId;
    private string? _openTabListGroupId;
    private string _tabListFilter = string.Empty;
    private int _tabListHighlightIndex;
    private bool _focusTabListSearchOnNextLayout;
    private DockSplit? _draggingSplit;
    private int _draggingIndex;
    private double _dragLastCoord;
    private double _dragSplitExtent;
    private long _lastCaptionDownMs;
    private int _renderVersion;
    private int _suppressWorkspaceBumpDepth;
    private bool _workspaceBumpPending;
    private string? _lastActiveChangedPaneId;

    // Tab drag-and-drop state
    private DockPane? _pendingDragPane;
    private DockGroup? _pendingDragGroup;
    private long _dragPointerId;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragPointerX;
    private double _dragPointerY;
    private double _dragGrabOffsetX;
    private double _dragGrabOffsetY;
    private double _dragTabWidth;
    private double _dragTabHeight;
    private double _ghostVisualLeft;
    private double _ghostVisualTop;
    private double _ghostRawLeft;
    private double _ghostRawTop;
    private double _ghostYCorrection;
    private double _ghostYCorrectionTarget;
    private double _ghostScale = 1.0;
    private MotionValue? _ghostScaleMotion;
    private MotionValue? _ghostYCorrectionMotion;
    private double _dropLineVisualX;
    private bool _hasDropLineVisualX;
    private MotionValue? _dropLineXMotion;
    private TabStripDragSession? _stripDragSession;
    private string? _crossGroupPartGroupId;
    private int _crossGroupPartInsertIndex = -1;
    private bool _isDraggingTab;
    private bool _suppressNextTabClick;
    private string? _dropStripGroupId;
    private int _dropStripInsertIndex;
    private double _dropStripLineX;
    private string? _dropBodyGroupId;
    private DockDropZone? _dropBodyZone;

    /// <summary>Optional clock override for deterministic headless spring animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion-level override for deterministic headless spring animation tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    public DockWorkspace? Workspace { get; set; }

    public bool ShowGroupTabPicker { get; set; }

    // A different group can take either corner when maximized. Never reparent an already mounted component.
    public Func<Node?>? TopLeading { get; set; }

    public Func<Node>? TopTrailing { get; set; }

    /// <summary>Optional chrome-state fingerprint supplied by hosts (e.g. Shell) so unrelated parent renders skip rebuilding the dock.</summary>
    public int? TopBarChromeKey { get; set; }

    /// <summary>Optional dock-mutation version supplied by <see cref="AwWorkspaceView"/> so pane-content swaps (e.g. detach/reattach) rebuild cleanly.</summary>
    public int DockVersion { get; set; }

    /// <summary>Optional pane ID requested to scroll into view (e.g. re-clicking an already-active sidebar session).</summary>
    public string? RevealPaneId { get; set; }

    /// <summary>Monotonically incremented counter accompanying <see cref="RevealPaneId"/>.</summary>
    public int RevealVersion { get; set; }

    public Node? EmptyContent { get; set; }

    public Action<DockPane>? OnActivatePane { get; set; }

    public Action<DockPane>? OnHydratePane { get; set; }

    public Action<DockPane>? OnClosePane { get; set; }

    public Action<DockPane>? OnDetachTabRequested { get; set; }

    public Action<DockGroup, double>? OnAddTabRequested { get; set; }

    public Action<DockGroup>? OnSplitRight { get; set; }

    public Action<DockGroup>? OnSplitDown { get; set; }

    public Action<DockPane>? OnSplitPaneLeft { get; set; }

    public Action<DockPane>? OnSplitPaneRight { get; set; }

    public Action<DockPane>? OnSplitPaneUp { get; set; }

    public Action<DockPane>? OnSplitPaneDown { get; set; }

    public Action<DockPane, string>? OnRenamePane { get; set; }

    public Action<DockPane>? OnOpenPaneExternal { get; set; }

    public Action<DockPane>? OnRevealPaneFile { get; set; }

    public Action<DockPane>? OnCopyPanePath { get; set; }

    public Func<DockPane, bool>? IsPaneFileTab { get; set; }

    public Func<DockPane, bool>? IsPaneDetached { get; set; }

    private string? _renamingPaneId;
    private string _renameDraft = "";

    public Action<DockPane>? OnCloseOtherTabs { get; set; }

    public Action<DockGroup>? OnCloseOtherPanes { get; set; }

    public Action<DockGroup>? OnCloseAllPanes { get; set; }

    public Func<DockPane, bool>? IsPaneActiveIndicator { get; set; }

    public Action? OnDragStart { get; set; }

    public Action? OnTitleDoubleClick { get; set; }

    public bool IsDraggingTab => _isDraggingTab;

    public bool IsSettlingTabDrop => _activeSettleMotions.Count > 0;

    public double DragGhostScale => _ghostScale;

    public DockPane? DraggingPane => _isDraggingTab ? _pendingDragPane : null;

    public DockDropZone? ActiveDropZone => _dropBodyZone;

    /// <summary>Returns the current horizontal drag displacement (px) applied to <paramref name="paneId"/> during tab dragging.</summary>
    public double GetTabDragOffsetX(string paneId)
    {
        if (_stripDragSession is { } session)
        {
            for (var i = 0; i < session.Entries.Count; i++)
            {
                if (string.Equals(session.Entries[i].PaneId, paneId, StringComparison.Ordinal))
                {
                    return session.Entries[i].CurrentOffsetX;
                }
            }
        }

        return _crossGroupTabMotions.TryGetValue(paneId, out var crossMotion) ? crossMotion.CurrentOffsetX : 0.0;
    }

    /// <summary>
    /// Computes the horizontal scroll offset required to keep a tab fully visible inside its strip viewport
    /// with <paramref name="edgePadding"/> px of clearance from the left/right fade masks.
    /// Returns <paramref name="currentOffsetX"/> unchanged when the tab is already within the safe visible region.
    /// </summary>
    public static double ComputeScrollOffsetToRevealTab(
        double currentOffsetX,
        double maxOffsetX,
        double viewportLeft,
        double viewportRight,
        double tabLeft,
        double tabRight,
        double edgePadding = TabRevealEdgePadding)
    {
        var viewportWidth = viewportRight - viewportLeft;
        var tabWidth = tabRight - tabLeft;
        if (maxOffsetX <= 0.5 || viewportWidth <= 0.0 || tabWidth <= 0.0)
        {
            return 0.0;
        }

        var contentTabLeft = currentOffsetX + (tabLeft - viewportLeft);
        var contentTabRight = currentOffsetX + (tabRight - viewportLeft);
        if (tabWidth >= viewportWidth)
        {
            return Math.Clamp(contentTabLeft, 0.0, maxOffsetX);
        }

        var pad = Math.Min(Math.Max(0.0, edgePadding), (viewportWidth - tabWidth) * 0.5);
        var safeLeft = currentOffsetX + pad;
        var safeRight = currentOffsetX + viewportWidth - pad;

        var target = currentOffsetX;
        if (contentTabLeft < safeLeft)
        {
            target = contentTabLeft - pad;
        }
        else if (contentTabRight > safeRight)
        {
            target = contentTabRight - viewportWidth + pad;
        }

        return Math.Clamp(target, 0.0, maxOffsetX);
    }

    /// <summary>Returns the current horizontal scroll offset (px) for the specified dock group's tab strip.</summary>
    public double GetGroupTabScrollOffsetX(string groupId) =>
        _groupStripStates.TryGetValue(groupId, out var state) ? state.ScrollController.OffsetX : 0.0;

    /// <summary>Returns <see langword="true"/> when the specified dock group's tab strip currently overflows its viewport.</summary>
    public bool IsGroupTabStripOverflowing(string groupId) =>
        _groupStripStates.TryGetValue(groupId, out var state) && state.HasOverflow;

    /// <summary>
    /// Computes the drop zone for a pointer position local to a <see cref="DockGroup"/> body rectangle.
    /// Returns <see langword="null"/> when dragging a group's sole pane onto itself or outside bounds.
    /// </summary>
    public static DockDropZone? ComputeBodyDropZone(
        double localX,
        double localY,
        double width,
        double height,
        bool isSelfSinglePane)
    {
        if (isSelfSinglePane || width <= 0.0 || height <= 0.0)
        {
            return null;
        }

        var rx = localX / width;
        var ry = localY / height;
        if (rx < 0.0 || rx > 1.0 || ry < 0.0 || ry > 1.0)
        {
            return null;
        }

        if (rx < 0.25)
        {
            return DockDropZone.Left;
        }

        if (rx > 0.75)
        {
            return DockDropZone.Right;
        }

        if (ry < 0.25)
        {
            return DockDropZone.Top;
        }

        if (ry > 0.75)
        {
            return DockDropZone.Bottom;
        }

        return DockDropZone.Center;
    }

    /// <summary>
    /// Reorders <paramref name="pane"/> inside <paramref name="targetGroup"/> or docks it into another group,
    /// adjusting forward same-group insertion indices so dropping after a tab lands directly after it.
    /// </summary>
    public bool TryReorderOrDockTab(DockPane pane, DockGroup targetGroup, int? insertIndex = null)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(targetGroup);

        var workspace = Workspace;
        if (workspace is null || !pane.CanMove)
        {
            return false;
        }

        var sameGroup = ReferenceEquals(pane.Group, targetGroup);
        var effectiveIndex = insertIndex;
        if (sameGroup)
        {
            var fromIndex = targetGroup.IndexOf(pane);
            if (fromIndex < 0)
            {
                return false;
            }

            if (insertIndex.HasValue)
            {
                var adjusted = insertIndex.Value > fromIndex ? insertIndex.Value - 1 : insertIndex.Value;
                adjusted = Math.Clamp(adjusted, 0, Math.Max(0, targetGroup.Panes.Count - 1));
                if (adjusted == fromIndex)
                {
                    ActivatePane(pane);
                    return false;
                }

                effectiveIndex = adjusted;
            }
            else if (targetGroup.Panes.Count <= 1 || fromIndex == targetGroup.Panes.Count - 1)
            {
                ActivatePane(pane);
                return false;
            }
        }
        else if (insertIndex.HasValue)
        {
            effectiveIndex = Math.Clamp(insertIndex.Value, 0, targetGroup.Panes.Count);
        }

        _suppressWorkspaceBumpDepth++;
        try
        {
            var docked = workspace.DockPane(pane, targetGroup, DockDropZone.Center, effectiveIndex);
            if (!docked)
            {
                return false;
            }

            ActivatePane(pane);
            return true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    /// <summary>
    /// Splits <paramref name="targetGroup"/> along <paramref name="zone"/> (<see cref="DockDropZone.Left"/>,
    /// <see cref="DockDropZone.Right"/>, <see cref="DockDropZone.Top"/>, or <see cref="DockDropZone.Bottom"/>)
    /// and moves <paramref name="pane"/> into the newly created sibling group.
    /// </summary>
    public bool TrySplitDockTab(DockPane pane, DockGroup targetGroup, DockDropZone zone)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(targetGroup);

        var workspace = Workspace;
        if (workspace is null || !pane.CanMove)
        {
            return false;
        }

        if (zone is not (DockDropZone.Left or DockDropZone.Right or DockDropZone.Top or DockDropZone.Bottom))
        {
            return false;
        }

        if (ReferenceEquals(pane.Group, targetGroup) && targetGroup.Panes.Count <= 1)
        {
            return false;
        }

        var createsAdditionalGroup = pane.Group is null || pane.Group.Panes.Count > 1;
        if (createsAdditionalGroup && !SplitScreenPolicy.CanCreateSplitGroup(workspace.AllGroups().Count()))
        {
            return false;
        }

        _suppressWorkspaceBumpDepth++;
        try
        {
            var split = workspace.SplitGroup(targetGroup, pane, zone, 0.5);
            if (!split)
            {
                return false;
            }

            ActivatePane(pane);
            return true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        SubscribeRootLayout();
        if (Workspace is not null)
        {
            Workspace.Changed += OnWorkspaceChanged;
            Workspace.ActivePaneChanged += OnActivePaneChanged;
            QueueInitialGroupReveals();
        }
    }

    protected override void OnUnmount()
    {
        UnsubscribeRootLayout();
        if (Workspace is not null)
        {
            Workspace.Changed -= OnWorkspaceChanged;
            Workspace.ActivePaneChanged -= OnActivePaneChanged;
        }

        ResetTabDragState(clearSuppressClick: true);
        CancelAllSettleAnimations();
        _draggingSplit = null;
        _maximizedGroup = null;
        _suppressWorkspaceBumpDepth = 0;
        _workspaceBumpPending = false;
        _lastActiveChangedPaneId = null;
        _openMenuGroupId = null;
        _openTabListGroupId = null;
        _tabListFilter = string.Empty;
        _tabListHighlightIndex = 0;
        _focusTabListSearchOnNextLayout = false;
        ClearGroupStripStates();
        _groupStripRefs.Clear();
        _groupBodyRefs.Clear();
        _tabRefs.Clear();
        _warmPaneOrderByGroup.Clear();
        _liveGroupsScratch.Clear();
        _livePanesScratch.Clear();
        _groupPaneIdsScratch.Clear();
        _warmSetScratch.Clear();
        _panesByGroupScratch.Clear();
    }

    protected override Node Build()
    {
        _ = _renderVersion;
        SubscribeRootLayout();
        var rootNode = UnwrapRoot(Workspace?.Root);
        if (_maximizedGroup is not null
            && (!ShowGroupTabPicker || rootNode is not DockSplit || !ReferenceEquals(Workspace?.ActivePane?.Group, _maximizedGroup)))
        {
            _maximizedGroup = null;
        }

        if (rootNode is null)
        {
            return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
        }

        PruneStaleRefs();

        var container = new Div
        {
            Ref = _layoutRootRef,
            Class = _isDraggingTab ? "octopus-dock-layout dragging-tab" : "octopus-dock-layout",
            TabIndex = -1,
            Attributes = { ["data-slot"] = "octopus-dock-layout" },
            OnPointerMove = HandleContainerPointerMove,
            OnPointerUp = HandleContainerPointerUp,
            OnPointerCancel = HandleContainerPointerCancel,
            OnKeyDown = HandleContainerKeyDown,
            Children = [RenderDockNode(rootNode, isTopLeft: true, isTopRight: true)],
        };

        if (!string.IsNullOrEmpty(_openMenuGroupId) || !string.IsNullOrEmpty(_openTabListGroupId))
        {
            container.Children.Add(new Portal
            {
                Key = "dock-popover-scrim-portal",
                ZOrder = 40,
                Children =
                [
                    new Div
                    {
                        Style = "position: absolute; inset: 0; z-index: 40; background-color: transparent;",
                        Attributes = { ["data-slot"] = "dock-popover-scrim" },
                        OnPointerDown = _ =>
                        {
                            CloseAllPopovers();
                            Bump();
                        },
                    },
                ],
            });
        }

        if (_isDraggingTab && _pendingDragPane is { } draggedPane)
        {
            var title = string.IsNullOrWhiteSpace(draggedPane.Title) ? draggedPane.Id : draggedPane.Title;
            var ghostChildren = new NodeList();
            AppendPaneLeadingGlyph(ghostChildren, draggedPane);
            ghostChildren.Add(new Text(title) { Class = "octopus-dock-tab-title" });
            if (draggedPane.IsDirty)
            {
                ghostChildren.Add(new Div
                {
                    Class = "octopus-dock-tab-dirty",
                    Style = "width:6px;height:6px;border-radius:50%;flex-shrink:0;background-color:var(--arc-accent,var(--arc-foreground));",
                });
            }

            var ghostClass = _dropBodyZone.HasValue
                ? "octopus-dock-drag-ghost split-mode"
                : "octopus-dock-drag-ghost";
            var ghostWidthStyle = _dragTabWidth > 1.0
                ? string.Create(CultureInfo.InvariantCulture, $"width: {_dragTabWidth:0.##}px; ")
                : string.Empty;
            var ghostTransform = FormatGhostTransform(_ghostVisualLeft, _ghostVisualTop, _ghostScale);

            container.Children.Add(new Div
            {
                Key = "dock-drag-ghost",
                Ref = _dragGhostRef,
                Class = ghostClass,
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"position: absolute; left: 0px; top: 0px; {ghostWidthStyle}transform: {ghostTransform}; z-index: 60; pointer-events: none; will-change: transform;"),
                Attributes =
                {
                    ["data-slot"] = "dock-drag-ghost",
                    ["data-pane-id"] = draggedPane.Id,
                    ["data-drag-mode"] = _dropBodyZone.HasValue ? "split" : "reorder",
                },
                Children = ghostChildren,
            });
        }

        return container;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwDockLayoutView o
        && ShowGroupTabPicker == o.ShowGroupTabPicker
        && ReferenceEquals(Workspace, o.Workspace)
        && ReferenceEquals(ClockOverride, o.ClockOverride)
        && ReferenceEquals(MotionLevelOverride, o.MotionLevelOverride)
        && DockVersion == o.DockVersion
        && RevealVersion == o.RevealVersion
        && (OnOpenPaneExternal is not null) == (o.OnOpenPaneExternal is not null)
        && (OnRevealPaneFile is not null) == (o.OnRevealPaneFile is not null)
        && (OnCopyPanePath is not null) == (o.OnCopyPanePath is not null)
        && (TopBarChromeKey.HasValue && o.TopBarChromeKey.HasValue
            ? TopBarChromeKey.Value == o.TopBarChromeKey.Value
            : ReferenceEquals(TopLeading, o.TopLeading) && ReferenceEquals(TopTrailing, o.TopTrailing));

    protected override void AdoptProps(Component other)
    {
        var o = (AwDockLayoutView)other;
        var workspaceChanged = !ReferenceEquals(Workspace, o.Workspace);
        if (workspaceChanged)
        {
            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed -= OnWorkspaceChanged;
                Workspace.ActivePaneChanged -= OnActivePaneChanged;
            }

            ResetTabDragState(clearSuppressClick: true);
            CancelAllSettleAnimations();
            _draggingSplit = null;
            _maximizedGroup = null;
            _lastActiveChangedPaneId = null;
            CloseAllPopovers();
            ClearGroupStripStates();
            _groupStripRefs.Clear();
            _groupBodyRefs.Clear();
            _tabRefs.Clear();
            _warmPaneOrderByGroup.Clear();

            Workspace = o.Workspace;

            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed += OnWorkspaceChanged;
                Workspace.ActivePaneChanged += OnActivePaneChanged;
                QueueInitialGroupReveals();
            }
        }

        var revealRequested = !workspaceChanged
            && RevealVersion != o.RevealVersion
            && !string.IsNullOrWhiteSpace(o.RevealPaneId);

        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        ShowGroupTabPicker = o.ShowGroupTabPicker;
        TopLeading = o.TopLeading;
        TopTrailing = o.TopTrailing;
        TopBarChromeKey = o.TopBarChromeKey;
        DockVersion = o.DockVersion;
        RevealPaneId = o.RevealPaneId;
        RevealVersion = o.RevealVersion;
        EmptyContent = o.EmptyContent;
        OnActivatePane = o.OnActivatePane;
        OnHydratePane = o.OnHydratePane;
        OnClosePane = o.OnClosePane;
        OnDetachTabRequested = o.OnDetachTabRequested;
        OnAddTabRequested = o.OnAddTabRequested;
        OnSplitRight = o.OnSplitRight;
        OnSplitDown = o.OnSplitDown;
        OnSplitPaneLeft = o.OnSplitPaneLeft;
        OnSplitPaneRight = o.OnSplitPaneRight;
        OnSplitPaneUp = o.OnSplitPaneUp;
        OnSplitPaneDown = o.OnSplitPaneDown;
        OnRenamePane = o.OnRenamePane;
        OnOpenPaneExternal = o.OnOpenPaneExternal;
        OnRevealPaneFile = o.OnRevealPaneFile;
        OnCopyPanePath = o.OnCopyPanePath;
        IsPaneFileTab = o.IsPaneFileTab;
        IsPaneDetached = o.IsPaneDetached;
        OnCloseOtherTabs = o.OnCloseOtherTabs;
        OnCloseOtherPanes = o.OnCloseOtherPanes;
        OnCloseAllPanes = o.OnCloseAllPanes;
        IsPaneActiveIndicator = o.IsPaneActiveIndicator;
        OnDragStart = o.OnDragStart;
        OnTitleDoubleClick = o.OnTitleDoubleClick;

        if (revealRequested && IsMounted && Workspace is not null)
        {
            RequestRevealPaneById(o.RevealPaneId!, instant: false);
        }
    }

    private void OnWorkspaceChanged(object? sender, DockLayoutChangedEventArgs e)
    {
        if (e.Kind is DockLayoutChangeKind.Dock or DockLayoutChangeKind.Load or DockLayoutChangeKind.Restore or DockLayoutChangeKind.Structure)
        {
            _maximizedGroup = null;
        }

        if (e.Kind == DockLayoutChangeKind.Activate
            && _lastActiveChangedPaneId is not null
            && string.Equals(Workspace?.ActivePane?.Id, _lastActiveChangedPaneId, StringComparison.Ordinal))
        {
            _lastActiveChangedPaneId = null;
            return;
        }

        _lastActiveChangedPaneId = null;
        if (_suppressWorkspaceBumpDepth > 0)
        {
            _workspaceBumpPending = true;
            return;
        }

        Bump();
    }

    private void OnActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        _lastActiveChangedPaneId = e.Pane?.Id;
        if (e.Pane?.Group is { } group)
        {
            RequestRevealPane(group.Id, e.Pane.Id, instant: false);
        }

        if (_suppressWorkspaceBumpDepth > 0)
        {
            _workspaceBumpPending = true;
            return;
        }

        Bump();
    }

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

    private static bool ContainsGroup(DockNode node, DockGroup target)
    {
        if (ReferenceEquals(node, target)) return true;
        if (node is DockDocumentArea area && area.Root is { } root) return ContainsGroup(root, target);
        if (node is not DockSplit split) return false;
        foreach (var child in split.Children)
        {
            if (ContainsGroup(child, target)) return true;
        }
        return false;
    }

    private void ToggleGroupSize(DockGroup group)
    {
        CloseAllPopovers();
        if (_maximizedGroup is null && group.ActivePane is { } pane)
        {
            ActivatePane(pane);
            _maximizedGroup = group;
        }
        else
        {
            _maximizedGroup = null;
        }
        _layoutRootRef.Current?.Focus();
        Bump();
    }

    private Node RenderSplit(DockSplit split, bool isTopLeft, bool isTopRight)
    {
        var isHorizontal = split.Orientation == DockOrientation.Horizontal;
        var children = new NodeList();
        var count = split.Children.Count;
        var weights = split.Weights;

        for (var i = 0; i < count; i++)
        {
            var child = split.Children[i];
            var weight = _maximizedGroup is null && i < weights.Count && weights[i] > 0.01 ? weights[i] : 1.0;
            // Keep the original subtree mounted and its weights intact. Both window corners follow the visible branch.
            var hidden = _maximizedGroup is not null && !ContainsGroup(child, _maximizedGroup);
            var childTopLeft = isTopLeft && !hidden && (_maximizedGroup is not null || i == 0);
            var childTopRight = isTopRight && !hidden && (_maximizedGroup is not null || (isHorizontal ? i == count - 1 : i == 0));

            var slot = new Div
            {
                Key = $"split-child-{child.Id}",
                Style = hidden ? "display: none;" : string.Create(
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
                    Style = _maximizedGroup is null ? "" : "display: none;",
                    Attributes = { ["data-slot"] = "octopus-dock-splitter" },
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Left)
                        {
                            return;
                        }

                        e.StopPropagation();
                        if (e.CurrentTarget is not { Parent: Element parent } handle) return;
                        var bounds = parent.BoundingRect;
                        var divider = handle.BoundingRect;
                        var gaps = capturedSplit.Children.Count - 1;
                        _dragSplitExtent = isHorizontal ? bounds.Width - gaps * divider.Width : bounds.Height - gaps * divider.Height;
                        if (_dragSplitExtent <= 0) return;
                        handle.SetPointerCapture(e.PointerId);
                        _draggingSplit = capturedSplit;
                        _draggingIndex = capturedIndex;
                        _dragLastCoord = isHorizontal ? e.Position.X : e.Position.Y;
                        Bump();
                    },
                    OnDoubleClick = e =>
                    {
                        e.StopPropagation();
                        var currentWeights = capturedSplit.Weights;
                        var half = (currentWeights[capturedIndex] + currentWeights[capturedIndex + 1]) / 2;
                        capturedSplit.ResizeChildren(capturedIndex, half, capturedIndex + 1, half);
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
        var isTabListOpen = string.Equals(_openTabListGroupId, group.Id, StringComparison.Ordinal);
        var capturedGroup = group;
        var stripState = GetOrCreateGroupStripState(group.Id);

        if (activePane is not null
            && !string.Equals(stripState.LastActivePaneId, activePane.Id, StringComparison.Ordinal))
        {
            var isInitial = stripState.LastActivePaneId is null;
            stripState.LastActivePaneId = activePane.Id;
            stripState.PendingRevealPaneId = activePane.Id;
            stripState.PendingRevealInstant = isInitial;
            stripState.PendingRevealRetries = 3;
        }
        else if (activePane is null)
        {
            stripState.LastActivePaneId = null;
            stripState.PendingRevealPaneId = null;
        }

        var stripChildren = new NodeList();

        if (isTopLeft && TopLeading?.Invoke() is { } leading)
        {
            stripChildren.Add(new Div
            {
                Key = "dock-strip-leading",
                Style = "display: inline-flex; flex-direction: row; align-items: center; flex-shrink: 0;",
                Children = [leading],
            });
        }

        // Tabs row
        var tabsRow = new NodeList();
        foreach (var pane in group.Panes)
        {
            var capturedPane = pane;
            var isSelected = activePane is not null && ReferenceEquals(activePane, pane);
            var isDraggedTab = _isDraggingTab && ReferenceEquals(_pendingDragPane, pane);
            var tabClass = isSelected ? "octopus-dock-tab active" : "octopus-dock-tab";
            if (isDraggedTab)
            {
                tabClass += " dragging";
            }

            var tabContent = new NodeList();
            AppendPaneLeadingGlyph(tabContent, pane);

            var displayTitle = string.IsNullOrWhiteSpace(pane.Title) ? pane.Id : pane.Title;
            var isRenaming = string.Equals(_renamingPaneId, pane.Id, StringComparison.Ordinal);
            if (isRenaming)
            {
                var renameInput = new AwAUI.UI.Input
                {
                    Key = $"tab-rename-{pane.Id}",
                    Value = _renameDraft,
                    Style = "height: 20px; width: 120px; min-width: 60px; padding: 0 4px; font-size: 12px; border-radius: 3px; border: 1px solid var(--arc-accent, #3b82f6); background: var(--arc-surface, transparent); color: var(--arc-foreground);",
                    Attributes =
                    {
                        ["data-slot"] = "dock-tab-rename-input",
                        ["data-pane-id"] = pane.Id,
                        ["data-window-region"] = "client",
                    },
                    OnInput = e => _renameDraft = e.Value,
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e => e.StopPropagation(),
                    OnKeyDown = e =>
                    {
                        if (string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                        {
                            e.PreventDefault();
                            CommitTabRename(capturedPane);
                        }
                        else if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                        {
                            e.PreventDefault();
                            CancelTabRename();
                        }
                    },
                    OnBlur = _ => CommitTabRename(capturedPane),
                };
                tabContent.Add(renameInput);
            }
            else
            {
                tabContent.Add(new Text(displayTitle)
                {
                    Class = "octopus-dock-tab-title",
                });
            }

            if (pane.IsDirty)
            {
                tabContent.Add(new Div
                {
                    Class = "octopus-dock-tab-dirty",
                    Style = "width:6px;height:6px;border-radius:50%;flex-shrink:0;background-color:var(--arc-accent,var(--arc-foreground));",
                    Attributes = { ["data-slot"] = "dock-tab-dirty" },
                });
            }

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
                    Children = [new Icon { Key = $"tab-close-icon:{pane.Id}", Document = ArcIcons.X, Size = "11px" }],
                };
                tabContent.Add(closeBtn);
            }

            var tabNode = new Div
            {
                Key = $"tab-{pane.Id}",
                Ref = GetOrCreateRef(_tabRefs, pane.Id),
                Class = tabClass,
                Attributes =
                {
                    ["data-slot"] = "dock-tab",
                    ["data-pane-id"] = pane.Id,
                    ["data-active"] = isSelected ? "true" : "false",
                    ["data-window-region"] = "client",
                    ["title"] = displayTitle,
                },
                OnPointerDown = e =>
                {
                    var isContextTrigger = e.Button == PointerButtons.Right
                        || (e.Button == PointerButtons.Left && e.Modifiers.HasFlag(KeyModifiers.Control));
                    if (isContextTrigger)
                    {
                        return;
                    }

                    e.StopPropagation();
                    if (e.Button == PointerButtons.Middle && capturedPane.CanClose)
                    {
                        ClosePane(capturedPane);
                        return;
                    }

                    if (e.Button == PointerButtons.Left || e.Buttons.HasFlag(PointerButtons.Left))
                    {
                        _suppressNextTabClick = false;
                        if (capturedPane.CanMove)
                        {
                            BeginTabPress(capturedPane, capturedGroup, e);
                        }
                    }
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (_suppressNextTabClick)
                    {
                        _suppressNextTabClick = false;
                        return;
                    }

                    ActivatePane(capturedPane);
                },
                OnDoubleClick = e =>
                {
                    if (OnRenamePane is null)
                    {
                        return;
                    }

                    e.StopPropagation();
                    BeginTabRename(capturedPane);
                },
                Children = tabContent,
            };

            tabsRow.Add(new ContextMenu
            {
                Key = $"tab-ctx-{pane.Id}",
                Items = BuildTabContextMenuItems(capturedPane, capturedGroup),
                Children = [tabNode],
            });
        }

        var leftFadeOpacity = stripState.LastLeftFadeOpacity >= 0f ? stripState.LastLeftFadeOpacity : 0f;
        var rightFadeOpacity = stripState.LastRightFadeOpacity >= 0f ? stripState.LastRightFadeOpacity : 0f;
        stripChildren.Add(new Div
        {
            Key = "dock-strip-tabs-viewport",
            Class = "octopus-dock-tabs-viewport",
            Attributes =
            {
                ["data-slot"] = "dock-tabs-viewport",
                ["data-overflow"] = stripState.HasOverflow ? "true" : "false",
                ["data-can-scroll-left"] = stripState.CanScrollLeft ? "true" : "false",
                ["data-can-scroll-right"] = stripState.CanScrollRight ? "true" : "false",
                ["data-window-region"] = "client",
            },
            Children =
            [
                new Div
                {
                    Key = "dock-strip-tabs",
                    Ref = stripState.ViewportRef,
                    ScrollController = stripState.ScrollController,
                    Class = "octopus-dock-tabs-row",
                    Attributes =
                    {
                        ["data-slot"] = "dock-tabs-row",
                        ["data-window-region"] = "client",
                    },
                    OnWheel = e => HandleTabsWheel(stripState, e),
                    Children = tabsRow,
                },
                new Div
                {
                    Key = "dock-strip-fade-left",
                    Ref = stripState.LeftFadeRef,
                    Class = "octopus-dock-tabs-fade left",
                    Style = FormattableString.Invariant($"opacity: {leftFadeOpacity:0.###};"),
                    Attributes =
                    {
                        ["aria-hidden"] = "true",
                        ["data-slot"] = "dock-tabs-fade-left",
                    },
                },
                new Div
                {
                    Key = "dock-strip-fade-right",
                    Ref = stripState.RightFadeRef,
                    Class = "octopus-dock-tabs-fade right",
                    Style = FormattableString.Invariant($"opacity: {rightFadeOpacity:0.###};"),
                    Attributes =
                    {
                        ["aria-hidden"] = "true",
                        ["data-slot"] = "dock-tabs-fade-right",
                    },
                },
            ],
        });

        // Inline "+" button right after the last tab
        var addButton = new Div
        {
            Key = "dock-strip-add",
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
                CloseAllPopovers();
                OnAddTabRequested?.Invoke(capturedGroup, e.Position.X);
            },
            Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
        };
        stripChildren.Add(addButton);

        // Flexible empty window-drag caption region
        var dragSpacer = new Div
        {
            Key = "dock-strip-spacer",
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

        // Right-side actions: overflow controls (only when tabs overflow) + per-group "..." menu + TopTrailing
        var rightActions = new NodeList();
        if (stripState.HasOverflow || isTabListOpen)
        {
            var scrollLeftLabel = AppLangResources.Get(AppLangResourceKind.TabStripScrollLeft);
            var scrollRightLabel = AppLangResources.Get(AppLangResourceKind.TabStripScrollRight);

            rightActions.Add(new Div
            {
                Key = "dock-scroll-left",
                Class = stripState.CanScrollLeft ? "octopus-dock-scroll-btn" : "octopus-dock-scroll-btn disabled",
                Attributes =
                {
                    ["data-action"] = "dock-scroll-tabs-left",
                    ["data-disabled"] = stripState.CanScrollLeft ? "false" : "true",
                    ["data-window-region"] = "client",
                    ["title"] = scrollLeftLabel,
                    ["aria-label"] = scrollLeftLabel,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (stripState.CanScrollLeft)
                    {
                        ScrollGroupTabsBy(stripState, -1);
                    }
                },
                Children = [new Icon { Document = ArcIcons.ChevronLeft, Size = "13px" }],
            });

            rightActions.Add(new Div
            {
                Key = "dock-scroll-right",
                Class = stripState.CanScrollRight ? "octopus-dock-scroll-btn" : "octopus-dock-scroll-btn disabled",
                Attributes =
                {
                    ["data-action"] = "dock-scroll-tabs-right",
                    ["data-disabled"] = stripState.CanScrollRight ? "false" : "true",
                    ["data-window-region"] = "client",
                    ["title"] = scrollRightLabel,
                    ["aria-label"] = scrollRightLabel,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (stripState.CanScrollRight)
                    {
                        ScrollGroupTabsBy(stripState, 1);
                    }
                },
                Children = [new Icon { Document = ArcIcons.ChevronRight, Size = "13px" }],
            });
        }

        // The split layout exposes group search even when the strip fits. Scrolling still depends on overflow.
        if ((ShowGroupTabPicker && group.Panes.Count > 0) || stripState.HasOverflow || isTabListOpen)
        {
            var allTabsLabel = AppLangResources.Get(AppLangResourceKind.TabStripAllTabs);
            rightActions.Add(new Div
            {
                Key = "dock-tabs-picker",
                Ref = stripState.PickerTriggerRef,
                Class = isTabListOpen ? "octopus-dock-tabs-picker-btn active" : "octopus-dock-tabs-picker-btn",
                Attributes =
                {
                    ["data-action"] = "dock-group-tabs-picker",
                    ["data-tab-count"] = group.Panes.Count.ToString(CultureInfo.InvariantCulture),
                    ["data-window-region"] = "client",
                    ["title"] = allTabsLabel,
                    ["aria-label"] = allTabsLabel,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToggleGroupTabList(capturedGroup.Id);
                },
                Children =
                [
                    new Text(group.Panes.Count.ToString(CultureInfo.InvariantCulture)),
                    new Icon { Document = ArcIcons.ChevronDown, Size = "12px" },
                ],
            });
        }

        if (ShowGroupTabPicker && UnwrapRoot(Workspace?.Root) is DockSplit && activePane is not null)
        {
            var maximized = ReferenceEquals(_maximizedGroup, group);
            var label = AppLangResources.Get(maximized ? AppLangResourceKind.TabGroupRestore : AppLangResourceKind.TabGroupMaximize);
            rightActions.Add(new Div
            {
                Key = "dock-group-zoom",
                Class = maximized ? "octopus-dock-action-btn restore-group" : "octopus-dock-action-btn",
                Attributes =
                {
                    ["data-action"] = "dock-group-zoom",
                    ["data-window-region"] = "client",
                    ["aria-label"] = label,
                    ["aria-pressed"] = maximized ? "true" : "false",
                    ["title"] = label,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToggleGroupSize(capturedGroup);
                },
                Children = [new Icon { Document = maximized ? ArcIcons.Minimize2 : ArcIcons.Maximize2, Size = "13px" }],
            });
        }

        rightActions.Add(new Div
        {
            Key = "dock-group-menu-btn",
            Ref = stripState.MenuTriggerRef,
            Class = isMenuOpen ? "octopus-dock-action-btn active" : "octopus-dock-action-btn",
            Attributes =
            {
                ["data-action"] = "dock-group-menu",
                ["data-window-region"] = "client",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.TabGroupActions),
            },
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                _openTabListGroupId = null;
                _tabListFilter = string.Empty;
                _openMenuGroupId = isMenuOpen ? null : capturedGroup.Id;
                Bump();
            },
            Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "14px" }],
        });

        if (isTopRight && TopTrailing is not null)
        {
            rightActions.Add(TopTrailing());
        }

        stripChildren.Add(new Div
        {
            Key = "dock-strip-actions",
            Class = "octopus-dock-strip-actions",
            Attributes = { ["data-window-region"] = "client" },
            OnPointerDown = e => e.StopPropagation(),
            Children = rightActions,
        });

        if (_isDraggingTab && string.Equals(_dropStripGroupId, group.Id, StringComparison.Ordinal))
        {
            var lineX = _hasDropLineVisualX ? _dropLineVisualX : _dropStripLineX;
            stripChildren.Add(new Div
            {
                Key = $"tab-drop-line-{group.Id}",
                Ref = _dropLineRef,
                Class = "octopus-dock-tab-drop-line",
                Style = string.Create(CultureInfo.InvariantCulture, $"left: {lineX:0.##}px;"),
                Attributes = { ["data-slot"] = "dock-tab-drop-line" },
            });
        }

        var strip = new Div
        {
            Ref = GetOrCreateRef(_groupStripRefs, group.Id),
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
            OnHydratePane?.Invoke(activePane);
            var warmIds = UpdateWarmPanesForGroup(group, activePane);
            for (var i = 0; i < group.Panes.Count; i++)
            {
                var candidate = group.Panes[i];
                if (!warmIds.Contains(candidate.Id))
                {
                    continue;
                }

                var resolved = candidate.ResolveContent();
                if (resolved is null)
                {
                    continue;
                }

                var isActivePane = ReferenceEquals(candidate, activePane);
                contentChildren.Add(new Div
                {
                    Key = $"pane-host-{candidate.Id}",
                    Style = isActivePane
                        ? "display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0; width: 100%; height: 100%;"
                        : "display: none;",
                    Attributes =
                    {
                        ["data-slot"] = "octopus-dock-pane-host",
                        ["data-pane-id"] = candidate.Id,
                        ["data-active"] = isActivePane ? "true" : "false",
                    },
                    Children = [resolved],
                });
            }
        }
        else if (EmptyContent is not null)
        {
            _warmPaneOrderByGroup.Remove(group.Id);
            contentChildren.Add(EmptyContent);
        }

        if (_isDraggingTab
            && string.Equals(_dropBodyGroupId, group.Id, StringComparison.Ordinal)
            && _dropBodyZone is { } dropZone)
        {
            var zoneSlug = dropZone switch
            {
                DockDropZone.Left => "left",
                DockDropZone.Right => "right",
                DockDropZone.Top => "top",
                DockDropZone.Bottom => "bottom",
                _ => "center",
            };

            contentChildren.Add(new Div
            {
                Key = $"drop-preview-{group.Id}",
                Class = $"octopus-dock-drop-preview {zoneSlug}",
                Attributes =
                {
                    ["data-slot"] = "dock-drop-preview",
                    ["data-drop-zone"] = zoneSlug,
                },
            });
        }

        var body = new Div
        {
            Ref = GetOrCreateRef(_groupBodyRefs, group.Id),
            Class = "octopus-dock-body",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-body",
                ["data-group-id"] = group.Id,
            },
            Children = contentChildren,
        };

        var groupChildren = new NodeList
        {
            strip,
            body,
            BuildGroupTabsPopover(capturedGroup, stripState, isTopRight, isTabListOpen),
            BuildGroupOverflowMenu(capturedGroup, stripState, isTopRight, isMenuOpen),
        };

        return new Div
        {
            Key = $"group-{group.Id}",
            Class = activePane is not null && ReferenceEquals(Workspace?.ActivePane, activePane)
                ? "octopus-dock-group focused" : "octopus-dock-group",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-group",
                ["data-group-id"] = group.Id,
            },
            Children = groupChildren,
        };
    }

    private void AppendPaneLeadingGlyph(NodeList container, DockPane pane)
    {
        var activityIndicator = ResolveActivityIndicator(pane);
        if (activityIndicator is { Slug: "running" })
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-activity",
                Style = "display: inline-flex; align-items: center; justify-content: center; width: 13px; height: 13px; flex-shrink: 0;",
                Attributes =
                {
                    ["data-slot"] = "dock-tab-activity",
                    ["data-activity"] = "running",
                },
                Children = [Octopus.App.Sidebar.AwSidebarStyles.BuildCalmRing(12)],
            });
            return;
        }

        if (activityIndicator is { Slug: "done" } doneActivity)
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-activity",
                Style = $"display: inline-flex; align-items: center; justify-content: center; width: 13px; height: 13px; flex-shrink: 0; color: {doneActivity.Color};",
                Attributes =
                {
                    ["data-slot"] = "dock-tab-activity",
                    ["data-activity"] = "done",
                },
                Children = [new Icon { Document = ArcIcons.Check, Size = "13px" }],
            });
            return;
        }

        if (pane.Icon is { } paneIcon)
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-icon",
                Style = "display: inline-flex; align-items: center; justify-content: center; flex-shrink: 0; opacity: 0.85;",
                Attributes = { ["data-slot"] = "dock-tab-icon" },
                Children = [new Icon { Document = paneIcon, Size = "13px" }],
            });
        }

        if (activityIndicator is { } activity)
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-activity",
                Style = $"width: 6px; height: 6px; border-radius: 50%; flex-shrink: 0; background-color: {activity.Color};",
                Attributes =
                {
                    ["data-slot"] = "dock-tab-activity",
                    ["data-activity"] = activity.Slug,
                },
            });
        }
    }

    private bool CanCreateAdditionalSplitGroup() =>
        Workspace is not null && SplitScreenPolicy.CanCreateSplitGroup(Workspace.AllGroups().Count());

    private string ResolvePopoverViewportStyle(DockGroup group, Ref<Element> triggerRef, double popoverWidth, bool isTopRight)
    {
        var viewportWidth = Root?.ViewportSize.Width ?? 0.0;
        if (_groupStripRefs.TryGetValue(group.Id, out var stripRef)
            && stripRef.Current is { } stripEl
            && triggerRef.Current is { } triggerEl)
        {
            var stripRect = stripEl.BoundingRect;
            var triggerRect = triggerEl.BoundingRect;
            if (stripRect.Width > 0.0 && triggerRect.Width > 0.0)
            {
                var top = stripRect.Bottom + 2.0;
                var desiredLeft = triggerRect.Right - popoverWidth;
                double minLeft;
                double maxLeft;
                if (stripRect.Width >= popoverWidth + 12.0)
                {
                    minLeft = Math.Max(6.0, stripRect.Left + 6.0);
                    maxLeft = viewportWidth > 0.0
                        ? Math.Max(minLeft, Math.Min(stripRect.Right - popoverWidth - 6.0, viewportWidth - popoverWidth - 6.0))
                        : Math.Max(minLeft, stripRect.Right - popoverWidth - 6.0);
                }
                else
                {
                    minLeft = 6.0;
                    maxLeft = viewportWidth > 0.0
                        ? Math.Max(6.0, viewportWidth - popoverWidth - 6.0)
                        : Math.Max(6.0, stripRect.Right - popoverWidth - 6.0);
                }

                var left = Math.Clamp(desiredLeft, minLeft, maxLeft);
                return FormattableString.Invariant(
                    $"position: absolute; top: {top:0.##}px; left: {left:0.##}px; width: {popoverWidth:0}px; z-index: 42;");
            }
        }

        var rightOffset = isTopRight ? "42px" : "8px";
        return FormattableString.Invariant(
            $"position: absolute; top: calc(var(--octopus-top-row-height, 34px) + 2px); right: {rightOffset}; width: {popoverWidth:0}px; z-index: 42;");
    }

    private Node BuildGroupTabsPopover(DockGroup group, GroupTabStripState stripState, bool isTopRight, bool isOpen)
    {
        if (!isOpen)
        {
            return new AwArcPopupSurface
            {
                Key = $"dock-tabs-popover-{group.Id}",
                Present = false,
                UsePortal = true,
                PortalZOrder = 42,
                Class = "octopus-floating-menu octopus-dock-tabs-popover",
                Side = "bottom",
                Origin = "top right",
                Slot = "dock-group-tabs-popover",
                StopPointerDown = true,
            };
        }

        const double popoverWidth = 276.0;
        var popoverStyle = ResolvePopoverViewportStyle(group, stripState.PickerTriggerRef, popoverWidth, isTopRight);
        var activePane = group.ActivePane;
        var query = _tabListFilter.Trim();

        var filtered = new List<DockPane>(group.Panes.Count);
        for (var i = 0; i < group.Panes.Count; i++)
        {
            var candidate = group.Panes[i];
            if (string.IsNullOrEmpty(query))
            {
                filtered.Add(candidate);
                continue;
            }

            var title = string.IsNullOrWhiteSpace(candidate.Title) ? candidate.Id : candidate.Title;
            if (title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || candidate.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(candidate);
            }
        }

        if (filtered.Count == 0)
        {
            _tabListHighlightIndex = 0;
        }
        else if (_tabListHighlightIndex < 0 || _tabListHighlightIndex >= filtered.Count)
        {
            _tabListHighlightIndex = 0;
        }

        var searchChildren = new NodeList
        {
            new Icon { Document = ArcIcons.Search, Size = "12px", Class = "octopus-dock-tabs-search-icon" },
            new AwAUI.UI.Input
            {
                Key = $"dock-tabs-search-{group.Id}",
                Ref = _tabListSearchRef,
                Value = _tabListFilter,
                Placeholder = AppLangResources.Get(AppLangResourceKind.TabStripFilterPlaceholder),
                Class = "octopus-dock-tabs-search-input",
                Attributes =
                {
                    ["data-slot"] = "dock-tabs-search",
                    ["data-window-region"] = "client",
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e => e.StopPropagation(),
                OnInput = e =>
                {
                    _tabListFilter = e.Value;
                    _tabListHighlightIndex = 0;
                    Bump();
                },
                OnKeyDown = e =>
                {
                    if (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        CloseAllPopovers();
                        Bump();
                    }
                    else if (e.PhysicalKey == PhysicalKey.ArrowDown || string.Equals(e.Key, "ArrowDown", StringComparison.Ordinal))
                    {
                        if (filtered.Count > 0)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            _tabListHighlightIndex = (_tabListHighlightIndex + 1) % filtered.Count;
                            Bump();
                        }
                    }
                    else if (e.PhysicalKey == PhysicalKey.ArrowUp || string.Equals(e.Key, "ArrowUp", StringComparison.Ordinal))
                    {
                        if (filtered.Count > 0)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            _tabListHighlightIndex = (_tabListHighlightIndex - 1 + filtered.Count) % filtered.Count;
                            Bump();
                        }
                    }
                    else if (e.PhysicalKey == PhysicalKey.Enter || string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                    {
                        if (filtered.Count > 0)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            var selected = filtered[Math.Clamp(_tabListHighlightIndex, 0, filtered.Count - 1)];
                            SelectPaneFromTabList(group, selected);
                        }
                    }
                },
            },
        };

        if (!string.IsNullOrEmpty(_tabListFilter))
        {
            searchChildren.Add(new Div
            {
                Class = "octopus-dock-tabs-search-clear",
                Attributes =
                {
                    ["data-action"] = "dock-tabs-search-clear",
                    ["title"] = AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryClearSearch),
                    ["data-window-region"] = "client",
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    _tabListFilter = string.Empty;
                    _tabListHighlightIndex = 0;
                    _focusTabListSearchOnNextLayout = true;
                    Bump();
                },
                Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
            });
        }

        var listRows = new NodeList();
        if (filtered.Count == 0)
        {
            listRows.Add(new Div
            {
                Class = "octopus-dock-tabs-popover-empty",
                Attributes = { ["data-slot"] = "dock-tabs-popover-empty" },
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.TabStripNoMatchingTabs))],
            });
        }
        else
        {
            for (var i = 0; i < filtered.Count; i++)
            {
                var candidate = filtered[i];
                var isSelected = activePane is not null && ReferenceEquals(candidate, activePane);
                var isHighlighted = i == _tabListHighlightIndex;
                var displayTitle = string.IsNullOrWhiteSpace(candidate.Title) ? candidate.Id : candidate.Title;

                var rowClass = "octopus-dock-tabs-popover-item";
                if (isSelected)
                {
                    rowClass += " active";
                }

                if (isHighlighted)
                {
                    rowClass += " highlighted";
                }

                var rowChildren = new NodeList();
                AppendPaneLeadingGlyph(rowChildren, candidate);
                rowChildren.Add(new Text(displayTitle)
                {
                    Class = "octopus-dock-tabs-popover-title",
                });

                if (candidate.IsDirty)
                {
                    rowChildren.Add(new Div
                    {
                        Class = "octopus-dock-tab-dirty",
                        Style = "width:6px;height:6px;border-radius:50%;flex-shrink:0;background-color:var(--arc-accent,var(--arc-foreground));",
                    });
                }

                if (isSelected)
                {
                    rowChildren.Add(new Div
                    {
                        Class = "octopus-dock-tabs-popover-check",
                        Children = [new Icon { Key = $"tab-pop-check:{candidate.Id}", Document = ArcIcons.Check, Size = "12px" }],
                    });
                }

                if (candidate.CanClose)
                {
                    rowChildren.Add(new Div
                    {
                        Class = "octopus-dock-tabs-popover-close",
                        Attributes =
                        {
                            ["data-action"] = "dock-tabs-popover-close",
                            ["data-pane-id"] = candidate.Id,
                            ["data-window-region"] = "client",
                            ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                        },
                        OnPointerDown = e => e.StopPropagation(),
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            ClosePane(candidate);
                        },
                        Children = [new Icon { Key = $"tab-pop-close:{candidate.Id}", Document = ArcIcons.X, Size = "11px" }],
                    });
                }

                listRows.Add(new Div
                {
                    Key = $"tab-list-row-{candidate.Id}",
                    Class = rowClass,
                    Attributes =
                    {
                        ["data-slot"] = "dock-tabs-popover-item",
                        ["data-pane-id"] = candidate.Id,
                        ["data-active"] = isSelected ? "true" : "false",
                        ["data-window-region"] = "client",
                        ["title"] = displayTitle,
                    },
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        SelectPaneFromTabList(group, candidate);
                    },
                    Children = rowChildren,
                });
            }
        }

        return new AwArcPopupSurface
        {
            Key = $"dock-tabs-popover-{group.Id}",
            Present = true,
            UsePortal = true,
            PortalZOrder = 42,
            Class = "octopus-floating-menu octopus-dock-tabs-popover",
            Side = "bottom",
            Origin = "top right",
            Style = popoverStyle,
            Slot = "dock-group-tabs-popover",
            StopPointerDown = true,
            Attributes = new AttributeDictionary
            {
                ["data-group-id"] = group.Id,
                ["data-window-region"] = "client",
            },
            Children =
            [
                new Div
                {
                    Class = "octopus-dock-tabs-search-row",
                    Children = searchChildren,
                },
                new Div { Class = "octopus-menu-divider" },
                new ScrollArea
                {
                    MaxHeight = "320px",
                    ShowFadeMask = true,
                    Children =
                    [
                        new Div
                        {
                            Class = "octopus-dock-tabs-popover-list",
                            Children = listRows,
                        },
                    ],
                },
            ],
        };
    }

    private Node BuildGroupOverflowMenu(DockGroup group, GroupTabStripState stripState, bool isTopRight, bool isOpen)
    {
        if (!isOpen)
        {
            return new AwArcPopupSurface
            {
                Key = $"dock-overflow-menu-{group.Id}",
                Present = false,
                UsePortal = true,
                PortalZOrder = 42,
                Class = "octopus-floating-menu",
                Side = "bottom",
                Origin = "top right",
                Slot = "dock-group-overflow-menu",
                StopPointerDown = true,
            };
        }

        var popoverStyle = ResolvePopoverViewportStyle(group, stripState.MenuTriggerRef, 176.0, isTopRight);
        var hasMultiple = group.Panes.Count > 1;
        var hasAny = group.Panes.Count > 0;
        var canSplitMore = hasAny && CanCreateAdditionalSplitGroup();

        var items = new NodeList();
        if (ShowGroupTabPicker && UnwrapRoot(Workspace?.Root) is DockSplit && group.ActivePane is not null)
        {
            var maximized = ReferenceEquals(_maximizedGroup, group);
            var label = AppLangResources.Get(maximized ? AppLangResourceKind.TabGroupRestore : AppLangResourceKind.TabGroupMaximize);
            items.Add(BuildMenuItem(maximized ? ArcIcons.Minimize2 : ArcIcons.Maximize2, label, true, () => ToggleGroupSize(group)));
        }
        items.AddRange([
            BuildMenuItem(ArcIcons.Columns2, AppLangResources.Get(AppLangResourceKind.SplitRight), enabled: canSplitMore, () =>
            {
                _openMenuGroupId = null;
                OnSplitRight?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.Rows2, AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow), enabled: canSplitMore, () =>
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
        ]);

        return new AwArcPopupSurface
        {
            Key = $"dock-overflow-menu-{group.Id}",
            Present = true,
            UsePortal = true,
            PortalZOrder = 42,
            Class = "octopus-floating-menu",
            Side = "bottom",
            Origin = "top right",
            Style = popoverStyle,
            Slot = "dock-group-overflow-menu",
            StopPointerDown = true,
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

    private IReadOnlyList<ArcMenuItem> BuildTabContextMenuItems(DockPane pane, DockGroup group)
    {
        var hasOtherClosable = group.Panes.Any(p => p.CanClose && !ReferenceEquals(p, pane));
        var hasAnyClosable = group.Panes.Any(static p => p.CanClose);
        var canCreateSplitGroup = CanCreateAdditionalSplitGroup();
        var canSplitLeft = canCreateSplitGroup
            && (OnSplitPaneLeft is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var canSplitRight = canCreateSplitGroup
            && (OnSplitPaneRight is not null
                || OnSplitRight is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var canSplitUp = canCreateSplitGroup
            && (OnSplitPaneUp is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var canSplitDown = canCreateSplitGroup
            && (OnSplitPaneDown is not null
                || OnSplitDown is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var isFileTab = IsPaneFileTab?.Invoke(pane) == true;
        var isDetached = IsPaneDetached?.Invoke(pane) == true;

        var items = new List<ArcMenuItem>();
        if (OnRenamePane is not null)
        {
            items.Add(new ArcMenuItem(
                Id: "rename-tab",
                Label: AppLangResources.Get(AppLangResourceKind.Rename),
                Icon: ArcIcons.Pencil,
                OnClick: () => BeginTabRename(pane)));
            items.Add(ArcMenuItem.Separator("tab-ctx-sep-rename"));
        }

        if (isFileTab && (OnOpenPaneExternal is not null || OnRevealPaneFile is not null || OnCopyPanePath is not null))
        {
            if (OnOpenPaneExternal is not null)
            {
                items.Add(new ArcMenuItem(
                    Id: "open-external",
                    Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenExternal),
                    Icon: ArcIcons.ExternalLink,
                    OnClick: () => OnOpenPaneExternal(pane)));
            }

            if (OnRevealPaneFile is not null)
            {
                items.Add(new ArcMenuItem(
                    Id: "reveal-file",
                    Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                    Icon: ArcIcons.FolderOpen,
                    OnClick: () => OnRevealPaneFile(pane)));
            }

            if (OnCopyPanePath is not null)
            {
                items.Add(new ArcMenuItem(
                    Id: "copy-path",
                    Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                    Icon: ArcIcons.Copy,
                    OnClick: () => OnCopyPanePath(pane)));
            }

            items.Add(ArcMenuItem.Separator("tab-ctx-sep-file"));
        }

        items.Add(new ArcMenuItem(
            Id: "split-left",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupLeft),
            Icon: ArcIcons.Columns2,
            IsEnabled: canSplitLeft,
            OnClick: () => SplitPaneLeft(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "split-right",
            Label: AppLangResources.Get(AppLangResourceKind.SplitRight),
            Icon: ArcIcons.Columns2,
            IsEnabled: canSplitRight,
            OnClick: () => SplitPaneRight(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "split-up",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupAbove),
            Icon: ArcIcons.Rows2,
            IsEnabled: canSplitUp,
            OnClick: () => SplitPaneUp(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "split-down",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow),
            Icon: ArcIcons.Rows2,
            IsEnabled: canSplitDown,
            OnClick: () => SplitPaneDown(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "open-in-new-window",
            Label: AppLangResources.Get(isDetached ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow),
            Icon: ArcIcons.ExternalLink,
            IsEnabled: OnDetachTabRequested is not null,
            OnClick: () => OnDetachTabRequested?.Invoke(pane)));
        items.Add(ArcMenuItem.Separator("tab-ctx-sep-close"));
        items.Add(new ArcMenuItem(
            Id: "close-tab",
            Label: AppLangResources.Get(AppLangResourceKind.CloseItem),
            Icon: ArcIcons.X,
            IsEnabled: pane.CanClose,
            OnClick: () => ClosePane(pane)));
        items.Add(new ArcMenuItem(
            Id: "close-other-tabs",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers),
            Icon: ArcIcons.X,
            IsEnabled: hasOtherClosable,
            OnClick: () => CloseOtherPanesInGroup(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "close-all-tabs",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll),
            Icon: ArcIcons.X,
            IsEnabled: hasAnyClosable,
            OnClick: () => CloseAllPanesInGroup(group)));
        return items;
    }

    private (string Slug, string Color)? ResolveActivityIndicator(DockPane pane)
    {
        if (pane.Metadata.TryGetValue("activity", out var activity) && !string.IsNullOrWhiteSpace(activity))
        {
            if (activity.Equals("waiting", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("attention", StringComparison.OrdinalIgnoreCase))
            {
                return ("attention", "var(--arc-warning, #f59e0b)");
            }

            if (activity.Equals("working", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("running", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("busy", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("active", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return ("running", "var(--arc-accent, #3b82f6)");
            }

            if (activity.Equals("done", StringComparison.OrdinalIgnoreCase))
            {
                return ("done", "var(--arc-success, #22c55e)");
            }

            if (activity.Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                return ("error", "var(--arc-danger, #ef4444)");
            }
        }

        if (IsPaneActiveIndicator?.Invoke(pane) == true)
        {
            return ("running", "var(--arc-accent, #3b82f6)");
        }

        return null;
    }

    private void SplitPaneRight(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneRight is not null)
        {
            OnSplitPaneRight(pane);
        }
        else if (OnSplitRight is not null)
        {
            ActivatePane(pane);
            OnSplitRight(group);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Right);
        }

        Bump();
    }

    public void BeginTabRename(DockPane pane)
    {
        _openMenuGroupId = null;
        _renamingPaneId = pane.Id;
        _renameDraft = pane.Title;
        Bump();
    }

    private void CommitTabRename(DockPane pane)
    {
        if (!string.Equals(_renamingPaneId, pane.Id, StringComparison.Ordinal))
        {
            return;
        }

        var next = _renameDraft.Trim();
        _renamingPaneId = null;
        _renameDraft = "";
        if (!string.IsNullOrEmpty(next) && !string.Equals(next, pane.Title, StringComparison.Ordinal))
        {
            pane.Title = next;
            OnRenamePane?.Invoke(pane, next);
        }

        Bump();
    }

    private void CancelTabRename()
    {
        if (_renamingPaneId is null)
        {
            return;
        }

        _renamingPaneId = null;
        _renameDraft = "";
        Bump();
    }

    private void SplitPaneLeft(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneLeft is not null)
        {
            OnSplitPaneLeft(pane);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Left);
        }

        Bump();
    }

    private void SplitPaneUp(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneUp is not null)
        {
            OnSplitPaneUp(pane);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Top);
        }

        Bump();
    }

    private void SplitPaneDown(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneDown is not null)
        {
            OnSplitPaneDown(pane);
        }
        else if (OnSplitDown is not null)
        {
            ActivatePane(pane);
            OnSplitDown(group);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Bottom);
        }

        Bump();
    }

    private void CloseOtherPanesInGroup(DockPane keepPane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnCloseOtherTabs is not null)
        {
            OnCloseOtherTabs(keepPane);
        }
        else
        {
            var toClose = group.Panes.Where(p => p.CanClose && !ReferenceEquals(p, keepPane)).ToArray();
            foreach (var candidate in toClose)
            {
                ClosePane(candidate);
            }
        }

        Bump();
    }

    private void CloseAllPanesInGroup(DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnCloseAllPanes is not null)
        {
            OnCloseAllPanes(group);
        }
        else
        {
            var toClose = group.Panes.Where(static p => p.CanClose).ToArray();
            foreach (var candidate in toClose)
            {
                ClosePane(candidate);
            }
        }

        Bump();
    }

    private void ActivatePane(DockPane pane)
    {
        _suppressWorkspaceBumpDepth++;
        try
        {
            OnHydratePane?.Invoke(pane);
            if (OnActivatePane is not null)
            {
                OnActivatePane(pane);
            }
            else
            {
                Workspace?.ActivatePane(pane);
            }

            if (pane.Group is { } group)
            {
                RequestRevealPane(group.Id, pane.Id, instant: false);
            }

            _workspaceBumpPending = true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    private void ClosePane(DockPane pane)
    {
        _suppressWorkspaceBumpDepth++;
        try
        {
            if (OnClosePane is not null)
            {
                OnClosePane(pane);
            }
            else
            {
                Workspace?.ClosePane(pane);
            }

            _workspaceBumpPending = true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    private static Ref<Element> GetOrCreateRef(Dictionary<string, Ref<Element>> map, string key)
    {
        if (!map.TryGetValue(key, out var r))
        {
            r = new Ref<Element>();
            map[key] = r;
        }

        return r;
    }

    private HashSet<string> UpdateWarmPanesForGroup(DockGroup group, DockPane activePane)
    {
        if (!_warmPaneOrderByGroup.TryGetValue(group.Id, out var order))
        {
            order = new List<string>(MaxWarmMountedPanesPerGroup + 1);
            _warmPaneOrderByGroup[group.Id] = order;
        }

        _groupPaneIdsScratch.Clear();
        for (var i = 0; i < group.Panes.Count; i++)
        {
            _groupPaneIdsScratch.Add(group.Panes[i].Id);
        }

        for (var i = order.Count - 1; i >= 0; i--)
        {
            if (!_groupPaneIdsScratch.Contains(order[i]))
            {
                order.RemoveAt(i);
            }
        }

        order.Remove(activePane.Id);
        order.Add(activePane.Id);

        while (order.Count > MaxWarmMountedPanesPerGroup)
        {
            order.RemoveAt(0);
        }

        _warmSetScratch.Clear();
        for (var i = 0; i < order.Count; i++)
        {
            _warmSetScratch.Add(order[i]);
        }

        return _warmSetScratch;
    }

    private void PruneStaleRefs()
    {
        if (Workspace is null)
        {
            ClearGroupStripStates();
            _groupStripRefs.Clear();
            _groupBodyRefs.Clear();
            _tabRefs.Clear();
            _warmPaneOrderByGroup.Clear();
            return;
        }

        _liveGroupsScratch.Clear();
        _livePanesScratch.Clear();
        foreach (var set in _panesByGroupScratch.Values)
        {
            set.Clear();
        }

        foreach (var group in Workspace.AllGroups())
        {
            _liveGroupsScratch.Add(group.Id);
            if (!_panesByGroupScratch.TryGetValue(group.Id, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _panesByGroupScratch[group.Id] = set;
            }

            for (var i = 0; i < group.Panes.Count; i++)
            {
                var paneId = group.Panes[i].Id;
                _livePanesScratch.Add(paneId);
                set.Add(paneId);
            }
        }

        RemoveStaleKeys(_groupStripRefs, _liveGroupsScratch);
        RemoveStaleKeys(_groupBodyRefs, _liveGroupsScratch);
        RemoveStaleKeys(_tabRefs, _livePanesScratch);
        PruneStaleGroupStripStates(_liveGroupsScratch);

        if (!string.IsNullOrEmpty(_openMenuGroupId) && !_liveGroupsScratch.Contains(_openMenuGroupId))
        {
            _openMenuGroupId = null;
        }

        if (!string.IsNullOrEmpty(_openTabListGroupId) && !_liveGroupsScratch.Contains(_openTabListGroupId))
        {
            _openTabListGroupId = null;
            _tabListFilter = string.Empty;
        }

        List<string>? staleWarmGroups = null;
        foreach (var (groupId, order) in _warmPaneOrderByGroup)
        {
            if (!_liveGroupsScratch.Contains(groupId) || !_panesByGroupScratch.TryGetValue(groupId, out var memberSet))
            {
                staleWarmGroups ??= [];
                staleWarmGroups.Add(groupId);
            }
            else
            {
                for (var i = order.Count - 1; i >= 0; i--)
                {
                    if (!memberSet.Contains(order[i]))
                    {
                        order.RemoveAt(i);
                    }
                }
            }
        }

        if (staleWarmGroups is not null)
        {
            foreach (var groupId in staleWarmGroups)
            {
                _warmPaneOrderByGroup.Remove(groupId);
                _panesByGroupScratch.Remove(groupId);
            }
        }
    }

    private static void RemoveStaleKeys(Dictionary<string, Ref<Element>> map, HashSet<string> liveKeys)
    {
        List<string>? stale = null;
        foreach (var key in map.Keys)
        {
            if (!liveKeys.Contains(key))
            {
                stale ??= [];
                stale.Add(key);
            }
        }

        if (stale is null)
        {
            return;
        }

        for (var i = 0; i < stale.Count; i++)
        {
            map.Remove(stale[i]);
        }
    }

    private void BeginTabPress(DockPane pane, DockGroup group, PointerEvent e)
    {
        CancelAllSettleAnimations();
        _pendingDragPane = pane;
        _pendingDragGroup = group;
        _dragPointerId = e.PointerId;
        _dragStartX = e.Position.X;
        _dragStartY = e.Position.Y;
        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;
        _isDraggingTab = false;

        if (_tabRefs.TryGetValue(pane.Id, out var tabRef) && tabRef.Current is { IsAttached: true } tabEl)
        {
            var tabRect = tabEl.BoundingRect;
            if (tabRect.Width > 0.0 && tabRect.Height > 0.0)
            {
                _dragGrabOffsetX = Math.Clamp(e.Position.X - tabRect.X, 0.0, tabRect.Width);
                _dragGrabOffsetY = Math.Clamp(e.Position.Y - tabRect.Y, 0.0, tabRect.Height);
                _dragTabWidth = tabRect.Width;
                _dragTabHeight = tabRect.Height;
            }
            else
            {
                _dragGrabOffsetX = 48.0;
                _dragGrabOffsetY = 13.0;
                _dragTabWidth = 0.0;
                _dragTabHeight = 26.0;
            }
        }
        else
        {
            _dragGrabOffsetX = 48.0;
            _dragGrabOffsetY = 13.0;
            _dragTabWidth = 0.0;
            _dragTabHeight = 26.0;
        }

        ClearDropTargets();
    }

    private void HandleContainerPointerMove(PointerEvent e)
    {
        if (_draggingSplit is not null)
        {
            var isHorizontal = _draggingSplit.Orientation == DockOrientation.Horizontal;
            var current = isHorizontal ? e.Position.X : e.Position.Y;
            var delta = current - _dragLastCoord;
            if (Math.Abs(delta) < 0.5)
            {
                return;
            }

            _dragLastCoord = current;
            // Arc expects fractions of this split, not window pixels. Keep the two adjacent strips usable.
            var minimum = (isHorizontal ? 220.0 : 132.0) / _dragSplitExtent;
            _draggingSplit.ResizeDivider(_draggingIndex, delta / _dragSplitExtent, minimum);
            Bump();
            return;
        }

        if (_pendingDragPane is null)
        {
            return;
        }

        var justEnteredDrag = false;
        if (!_isDraggingTab)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                ResetTabDragState(clearSuppressClick: false);
                return;
            }

            var dx = e.Position.X - _dragStartX;
            var dy = e.Position.Y - _dragStartY;
            if (Math.Sqrt((dx * dx) + (dy * dy)) <= DragThreshold)
            {
                return;
            }

            justEnteredDrag = true;
            _isDraggingTab = true;
            _suppressNextTabClick = true;
            CloseAllPopovers();
            _layoutRootRef.Current?.SetPointerCapture(e.PointerId);
            _layoutRootRef.Current?.Focus();

            if (_pendingDragGroup is not null)
            {
                _stripDragSession = CaptureOriginStripDragSession(_pendingDragGroup, _pendingDragPane);
            }
        }

        var prevStripGroupId = _dropStripGroupId;
        var prevBodyGroupId = _dropBodyGroupId;
        var prevBodyZone = _dropBodyZone;

        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;
        UpdateTabDropTarget(e.Position.X, e.Position.Y);
        UpdateGhostPosition(e.Position.X, e.Position.Y, animateYCorrection: !justEnteredDrag);

        if (justEnteredDrag)
        {
            StartGhostLiftScale();
            _dropLineVisualX = _dropStripLineX;
            _hasDropLineVisualX = _dropStripGroupId is not null;
        }
        else if (_dropStripGroupId is not null)
        {
            if (string.Equals(prevStripGroupId, _dropStripGroupId, StringComparison.Ordinal) && _hasDropLineVisualX)
            {
                AnimateDropLineTo(_dropStripLineX);
            }
            else
            {
                _dropLineXMotion?.Stop();
                _dropLineVisualX = _dropStripLineX;
                _hasDropLineVisualX = true;
                ApplyDropLineVisualX();
            }
        }
        else
        {
            _dropLineXMotion?.Stop();
            _hasDropLineVisualX = false;
        }

        ApplyGhostTransform();

        var structuralChange = justEnteredDrag
            || _dragGhostRef.Current is null
            || !string.Equals(prevStripGroupId, _dropStripGroupId, StringComparison.Ordinal)
            || !string.Equals(prevBodyGroupId, _dropBodyGroupId, StringComparison.Ordinal)
            || prevBodyZone != _dropBodyZone;

        if (structuralChange)
        {
            Bump();
        }

        e.StopPropagation();
    }

    private void HandleContainerPointerUp(PointerEvent e)
    {
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            Bump();
            return;
        }

        if (_pendingDragPane is null)
        {
            return;
        }

        if (!_isDraggingTab)
        {
            ResetTabDragState(clearSuppressClick: false);
            return;
        }

        _layoutRootRef.Current?.ReleasePointerCapture(e.PointerId);
        UpdateTabDropTarget(e.Position.X, e.Position.Y);
        UpdateGhostPosition(e.Position.X, e.Position.Y, animateYCorrection: false);

        var draggedPane = _pendingDragPane;
        var stripGroupId = _dropStripGroupId;
        var stripInsertIndex = _dropStripInsertIndex;
        var bodyGroupId = _dropBodyGroupId;
        var bodyZone = _dropBodyZone;

        CapturePendingFlipStarts(draggedPane);
        ResetTabDragState(clearSuppressClick: false);

        if (stripGroupId is not null && Workspace?.FindGroup(stripGroupId) is { } targetStripGroup)
        {
            TryReorderOrDockTab(draggedPane, targetStripGroup, stripInsertIndex);
        }
        else if (bodyGroupId is not null
            && bodyZone is { } zone
            && Workspace?.FindGroup(bodyGroupId) is { } targetBodyGroup)
        {
            if (zone == DockDropZone.Center)
            {
                if (!ReferenceEquals(draggedPane.Group, targetBodyGroup))
                {
                    TryReorderOrDockTab(draggedPane, targetBodyGroup, null);
                }
            }
            else
            {
                TrySplitDockTab(draggedPane, targetBodyGroup, zone);
            }
        }

        Bump();
        e.StopPropagation();
    }

    private void HandleContainerPointerCancel(PointerEvent e)
    {
        var changed = false;
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            changed = true;
        }

        if (_pendingDragPane is not null || _isDraggingTab)
        {
            _layoutRootRef.Current?.ReleasePointerCapture(e.PointerId);
            if (_isDraggingTab && _pendingDragPane is { } cancelledPane)
            {
                CapturePendingFlipStarts(cancelledPane);
            }

            ResetTabDragState(clearSuppressClick: true);
            changed = true;
        }

        if (changed)
        {
            Bump();
        }
    }

    private void HandleContainerKeyDown(KeyEvent e)
    {
        if (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal))
        {
            if (_isDraggingTab)
            {
                _layoutRootRef.Current?.ReleasePointerCapture(_dragPointerId);
                if (_pendingDragPane is { } cancelledPane)
                {
                    CapturePendingFlipStarts(cancelledPane);
                }

                ResetTabDragState(clearSuppressClick: true);
                Bump();
                e.StopPropagation();
                return;
            }

            if (!string.IsNullOrEmpty(_openMenuGroupId) || !string.IsNullOrEmpty(_openTabListGroupId))
            {
                CloseAllPopovers();
                Bump();
                e.StopPropagation();
            }
            else if (_maximizedGroup is { } zoomed)
            {
                ToggleGroupSize(zoomed);
                e.StopPropagation();
            }
        }
    }

    private void UpdateTabDropTarget(double pointerX, double pointerY)
    {
        ClearDropTargets();
        if (Workspace is null || _pendingDragPane is null)
        {
            ResetOriginStripDisplacements();
            ResetCrossGroupParting();
            return;
        }

        var groups = Workspace.AllGroups().ToList();

        // 1. Tab strip hit-test (takes precedence for same-group and cross-group tab reorder)
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (!_groupStripRefs.TryGetValue(group.Id, out var stripRef)
                || stripRef.Current is not { } stripEl)
            {
                continue;
            }

            var stripRect = stripEl.BoundingRect;
            if (stripRect.Width <= 0.0 || stripRect.Height <= 0.0 || !ContainsPoint(stripRect, pointerX, pointerY))
            {
                continue;
            }

            var hasStripState = _groupStripStates.TryGetValue(group.Id, out var stripState);
            var viewportRect = hasStripState && stripState?.ViewportRef.Current is { } viewportEl
                ? viewportEl.BoundingRect
                : stripRect;
            var hasViewportBounds = viewportRect.Width > 0.0;
            var scrollX = hasStripState && stripState is not null ? stripState.ScrollController.OffsetX : 0.0;

            // Same-group drag: hit-test against untransformed rest slots and smoothly slide siblings out of the way.
            if (_stripDragSession is { } session
                && string.Equals(session.GroupId, group.Id, StringComparison.Ordinal)
                && session.Entries.Count > 0)
            {
                ResetCrossGroupParting();

                var pointerContentX = pointerX - (hasViewportBounds ? viewportRect.X : stripRect.X) + scrollX;
                var insertIndex = session.Entries.Count;
                for (var i = 0; i < session.Entries.Count; i++)
                {
                    var entry = session.Entries[i];
                    var midX = entry.RestContentLeft + (entry.Width * 0.5);
                    if (pointerContentX < midX)
                    {
                        insertIndex = i;
                        break;
                    }
                }

                var targetSlot = insertIndex > session.OriginIndex ? insertIndex - 1 : insertIndex;
                targetSlot = Math.Clamp(targetSlot, 0, session.Entries.Count - 1);
                session.TargetIndex = targetSlot;

                ApplyOriginStripDisplacements(session);

                var slotContentLeft = ComputeOriginSlotContentLeft(session, targetSlot);
                var lineContentX = slotContentLeft - 1.0;

                var lineViewportX = (hasViewportBounds ? viewportRect.X : stripRect.X) + lineContentX - scrollX;
                if (hasViewportBounds)
                {
                    lineViewportX = Math.Clamp(lineViewportX, viewportRect.X, viewportRect.Right);
                }

                _dropStripGroupId = group.Id;
                _dropStripInsertIndex = insertIndex;
                _dropStripLineX = Math.Clamp(lineViewportX - stripRect.X, 2.0, Math.Max(2.0, stripRect.Width - 4.0));
                return;
            }

            // Cross-group strip hover: relax origin strip back to rest and gently part tabs in the target strip.
            ResetOriginStripDisplacements();

            var crossInsertIndex = group.Panes.Count;
            var crossLineViewportX = (hasViewportBounds ? viewportRect.X : stripRect.X) + 4.0;
            double? lastTabRight = null;
            var foundSlot = false;

            for (var i = 0; i < group.Panes.Count; i++)
            {
                var pane = group.Panes[i];
                if (!_tabRefs.TryGetValue(pane.Id, out var tabRef) || tabRef.Current is not { } tabEl)
                {
                    continue;
                }

                var tabRect = tabEl.BoundingRect;
                if (tabRect.Width <= 0.0)
                {
                    continue;
                }

                var appliedOffset = _crossGroupTabMotions.TryGetValue(pane.Id, out var activeMotion)
                    ? activeMotion.CurrentOffsetX
                    : 0.0;
                var restLeft = tabRect.X - appliedOffset;
                var restRight = restLeft + tabRect.Width;

                if (hasViewportBounds && (restRight < viewportRect.X || restLeft > viewportRect.Right))
                {
                    continue;
                }

                var midX = restLeft + (tabRect.Width * 0.5);
                if (pointerX < midX)
                {
                    crossInsertIndex = i;
                    crossLineViewportX = restLeft - 1.0;
                    foundSlot = true;
                    break;
                }

                lastTabRight = restRight;
            }

            if (!foundSlot && lastTabRight.HasValue)
            {
                crossLineViewportX = lastTabRight.Value + 1.0;
            }

            if (hasViewportBounds)
            {
                crossLineViewportX = Math.Clamp(crossLineViewportX, viewportRect.X, viewportRect.Right);
            }

            ApplyCrossGroupParting(group, crossInsertIndex);

            _dropStripGroupId = group.Id;
            _dropStripInsertIndex = crossInsertIndex;
            _dropStripLineX = Math.Clamp(crossLineViewportX - stripRect.X, 2.0, Math.Max(2.0, stripRect.Width - 4.0));
            return;
        }

        // Pointer left all tab strips: spring any parted tabs back to rest.
        ResetOriginStripDisplacements();
        ResetCrossGroupParting();

        // 2. Group body hit-test (Left / Right / Top / Bottom split or Center cross-group merge)
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (!_groupBodyRefs.TryGetValue(group.Id, out var bodyRef)
                || bodyRef.Current is not { } bodyEl)
            {
                continue;
            }

            var bodyRect = bodyEl.BoundingRect;
            if (bodyRect.Width <= 0.0 || bodyRect.Height <= 0.0 || !ContainsPoint(bodyRect, pointerX, pointerY))
            {
                continue;
            }

            var isSelfGroup = ReferenceEquals(_pendingDragPane.Group, group)
                || ReferenceEquals(_pendingDragGroup, group);
            var isSelfSinglePane = isSelfGroup && group.Panes.Count <= 1;
            var zone = ComputeBodyDropZone(
                pointerX - bodyRect.X,
                pointerY - bodyRect.Y,
                bodyRect.Width,
                bodyRect.Height,
                isSelfSinglePane);

            if (zone == DockDropZone.Center && isSelfGroup)
            {
                zone = null;
            }

            if (zone is not null && zone != DockDropZone.Center)
            {
                var createsAdditionalGroup = _pendingDragPane.Group is null || _pendingDragPane.Group.Panes.Count > 1;
                if (createsAdditionalGroup && !SplitScreenPolicy.CanCreateSplitGroup(groups.Count))
                {
                    zone = null;
                }
            }

            if (zone is not null)
            {
                _dropBodyGroupId = group.Id;
                _dropBodyZone = zone;
            }

            return;
        }
    }

    private (bool UseSpring, UIClock? Clock) ResolveDragMotion()
    {
        var clock = ClockOverride ?? Root?.Clock;
        var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        return (level == ArcMotionLevel.Full && clock is not null, clock);
    }

    private TabStripDragSession? CaptureOriginStripDragSession(DockGroup group, DockPane draggedPane)
    {
        var originIndex = group.IndexOf(draggedPane);
        if (originIndex < 0)
        {
            return null;
        }

        var hasStripState = _groupStripStates.TryGetValue(group.Id, out var stripState);
        var hasStripRef = _groupStripRefs.TryGetValue(group.Id, out var stripRef);
        var viewportEl = hasStripState ? stripState?.ViewportRef.Current : null;
        var stripEl = hasStripRef ? stripRef?.Current : null;
        var anchorRect = viewportEl is { IsAttached: true }
            ? viewportEl.BoundingRect
            : (stripEl is { IsAttached: true } ? stripEl.BoundingRect : default);
        var scrollX = hasStripState && stripState is not null ? stripState.ScrollController.OffsetX : 0.0;

        var entries = new List<TabSlideMotion>(group.Panes.Count);
        var matchedOriginIndex = -1;
        for (var i = 0; i < group.Panes.Count; i++)
        {
            var pane = group.Panes[i];
            if (!_tabRefs.TryGetValue(pane.Id, out var tabRef) || tabRef.Current is not { IsAttached: true } tabEl)
            {
                continue;
            }

            var tabRect = tabEl.BoundingRect;
            if (tabRect.Width <= 0.0)
            {
                continue;
            }

            if (ReferenceEquals(pane, draggedPane))
            {
                matchedOriginIndex = entries.Count;
            }

            var restContentLeft = tabRect.X - anchorRect.X + scrollX;
            entries.Add(new TabSlideMotion(pane.Id, tabEl, restContentLeft, tabRect.Width));
        }

        if (matchedOriginIndex < 0 || entries.Count == 0)
        {
            return null;
        }

        var gap = 2.0;
        if (entries.Count >= 2)
        {
            var measuredGap = entries[1].RestContentLeft - (entries[0].RestContentLeft + entries[0].Width);
            if (measuredGap >= 0.0 && measuredGap <= 16.0)
            {
                gap = measuredGap;
            }
        }

        return new TabStripDragSession(group.Id, matchedOriginIndex, gap, entries);
    }

    private void ApplyOriginStripDisplacements(TabStripDragSession session)
    {
        var (useSpring, clock) = ResolveDragMotion();
        var cursorLeft = session.Entries[0].RestContentLeft;

        for (var slot = 0; slot < session.Entries.Count; slot++)
        {
            var origIdx = GetOriginalIndexAtSlot(session.OriginIndex, session.TargetIndex, slot);
            var entry = session.Entries[origIdx];
            var targetOffset = cursorLeft - entry.RestContentLeft;
            if (Math.Abs(entry.TargetOffsetX - targetOffset) > 0.1)
            {
                entry.AnimateOffset(targetOffset, clock, useSpring);
            }

            cursorLeft += entry.Width + session.Gap;
        }
    }

    private void ResetOriginStripDisplacements()
    {
        if (_stripDragSession is not { } session)
        {
            return;
        }

        session.TargetIndex = session.OriginIndex;
        var (useSpring, clock) = ResolveDragMotion();
        for (var i = 0; i < session.Entries.Count; i++)
        {
            var entry = session.Entries[i];
            if (Math.Abs(entry.TargetOffsetX) > 0.1 || Math.Abs(entry.CurrentOffsetX) > 0.1)
            {
                entry.AnimateOffset(0.0, clock, useSpring);
            }
        }
    }

    private static double ComputeOriginSlotContentLeft(TabStripDragSession session, int targetSlot)
    {
        var left = session.Entries[0].RestContentLeft;
        for (var slot = 0; slot < targetSlot; slot++)
        {
            var origIdx = GetOriginalIndexAtSlot(session.OriginIndex, session.TargetIndex, slot);
            left += session.Entries[origIdx].Width + session.Gap;
        }

        return left;
    }

    private static int GetOriginalIndexAtSlot(int originIndex, int targetIndex, int slot)
    {
        if (slot == targetIndex)
        {
            return originIndex;
        }

        if (targetIndex > originIndex)
        {
            return slot >= originIndex && slot < targetIndex ? slot + 1 : slot;
        }

        if (targetIndex < originIndex)
        {
            return slot > targetIndex && slot <= originIndex ? slot - 1 : slot;
        }

        return slot;
    }

    private void ApplyCrossGroupParting(DockGroup group, int insertIndex)
    {
        if (string.Equals(_crossGroupPartGroupId, group.Id, StringComparison.Ordinal)
            && _crossGroupPartInsertIndex == insertIndex)
        {
            return;
        }

        if (!string.Equals(_crossGroupPartGroupId, group.Id, StringComparison.Ordinal))
        {
            ResetCrossGroupParting();
        }

        _crossGroupPartGroupId = group.Id;
        _crossGroupPartInsertIndex = insertIndex;

        var (useSpring, clock) = ResolveDragMotion();
        for (var i = 0; i < group.Panes.Count; i++)
        {
            var pane = group.Panes[i];
            if (!_tabRefs.TryGetValue(pane.Id, out var tabRef) || tabRef.Current is not { IsAttached: true } tabEl)
            {
                continue;
            }

            var targetOffset = 0.0;
            if (i == insertIndex - 1)
            {
                targetOffset = -CrossGroupPartOffsetPx * 0.5;
            }
            else if (i >= insertIndex)
            {
                targetOffset = CrossGroupPartOffsetPx;
            }

            if (!_crossGroupTabMotions.TryGetValue(pane.Id, out var motion))
            {
                if (Math.Abs(targetOffset) < 0.1)
                {
                    continue;
                }

                motion = new TabSlideMotion(pane.Id, tabEl, 0.0, tabEl.BoundingRect.Width);
                _crossGroupTabMotions[pane.Id] = motion;
            }

            motion.AnimateOffset(targetOffset, clock, useSpring);
        }
    }

    private void ResetCrossGroupParting()
    {
        if (_crossGroupTabMotions.Count == 0)
        {
            _crossGroupPartGroupId = null;
            _crossGroupPartInsertIndex = -1;
            return;
        }

        var (useSpring, clock) = ResolveDragMotion();
        foreach (var motion in _crossGroupTabMotions.Values)
        {
            motion.AnimateOffset(0.0, clock, useSpring);
        }

        _crossGroupPartGroupId = null;
        _crossGroupPartInsertIndex = -1;
    }

    private void UpdateGhostPosition(double pointerX, double pointerY, bool animateYCorrection)
    {
        var rootRect = _layoutRootRef.Current?.BoundingRect ?? default;
        var rawLeft = pointerX - rootRect.X - _dragGrabOffsetX;
        var rawTop = pointerY - rootRect.Y - _dragGrabOffsetY;

        var ghostWidth = _dragTabWidth > 1.0 ? _dragTabWidth : 120.0;
        var clampedLeft = rootRect.Width > ghostWidth + 4.0
            ? Math.Clamp(rawLeft, 2.0, rootRect.Width - ghostWidth - 2.0)
            : Math.Max(2.0, rawLeft);

        double desiredYCorrection;
        if (_dropStripGroupId is { } stripId
            && _groupStripRefs.TryGetValue(stripId, out var stripRef)
            && stripRef.Current is { IsAttached: true } stripEl)
        {
            var stripRect = stripEl.BoundingRect;
            var tabHeight = _dragTabHeight > 1.0 ? _dragTabHeight : 26.0;
            var stripTabTop = (stripRect.Y - rootRect.Y) + ((stripRect.Height - tabHeight) * 0.5);
            var verticalDelta = rawTop - stripTabTop;
            var anchoredTop = stripTabTop + Math.Clamp(verticalDelta * StripVerticalDamping, -StripVerticalMaxPull, StripVerticalMaxPull);
            desiredYCorrection = anchoredTop - rawTop;
        }
        else
        {
            desiredYCorrection = Math.Max(2.0, rawTop) - rawTop;
        }

        _ghostRawLeft = clampedLeft;
        _ghostRawTop = rawTop;

        var (useSpring, clock) = ResolveDragMotion();
        if (!animateYCorrection || !useSpring || clock is null)
        {
            _ghostYCorrectionMotion?.Stop();
            _ghostYCorrection = desiredYCorrection;
            _ghostYCorrectionTarget = desiredYCorrection;
        }
        else if (Math.Abs(_ghostYCorrectionTarget - desiredYCorrection) > 0.35)
        {
            _ghostYCorrectionTarget = desiredYCorrection;
            _ghostYCorrectionMotion ??= new MotionValue(_ghostYCorrection)
            {
                OnUpdate = value =>
                {
                    if (!_isDraggingTab)
                    {
                        return;
                    }

                    _ghostYCorrection = value;
                    _ghostVisualLeft = _ghostRawLeft;
                    _ghostVisualTop = Math.Max(2.0, _ghostRawTop + _ghostYCorrection);
                    ApplyGhostTransform();
                },
            };

            _ghostYCorrectionMotion.AnimateTo(clock, desiredYCorrection, ArcSpring.Snappy, initialVelocity: null, onSettled: null);
        }

        _ghostVisualLeft = _ghostRawLeft;
        _ghostVisualTop = Math.Max(2.0, _ghostRawTop + _ghostYCorrection);
    }

    private void StartGhostLiftScale()
    {
        var (useSpring, clock) = ResolveDragMotion();
        if (!useSpring || clock is null)
        {
            _ghostScaleMotion?.Stop();
            _ghostScale = GhostLiftScale;
            return;
        }

        _ghostScale = 1.0;
        _ghostScaleMotion?.Dispose();
        _ghostScaleMotion = new MotionValue(1.0)
        {
            OnUpdate = value =>
            {
                if (!_isDraggingTab)
                {
                    return;
                }

                _ghostScale = value;
                ApplyGhostTransform();
            },
        };
        _ghostScaleMotion.AnimateTo(clock, GhostLiftScale, ArcSpring.Snappy, initialVelocity: null, onSettled: null);
    }

    private void AnimateDropLineTo(double targetX)
    {
        var (useSpring, clock) = ResolveDragMotion();
        if (!useSpring || clock is null || Math.Abs(_dropLineVisualX - targetX) < 0.25)
        {
            _dropLineXMotion?.Stop();
            _dropLineVisualX = targetX;
            ApplyDropLineVisualX();
            return;
        }

        _dropLineXMotion ??= new MotionValue(_dropLineVisualX)
        {
            OnUpdate = value =>
            {
                if (!_isDraggingTab)
                {
                    return;
                }

                _dropLineVisualX = value;
                ApplyDropLineVisualX();
            },
        };
        _dropLineXMotion.AnimateTo(clock, targetX, ArcSpring.Snappy, initialVelocity: null, onSettled: null);
    }

    private void ApplyGhostTransform()
    {
        if (_dragGhostRef.Current is { IsAttached: true } ghostEl)
        {
            ghostEl.SetStyleOverride("transform", FormatGhostTransform(_ghostVisualLeft, _ghostVisualTop, _ghostScale));
        }
    }

    private void ApplyDropLineVisualX()
    {
        if (_dropLineRef.Current is { IsAttached: true } lineEl)
        {
            lineEl.SetStyleOverride("left", FormattableString.Invariant($"{_dropLineVisualX:0.##}px"));
        }
    }

    private static string FormatGhostTransform(double left, double top, double scale) =>
        Math.Abs(scale - 1.0) > 0.0005
            ? FormattableString.Invariant($"translate({left:0.##}px, {top:0.##}px) scale({scale:0.####})")
            : FormattableString.Invariant($"translate({left:0.##}px, {top:0.##}px)");

    private void CapturePendingFlipStarts(DockPane draggedPane)
    {
        _pendingFlipStarts.Clear();
        var (useSpring, _) = ResolveDragMotion();
        if (!useSpring)
        {
            return;
        }

        var rootRect = _layoutRootRef.Current?.BoundingRect ?? default;
        var ghostViewportX = rootRect.X + _ghostVisualLeft;
        var ghostViewportY = rootRect.Y + _ghostVisualTop;
        _pendingFlipStarts[draggedPane.Id] = new FlipStartSnapshot(ghostViewportX, ghostViewportY, _ghostScale, IsPrimary: true);

        if (_stripDragSession is { } session)
        {
            var hasStripState = _groupStripStates.TryGetValue(session.GroupId, out var stripState);
            var hasStripRef = _groupStripRefs.TryGetValue(session.GroupId, out var stripRef);
            var viewportEl = hasStripState ? stripState?.ViewportRef.Current : null;
            var stripEl = hasStripRef ? stripRef?.Current : null;
            var anchorRect = viewportEl is { IsAttached: true }
                ? viewportEl.BoundingRect
                : (stripEl is { IsAttached: true } ? stripEl.BoundingRect : default);
            var scrollX = hasStripState && stripState is not null ? stripState.ScrollController.OffsetX : 0.0;

            for (var i = 0; i < session.Entries.Count; i++)
            {
                var entry = session.Entries[i];
                if (string.Equals(entry.PaneId, draggedPane.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (Math.Abs(entry.CurrentOffsetX) > 0.5)
                {
                    var visualViewportX = anchorRect.X + entry.RestContentLeft - scrollX + entry.CurrentOffsetX;
                    _pendingFlipStarts[entry.PaneId] = new FlipStartSnapshot(visualViewportX, anchorRect.Y, 1.0, IsPrimary: false);
                }
            }
        }
    }

    private void PlayPendingFlipSettles()
    {
        if (_pendingFlipStarts.Count == 0)
        {
            return;
        }

        var (useSpring, clock) = ResolveDragMotion();
        if (!useSpring || clock is null)
        {
            _pendingFlipStarts.Clear();
            return;
        }

        CancelActiveSettleMotions();

        foreach (var (paneId, start) in _pendingFlipStarts)
        {
            if (!_tabRefs.TryGetValue(paneId, out var tabRef) || tabRef.Current is not { IsAttached: true } tabEl)
            {
                continue;
            }

            var newRect = tabEl.BoundingRect;
            if (newRect.Width <= 0.0)
            {
                continue;
            }

            var dx = Math.Clamp(start.ViewportX - newRect.X, -MaxFlipDistanceX, MaxFlipDistanceX);
            var dy = start.IsPrimary
                ? Math.Clamp(start.ViewportY - newRect.Y, -MaxFlipDistanceY, MaxFlipDistanceY)
                : 0.0;
            var startScale = start.IsPrimary ? start.Scale : 1.0;

            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && Math.Abs(startScale - 1.0) < 0.005)
            {
                continue;
            }

            var capturedId = paneId;
            var settle = new TabSettleMotion(tabEl, dx, dy, startScale, start.IsPrimary);
            _activeSettleMotions[capturedId] = settle;
            settle.Start(clock, onSettled: () =>
            {
                if (_activeSettleMotions.TryGetValue(capturedId, out var active) && ReferenceEquals(active, settle))
                {
                    _activeSettleMotions.Remove(capturedId);
                }
            });
        }

        _pendingFlipStarts.Clear();
    }

    private void CancelAllSettleAnimations()
    {
        _pendingFlipStarts.Clear();
        CancelActiveSettleMotions();
    }

    private void CancelActiveSettleMotions()
    {
        if (_activeSettleMotions.Count == 0)
        {
            return;
        }

        foreach (var settle in _activeSettleMotions.Values)
        {
            settle.ResetAndDispose();
        }

        _activeSettleMotions.Clear();
    }

    private void DisposeActiveDragMotions()
    {
        _ghostScaleMotion?.Dispose();
        _ghostScaleMotion = null;
        _ghostYCorrectionMotion?.Dispose();
        _ghostYCorrectionMotion = null;
        _dropLineXMotion?.Dispose();
        _dropLineXMotion = null;
        _ghostScale = 1.0;
        _ghostYCorrection = 0.0;
        _ghostYCorrectionTarget = 0.0;
        _hasDropLineVisualX = false;

        _stripDragSession?.Dispose();
        _stripDragSession = null;

        foreach (var motion in _crossGroupTabMotions.Values)
        {
            motion.ResetAndDispose();
        }

        _crossGroupTabMotions.Clear();
        _crossGroupPartGroupId = null;
        _crossGroupPartInsertIndex = -1;
    }

    private static bool ContainsPoint(Rect rect, double x, double y) =>
        x >= rect.X && x <= rect.Right && y >= rect.Y && y <= rect.Bottom;

    private void ClearDropTargets()
    {
        _dropStripGroupId = null;
        _dropStripInsertIndex = 0;
        _dropStripLineX = 0.0;
        _dropBodyGroupId = null;
        _dropBodyZone = null;
    }

    private void ResetTabDragState(bool clearSuppressClick)
    {
        DisposeActiveDragMotions();
        _pendingDragPane = null;
        _pendingDragGroup = null;
        _isDraggingTab = false;
        ClearDropTargets();
        if (clearSuppressClick)
        {
            _suppressNextTabClick = false;
        }
    }

    private void CloseAllPopovers()
    {
        _openMenuGroupId = null;
        _openTabListGroupId = null;
        _tabListFilter = string.Empty;
        _tabListHighlightIndex = 0;
        _focusTabListSearchOnNextLayout = false;
    }

    private void ToggleGroupTabList(string groupId)
    {
        _openMenuGroupId = null;
        if (string.Equals(_openTabListGroupId, groupId, StringComparison.Ordinal))
        {
            _openTabListGroupId = null;
            _tabListFilter = string.Empty;
            _tabListHighlightIndex = 0;
            _focusTabListSearchOnNextLayout = false;
        }
        else
        {
            _openTabListGroupId = groupId;
            _tabListFilter = string.Empty;
            _tabListHighlightIndex = 0;
            _focusTabListSearchOnNextLayout = true;
        }

        Bump();
    }

    private void SelectPaneFromTabList(DockGroup group, DockPane pane)
    {
        CloseAllPopovers();
        ActivatePane(pane);
        RequestRevealPane(group.Id, pane.Id, instant: false);
    }

    private GroupTabStripState GetOrCreateGroupStripState(string groupId)
    {
        if (_groupStripStates.TryGetValue(groupId, out var existing))
        {
            return existing;
        }

        var controller = new ScrollController
        {
            ScrollbarWidth = ScrollbarWidth.None,
            OverscrollBehaviorX = OverscrollBehavior.Contain,
            ScrollAnchoring = false,
        };
        var state = new GroupTabStripState(controller);
        Action<ScrollEvent> onScrolled = _ => UpdateGroupScrollVisuals(state);
        state.ScrolledHandler = onScrolled;
        controller.Scrolled += onScrolled;
        _groupStripStates[groupId] = state;
        return state;
    }

    private void PruneStaleGroupStripStates(HashSet<string> liveGroupIds)
    {
        List<string>? stale = null;
        foreach (var groupId in _groupStripStates.Keys)
        {
            if (!liveGroupIds.Contains(groupId))
            {
                stale ??= [];
                stale.Add(groupId);
            }
        }

        if (stale is null)
        {
            return;
        }

        for (var i = 0; i < stale.Count; i++)
        {
            if (_groupStripStates.Remove(stale[i], out var state))
            {
                state.Dispose();
            }
        }
    }

    private void ClearGroupStripStates()
    {
        foreach (var state in _groupStripStates.Values)
        {
            state.Dispose();
        }

        _groupStripStates.Clear();
    }

    private void QueueInitialGroupReveals()
    {
        if (Workspace is null)
        {
            return;
        }

        foreach (var group in Workspace.AllGroups())
        {
            var activePane = group.ActivePane ?? group.Panes.FirstOrDefault();
            if (activePane is null)
            {
                continue;
            }

            var state = GetOrCreateGroupStripState(group.Id);
            state.LastActivePaneId = activePane.Id;
            state.PendingRevealPaneId = activePane.Id;
            state.PendingRevealInstant = true;
            state.PendingRevealRetries = 3;
        }
    }

    private void RequestRevealPaneById(string paneId, bool instant)
    {
        if (Workspace is null)
        {
            return;
        }

        foreach (var group in Workspace.AllGroups())
        {
            for (var i = 0; i < group.Panes.Count; i++)
            {
                if (string.Equals(group.Panes[i].Id, paneId, StringComparison.Ordinal))
                {
                    RequestRevealPane(group.Id, paneId, instant);
                    return;
                }
            }
        }
    }

    private void RequestRevealPane(string groupId, string paneId, bool instant)
    {
        var state = GetOrCreateGroupStripState(groupId);
        state.LastActivePaneId = paneId;
        state.PendingRevealPaneId = paneId;
        state.PendingRevealInstant = instant;
        state.PendingRevealRetries = 3;

        if (IsMounted && Root is not null)
        {
            Root.RequestAfterLayout(() => SyncAllGroupTabStrips());
        }
    }

    private void SubscribeRootLayout()
    {
        var root = Root;
        if (ReferenceEquals(_subscribedRoot, root))
        {
            return;
        }

        UnsubscribeRootLayout();
        if (root is not null)
        {
            _subscribedRoot = root;
            _subscribedRoot.LayoutCompleted += HandleRootLayoutCompleted;
        }
    }

    private void UnsubscribeRootLayout()
    {
        if (_subscribedRoot is null)
        {
            return;
        }

        _subscribedRoot.LayoutCompleted -= HandleRootLayoutCompleted;
        _subscribedRoot = null;
    }

    private void HandleRootLayoutCompleted(UIRoot root)
    {
        if (!IsMounted)
        {
            return;
        }

        if (_focusTabListSearchOnNextLayout && _tabListSearchRef.Current is { IsAttached: true } searchEl)
        {
            _focusTabListSearchOnNextLayout = false;
            searchEl.Focus();
        }

        PlayPendingFlipSettles();
        SyncAllGroupTabStrips();
    }

    private void SyncAllGroupTabStrips()
    {
        if (!IsMounted || Workspace is null)
        {
            return;
        }

        var needsRebuild = false;
        foreach (var group in Workspace.AllGroups())
        {
            if (!_groupStripStates.TryGetValue(group.Id, out var state))
            {
                continue;
            }

            var controller = state.ScrollController;
            var viewportRect = state.ViewportRef.Current is { IsAttached: true } viewportEl
                ? viewportEl.BoundingRect
                : default;
            var metricsSynced = viewportRect.Width > 0.0
                && Math.Abs(controller.ViewportSize.Width - viewportRect.Width) <= 1.0;
            var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
            var hasOverflow = maxX > 1.0;
            var overflowJustAppeared = !state.HasOverflow && hasOverflow;
            var viewportShrank = metricsSynced
                && state.LastSyncedViewportWidth > 0.0
                && viewportRect.Width < state.LastSyncedViewportWidth - 1.0;

            if (viewportShrank
                && string.IsNullOrEmpty(state.PendingRevealPaneId)
                && state.ActiveWasVisibleBeforeResize
                && group.ActivePane is { } resizedActive)
            {
                state.PendingRevealPaneId = resizedActive.Id;
                state.PendingRevealInstant = true;
                state.PendingRevealRetries = 3;
            }

            if (metricsSynced)
            {
                state.LastSyncedViewportWidth = viewportRect.Width;
            }

            var revealedThisPass = false;

            if (!string.IsNullOrEmpty(state.PendingRevealPaneId))
            {
                var revealPaneId = state.PendingRevealPaneId;
                if (!metricsSynced)
                {
                    if (state.PendingRevealRetries > 0)
                    {
                        state.PendingRevealRetries--;
                        Root?.RequestAfterLayout(SyncAllGroupTabStrips);
                    }
                    else
                    {
                        state.PendingRevealPaneId = null;
                    }
                }
                else if (TryRevealPaneInStrip(state, revealPaneId, maxX))
                {
                    state.PendingRevealPaneId = null;
                    state.PendingRevealRetries = 0;
                    revealedThisPass = true;
                }
                else if (state.PendingRevealRetries > 0)
                {
                    state.PendingRevealRetries--;
                    Root?.RequestAfterLayout(SyncAllGroupTabStrips);
                }
                else
                {
                    state.PendingRevealPaneId = null;
                }
            }

            // When overflow controls appear for the first time, the next layout pass narrows the viewport;
            // re-queue reveal for the active pane so it stays completely visible after the buttons appear.
            if (overflowJustAppeared && (revealedThisPass || group.ActivePane is not null))
            {
                var activeId = group.ActivePane?.Id;
                if (!string.IsNullOrEmpty(activeId))
                {
                    state.PendingRevealPaneId = activeId;
                    state.PendingRevealInstant = true;
                    state.PendingRevealRetries = 3;
                }
            }

            if (metricsSynced && group.ActivePane is { } currentActive)
            {
                state.ActiveWasVisibleBeforeResize = revealedThisPass || IsPaneVisibleInStrip(state, currentActive.Id, viewportRect);
            }

            if (UpdateGroupScrollVisuals(state, triggerBump: false))
            {
                needsRebuild = true;
            }
        }

        if (needsRebuild)
        {
            Bump();
        }
    }

    private bool IsPaneVisibleInStrip(GroupTabStripState state, string paneId, Rect viewportRect)
    {
        if (viewportRect.Width <= 0.0
            || !_tabRefs.TryGetValue(paneId, out var tabRef)
            || tabRef.Current is not { IsAttached: true } tabEl)
        {
            return false;
        }

        var tabRect = tabEl.BoundingRect;
        return tabRect.Width > 0.0
            && tabRect.Left >= viewportRect.Left - 1.0
            && tabRect.Right <= viewportRect.Right + 1.0;
    }

    private bool TryRevealPaneInStrip(GroupTabStripState state, string paneId, double maxX)
    {
        if (state.ViewportRef.Current is not { IsAttached: true } viewportEl
            || !_tabRefs.TryGetValue(paneId, out var tabRef)
            || tabRef.Current is not { IsAttached: true } tabEl)
        {
            return false;
        }

        var viewportRect = viewportEl.BoundingRect;
        var tabRect = tabEl.BoundingRect;
        if (viewportRect.Width <= 0.0 || tabRect.Width <= 0.0)
        {
            return false;
        }

        var controller = state.ScrollController;
        if (maxX <= 0.5)
        {
            if (controller.OffsetX > 0.5)
            {
                ScrollTabStripTo(controller, 0.0, instant: true);
            }

            return true;
        }

        var currentX = Math.Clamp(controller.OffsetX, 0.0, maxX);
        var targetX = ComputeScrollOffsetToRevealTab(
            currentX,
            maxX,
            viewportRect.Left,
            viewportRect.Right,
            tabRect.Left,
            tabRect.Right,
            TabRevealEdgePadding);

        if (Math.Abs(targetX - currentX) > 0.5)
        {
            ScrollTabStripTo(controller, targetX, state.PendingRevealInstant);
        }

        return true;
    }

    private bool UpdateGroupScrollVisuals(GroupTabStripState state, bool triggerBump = true)
    {
        var controller = state.ScrollController;
        var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
        var offsetX = double.IsFinite(controller.OffsetX) ? Math.Clamp(controller.OffsetX, 0.0, maxX) : 0.0;

        var leftOpacity = maxX > 1.0 ? Math.Clamp((float)(offsetX / TabFadeMaskWidthPx), 0f, 1f) : 0f;
        var rightOpacity = maxX > 1.0 ? Math.Clamp((float)((maxX - offsetX) / TabFadeMaskWidthPx), 0f, 1f) : 0f;

        ApplyFadeOpacity(state.LeftFadeRef.Current, ref state.LastLeftFadeOpacity, leftOpacity);
        ApplyFadeOpacity(state.RightFadeRef.Current, ref state.LastRightFadeOpacity, rightOpacity);

        var hasOverflow = maxX > 1.0;
        var canScrollLeft = hasOverflow && offsetX > 1.0;
        var canScrollRight = hasOverflow && (maxX - offsetX) > 1.0;

        var changed = hasOverflow != state.HasOverflow
            || canScrollLeft != state.CanScrollLeft
            || canScrollRight != state.CanScrollRight;

        if (!changed)
        {
            return false;
        }

        state.HasOverflow = hasOverflow;
        state.CanScrollLeft = canScrollLeft;
        state.CanScrollRight = canScrollRight;

        if (triggerBump && IsMounted)
        {
            Bump();
        }

        return true;
    }

    private static void ApplyFadeOpacity(Element? element, ref float cached, float next)
    {
        if (MathF.Abs(cached - next) <= 0.005f)
        {
            return;
        }

        cached = next;
        if (element is { IsAttached: true })
        {
            element.SetStyleOverride("opacity", next.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    private void HandleTabsWheel(GroupTabStripState state, WheelEvent e)
    {
        var controller = state.ScrollController;
        var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
        if (maxX <= 0.5)
        {
            return;
        }

        // Let native horizontal trackpad / Shift+Wheel scrolling pass directly to AwAUI ScrollManager.
        if (Math.Abs(e.DeltaX) > 0.01f || Math.Abs(e.DeltaY) <= 0.01f)
        {
            return;
        }

        var deltaPx = e.DeltaMode switch
        {
            WheelDeltaMode.Line => e.DeltaY * 36.0,
            WheelDeltaMode.Page => e.DeltaY * Math.Max(120.0, controller.ViewportSize.Width * 0.8),
            _ => e.DeltaY,
        };

        var targetX = Math.Clamp(controller.OffsetX + deltaPx, 0.0, maxX);
        if (Math.Abs(targetX - controller.OffsetX) > 0.25)
        {
            controller.JumpTo(targetX, 0.0);
            UpdateGroupScrollVisuals(state);
        }

        e.PreventDefault();
        e.StopPropagation();
    }

    private void ScrollGroupTabsBy(GroupTabStripState state, int direction)
    {
        var controller = state.ScrollController;
        var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
        if (maxX <= 0.5)
        {
            return;
        }

        var viewportWidth = controller.ViewportSize.Width;
        var step = Math.Max(140.0, viewportWidth * 0.65);
        var targetX = Math.Clamp(controller.OffsetX + (direction * step), 0.0, maxX);
        ScrollTabStripTo(controller, targetX, instant: false);
        UpdateGroupScrollVisuals(state);
    }

    private void ScrollTabStripTo(ScrollController controller, double targetX, bool instant)
    {
        if (instant || AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root) != ArcMotionLevel.Full)
        {
            controller.JumpTo(targetX, 0.0);
        }
        else
        {
            _ = controller.ScrollTo(targetX, 0.0, TabRevealAnimation);
        }
    }

    private sealed class GroupTabStripState : IDisposable
    {
        public GroupTabStripState(ScrollController scrollController)
        {
            ScrollController = scrollController;
        }

        public ScrollController ScrollController { get; }

        public Ref<Element> ViewportRef { get; } = new();

        public Ref<Element> LeftFadeRef { get; } = new();

        public Ref<Element> RightFadeRef { get; } = new();

        public Ref<Element> PickerTriggerRef { get; } = new();

        public Ref<Element> MenuTriggerRef { get; } = new();

        public Action<ScrollEvent>? ScrolledHandler { get; set; }

        public bool HasOverflow { get; set; }

        public bool CanScrollLeft { get; set; }

        public bool CanScrollRight { get; set; }

        public float LastLeftFadeOpacity = -1f;

        public float LastRightFadeOpacity = -1f;

        public string? LastActivePaneId { get; set; }

        public string? PendingRevealPaneId { get; set; }

        public bool PendingRevealInstant { get; set; }

        public int PendingRevealRetries { get; set; }

        public double LastSyncedViewportWidth { get; set; }

        public bool ActiveWasVisibleBeforeResize { get; set; }

        public void Dispose()
        {
            if (ScrolledHandler is not null)
            {
                ScrollController.Scrolled -= ScrolledHandler;
                ScrolledHandler = null;
            }
        }
    }

    private sealed record FlipStartSnapshot(double ViewportX, double ViewportY, double Scale, bool IsPrimary);

    private sealed class TabStripDragSession(string groupId, int originIndex, double gap, List<TabSlideMotion> entries) : IDisposable
    {
        public string GroupId { get; } = groupId;

        public int OriginIndex { get; } = originIndex;

        public int TargetIndex { get; set; } = originIndex;

        public double Gap { get; } = gap;

        public List<TabSlideMotion> Entries { get; } = entries;

        public void Dispose()
        {
            for (var i = 0; i < Entries.Count; i++)
            {
                Entries[i].ResetAndDispose();
            }
        }
    }

    private sealed class TabSlideMotion(string paneId, Element element, double restContentLeft, double width)
    {
        private MotionValue? _offsetMotion;
        private int _generation;
        private bool _disposed;

        public string PaneId { get; } = paneId;

        public Element Element { get; } = element;

        public double RestContentLeft { get; } = restContentLeft;

        public double Width { get; } = width;

        public double CurrentOffsetX { get; private set; }

        public double TargetOffsetX { get; private set; }

        public void AnimateOffset(double targetX, UIClock? clock, bool useSpring)
        {
            var generation = ++_generation;
            TargetOffsetX = targetX;

            if (!useSpring || clock is null || Math.Abs(CurrentOffsetX - targetX) < 0.25)
            {
                _offsetMotion?.Stop();
                _offsetMotion?.Jump(targetX);
                CurrentOffsetX = targetX;
                ApplyTransform();
                return;
            }

            Element.SetStyleOverride("will-change", "transform");
            _offsetMotion ??= new MotionValue(CurrentOffsetX)
            {
                OnUpdate = value =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    CurrentOffsetX = value;
                    ApplyTransform();
                },
            };

            _offsetMotion.AnimateTo(
                clock,
                targetX,
                ArcSpring.Snappy,
                initialVelocity: null,
                onSettled: () =>
                {
                    if (_disposed || generation != _generation)
                    {
                        return;
                    }

                    CurrentOffsetX = targetX;
                    ApplyTransform();
                });
        }

        public void ResetAndDispose()
        {
            _disposed = true;
            _generation++;
            _offsetMotion?.Dispose();
            _offsetMotion = null;
            CurrentOffsetX = 0.0;
            TargetOffsetX = 0.0;
            Element.SetStyleOverride("transform", null);
            Element.SetStyleOverride("will-change", null);
        }

        private void ApplyTransform()
        {
            if (Math.Abs(CurrentOffsetX) <= 0.01)
            {
                Element.SetStyleOverride("transform", null);
                return;
            }

            Element.SetStyleOverride("transform", FormattableString.Invariant($"translateX({CurrentOffsetX:0.##}px)"));
        }
    }

    private sealed class TabSettleMotion
    {
        private readonly Element _element;
        private readonly double _startX;
        private readonly double _startY;
        private readonly double _startScale;
        private readonly bool _elevate;
        private MotionValue? _progressMotion;
        private double _currentX;
        private double _currentY;
        private double _currentScale;
        private bool _disposed;

        public TabSettleMotion(Element element, double startX, double startY, double startScale, bool elevate)
        {
            _element = element;
            _startX = startX;
            _startY = startY;
            _startScale = startScale;
            _elevate = elevate;
            _currentX = startX;
            _currentY = startY;
            _currentScale = startScale;
        }

        public void Start(UIClock clock, Action onSettled)
        {
            _element.SetStyleOverride("will-change", "transform");
            if (_elevate)
            {
                _element.SetStyleOverride("z-index", "20");
            }

            ApplyTransform();

            _progressMotion = new MotionValue(0.0)
            {
                OnUpdate = progress =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    var remaining = 1.0 - progress;
                    _currentX = _startX * remaining;
                    _currentY = _startY * remaining;
                    _currentScale = 1.0 + ((_startScale - 1.0) * remaining);
                    ApplyTransform();
                },
            };

            _progressMotion.AnimateTo(
                clock,
                1.0,
                ArcSpring.Snappy,
                initialVelocity: null,
                onSettled: () =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    ResetAndDispose();
                    onSettled();
                });
        }

        public void ResetAndDispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _progressMotion?.Dispose();
            _progressMotion = null;
            _currentX = 0.0;
            _currentY = 0.0;
            _currentScale = 1.0;
            _element.SetStyleOverride("transform", null);
            _element.SetStyleOverride("will-change", null);
            if (_elevate)
            {
                _element.SetStyleOverride("z-index", null);
            }
        }

        private void ApplyTransform()
        {
            var hasOffset = Math.Abs(_currentX) > 0.05 || Math.Abs(_currentY) > 0.05;
            var hasScale = Math.Abs(_currentScale - 1.0) > 0.0005;
            if (!hasOffset && !hasScale)
            {
                _element.SetStyleOverride("transform", null);
                return;
            }

            var transform = hasScale
                ? FormattableString.Invariant($"translate({_currentX:0.##}px, {_currentY:0.##}px) scale({_currentScale:0.####})")
                : FormattableString.Invariant($"translate({_currentX:0.##}px, {_currentY:0.##}px)");
            _element.SetStyleOverride("transform", transform);
        }
    }
}
