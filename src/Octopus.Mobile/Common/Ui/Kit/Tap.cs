using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>Anything that can be tapped and brings its own look: a card, a chip, a row. Its content lies in one grid cell.</summary>
public sealed partial class Tap : Component
{
    public Action<PointerEvent>? OnClick { get; set; }
    public bool Disabled { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }
    public Ref<Element>? Ref { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var button = new Button
        {
            Disabled = Disabled,
            AriaLabel = Label,
            Children = Children ?? [],
            OnPointerDown = KitParts.PreserveFocusOnPointerDown,
            OnClick = OnClick is null ? null : e =>
            {
                KitParts.CommitActiveComposition(e);
                OnClick(e);
            },
        }.With("tap", Class, Name, Style);
        if (Ref is not null) button.Ref = Ref;
        return button;
    }
}
