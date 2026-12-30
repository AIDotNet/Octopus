using System.Numerics;
using System.Runtime.InteropServices;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;

namespace Octopus.App.Fleet;

/// <summary>
/// The canvas stays still behind the device cards. Moving dots are separate elements in <see cref="AwFleetMotionView"/>
/// so their animation does not repaint the entire canvas.
/// </summary>
internal sealed class AwFleetSceneSurface : Component
{
    private const float DotStep = 24;

    private static readonly Color HazardDark = Color.FromRgba(0x14, 0x17, 0x1a, 0xff);
    private static readonly Color HazardYellow = Color.FromRgba(0xff, 0xb9, 0x0f, 0xff);

    private readonly Ref<Element> _surface = new();
    private readonly List<Point> _dots = [];
    private object?[] _canvasContent = [];
    private DisplayList? _canvas;
    private FleetCamera? _followed;
    private string _themeVersion = ThemeOf();
    private int _version;

    public FleetWorkbenchState? State { get; set; }

    public FleetCamera? Camera { get; set; }

    public FleetGlide? Glide { get; set; }

    /// <summary>Changes with the state.</summary>
    public int Revision { get; set; }

    public Action<Rect, float>? OnSized { get; set; }

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetSceneSurface)other;
        return ReferenceEquals(State, next.State) && ReferenceEquals(Camera, next.Camera) && Revision == next.Revision && _themeVersion == ThemeOf();
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetSceneSurface)other;
        (State, Camera, Glide, Revision, OnSized) = (next.State, next.Camera, next.Glide, next.Revision, next.OnSized);
        _themeVersion = ThemeOf();
        _version++;
        Follow(Camera);
    }

    protected override void OnMount()
    {
        Follow(Camera);
        Glide?.Moved += Repaint;
    }

    protected override void OnUnmount()
    {
        Follow(null);
        Glide?.Moved -= Repaint;
    }

    private void Follow(FleetCamera? camera)
    {
        _followed?.Moved -= Repaint;
        _followed = camera;
        _followed?.Moved += Repaint;
    }

    private void Repaint() => (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();

    private static bool IsDark => ArcThemeManager.Appearance == ArcAppearance.Dark;

    /// <summary>Everything outside the state that changes colors or texts.</summary>
    public static string ThemeOf()
    {
        var tokens = ArcThemeManager.PeekTokens();
        return $"{IsDark}|{ArcThemeManager.MotionLevel}|{tokens.Border}|{tokens.BorderStrong}|{tokens.Warning}|{tokens.Danger}|{tokens.Success}|{AppLangResources.CurrentLanguage}";
    }

    protected override Node Build() => new DrawingSurface(Paint)
    {
        Ref = _surface,
        PaintVersion = _version,
        OnContentBoxChanged = OnSized,
        Style = "position:absolute;left:0;top:0;width:100%;height:100%;pointer-events:none;",
    };

    public static Color ColorOf(FleetTaskState state, ArcDesignTokens tokens) => state switch
    {
        FleetTaskState.NeedsApproval => tokens.Warning,
        FleetTaskState.Failed => tokens.Danger,
        FleetTaskState.Running or FleetTaskState.Fetching => IsDark ? Color.FromRgba(0x55, 0xad, 0xff, 0xff) : Color.FromRgba(0x1f, 0x7d, 0xcf, 0xff),
        _ => tokens.Success,
    };

    private void Paint(DrawingSurfacePaintContext context)
    {
        if (State is not { } state || Camera is not { } camera)
        {
            return;
        }

        var (dc, box, viewport) = (context.DrawingContext, context.ContentBox, camera.Viewport);
        var tokens = ArcThemeManager.PeekTokens();
        dc.Save();
        dc.ClipRect(box);
        PaintDots(dc, box, viewport, tokens.Border);
        Look(dc, box, viewport);
        dc.DrawDisplayList(CanvasOf(state, tokens));
        dc.Restore();
    }

    private static void Look(DrawingContext dc, Rect box, FleetViewport viewport) =>
        dc.Transform(Matrix3x2.CreateScale((float)viewport.Zoom) * Matrix3x2.CreateTranslation(box.Left + (float)viewport.X, box.Top + (float)viewport.Y));

    private void PaintDots(DrawingContext dc, Rect box, FleetViewport viewport, Color color)
    {
        var step = DotStep * (float)viewport.Zoom;
        // Zoomed out, every second dot is enough.
        while (step < 16) step *= 2;
        float left = Mod((float)viewport.X, step), top = Mod((float)viewport.Y, step);
        _dots.Clear();
        for (var y = top; y < box.Height; y += step)
        {
            for (var x = left; x < box.Width; x += step)
            {
                _dots.Add(new Point(box.Left + x, box.Top + y));
            }
        }

        dc.FillCircles(CollectionsMarshal.AsSpan(_dots), .9f, color);

        static float Mod(float value, float by) => ((value % by) + by) % by;
    }

    // ---- Canvas ----

    private DisplayList CanvasOf(FleetWorkbenchState state, ArcDesignTokens tokens)
    {
        object?[] content =
        [
            state.Snapshot,
            string.Join(';', state.Lines()),
            state.Canvas,
            state.Drag is { DeviceKey: not null } ? state.Drag : null,
            state.ZoneDrag,
            state.Marquee,
            state.AnchorZoneId,
            Revision,
            _themeVersion,
            Glide?.Version,
        ];
        if (_canvas is null || !content.SequenceEqual(_canvasContent))
        {
            using var dc = new DrawingContext();
            PaintCanvas(dc, state, tokens, Glide);
            (_canvas, _canvasContent) = (dc.Finish(), content);
        }

        return _canvas;
    }

    // Straight strokes with round ends and circles are drawn by the graphics card alone. Paths are not: they are filled on the
    // processor, and one as wide as the view does not even stay cached. Hence the dashes made by hand.
    private static void PaintCanvas(DrawingContext dc, FleetWorkbenchState state, ArcDesignTokens tokens, FleetGlide? glide)
    {
        var overZoneId = state.Drag is { DeviceKey: not null } drag ? state.Canvas.ZoneIdAt(drag.At.X, drag.At.Y) : null;
        var blue = ColorOf(FleetTaskState.Running, tokens);

        foreach (var cz in state.Canvas.Zones)
        {
            var cfg = state.FindZone(cz.Id);
            var rect = state.ZoneRectOf(cz.Id);
            var isTarget = string.Equals(overZoneId, cz.Id, StringComparison.Ordinal);
            var isSelected = string.Equals(state.AnchorZoneId, cz.Id, StringComparison.Ordinal)
                || string.Equals(state.ZoneDrag?.ZoneId, cz.Id, StringComparison.Ordinal);
            var border = cfg?.Border ?? FleetZoneBorder.Solid;
            Color? accent = cfg?.Color is { Length: > 0 } hex ? FleetPainter.ToColor(FleetRgba.Parse(hex)) : null;

            PaintZone(rect, isTarget, isSelected, border == FleetZoneBorder.Dashed, accent, cz.IsCollapsed);

            if (border == FleetZoneBorder.Hazard)
            {
                dc.Save();
                var badgeY = cz.IsCollapsed ? (float)rect.Y + 15.5f : (float)rect.Y + 14;
                var badge = new Rect((float)rect.X + 14, badgeY, 26, 15);
                dc.ClipRoundRect(new RoundRect(badge, 3));
                dc.FillRect(badge, HazardDark);
                for (var x = badge.Left - 12; x < badge.Right; x += 13)
                {
                    dc.FillPath(Polygon([new(x, badge.Bottom), new(x + 12, badge.Top), new(x + 18.5f, badge.Top), new(x + 6.5f, badge.Bottom)]), HazardYellow);
                }

                dc.Restore();
            }
        }

        if (state.ZoneDrag is { Guides.Count: > 0 } zdrag)
        {
            var guideColor = blue.WithAlpha(.8f);
            foreach (var guide in zdrag.Guides)
            {
                var p1 = guide.IsVertical ? new Vector2((float)guide.Position, (float)guide.From) : new Vector2((float)guide.From, (float)guide.Position);
                var p2 = guide.IsVertical ? new Vector2((float)guide.Position, (float)guide.To) : new Vector2((float)guide.To, (float)guide.Position);
                PaintLine(dc, [p1, p2], guideColor, 1.25f);
            }
        }

        var lines = state.Lines();
        foreach (var (device, isBusy) in Idle(state, lines))
        {
            if (!isBusy) PaintLink(dc, FleetWire.Between(BoxOf(state, DeviceKeys.Local, glide), BoxOf(state, device.Key, glide)), device, tokens.BorderStrong);
        }

        foreach (var (wire, status) in Wires(state, lines, glide))
        {
            var color = ColorOf(status, tokens);
            PaintLine(dc, wire.Points, color, 1.75f);
            PaintMark(dc, wire, status, color);
        }

        if (state.Marquee is { } marquee)
        {
            var r = marquee.Rect;
            if (r.Width >= 2 || r.Height >= 2)
            {
                var mbox = new Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                var mshape = new RoundRect(mbox, 6);
                dc.FillRoundRect(mshape, blue.WithAlpha(.10f));
                dc.StrokeRoundRect(mshape, blue.WithAlpha(.85f), new Stroke(1.25f));
            }
        }

        void PaintZone(FleetRect zone, bool isTarget, bool isSelected, bool isDashed, Color? accent, bool isCollapsed)
        {
            var box = new Rect((float)zone.X, (float)zone.Y, (float)zone.Width, (float)zone.Height);
            var shape = new RoundRect(box, 8);
            if (isTarget)
            {
                dc.FillRoundRect(shape, blue.WithAlpha(.09f));
            }
            else if (accent is { } c)
            {
                dc.FillRoundRect(shape, c.WithAlpha(isSelected ? .10f : isCollapsed ? .08f : .045f));
            }
            else if (isCollapsed || isSelected)
            {
                dc.FillRoundRect(shape, tokens.BorderStrong.WithAlpha(isSelected ? .12f : .08f));
            }

            var strokeColor = isTarget ? blue
                : isSelected ? accent ?? blue
                : accent is { } ac ? ac.WithAlpha(.72f)
                : tokens.BorderStrong;
            if (isTarget || isSelected || !isDashed)
            {
                dc.StrokeRoundRect(shape, strokeColor, new Stroke(isTarget || isSelected ? 1.5f : 1));
                return;
            }

            var dashes = new List<Rect>();
            for (var x = box.Left + 6; x < box.Right - 9; x += 11)
            {
                dashes.Add(new Rect(x, box.Top - .5f, 6, 1));
                dashes.Add(new Rect(x, box.Bottom - .5f, 6, 1));
            }

            for (var y = box.Top + 6; y < box.Bottom - 9; y += 11)
            {
                dashes.Add(new Rect(box.Left - .5f, y, 1, 6));
                dashes.Add(new Rect(box.Right - .5f, y, 1, 6));
            }

            dc.FillRects(CollectionsMarshal.AsSpan(dashes), strokeColor);
        }
    }

    /// <summary>The lines with work on them.</summary>
    public static IEnumerable<(FleetWire Wire, FleetTaskState State)> Wires(FleetWorkbenchState state, IReadOnlyList<(string From, string To, FleetTaskState State)>? lines = null, FleetGlide? glide = null)
    {
        foreach (var (from, to, status) in lines ?? state.Lines())
        {
            if (state.Device(from) is not null && state.Device(to) is not null)
            {
                yield return (FleetWire.Between(BoxOf(state, from, glide), BoxOf(state, to, glide)), status);
            }
        }
    }

    private static FleetRect BoxOf(FleetWorkbenchState state, string key, FleetGlide? glide)
    {
        var box = state.BoxOf(key);
        if (glide?.Of(key) is { } away) box = box with { X = box.X + away.X, Y = box.Y + away.Y };
        // The line follows a card while it is dragged.
        return state.Drag is { DeviceKey: { } dragged } drag && dragged == key
            ? box with { X = drag.At.X - (box.Width / 2), Y = drag.At.Y }
            : box;
    }

    private static IEnumerable<(FleetDevice Device, bool IsBusy)> Idle(FleetWorkbenchState state, IReadOnlyList<(string From, string To, FleetTaskState State)> lines) =>
        state.Device(DeviceKeys.Local) is null
            ? []
            : state.Snapshot.Devices.Where(static d => !d.IsLocal)
                .Select(d => (d, lines.Any(l => (l.From, l.To) == (DeviceKeys.Local, d.Key) || (l.To, l.From) == (DeviceKeys.Local, d.Key))));

    private static void PaintLink(DrawingContext dc, FleetWire wire, FleetDevice device, Color color)
    {
        if (device.IsSsh)
        {
            var dots = new List<Point>();
            for (var at = 0f; at < wire.Length; at += 5) dots.Add(ToPoint(wire.At(at / wire.Length).Point));
            dc.FillCircles(CollectionsMarshal.AsSpan(dots), .8f, color);
        }
        else if (device.IsOnline)
        {
            PaintLine(dc, wire.Points, color, 1.25f);
        }
        else
        {
            for (var at = 0f; at + 4 < wire.Length; at += 10)
            {
                dc.DrawLine(ToPoint(wire.At(at / wire.Length).Point), ToPoint(wire.At((at + 4) / wire.Length).Point), color.WithAlpha(.55f), new Stroke(1.25f, StrokeCap.Round));
            }
        }
    }

    private static void PaintLine(DrawingContext dc, IReadOnlyList<Vector2> points, Color color, float width) =>
        dc.StrokePath(Polyline(points), color, new Stroke(width, StrokeCap.Round, StrokeJoin.Round));

    /// <summary>What the line says besides its color, so that it can be told apart without seeing colors. What moves is not painted here.</summary>
    private static void PaintMark(DrawingContext dc, FleetWire wire, FleetTaskState state, Color color)
    {
        switch (state)
        {
            case FleetTaskState.Running or FleetTaskState.Fetching:
                break;
            case FleetTaskState.NeedsApproval:
            case FleetTaskState.Failed:
                var (at, direction) = wire.At(state == FleetTaskState.Failed ? .72 : .3);
                var across = new Vector2(-direction.Y, direction.X);
                var stroke = new Stroke(3, StrokeCap.Round);
                if (state == FleetTaskState.NeedsApproval)
                {
                    foreach (var side in (ReadOnlySpan<float>)[-3.5f, 3.5f])
                    {
                        var middle = at + (direction * side);
                        dc.DrawLine(ToPoint(middle - (across * 8)), ToPoint(middle + (across * 8)), color, stroke);
                    }

                    break;
                }

                dc.DrawLine(new Point(at.X - 7, at.Y - 7), new Point(at.X + 7, at.Y + 7), color, stroke);
                dc.DrawLine(new Point(at.X + 7, at.Y - 7), new Point(at.X - 7, at.Y + 7), color, stroke);
                break;
            default:
                var (parcel, _) = wire.At(.22);
                dc.FillRoundRect(new RoundRect(new Rect(parcel.X - 6, parcel.Y - 6, 12, 12), 2.5f), color);
                break;
        }
    }

    private static Point ToPoint(Vector2 v) => new(v.X, v.Y);

    private static VectorPath Polyline(IReadOnlyList<Vector2> points)
    {
        var path = new PathBuilder().MoveTo(points[0].X, points[0].Y);
        for (var i = 1; i < points.Count; i++)
        {
            path.LineTo(points[i].X, points[i].Y);
        }

        return path.ToPath();
    }

    private static VectorPath Polygon(ReadOnlySpan<Point> points) => new PathBuilder().AddPolyline(points).Close().ToPath();
}
