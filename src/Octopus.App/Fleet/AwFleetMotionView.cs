using System.Numerics;
using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

/// <summary>
/// What travels along the lines: dots where an agent works, a parcel while its result is fetched. Each is a small element that is
/// only moved. That neither rebuilds nor repaints anything else, and the page costs nothing while no work runs.
/// </summary>
internal sealed class AwFleetMotionView : Component
{
    private const double Seconds = 3.2;
    private const int DotsPerLine = 3;
    private const float ParcelWidth = 28;
    private const float ParcelHeight = 30;

    // The point of the parcel that follows the line.
    private const float ParcelFoot = 22;

    private readonly AwOverlayTicker _ticker;
    private readonly Ref<Element> _root = new();
    private readonly List<(Ref<Element> Element, FleetWire Wire, double Offset)> _travellers = [];
    private string _theme = AwFleetSceneSurface.ThemeOf();
    private double _seconds;

    public AwFleetMotionView() => _ticker = new AwOverlayTicker(Advance);

    public FleetWorkbenchState? State { get; set; }

    /// <summary>While machines glide the lines move with them, and the dots wait.</summary>
    public FleetGlide? Glide { get; set; }

    /// <summary>Changes with the state.</summary>
    public int Revision { get; set; }

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetMotionView)other;
        return ReferenceEquals(State, next.State) && Revision == next.Revision && _theme == AwFleetSceneSurface.ThemeOf();
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetMotionView)other;
        (State, Glide, Revision) = (next.State, next.Glide, next.Revision);
        _theme = AwFleetSceneSurface.ThemeOf();
    }

    protected override void OnMount()
    {
        Glide?.Moved += OnGlide;
        Follow();
    }

    protected override void OnUnmount()
    {
        Glide?.Moved -= OnGlide;
        _ticker.Stop();
    }

    private void OnGlide()
    {
        if (Glide!.IsRunning) _root.Current?.SetVisualOverride(new VisualProps { Opacity = 0 });
        else _root.Current?.ClearVisualOverride();
    }

    private void Follow()
    {
        if (IsMounted) _ticker.Sync(Root, _travellers.Count > 0 && FleetMotionPolicy.IsOn);
    }

    private void Advance(double elapsed)
    {
        _seconds += elapsed;
        foreach (var (element, wire, offset) in _travellers)
        {
            // The element itself stands where it starts; that is also what is seen without animations.
            var at = wire.At(((_seconds / Seconds) + offset) % 1).Point - wire.At(offset).Point;
            element.Current?.SetVisualOverride(new VisualProps { TranslateX = at.X, TranslateY = at.Y });
        }
    }

    protected override Node Build()
    {
        _travellers.Clear();
        var nodes = new NodeList();
        if (State is { } state)
        {
            var tokens = ArcThemeManager.PeekTokens();
            foreach (var (wire, status) in AwFleetSceneSurface.Wires(state))
            {
                var color = AwFleetSceneSurface.ColorOf(status, tokens);
                if (status == FleetTaskState.Running)
                {
                    for (var i = 0; i < DotsPerLine; i++) Add(wire, (i / (double)DotsPerLine) + .15, at => Shape(at - new Vector2(4), 8, 4, color));
                }
                else if (status == FleetTaskState.Fetching)
                {
                    Add(wire, 0, at => state.IsRoom ? Parcel(at - new Vector2(ParcelWidth / 2, ParcelFoot)) : Shape(at - new Vector2(6), 12, 2.5f, color));
                }
            }
        }

        Follow();
        return new Div { Ref = _root, Attributes = { ["data-slot"] = "fleet-motion", ["aria-hidden"] = "true" }, Style = "position:absolute;left:0;top:0;width:0;height:0;pointer-events:none;", Children = nodes };

        void Add(FleetWire wire, double offset, Func<Vector2, ElementNode> make)
        {
            var element = new Ref<Element>();
            var node = make(wire.At(offset).Point);
            node.Ref = element;
            node.Key = nodes.Count;
            _travellers.Add((element, wire, offset));
            nodes.Add(node);
        }
    }

    private static Div Shape(Vector2 corner, float size, float radius, Color color) => new()
    {
        Style = FormattableString.Invariant($"position:absolute;left:{corner.X:0.##}px;top:{corner.Y:0.##}px;width:{size}px;height:{size}px;border-radius:{radius}px;background-color:{AwThemeChoices.ToCssHex(color)};"),
    };

    private static DrawingSurface Parcel(Vector2 corner) => new(static context =>
    {
        var box = context.ContentBox;
        AwFleetSceneSurface.PaintParcel(context.DrawingContext, new Vector2(box.Left + (box.Width / 2), box.Top + ParcelFoot));
    })
    {
        Width = ParcelWidth,
        Height = ParcelHeight,
        Style = FormattableString.Invariant($"position:absolute;left:{corner.X:0.##}px;top:{corner.Y:0.##}px;width:{ParcelWidth}px;height:{ParcelHeight}px;"),
    };
}
