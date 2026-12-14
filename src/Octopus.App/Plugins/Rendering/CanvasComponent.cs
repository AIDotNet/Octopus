using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using TKCode.Arc.DesignTokens;
using static Octopus.App.Plugins.Rendering.UiProps;

namespace Octopus.App.Plugins.Rendering;

/// <summary>
/// Interactive 2D vector canvas component (<c>ui.canvas</c>) supporting declarative <c>CanvasDrawOp</c>
/// primitives (circle, rect, line, path, linearGradientRect, radialGlow, text, arc) with pre-compiled
/// brushes/pens/geometries (zero per-frame allocations) and pointer click/hover callbacks.
/// </summary>
internal sealed class CanvasComponent : IUiComponent
{
    public Control Create(NodeState state, UiRenderer renderer) => new PluginCanvasControl(state, renderer);

    public void Update(Control control, NodeState state, UiRenderer renderer)
    {
        if (control is not PluginCanvasControl canvas) return;
        var relative = string.Equals(Str(state.Props, "coords"), "relative", StringComparison.OrdinalIgnoreCase);
        var hasClick = UiRenderer.Handler(state.Props, "onClick") is not null;
        var hasHover = UiRenderer.Handler(state.Props, "onHover") is not null;
        canvas.Apply(Arr(state.Props, "ops"), relative, hasClick, hasHover);
    }
}

/// <summary>Avalonia control backing <c>ui.canvas</c> with cached draw commands and throttled hover input.</summary>
public sealed class PluginCanvasControl : Control
{
    public const int MaxOps = 256;
    private const int MaxPathLength = 4096;
    private const double HoverThrottleMs = 50.0;

    private static readonly ConcurrentDictionary<(Color Color, double Opacity), IBrush> BrushCache = new();
    private static readonly ConcurrentDictionary<(Color Color, double Opacity, double Width), IPen> PenCache = new();
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly NodeState _state;
    private readonly UiRenderer _renderer;
    private IReadOnlyList<CompiledOp> _ops = [];
    private bool _relativeCoords;
    private bool _hasClick;
    private bool _hasHover;
    private long _lastHoverTimestamp;

    internal PluginCanvasControl(NodeState state, UiRenderer renderer)
    {
        _state = state;
        _renderer = renderer;
        ClipToBounds = true;
    }

    public int CompiledOpCount => _ops.Count;

