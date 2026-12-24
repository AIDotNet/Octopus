using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>Covers the change from one scene to another: it is there at once, waits for the picture of a room, and fades away.</summary>
internal sealed class AwFleetCurtain : Component
{
    private const double Seconds = .26;

    // A room that takes longer appears behind an open curtain, which is how it was without one.
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(500);

    private readonly Ref<Element> _cloth = new();
    private readonly FleetTween _tween = new();
    private IDisposable? _wait;

    /// <summary>The curtain falls when this changes.</summary>
    public string Scene { get; set; } = "";

    public bool IsRoom { get; set; }

    public FleetAmbience? Ambience { get; set; }

    protected override bool PropsEqual(Component other) => Scene == ((AwFleetCurtain)other).Scene;

    protected override void AdoptProps(Component other)
    {
        (Scene, IsRoom) = (((AwFleetCurtain)other).Scene, ((AwFleetCurtain)other).IsRoom);
        Fall();
    }

    protected override void OnMount()
    {
        Ambience?.Changed += Rise;
        Fall();
    }

    protected override void OnUnmount()
    {
        Ambience?.Changed -= Rise;
        _wait?.Dispose();
        _tween.Stop();
    }

    private void Fall()
    {
        _wait?.Dispose();
        _wait = null;
        _tween.Stop();
        if (!FleetMotionPolicy.IsOn || !IsRoom)
        {
            // The canvas is there at once; its cards only fade in.
            _tween.Start(Root, Seconds, Show);
            return;
        }

        Show(0);
        _wait = Root?.Clock?.Schedule(LongestWait, Rise);
    }

    private void Rise()
    {
        if (_wait is null) return;
        _wait.Dispose();
        _wait = null;
        _tween.Start(Root, Seconds, Show);
    }

    private void Show(double open) => _cloth.Current?.SetVisualOverride(new VisualProps { Opacity = 1 - (float)open });

    protected override Node Build() => new Div { Ref = _cloth, Class = "fl-curtain", Attributes = { ["data-slot"] = "fleet-curtain", ["aria-hidden"] = "true" } };
}
