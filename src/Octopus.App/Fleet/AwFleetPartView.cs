using AwAUI;
using AwAUI.UI;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

/// <summary>
/// One moving part of a picture that otherwise stands still. A light or a line on a screen is a small patch without it, laid over the
/// picture while it is out; a floating part is a picture of its own that is moved. It draws only when that changes.
/// </summary>
internal sealed class AwFleetPartView : Component
{
    private readonly Ref<Element> _surface = new();
    private IDisposable? _beat;
    private bool _isShown = true;
    private float _lift;
    private int _version;

    public FleetPulse? Pulse { get; set; }

    public FleetMotion Motion { get; set; }

    public int Order { get; set; }

    /// <summary>Seconds this machine is ahead of the others, so that they do not all blink together.</summary>
    public double Ahead { get; set; }

    /// <summary>Whole units, because elements are placed on whole pixels.</summary>
    public Rect Box { get; set; }

    /// <summary>Units of the parent per pixel of the scene.</summary>
    public float LiftScale { get; set; } = 1;

    /// <summary>Changes with the picture.</summary>
    public string Version { get; set; } = "";

    public Action<DrawingSurfacePaintContext>? Paint { get; set; }

    private bool Floats => Motion.HasFlag(FleetMotion.Float);

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetPartView)other;
        return ReferenceEquals(Pulse, next.Pulse) && (Motion, Order, Ahead, Box, LiftScale, Version) == (next.Motion, next.Order, next.Ahead, next.Box, next.LiftScale, next.Version);
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetPartView)other;
        (Pulse, Motion, Order, Ahead) = (next.Pulse, next.Motion, next.Order, next.Ahead);
        (Box, LiftScale, Version, Paint) = (next.Box, next.LiftScale, next.Version, next.Paint);
        _version++;
        Listen();
    }

    protected override void OnMount() => Listen();

    protected override void OnUnmount()
    {
        _beat?.Dispose();
        _beat = null;
    }

    private void Listen()
    {
        _beat?.Dispose();
        _beat = Pulse?.Subscribe(Beat);
        if (Pulse is { } pulse) Beat(pulse.Seconds);
    }

    private void Beat(double seconds)
    {
        seconds += Ahead;
        if (Floats)
        {
            // Half units are the finest step anybody can see at this speed.
            var lift = MathF.Round(FleetTimeline.Lift(seconds) * LiftScale * 2) / 2;
            if (lift == _lift) return;
            _lift = lift;
            _surface.Current?.SetVisualOverride(new VisualProps { TranslateY = lift });
            return;
        }

        var isShown = FleetTimeline.IsShown(Motion, Order, seconds);
        if (isShown == _isShown) return;
        _isShown = isShown;
        (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();
    }

    protected override Node Build() => new DrawingSurface(context =>
    {
        if (Floats || !_isShown) Paint?.Invoke(context);
    })
    {
        Ref = _surface,
        Width = Box.Width,
        Height = Box.Height,
        PaintVersion = _version,
        Attributes = { ["data-slot"] = "fleet-part", ["data-part"] = $"{Motion}{Order}" },
        Style = FormattableString.Invariant($"position:absolute;left:{Box.Left}px;top:{Box.Top}px;width:{Box.Width}px;height:{Box.Height}px;pointer-events:none;"),
    };
}
