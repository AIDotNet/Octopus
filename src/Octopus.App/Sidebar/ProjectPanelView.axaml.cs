using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Plugins;
using Octopus.App.RunConfigs;
using Octopus.Plugins.Runtime;
using TKCode.Arc;

namespace Octopus.App.Sidebar;

public partial class ProjectPanelView : UserControl
{
    private ProjectPanelViewModel? _model;
    private readonly ProjectSwitchMotion.ContentEntranceTransition _switchMotion;
    private string? _lastProjectId;
    private bool _isEditingName;
    private string? _editingProjectId;

    private const double DragThreshold = 6;
    private const double TierEdgeOvershoot = 8;
    private const double AutoScrollEdgeZone = 28;
    private const double AutoScrollMaxStep = 10;

    private readonly DispatcherTimer _autoScrollTimer;
    private Point _pressPoint;
    private string? _pressedItemId;
    private ItemRowView? _pressedRowView;
    private DragSession? _dragSession;
    private TopLevel? _dragKeyTopLevel;
    private int _dragGeneration;
    private bool _committingDrag;
    private readonly Dictionary<ContentControl, PluginSectionBinding> _pluginSectionBindings = [];

    public ProjectPanelView()
    {
        InitializeComponent();
        _switchMotion = new ProjectSwitchMotion.ContentEntranceTransition(this, ProjectContentRoot);
        _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _autoScrollTimer.Tick += OnAutoScrollTick;
        ItemList.ItemTitleSelector = item => (item as ItemRowViewModel)?.Title ?? "";
        ItemList.ContainerPrepared += (_, e) => MakeCompact(e.Container);
        NameInput.AddHandler(KeyDownEvent, OnNameInputKeyDown, RoutingStrategies.Tunnel);
        NameInput.PropertyChanged += OnNameInputPropertyChanged;
        NameInput.LostFocus += OnNameInputLostFocus;

        // Top-level session rows are buttons that consume presses themselves: intercept in Tunnel phase for drag start.
        AddHandler(PointerPressedEvent, OnItemPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnItemPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnItemPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnItemPointerCaptureLost, RoutingStrategies.Direct);
    }

    /// <summary>True while the project name inline editor is open.</summary>
    public bool IsEditingProjectName => _isEditingName;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AbortDragImmediate();
        if (_model is not null)
        {
            _model.RenameRequested -= OnRenameRequested;
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.Items.CollectionChanged -= OnModelItemsChanged;
            _model.WorkspaceGroups.CollectionChanged -= OnModelItemsChanged;
        }
        if (_isEditingName)
        {
            EndNameEdit(focusDisplay: false);
        }
        _switchMotion.CancelAndReset();
        _model = DataContext as ProjectPanelViewModel;
        _lastProjectId = _model?.ProjectId;
        if (_model is not null)
        {
            _model.RenameRequested += OnRenameRequested;
            _model.PropertyChanged += OnModelPropertyChanged;
            _model.Items.CollectionChanged += OnModelItemsChanged;
            _model.WorkspaceGroups.CollectionChanged += OnModelItemsChanged;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _lastProjectId = _model?.ProjectId;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        AbortDragImmediate();
        DisposeAllPluginSectionBindings();
        _switchMotion.Dispose();
        if (_isEditingName)
        {
            EndNameEdit(focusDisplay: false);
        }
    }

