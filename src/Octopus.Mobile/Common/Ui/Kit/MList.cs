using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A card of rows with an optional heading above and a note below.</summary>
public sealed partial class MListGroup : Component
{
    public string? Header { get; set; }
    public string? Footer { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var parts = new NodeList();
        if (!string.IsNullOrEmpty(Header)) parts.Add(KitParts.Label(Header, "m-group-header"));
        parts.Add(new Div { Class = "m-group-card", Children = Children ?? [] });
        if (!string.IsNullOrEmpty(Footer)) parts.Add(KitParts.Label(Footer, "m-group-footer"));
        return new Div { Children = parts }.With("m-group", Class, Name, Style);
    }
}

/// <summary>A row that can be tapped: an icon, what it says (a title or any content), and what stands at its end.</summary>
public sealed partial class MListItem : Component
{
    public SvgDocument? Icon { get; set; }
    public string? Text { get; set; }
    public string? Subtitle { get; set; }
    public bool ShowChevron { get; set; }
    public bool Disabled { get; set; }
    public Action<PointerEvent>? OnClick { get; set; }

    /// <summary>What the row is called when a finger is held on it (<see cref="HoldArea"/>).</summary>
    public string? HoldKey { get; set; }

    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public string? Label { get; set; }
    public NodeList? Leading { get; set; }
    public NodeList? Trailing { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var row = new NodeList();
        if (Leading is { Count: > 0 }) row.Add(new Div { Class = "m-item-leading", Children = Leading });
        else if (Icon is not null) row.Add(KitParts.Icon(Icon, "m-item-icon"));

        var body = KitParts.Copy(Children);
        if (!string.IsNullOrEmpty(Text)) body.Add(KitParts.Label(Text, "m-item-title"));
        if (!string.IsNullOrEmpty(Subtitle)) body.Add(KitParts.Label(Subtitle, "m-item-subtitle"));
        row.Add(new Div { Class = "m-item-body", Children = body });

        if (Trailing is { Count: > 0 }) row.Add(new Div { Class = "m-item-trailing", Children = Trailing });
        if (ShowChevron) row.Add(KitParts.Icon(ArcIcons.ChevronRight, "m-item-chevron"));
        row.Add(new Div { Class = "m-separator" });

        var item = new Button
        {
            Disabled = Disabled,
            AriaLabel = Label,
            Children = row,
            OnPointerDown = OnClick is null ? null : KitParts.PreserveFocusOnPointerDown,
            OnClick = OnClick is null ? null : e =>
            {
                KitParts.CommitActiveComposition(e);
                Haptics.Trigger(HapticKind.Selection);
                OnClick(e);
            },
        }.With("tap m-item", Class, Name, Style);
        if (HoldKey is not null) item.Attributes["data-hold"] = HoldKey;
        return item;
    }
}

/// <summary>A row that only holds something: text with a switch, a field, a progress bar.</summary>
public sealed partial class MListCell : Component
{
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var parts = new NodeList { new Div { Class = "m-cell-body", Children = Children ?? [] } };
        parts.Add(new Div { Class = "m-separator" });
        return new Div { Children = parts }.With("m-cell", Class, Name, Style);
    }
}
