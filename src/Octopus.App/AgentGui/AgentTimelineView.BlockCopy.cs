using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Standalone box one-click copy overlay and focused-box <c>⌘C</c>/<c>Ctrl+C</c> fallback (#218).
/// Covers code blocks (raw code without fences/line numbers), blockquotes / alerts (without <c>&gt;</c>),
/// tables (spreadsheet-ready TSV + semantic HTML), and tool call / command outputs (full un-truncated spill-store
/// recovery with partial-output notice).
/// </summary>
public partial class AgentTimelineView
{
    private const double BlockCopyEdgePad = 6.0;
    private const double ScrollbarReserveRightPx = 14.0;
    private const double TableFullscreenButtonReservePx = 28.0;
    internal const double CodeBlockNativeHeaderHeight = 34.0;

    private BlockView? _hoveredBlockView;
    private BlockView? _trackedPointerBlockView;
    private bool _overlayForcedForCodeBlock;
    private bool _tableOverlayRepositionQueued;
    private TableBlockView? _tableOverlayRepositionedView;
    private Point? _lastPointerPositionInTimeline;
    private WeakReference<Visual>? _focusedStandaloneBlock;

    private void InitializeBlockCopy()
    {
        AddHandler(PointerMovedEvent, OnBlockCopyPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        BlockCopyOverlayButton.FeedbackEnded += OnBlockCopyFeedbackEnded;
    }

    internal bool IsInsideBlockCopyOverlay(object? source) =>
        source is Visual visual && (ReferenceEquals(visual, BlockCopyOverlay) || BlockCopyOverlay.IsVisualAncestorOf(visual));

    private void TrackFocusedStandaloneBlock(object? source)
    {
        var box = FindStandaloneBlockVisual(source as Visual);
        _focusedStandaloneBlock = box is not null ? new WeakReference<Visual>(box) : null;
    }

    private void ClearFocusedStandaloneBlock()
    {
        _focusedStandaloneBlock = null;
    }

    private bool IsInsideTrackedStandaloneBlock(object? source)
    {
        if (source is not Visual visual || _focusedStandaloneBlock is null) return false;
        return _focusedStandaloneBlock.TryGetTarget(out var tracked)
            && tracked.IsAttachedToVisualTree()
            && (ReferenceEquals(visual, tracked) || tracked.IsVisualAncestorOf(visual));
    }

    private void HideBlockCopyOverlay()
    {
        _hoveredBlockView = null;
        _overlayForcedForCodeBlock = false;
        _tableOverlayRepositionedView = null;
        if (BlockCopyOverlay.IsVisible)
        {
            BlockCopyOverlay.IsVisible = false;
        }
        BlockCopyOverlayButton.CopyProvider = null;
    }

    private void OnBlockCopyPointerMoved(object? sender, PointerEventArgs e)
    {
        _lastPointerPositionInTimeline = e.GetPosition(this);

        if (_selectionPointerDown || _crossDragging)
        {
            _trackedPointerBlockView = null;
            HideBlockCopyOverlay();
            return;
        }

        if (IsInsideBlockCopyOverlay(e.Source))
        {
            return;
        }

        var blockView = FindOverlayEligibleBlockView(e.Source as Visual);
        _trackedPointerBlockView = blockView;
        if (blockView is null)
        {
            if (!BlockCopyOverlayButton.IsShowingCopiedFeedback)
            {
                HideBlockCopyOverlay();
            }
            return;
        }

        if (!ReferenceEquals(blockView, _hoveredBlockView))
        {
            _overlayForcedForCodeBlock = false;
        }
        ShowBlockCopyOverlayFor(blockView, forceForCodeBlock: false);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _lastPointerPositionInTimeline = null;
        _trackedPointerBlockView = null;
        if (!BlockCopyOverlayButton.IsShowingCopiedFeedback)
        {
            HideBlockCopyOverlay();
        }
    }

    private void OnBlockCopyFeedbackEnded(object? sender, EventArgs e)
    {
        _overlayForcedForCodeBlock = false;
        var target = _hoveredBlockView ?? _trackedPointerBlockView;
        if (target is null || !target.IsAttachedToVisualTree() || _lastPointerPositionInTimeline is not { } ptrPos)
        {
            HideBlockCopyOverlay();
            return;
        }

        var overOverlay = BlockCopyOverlay.IsVisible && TryGetTargetRect(BlockCopyOverlay, out var overlayRect) && overlayRect.Contains(ptrPos);
        var overBlock = TryGetTargetRect(target, out var blockRect) && blockRect.Contains(ptrPos);
        if (!overOverlay && !overBlock)
        {
            HideBlockCopyOverlay();
            return;
        }

        ShowBlockCopyOverlayFor(target, forceForCodeBlock: false);
    }

    /// <summary>
    /// Recomputes sticky overlay visibility and position after timeline scroll or viewport resize (#218).
    /// Keeps sticky code-block overlays and active copy-feedback pills anchored to their block until it scrolls out of view.
    /// </summary>
    internal void RefreshBlockCopyOverlayPosition()
    {
        var target = _hoveredBlockView ?? _trackedPointerBlockView;
        if (target is null)
        {
            HideBlockCopyOverlay();
            return;
        }
        if (!target.IsAttachedToVisualTree() || !target.IsEffectivelyVisible)
        {
            _trackedPointerBlockView = null;
            HideBlockCopyOverlay();
            return;
        }

        var keepCodeOverlay = _overlayForcedForCodeBlock || BlockCopyOverlayButton.IsShowingCopiedFeedback;
        ShowBlockCopyOverlayFor(target, forceForCodeBlock: keepCodeOverlay);
    }

    /// <summary>
    /// Shows and positions <see cref="BlockCopyOverlay"/> at the top-right corner of <paramref name="blockView"/>.
    /// For code blocks, when <paramref name="forceForCodeBlock"/> is false the overlay only appears once StreamMark's
    /// 34px native top header bar has scrolled above the viewport so two copy buttons never overlap.
    /// </summary>
    internal void ShowBlockCopyOverlayFor(BlockView blockView, bool forceForCodeBlock = true)
    {
        var extracted = StandaloneBlockCopy.ExtractMarkdownBlock(blockView.Block);
        if (extracted is null || !extracted.HasContent)
        {
            HideBlockCopyOverlay();
            return;
        }

        if (!TryGetTargetRect(blockView, out var blockRect) || blockRect.Width <= 0 || blockRect.Height <= 0)
        {
            HideBlockCopyOverlay();
            return;
        }

        var viewportRect = GetEffectiveViewportRect(blockView);
        if (viewportRect.Width <= 0 || viewportRect.Height <= 0 || !blockRect.Intersects(viewportRect))
        {
            HideBlockCopyOverlay();
            return;
        }

        var isCodeOrDiff = blockView is CodeBlockView or DiffBlockView;
        if (isCodeOrDiff && !forceForCodeBlock)
        {
            // StreamMark's CodeBlockView/DiffBlockView already draws a 34px header with language + Copy button.
            // Only show the sticky overlay once that native header has scrolled out above the viewport top.
            var nativeHeaderScrolledOut = blockRect.Top + CodeBlockNativeHeaderHeight <= viewportRect.Top + 4.0;
            var enoughVisibleBody = blockRect.Bottom > viewportRect.Top + 36.0;
            if (!nativeHeaderScrolledOut || !enoughVisibleBody)
            {
                if (!BlockCopyOverlayButton.IsShowingCopiedFeedback)
                {
                    HideBlockCopyOverlay();
                }
                return;
            }
        }

        var switchingBlock = !ReferenceEquals(_hoveredBlockView, blockView);
        _hoveredBlockView = blockView;
        if (isCodeOrDiff && forceForCodeBlock)
        {
            _overlayForcedForCodeBlock = true;
        }
        if (switchingBlock)
        {
            BlockCopyOverlayButton.ResetFeedback();
        }

        var lang = isCodeOrDiff ? extracted.LanguageLabel : null;
        BlockCopyLanguageLabel.Text = lang ?? "";
        BlockCopyLanguageLabel.IsVisible = !string.IsNullOrEmpty(lang);

        var (accessibleName, tip) = extracted.Kind switch
        {
            StandaloneBlockKind.Code => (
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopyCode),
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopyCode)),
            StandaloneBlockKind.Quote => (
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopyQuote),
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopyQuote)),
            StandaloneBlockKind.Table => (
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopyTable),
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopyTableTip)),
            _ => (
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopy),
                AppLangResources.Get(AppLangResourceKind.AgentGuiCopy)),
        };
        AutomationProperties.SetName(BlockCopyOverlayButton, accessibleName);
        Tooltip.SetTip(BlockCopyOverlayButton, tip);

        var capturedView = blockView;
        BlockCopyOverlayButton.CopyProvider = () => Task.FromResult(StandaloneBlockCopy.ExtractMarkdownBlock(capturedView.Block));

        BlockCopyOverlay.IsVisible = true;
        BlockCopyOverlay.Measure(Size.Infinity);
        var size = BlockCopyOverlay.DesiredSize;

        var rightAnchor = Math.Min(blockRect.Right, viewportRect.Right) - BlockCopyEdgePad;
        if (blockView is TableBlockView tableView)
        {
            rightAnchor = SuppressDuplicateTableCopyAndComputeRightAnchor(tableView, rightAnchor);
        }

        var minX = Math.Max(BlockCopyEdgePad, viewportRect.Left + BlockCopyEdgePad);
        var maxX = Math.Max(minX, Math.Min(Bounds.Width, viewportRect.Right) - size.Width - BlockCopyEdgePad);
        var x = Math.Clamp(rightAnchor - size.Width, minX, maxX);

        var minY = Math.Max(BlockCopyEdgePad, viewportRect.Top + 4.0);
        var maxY = Math.Max(minY, Math.Min(blockRect.Bottom, viewportRect.Bottom) - size.Height - 4.0);
        var preferredY = blockView is TableBlockView ? blockRect.Top + 2.0 : blockRect.Top + 4.0;
        var y = Math.Clamp(preferredY, minY, maxY);

        BlockCopyOverlay.Margin = new Thickness(x, y, 0, 0);
    }

    private double SuppressDuplicateTableCopyAndComputeRightAnchor(TableBlockView tableView, double defaultRightAnchor)
    {
        var rightAnchor = defaultRightAnchor;
        var hasUnarrangedExpandButton = false;

        foreach (var child in tableView.GetVisualChildren())
        {
            if (child is not IconButton btn) continue;

            // Suppress StreamMark's built-in Markdown-only copy icon on tables so the user sees one unified
            // TSV + rich HTML copy button without duplicate icons or overlap.
            if (ReferenceEquals(btn.Icon, MarkdownIcons.Copy) || ReferenceEquals(btn.Icon, MarkdownIcons.Check))
            {
                if (btn.Opacity != 0.0) btn.Opacity = 0.0;
                if (btn.IsHitTestVisible) btn.IsHitTestVisible = false;
                if (btn.Focusable) btn.Focusable = false;
                continue;
            }

            if (ReferenceEquals(btn.Icon, MarkdownIcons.Expand))
            {
                if (btn.IsVisible && btn.Bounds.Width > 0 && TryGetTargetRect(btn, out var expandRect))
                {
                    rightAnchor = Math.Min(rightAnchor, expandRect.Left - 4.0);
                }
                else if (btn.IsVisible)
                {
                    hasUnarrangedExpandButton = true;
                    rightAnchor = Math.Min(rightAnchor, defaultRightAnchor - TableFullscreenButtonReservePx);
                }
            }
        }

        if (hasUnarrangedExpandButton
            && !_tableOverlayRepositionQueued
            && !ReferenceEquals(_tableOverlayRepositionedView, tableView))
        {
            _tableOverlayRepositionQueued = true;
            _tableOverlayRepositionedView = tableView;
            Dispatcher.UIThread.Post(() =>
            {
                _tableOverlayRepositionQueued = false;
                if (_isAttached && ReferenceEquals(_hoveredBlockView, tableView))
                {
                    RefreshBlockCopyOverlayPosition();
                }
            }, DispatcherPriority.Render);
        }

        return rightAnchor;
    }

    private BlockView? FindOverlayEligibleBlockView(Visual? source)
    {
        BlockView? enclosingQuote = null;
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case CodeBlockView or DiffBlockView or TableBlockView:
                    // A code block or table inside a quote keeps its own dedicated copy action.
                    return enclosingQuote is null ? (BlockView)visual : enclosingQuote;
                case QuoteBlockView or AlertBlockView:
                    // For nested blockquotes (> > ...), target the outermost quote box so clicking Copy
                    // copies the complete quote cleanly without '>' prefixes.
                    enclosingQuote = (BlockView)visual;
                    break;
            }
        }
        return enclosingQuote;
    }

    private Visual? FindStandaloneBlockVisual(Visual? source)
    {
        Visual? enclosingQuote = null;
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case CodeBlockView or DiffBlockView or TableBlockView:
                    return enclosingQuote ?? visual;
                case QuoteBlockView or AlertBlockView:
                    enclosingQuote = visual;
                    break;
                case Control ctrl when ctrl.Classes.Contains("toolDetailBox") && ctrl.DataContext is ToolCallItemViewModel:
                    return enclosingQuote ?? ctrl;
            }
        }
        return enclosingQuote;
    }

    private Visual? ResolveFocusedStandaloneBlock()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused) return null;

        if (FindStandaloneBlockVisual(focused) is { } directBox)
        {
            return directBox;
        }

        // StreamMark's CodeBlockView/QuoteBlockView/TableBlockView are not individually focusable;
        // clicking inside them focuses the enclosing MarkdownView or AgentTimelineView/ScrollArea.
        // Never return a stale tracked box when keyboard focus has moved to another control (e.g. a sibling
        // SelectableTextBlock or Button).
        if (focused is MarkdownView focusedMarkdown)
        {
            if (_focusedStandaloneBlock is not null
                && _focusedStandaloneBlock.TryGetTarget(out var tracked)
                && tracked.IsAttachedToVisualTree()
                && (ReferenceEquals(tracked, focusedMarkdown) || focusedMarkdown.IsVisualAncestorOf(tracked)))
            {
                return tracked;
            }
            return null;
        }

        if (ReferenceEquals(focused, this) || ReferenceEquals(focused, _timelineScroller))
        {
            if (_focusedStandaloneBlock is not null
                && _focusedStandaloneBlock.TryGetTarget(out var tracked)
                && tracked.IsAttachedToVisualTree()
                && this.IsVisualAncestorOf(tracked))
            {
                return tracked;
            }
        }

        return null;
    }

    /// <summary>
    /// Copies the currently focused standalone box (code block, blockquote, table, or tool output) when no text
    /// selection is active (#218). Returns the copied result, or null if focus is not in a standalone box.
    /// </summary>
    internal async Task<StandaloneBlockCopyResult?> CopyFocusedStandaloneBlockAsync()
    {
        var box = ResolveFocusedStandaloneBlock();
        if (box is null) return null;
        return await CopyStandaloneBlockVisualAsync(box);
    }

    private async Task CopyStandaloneBlockVisualSafeAsync(Visual box)
    {
        try
        {
            await CopyStandaloneBlockVisualAsync(box);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private async Task<StandaloneBlockCopyResult?> CopyStandaloneBlockVisualAsync(Visual box)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return null;

        if (box is BlockView blockView)
        {
            var result = StandaloneBlockCopy.ExtractMarkdownBlock(blockView.Block);
            if (result is null || !result.HasContent) return null;

            if (!string.IsNullOrEmpty(result.HtmlFragment))
            {
                await RichClipboardWriter.WriteAsync(clipboard, result.PlainText, result.HtmlFragment);
            }
            else
            {
                await RichClipboardWriter.WritePlainTextAsync(clipboard, result.PlainText);
            }

            if (!this.IsAttachedToVisualTree() || !blockView.IsAttachedToVisualTree()) return result;

            ShowBlockCopyOverlayFor(blockView, forceForCodeBlock: true);
            BlockCopyOverlayButton.ShowCopiedFeedback(result.IsPartial);
            return result;
        }

        if (box is Control { DataContext: ToolCallItemViewModel tool })
        {
            var copyButton = box.GetVisualDescendants().OfType<BlockCopyButton>().FirstOrDefault(b => ReferenceEquals(b.ToolCall, tool));
            if (copyButton is not null)
            {
                return await copyButton.CopyAsync();
            }

            var result = await tool.ReadFullCopyableOutputAsync();
            if (result is null || !result.HasContent) return null;
            await RichClipboardWriter.WritePlainTextAsync(clipboard, result.PlainText);
            return result;
        }

        return null;
    }

    private Rect GetViewportRectInTimeline()
    {
        if (_timelineScroller is not null && TryGetTargetRect(_timelineScroller, out var rect) && rect.Height > 0)
        {
            return rect;
        }
        return new Rect(Bounds.Size);
    }

    /// <summary>
    /// Computes the visible viewport rectangle for <paramref name="target"/> in timeline coordinates:
    /// reserves space for the right overlay scrollbar when scrolling is active and intersects with any
    /// nested <see cref="ScrollViewer"/> / <see cref="ScrollArea"/> enclosing <paramref name="target"/> (#218).
    /// </summary>
    private Rect GetEffectiveViewportRect(Visual target)
    {
        var rect = GetViewportRectInTimeline();
        if (_timelineScroller is not null && _timelineScroller.Extent.Height > _timelineScroller.Viewport.Height + 0.5)
        {
            var shrunkWidth = Math.Max(0.0, rect.Width - ScrollbarReserveRightPx);
            rect = new Rect(rect.X, rect.Y, shrunkWidth, rect.Height);
        }

        for (var visual = target.GetVisualParent(); visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, _timelineScroller)) continue;
            if (visual is ScrollViewer innerScroller && TryGetTargetRect(innerScroller, out var innerRect))
            {
                if (innerScroller.Extent.Height > innerScroller.Viewport.Height + 0.5)
                {
                    innerRect = new Rect(innerRect.X, innerRect.Y, Math.Max(0.0, innerRect.Width - ScrollbarReserveRightPx), innerRect.Height);
                }
                rect = rect.Intersect(innerRect);
            }
        }

        return rect;
    }
}
