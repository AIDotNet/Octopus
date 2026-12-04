using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

public partial class ItemRowView : UserControl
{
    private ItemRowViewModel? _model;

    public ItemRowView() => InitializeComponent();

    /// <summary>Shows where a dragged top-level session would be inserted relative to this row group.</summary>
    public void ShowDropMark(DropMark mark)
    {
        BeforeLine.IsVisible = mark == DropMark.Before;
        AfterLine.IsVisible = mark == DropMark.After;
    }

    /// <summary>Subtly dims this row group while it is actively being dragged.</summary>
    public void SetDragging(bool dragging)
    {
        RowRoot.Opacity = dragging ? 0.52 : 1.0;
    }

    /// <summary>
    /// Returns true when <paramref name="source"/> is an interactive control that should handle its own pointer press
    /// (expand/collapse pills, inline rename editor, or a nested child row) instead of starting a drag on this row.
    /// </summary>
    internal bool ShouldIgnoreDragStart(Visual? source)
    {
        if (source is null) return true;
        if (_model is null || !_model.CanReorder || _model.IsRenaming) return true;

        // Only initiate top-level drag from the primary RowButton (excluding SpawnedChildren gutter, SubagentListView, and Editor).
        if (!ReferenceEquals(source, RowButton) && !RowButton.IsVisualAncestorOf(source)) return true;

        // Ignore secondary toggle buttons inside the row (children pill / subagent pill), but allow RowButton and DragHandle.
        var button = source.FindAncestorOfType<Avalonia.Controls.Button>(includeSelf: true);
        if (button is not null && !ReferenceEquals(button, RowButton))
        {
            return true;
        }
        return false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.PropertyChanged -= OnModelChanged;
        _model = DataContext as ItemRowViewModel;
        if (_model is null)
        {
            return;
        }
        _model.PropertyChanged += OnModelChanged;
        AttachContextMenu(_model);
    }

    internal static List<MenuFactory.Entry> MenuOf(ItemRowViewModel model)
    {
        var entries = new List<MenuFactory.Entry>
        {
            new(AppLangResources.Get(AppLangResourceKind.Rename), model.BeginRenameCommand, Glyph: ArcIcons.Pencil),
        };
        if (model.CanRestart)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.Restart), model.RestartCommand, Glyph: ArcIcons.RotateCw));
        }
        entries.Add(new(AppLangResources.Get(AppLangResourceKind.MoveToRightGroup), model.MoveToNewGroupCommand, Glyph: ArcIcons.PanelRight));

        if (model.CanReorder)
        {
            var pinLabel = AppLangResources.Get(model.IsPinned ? AppLangResourceKind.UnpinItem : AppLangResourceKind.PinItem);
            var pinGlyph = Lucide.Geometry(model.IsPinned ? LucideIconKind.PinOff : LucideIconKind.Pin);
            entries.Add(new(pinLabel, model.TogglePinCommand, SeparatorBefore: true, Glyph: pinGlyph));
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), model.MoveToTopCommand, Glyph: Lucide.Geometry(LucideIconKind.ArrowUpToLine)));
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.MoveItemToBottom), model.MoveToBottomCommand, Glyph: Lucide.Geometry(LucideIconKind.ArrowDownToLine)));
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), model.ResetAutoOrderCommand, Glyph: Lucide.Geometry(LucideIconKind.RotateCcw)));
        }

        if (model.CanFetchBackWorkspace)
        {
            entries.Add(new(model.FetchBackWorkspaceLabel, model.FetchBackWorkspaceCommand, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.Download)));
        }
        if (model.CanRemoveWorkspace)
        {
            entries.Add(new(model.RemoveWorkspaceLabel, model.RemoveWorkspaceCommand, SeparatorBefore: !model.CanFetchBackWorkspace, Glyph: ArcIcons.Trash2));
        }

        entries.Add(new(AppLangResources.Get(AppLangResourceKind.CloseItem), model.CloseCommand, SeparatorBefore: true, Glyph: ArcIcons.X));
        return entries;
    }

    private void AttachContextMenu(ItemRowViewModel model) => MenuFactory.Attach(RowButton, MenuOf(model));

    private void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_model is null) return;
        if (e.PropertyName == nameof(ItemRowViewModel.IsRenaming) && _model.IsRenaming)
        {
            UiContext.PostToUi(() => Editor.BeginEdit(), DispatcherPriority.Input);
        }
        else if (e.PropertyName is nameof(ItemRowViewModel.IsPinned)
            or nameof(ItemRowViewModel.CanReorder)
            or nameof(ItemRowViewModel.IsManualOrder)
            or nameof(ItemRowViewModel.CanMoveToTop)
            or nameof(ItemRowViewModel.CanMoveToBottom))
        {
            AttachContextMenu(_model);
        }
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e) => _model?.BeginRenameCommand.Execute(null);

    private void OnTextCommitted(object? sender, InlineEditCommittedEventArgs e) => _model?.CommitRename(e.NewValue);

    private void OnEditCanceled(object? sender, RoutedEventArgs e)
    {
        _model?.IsRenaming = false;
    }
}
