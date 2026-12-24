using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Common;

/// <summary>
/// The scene behind the app's mark while a cloud computer starts: drifting light, threads of data running into the
/// mark, a wave of bars below it, and (if asked for) the outline of the chat that will open.
/// </summary>
public sealed partial class OctopusLaunchLoader() : PaintedView(TimeSpan.FromMilliseconds(33))
{
    private const double FrameSize = 76;
    private static readonly double[] SpectrumEnvelope = [0.42, 0.65, 0.85, 0.96, 1.0, 0.96, 0.85, 0.65, 0.42];
    private static readonly double[] FiberVerticalOffsets = [-22.0, 0.0, 22.0];
    private static readonly double[] FiberSpeeds = [0.44, 0.56, 0.38];
    private static readonly double[] FiberPhaseOffsets = [0.0, 0.37, 0.71];
    private static readonly Stroke FrameStroke = new(1.4f);
    private static readonly Stroke FiberStroke = new(1.35f, StrokeCap.Round);
    private static readonly Stroke PacketStroke = new(2.6f, StrokeCap.Round);
    private static readonly Stroke CardStroke = new(1f);

    /// <summary>Whether the outline of a chat is drawn below.</summary>
    public bool ShowChatSkeleton { get; set; } = true;

    /// <summary>Where the middle of the app's mark is, from the top.</summary>
    public double EmblemCenterY { get; set; } = 88;

    protected override void Paint(DrawingContext drawing, float width, float height)
    {
        var palette = IsDark ? Palette.Dark : Palette.Light;
        var tokens = ArcThemeManager.PeekTokens();
        var t = IsStill ? 0.85 : Elapsed;
        var cx = width / 2.0;
        var cy = EmblemCenterY;

        Cloud(drawing, cx - 18 + Math.Sin(t * 1.1) * 14, cy - 6 + Math.Cos(t * 0.85) * 9, 74, palette.Orange, 54);
        Cloud(drawing, cx + 20 + Math.Cos(t * 0.95) * 14, cy + 8 + Math.Sin(t * 1.15) * 9, 70, palette.Indigo, 46);

        var edgeInset = Math.Max(18.0, width * 0.06);
        const double logoHalf = 38.0;
        if (cx - logoHalf - edgeInset > 26)
        {
            Fibers(drawing, palette, edgeInset, cx - logoHalf, cy, t, fromRight: false);
            Fibers(drawing, palette, width - edgeInset, cx + logoHalf, cy, t, fromRight: true);
        }

        var frame = new Rect((float)(cx - FrameSize / 2), (float)(cy - FrameSize / 2), (float)FrameSize, (float)FrameSize);
        var shape = new RoundRect(frame, 24);
        drawing.FillRoundRect(shape, Alpha(tokens.Surface, 95));
        var shift = t * 0.55 % 1.0;
        var border = new LinearGradientBrush(
            new Point((float)(frame.X + (shift - 0.35) * FrameSize), frame.Y),
            new Point((float)(frame.X + (shift + 0.65) * FrameSize), (float)(frame.Y + FrameSize)),
            [
                new GradientStop(0, Alpha(palette.Orange, 130)),
                new GradientStop(0.5f, Alpha(palette.Highlight, 210)),
                new GradientStop(1, Alpha(palette.Indigo, 125)),
            ]);
        drawing.StrokeRoundRect(shape, new Paint(border), FrameStroke);

        Spectrum(drawing, palette, cx, cy + 56, t);
        if (ShowChatSkeleton) Chat(drawing, palette, tokens, width, height, cy + 156, t);
    }

