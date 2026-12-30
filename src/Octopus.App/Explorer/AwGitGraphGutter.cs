using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.Git;

namespace Octopus.App.Explorer;

/// <summary>The branch line under the pointer, shared by all gutters of one graph. Gutters repaint on their own: no row is rebuilt.</summary>
internal sealed class AwGitGraphHighlight
{
    public event Action<int?, int?>? Changed;

    public int? Line { get; private set; }

    public void Set(int? line)
    {
        var previous = Line;
        if (previous != line)
        {
            Line = line;
            Changed?.Invoke(previous, line);
        }
    }
}

/// <summary>
/// The strip of lanes left of one row in the branch graph. With a <see cref="Row"/> alone it draws the commit's node and its
/// strokes; with <see cref="PassThrough"/> only the lines leading on, next to content that sits between two commits; with
/// <see cref="FadeOut"/> those lines run out, because history goes on beyond what is loaded.
/// </summary>
internal sealed class AwGitGraphGutter : Component
{
    /// <summary>Height of the line of branch names below a subject (<c>.octopus-git-graph-refs</c>).</summary>
    public const float RefLineHeight = 20f;

    /// <summary>Lanes beyond this share the last column in gray: the panel is narrow and the subject matters more.</summary>
    public const int MaxLanes = 7;

    private const float LanePitch = 12f;
    private const float EdgePadding = 11f;
    private const float StrokeWidth = 2f;
    private const float NodeRadius = 4f;
    private const float HeadRadius = 6f;
    private const float CornerRadius = 6f;
    private const float DimmedAlpha = 0.25f;

    // Eight hues in an order that keeps neighbors apart for color-blind readers, stepped separately for each appearance.
    private static readonly Color[] DarkPalette = Parse("#338ced", "#e76624", "#00a888", "#d28e05", "#e24d8b", "#0aac23", "#9887ef", "#eb6263");
    private static readonly Color[] LightPalette = Parse("#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac", "#008a17", "#6a4ce2", "#ec4647");

    private readonly Ref<Element> _surface = new();
    private readonly PathBuilder _path = new();
    private readonly Action<DrawingSurfacePaintContext> _paint;
    private int _version;

    public AwGitGraphGutter()
    {
        _paint = Paint;
    }

    public required GitGraphRow Row { get; set; }

    public required AwGitGraphHighlight Highlight { get; set; }

    /// <summary>Number of lanes of the whole graph, so that all rows line up.</summary>
    public int LaneCount { get; set; } = 1;

    public bool HasRefLine { get; set; }

    public bool PassThrough { get; set; }

    public bool FadeOut { get; set; }

    public static Color LineColor(int color, bool isDark) => (isDark ? DarkPalette : LightPalette)[color % GitGraphLayout.PaletteSize];

    protected override void OnMount() => Highlight.Changed += HandleHighlightChanged;

    protected override void OnUnmount() => Highlight.Changed -= HandleHighlightChanged;

    protected override bool PropsEqual(Component other) =>
        other is AwGitGraphGutter o
        && ReferenceEquals(Row, o.Row)
        && ReferenceEquals(Highlight, o.Highlight)
        && LaneCount == o.LaneCount
        && HasRefLine == o.HasRefLine
        && PassThrough == o.PassThrough
        && FadeOut == o.FadeOut;

    protected override void AdoptProps(Component other)
    {
        var o = (AwGitGraphGutter)other;
        if (!ReferenceEquals(Highlight, o.Highlight))
        {
            Highlight.Changed -= HandleHighlightChanged;
            o.Highlight.Changed += HandleHighlightChanged;
            Highlight = o.Highlight;
        }

        Row = o.Row;
        LaneCount = o.LaneCount;
        HasRefLine = o.HasRefLine;
        PassThrough = o.PassThrough;
        FadeOut = o.FadeOut;
        _version++;
    }

    protected override Node Build()
    {
        var width = (EdgePadding * 2) + ((Math.Clamp(LaneCount, 1, MaxLanes) - 1) * LanePitch);
        return new DrawingSurface(_paint)
        {
            Ref = _surface,
            PaintVersion = HashCode.Combine(_version, ArcThemeManager.Current.Appearance),
            // All gutter strokes and nodes stay within [0..width, 0..height]; keeping clipping enabled avoids
            // allocating unclipped overflow layers per row on D3D11/Intel GPUs when 40-400 rows are mounted (#550).
            ClipToBounds = true,
            Style = FormattableString.Invariant($"display: block; align-self: stretch; flex-shrink: 0; width: {width:0.#}px; pointer-events: none;"),
            Attributes = { ["data-slot"] = "git-graph-gutter" },
        };
    }

    private static Color[] Parse(params string[] colors) => [.. colors.Select(static c => Color.Parse(c))];

    private void HandleHighlightChanged(int? previousLine, int? currentLine)
    {
        // Only repaint gutters whose visual dimming/highlighting actually changes (#550).
        if ((previousLine is null) != (currentLine is null)
            || TouchesLine(previousLine)
            || TouchesLine(currentLine))
        {
            _surface.InvalidateIfRendered();
        }
    }

    private bool TouchesLine(int? line)
    {
        if (line is not { } target)
        {
            return false;
        }

        if (!PassThrough && !FadeOut && Row.Line == target)
        {
            return true;
        }

        if (!PassThrough && !FadeOut)
        {
            foreach (var link in Row.Above)
            {
                if (link.Line == target)
                {
                    return true;
                }
            }
        }

        foreach (var link in Row.Below)
        {
            if (link.Line == target)
            {
                return true;
            }
        }

        return false;
    }

    private void Paint(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 0f || box.Height <= 0f)
        {
            return;
        }

