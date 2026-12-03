using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Selection;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Unified timeline text selection, copy, context menu, and floating selection bar (#173, #206, #207).
/// <para>
/// Coordinates selection across both user message bubbles (<see cref="SelectableTextBlock"/>) and rendered
/// assistant Markdown replies (<see cref="MarkdownView"/>), supporting single-message drag, double-click word
/// selection, triple-click paragraph selection, cross-message drag / Shift+Click selection, <c>⌘C</c>/<c>Ctrl+C</c>
/// dual-format (HTML + plain text) copy, and a unified right-click context menu ("Copy", "Copy as Markdown",
/// "Select all").
/// </para>
/// </summary>
public partial class AgentTimelineView
{
    private const double SelectionBarGap = 12;
    private const double SelectionBarEdge = 8;
    private const double CrossDragThreshold = 4.0;

    public static readonly StyledProperty<ICommand?> QuoteSelectionCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(QuoteSelectionCommand));

    public static readonly StyledProperty<ICommand?> SideQuestSelectionCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(SideQuestSelectionCommand));

    private readonly record struct SelectableTarget(Control Control, SelectableTextBlock? TextBlock, MarkdownView? Markdown)
    {
        public bool IsTextBlock => TextBlock is not null;
        public bool IsMarkdown => Markdown is not null;
    }

    internal readonly record struct TimelinePosition(
        int TargetIndex,
        int TextOffset,
        TextPoint? MarkdownPoint) : IComparable<TimelinePosition>
    {
        public int CompareTo(TimelinePosition other)
        {
            var cmp = TargetIndex.CompareTo(other.TargetIndex);
            if (cmp != 0) return cmp;
            if (MarkdownPoint.HasValue && other.MarkdownPoint.HasValue)
            {
                return MarkdownPoint.Value.CompareTo(other.MarkdownPoint.Value);
            }
            return TextOffset.CompareTo(other.TextOffset);
        }
    }

    private string? _selectionText;
    private bool _selectionPointerDown;
    private bool _crossDragging;
    private Point _selectionPressPoint;
    private int _selectionPressTargetIndex = -1;
    private TimelinePosition? _selectionPressAnchor;
    private TimelinePosition? _lastSelectionAnchor;
    private MenuSurface? _activeContextMenu;

    /// <summary>Quote reply: called with the selected text (Markdown for rendered messages). No command, no button.</summary>
    public ICommand? QuoteSelectionCommand
    {
        get => GetValue(QuoteSelectionCommandProperty);
        set => SetValue(QuoteSelectionCommandProperty, value);
    }

    /// <summary>New session with the selection: called with the selected text. No command, no button.</summary>
    public ICommand? SideQuestSelectionCommand
    {
        get => GetValue(SideQuestSelectionCommandProperty);
        set => SetValue(SideQuestSelectionCommandProperty, value);
    }

    private void InitializeSelectionBar()
    {
        // Tunnel pointer handlers see presses/moves before child controls handle them so we can coordinate
        // cross-message selection and clear stale selections in sibling messages while leaving links and buttons intact.
        AddHandler(PointerPressedEvent, OnSelectionPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnSelectionPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnSelectionPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnTimelineSelectionKeyDown, RoutingStrategies.Tunnel, handledEventsToo: false);
        AddHandler(ContextRequestedEvent, OnTimelineContextRequested, RoutingStrategies.Tunnel, handledEventsToo: false);
    }

    private void OnSelectionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsInsideSelectionBar(e.Source)) return;

        var props = e.GetCurrentPoint(this).Properties;
        var isRightOrMacContextClick = props.IsRightButtonPressed
            || (OperatingSystem.IsMacOS() && props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Control));

        // Right-clicking preserves the active selection so the user can open the context menu to copy it.
        if (isRightOrMacContextClick)
        {
            HideSelectionBar();
            return;
        }

        HideSelectionBar();

        if (!props.IsLeftButtonPressed) return;
        if (IsInsideInteractiveNonText(e.Source)) return;

        var targets = CollectSelectableTargets();
        if (targets.Count == 0) return;

        var sourceVisual = e.Source as Visual;
        var hitIndex = FindContainingTargetIndex(sourceVisual, targets);
        var point = e.GetPosition(this);

        // Double-click (word) and triple-click (paragraph) on user message / plain SelectableTextBlock.
        if (hitIndex >= 0 && targets[hitIndex].TextBlock is { } clickedBlock && e.ClickCount is 2 or 3)
        {
            ClearOtherSelections(targets, exceptIndex: hitIndex);
            var text = clickedBlock.Text ?? "";
            var offset = HitTestTextBlockOffset(clickedBlock, point);
            var (start, end) = e.ClickCount == 2
                ? FindWordBounds(text, offset)
                : FindParagraphBounds(text, offset);
            clickedBlock.SelectionStart = start;
            clickedBlock.SelectionEnd = end;
            clickedBlock.Focus();
            _selectionPointerDown = false;
            _crossDragging = false;
            _lastSelectionAnchor = new TimelinePosition(hitIndex, start, null);
            e.Handled = true;
            return;
        }

        // Shift+Click extends the previous selection across messages when targeting a different message.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && _lastSelectionAnchor is { } existingAnchor
            && existingAnchor.TargetIndex >= 0
            && existingAnchor.TargetIndex < targets.Count)
        {
            var shiftedTarget = HitTestTimeline(point, targets, preferTargetIndex: hitIndex, anchor: existingAnchor);
            if (shiftedTarget is { } active && active.TargetIndex != existingAnchor.TargetIndex)
            {
                ApplySelectionRange(targets, existingAnchor, active);
                _selectionPointerDown = false;
                _crossDragging = false;
                FocusTimelineForCopy();
                e.Handled = true;
                return;
            }
        }

        // Normal left press: clear stale selections in every other target, record drag anchor,
        // and let the native control handle single-message drag or link clicks normally.
        ClearOtherSelections(targets, exceptIndex: hitIndex);
        _selectionPointerDown = true;
        _crossDragging = false;
        _selectionPressPoint = point;
        _selectionPressTargetIndex = hitIndex;
        _selectionPressAnchor = HitTestTimeline(point, targets, preferTargetIndex: hitIndex, anchor: null);
        _lastSelectionAnchor = _selectionPressAnchor;
    }

    private void OnSelectionPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_selectionPointerDown) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndCrossDrag(e.Pointer);
            return;
        }

        var point = e.GetPosition(this);
        var targets = CollectSelectableTargets();
        if (targets.Count == 0) return;

        if (!_crossDragging)
        {
            var dx = point.X - _selectionPressPoint.X;
            var dy = point.Y - _selectionPressPoint.Y;
            if (dx * dx + dy * dy < CrossDragThreshold * CrossDragThreshold) return;

            if (_selectionPressTargetIndex >= 0 && _selectionPressTargetIndex < targets.Count)
            {
                var origin = targets[_selectionPressTargetIndex];
                if (TryGetTargetRect(origin.Control, out var originRect) && originRect.Contains(point))
                {
                    // Still dragging within the originating message: let the native control handle it.
                    return;
                }

                // Pointer crossed outside the originating message: snapshot the exact starting anchor
                // from the control before transitioning into unified cross-message selection.
                _selectionPressAnchor = CaptureCurrentAnchor(origin, _selectionPressTargetIndex) ?? _selectionPressAnchor;
                if (_selectionPressAnchor is null) return;
                _crossDragging = true;
                _lastSelectionAnchor = _selectionPressAnchor;
                e.Pointer.Capture(this);
            }
            else if (_selectionPressAnchor is not null)
            {
                _crossDragging = true;
                _lastSelectionAnchor = _selectionPressAnchor;
                e.Pointer.Capture(this);
            }
            else
            {
                return;
            }
        }

        if (_selectionPressAnchor is { } anchor)
        {
            var active = HitTestTimeline(point, targets, preferTargetIndex: -1, anchor: anchor);
            if (active is { } activePos)
            {
                ApplySelectionRange(targets, anchor, activePos);
            }
            e.Handled = true;
        }
    }

    private void OnSelectionPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasCrossDragging = _crossDragging;
        EndCrossDrag(e.Pointer);

        if (wasCrossDragging)
        {
            FocusTimelineForCopy();
        }

        if (IsInsideSelectionBar(e.Source)) return;
        if (QuoteSelectionCommand is null && SideQuestSelectionCommand is null) return;

        var source = e.Source as Visual;
        var point = e.GetPosition(this);
        // The controls settle their selection while handling the release; read it afterwards.
        Dispatcher.UIThread.Post(() => ShowSelectionBar(source, point), DispatcherPriority.Background);
    }

    private void EndCrossDrag(IPointer? pointer)
    {
        if (_crossDragging && pointer is not null && ReferenceEquals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }
        _crossDragging = false;
        _selectionPointerDown = false;
    }

    private void FocusTimelineForCopy()
    {
        if (!Focusable) Focusable = true;
        Focus();
    }

    private bool IsInsideSelectionBar(object? source) =>
        source is Visual visual && (ReferenceEquals(visual, SelectionBar) || SelectionBar.IsVisualAncestorOf(visual));

    private static bool IsInsideInteractiveNonText(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Avalonia.Controls.Button or TextBox or ScrollBar or ImageReveal)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsInsideTextInput(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is TextBox) return true;
        }
        return false;
    }

    private void ShowSelectionBar(Visual? source, Point pointer)
    {
        var text = ReadSelection(source);
        if (string.IsNullOrWhiteSpace(text))
        {
            HideSelectionBar();
            return;
        }

        var canQuote = QuoteSelectionCommand?.CanExecute(text) == true;
        var canSideQuest = SideQuestSelectionCommand?.CanExecute(text) == true;
        if (!canQuote && !canSideQuest)
        {
            HideSelectionBar();
            return;
        }

        _selectionText = text;
        QuoteSelectionButton.IsVisible = canQuote;
        SideQuestSelectionButton.IsVisible = canSideQuest;

        // A control that is not visible measures to nothing, so it has to be shown before its size is known.
        SelectionBar.IsVisible = true;
        SelectionBar.Measure(Size.Infinity);
        var size = SelectionBar.DesiredSize;
        var x = Math.Clamp(pointer.X - size.Width / 2, SelectionBarEdge, Math.Max(SelectionBarEdge, Bounds.Width - size.Width - SelectionBarEdge));
        var above = pointer.Y - size.Height - SelectionBarGap;
        var y = above >= SelectionBarEdge ? above : pointer.Y + SelectionBarGap;
        SelectionBar.Margin = new Thickness(x, y, 0, 0);
    }

    private void HideSelectionBar()
    {
        _selectionText = null;
        if (SelectionBar.IsVisible) SelectionBar.IsVisible = false;
    }

    /// <summary>
    /// Reads the current selection across all visible timeline messages (user bubbles and rendered Markdown replies)
    /// as a dual-format <see cref="RichTextPayload"/> containing only the selected range.
    /// </summary>
    internal RichTextPayload? ReadSelectionPayload()
    {
        var targets = CollectSelectableTargets();
        if (targets.Count == 0) return null;

        List<RichTextPayload>? parts = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var payload = ExtractTargetSelection(targets[i]);
            if (payload is null || (string.IsNullOrEmpty(payload.PlainText) && string.IsNullOrEmpty(payload.HtmlFragment)))
            {
                continue;
            }
            parts ??= new List<RichTextPayload>(2);
            parts.Add(payload);
        }

        if (parts is null || parts.Count == 0) return null;
        return parts.Count == 1 ? parts[0] : MarkdownRichHtml.Combine(parts);
    }

    /// <summary>The text selected across the timeline (Markdown for rendered messages, plain for user messages).</summary>
    private string? ReadSelection(Visual? source)
    {
        if (ReadSelectionPayload() is { PlainText: { Length: > 0 } unified })
        {
            return unified;
        }

        // Fallback to direct ancestor inspection if a control has a selection outside the realized timeline scan.
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case TKCode.Arc.Markdown markdown when markdown.HasSelection:
                {
                    var selected = markdown.GetSelectedMarkdown();
                    return string.IsNullOrWhiteSpace(selected) ? markdown.GetSelectedText() : selected;
                }
                case SelectableTextBlock block when block.SelectionStart != block.SelectionEnd:
                    return block.SelectedText;
            }
        }
        return null;
    }

    private static RichTextPayload? ExtractTargetSelection(SelectableTarget target)
    {
        if (target.TextBlock is { } block)
        {
            if (block.SelectionStart == block.SelectionEnd) return null;
            var text = block.SelectedText;
            if (string.IsNullOrEmpty(text))
            {
                var full = block.Text ?? "";
                var s = Math.Clamp(Math.Min(block.SelectionStart, block.SelectionEnd), 0, full.Length);
                var e = Math.Clamp(Math.Max(block.SelectionStart, block.SelectionEnd), s, full.Length);
                text = full[s..e];
            }
            if (string.IsNullOrEmpty(text)) return null;
            var fullLen = block.Text?.Length ?? 0;
            var isWhole = Math.Min(block.SelectionStart, block.SelectionEnd) == 0
                && Math.Max(block.SelectionStart, block.SelectionEnd) >= fullLen;
            return MarkdownRichHtml.FromPlainText(text, inlineIfSingleParagraph: !isWhole);
        }

        if (target.Markdown is { } view && view.Selection.Range is { } range)
        {
            if (view.Snapshot is { Count: > 0 } snapshot)
            {
                var sliced = MarkdownRichHtml.ExtractSelection(snapshot, range.Start, range.End);
                if (!string.IsNullOrEmpty(sliced.PlainText) || !string.IsNullOrEmpty(sliced.HtmlFragment))
                {
                    return sliced;
                }
            }

            var fallback = view.SelectionController.GetSelectedText();
            if (!string.IsNullOrEmpty(fallback))
            {
                return MarkdownRichHtml.FromPlainText(fallback, inlineIfSingleParagraph: true);
            }
        }

        return null;
    }

    /// <summary>
    /// Copies the active timeline selection to the clipboard (dual HTML + plain text by default,
    /// or plain-text Markdown only when <paramref name="asMarkdown"/> is true).
    /// </summary>
    internal async Task<bool> CopySelectionAsync(bool asMarkdown = false)
    {
        var payload = ReadSelectionPayload();
        if (payload is null || string.IsNullOrEmpty(payload.PlainText)) return false;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;

        if (asMarkdown)
        {
            await RichClipboardWriter.WritePlainTextAsync(clipboard, payload.PlainText);
        }
        else
        {
            await RichClipboardWriter.WriteAsync(clipboard, payload);
        }
        return true;
    }

    /// <summary>
    /// Programmatically sets a unified selection across two timeline positions (used by cross-message interactions and tests).
    /// </summary>
    internal bool SelectRange(int startTargetIndex, int startOffset, int endTargetIndex, int endOffset)
    {
        var targets = CollectSelectableTargets();
        if (startTargetIndex < 0 || startTargetIndex >= targets.Count) return false;
        if (endTargetIndex < 0 || endTargetIndex >= targets.Count) return false;

        var start = MakePosition(targets[startTargetIndex], startTargetIndex, startOffset);
        var end = MakePosition(targets[endTargetIndex], endTargetIndex, endOffset);
        if (start is null || end is null) return false;

        ApplySelectionRange(targets, start.Value, end.Value);
        _lastSelectionAnchor = start;
        return true;
    }

    private static TimelinePosition? MakePosition(SelectableTarget target, int index, int offset)
    {
        if (target.TextBlock is { } block)
        {
            var len = block.Text?.Length ?? 0;
            return new TimelinePosition(index, Math.Clamp(offset, 0, len), null);
        }

        if (target.Markdown is { } view)
        {
            return offset <= 0
                ? TryGetMarkdownStartPoint(view) is { } s ? new TimelinePosition(index, 0, s) : null
                : TryGetMarkdownEndPoint(view) is { } e ? new TimelinePosition(index, 0, e) : null;
        }
        return null;
    }

    private void OnTimelineSelectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (IsInsideTextInput(e.Source) || IsInsideTextInput(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()))
        {
            return;
        }

        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.C && e.KeyModifiers == primary)
        {
            var payload = ReadSelectionPayload();
            if (payload is not null && !string.IsNullOrEmpty(payload.PlainText))
            {
                e.Handled = true;
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    _ = RichClipboardWriter.WriteAsync(clipboard, payload);
                }
            }
        }
    }

    private void OnTimelineContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled) return;
        if (IsInsideSelectionBar(e.Source) || IsInsideInteractiveNonText(e.Source)) return;

        var sourceVisual = e.Source as Visual;
        var menu = BuildContextMenu(sourceVisual);
        if (menu is null) return;

        _activeContextMenu?.Close(returnFocus: false);
        _activeContextMenu = menu;
        if (e.TryGetPosition(this, out var pos))
        {
            menu.OpenAt(this, pos, MenuOpenFocus.None);
        }
        else
        {
            menu.Open(this, MenuOpenFocus.First);
        }
        e.Handled = true;
    }

    /// <summary>Builds the timeline right-click menu for the current selection or the clicked message.</summary>
    internal MenuSurface? BuildContextMenu(Visual? source)
    {
        var selection = ReadSelectionPayload();
        var hasSelection = selection is not null && !string.IsNullOrEmpty(selection.PlainText);
        var targets = CollectSelectableTargets();
        var clickedIndex = FindContainingTargetIndex(source, targets);
        var clickedMessage = !hasSelection ? ResolveMessagePayload(source) : null;

        if (!hasSelection && clickedMessage is null && clickedIndex < 0)
        {
            return null;
        }

        var copyPayload = hasSelection ? selection! : clickedMessage;
        var surface = new MenuSurface();

        if (copyPayload is not null && !string.IsNullOrEmpty(copyPayload.PlainText))
        {
            surface.Items.Add(new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.AgentGuiCopy),
                Icon = ArcIcons.Copy,
                Command = new RelayCommand(() =>
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    {
                        _ = RichClipboardWriter.WriteAsync(clipboard, copyPayload);
                    }
                }),
            });

            surface.Items.Add(new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.AgentGuiCopyAsMarkdown),
                Icon = ArcIcons.FileText,
                Command = new RelayCommand(() =>
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    {
                        _ = RichClipboardWriter.WritePlainTextAsync(clipboard, copyPayload.PlainText);
                    }
                }),
            });
        }

        if (clickedIndex >= 0 && clickedIndex < targets.Count)
        {
            var target = targets[clickedIndex];
            surface.Items.Add(new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.AgentGuiSelectAll),
                Icon = ArcIcons.Check,
                HasSeparatorBefore = surface.Items.Count > 0,
                Command = new RelayCommand(() =>
                {
                    var currentTargets = CollectSelectableTargets();
                    var idx = currentTargets.FindIndex(t => ReferenceEquals(t.Control, target.Control));
                    if (idx < 0) return;
                    ClearOtherSelections(currentTargets, exceptIndex: idx);
                    SelectEntireTarget(currentTargets[idx]);
                    FocusTimelineForCopy();
                }),
            });
        }

        return surface.Items.Count > 0 ? surface : null;
    }

    private RichTextPayload? ResolveMessagePayload(Visual? source)
    {
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual.DataContext)
            {
                case UserTurnItem user:
                {
                    var text = user.IsCollabMessage ? user.Text : user.PromptText;
                    return string.IsNullOrEmpty(text) ? null : MarkdownRichHtml.FromPlainText(text);
                }
                case AssistantTurnItem assistant:
                {
                    var md = assistant.MarkdownText;
                    return string.IsNullOrEmpty(md) ? null : MarkdownRichHtml.FromMarkdown(md);
                }
            }
        }
        return null;
    }

    private List<SelectableTarget> CollectSelectableTargets()
    {
        var result = new List<SelectableTarget>(8);
        CollectTargetsRecursive(TimelineList, result);
        return result;
    }

    private void CollectTargetsRecursive(Visual root, List<SelectableTarget> result)
    {
        if (!root.IsVisible) return;
        if (ReferenceEquals(root, SelectionBar)) return;
        if (root is TextBox or Avalonia.Controls.Button or ScrollBar) return;

        if (root is SelectableTextBlock textBlock)
        {
            if (textBlock.IsEffectivelyVisible
                && !string.IsNullOrEmpty(textBlock.Text)
                && textBlock.Bounds.Width > 0
                && textBlock.Bounds.Height > 0)
            {
                result.Add(new SelectableTarget(textBlock, textBlock, null));
            }
            return;
        }

        if (root is MarkdownView markdownView)
        {
            if (markdownView.IsEffectivelyVisible
                && markdownView.Snapshot is { Count: > 0 }
                && markdownView.Bounds.Width > 0
                && markdownView.Bounds.Height > 0)
            {
                result.Add(new SelectableTarget(markdownView, null, markdownView));
            }
            return;
        }

        foreach (var child in root.GetVisualChildren())
        {
            CollectTargetsRecursive(child, result);
        }
    }

    private static int FindContainingTargetIndex(Visual? source, List<SelectableTarget> targets)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            for (var i = 0; i < targets.Count; i++)
            {
                if (ReferenceEquals(visual, targets[i].Control)) return i;
            }
        }
        return -1;
    }

    private static void ClearOtherSelections(List<SelectableTarget> targets, int exceptIndex)
    {
        for (var i = 0; i < targets.Count; i++)
        {
            if (i == exceptIndex) continue;
            ClearTargetSelection(targets[i]);
        }
    }

    private static void ClearTargetSelection(SelectableTarget target)
    {
        if (target.TextBlock is { } block)
        {
            if (block.SelectionStart != block.SelectionEnd)
            {
                block.ClearSelection();
            }
        }
        else if (target.Markdown is { } view)
        {
            if (!view.Selection.IsEmpty)
            {
                view.Selection.Clear();
            }
        }
    }

    private static void SelectEntireTarget(SelectableTarget target)
    {
        if (target.TextBlock is { } block)
        {
            var len = block.Text?.Length ?? 0;
            block.SelectionStart = 0;
            block.SelectionEnd = len;
        }
        else if (target.Markdown is { } view)
        {
            if (TryGetMarkdownStartPoint(view) is { } start && TryGetMarkdownEndPoint(view) is { } end)
            {
                view.Selection.Set(start, end);
            }
            else
            {
                view.SelectionController.SelectAll();
            }
        }
    }

    private static void ApplySelectionRange(List<SelectableTarget> targets, TimelinePosition anchor, TimelinePosition active)
    {
        var isForward = anchor.CompareTo(active) <= 0;
        var (start, end) = isForward ? (anchor, active) : (active, anchor);

        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            if (i < start.TargetIndex || i > end.TargetIndex)
            {
                ClearTargetSelection(target);
                continue;
            }

            if (start.TargetIndex == end.TargetIndex)
            {
                ApplyWithinTarget(target, start, end);
                continue;
            }

            if (i == start.TargetIndex)
            {
                if (target.TextBlock is { } block)
                {
                    var len = block.Text?.Length ?? 0;
                    block.SelectionStart = Math.Clamp(start.TextOffset, 0, len);
                    block.SelectionEnd = len;
                }
                else if (target.Markdown is { } view
                    && start.MarkdownPoint is { } startPt
                    && TryGetMarkdownEndPoint(view) is { } endPt)
                {
                    // Preserve true drag direction so MarkdownView.Selection.Anchor stays at the mouse-down point.
                    if (isForward) view.Selection.Set(startPt, endPt);
                    else view.Selection.Set(endPt, startPt);
                }
            }
            else if (i == end.TargetIndex)
            {
                if (target.TextBlock is { } block)
                {
                    var len = block.Text?.Length ?? 0;
                    block.SelectionStart = 0;
                    block.SelectionEnd = Math.Clamp(end.TextOffset, 0, len);
                }
                else if (target.Markdown is { } view
                    && TryGetMarkdownStartPoint(view) is { } startPt
                    && end.MarkdownPoint is { } endPt)
                {
                    if (isForward) view.Selection.Set(startPt, endPt);
                    else view.Selection.Set(endPt, startPt);
                }
            }
            else
            {
                SelectEntireTarget(target);
            }
        }
    }

    private static void ApplyWithinTarget(SelectableTarget target, TimelinePosition start, TimelinePosition end)
    {
        if (target.TextBlock is { } block)
        {
            var len = block.Text?.Length ?? 0;
            block.SelectionStart = Math.Clamp(start.TextOffset, 0, len);
            block.SelectionEnd = Math.Clamp(end.TextOffset, 0, len);
        }
        else if (target.Markdown is { } view && start.MarkdownPoint is { } s && end.MarkdownPoint is { } e)
        {
            view.Selection.Set(s, e);
        }
    }

    private static TimelinePosition? CaptureCurrentAnchor(SelectableTarget origin, int targetIndex)
    {
        if (origin.TextBlock is { } block)
        {
            return new TimelinePosition(targetIndex, Math.Clamp(block.SelectionStart, 0, block.Text?.Length ?? 0), null);
        }
        if (origin.Markdown is { } view && view.Selection.Anchor is { } anchor)
        {
            return new TimelinePosition(targetIndex, 0, anchor);
        }
        return null;
    }

    private TimelinePosition? HitTestTimeline(
        Point timelinePoint,
        List<SelectableTarget> targets,
        int preferTargetIndex,
        TimelinePosition? anchor)
    {
        if (targets.Count == 0) return null;

        if (preferTargetIndex >= 0 && preferTargetIndex < targets.Count)
        {
            var preferred = HitTestTarget(targets[preferTargetIndex], preferTargetIndex, timelinePoint);
            if (preferred is not null) return preferred;
        }

        // First check targets whose vertical band contains timelinePoint.Y (supports dragging cleanly across
        // right-aligned user bubbles and full-width assistant replies).
        var bestBandIndex = -1;
        var bestBandHorizDist = double.MaxValue;
        var rects = new Rect[targets.Count];
        var hasRect = new bool[targets.Count];

        for (var i = 0; i < targets.Count; i++)
        {
            if (!TryGetTargetRect(targets[i].Control, out var rect)) continue;
            rects[i] = rect;
            hasRect[i] = true;

            if (timelinePoint.Y >= rect.Top && timelinePoint.Y <= rect.Bottom)
            {
                var horizDist = timelinePoint.X < rect.Left
                    ? rect.Left - timelinePoint.X
                    : timelinePoint.X > rect.Right
                        ? timelinePoint.X - rect.Right
                        : 0.0;
                if (horizDist < bestBandHorizDist)
                {
                    bestBandHorizDist = horizDist;
                    bestBandIndex = i;
                }
            }
        }

        if (bestBandIndex >= 0)
        {
            return HitTestTarget(targets[bestBandIndex], bestBandIndex, timelinePoint);
        }

        // Pointer is in a vertical gap above, below, or between targets.
        var lastAbove = -1;
        var firstBelow = -1;
        for (var i = 0; i < targets.Count; i++)
        {
            if (!hasRect[i]) continue;
            if (rects[i].Bottom < timelinePoint.Y)
            {
                lastAbove = i;
            }
            else if (rects[i].Top > timelinePoint.Y && firstBelow < 0)
            {
                firstBelow = i;
            }
        }

        if (lastAbove < 0 && firstBelow >= 0)
        {
            return MakeStartPosition(targets[firstBelow], firstBelow);
        }
        if (firstBelow < 0 && lastAbove >= 0)
        {
            return MakeEndPosition(targets[lastAbove], lastAbove);
        }
        if (lastAbove >= 0 && firstBelow >= 0)
        {
            // When dragging downward, stop at the end of the upper message until entering the lower message;
            // when dragging upward, stop at the start of the lower message until entering the upper message.
            if (anchor is { } a && a.TargetIndex >= firstBelow)
            {
                return MakeStartPosition(targets[firstBelow], firstBelow);
            }
            return MakeEndPosition(targets[lastAbove], lastAbove);
        }

        return null;
    }

    private TimelinePosition? HitTestTarget(SelectableTarget target, int targetIndex, Point timelinePoint)
    {
        if (target.TextBlock is { } block)
        {
            var offset = HitTestTextBlockOffset(block, timelinePoint);
            return new TimelinePosition(targetIndex, offset, null);
        }

        if (target.Markdown is { } view)
        {
            var mdPoint = HitTestMarkdownPoint(view, timelinePoint);
            return mdPoint is { } pt ? new TimelinePosition(targetIndex, 0, pt) : null;
        }

        return null;
    }

    private int HitTestTextBlockOffset(SelectableTextBlock block, Point timelinePoint)
    {
        var text = block.Text ?? "";
        if (text.Length == 0) return 0;

        var local = this.TranslatePoint(timelinePoint, block) ?? new Point(0, 0);
        if (local.Y < 0) return 0;
        if (local.Y > block.Bounds.Height) return text.Length;

        var x = Math.Clamp(local.X - block.Padding.Left, 0, Math.Max(0, block.Bounds.Width - block.Padding.Left - block.Padding.Right));
        var y = Math.Clamp(local.Y - block.Padding.Top, 0, Math.Max(0, block.Bounds.Height - block.Padding.Top - block.Padding.Bottom));
        var hit = block.TextLayout.HitTestPoint(new Point(x, y));
        return Math.Clamp(hit.TextPosition + (hit.IsTrailing ? 1 : 0), 0, text.Length);
    }

    private TextPoint? HitTestMarkdownPoint(MarkdownView view, Point timelinePoint)
    {
        var host = (ISelectionHost)view;
        ISelectableSegment? hitSeg = null;
        ISelectableSegment? firstSeg = null;
        ISelectableSegment? lastSeg = null;
        ISelectableSegment? nearestAbove = null;
        ISelectableSegment? nearestBelow = null;
        var bestAboveBottom = double.NegativeInfinity;
        var bestBelowTop = double.PositiveInfinity;
        var bestBandHorizDist = double.MaxValue;

        foreach (var seg in host.RealizedSegments())
        {
            firstSeg ??= seg;
            lastSeg = seg;

            if (!TryGetTargetRect(seg.View, out var rect)) continue;

            if (timelinePoint.Y >= rect.Top && timelinePoint.Y <= rect.Bottom)
            {
                var horizDist = timelinePoint.X < rect.Left
                    ? rect.Left - timelinePoint.X
                    : timelinePoint.X > rect.Right
                        ? timelinePoint.X - rect.Right
                        : 0.0;
                if (horizDist < bestBandHorizDist)
                {
                    bestBandHorizDist = horizDist;
                    hitSeg = seg;
                }
            }
            else if (rect.Bottom < timelinePoint.Y && rect.Bottom > bestAboveBottom)
            {
                bestAboveBottom = rect.Bottom;
                nearestAbove = seg;
            }
            else if (rect.Top > timelinePoint.Y && rect.Top < bestBelowTop)
            {
                bestBelowTop = rect.Top;
                nearestBelow = seg;
            }
        }

        if (hitSeg is not null)
        {
            var local = this.TranslatePoint(timelinePoint, hitSeg.View) ?? new Point(0, 0);
            var clamped = new Point(
                Math.Clamp(local.X, 0, Math.Max(0, hitSeg.View.Bounds.Width)),
                Math.Clamp(local.Y, 0, Math.Max(0, hitSeg.View.Bounds.Height)));
            var offset = Math.Clamp(hitSeg.HitTest(clamped), 0, hitSeg.Text.Length);
            return hitSeg.Key.At(offset);
        }

        if (nearestAbove is not null) return nearestAbove.Key.At(nearestAbove.Text.Length);
        if (nearestBelow is not null) return nearestBelow.Key.At(0);
        if (firstSeg is not null && TryGetTargetRect(view, out var viewRect))
        {
            return timelinePoint.Y <= viewRect.Top
                ? TryGetMarkdownStartPoint(view) ?? firstSeg.Key.At(0)
                : TryGetMarkdownEndPoint(view) ?? lastSeg!.Key.At(lastSeg.Text.Length);
        }

        return TryGetMarkdownStartPoint(view);
    }

    private bool TryGetTargetRect(Visual control, out Rect rect)
    {
        var origin = control.TranslatePoint(new Point(0, 0), this);
        if (origin is not { } topLeft)
        {
            rect = default;
            return false;
        }
        rect = new Rect(topLeft, control.Bounds.Size);
        return true;
    }

    private static TimelinePosition? MakeStartPosition(SelectableTarget target, int index) =>
        target.TextBlock is not null
            ? new TimelinePosition(index, 0, null)
            : target.Markdown is { } view && TryGetMarkdownStartPoint(view) is { } pt
                ? new TimelinePosition(index, 0, pt)
                : null;

    private static TimelinePosition? MakeEndPosition(SelectableTarget target, int index) =>
        target.TextBlock is { } block
            ? new TimelinePosition(index, block.Text?.Length ?? 0, null)
            : target.Markdown is { } view && TryGetMarkdownEndPoint(view) is { } pt
                ? new TimelinePosition(index, 0, pt)
                : null;

    private static TextPoint? TryGetMarkdownStartPoint(MarkdownView view)
    {
        var snapshot = view.Snapshot;
        if (snapshot is null || snapshot.Count == 0) return null;
        foreach (var block in snapshot.Blocks)
        {
            var segs = BlockText.Segments(block);
            if (segs.Count > 0)
            {
                return new TextPoint(0, block.Key, 0, 0);
            }
        }
        return null;
    }

    private static TextPoint? TryGetMarkdownEndPoint(MarkdownView view)
    {
        var snapshot = view.Snapshot;
        if (snapshot is null || snapshot.Count == 0) return null;
        TextPoint? last = null;
        foreach (var block in snapshot.Blocks)
        {
            var segs = BlockText.Segments(block);
            if (segs.Count > 0)
            {
                last = new TextPoint(0, block.Key, segs.Count - 1, segs[^1].Length);
            }
        }
        return last;
    }

    /// <summary>Finds word boundaries around <paramref name="offset"/> for double-click word selection.</summary>
    internal static (int Start, int End) FindWordBounds(string text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        var index = Math.Clamp(offset, 0, text.Length - 1);
        if (offset == text.Length && index > 0 && char.IsWhiteSpace(text[index]) && !char.IsWhiteSpace(text[index - 1]))
        {
            index--;
        }

        var kind = ClassifyWordChar(text[index]);
        var start = index;
        while (start > 0 && ClassifyWordChar(text[start - 1]) == kind) start--;
        var end = index + 1;
        while (end < text.Length && ClassifyWordChar(text[end]) == kind) end++;
        return (start, end);
    }

    /// <summary>Finds newline-delimited paragraph boundaries around <paramref name="offset"/> for triple-click selection.</summary>
    internal static (int Start, int End) FindParagraphBounds(string text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        var index = Math.Clamp(offset, 0, text.Length - 1);
        if (text[index] == '\n' && index > 0 && text[index - 1] != '\n')
        {
            index--;
        }

        var start = index;
        while (start > 0 && text[start - 1] != '\n') start--;
        var end = index;
        while (end < text.Length && text[end] != '\n') end++;
        return (start, end);
    }

    private static int ClassifyWordChar(char ch)
    {
        if (char.IsWhiteSpace(ch)) return 0;
        if (IsCjkChar(ch)) return 2;
        if (char.IsLetterOrDigit(ch) || ch == '_') return 1;
        return 3;
    }

    private static bool IsCjkChar(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u3040' and <= '\u30FF')
            or (>= '\uAC00' and <= '\uD7AF');

    private void OnQuoteSelectionClick(object? sender, RoutedEventArgs e) => RunSelectionCommand(QuoteSelectionCommand);

    private void OnSideQuestSelectionClick(object? sender, RoutedEventArgs e) => RunSelectionCommand(SideQuestSelectionCommand);

    private void RunSelectionCommand(ICommand? command)
    {
        // Clicking away clears the selection in the control, so the text was taken when the bar appeared.
        var text = _selectionText;
        HideSelectionBar();
        if (command is not null && text is not null && command.CanExecute(text)) command.Execute(text);
    }

    /// <summary>Shortcuts while the bar is up: quote reply ⌘⇧R, new session ⌘⇧N (Ctrl on Windows and Linux).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !SelectionBar.IsVisible) return;

        if (e.Key == Key.Escape)
        {
            HideSelectionBar();
            return;
        }

        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != (modifier | KeyModifiers.Shift)) return;
        var command = e.Key switch
        {
            Key.R when QuoteSelectionButton.IsVisible => QuoteSelectionCommand,
            Key.N when SideQuestSelectionButton.IsVisible => SideQuestSelectionCommand,
            _ => null,
        };
        if (command is null) return;
        e.Handled = true;
        RunSelectionCommand(command);
    }
}