    private static void Chat(DrawingContext drawing, Palette palette, ArcDesignTokens tokens, double width, double height, double top, double t)
    {
        if (top + 140 > height) return;
        const double padX = 18;
        var available = Math.Max(140, width - padX * 2);
        var sweep = t * 0.68 % 1.5;

        var bubble = Math.Min(164, available * 0.46);
        var bubbleX = width - padX - bubble;
        Card(bubbleX, top, bubble, 34, 16, 0, isAccent: true);
        Bar(bubbleX + 14, top + 12, bubble - 28, 10, 0.05);

        var firstY = top + 50;
        var first = Math.Min(available * 0.88, 326);
        Card(padX, firstY, first, 96, 16, 0.16, isAccent: false);
        Edge(padX + 12, firstY + 14, 18, palette.Orange, 95 + Shine(sweep, 0.16) * 110);
        Bar(padX + 22, firstY + 18, first * 0.38, 9, 0.20);
        Bar(padX + 14, firstY + 40, first - 28, 10, 0.26);
        Bar(padX + 14, firstY + 58, (first - 28) * 0.80, 10, 0.32);
        Bar(padX + 14, firstY + 76, (first - 28) * 0.52, 10, 0.38);

        var secondY = firstY + 108;
        if (secondY + 58 > height - 16) return;
        var second = Math.Min(available * 0.72, 264);
        Card(padX, secondY, second, 56, 14, 0.44, isAccent: false);
        Edge(padX + 12, secondY + 13, 14, palette.Indigo, 85 + Shine(sweep, 0.44) * 110);
        Bar(padX + 22, secondY + 15, second * 0.46, 9, 0.48);
        Bar(padX + 14, secondY + 33, second - 34, 9, 0.54);

        void Card(double x, double y, double w, double h, float radius, double offset, bool isAccent)
        {
            var wave = Shine(sweep, offset);
            var shape = new RoundRect(Box(x, y, w, h), radius);
            drawing.FillRoundRect(shape, isAccent ? Alpha(palette.Orange, 22 + wave * 16) : Alpha(tokens.Surface, 150 + wave * 38));
            drawing.StrokeRoundRect(shape, Alpha(tokens.Border, 85 + wave * 48), CardStroke);
        }

        void Bar(double x, double y, double w, double h, double offset)
        {
            if (w <= 4) return;
            var wave = Shine(sweep, offset);
            var color = ArcColor.Lerp(tokens.SurfaceMuted, palette.Highlight, wave * 0.65);
            drawing.FillRoundRect(new RoundRect(Box(x, y, w, h), 5), Alpha(color, 112 + wave * 100));
        }

        void Edge(double x, double y, double h, Color color, double alpha) =>
            drawing.FillRoundRect(new RoundRect(Box(x, y, 3, h), 1.5f), Alpha(color, alpha));
    }

    private static void Cloud(DrawingContext drawing, double x, double y, double radius, Color color, double peak)
    {
        // A flat ellipse: a round gradient in a squeezed space.
        drawing.Save();
        drawing.Transform(new System.Numerics.Matrix3x2(1, 0, 0, 0.82f, (float)x, (float)y));
        var glow = new RadialGradientBrush(default, (float)radius,
        [
            new GradientStop(0, Alpha(color, peak)),
            new GradientStop(0.55f, Alpha(color, peak / 3)),
            new GradientStop(1, Alpha(color, 0)),
        ]);
        drawing.FillCircle(default, (float)radius, new Paint(glow));
        drawing.Restore();
    }

