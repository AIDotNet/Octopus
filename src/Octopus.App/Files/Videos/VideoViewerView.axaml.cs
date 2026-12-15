using Avalonia;
using Avalonia.Controls;
using Octopus.App.AgentGui;
using TKCode.Arc;

namespace Octopus.App.Files.Videos;

public partial class VideoViewerView : UserControl, IFileViewerView
{
    private VideoViewerModel? _model;
    private IVideoPlayer? _boundPlayer;

    public VideoViewerView()
    {
        InitializeComponent();
        Player.StateChanged += OnPlayerStateChanged;
        Player.PropertyChanged += OnPlayerPropertyChanged;
    }

    public VideoPlayer VideoControl => Player;

    public void FocusViewer() => Player.Focus();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ConversationImageViewer.EnsureOverlayLayer(this);
        if (_model is not null)
        {
            SyncSource(_model, forceReload: false);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Player.IsFullScreen)
        {
            Player.ExitFullScreen();
        }
        Player.Pause();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.ReloadRequested -= OnModelReloadRequested;
        _model = DataContext as VideoViewerModel;
        if (_model is not null)
        {
            _model.ReloadRequested += OnModelReloadRequested;
            SyncSource(_model, forceReload: false);
        }
        else
        {
            ClearPlayer();
        }
    }

    private void OnModelReloadRequested(object? sender, EventArgs e)
    {
        if (_model is not null)
        {
            SyncSource(_model, forceReload: true);
        }
    }

    private void SyncSource(VideoViewerModel model, bool forceReload)
    {
        if (model.Source is not { } source)
        {
            ClearPlayer();
            return;
        }
        if (forceReload && Player.Source is not null)
        {
            Player.Source = null;
        }
        ReplaceTextTracks(model.SidecarTracks);
        if (!Equals(Player.Source, source))
        {
            Player.Source = source;
        }
    }

    private void ClearPlayer()
    {
        BindUnderlyingPlayer(null);
        if (Player.IsFullScreen)
        {
            Player.ExitFullScreen();
        }
        Player.Pause();
        Player.Source = null;
        Player.TextTracks.Clear();
    }

    private void ReplaceTextTracks(IReadOnlyList<VideoTextTrack> tracks)
    {
        Player.TextTracks.Clear();
        foreach (var track in tracks)
        {
            Player.TextTracks.Add(track);
        }
    }

    private void OnPlayerStateChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SyncMediaInfo();

    private void OnPlayerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == VideoPlayer.PlayerProperty)
        {
            BindUnderlyingPlayer(Player.Player);
            SyncMediaInfo();
        }
        else if (e.Property == VideoPlayer.DurationProperty)
        {
            SyncMediaInfo();
        }
    }

    private void BindUnderlyingPlayer(IVideoPlayer? next)
    {
        if (ReferenceEquals(_boundPlayer, next)) return;
        _boundPlayer?.NaturalSizeChanged -= OnNaturalSizeChanged;
        _boundPlayer = next;
        _boundPlayer?.NaturalSizeChanged += OnNaturalSizeChanged;
    }

    private void OnNaturalSizeChanged(object? sender, EventArgs e) => SyncMediaInfo();

    private void SyncMediaInfo()
    {
        if (_model is null) return;
        var natural = Player.Player?.NaturalSize ?? default;
        _model.UpdateMediaInfo(natural.Width, natural.Height, Player.Duration);
    }
}