        // The line under the pointer goes last: at a crossing it must stay whole.
        if (Highlight.Line is null)
        {
            PaintLinks(ctx.DrawingContext, box, highlighted: null);
        }
        else
        {
            PaintLinks(ctx.DrawingContext, box, highlighted: false);
            PaintLinks(ctx.DrawingContext, box, highlighted: true);
        }

        if (!PassThrough && !FadeOut)
        {
            PaintNode(ctx.DrawingContext, box);
        }
    }

    private void PaintLinks(DrawingContext dc, Rect box, bool? highlighted)
    {
        var stroke = new Stroke(StrokeWidth);
        var middle = Middle(box);
        if (PassThrough || FadeOut)
        {
            // Several strokes can lead into one lane (a merge into a line that passes by); below the row they are one.
            var drawn = -1;
            foreach (var link in Row.Below.OrderBy(static l => l.To))
            {
                if (link.To == drawn || !Matches(link))
                {
                    continue;
                }

                drawn = link.To;
                var x = X(box, link.To);
                var color = ColorOf(link.Line, link.Color, link.To);
                if (PassThrough)
                {
                    dc.DrawLine(new Point(x, box.Y), new Point(x, box.Y + box.Height), color, stroke);
                    continue;
                }

                const int steps = 4;
                var step = box.Height / steps;
                for (var i = 0; i < steps; i++)
                {
                    var alpha = color.A * (1f - ((i + 0.5f) / steps));
                    dc.DrawLine(new Point(x, box.Y + (i * step)), new Point(x, box.Y + ((i + 1) * step)), color.WithAlpha(alpha), stroke);
                }
            }

            return;
        }

        foreach (var link in Row.Above)
        {
            if (!Matches(link))
            {
                continue;
            }

            var color = ColorOf(link.Line, link.Color, link.From);
            if (link.From == link.To)
            {
                var x = X(box, link.From);
                var end = link.To == Row.Lane ? middle - ClearRadius : box.Y + box.Height;
                dc.DrawLine(new Point(x, box.Y), new Point(x, end), color, stroke);
            }
            else
            {
                PaintBend(dc, X(box, link.From), box.Y, X(box, link.To), middle, color, stroke);
            }
        }

        foreach (var link in Row.Below)
        {
            // Lines passing by were drawn in one piece above.
            if (link.From != Row.Lane || !Matches(link))
            {
                continue;
            }

            var color = ColorOf(link.Line, link.Color, link.To);
            var bottom = box.Y + box.Height;
            if (link.From == link.To)
            {
                var x = X(box, link.From);
                dc.DrawLine(new Point(x, middle + ClearRadius), new Point(x, bottom), color, stroke);
            }
            else
            {
                PaintBend(dc, X(box, link.To), bottom, X(box, link.From), middle, color, stroke);
            }
        }

        bool Matches(GitGraphLink link) => highlighted is null || highlighted == (link.Line == Highlight.Line);
    }

    /// <summary>Straight along the lane, one rounded corner, then level into the node.</summary>
    private void PaintBend(DrawingContext dc, float laneX, float edgeY, float nodeX, float nodeY, Color color, Stroke stroke)
    {
        if (Math.Abs(laneX - nodeX) < 0.5f)
        {
            // Both lanes are folded into the last column.
            dc.DrawLine(new Point(laneX, edgeY), new Point(laneX, nodeY), color, stroke);
            return;
        }

        var side = MathF.Sign(nodeX - laneX);
        var toEdge = MathF.Sign(edgeY - nodeY);
        var radius = Math.Min(CornerRadius, Math.Abs(edgeY - nodeY));
        _path.Clear();
        _path.MoveTo(laneX, edgeY);
        _path.LineTo(laneX, nodeY + (toEdge * radius));
        _path.QuadTo(new Point(laneX, nodeY), new Point(laneX + (side * radius), nodeY));
        _path.LineTo(nodeX - (side * ClearRadius), nodeY);
        dc.StrokePath(_path.ToPath(), color, stroke);
    }

    private void PaintNode(DrawingContext dc, Rect box)
    {
        var center = new Point(X(box, Row.Lane), Middle(box));
        var color = ColorOf(Row.Line, Row.Color, Row.Lane);
        if (Row.IsHead)
        {
            Ring(HeadRadius - 0.75f, 1.5f);
            dc.FillCircle(center, 3f, color);
        }
        else if (Row.IsMerge)
        {
            Ring(NodeRadius - 1f, 2f);
        }
        else
        {
            dc.FillCircle(center, NodeRadius, color);
        }

        void Ring(float radius, float width)
        {
            _path.Clear();
            _path.AddCircle(center, radius);
            dc.StrokePath(_path.ToPath(), color, new Stroke(width));
        }
    }

    /// <summary>Strokes stop at the rim of a hollow node; there is no background to cover them with on translucent themes.</summary>
    private float ClearRadius => Row.IsHead ? HeadRadius - 0.75f : Row.IsMerge ? NodeRadius - 1f : 0f;

    private float Middle(Rect box) => box.Y + ((box.Height - (HasRefLine ? RefLineHeight : 0f)) / 2f);

    private static float X(Rect box, int lane) => box.X + EdgePadding + (Math.Min(lane, MaxLanes - 1) * LanePitch);

    private Color ColorOf(int line, int color, int lane)
    {
        var theme = ArcThemeManager.Peek();
        var result = lane >= MaxLanes - 1 && LaneCount > MaxLanes
            ? ArcThemeManager.PeekTokens().TextMuted
            : LineColor(color, theme.Appearance == ArcAppearance.Dark);
        return Highlight.Line is { } active && active != line ? result.WithAlpha(result.A * DimmedAlpha) : result;
    }
}
