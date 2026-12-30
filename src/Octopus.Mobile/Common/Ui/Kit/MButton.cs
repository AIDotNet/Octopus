using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>How much a button stands out.</summary>
public enum MVariant
{
    Plain,
    Tinted,
    Filled,
}

/// <summary>A 44 px button: filled (the main action), tinted, or plain (text only).</summary>
public sealed partial class MButton : Component
{
    public MVariant Variant { get; set; } = MVariant.Filled;
    public string? Text { get; set; }
    public bool IsDestructive { get; set; }
    public bool Disabled { get; set; }
    public Action<PointerEvent>? OnClick { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }
    public Ref<Element>? Ref { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var content = KitParts.Copy(Children);
        if (!string.IsNullOrEmpty(Text)) content.Add(KitParts.Label(Text, "m-btn-text"));
        var button = new Button
        {
            Disabled = Disabled,
            AriaLabel = Label,
            Children = content,
            OnPointerDown = KitParts.PreserveFocusOnPointerDown,
            OnClick = e =>
            {
                KitParts.CommitActiveComposition(e);
                AwA.Arc.Mobile.Haptics.Trigger(AwA.Arc.Mobile.HapticKind.Light);
                OnClick?.Invoke(e);
            },
        }.With(Variant switch
        {
            MVariant.Tinted => "tap m-btn tinted",
            MVariant.Plain => "tap m-btn plain",
            _ => "tap m-btn filled",
        } + (IsDestructive ? " destructive" : ""), Class, Name, Style);
        if (Ref is not null) button.Ref = Ref;
        return button;
    }
}
