using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Bots;

public sealed partial class BotGroupDetailPage : Page, IClosablePage
{
    private readonly BotGroupDetailViewModel _model;
    private bool _followLatest = true;
    private (string Id, double Y)? _anchor;
    private bool _pendingLayout;

    public BotGroupDetailPage(BotGroupDetailViewModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        _model.PropertyChanged += OnModelChanged;
        _model.TranscriptChanging += OnTranscriptChanging;
        TranscriptScroll.ScrollChanged += OnScrollChanged;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_model.CurrentThreadId))
        {
            _followLatest = true;
            _anchor = null;
        }
    }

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
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_pendingLayout) return;
        var bottom = TranscriptScroll.Extent.Height - TranscriptScroll.Viewport.Height;
        var distance = bottom - TranscriptScroll.Offset.Y;
        var layoutClamp = Math.Max(0, e.ViewportDelta.Y) + Math.Max(0, -e.ExtentDelta.Y);
        if (e.OffsetDelta.Y < -layoutClamp - 0.5 && distance > 1)
        {
            _followLatest = false;
            _model.KeepVisibleHistory();
            if (TranscriptScroll.Offset.Y <= 64 && _model.HasEarlier && !_model.IsLoading)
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
        else if (e.OffsetDelta.Y > 0.5 && distance <= 1)
        {
            _followLatest = true;
        }
    }

    public void OnClosed()
    {
        TranscriptScroll.ScrollChanged -= OnScrollChanged;
        TranscriptScroll.LayoutUpdated -= OnTranscriptLayout;
        _model.TranscriptChanging -= OnTranscriptChanging;
        _model.PropertyChanged -= OnModelChanged;
        _model.Dispose();
    }
}
