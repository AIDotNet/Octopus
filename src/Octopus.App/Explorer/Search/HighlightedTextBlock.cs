using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.Explorer.Search;

/// <summary>A line of text with one stretch in bold on the accent tint: the part of a line that matched the search.</summary>
public sealed class HighlightedTextBlock : TextBlock
{
    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, string?>(nameof(SourceText));

    public static readonly StyledProperty<int> HighlightStartProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, int>(nameof(HighlightStart));

    public static readonly StyledProperty<int> HighlightLengthProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, int>(nameof(HighlightLength));

    private bool _dirty;
    private IDisposable? _foregroundBinding;
    private IDisposable? _backgroundBinding;

    static HighlightedTextBlock()
    {
        SourceTextProperty.Changed.AddClassHandler<HighlightedTextBlock>((b, _) => b.MarkDirty());
        HighlightStartProperty.Changed.AddClassHandler<HighlightedTextBlock>((b, _) => b.MarkDirty());
        HighlightLengthProperty.Changed.AddClassHandler<HighlightedTextBlock>((b, _) => b.MarkDirty());
    }

    public string? SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public int HighlightStart
    {
        get => GetValue(HighlightStartProperty);
        set => SetValue(HighlightStartProperty, value);
    }

    public int HighlightLength
    {
        get => GetValue(HighlightLengthProperty);
        set => SetValue(HighlightLengthProperty, value);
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
        ClearTokenBindings();
        _dirty = true;
    }

    private void MarkDirty()
    {
        if (_dirty) return;
        _dirty = true;
        InvalidateMeasure();
    }

    private void ClearTokenBindings()
    {
        _foregroundBinding?.Dispose();
        _foregroundBinding = null;
        _backgroundBinding?.Dispose();
        _backgroundBinding = null;
    }

    private void Rebuild()
    {
        ClearTokenBindings();
        var text = SourceText ?? "";
        Inlines?.Clear();
        var start = Math.Clamp(HighlightStart, 0, text.Length);
        var length = Math.Clamp(HighlightLength, 0, text.Length - start);
        if (length == 0)
        {
            Text = text;
            return;
        }
        Text = null;
        Inlines ??= new InlineCollection();
        if (start > 0) Inlines.Add(new Run(text[..start]));
        var match = new Run(text.Substring(start, length)) { FontWeight = FontWeight.SemiBold };
        _foregroundBinding = ArcTokens.Bind(match, TextElement.ForegroundProperty, ArcDesignTokenKind.Foreground);
        _backgroundBinding = ArcTokens.Bind(match, TextElement.BackgroundProperty, ArcDesignTokenKind.AccentSubtle);
        Inlines.Add(match);
        if (start + length < text.Length) Inlines.Add(new Run(text[(start + length)..]));
    }
}