    private static void Fibers(DrawingContext drawing, Palette palette, double startX, double endX, double centerY, double t, bool fromRight)
    {
        for (var i = 0; i < FiberVerticalOffsets.Length; i++)
        {
            var offset = FiberVerticalOffsets[i];
            var sway = Math.Sin(t * 1.9 + i * 1.15 + (fromRight ? 1.4 : 0)) * 5.5;
            var p0 = At(startX, centerY + offset * 1.15 + sway);
            var p1 = At(startX + (endX - startX) * 0.36, centerY + offset * 1.18 - sway * 0.7);
            var p2 = At(startX + (endX - startX) * 0.72, centerY + offset * 0.35 + sway * 0.5);
            var p3 = At(endX, centerY + offset * 0.42);
            var color = i switch { 0 => palette.Coral, 1 => palette.Orange, _ => palette.Indigo };

            var track = new LinearGradientBrush(p0, new Point(p3.X, p0.Y),
            [
                new GradientStop(0, Alpha(color, 10)),
                new GradientStop(0.65f, Alpha(color, 68)),
                new GradientStop(1, Alpha(color, 110)),
            ]);
            drawing.StrokePath(new PathBuilder().MoveTo(p0).CubicTo(p1, p2, p3).ToPath(), new Paint(track), FiberStroke);

            // A packet that runs inwards along the thread and fades at both ends.
            var u = (t * FiberSpeeds[i] + FiberPhaseOffsets[i] + (fromRight ? 0.5 : 0)) % 1;
            var eased = u * u * (3 - 2 * u);
            var alpha = Math.Sin(eased * Math.PI) * 235;
            if (alpha <= 6) continue;
            var head = OnCurve(p0, p1, p2, p3, eased);
            var tail = OnCurve(p0, p1, p2, p3, Math.Max(0, eased - 0.16));
            drawing.DrawLine(tail, head, Alpha(color, alpha * 0.55), PacketStroke);
            drawing.FillCircle(head, 5.2f, Alpha(color, alpha * 0.35));
            drawing.FillCircle(head, 2.5f, Alpha(color, alpha));
        }
    }

    private static void Spectrum(DrawingContext drawing, Palette palette, double centerX, double centerY, double t)
    {
        const double barWidth = 4;
        const double gap = 5.5;
        var count = SpectrumEnvelope.Length;
        var startX = centerX - (count * barWidth + (count - 1) * gap) / 2;
        for (var i = 0; i < count; i++)
        {
            var part = (double)i / (count - 1);
            var wave = 0.5 + 0.5 * Math.Sin(t * 4.2 - i * 0.62);
            var height = 5.5 + SpectrumEnvelope[i] * (4 + wave * 11.5);
            var color = part < 0.5
                ? ArcColor.Lerp(palette.Orange, palette.Coral, part * 2)
                : ArcColor.Lerp(palette.Coral, palette.Indigo, (part - 0.5) * 2);
            var bar = Box(startX + i * (barWidth + gap), centerY - height / 2, barWidth, height);
            drawing.FillRoundRect(new RoundRect(bar, 2), Alpha(color, 115 + wave * 135));
        }
    }

    private static double Shine(double sweep, double offset) => Math.Max(0, 1 - Math.Abs(sweep - offset - 0.35) * 2.4);

    private static Color Alpha(Color color, double alpha) => Oklch.WithAlpha(color, Math.Clamp(alpha, 0, 255) / 255);

    private static Point At(double x, double y) => new((float)x, (float)y);

    private static Rect Box(double x, double y, double width, double height) => new((float)x, (float)y, (float)width, (float)height);

    private static Point OnCurve(Point p0, Point p1, Point p2, Point p3, double u)
    {
        var v = 1 - u;
        var (a, b, c, d) = (v * v * v, 3 * v * v * u, 3 * v * u * u, u * u * u);
        return At(a * p0.X + b * p1.X + c * p2.X + d * p3.X, a * p0.Y + b * p1.Y + c * p2.Y + d * p3.Y);
    }

    private sealed record Palette(Color Orange, Color Coral, Color Indigo, Color Highlight)
    {
        public static readonly Palette Dark = new(
            Color.FromRgb(0xFB, 0x92, 0x3C), Color.FromRgb(0xF4, 0x72, 0xB6), Color.FromRgb(0x81, 0x8C, 0xF8), Color.FromRgb(0x66, 0x6D, 0x8A));

        public static readonly Palette Light = new(
            Color.FromRgb(0xEA, 0x58, 0x0C), Color.FromRgb(0xDB, 0x27, 0x77), Color.FromRgb(0x63, 0x66, 0xF1), Color.FromRgb(0xFF, 0xFF, 0xFF));
    }
}
