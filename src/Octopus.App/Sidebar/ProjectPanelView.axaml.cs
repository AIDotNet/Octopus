using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Launcher;
using Octopus.App.RunConfigs;
using TKCode.Arc;

namespace Octopus.App.Sidebar;

public partial class ProjectPanelView : UserControl
{
    private ProjectPanelViewModel? _model;
    private readonly ProjectSwitchMotion.ContentEntranceTransition _switchMotion;
    private string? _lastProjectId;
    private bool _isEditingName;
    private string? _editingProjectId;

    // Application format (not in-process): required on macOS Avalonia so AppKit pasteboard receives a valid type.
    private static readonly DataFormat<string> ItemFormat = DataFormat.CreateStringApplicationFormat("octopus.sidebar-item");
    private const double DragThreshold = 6;

    private PointerPressedEventArgs? _press;
    private Point _pressPoint;
    private string? _pressedItemId;
    private ItemRowView? _pressedRowView;
    private bool _dragging;
    private ItemRowView? _markView;
    private DropMark _mark;

    public ProjectPanelView()
    {
        InitializeComponent();
        _switchMotion = new ProjectSwitchMotion.ContentEntranceTransition(this, ProjectContentRoot);
        ItemList.ItemTitleSelector = item => (item as ItemRowViewModel)?.Title ?? "";
        ItemList.ContainerPrepared += (_, e) => MakeCompact(e.Container);
        NameInput.AddHandler(KeyDownEvent, OnNameInputKeyDown, RoutingStrategies.Tunnel);
        NameInput.PropertyChanged += OnNameInputPropertyChanged;
        NameInput.LostFocus += OnNameInputLostFocus;

        // Top-level session rows are buttons that consume presses themselves: intercept in Tunnel phase for drag start.
        AddHandler(PointerPressedEvent, OnItemPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnItemPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, _) => ClearPendingPress(), RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnItemDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => Mark(null, DropMark.None));
        AddHandler(DragDrop.DropEvent, OnItemDrop);
    }

    /// <summary>True while the project name inline editor is open.</summary>
    public bool IsEditingProjectName => _isEditingName;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.RenameRequested -= OnRenameRequested;
            _model.PropertyChanged -= OnModelPropertyChanged;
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
        _switchMotion.Dispose();
        if (_isEditingName)
        {
            EndNameEdit(focusDisplay: false);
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
    private static readonly AttachedProperty<IDisposable?> RowBackgroundSubProperty =
        AvaloniaProperty.RegisterAttached<ProjectPanelView, TemplatedControl, IDisposable?>("RowBackgroundSub");

    /// <summary>
    /// Arc's reorderable row is a card with a large grip on the left and a position number; a sidebar row is flat and
    /// 30px high, with a small grip at its right end that shows under the pointer. The parts are Arc's own (its grip
    /// cannot be created from outside), restyled with local values, so dragging and the keyboard work as in Arc.
    /// </summary>
    private void MakeCompact(Control container)
    {
        if (container is not TemplatedControl item || item.GetValue(CompactWiredProperty))
        {
            return;
        }
        item.SetValue(CompactWiredProperty, true);
        item.DetachedFromVisualTree += (_, _) =>
        {
            item.GetValue(RowBackgroundSubProperty)?.Dispose();
            item.SetValue(RowBackgroundSubProperty, null);
        };
        item.TemplateApplied += (_, e) =>
        {
            item.GetValue(RowBackgroundSubProperty)?.Dispose();
            item.SetValue(RowBackgroundSubProperty, null);
            if (e.NameScope.Find<Border>("PART_Row") is not { } row
                || e.NameScope.Find<Control>("PART_Handle") is not { } handle)
            {
                return;
            }
            // The panel's own color: invisible at rest, and it covers the rows a lifted row passes over.
            if (item.IsAttachedToVisualTree())
            {
                item.SetValue(RowBackgroundSubProperty, row.Bind(Border.BackgroundProperty, PanelRoot.GetObservable(Panel.BackgroundProperty)));
            }
            row.BorderThickness = default;
            row.BoxShadow = default;
            row.MinHeight = 0;
            row.Padding = default;
            if (e.NameScope.Find<ContentPresenter>("PART_ContentPresenter") is { } content)
            {
                content.Margin = default;
            }
            var presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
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
        _press = null;
        _pressedItemId = null;
        _pressedRowView = null;
    }

    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ClearPendingPress();
        if (_dragging || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
        {
            return;
        }
        var rowView = FindTopLevelRowView(source);
        if (rowView is not { DataContext: ItemRowViewModel { CanReorder: true } vm } || rowView.ShouldIgnoreDragStart(source))
        {
            return;
        }
        _press = e;
        _pressPoint = e.GetPosition(this);
        _pressedItemId = vm.Id;
        _pressedRowView = rowView;
    }

    private async void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _pressedItemId is not { } itemId || _dragging)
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
        var rowView = _pressedRowView;
        ClearPendingPress();
        _dragging = true;
        rowView?.SetDragging(true);
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(ItemFormat, itemId));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
        }
        finally
        {
            rowView?.SetDragging(false);
            _dragging = false;
            Mark(null, DropMark.None);
        }
    }

    private void OnItemDragOver(object? sender, DragEventArgs e)
    {
        var plan = PlanOf(e);
        e.DragEffects = plan is null ? DragDropEffects.None : DragDropEffects.Move;
        Mark(plan?.View, plan?.Mark ?? DropMark.None);
    }

    private void OnItemDrop(object? sender, DragEventArgs e)
    {
        Mark(null, DropMark.None);
        if (PlanOf(e) is not { } plan || _model is not { } model)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }
        e.DragEffects = DragDropEffects.Move;
        plan.Apply(model);
    }

    private ItemDropPlan? PlanOf(DragEventArgs e)
    {
        if (_model is null || e.DataTransfer.TryGetValue(ItemFormat) is not { } draggedId)
        {
            return null;
        }
        var draggedVm = _model.Items.FirstOrDefault(r => string.Equals(r.Id, draggedId, StringComparison.Ordinal));
        if (draggedVm is not { CanReorder: true })
        {
            return null;
        }

        var source = e.Source as Visual;
        var targetView = FindTopLevelRowView(source);
        if (targetView is { DataContext: ItemRowViewModel targetVm })
        {
            if (string.Equals(targetVm.Id, draggedId, StringComparison.Ordinal))
            {
                return null;
            }
            if (!string.Equals(draggedVm.Item.WorkspaceId, targetVm.Item.WorkspaceId, StringComparison.Ordinal))
            {
                return null;
            }

            if (draggedVm.IsPinned == targetVm.IsPinned)
            {
                var after = e.GetPosition(targetView).Y > targetView.Bounds.Height / 2.0;
                return new ItemDropPlan(targetView, after ? DropMark.After : DropMark.Before,
                    m => m.MoveItemRelative(draggedId, targetVm.Id, after));
            }

            // Clamp drags across the pinned/unpinned boundary so the visual DropMark always matches the landing spot.
            var sameTierViews = GetVisibleTopLevelRowViews(draggedVm.Item.WorkspaceId, draggedVm.IsPinned);
            if (!draggedVm.IsPinned && targetVm.IsPinned)
            {
                var firstUnpinned = sameTierViews.FirstOrDefault();
                if (firstUnpinned?.DataContext is ItemRowViewModel firstVm && !string.Equals(firstVm.Id, draggedId, StringComparison.Ordinal))
                {
                    return new ItemDropPlan(firstUnpinned, DropMark.Before,
                        m => m.MoveItemRelative(draggedId, firstVm.Id, after: false));
                }
                return null;
            }
            else
            {
                var lastPinned = sameTierViews.LastOrDefault();
                if (lastPinned?.DataContext is ItemRowViewModel lastVm && !string.Equals(lastVm.Id, draggedId, StringComparison.Ordinal))
                {
                    return new ItemDropPlan(lastPinned, DropMark.After,
                        m => m.MoveItemRelative(draggedId, lastVm.Id, after: true));
                }
                return null;
            }
        }

        // Dropping on empty space below items in the same list/workspace places the item at the end of its tier.
        if (source?.FindAncestorOfType<ScrollArea>(includeSelf: true) is null)
        {
            return null;
        }
        if (source.FindAncestorOfType<WorkspaceGroupView>(includeSelf: true)?.DataContext is WorkspaceGroupViewModel wsGroup)
        {
            var expectedWsId = wsGroup.IsDefault ? null : wsGroup.WorkspaceId;
            if (!string.Equals(draggedVm.Item.WorkspaceId, expectedWsId, StringComparison.Ordinal))
            {
                return null;
            }
        }

        var tierViews = GetVisibleTopLevelRowViews(draggedVm.Item.WorkspaceId, draggedVm.IsPinned);
        var tail = tierViews.LastOrDefault();
        if (tail?.DataContext is ItemRowViewModel tailVm && !string.Equals(tailVm.Id, draggedId, StringComparison.Ordinal))
        {
            return new ItemDropPlan(tail, DropMark.After, m => m.MoveItemRelative(draggedId, tailVm.Id, after: true));
        }
        return null;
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

    private List<ItemRowView> GetVisibleTopLevelRowViews(string? workspaceId, bool isPinned)
    {
        var result = new List<ItemRowView>();
        foreach (var row in this.GetVisualDescendants().OfType<ItemRowView>())
        {
            if (row.IsEffectivelyVisible
                && row.DataContext is ItemRowViewModel { IsTopLevel: true } vm
                && string.Equals(vm.Item.WorkspaceId, workspaceId, StringComparison.Ordinal)
                && vm.IsPinned == isPinned)
            {
                result.Add(row);
            }
        }
        return result;
    }

    private void Mark(ItemRowView? view, DropMark mark)
    {
        if (ReferenceEquals(view, _markView) && mark == _mark)
        {
            return;
        }
        _markView?.ShowDropMark(DropMark.None);
        _markView = view;
        _mark = mark;
        _markView?.ShowDropMark(mark);
    }

    private sealed record ItemDropPlan(ItemRowView? View, DropMark Mark, Action<ProjectPanelViewModel> Apply);
}
