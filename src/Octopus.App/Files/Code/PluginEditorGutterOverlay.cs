using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TKCode.Arc;

namespace Octopus.App.Files.Code;

public enum PluginGutterPosition : byte
{
    BeforeLineNumbers,
    AfterLineNumbers,
}

public enum PluginGutterShape : byte
{
    Bar,
    Pill,
    Triangle,
    Dot,
    Ring,
    Icon,
    Text,
    Arrow,
}

public enum PluginGutterPlacement : byte
{
    Line,
    AfterLine,
    BeforeLine,
}

public enum PluginUnderlineKind : byte
{
    None,
    Solid,
    Squiggly,
    Dotted,
    Dashed,
}

public sealed record CompiledGutterStyle(
    PluginGutterPosition Position,
    double Order,
    PluginGutterShape Shape,
    PluginGutterPlacement Placement,
    IBrush Brush,
    IPen? StrokePen,
    double Width,
    double Radius,
    string? Icon,
    bool Clickable,
    bool ReserveColumn = false);

public sealed record CompiledInlineTextStyle(
    bool IsBefore,
    IBrush ForegroundBrush,
    IBrush? BackgroundBrush,
    FontStyle FontStyle,
    FontWeight FontWeight,
    double Opacity,
    double MarginLeftEm,
    double CornerRadius);

public sealed record CompiledDecorationType(
    string PluginId,
    string TypeId,
    CompiledGutterStyle? Gutter,
    IBrush? LineBackgroundBrush,
    IBrush? RangeBackgroundBrush,
    IPen? RangeBorderPen,
    PluginUnderlineKind UnderlineKind,
    IPen? UnderlinePen,
    IBrush? OverviewRulerBrush,
    string OverviewLane,
    CompiledInlineTextStyle? InlineText);

public sealed record CompiledDecorationEntry(
    CompiledDecorationType Type,
    string? EntryId,
    int StartLine,
    int EndLine,
    int? StartColumn,
    int? EndColumn,
    string? HoverText,
    string? GutterText,
    string? InlineText,
    string? DataJson);

/// <summary>
/// Immutable, pre-sorted per-editor render snapshot built off the render loop so <see cref="PluginEditorGutterOverlay.Render"/>
/// performs zero brush allocations and O(log N + visibleLines) viewport-culled drawing.
/// </summary>
public sealed class PluginEditorRenderSnapshot
{
    public static readonly PluginEditorRenderSnapshot Empty = new([], [], [], [], [], []);

    public PluginEditorRenderSnapshot(
        CompiledDecorationEntry[] beforeGutter,
        CompiledDecorationEntry[] afterGutter,
        CompiledDecorationEntry[] lineBackgrounds,
        CompiledDecorationEntry[] rangeVisuals,
        CompiledDecorationEntry[] inlineTexts,
        CompiledDecorationEntry[] overviewMarks,
        bool hasReservedBefore = false,
        bool hasReservedAfter = false,
        bool hasReservedClickableBefore = false,
        bool hasReservedClickableAfter = false)
    {
        BeforeGutter = beforeGutter;
        AfterGutter = afterGutter;
        LineBackgrounds = lineBackgrounds;
        RangeVisuals = rangeVisuals;
        InlineTexts = inlineTexts;
        OverviewMarks = overviewMarks;

        BeforeMaxEnd = BuildPrefixMax(beforeGutter);
        AfterMaxEnd = BuildPrefixMax(afterGutter);
        LineBgMaxEnd = BuildPrefixMax(lineBackgrounds);
        RangeMaxEnd = BuildPrefixMax(rangeVisuals);
        InlineMaxEnd = BuildPrefixMax(inlineTexts);

        HasBeforeGutter = beforeGutter.Length > 0;
        HasAfterGutter = afterGutter.Length > 0;
        HasClickableBefore = beforeGutter.Any(e => e.Type.Gutter?.Clickable == true);
        HasClickableAfter = afterGutter.Any(e => e.Type.Gutter?.Clickable == true);
        HasReservedBefore = hasReservedBefore;
        HasReservedAfter = hasReservedAfter;
        HasReservedClickableBefore = hasReservedClickableBefore;
        HasReservedClickableAfter = hasReservedClickableAfter;
        IsEmpty = beforeGutter.Length == 0
            && afterGutter.Length == 0
            && lineBackgrounds.Length == 0
            && rangeVisuals.Length == 0
            && inlineTexts.Length == 0
            && overviewMarks.Length == 0;
    }

