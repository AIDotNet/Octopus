using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Input = AwAUI.UI.Input;
using TextArea = AwAUI.UI.TextArea;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A 44 px single line text field; while it is being typed in, a cross clears it.</summary>
public sealed partial class MTextField : Component
{
    private readonly State<bool> _focused = new(false);
    private readonly Ref<Element> _input = new();

    public string? Value { get; set; }
    public Action<string>? ValueChanged { get; set; }
    public string? Placeholder { get; set; }
    public SvgDocument? Icon { get; set; }

    /// <summary>The HTML input type: text, password, email, url, number.</summary>
    public string? InputType { get; set; }

    public string? InputMode { get; set; }
    public string? AutoCapitalize { get; set; }
    public bool IsSensitive { get; set; }
    public int MaxLength { get; set; }
    public bool ShowClearButton { get; set; } = true;
    public bool Disabled { get; set; }
    public bool ReadOnly { get; set; }
    public Action? OnSubmit { get; set; }
    public Action<bool>? FocusChanged { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }
    public Ref<Element>? Ref { get; set; }

    protected override Node Build()
    {
        var parts = new NodeList();
        if (Icon is not null) parts.Add(KitParts.Icon(Icon, "m-field-icon"));
        parts.Add(new Input
        {
            Class = "m-field-input",
            Value = Value ?? "",
            Placeholder = Placeholder,
            InputType = InputType,
            InputMode = InputMode,
            AutoCapitalize = AutoCapitalize ?? (IsSensitive ? "off" : null),
            AutoCorrect = IsSensitive ? "off" : null,
            ShowSuggestions = !IsSensitive,
            IsSensitive = IsSensitive,
            AriaLabel = Label ?? Placeholder,
            Disabled = Disabled,
            ReadOnly = ReadOnly,
            Ref = Ref ?? _input,
            OnInput = OnInput,
            OnSubmit = _ => OnSubmit?.Invoke(),
            OnFocus = _ => SetFocused(true),
            OnBlur = _ => SetFocused(false),
        });
        if (ShowClearButton && !ReadOnly && !Disabled && _focused.Value && !string.IsNullOrEmpty(Value))
        {
            parts.Add(new Button
            {
                Class = "tap m-field-clear",
                AriaLabel = Localization.MobileLangResources.Get(Localization.MobileLangResourceKind.ClearText),
                // Not a click: the press must not take the focus (and with it the keyboard) from the field.
                OnPointerDown = e =>
                {
                    e.PreventDefault();
                    ValueChanged?.Invoke("");
                },
                Children = [KitParts.Icon(ArcIcons.CircleX, "m-field-icon")],
            });
        }
        return new Div { Children = parts, OnClick = _ => MobileInput.Focus((Ref ?? _input).Current) }
            .With(Disabled ? "m-field disabled" : "m-field", Class, Name, Style);
    }

    private void OnInput(InputEvent e)
    {
        ValueChanged?.Invoke(MaxLength > 0 && e.Value.Length > MaxLength ? e.Value[..MaxLength] : e.Value);
        // What was typed may have been refused: then the value is as before, and only this build takes it out of the field again.
        Invalidate();
    }

    private void SetFocused(bool focused)
    {
        _focused.Value = focused;
        FocusChanged?.Invoke(focused);
    }
}

/// <summary>A text field for several lines that grows with its text up to the height its style allows.</summary>
public sealed partial class MTextArea : Component
{
    private readonly Ref<Element> _input = new();

    public string? Value { get; set; }
    public Action<string>? ValueChanged { get; set; }
    public string? Placeholder { get; set; }
    public int MinLines { get; set; } = 1;
    public bool Disabled { get; set; }
    public bool ReadOnly { get; set; }

    /// <summary>False: long lines run on and scroll sideways (a file being edited).</summary>
    public bool Wrap { get; set; } = true;

    public IReadOnlyList<InputHighlightSpan>? HighlightSpans { get; set; }

    /// <summary>Gets the position of the caret (the end of a selection) whenever it moves.</summary>
    public Action<int>? CaretChanged { get; set; }

    /// <summary>Gets start and end of what is selected.</summary>
    public Action<int, int>? SelectionChanged { get; set; }

    public Action<KeyEvent>? OnKeyDown { get; set; }
    public Action<ClipboardEvent>? OnPaste { get; set; }
    public Action<bool>? FocusChanged { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }
    public Ref<Element>? Ref { get; set; }

    protected override Node Build() => new Div
    {
        OnClick = _ => MobileInput.Focus((Ref ?? _input).Current),
        Children =
        [
            new TextArea
            {
                Class = Wrap ? "m-area-input" : "m-area-input nowrap",
                Style = FormattableString.Invariant($"min-height: {Math.Max(1, MinLines)}lh;"),
                Value = Value ?? "",
                Placeholder = Placeholder,
                AriaLabel = Label ?? Placeholder,
                Disabled = Disabled,
                ReadOnly = ReadOnly,
                HighlightSpans = HighlightSpans,
                Ref = Ref ?? _input,
                OnInput = e => ValueChanged?.Invoke(e.Value),
                OnSelectionChange = CaretChanged is null && SelectionChanged is null
                    ? null
                    : e =>
                    {
                        CaretChanged?.Invoke(e.SelectionEnd);
                        SelectionChanged?.Invoke(e.SelectionStart, e.SelectionEnd);
                    },
                OnKeyDown = OnKeyDown,
                OnPaste = OnPaste,
                OnFocus = _ => FocusChanged?.Invoke(true),
                OnBlur = _ => FocusChanged?.Invoke(false),
            },
        ],
    }.With(Disabled ? "m-area disabled" : "m-area", Class, Name, Style);
}

internal static class MobileInput
{
    public static void Focus(Element? element)
    {
        // Dismissing the IME can leave its editable client focused, so Focus alone will do nothing.
        if (element is InputElement { IsFocused: true, ReadOnly: false, IsDisabled: false })
        {
            element.Root?.Input.TextInputMethod?.Show();
            return;
        }

        element?.Focus();
    }
}
