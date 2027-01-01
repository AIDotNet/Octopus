using System.Numerics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>Only the running cells subscribe to the shared fleet clock. The logo and badge above the surface stay still.</summary>
internal sealed class AwFleetHiveTile : Component
{
    private static readonly VectorPath Crest = new PathBuilder().MoveTo(-25, 0).LineTo(-25, -10)
        .QuadTo(new(-25, -14.5f), new(-21, -17)).LineTo(-4, -27).QuadTo(new(-2, -28), new(0, -28)).ToPath();
    private static readonly VectorPath Hex = Lower(new PathBuilder().AddPath(Crest)
        .QuadTo(new(2, -28), new(4, -27)).LineTo(21, -17).QuadTo(new(25, -14.5f), new(25, -10)).LineTo(25, 0)).Close().ToPath();
    private static readonly VectorPath[] Waves = Enumerable.Range(0, 40).Select(Wave).ToArray();
    private static readonly Stroke Rim = new(4, StrokeCap.Round, StrokeJoin.Round);
    private static readonly Stroke Border = new(.8f);
    private static readonly Stroke Outline = new(1.5f, StrokeCap.Round, StrokeJoin.Round);
    private static readonly Stroke Accent = new(2.4f, StrokeCap.Round, StrokeJoin.Round);
    private static readonly Paint Honey = Gradient(Color.FromRgb(255, 237, 192), Color.FromRgb(255, 213, 121));
    private static readonly Paint DarkHoney = Gradient(Color.FromRgb(116, 82, 36), Color.FromRgb(180, 117, 30));
    private readonly Ref<Element> _surface = new();
    private IDisposable? _beat;
    private int _frame;
    private int _version;

    public FleetPulse? Pulse { get; set; }

    public FleetTaskState? Status { get; set; }

    public int Phase { get; set; }

    public bool Dark { get; set; }

    public bool Selected { get; set; }

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetHiveTile)other;
        return (Pulse, Status, Phase, Dark, Selected) == (next.Pulse, next.Status, next.Phase, next.Dark, next.Selected);
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetHiveTile)other;
        (Pulse, Status, Phase, Dark, Selected) = (next.Pulse, next.Status, next.Phase, next.Dark, next.Selected);
        _version++;
        Listen();
    }

    protected override void OnMount() => Listen();

    protected override void OnUnmount() => _beat?.Dispose();

    private void Listen()
    {
        _beat?.Dispose();
        _beat = null;
        if (Pulse is { } pulse && Status is FleetTaskState.Running or FleetTaskState.Fetching)
        {
            _beat = pulse.Subscribe(Beat);
            Beat(pulse.Seconds);
        }
    }

    private void Beat(double seconds)
    {
        _frame = ((int)(seconds * 8) + Phase) % Waves.Length;
        (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();
    }

    protected override Node Build() => new DrawingSurface(PaintTile)
    {
        Ref = _surface,
        PaintVersion = _version,
        Width = 58,
        Height = 68,
        Style = "position:absolute;left:0;top:-9px;width:58px;height:68px;pointer-events:none;",
    };

    private void PaintTile(DrawingSurfacePaintContext context)
    {
        var dc = context.DrawingContext;
        var box = context.ContentBox;
        dc.Save();
        dc.Transform(Matrix3x2.CreateTranslation(box.Left + 29, box.Top + 34));
        dc.StrokePath(Hex, Dark ? Color.FromRgba(162, 185, 230, 36) : Color.FromRgba(255, 255, 255, 148), Rim);
        var paper = Dark ? Color.FromRgba(48, 60, 82, 255) : Color.FromRgba(255, 255, 255, 255);
        var tint = Status switch
        {
            FleetTaskState.NeedsApproval => Dark ? Color.FromRgba(46, 76, 127, 255) : Color.FromRgba(217, 232, 255, 255),
            FleetTaskState.Failed => Dark ? Color.FromRgba(121, 59, 72, 255) : Color.FromRgba(255, 223, 219, 255),
            _ => paper,
        };
        if (tint == paper) dc.FillPath(Hex, paper);
        else dc.FillPath(Hex, Gradient(paper, tint));

        if (Status is FleetTaskState.Running or FleetTaskState.Fetching)
        {
            dc.FillPath(Waves[_frame], Dark ? DarkHoney : Honey);
            dc.StrokePath(Crest, Color.FromRgba(245, 167, 15, 255), Accent);
        }

        dc.StrokePath(Hex, Selected ? Color.FromRgb(95, 148, 235) : Color.FromRgba(80, 102, 154, 27), Selected ? Outline : Border);
        dc.Restore();
    }

    private static Paint Gradient(Color start, Color end) => new(new LinearGradientBrush(
        new Point(0, -7), new Point(0, 28), [new(0, start), new(1, end)], SpreadMode.Pad, null));

    // All wave frames share the rounded lower edge. No large clip mask or new path is needed on a tick.
    private static PathBuilder Lower(PathBuilder path) => path.LineTo(25, 10)
        .QuadTo(new(25, 14.5f), new(21, 17)).LineTo(4, 27).QuadTo(new(0, 29.5f), new(-4, 27)).LineTo(-21, 17)
        .QuadTo(new(-25, 14.5f), new(-25, 10)).LineTo(-25, 7);

    private static VectorPath Wave(int index)
    {
        var angle = MathF.Tau * index / 40;
        var offset = 2 * MathF.Sin(angle);
        var crest = 5 * MathF.Cos(angle);
        return Lower(new PathBuilder().MoveTo(-25, offset)
            .QuadTo(new(-12.5f, crest), new(0, -offset)).QuadTo(new(12.5f, -crest), new(25, offset))).Close().ToPath();
    }
}
