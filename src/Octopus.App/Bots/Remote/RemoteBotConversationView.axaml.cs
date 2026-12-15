using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.Terminal.Avalonia;

namespace Octopus.App.Bots.Remote;

public partial class RemoteBotConversationView : UserControl
{
    private RemoteBotConversationViewModel? _model;
    private TextBox ComposerInput => ComposerView.Input;

    public RemoteBotConversationView()
    {
        InitializeComponent();
        TimelineView.JumpToBottomCommand = new RelayCommand(() => TimelineView.QueueScrollToBottom(force: true));
        TextInputContextMenu.Attach(ComposerInput, TryPasteClipboardImageAsync);
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDropAsync);
        DataContextChanged += (_, _) => BindModel();
        AttachedToVisualTree += (_, _) => BindModel();
        DetachedFromVisualTree += (_, _) => UnbindModel();
    }

    private void BindModel()
    {
        UnbindModel();
        _model = DataContext as RemoteBotConversationViewModel;
        _model?.Entries.CollectionChanged += OnEntriesChanged;
        _model?.FocusComposerRequested += FocusComposer;
        TimelineView.QueueScrollToBottom(force: true);
    }

    private void UnbindModel()
    {
        DropOverlay.IsVisible = false;
        _model?.CloseInlinePickers();
        _model?.Entries.CollectionChanged -= OnEntriesChanged;
        _model?.FocusComposerRequested -= FocusComposer;
        _model = null;
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_model?.Entries.Count == 0) TimelineView.IsPinnedToBottom = true;
        TimelineView.QueueScrollToBottom(force: false);
    }

    private void OnLoadEarlierClick(object? sender, RoutedEventArgs e) => TimelineView.IsPinnedToBottom = false;

    private void FocusComposer() => Dispatcher.UIThread.Post(() =>
    {
        var caret = _model?.ComposerCaretIndex ?? ComposerInput.Text?.Length ?? 0;
        ComposerInput.Focus();
        ComposerInput.CaretIndex = Math.Clamp(caret, 0, ComposerInput.Text?.Length ?? 0);
    });

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is not { } model) return;

        var pasteModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.V && e.KeyModifiers == pasteModifier && model.SupportsUpload)
        {
            _ = TryPasteClipboardImageAsync();
            return;
        }

        var pickerOpen = model.IsCommandPopupOpen || model.IsMentionPopupOpen;
        if (e.Key == Key.Escape)
        {
            if (model.ScriptPreview.IsOpen)
            {
                model.ScriptPreview.Close();
                e.Handled = true;
                return;
            }
            if (pickerOpen)
            {
                model.DismissInlinePickers();
                e.Handled = true;
                return;
            }
        }

        if (ComposerInput.GetVisualDescendants().OfType<TextPresenter>().Any(p => !string.IsNullOrEmpty(p.PreeditText))) return;

        if (pickerOpen)
        {
            if (e.Key == Key.Up && model.MovePickerSelection(-1))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && model.MovePickerSelection(1))
            {
                e.Handled = true;
                return;
            }
            if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Right && model.TryDrillMentionCategory())
            {
                e.Handled = true;
                return;
            }
            if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Left or Key.Back && model.TryGoBackMentionCategory())
            {
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Tab || (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
                && model.CommitSelectedPickerItem())
            {
                e.Handled = true;
                return;
            }
        }

        if (e.KeyModifiers == KeyModifiers.None && model.IsConnected && !ComposerView.IsPickerOpen)
        {
            if ((e.Key == Key.Up && model.NavigateHistoryUp()) || (e.Key == Key.Down && model.NavigateHistoryDown()))
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key != Key.Enter) return;
        var action = ComposerSendShortcut.ClassifyEnter(
            e.Key,
            e.KeyModifiers,
            model.ComposerSendShortcutMode,
            supportsSendNow: false);
        if (action != ComposerEnterAction.Send) return;
        if (!model.CanSend)
        {
            if (model.ComposerSendShortcutMode == Octopus.Core.Settings.ComposerSendShortcuts.ModEnter)
            {
                e.Handled = true;
            }
            return;
        }
        e.Handled = true;
        TimelineView.QueueScrollToBottom(force: true);
        _ = model.SendCommand.ExecuteAsync(null);
    }

    private async Task TryPasteClipboardImageAsync()
    {
        if (_model is not { SupportsUpload: true } model || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            var formats = await clipboard.GetDataFormatsAsync();
            if (!formats.Contains(DataFormat.Bitmap)) return;
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null) return;
            using var ms = new MemoryStream();
            bitmap.Save(ms, PngBitmapEncoderOptions.Default);
            await model.AttachImageBytesAsync(ms.ToArray(), $"paste-{DateTime.Now:HHmmss}.png");
        }
        catch
        {
            // Ignore clipboard errors; text paste proceeds normally.
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = _model is { SupportsUpload: true } && TerminalFileDrop.HasFiles(e.DataTransfer);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        DropOverlay.IsVisible = canDrop;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => DropOverlay.IsVisible = false;

    private async void OnDropAsync(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        var paths = TerminalFileDrop.ExtractLocalPaths(e.DataTransfer);
        if (_model is not { SupportsUpload: true } model || paths.Count == 0)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        try
        {
            await model.AttachFilePathsAsync(paths);
            ComposerInput.Focus();
        }
        catch
        {
            // Ignore unexpected I/O errors during async drop attachment.
        }
    }
}
