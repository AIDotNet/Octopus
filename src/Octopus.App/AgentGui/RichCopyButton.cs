using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.App.Common;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>Clipboard format mode used by <see cref="RichCopyButton"/>.</summary>
public enum RichCopyFormat
{
    /// <summary>Writes semantic HTML parsed from Markdown alongside raw Markdown plain text.</summary>
    Markdown,

    /// <summary>Writes clean paragraph/break HTML alongside plain text (e.g. user message bubbles).</summary>
    PlainText,

    /// <summary>Writes plain text only without HTML ("Copy as Markdown" raw source mode).</summary>
    RawMarkdown,
}

/// <summary>
/// Icon-only ghost copy button matching <see cref="CopyButton"/> visually while writing dual-format
/// (rich HTML + plain text) clipboard payloads via <see cref="RichClipboardWriter"/> (#206, #207).
/// </summary>
public sealed class RichCopyButton : TKCode.Arc.Button
{
    private static readonly TimeSpan ResetDelay = TimeSpan.FromMilliseconds(1600);

    public static readonly StyledProperty<string?> ValueProperty =
        AvaloniaProperty.Register<RichCopyButton, string?>(nameof(Value));

    public static readonly StyledProperty<RichCopyFormat> FormatProperty =
        AvaloniaProperty.Register<RichCopyButton, RichCopyFormat>(nameof(Format), RichCopyFormat.Markdown);

    public static readonly StyledProperty<LucideIconKind> IconKindProperty =
        AvaloniaProperty.Register<RichCopyButton, LucideIconKind>(nameof(IconKind), LucideIconKind.Copy);

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<RichCopyButton, double>(nameof(IconSize), 11.5);

    private readonly LucideIcon _icon;
    private DispatcherTimer? _resetTimer;

    protected override Type StyleKeyOverride => typeof(TKCode.Arc.Button);

    static RichCopyButton()
    {
        IconKindProperty.Changed.AddClassHandler<RichCopyButton>((b, _) => b.UpdateIcon(copied: false));
        IconSizeProperty.Changed.AddClassHandler<RichCopyButton>((b, e) => b._icon.Size = e.GetNewValue<double>());
    }

    public RichCopyButton()
    {
        Classes.Add("icon");
        Variant = ButtonVariant.Ghost;
        _icon = new LucideIcon { Kind = IconKind, Size = IconSize };
        Content = _icon;
    }

    /// <summary>Text or Markdown source copied when clicked.</summary>
    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>How <see cref="Value"/> is written to the clipboard.</summary>
    public RichCopyFormat Format
    {
        get => GetValue(FormatProperty);
        set => SetValue(FormatProperty, value);
    }

    /// <summary>Idle icon shown before the checkmark confirmation.</summary>
    public LucideIconKind IconKind
    {
        get => GetValue(IconKindProperty);
        set => SetValue(IconKindProperty, value);
    }

    /// <summary>Icon pixel size.</summary>
    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    /// <summary>Raised after the value has been written to the clipboard.</summary>
    public event EventHandler? Copied;

    protected override void OnClick()
    {
        base.OnClick();
        _ = CopyAsync();
    }

    internal async Task<bool> CopyAsync()
    {
        var text = Value;
        if (string.IsNullOrEmpty(text)) return false;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;

        switch (Format)
        {
            case RichCopyFormat.Markdown:
                await RichClipboardWriter.WriteAsync(clipboard, MarkdownRichHtml.FromMarkdown(text));
                break;
            case RichCopyFormat.PlainText:
                await RichClipboardWriter.WriteAsync(clipboard, MarkdownRichHtml.FromPlainText(text));
                break;
            case RichCopyFormat.RawMarkdown:
                await RichClipboardWriter.WritePlainTextAsync(clipboard, text);
                break;
        }

        ShowCopiedFeedback();
        Copied?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void ShowCopiedFeedback()
    {
        UpdateIcon(copied: true);
        _resetTimer ??= new DispatcherTimer { Interval = ResetDelay };
        _resetTimer.Tick -= OnResetTick;
        _resetTimer.Tick += OnResetTick;
        _resetTimer.Stop();
        _resetTimer.Start();
    }

    private void OnResetTick(object? sender, EventArgs e)
    {
        _resetTimer?.Stop();
        UpdateIcon(copied: false);
    }

    private void UpdateIcon(bool copied)
    {
        _icon.Kind = copied ? LucideIconKind.Check : IconKind;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_resetTimer is not null)
        {
            _resetTimer.Stop();
            _resetTimer.Tick -= OnResetTick;
        }
        UpdateIcon(copied: false);
    }
}
