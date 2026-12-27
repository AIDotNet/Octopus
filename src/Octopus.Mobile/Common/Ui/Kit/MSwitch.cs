using AwA.Arc.Mobile;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>An on/off switch, 51 × 31 in a 44 px high target.</summary>
public sealed partial class MSwitch : Component
{
    public bool Checked { get; set; }
    public Action<bool>? CheckedChanged { get; set; }
    public bool Disabled { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }

    protected override Node Build()
    {
        var on = Checked;
        var button = new Button
        {
            Disabled = Disabled,
            Role = Role.Switch,
            AriaLabel = Label,
            Children = [new Div { Class = "m-switch-track", Children = [new Div { Class = "m-switch-thumb" }] }],
            OnPointerDown = KitParts.PreserveFocusOnPointerDown,
            OnClick = e =>
            {
                KitParts.CommitActiveComposition(e);
                Haptics.Trigger(HapticKind.Selection);
                CheckedChanged?.Invoke(!on);
            },
        }.With(on ? "tap m-switch on" : "tap m-switch", Class, Name, Style);
        button.Attributes["aria-checked"] = on ? "true" : "false";
        return button;
    }
}
