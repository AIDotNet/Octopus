using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using StreamMark.Avalonia.Extensions;
using TKCode.Arc.Mobile;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Bots;

public sealed partial class BotGroupDetailPage : Page, IClosablePage
{
    private const double BottomPinTolerance = 36.0;

    private readonly BotGroupDetailViewModel _model;
    private readonly LongPress _longPress;
    private bool _followLatest = true;
    private (string Id, double Y)? _anchor;
    private bool _pendingLayout;

    public BotGroupDetailPage(BotGroupDetailViewModel model)
    {
        InitializeComponent();
        MarkdownServices.SetImageMaxSize(this, new Size(280, 220));
        DataContext = _model = model;
        _model.PropertyChanged += OnModelChanged;
        _model.TranscriptChanging += OnTranscriptChanging;
        _model.ScrollToBottomRequested += OnScrollToBottomRequested;
        TranscriptScroll.ScrollChanged += OnScrollChanged;
        _longPress = new LongPress(
            TranscriptScroll,
            OnTranscriptLongPress,
            delay: TimeSpan.FromMilliseconds(650),
            ignoreInteractiveControls: true,
            edgeGuard: 16,
            scrollViewer: TranscriptScroll);
    }

    internal bool IsFollowingLatest => _followLatest;

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_model.CurrentThreadId))
        {
            _followLatest = true;
            _anchor = null;
            UpdateScrollToBottomVisibility();
        }
    }

    private void OnScrollToBottomRequested()
    {
        _followLatest = true;
        _anchor = null;
        TranscriptScroll.ScrollToEnd();
        UpdateScrollToBottomVisibility();
    }

    private void OnScrollToBottomClick(object? sender, RoutedEventArgs e) => OnScrollToBottomRequested();

    private void OnTranscriptChanging()
    {
        if (_pendingLayout) return;
        if (!_followLatest)
        {
            // Measure after the host responds, so scrolling during a slow read is respected.
            foreach (var row in TranscriptItems.GetRealizedContainers())
            {
                if (row.DataContext is BotGroupEntryItemViewModel item &&
                    row.TranslatePoint(default, TranscriptScroll) is { } p &&
                    p.Y + row.Bounds.Height > 0 && p.Y < TranscriptScroll.Viewport.Height)
                {
                    _anchor = (item.Entry.Id, p.Y);
                    break;
                }
            }
        }
        _pendingLayout = true;
        TranscriptScroll.LayoutUpdated += OnTranscriptLayout;
    }

    private void OnTranscriptLayout(object? sender, EventArgs e)
    {
        TranscriptScroll.LayoutUpdated -= OnTranscriptLayout;
        _pendingLayout = false;
        if (_followLatest)
        {
            TranscriptScroll.ScrollToEnd();
        }
        else if (_anchor is { } anchor &&
                 _model.Entries.FirstOrDefault(entry => entry.Entry.Id == anchor.Id) is { } item &&
                 TranscriptItems.ContainerFromItem(item)?.TranslatePoint(default, TranscriptScroll) is { } p)
        {
            TranscriptScroll.Offset += new Vector(0, p.Y - anchor.Y);
        }
        _anchor = null;
        UpdateScrollToBottomVisibility();
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_pendingLayout) return;
        var extentY = TranscriptScroll.Extent.Height;
        var viewportY = TranscriptScroll.Viewport.Height;
        if (extentY <= viewportY + 1)
        {
            _followLatest = true;
            UpdateScrollToBottomVisibility();
            return;
        }

        var bottom = extentY - viewportY;
        var distance = bottom - TranscriptScroll.Offset.Y;
        var layoutClamp = Math.Max(0, e.ViewportDelta.Y) + Math.Max(0, -e.ExtentDelta.Y);
        if (e.OffsetDelta.Y < -layoutClamp - 0.5 && distance > 1)
        {
            _followLatest = false;
            _model.KeepVisibleHistory();
            if (TranscriptScroll.Offset.Y <= 64 && _model.HasEarlier)
            {
                // Let this scroll layout finish before inserting rows (demo reads complete synchronously).
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_followLatest && TranscriptScroll.Offset.Y <= 64 && _model.LoadEarlierCommand.CanExecute(null))
                        _model.LoadEarlierCommand.Execute(null);
                }, DispatcherPriority.Background);
            }
        }
        else if (Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5)
        {
            if (_followLatest && distance > 1) TranscriptScroll.ScrollToEnd();
        }
        else if (e.OffsetDelta.Y > 0.5 && distance <= BottomPinTolerance)
        {
            _followLatest = true;
        }
        UpdateScrollToBottomVisibility();
    }

    private void UpdateScrollToBottomVisibility()
    {
        var hasOverflow = TranscriptScroll.Extent.Height > TranscriptScroll.Viewport.Height + 1;
        ScrollToBottomButton.IsVisible = !_followLatest && hasOverflow;
    }

    private bool OnTranscriptLongPress(StyledElement pressed)
    {
        var text = ExtractCopyableText(pressed);
        if (string.IsNullOrWhiteSpace(text)) return false;
        ShowMessageActionsSheet(text);
        return true;
    }

    internal void ShowMessageActionsSheet(string text)
    {
        MobileHost.Haptic(Voice.HapticKind.Light);
        MessageActionsSheet.Title = MobileLangResources.Get(MobileLangResourceKind.ConversationMessageActions);
        MessageActionsSheet.Actions.Clear();
        MessageActionsSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationCopyMessage),
            Command = new RelayCommand(() => _ = CopyTextAsync(text)),
        });
        MessageActionsSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationSelectText),
            Command = new RelayCommand(() => OpenSelectTextSheet(text)),
        });
        MessageActionsSheet.IsOpen = true;
    }

    private void OpenSelectTextSheet(string text)
    {
        SelectTextField.Text = text;
        SelectTextSheet.IsOpen = true;
    }

    private void OnSelectTextCopyAllClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(SelectTextField.Text)) return;
        SelectTextSheet.IsOpen = false;
        _ = CopyTextAsync(SelectTextField.Text);
    }

    internal string? ExtractCopyableText(StyledElement pressed)
    {
        for (var element = pressed; element is not null && !ReferenceEquals(element, TranscriptScroll); element = element.Parent)
        {
            switch (element.DataContext)
            {
                case BotGroupTurnCardViewModel card:
                {
                    if (!string.IsNullOrWhiteSpace(card.BodyText)) return card.BodyText;
                    if (!string.IsNullOrWhiteSpace(card.ErrorText)) return card.ErrorText;
                    return null;
                }
                case BotGroupEntryItemViewModel entry:
                {
                    if (!string.IsNullOrWhiteSpace(entry.Text)) return entry.Text;
                    var turnTexts = entry.Turns
                        .Select(t => !string.IsNullOrWhiteSpace(t.BodyText) ? t.BodyText : t.ErrorText)
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToList();
                    return turnTexts.Count > 0 ? string.Join("\n\n", turnTexts) : null;
                }
            }
        }
        return null;
    }

    private async Task CopyTextAsync(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
                GroupToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopiedShort));
                return;
            }
        }
        catch
        {
            // Clipboard may be unavailable on headless or restricted environments.
        }
        GroupToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopyUnavailable));
    }

    public void OnClosed()
    {
        _longPress.Dispose();
        TranscriptScroll.ScrollChanged -= OnScrollChanged;
        TranscriptScroll.LayoutUpdated -= OnTranscriptLayout;
        _model.ScrollToBottomRequested -= OnScrollToBottomRequested;
        _model.TranscriptChanging -= OnTranscriptChanging;
        _model.PropertyChanged -= OnModelChanged;
        _model.Dispose();
    }
}
