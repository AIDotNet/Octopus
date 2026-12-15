using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Mobile.Shell;
using TKCode.Arc;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Files;

/// <summary>Shows and edits a single text, Markdown, image, or video file on the host.</summary>
public partial class FileViewerPage : Page, IClosablePage
{
    private readonly FileViewerViewModel _viewModel;
    private IVideoPlayer? _boundPlayer;
    private bool _closed;

    public FileViewerPage(FileViewerViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.TopLevelProvider = () => TopLevel.GetTopLevel(this);
        viewModel.HandleBackBeforeClose = HandleBackBeforeClose;
        viewModel.ToastRequested += OnToastRequested;
        viewModel.CopyTextRequested += OnCopyTextRequested;
        viewModel.InsertSnippetRequested += OnInsertSnippetRequested;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        VideoPlayerControl.StateChanged += OnVideoStateChanged;
        VideoPlayerControl.PropertyChanged += OnVideoPropertyChanged;
        MobileHost.Backgrounded += OnAppBackgrounded;
        SyncVideoSource();
        _ = viewModel.LoadAsync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EnsureOverlayLayer();
        SyncVideoSource();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        VideoPlayerControl.Pause();
    }

    private bool HandleBackBeforeClose()
    {
        if (VideoPlayerControl.IsFullScreen)
        {
            VideoPlayerControl.ExitFullScreen();
            return true;
        }
        return false;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileViewerViewModel.VideoSource))
        {
            SyncVideoSource();
        }
    }

    private void SyncVideoSource()
    {
        if (_closed) return;
        var source = _viewModel.VideoSource;
        if (!Equals(VideoPlayerControl.Source, source))
        {
            VideoPlayerControl.Source = source;
        }
    }

    private void OnVideoStateChanged(object? sender, RoutedEventArgs e) => SyncVideoInfo();

    private void OnVideoPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == VideoPlayer.PlayerProperty)
        {
            BindUnderlyingPlayer(VideoPlayerControl.Player);
            SyncVideoInfo();
        }
        else if (e.Property == VideoPlayer.DurationProperty)
        {
            SyncVideoInfo();
        }
    }

    private void BindUnderlyingPlayer(IVideoPlayer? next)
    {
        if (ReferenceEquals(_boundPlayer, next)) return;
        _boundPlayer?.NaturalSizeChanged -= OnNaturalSizeChanged;
        _boundPlayer = next;
        _boundPlayer?.NaturalSizeChanged += OnNaturalSizeChanged;
    }

    private void OnNaturalSizeChanged(object? sender, EventArgs e) => SyncVideoInfo();

    private void SyncVideoInfo()
    {
        if (_closed) return;
        var natural = VideoPlayerControl.Player?.NaturalSize ?? default;
        _viewModel.UpdateVideoInfo(natural.Width, natural.Height, VideoPlayerControl.Duration);
    }

    private void OnAppBackgrounded()
    {
        if (_closed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            VideoPlayerControl.Pause();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed) VideoPlayerControl.Pause();
            });
        }
    }

    private void EnsureOverlayLayer()
    {
        if (OverlayLayer.GetOverlayLayer(this) is not null) return;
        var manager = this.FindAncestorOfType<VisualLayerManager>()
            ?? TopLevel.GetTopLevel(this)?.FindDescendantOfType<VisualLayerManager>();
        if (manager is not null && !manager.EnableOverlayLayer)
        {
            manager.EnableOverlayLayer = true;
        }
    }

    private void OnToastRequested(string message) => ViewerToast.Show(message);

    private async void OnCopyTextRequested(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch
        {
            // Clipboard unavailable on headless or restricted platforms.
        }
    }

    private void OnInsertSnippetRequested(string snippet)
    {
        var current = _viewModel.EditorText ?? "";
        var caret = Math.Clamp(FileEditorBox.CaretIndex, 0, current.Length);
        var updated = current.Insert(caret, snippet);
        _viewModel.EditorText = updated;
        // Place caret inside paired delimiters like {}, [], () for effortless mobile coding.
        var advance = snippet is "{}" or "[]" or "()" ? 1 : snippet.Length;
        FileEditorBox.CaretIndex = Math.Min(updated.Length, caret + advance);
        FileEditorBox.Focus();
    }

    public void OnClosed()
    {
        if (_closed) return;
        _closed = true;
        MobileHost.Backgrounded -= OnAppBackgrounded;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.CopyTextRequested -= OnCopyTextRequested;
        _viewModel.InsertSnippetRequested -= OnInsertSnippetRequested;
        _viewModel.TopLevelProvider = null;
        _viewModel.HandleBackBeforeClose = null;
        VideoPlayerControl.StateChanged -= OnVideoStateChanged;
        VideoPlayerControl.PropertyChanged -= OnVideoPropertyChanged;
        BindUnderlyingPlayer(null);
        if (VideoPlayerControl.IsFullScreen)
        {
            VideoPlayerControl.ExitFullScreen();
        }
        VideoPlayerControl.Pause();
        VideoPlayerControl.Source = null;
        _viewModel.Dispose();
    }
}
