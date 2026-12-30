using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A round 44 px button with only an icon; <see cref="Label"/> names it for screen readers.</summary>
public sealed partial class MIconButton : Component
{
    public SvgDocument? Icon { get; set; }
    public MVariant Variant { get; set; } = MVariant.Plain;
    public bool Spinning { get; set; }
    public bool Disabled { get; set; }
    public Action<PointerEvent>? OnClick { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }

    protected override Node Build() => new Button
    {
        Disabled = Disabled,
        AriaLabel = Label,
        Children = Icon is null ? [] : [KitParts.Icon(Icon, Spinning ? "m-icon spinner" : "m-icon")],
        OnPointerDown = KitParts.PreserveFocusOnPointerDown,
        OnClick = e =>
        {
            KitParts.CommitActiveComposition(e);
            AwA.Arc.Mobile.Haptics.Trigger(AwA.Arc.Mobile.HapticKind.Light);
            OnClick?.Invoke(e);
        },
    }.With(Variant switch
    {
        MVariant.Tinted => "tap m-iconbtn tinted",
        MVariant.Filled => "tap m-iconbtn filled",
        _ => "tap m-iconbtn",
    }, Class, Name, Style);
}