    public CompiledDecorationEntry[] BeforeGutter { get; }
    public CompiledDecorationEntry[] AfterGutter { get; }
    public CompiledDecorationEntry[] LineBackgrounds { get; }
    public CompiledDecorationEntry[] RangeVisuals { get; }
    public CompiledDecorationEntry[] InlineTexts { get; }
    public CompiledDecorationEntry[] OverviewMarks { get; }

    public int[] BeforeMaxEnd { get; }
    public int[] AfterMaxEnd { get; }
    public int[] LineBgMaxEnd { get; }
    public int[] RangeMaxEnd { get; }
    public int[] InlineMaxEnd { get; }

    public bool HasBeforeGutter { get; }
    public bool HasAfterGutter { get; }
    public bool HasClickableBefore { get; }
    public bool HasClickableAfter { get; }
    public bool HasReservedBefore { get; }
    public bool HasReservedAfter { get; }
    public bool HasReservedClickableBefore { get; }
    public bool HasReservedClickableAfter { get; }
    public bool IsEmpty { get; }

    private static int[] BuildPrefixMax(CompiledDecorationEntry[] entries)
    {
        if (entries.Length == 0) return [];
        var max = new int[entries.Length];
        var running = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].EndLine > running) running = entries[i].EndLine;
            max[i] = running;
        }
        return max;
    }
}

/// <summary>
/// High-performance, non-hit-testable overlay aligned with <see cref="CodeEditor"/> that renders plugin-contributed
/// gutter markers (continuous rounded bars, line-boundary deletion pills/triangles, dots, rings, labels), whole-line
/// backgrounds, range highlights/underlines, inline annotations, and overview-ruler ticks.
/// </summary>
public sealed class PluginEditorGutterOverlay : Control
{
    private const double SquiggleStep = 3.0;
    private const double SquiggleAmp = 1.4;
    private const double SquiggleTileWidth = 1200.0;

    private static StreamGeometry? s_unitTriangle;
    private static StreamGeometry? s_unitDiamond;
    private static StreamGeometry? s_unitArrow;
    private static StreamGeometry? s_squiggleTile;

    private CodeEditor? _editor;
    private PluginEditorRenderSnapshot _snapshot = PluginEditorRenderSnapshot.Empty;
    private double _scrollTop;

    public PluginEditorGutterOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public PluginEditorRenderSnapshot Snapshot => _snapshot;

    public void Attach(CodeEditor editor)
    {
        _editor = editor;
        InvalidateVisual();
    }

    public void UpdateSnapshot(PluginEditorRenderSnapshot snapshot)
    {
        _snapshot = snapshot;
        InvalidateVisual();
    }

    public void UpdateScrollTop(double scrollTop)
    {
        _scrollTop = scrollTop;
        if (!_snapshot.IsEmpty) InvalidateVisual();
    }

