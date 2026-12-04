using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private const double CodeBlockNativeHeaderHeight = 30.0;

    private BlockView? _hoveredBlockView;
    private WeakReference<Visual>? _focusedStandaloneBlock;

    private void InitializeBlockCopy()
    {
        AddHandler(PointerMovedEvent, OnBlockCopyPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerExitedEvent, OnBlockCopyPointerExited, RoutingStrategies.Bubble, handledEventsToo: true);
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

    private void HideBlockCopyOverlay()
    {
        _hoveredBlockView = null;
        if (BlockCopyOverlay.IsVisible)
        {
            BlockCopyOverlay.IsVisible = false;
        }
        BlockCopyOverlayButton.CopyProvider = null;
    }

    private void OnBlockCopyPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_selectionPointerDown || _crossDragging)
        {
            HideBlockCopyOverlay();
            return;
        }

        if (IsInsideBlockCopyOverlay(e.Source))
        {
            return;
        }

        var blockView = FindOverlayEligibleBlockView(e.Source as Visual);
        if (blockView is null)
        {
            if (!BlockCopyOverlayButton.IsShowingCopiedFeedback)
            {
                HideBlockCopyOverlay();
            }
            return;
        }

        ShowBlockCopyOverlayFor(blockView, forceForCodeBlock: false);
    }

    private void OnBlockCopyPointerExited(object? sender, PointerEventArgs e)
    {
        if (!BlockCopyOverlayButton.IsShowingCopiedFeedback)
        {
            HideBlockCopyOverlay();
        }
    }

    /// <summary>
    /// Shows and positions <see cref="BlockCopyOverlay"/> at the top-right corner of <paramref name="blockView"/>.
    /// For code blocks, when <paramref name="forceForCodeBlock"/> is false the overlay only appears if StreamMark's
    /// native top header bar has scrolled above the viewport so two copy buttons never overlap.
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

        var viewportRect = GetViewportRectInTimeline();
        var isCodeOrDiff = blockView is CodeBlockView or DiffBlockView;
        if (isCodeOrDiff && !forceForCodeBlock)
        {
            // StreamMark's CodeBlockView/DiffBlockView already draws a header with language + Copy button at its top.
            // Only show the sticky overlay when that header has scrolled above the visible viewport.
            var nativeHeaderVisible = blockRect.Top >= viewportRect.Top - 2.0;
            var enoughVisibleBody = blockRect.Bottom > viewportRect.Top + CodeBlockNativeHeaderHeight + 12.0;
            if (nativeHeaderVisible || !enoughVisibleBody)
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
        if (switchingBlock)
        {
            BlockCopyOverlayButton.ResetFeedback();
        }

        var lang = isCodeOrDiff ? extracted.LanguageLabel : null;
        BlockCopyLanguageLabel.Text = lang ?? "";
        BlockCopyLanguageLabel.IsVisible = !string.IsNullOrEmpty(lang);

        var tip = extracted.Kind switch
        {
            StandaloneBlockKind.Code => AppLangResources.Get(AppLangResourceKind.AgentGuiCopyCode),
            StandaloneBlockKind.Quote => AppLangResources.Get(AppLangResourceKind.AgentGuiCopyQuote),
            StandaloneBlockKind.Table => AppLangResources.Get(AppLangResourceKind.AgentGuiCopyTableTip),
            _ => AppLangResources.Get(AppLangResourceKind.AgentGuiCopy),
        };
        AutomationProperties.SetName(BlockCopyOverlayButton, tip);
        Tooltip.SetTip(BlockCopyOverlayButton, tip);

        var capturedView = blockView;
        BlockCopyOverlayButton.CopyProvider = () => Task.FromResult(StandaloneBlockCopy.ExtractMarkdownBlock(capturedView.Block));

        BlockCopyOverlay.IsVisible = true;
        BlockCopyOverlay.Measure(Size.Infinity);
        var size = BlockCopyOverlay.DesiredSize;

        var rightAnchor = Math.Min(blockRect.Right, viewportRect.Right) - BlockCopyEdgePad;
        if (blockView is TableBlockView tableView)
        {
            // Position neatly beside StreamMark's built-in table hover buttons without overlapping them.
            var leftmostNativeButton = FindLeftmostNativeIconButtonX(tableView);
            if (leftmostNativeButton.HasValue)
            {
                rightAnchor = Math.Min(rightAnchor, leftmostNativeButton.Value - 4.0);
            }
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

    private double? FindLeftmostNativeIconButtonX(Visual blockView)
    {
        double? minX = null;
        foreach (var child in blockView.GetVisualChildren())
        {
            if (child is IconButton { IsVisible: true } btn && btn.Bounds.Width > 0)
            {
                if (TryGetTargetRect(btn, out var rect))
                {
                    minX = minX.HasValue ? Math.Min(minX.Value, rect.Left) : rect.Left;
                }
            }
        }
        return minX;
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
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        if (focused is not null)
        {
            if (FindStandaloneBlockVisual(focused) is { } directBox)
            {
                return directBox;
            }

            // StreamMark's CodeBlockView/QuoteBlockView/TableBlockView are not individually focusable;
            // clicking inside them focuses the enclosing MarkdownView or AgentTimelineView.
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

            if (ReferenceEquals(focused, this) || this.IsVisualAncestorOf(focused))
            {
                if (_focusedStandaloneBlock is not null
                    && _focusedStandaloneBlock.TryGetTarget(out var tracked)
                    && tracked.IsAttachedToVisualTree()
                    && this.IsVisualAncestorOf(tracked))
                {
                    return tracked;
                }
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
}