    private void OnPluginSectionAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is ContentControl holder)
        {
            BindPluginSectionHost(holder);
        }
    }

    private void OnPluginSectionDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is ContentControl holder)
        {
            DisposePluginSectionBinding(holder);
        }
    }

    private void OnPluginSectionDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not ContentControl holder) return;
        if (!holder.IsAttachedToVisualTree())
        {
            DisposePluginSectionBinding(holder);
            return;
        }
        BindPluginSectionHost(holder);
    }

    private void BindPluginSectionHost(ContentControl holder)
    {
        if (Design.IsDesignMode) return;
        if (holder.DataContext is not PluginSidebarSectionViewModel section)
        {
            DisposePluginSectionBinding(holder);
            return;
        }
        if (_pluginSectionBindings.TryGetValue(holder, out var existing))
        {
            if (ReferenceEquals(existing.Section, section) && string.Equals(existing.Host.ProviderId, section.Id, StringComparison.Ordinal))
            {
                existing.Host.SetSurfaceVisible(section.IsExpanded);
                return;
            }
            DisposePluginSectionBinding(holder);
        }

        if (AppHost.Services.GetService(typeof(PluginWorkbench)) is not PluginWorkbench workbench
            || AppHost.Services.GetService(typeof(PluginSidebarService)) is not PluginSidebarService sidebar
            || AppHost.Services.GetService(typeof(IPluginProjectContext)) is not IPluginProjectContext projects)
        {
            return;
        }

        var host = new PluginSidebarSurfaceHost("sidebarSection", section.Id, workbench, sidebar, projects);
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(PluginSidebarSectionViewModel.IsExpanded))
            {
                host.SetSurfaceVisible(section.IsExpanded);
            }
        };
        section.PropertyChanged += handler;
        holder.Content = host;
        _pluginSectionBindings[holder] = new PluginSectionBinding(holder, section, host, handler);
        if (section.IsExpanded)
        {
            host.SetSurfaceVisible(true);
        }
    }

    private void DisposePluginSectionBinding(ContentControl holder)
    {
        if (_pluginSectionBindings.Remove(holder, out var binding))
        {
            binding.Dispose();
        }
    }

    private void DisposeAllPluginSectionBindings()
    {
        if (_pluginSectionBindings.Count == 0) return;
        foreach (var binding in _pluginSectionBindings.Values.ToList())
        {
            binding.Dispose();
        }
        _pluginSectionBindings.Clear();
    }

    private sealed class PluginSectionBinding(
        ContentControl holder,
        PluginSidebarSectionViewModel section,
        PluginSidebarSurfaceHost host,
        PropertyChangedEventHandler handler) : IDisposable
    {
        public ContentControl Holder { get; } = holder;
        public PluginSidebarSectionViewModel Section { get; } = section;
        public PluginSidebarSurfaceHost Host { get; } = host;

        public void Dispose()
        {
            Section.PropertyChanged -= handler;
            Host.SetSurfaceVisible(false);
            Host.Dispose();
            if (ReferenceEquals(Holder.Content, Host))
            {
                Holder.Content = null;
            }
        }
    }

    private void OnModelItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_committingDrag && _dragSession is not null)
        {
            AbortDragImmediate();
        }
    }

    private void OnRenameRequested(object? sender, EventArgs e) =>
        UiContext.PostToUi(BeginNameEdit, DispatcherPriority.Input);

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isEditingName
            && e.PropertyName is nameof(ProjectPanelViewModel.ProjectId) or nameof(ProjectPanelViewModel.HasProject)
            && (!(_model?.HasProject ?? false) || _model?.ProjectId != _editingProjectId))
        {
            // Switching projects while editing commits the draft to the project that was being edited, never the new one.
            CommitNameEdit(focusDisplay: false);
        }

        if (e.PropertyName == nameof(ProjectPanelViewModel.ProjectId) && _model is not null)
        {
            AbortDragImmediate();
            var previousId = _lastProjectId;
            var nextId = _model.ProjectId;
            _lastProjectId = nextId;
            if (!string.IsNullOrEmpty(previousId)
                && !string.IsNullOrEmpty(nextId)
                && !string.Equals(previousId, nextId, StringComparison.Ordinal)
                && _model.HasProject
                && this.IsAttachedToVisualTree()
                && IsEffectivelyVisible)
            {
                _switchMotion.Play(_model.LastProjectSwitchDirection, ProjectSwitchMotion.SidePanelEnterOffset);
            }
            else if (string.IsNullOrEmpty(nextId))
            {
                _switchMotion.CancelAndReset();
            }
        }
    }

    /// <summary>Opens the project name inline editor and selects all text for immediate replacement.</summary>
    public void BeginNameEdit()
    {
        if (_model is not { HasProject: true, CanRenameProject: true, ProjectId: { } projectId })
        {
            return;
        }
        if (_isEditingName && _editingProjectId == projectId)
        {
            NameInput.Focus();
            NameInput.SelectAll();
            return;
        }
        _isEditingName = true;
        _editingProjectId = projectId;
        NameInput.Text = _model.ProjectName;
        UpdateNameEditActions();
        NameDisplayButton.IsVisible = false;
        NameEditFrame.IsVisible = true;
        NameInput.Focus();
        NameInput.SelectAll();
    }

    /// <summary>Commits the active edit (reverting quietly if blank) and closes the inline editor.</summary>
    public void CommitNameEdit(bool focusDisplay = false)
    {
        if (!_isEditingName)
        {
            return;
        }
        var projectId = _editingProjectId;
        var draft = NameInput.Text;
        EndNameEdit(focusDisplay);
        _model?.CommitProjectRename(projectId, draft);
    }

    /// <summary>Cancels the active edit without saving and closes the inline editor.</summary>
    public void CancelNameEdit(bool focusDisplay = false)
    {
        if (!_isEditingName)
        {
            return;
        }
        EndNameEdit(focusDisplay);
    }

    private void EndNameEdit(bool focusDisplay)
    {
        _isEditingName = false;
        _editingProjectId = null;
        NameEditFrame.IsVisible = false;
        NameDisplayButton.IsVisible = true;
        if (focusDisplay)
        {
            NameDisplayButton.Focus();
        }
    }

    private void OnNameDisplayClick(object? sender, RoutedEventArgs e) => BeginNameEdit();

    private void OnNameSaveClick(object? sender, RoutedEventArgs e) => CommitNameEdit(focusDisplay: true);

    private void OnNameCancelClick(object? sender, RoutedEventArgs e) => CancelNameEdit(focusDisplay: true);

    private void OnNameInputPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty && _isEditingName)
        {
            UpdateNameEditActions();
        }
    }

    private void UpdateNameEditActions() =>
        NameSaveButton.IsEnabled = !string.IsNullOrWhiteSpace(NameInput.Text);

    private void OnNameInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_isEditingName || HasImePreedit())
        {
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitNameEdit(focusDisplay: true);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelNameEdit(focusDisplay: true);
        }
    }

    private bool HasImePreedit() =>
        !string.IsNullOrEmpty(NameInput.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.PreeditText);

    private void OnNameInputLostFocus(object? sender, RoutedEventArgs e)
    {
        if (!_isEditingName)
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isEditingName || NameSaveButton.IsPressed || NameCancelButton.IsPressed)
            {
                return;
            }
            if (TopLevel.GetTopLevel(this) is { } topLevel)
            {
                if (topLevel is WindowBase window && !window.IsActive)
                {
                    return;
                }
                if (topLevel.FocusManager?.GetFocusedElement() is Visual focused
                    && (ReferenceEquals(focused, NameEditFrame) || NameEditFrame.IsVisualAncestorOf(focused)))
                {
                    return;
                }
            }
            CommitNameEdit(focusDisplay: false);
        }, DispatcherPriority.Input);
    }

    private static readonly AttachedProperty<bool> CompactWiredProperty =
        AvaloniaProperty.RegisterAttached<ProjectPanelView, TemplatedControl, bool>("CompactWired");

    /// <summary>
    /// Strips Arc's card chrome, position number, and built-in handle from ReorderableList containers so
    /// <see cref="ItemRowView"/> owns the compact row layout and unified animated drag across flat and workspace lists.
    /// </summary>
    private void MakeCompact(Control container)
    {
        if (container is not TemplatedControl item || item.GetValue(CompactWiredProperty))
        {
            return;
        }
        item.SetValue(CompactWiredProperty, true);
        item.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Border>("PART_Row") is not { } row
                || e.NameScope.Find<Control>("PART_Handle") is not { } handle)
            {
                return;
            }
            item.ClipToBounds = false;
            row.ClipToBounds = false;
            row.Background = Brushes.Transparent;
            row.BorderThickness = default;
            row.BoxShadow = default;
            row.MinHeight = 0;
            row.Padding = default;
            var presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
            if (presenter is not null)
            {
                presenter.Margin = default;
                presenter.ClipToBounds = false;
            }
            foreach (var part in (handle.Parent as Panel)?.Children ?? [])
            {
                // Hide Arc's own handle & position badge: ItemRowView renders the top-level grip on the main row itself
                // so it never floats vertically beside expanded child agents.
                if (!ReferenceEquals(part, presenter))
                {
                    part.IsVisible = false;
                }
            }
            handle.IsVisible = false;
            handle.IsHitTestVisible = false;
        };
    }

    private void OnDeviceEchoClick(object? sender, RoutedEventArgs e) => DeviceSwitcherRequest.Raise(DeviceEchoButton);

    private void OnAddItemClick(object? sender, RoutedEventArgs e) => LauncherRequest.Raise(AddItemButton);

    private void OnRunConfigsClick(object? sender, RoutedEventArgs e) => RunConfigsRequest.Raise(RunConfigsButton);

    private void OnItemsReordered(object? sender, ReorderableListReorderedEventArgs e) =>
        _model?.CommitMove(e.OldIndex, e.NewIndex);

    private void ClearPendingPress()
    {
        _pressedItemId = null;
        _pressedRowView = null;
    }

    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ClearPendingPress();
        if (_dragSession is { IsSettling: true })
        {
            CompletePendingSettleImmediate();
        }
        if (_dragSession is not null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
        {
            return;
        }
        var rowView = FindTopLevelRowView(source);
        if (rowView is not { DataContext: ItemRowViewModel { CanReorder: true } vm } || rowView.ShouldIgnoreDragStart(source))
        {
            return;
        }
        _pressPoint = e.GetPosition(this);
        _pressedItemId = vm.Id;
        _pressedRowView = rowView;
    }

    private void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragSession is { IsSettling: false } active)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _ = FinishDragAsync(active, commit: true);
                e.Handled = true;
                return;
            }
            UpdateAutoScrollState(active, e);
            UpdateDragPosition(active, e.GetPosition(active.ItemsPanel).Y);
            e.Handled = true;
            return;
        }

        if (_pressedRowView is not { } rowView || _pressedItemId is not { } itemId || _dragSession is not null)
        {
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ClearPendingPress();
            return;
        }
        var delta = e.GetPosition(this) - _pressPoint;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return;
        }
        ClearPendingPress();
        if (TryBeginDrag(rowView, itemId, e))
        {
            e.Handled = true;
        }
    }

    private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        ClearPendingPress();
        if (_dragSession is { IsSettling: false } active)
        {
            e.Handled = true;
            _ = FinishDragAsync(active, commit: true);
        }
    }

    private void OnItemPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ClearPendingPress();
        if (_dragSession is { IsSettling: false } active)
        {
            _ = FinishDragAsync(active, commit: false);
        }
    }

    private void OnDragEscapeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _dragSession is { IsSettling: false } active)
        {
            e.Handled = true;
            _ = FinishDragAsync(active, commit: false);
        }
    }

    private bool TryBeginDrag(ItemRowView pressedRow, string itemId, PointerEventArgs e)
    {
        if (_model is null || pressedRow.DataContext is not ItemRowViewModel { CanReorder: true } draggedVm)
        {
            return false;
        }
        var (itemsPanel, draggedContainer) = FindItemsPanelAndContainer(pressedRow);
        if (itemsPanel is null || draggedContainer is null)
        {
            return false;
        }

        var entries = CollectTierEntries(itemsPanel, draggedVm.Item.WorkspaceId, draggedVm.IsPinned);
        var originIndex = entries.FindIndex(entry => ReferenceEquals(entry.View, pressedRow) || string.Equals(entry.ItemId, itemId, StringComparison.Ordinal));
        if (originIndex < 0 || entries.Count < 2)
        {
            return false;
        }

        var gap = itemsPanel is StackPanel sp ? sp.Spacing : 1.0;
        var tierTop = entries[0].RestTop;
        var tierBottom = entries[^1].RestTop + entries[^1].Height;
        var pressInPanel = this.TranslatePoint(_pressPoint, itemsPanel) ?? e.GetPosition(itemsPanel);
        var scrollArea = itemsPanel.FindAncestorOfType<ScrollArea>();

        itemsPanel.ClipToBounds = false;
        var session = new DragSession
        {
            Generation = ++_dragGeneration,
            ItemsPanel = itemsPanel,
            ScrollArea = scrollArea,
            Entries = entries,
            OriginIndex = originIndex,
            TargetIndex = originIndex,
            PointerStartY = pressInPanel.Y,
            Gap = gap,
            TierTop = tierTop,
            TierBottom = tierBottom,
            CapturedPointer = e.Pointer,
        };

        _dragSession = session;
        AttachEscapeHandler();
        e.Pointer.Capture(this);

        var draggedEntry = entries[originIndex];
        draggedEntry.Container.ZIndex = 100;
        draggedEntry.View.SetDragging(true);

        UpdateAutoScrollState(session, e);
        UpdateDragPosition(session, e.GetPosition(itemsPanel).Y);
        return true;
    }

    private void UpdateDragPosition(DragSession session, double pointerInPanelY)
    {
        var dragged = session.Entries[session.OriginIndex];
        var rawOffset = pointerInPanelY - session.PointerStartY;
        var minOffset = (session.TierTop - TierEdgeOvershoot) - dragged.RestTop;
        var maxOffset = (session.TierBottom + TierEdgeOvershoot - dragged.Height) - dragged.RestTop;
        var clampedOffset = Math.Clamp(rawOffset, minOffset, maxOffset);

        dragged.TargetOffsetY = clampedOffset;
        dragged.View.SetDragOffset(clampedOffset);

        var draggedTop = dragged.RestTop + clampedOffset;
        var draggedBottom = draggedTop + dragged.Height;
        var changed = false;

        // Swap with the neighbor above once the dragged row's top edge crosses the neighbor's center.
        while (session.TargetIndex > 0)
        {
            var prevOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex - 1);
            var prevSlotTop = ComputeSlotTop(session, session.TargetIndex - 1);
            var prevCenter = prevSlotTop + session.Entries[prevOrigIdx].Height * 0.5;
            if (draggedTop < prevCenter)
            {
                session.TargetIndex--;
                changed = true;
            }
            else
            {
                break;
            }
        }

        // Swap with the neighbor below once the dragged row's bottom edge crosses the neighbor's center.
        while (session.TargetIndex < session.Entries.Count - 1)
        {
            var nextOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex + 1);
            var nextSlotTop = ComputeSlotTop(session, session.TargetIndex + 1);
            var nextCenter = nextSlotTop + session.Entries[nextOrigIdx].Height * 0.5;
            if (draggedBottom > nextCenter)
            {
                session.TargetIndex++;
                changed = true;
            }
            else
            {
                break;
            }
        }

        if (changed)
        {
            ApplyNeighborDisplacements(session);
        }
    }

    private static void ApplyNeighborDisplacements(DragSession session)
    {
        var top = session.TierTop;
        for (var slot = 0; slot < session.Entries.Count; slot++)
        {
            var origIdx = GetOriginalIndexAtSlot(session, slot);
            var entry = session.Entries[origIdx];
            if (origIdx != session.OriginIndex)
            {
                var targetOffset = top - entry.RestTop;
                if (Math.Abs(entry.TargetOffsetY - targetOffset) > 0.1)
                {
                    entry.TargetOffsetY = targetOffset;
                    _ = entry.View.AnimateDragOffsetAsync(targetOffset);
                }
            }
            top += entry.Height + session.Gap;
        }
    }

    private async Task FinishDragAsync(DragSession session, bool commit)
    {
        if (!ReferenceEquals(_dragSession, session) || session.IsSettling)
        {
            return;
        }
        session.IsSettling = true;
        _autoScrollTimer.Stop();
        DetachEscapeHandler();
        if (session.CapturedPointer is { } pointer && ReferenceEquals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }
        session.CapturedPointer = null;

        var dragged = session.Entries[session.OriginIndex];
        dragged.View.SetDragging(false);

        double landingOffset;
        if (commit && session.TargetIndex != session.OriginIndex)
        {
            session.PendingCommit = ComputeCommitTarget(session);
            landingOffset = ComputeSlotTop(session, session.TargetIndex) - dragged.RestTop;
        }
        else
        {
            landingOffset = 0;
            // On cancel, spring any shifted neighbors smoothly back to their rest slots.
            for (var i = 0; i < session.Entries.Count; i++)
            {
                if (i == session.OriginIndex) continue;
                var entry = session.Entries[i];
                if (Math.Abs(entry.TargetOffsetY) > 0.1 || Math.Abs(entry.View.CurrentDragOffsetY) > 0.1)
                {
                    entry.TargetOffsetY = 0;
                    _ = entry.View.AnimateDragOffsetAsync(0);
                }
            }
        }

        await dragged.View.AnimateDragOffsetAsync(landingOffset);

        if (!ReferenceEquals(_dragSession, session))
        {
            return;
        }

        var pendingCommit = session.PendingCommit;
        CleanupDragVisuals(session);
        _dragSession = null;

        if (pendingCommit is { } move)
        {
            CommitMove(move);
        }
    }

    private void CompletePendingSettleImmediate()
    {
        if (_dragSession is not { } session)
        {
            return;
        }
        var pendingCommit = session.PendingCommit;
        AbortDragImmediate();
        if (pendingCommit is { } move)
        {
            CommitMove(move);
        }
    }

    private void AbortDragImmediate()
    {
        ClearPendingPress();
        _autoScrollTimer.Stop();
        DetachEscapeHandler();
        if (_dragSession is not { } session)
        {
            return;
        }
        session.IsSettling = true;
        if (session.CapturedPointer is { } pointer && ReferenceEquals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }
        session.CapturedPointer = null;
        CleanupDragVisuals(session);
        _dragSession = null;
    }

    private static void CleanupDragVisuals(DragSession session)
    {
        foreach (var entry in session.Entries)
        {
            entry.View.ResetDragMotion();
            entry.Container.ZIndex = 0;
        }
    }

    private void CommitMove(PendingDragCommit move)
    {
        if (_model is null)
        {
            return;
        }
        _committingDrag = true;
        try
        {
            _model.MoveItemRelative(move.ItemId, move.AnchorItemId, move.After);
        }
        finally
        {
            _committingDrag = false;
        }
    }

    private static PendingDragCommit ComputeCommitTarget(DragSession session)
    {
        var dragged = session.Entries[session.OriginIndex];
        if (session.TargetIndex > session.OriginIndex)
        {
            var aboveOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex - 1);
            return new PendingDragCommit(dragged.ItemId, session.Entries[aboveOrigIdx].ItemId, After: true);
        }
        var belowOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex + 1);
        return new PendingDragCommit(dragged.ItemId, session.Entries[belowOrigIdx].ItemId, After: false);
    }

    private void UpdateAutoScrollState(DragSession session, PointerEventArgs e)
    {
        if (session.ScrollArea is not { } scrollArea || scrollArea.Bounds.Height <= AutoScrollEdgeZone * 2)
        {
            _autoScrollTimer.Stop();
            return;
        }
        var viewportY = e.GetPosition(scrollArea).Y;
        session.LastPointerViewportY = viewportY;
        var nearEdge = viewportY < AutoScrollEdgeZone || viewportY > scrollArea.Bounds.Height - AutoScrollEdgeZone;
        if (nearEdge)
        {
            if (!_autoScrollTimer.IsEnabled)
            {
                _autoScrollTimer.Start();
            }
        }
        else if (_autoScrollTimer.IsEnabled)
        {
            _autoScrollTimer.Stop();
        }
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        if (_dragSession is not { IsSettling: false, ScrollArea: { } scrollArea } session)
        {
            _autoScrollTimer.Stop();
            return;
        }

        var height = scrollArea.Bounds.Height;
        var y = session.LastPointerViewportY;
        double step = 0;
        if (y < AutoScrollEdgeZone)
        {
            var factor = Math.Clamp((AutoScrollEdgeZone - y) / AutoScrollEdgeZone, 0, 1);
            step = -Math.Max(2.0, AutoScrollMaxStep * factor);
        }
        else if (y > height - AutoScrollEdgeZone)
        {
            var factor = Math.Clamp((y - (height - AutoScrollEdgeZone)) / AutoScrollEdgeZone, 0, 1);
            step = Math.Max(2.0, AutoScrollMaxStep * factor);
        }

        if (Math.Abs(step) < 0.1)
        {
            _autoScrollTimer.Stop();
            return;
        }

        scrollArea.ScrollBy(new Vector(0, step));
        if (scrollArea.TranslatePoint(new Point(0, y), session.ItemsPanel) is { } ptInPanel)
        {
            UpdateDragPosition(session, ptInPanel.Y);
        }
    }

    private void AttachEscapeHandler()
    {
        DetachEscapeHandler();
        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _dragKeyTopLevel = topLevel;
            topLevel.AddHandler(KeyDownEvent, OnDragEscapeKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    private void DetachEscapeHandler()
    {
        if (_dragKeyTopLevel is { } topLevel)
        {
            topLevel.RemoveHandler(KeyDownEvent, OnDragEscapeKeyDown);
            _dragKeyTopLevel = null;
        }
    }

    private static int GetOriginalIndexAtSlot(DragSession session, int slot)
    {
        var origin = session.OriginIndex;
        var target = session.TargetIndex;
        if (slot == target) return origin;
        if (target > origin)
        {
            return slot >= origin && slot < target ? slot + 1 : slot;
        }
        if (target < origin)
        {
            return slot > target && slot <= origin ? slot - 1 : slot;
        }
        return slot;
    }

    private static double ComputeSlotTop(DragSession session, int slot)
    {
        var top = session.TierTop;
        for (var k = 0; k < slot; k++)
        {
            var origIdx = GetOriginalIndexAtSlot(session, k);
            top += session.Entries[origIdx].Height + session.Gap;
        }
        return top;
    }

    private static (Panel? ItemsPanel, Control? Container) FindItemsPanelAndContainer(ItemRowView rowView)
    {
        Visual? child = rowView;
        for (var parent = rowView.GetVisualParent(); parent is not null; child = parent, parent = parent.GetVisualParent())
        {
            if (parent is Panel panel && panel.GetVisualParent() is ItemsPresenter)
            {
                return (panel, child as Control);
            }
        }
        return (null, null);
    }

    private static List<DragEntry> CollectTierEntries(Panel itemsPanel, string? workspaceId, bool isPinned)
    {
        var entries = new List<DragEntry>();
        foreach (var child in itemsPanel.Children)
        {
            if (!child.IsEffectivelyVisible) continue;
            var row = child as ItemRowView
                ?? child.GetVisualDescendants().OfType<ItemRowView>().FirstOrDefault(r => r.DataContext is ItemRowViewModel { IsTopLevel: true });
            if (row is null
                || !row.IsEffectivelyVisible
                || row.DataContext is not ItemRowViewModel { IsTopLevel: true, CanReorder: true } vm
                || !string.Equals(vm.Item.WorkspaceId, workspaceId, StringComparison.Ordinal)
                || vm.IsPinned != isPinned)
            {
                continue;
            }
            entries.Add(new DragEntry(row, child, vm.Id, child.Bounds.Top, child.Bounds.Height));
        }
        entries.Sort((a, b) => a.RestTop.CompareTo(b.RestTop));
        return entries;
    }

    private ItemRowView? FindTopLevelRowView(Visual? source)
    {
        ItemRowView? topLevel = null;
        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (v is ItemRowView { DataContext: ItemRowViewModel { IsTopLevel: true } } row)
            {
                topLevel = row;
            }
        }
        return topLevel;
    }

    private sealed class DragEntry(ItemRowView view, Control container, string itemId, double restTop, double height)
    {
        public ItemRowView View { get; } = view;
        public Control Container { get; } = container;
        public string ItemId { get; } = itemId;
        public double RestTop { get; } = restTop;
        public double Height { get; } = height;
        public double TargetOffsetY { get; set; }
    }

    private sealed record PendingDragCommit(string ItemId, string AnchorItemId, bool After);

    private sealed class DragSession
    {
        public required int Generation { get; init; }
        public required Panel ItemsPanel { get; init; }
        public required ScrollArea? ScrollArea { get; init; }
        public required List<DragEntry> Entries { get; init; }
        public required int OriginIndex { get; init; }
        public int TargetIndex { get; set; }
        public required double PointerStartY { get; init; }
        public double LastPointerViewportY { get; set; }
        public required double Gap { get; init; }
        public required double TierTop { get; init; }
        public required double TierBottom { get; init; }
        public IPointer? CapturedPointer { get; set; }
        public bool IsSettling { get; set; }
        public PendingDragCommit? PendingCommit { get; set; }
    }
}