    /// <summary>Finds the topmost plugin gutter entry matching the clicked/hovered gutter column and 1-based model line.</summary>
    public bool TryFindGutterEntry(bool isBeforeColumn, int modelLine, out CompiledDecorationEntry entry, bool clickableOnly = false)
    {
        var list = isBeforeColumn ? _snapshot.BeforeGutter : _snapshot.AfterGutter;
        var prefixMax = isBeforeColumn ? _snapshot.BeforeMaxEnd : _snapshot.AfterMaxEnd;
        entry = null!;
        if (list.Length == 0 || modelLine < 1) return false;

        // First check exact range matches (inclusive of deletion markers anchored to modelLine or line below).
        var startIdx = LowerBoundByMaxEnd(prefixMax, Math.Max(1, modelLine - 1));
        CompiledDecorationEntry? best = null;
        for (var i = startIdx; i < list.Length; i++)
        {
            var candidate = list[i];
            if (candidate.StartLine > modelLine + 1) break;
            if (clickableOnly && candidate.Type.Gutter?.Clickable != true) continue;
            var placement = candidate.Type.Gutter?.Placement ?? PluginGutterPlacement.Line;
            var hit = placement switch
            {
                PluginGutterPlacement.AfterLine => candidate.StartLine == modelLine || candidate.StartLine + 1 == modelLine,
                PluginGutterPlacement.BeforeLine => candidate.StartLine == modelLine,
                _ => modelLine >= candidate.StartLine && modelLine <= candidate.EndLine,
            };
            if (hit)
            {
                best = candidate;
            }
        }
        if (best is null) return false;
        entry = best;
        return true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var snapshot = _snapshot;
        if (snapshot.IsEmpty || _editor is null) return;

        var view = CodeEditorInterop.GetEditorView(_editor);
        if (view is null || view.Bounds.Width <= 0 || view.Bounds.Height <= 0) return;

        var origin = view.TranslatePoint(default, this) ?? default;
        var viewWidth = view.Bounds.Width;
        var viewHeight = view.Bounds.Height;
        var lineCount = CodeEditorInterop.GetModelLineCount(_editor);
        if (lineCount <= 0) return;

        var (firstVisible, lastVisible) = EstimateVisibleLines(_editor, lineCount, viewHeight);
        var gutterWidth = CodeEditorInterop.GetGutterWidth(_editor);
        var leadingPadding = CodeEditorInterop.GetGutterLeadingPadding(_editor);

        // 1. Whole-line backgrounds (viewport-culled).
        if (snapshot.LineBackgrounds.Length > 0)
        {
            RenderLineBackgrounds(context, snapshot, firstVisible, lastVisible, origin, viewWidth, viewHeight, lineCount);
        }

        // 2. Range highlights, borders, and underlines (viewport-culled).
        if (snapshot.RangeVisuals.Length > 0)
        {
            RenderRangeVisuals(context, snapshot, firstVisible, lastVisible, origin, viewHeight, lineCount);
        }

        // 3. Inline annotations (e.g. end-of-line git blame / hints; viewport-culled).
        if (snapshot.InlineTexts.Length > 0)
        {
            RenderInlineTexts(context, snapshot, firstVisible, lastVisible, origin, viewHeight, lineCount);
        }

        // 4. Before-line-numbers gutter column.
        if (snapshot.BeforeGutter.Length > 0)
        {
            var colX = origin.X + leadingPadding;
            RenderGutterEntries(context, snapshot.BeforeGutter, snapshot.BeforeMaxEnd, firstVisible, lastVisible, origin, viewHeight, lineCount, colX, CodeEditorInterop.PluginBeforeGutterColumnWidth, flushRightEdge: false);
        }

        // 5. After-line-numbers gutter column (flush at right edge of gutter, matching Rider/VS Code diff bars).
        if (snapshot.AfterGutter.Length > 0)
        {
            var colWidth = CodeEditorInterop.PluginAfterGutterColumnWidth;
            var colX = origin.X + Math.Max(0, gutterWidth - colWidth);
            RenderGutterEntries(context, snapshot.AfterGutter, snapshot.AfterMaxEnd, firstVisible, lastVisible, origin, viewHeight, lineCount, colX, colWidth, flushRightEdge: true);
        }

        // 6. Overview ruler marks along the right scrollbar lane.
        if (snapshot.OverviewMarks.Length > 0)
        {
            RenderOverviewMarks(context, snapshot.OverviewMarks, origin, viewWidth, viewHeight, lineCount);
        }
    }