    internal void Apply(JsonArray? rawOps, bool relativeCoords, bool hasClick, bool hasHover)
    {
        _relativeCoords = relativeCoords;
        _hasClick = hasClick;
        _hasHover = hasHover;
        IsHitTestVisible = hasClick || hasHover;
        if (hasClick && Str(_state.Props, "cursor") is null)
        {
            Cursor = HandCursor;
        }

        if (rawOps is null || rawOps.Count == 0)
        {
            _ops = [];
            InvalidateVisual();
            return;
        }

        List<CompiledOp> compiled = [with(capacity: Math.Min(rawOps.Count, MaxOps))];
        foreach (var item in rawOps)
        {
            if (compiled.Count >= MaxOps) break;
            if (item is JsonObject obj && CompileOp(obj) is { } op)
            {
                compiled.Add(op);
            }
        }
        _ops = compiled;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = !double.IsNaN(Width) ? Width : double.IsFinite(availableSize.Width) ? Math.Min(availableSize.Width, 240) : 160;
        var h = !double.IsNaN(Height) ? Height : double.IsFinite(availableSize.Height) ? Math.Min(availableSize.Height, 120) : 80;
        return new Size(Math.Max(0, w), Math.Max(0, h));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        // Ensure hit-testing covers the canvas bounds when interactive handlers are bound.
        if (_hasClick || _hasHover)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(0, 0, bounds.Width, bounds.Height));
        }

        var sx = _relativeCoords ? bounds.Width : 1.0;
        var sy = _relativeCoords ? bounds.Height : 1.0;
        var sr = _relativeCoords ? Math.Min(bounds.Width, bounds.Height) : 1.0;

        foreach (var op in _ops)
        {
            op.Draw(context, sx, sy, sr);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_hasClick) return;
        var point = e.GetCurrentPoint(this);
        var button = point.Properties.IsRightButtonPressed
            ? "right"
            : point.Properties.IsMiddleButtonPressed
                ? "middle"
                : "left";
        _renderer.Fire(_state, "onClick", BuildPointerPayload(point.Position, button));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_hasHover) return;
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastHoverTimestamp, now).TotalMilliseconds < HoverThrottleMs) return;
        _lastHoverTimestamp = now;
        _renderer.Fire(_state, "onHover", BuildPointerPayload(e.GetPosition(this), button: null));
    }

    private JsonObject BuildPointerPayload(Point pos, string? button)
    {
        var w = Math.Max(1.0, Bounds.Width);
        var h = Math.Max(1.0, Bounds.Height);
        var x = _relativeCoords ? Math.Clamp(pos.X / w, 0, 1) : pos.X;
        var y = _relativeCoords ? Math.Clamp(pos.Y / h, 0, 1) : pos.Y;
        var payload = new JsonObject
        {
            ["x"] = Math.Round(x, 4),
            ["y"] = Math.Round(y, 4),
            ["width"] = Math.Round(Bounds.Width, 2),
            ["height"] = Math.Round(Bounds.Height, 2),
        };
        if (button is not null) payload["button"] = button;
        return payload;
    }

    // ---------------------------------------------------------------- op compilation

    private static CompiledOp? CompileOp(JsonObject o)
    {
        var opacity = Math.Clamp(Num(o, "opacity") ?? 1.0, 0.0, 1.0);
        if (opacity <= 0.001) return null;

        return Str(o, "op") switch
        {
            "circle" => CompileCircle(o, opacity),
            "rect" => CompileRect(o, opacity),
            "line" => CompileLine(o, opacity),
            "path" => CompilePath(o, opacity),
            "linearGradientRect" => CompileLinearGradientRect(o, opacity),
            "radialGlow" => CompileRadialGlow(o, opacity),
            "text" => CompileText(o, opacity),
            "arc" => CompileArc(o, opacity),
            _ => null,
        };
    }

    private static CompiledOp? CompileCircle(JsonObject o, double opacity)
    {
        var fill = ResolveBrush(Str(o, "fill"), opacity);
        var stroke = ResolvePen(Str(o, "stroke"), opacity, Math.Clamp(Num(o, "strokeWidth") ?? 1.0, 0.2, 24.0));
        if (fill is null && stroke is null) return null;
        return new CircleOp(
            ClampCoord(Num(o, "x")),
            ClampCoord(Num(o, "y")),
            Math.Clamp(Num(o, "radius") ?? 4.0, 0.25, 2000.0),
            fill,
            stroke);
    }

    private static CompiledOp? CompileRect(JsonObject o, double opacity)
    {
        var fill = ResolveBrush(Str(o, "fill"), opacity);
        var stroke = ResolvePen(Str(o, "stroke"), opacity, Math.Clamp(Num(o, "strokeWidth") ?? 1.0, 0.2, 24.0));
        if (fill is null && stroke is null) return null;
        return new RectOp(
            ClampCoord(Num(o, "x")),
            ClampCoord(Num(o, "y")),
            Math.Clamp(Num(o, "width") ?? 0.0, 0.0, 4000.0),
            Math.Clamp(Num(o, "height") ?? 0.0, 0.0, 4000.0),
            Math.Clamp(Num(o, "radius") ?? 0.0, 0.0, 200.0),
            fill,
            stroke);
    }

    private static CompiledOp? CompileLine(JsonObject o, double opacity)
    {
        var pen = ResolvePen(Str(o, "color") ?? Str(o, "stroke"), opacity, Math.Clamp(Num(o, "strokeWidth") ?? 1.0, 0.2, 24.0));
        if (pen is null) return null;
        return new LineOp(
            ClampCoord(Num(o, "x1")),
            ClampCoord(Num(o, "y1")),
            ClampCoord(Num(o, "x2")),
            ClampCoord(Num(o, "y2")),
            pen);
    }

    private static CompiledOp? CompilePath(JsonObject o, double opacity)
    {
        var d = Str(o, "d");
        if (string.IsNullOrWhiteSpace(d) || d.Length > MaxPathLength) return null;
        var fill = ResolveBrush(Str(o, "fill"), opacity);
        var stroke = ResolvePen(Str(o, "stroke"), opacity, Math.Clamp(Num(o, "strokeWidth") ?? 1.0, 0.2, 24.0));
        if (fill is null && stroke is null) return null;
        try
        {
            var geometry = Geometry.Parse(d);
            return new PathOp(geometry, fill, stroke);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static CompiledOp? CompileLinearGradientRect(JsonObject o, double opacity)
    {
        if (Arr(o, "stops") is not { Count: >= 2 } rawStops) return null;
        var stops = new GradientStops();
        var count = 0;
        foreach (var item in rawStops)
        {
            if (count >= 8) break;
            if (item is JsonObject s && TryResolveColor(Str(s, "color"), out var color))
            {
                var adjusted = ApplyOpacity(color, opacity);
                var offset = Math.Clamp(Num(s, "offset") ?? (count == 0 ? 0.0 : 1.0), 0.0, 1.0);
                stops.Add(new GradientStop(adjusted, offset));
                count++;
            }
        }
        if (stops.Count < 2) return null;
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(Math.Clamp(Num(o, "x0") ?? 0.0, 0.0, 1.0), Math.Clamp(Num(o, "y0") ?? 0.0, 0.0, 1.0), RelativeUnit.Relative),
            EndPoint = new RelativePoint(Math.Clamp(Num(o, "x1") ?? 1.0, 0.0, 1.0), Math.Clamp(Num(o, "y1") ?? 1.0, 0.0, 1.0), RelativeUnit.Relative),
            GradientStops = stops,
        };
        return new RectOp(
            ClampCoord(Num(o, "x")),
            ClampCoord(Num(o, "y")),
            Math.Clamp(Num(o, "width") ?? 0.0, 0.0, 4000.0),
            Math.Clamp(Num(o, "height") ?? 0.0, 0.0, 4000.0),
            Math.Clamp(Num(o, "radius") ?? 0.0, 0.0, 200.0),
            brush,
            null);
    }

    private static CompiledOp? CompileRadialGlow(JsonObject o, double opacity)
    {
        if (!TryResolveColor(Str(o, "color"), out var color)) return null;
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(ApplyOpacity(color, opacity), 0.0),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0),
            },
        };
        return new CircleOp(
            ClampCoord(Num(o, "x")),
            ClampCoord(Num(o, "y")),
            Math.Clamp(Num(o, "radius") ?? 60.0, 1.0, 1200.0),
            brush,
            null);
    }

    private static CompiledOp? CompileText(JsonObject o, double opacity)
    {
        var text = Str(o, "text");
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > 256) text = text[..256];
        var brush = ResolveBrush(Str(o, "color") ?? "default", opacity) ?? Brushes.White;
        var fontSize = Math.Clamp(Num(o, "fontSize") ?? 12.0, 6.0, 96.0);
        var bold = Bool(o, "bold") ?? false;
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, bold ? FontWeight.SemiBold : FontWeight.Normal);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, brush);
        var align = Str(o, "align") switch
        {
            "center" => 0.5,
            "right" => 1.0,
            _ => 0.0,
        };
        return new TextOp(ClampCoord(Num(o, "x")), ClampCoord(Num(o, "y")), formatted, align);
    }

    private static CompiledOp? CompileArc(JsonObject o, double opacity)
    {
        var fill = ResolveBrush(Str(o, "fill"), opacity);
        var stroke = ResolvePen(Str(o, "stroke"), opacity, Math.Clamp(Num(o, "strokeWidth") ?? 2.0, 0.2, 24.0));
        if (fill is null && stroke is null) return null;
        var x = ClampCoord(Num(o, "x"));
        var y = ClampCoord(Num(o, "y"));
        var radius = Math.Clamp(Num(o, "radius") ?? 16.0, 0.5, 2000.0);
        var startDeg = Num(o, "startAngle") ?? 0.0;
        var sweepDeg = Math.Clamp(Num(o, "sweepAngle") ?? 90.0, -359.9, 359.9);
        if (Math.Abs(sweepDeg) < 0.01) return null;

        return new ArcOp(x, y, radius, startDeg, sweepDeg, fill, stroke);
    }

    private static double ClampCoord(double? v) => v is { } d ? Math.Clamp(d, -2000.0, 4000.0) : 0.0;

    private static IBrush? ResolveBrush(string? raw, double opacity)
    {
        if (!TryResolveColor(raw, out var color)) return null;
        var key = (color, Math.Round(opacity, 3));
        if (BrushCache.TryGetValue(key, out var cached)) return cached;
        var brush = new SolidColorBrush(ApplyOpacity(color, opacity));
        if (BrushCache.Count < 512) BrushCache.TryAdd(key, brush);
        return brush;
    }

    private static IPen? ResolvePen(string? raw, double opacity, double width)
    {
        if (!TryResolveColor(raw, out var color)) return null;
        var key = (color, Math.Round(opacity, 3), Math.Round(width, 2));
        if (PenCache.TryGetValue(key, out var cached)) return cached;
        var brush = ResolveBrush(raw, opacity)!;
        var pen = new Pen(brush, width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        if (PenCache.Count < 512) PenCache.TryAdd(key, pen);
        return pen;
    }

    private static Color ApplyOpacity(Color c, double opacity) =>
        opacity >= 0.999 ? c : Color.FromArgb((byte)Math.Clamp((int)Math.Round(c.A * opacity), 0, 255), c.R, c.G, c.B);

    private static bool TryResolveColor(string? raw, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (UiLayout.TryHexColor(raw, out color)) return true;
        if (UiLayout.ColorToken(raw) is { } token && Application.Current is { } app
            && app.TryGetResource(ArcDesignTokens.Key(token), app.ActualThemeVariant, out var res))
        {
            if (res is ISolidColorBrush b) { color = b.Color; return true; }
            if (res is Color c) { color = c; return true; }
        }
        return raw switch
        {
            "accent" => Assign(Color.FromRgb(0x3B, 0x82, 0xF6), out color),
            "success" => Assign(Color.FromRgb(0x22, 0xC5, 0x5E), out color),
            "warning" => Assign(Color.FromRgb(0xF5, 0x9E, 0x0B), out color),
            "danger" => Assign(Color.FromRgb(0xEF, 0x44, 0x44), out color),
            "muted" or "secondary" => Assign(Color.FromRgb(0x94, 0xA3, 0xB8), out color),
            "default" => Assign(Color.FromRgb(0xE2, 0xE8, 0xF0), out color),
            _ => false,
        };
    }

    private static bool Assign(Color c, out Color target) { target = c; return true; }

    // ---------------------------------------------------------------- compiled ops

    private abstract class CompiledOp
    {
        public abstract void Draw(DrawingContext ctx, double sx, double sy, double sr);
    }

    private sealed class CircleOp(double x, double y, double r, IBrush? fill, IPen? stroke) : CompiledOp
    {
        public override void Draw(DrawingContext ctx, double sx, double sy, double sr)
        {
            var radius = r * sr;
            ctx.DrawEllipse(fill, stroke, new Point(x * sx, y * sy), radius, radius);
        }
    }

    private sealed class RectOp(double x, double y, double w, double h, double radius, IBrush? fill, IPen? stroke) : CompiledOp
    {
        public override void Draw(DrawingContext ctx, double sx, double sy, double sr)
        {
            var rect = new Rect(x * sx, y * sy, w * sx, h * sy);
            var r = radius * sr;
            ctx.DrawRectangle(fill, stroke, rect, r, r);
        }
    }

    private sealed class LineOp(double x1, double y1, double x2, double y2, IPen pen) : CompiledOp
    {
        public override void Draw(DrawingContext ctx, double sx, double sy, double sr) =>
            ctx.DrawLine(pen, new Point(x1 * sx, y1 * sy), new Point(x2 * sx, y2 * sy));
    }

    private sealed class PathOp(Geometry geometry, IBrush? fill, IPen? stroke) : CompiledOp
    {
        public override void Draw(DrawingContext ctx, double sx, double sy, double sr)
        {
            if (Math.Abs(sx - 1.0) < 0.001 && Math.Abs(sy - 1.0) < 0.001)
            {
                ctx.DrawGeometry(fill, stroke, geometry);
                return;
            }
            using (ctx.PushTransform(Matrix.CreateScale(sx, sy)))
            {
                ctx.DrawGeometry(fill, stroke, geometry);
            }
        }
    }

    private sealed class TextOp(double x, double y, FormattedText text, double alignFactor) : CompiledOp
    {
        public override void Draw(DrawingContext ctx, double sx, double sy, double sr)
        {
            var dx = (x * sx) - (text.Width * alignFactor);
            ctx.DrawText(text, new Point(dx, y * sy));
        }
    }

    private sealed class ArcOp(double cx, double cy, double r, double startDeg, double sweepDeg, IBrush? fill, IPen? stroke) : CompiledOp
    {
        private StreamGeometry? _cached;
        private double _cachedSx = double.NaN;
        private double _cachedSy = double.NaN;
        private double _cachedSr = double.NaN;

        public override void Draw(DrawingContext ctx, double sx, double sy, double sr)
        {
            if (_cached is null || Math.Abs(_cachedSx - sx) > 0.01 || Math.Abs(_cachedSy - sy) > 0.01 || Math.Abs(_cachedSr - sr) > 0.01)
            {
                _cached = BuildGeometry(cx * sx, cy * sy, r * sr, startDeg, sweepDeg, fill is not null);
                _cachedSx = sx;
                _cachedSy = sy;
                _cachedSr = sr;
            }
            ctx.DrawGeometry(fill, stroke, _cached);
        }

        private static StreamGeometry BuildGeometry(double x, double y, double radius, double start, double sweep, bool isFilled)
        {
            var startRad = start * Math.PI / 180.0;
            var endRad = (start + sweep) * Math.PI / 180.0;
            var p1 = new Point(x + (radius * Math.Cos(startRad)), y + (radius * Math.Sin(startRad)));
            var p2 = new Point(x + (radius * Math.Cos(endRad)), y + (radius * Math.Sin(endRad)));
            var isLargeArc = Math.Abs(sweep) > 180.0;
            var dir = sweep >= 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise;

            var geom = new StreamGeometry();
            using var g = geom.Open();
            if (isFilled)
            {
                g.BeginFigure(new Point(x, y), isFilled: true);
                g.LineTo(p1);
                g.ArcTo(p2, new Size(radius, radius), 0, isLargeArc, dir);
                g.EndFigure(isClosed: true);
            }
            else
            {
                g.BeginFigure(p1, isFilled: false);
                g.ArcTo(p2, new Size(radius, radius), 0, isLargeArc, dir);
                g.EndFigure(isClosed: false);
            }
            return geom;
        }
    }
}
