using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Octopus.App.Common.Mentions;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.AgentGui;

/// <summary>
/// <see cref="SelectableTextBlock"/> for timeline messages that preserves its visual selection across focus
/// transitions (cross-message drag selection, opening Arc's <see cref="TKCode.Arc.MenuSurface"/> context menu,
/// or focusing the timeline for <c>⌘C</c>/<c>Ctrl+C</c>), matching <see cref="StreamMark.Avalonia.MarkdownView"/>.
/// <see cref="AgentTimelineView"/> clears selections explicitly whenever a new click or selection starts elsewhere.
/// </summary>
public sealed class TimelineSelectableTextBlock : SelectableTextBlock
{
    /// <summary>Text shown with <see cref="MentionSpans"/> highlighted; use instead of <c>Text</c> when spans are bound.</summary>
    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<TimelineSelectableTextBlock, string?>(nameof(SourceText));

    public static readonly StyledProperty<IReadOnlyList<MentionSpan>?> MentionSpansProperty =
        AvaloniaProperty.Register<TimelineSelectableTextBlock, IReadOnlyList<MentionSpan>?>(nameof(MentionSpans));

    private bool _dirty;
    private List<IDisposable>? _tokenBindings;

    static TimelineSelectableTextBlock()
    {
        SourceTextProperty.Changed.AddClassHandler<TimelineSelectableTextBlock>((b, _) => b.MarkDirty());
        MentionSpansProperty.Changed.AddClassHandler<TimelineSelectableTextBlock>((b, _) => b.MarkDirty());
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public string? SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public IReadOnlyList<MentionSpan>? MentionSpans
    {
        get => GetValue(MentionSpansProperty);
        set => SetValue(MentionSpansProperty, value);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        var start = SelectionStart;
        var end = SelectionEnd;
        base.OnLostFocus(e);
        if (start != end && SelectionStart == SelectionEnd)
        {
            SelectionStart = start;
            SelectionEnd = end;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_dirty)
        {
            _dirty = false;
            Rebuild();
        }
        return base.MeasureOverride(availableSize);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_tokenBindings is null) return;
        ClearTokenBindings();
        // Theme bindings were dropped with the runs' subscriptions; rebuild them on the next measure.
        _dirty = true;
    }

    // Deferred to measure so a text change and its new spans (two property notifications) rebuild the runs once.
    private void MarkDirty()
    {
        if (_dirty) return;
        _dirty = true;
        InvalidateMeasure();
    }

    private void ClearTokenBindings()
    {
        if (_tokenBindings is null) return;
        foreach (var binding in _tokenBindings)
        {
            binding.Dispose();
        }
        _tokenBindings = null;
    }

    private void Rebuild()
    {
        ClearTokenBindings();
        var text = SourceText ?? "";
        Inlines?.Clear();
        var spans = MentionSpans;
        if (spans is not { Count: > 0 })
        {
            Text = text;
            return;
        }

        // Built detached and assigned afterwards: adding runs to the hosted collection would clear Text, and the timeline's
        // cross-message selection reads Text for offsets. The runs concatenate to the same string, so offsets still match.
        var runs = new InlineCollection();
        var pos = 0;
        foreach (var span in spans)
        {
            // Spans are computed for the same text, but tolerate a stale list (text replaced before its spans).
            if (span.Start < pos || span.End > text.Length
                || string.CompareOrdinal(text, span.Start, span.Token.Text, 0, span.Length) != 0)
            {
                continue;
            }
            if (span.Start > pos) runs.Add(new Run(text[pos..span.Start]));
            var mention = new Run(text.Substring(span.Start, span.Length)) { FontWeight = FontWeight.Medium };
            (_tokenBindings ??= []).Add(ArcTokens.Bind(mention, TextElement.ForegroundProperty, ArcDesignTokenKind.AccentStrong));
            _tokenBindings.Add(ArcTokens.Bind(mention, TextElement.BackgroundProperty, ArcDesignTokenKind.AccentSubtle));
            runs.Add(mention);
            pos = span.End;
        }
        Text = text;
        if (_tokenBindings is null) return;
        if (pos < text.Length) runs.Add(new Run(text[pos..]));
        Inlines = runs;
    }
}