    private (int First, int Last) EstimateVisibleLines(CodeEditor editor, int lineCount, double viewHeight)
    {
        if (lineCount <= 64)
        {
            return (1, lineCount);
        }

        var scrollTop = _scrollTop;

        // Binary search monotonic GetTopForLineNumber to bound visible model lines in O(log lineCount).
        var lo = 1;
        var hi = lineCount;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (CodeEditorInterop.GetTopForLineNumber(editor, mid) < scrollTop - 40)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        var first = Math.Max(1, lo - 2);

        lo = first;
        hi = lineCount;
        var bottomLimit = scrollTop + viewHeight + 40;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) / 2);
            if (CodeEditorInterop.GetTopForLineNumber(editor, mid) <= bottomLimit)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        var last = Math.Min(lineCount, lo + 2);
        return (first, last);
    }

    private void RenderLineBackgrounds(
        DrawingContext context,
        PluginEditorRenderSnapshot snapshot,
        int firstVisible,
        int lastVisible,
        Point origin,
        double viewWidth,
        double viewHeight,
        int lineCount)
    {
        var entries = snapshot.LineBackgrounds;
        var startIdx = LowerBoundByMaxEnd(snapshot.LineBgMaxEnd, firstVisible);
        for (var i = startIdx; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.StartLine > lastVisible) break;
            if (entry.EndLine < firstVisible || entry.Type.LineBackgroundBrush is not { } brush) continue;

            if (TryComputeSpanY(entry.StartLine, entry.EndLine, firstVisible, lastVisible, lineCount, origin.Y, viewHeight, out var top, out var bottom))
            {
                context.FillRectangle(brush, new Rect(origin.X, top, viewWidth, Math.Max(1, bottom - top)));
            }
        }
    }

    private void RenderRangeVisuals(
        DrawingContext context,
        PluginEditorRenderSnapshot snapshot,
        int firstVisible,
        int lastVisible,
        Point origin,
        double viewHeight,
        int lineCount)
    {
        var entries = snapshot.RangeVisuals;
        var startIdx = LowerBoundByMaxEnd(snapshot.RangeMaxEnd, firstVisible);
        for (var i = startIdx; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.StartLine > lastVisible) break;
            if (entry.EndLine < firstVisible) continue;

            var fromLine = Math.Max(1, Math.Max(entry.StartLine, firstVisible));
            var toLine = Math.Min(lineCount, Math.Min(entry.EndLine, lastVisible));
            for (var line = fromLine; line <= toLine; line++)
            {
                var startCol = line == entry.StartLine && entry.StartColumn is >= 1 ? entry.StartColumn.Value : 1;
                int endCol;
                if (line == entry.EndLine && entry.EndColumn is >= 1)
                {
                    endCol = entry.EndColumn.Value;
                }
                else
                {
                    var lineLen = CodeEditorInterop.GetModelLineLength(_editor!, line);
                    endCol = Math.Max(startCol + 1, lineLen + 1);
                }
                if (endCol <= startCol) endCol = startCol + 1;

                if (CodeEditorInterop.GetScrolledLinePosition(_editor!, line, startCol) is not { } startPos) continue;
                var endPos = CodeEditorInterop.GetScrolledLinePosition(_editor!, line, endCol);
                var left = origin.X + startPos.Left;
                var right = endPos is { } ep && ep.Left > startPos.Left ? origin.X + ep.Left : left + Math.Max(6, (endCol - startCol) * 7.5);
                var top = origin.Y + startPos.Top;
                var height = startPos.Height;
                if (height <= 0 || top + height < origin.Y || top > origin.Y + viewHeight) continue;

                var rect = new Rect(left, top, Math.Max(2, right - left), height);
                if (entry.Type.RangeBackgroundBrush is { } bg)
                {
                    context.FillRectangle(bg, rect, 2);
                }
                if (entry.Type.RangeBorderPen is { } borderPen)
                {
                    context.DrawRectangle(null, borderPen, rect, 2, 2);
                }
                if (entry.Type.UnderlineKind != PluginUnderlineKind.None && entry.Type.UnderlinePen is { } uPen)
                {
                    var y = top + height - 1.5;
                    if (entry.Type.UnderlineKind == PluginUnderlineKind.Squiggly)
                    {
                        DrawSquiggle(context, uPen, rect.X, rect.Right, y);
                    }
                    else
                    {
                        context.DrawLine(uPen, new Point(rect.X, y), new Point(rect.Right, y));
                    }
                }
            }
        }
    }

    private void RenderInlineTexts(
        DrawingContext context,
        PluginEditorRenderSnapshot snapshot,
        int firstVisible,
        int lastVisible,
        Point origin,
        double viewHeight,
        int lineCount)
    {
        var entries = snapshot.InlineTexts;
        var startIdx = LowerBoundByMaxEnd(snapshot.InlineMaxEnd, firstVisible);
        var fontSize = Math.Max(10, _editor!.FontSize * 0.92);
        var fontFamily = _editor.FontFamily ?? FontFamily.Default;

        for (var i = startIdx; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.StartLine > lastVisible) break;
            if (entry.EndLine < firstVisible || string.IsNullOrEmpty(entry.InlineText) || entry.Type.InlineText is not { } style) continue;

            var line = Math.Clamp(entry.StartLine, 1, lineCount);
            var col = style.IsBefore
                ? Math.Max(1, entry.StartColumn ?? 1)
                : Math.Max(1, entry.EndColumn ?? (CodeEditorInterop.GetModelLineLength(_editor, line) + 1));

            if (CodeEditorInterop.GetScrolledLinePosition(_editor, line, col) is not { } pos) continue;
            var top = origin.Y + pos.Top;
            if (pos.Height <= 0 || top + pos.Height < origin.Y || top > origin.Y + viewHeight) continue;

            var typeface = new Typeface(fontFamily, style.FontStyle, style.FontWeight);
            var formatted = new FormattedText(entry.InlineText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, fontSize, style.ForegroundBrush);
            var x = origin.X + pos.Left + (style.MarginLeftEm * fontSize);
            var textY = top + Math.Max(0, (pos.Height - formatted.Height) / 2.0);

            using (style.Opacity < 0.999 ? context.PushOpacity(style.Opacity) : default)
            {
                if (style.BackgroundBrush is { } bg)
                {
                    var pillRect = new Rect(x - 4, textY - 1, formatted.Width + 8, formatted.Height + 2);
                    context.FillRectangle(bg, pillRect, (float)style.CornerRadius);
                }
                context.DrawText(formatted, new Point(x, textY));
            }
        }
    }

    private void RenderGutterEntries(
        DrawingContext context,
        CompiledDecorationEntry[] entries,
        int[] prefixMaxEnd,
        int firstVisible,
        int lastVisible,
        Point origin,
        double viewHeight,
        int lineCount,
        double colX,
        double colWidth,
        bool flushRightEdge)
    {
        var startIdx = LowerBoundByMaxEnd(prefixMaxEnd, Math.Max(1, firstVisible - 1));
        for (var i = startIdx; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.StartLine > lastVisible + 1) break;
            if (entry.EndLine < firstVisible - 1 || entry.Type.Gutter is not { } g) continue;

            var clampedStart = Math.Clamp(entry.StartLine, 1, lineCount);
            var clampedEnd = Math.Clamp(Math.Max(entry.StartLine, entry.EndLine), 1, lineCount);

            if (g.Shape == PluginGutterShape.Bar)
            {
                if (!TryComputeSpanY(clampedStart, clampedEnd, firstVisible, lastVisible, lineCount, origin.Y, viewHeight, out var top, out var bottom))
                {
                    continue;
                }
                var barWidth = Math.Clamp(g.Width, 1.5, colWidth);
                var x = flushRightEdge ? colX + colWidth - barWidth - 1.5 : colX + ((colWidth - barWidth) / 2.0);
                var rect = new Rect(x, top + 0.5, barWidth, Math.Max(2, bottom - top - 1.0));
                context.FillRectangle(g.Brush, rect, (float)g.Radius);
                continue;
            }

            // Point/boundary shapes anchor to clampedStart.
            if (CodeEditorInterop.GetScrolledLinePosition(_editor!, clampedStart) is not { } pos) continue;
            var lineTop = origin.Y + pos.Top;
            var lineHeight = pos.Height;
            if (lineHeight <= 0 || lineTop + lineHeight < origin.Y - 8 || lineTop > origin.Y + viewHeight + 8) continue;

            var anchorY = g.Placement switch
            {
                PluginGutterPlacement.AfterLine => lineTop + lineHeight,
                PluginGutterPlacement.BeforeLine => lineTop,
                _ => lineTop + (lineHeight / 2.0),
            };
            var centerX = flushRightEdge ? colX + colWidth - 3.0 : colX + (colWidth / 2.0);

            switch (g.Shape)
            {
                case PluginGutterShape.Pill:
                {
                    var w = Math.Clamp(g.Width, 2, colWidth);
                    var h = Math.Min(Math.Max(6, lineHeight * 0.38), 9);
                    var x = flushRightEdge ? colX + colWidth - w - 1.5 : centerX - (w / 2.0);
                    var y = g.Placement switch
                    {
                        PluginGutterPlacement.AfterLine => anchorY - (h * 0.72),
                        PluginGutterPlacement.BeforeLine => anchorY + 1.0,
                        _ => anchorY - (h / 2.0),
                    };
                    context.FillRectangle(g.Brush, new Rect(x, y, w, h), (float)g.Radius);
                    break;
                }
                case PluginGutterShape.Triangle:
                {
                    var size = Math.Clamp(g.Width, 4, 8);
                    var x = flushRightEdge ? colX + colWidth - size - 0.5 : centerX - (size / 2.0);
                    using (context.PushTransform(Matrix.CreateScale(size, size) * Matrix.CreateTranslation(x, anchorY)))
                    {
                        context.DrawGeometry(g.Brush, null, GetUnitTriangle());
                    }
                    break;
                }
                case PluginGutterShape.Dot:
                {
                    var r = Math.Clamp(g.Width / 2.0, 2, 5.5);
                    context.DrawEllipse(g.Brush, null, new Point(centerX, anchorY), r, r);
                    break;
                }
                case PluginGutterShape.Ring:
                {
                    var r = Math.Clamp(g.Width / 2.0, 2, 5.5);
                    context.DrawEllipse(null, g.StrokePen, new Point(centerX, anchorY), r, r);
                    break;
                }
                case PluginGutterShape.Text when !string.IsNullOrEmpty(entry.GutterText):
                {
                    var ft = new FormattedText(entry.GutterText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, g.Brush);
                    context.DrawText(ft, new Point(colX + Math.Max(0, (colWidth - ft.Width) / 2.0), anchorY - (ft.Height / 2.0)));
                    break;
                }
                case PluginGutterShape.Icon:
                {
                    // Lightweight fallback diamond glyph for icon markers in narrow gutter columns.
                    var r = Math.Clamp(g.Width / 3.0, 2.5, 4.5);
                    using (context.PushTransform(Matrix.CreateScale(r, r) * Matrix.CreateTranslation(centerX, anchorY)))
                    {
                        context.DrawGeometry(g.Brush, null, GetUnitDiamond());
                    }
                    break;
                }
                case PluginGutterShape.Arrow:
                {
                    var scale = Math.Clamp(g.Width / 10.0, 0.7, 1.3);
                    using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(centerX, anchorY)))
                    {
                        context.DrawGeometry(g.Brush, g.StrokePen, GetUnitArrow());
                    }
                    break;
                }
            }
        }
    }

    private void RenderOverviewMarks(
        DrawingContext context,
        CompiledDecorationEntry[] marks,
        Point origin,
        double viewWidth,
        double viewHeight,
        int lineCount)
    {
        var overviewWidth = Math.Max(6, CodeEditorInterop.GetOverviewRulerWidth(_editor!));
        var laneX = origin.X + viewWidth - overviewWidth;
        var invLines = 1.0 / Math.Max(1, lineCount);

        // Coalesce densely packed marks that project to the same pixel row so large diffs stay fast.
        var lastPixelY = int.MinValue;
        IBrush? lastBrush = null;
        for (var i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            if (mark.Type.OverviewRulerBrush is not { } brush) continue;

            var yStart = origin.Y + ((Math.Clamp(mark.StartLine, 1, lineCount) - 1) * invLines * viewHeight);
            var yEnd = origin.Y + (Math.Clamp(Math.Max(mark.StartLine, mark.EndLine), 1, lineCount) * invLines * viewHeight);
            var pixelY = (int)Math.Floor(yStart);
            var height = Math.Max(2.0, yEnd - yStart);
            if (pixelY == lastPixelY && ReferenceEquals(brush, lastBrush) && height <= 2.5) continue;

            lastPixelY = pixelY;
            lastBrush = brush;

            var (x, w) = mark.Type.OverviewLane switch
            {
                "left" => (laneX + 1, Math.Max(2.5, overviewWidth * 0.35)),
                "center" => (laneX + (overviewWidth * 0.32), Math.Max(2.5, overviewWidth * 0.36)),
                "right" => (laneX + (overviewWidth * 0.62), Math.Max(2.5, overviewWidth * 0.35)),
                _ => (laneX + 1, Math.Max(3, overviewWidth - 2)),
            };
            context.FillRectangle(brush, new Rect(x, yStart, w, height));
        }
    }

    private bool TryComputeSpanY(
        int startLine,
        int endLine,
        int firstVisible,
        int lastVisible,
        int lineCount,
        double originY,
        double viewHeight,
        out double top,
        out double bottom)
    {
        var clampedStart = Math.Clamp(startLine, 1, lineCount);
        var clampedEnd = Math.Clamp(Math.Max(startLine, endLine), 1, lineCount);

        var startPos = CodeEditorInterop.GetScrolledLinePosition(_editor!, clampedStart);
        var endPos = clampedEnd == clampedStart ? startPos : CodeEditorInterop.GetScrolledLinePosition(_editor!, clampedEnd);

        if (startPos is null && endPos is null)
        {
            // A tall hunk can span completely across the viewport (start < firstVisible && end > lastVisible).
            if (clampedStart < firstVisible && clampedEnd > lastVisible)
            {
                top = originY;
                bottom = originY + viewHeight;
                return true;
            }
            top = bottom = 0;
            return false;
        }

        top = startPos is { } sp ? originY + sp.Top : originY;
        bottom = endPos is { } ep ? originY + ep.Top + ep.Height : originY + viewHeight;

        top = Math.Max(originY, top);
        bottom = Math.Min(originY + viewHeight, bottom);
        return bottom > top;
    }

    private static StreamGeometry GetUnitTriangle()
    {
        if (s_unitTriangle is not null) return s_unitTriangle;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(0, -0.55), isFilled: true);
            ctx.LineTo(new Point(1, 0));
            ctx.LineTo(new Point(0, 0.55));
            ctx.EndFigure(isClosed: true);
        }
        s_unitTriangle = geom;
        return geom;
    }

    private static StreamGeometry GetUnitDiamond()
    {
        if (s_unitDiamond is not null) return s_unitDiamond;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(0, -1), isFilled: true);
            ctx.LineTo(new Point(1, 0));
            ctx.LineTo(new Point(0, 1));
            ctx.LineTo(new Point(-1, 0));
            ctx.EndFigure(isClosed: true);
        }
        s_unitDiamond = geom;
        return geom;
    }

    private static StreamGeometry GetSquiggleTile()
    {
        if (s_squiggleTile is not null) return s_squiggleTile;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(0, 0), isFilled: false);
            var up = true;
            for (var x = SquiggleStep; x < SquiggleTileWidth; x += SquiggleStep)
            {
                ctx.LineTo(new Point(x, up ? -SquiggleAmp : SquiggleAmp));
                up = !up;
            }
            ctx.LineTo(new Point(SquiggleTileWidth, 0));
            ctx.EndFigure(isClosed: false);
        }
        s_squiggleTile = geom;
        return geom;
    }

    private static void DrawSquiggle(DrawingContext context, IPen pen, double x1, double x2, double y)
    {
        var width = x2 - x1;
        if (width <= 0) return;
        var tile = GetSquiggleTile();
        var pad = SquiggleAmp + Math.Max(1.0, pen.Thickness);
        using (context.PushClip(new Rect(x1, y - pad, width, pad * 2.0)))
        {
            for (var offset = x1; offset < x2; offset += SquiggleTileWidth)
            {
                using (context.PushTransform(Matrix.CreateTranslation(offset, y)))
                {
                    context.DrawGeometry(null, pen, tile);
                }
            }
        }
    }

    private static StreamGeometry GetUnitArrow()
    {
        if (s_unitArrow is not null) return s_unitArrow;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(-4.5, -3.5), isFilled: true);
            ctx.LineTo(new Point(0.5, -3.5));
            ctx.LineTo(new Point(5.0, 0));
            ctx.LineTo(new Point(0.5, 3.5));
            ctx.LineTo(new Point(-4.5, 3.5));
            ctx.EndFigure(isClosed: true);
        }
        s_unitArrow = geom;
        return geom;
    }

    private static int LowerBoundByMaxEnd(int[] prefixMaxEnd, int targetLine)
    {
        var lo = 0;
        var hi = prefixMaxEnd.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (prefixMaxEnd[mid] < targetLine)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }
}
