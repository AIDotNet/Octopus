using AwA.Arc.Video;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Files;

/// <summary>
/// Shows a video as large as the space around it allows, with its bar of controls: that one keeps its size and stays in
/// view on a narrow or a low screen.
/// </summary>
public sealed partial class VideoStage : Component
{
    private const double ControlsHeight = 58;
    private const double DefaultAspect = 16.0 / 9.0;

    private readonly Ref<Element> _space = new();
    private UIRoot? _root;
    private (float Width, float Height) _size = (320, 180);

    public IVideoPlayer? Player { get; set; }
    public VideoSource? Source { get; set; }
    public string? Title { get; set; }
    public string? Name { get; set; }

    /// <summary>The player has other news: another state, the size or the length of the video.</summary>
    public Action? OnPlayerChanged { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        _root = Root;
        _root?.LayoutCompleted += OnLayoutCompleted;
    }

    protected override void OnUnmount()
    {
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _root = null;
        base.OnUnmount();
    }

    protected override Node Build() => new Div
    {
        Ref = _space,
        Children =
        [
            new VideoPlayer
            {
                Player = Player,
                Source = Source,
                Title = Title,
                Width = _size.Width,
                Height = _size.Height,
                OnStateChanged = _ => OnPlayerChanged?.Invoke(),
            },
        ],
    }.With("video-stage", null, Name);

    /// <summary>The largest picture of the video's shape that fits, above the controls.</summary>
    internal static (float Width, float Height) Fit(double width, double height, double videoWidth, double videoHeight)
    {
        var aspect = videoWidth > 0 && videoHeight > 0 ? videoWidth / videoHeight : DefaultAspect;
        var picture = Math.Max(1, height - ControlsHeight);
        var fitted = Math.Min(Math.Max(1, width), picture * aspect);
        return ((float)Math.Floor(fitted), (float)Math.Floor(fitted / aspect));
    }

    private void OnLayoutCompleted(UIRoot root)
    {
        if (_space.Current?.BoundingRect is not { Width: > 0, Height: > 0 } space) return;
        var natural = Player?.NaturalSize ?? default;
        var size = Fit(space.Width, space.Height, natural.Width, natural.Height);
        if (size == _size) return;
        _size = size;
        Invalidate();
    }
}
