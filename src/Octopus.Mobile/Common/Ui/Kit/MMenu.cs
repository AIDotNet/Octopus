using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A list that opens under a control, as wide as that; above it where there is no room below. It lies over the whole
/// page, so it is neither cut off by the sheet the control is in nor drags that along when it scrolls.
/// </summary>
public sealed partial class MMenu : MOverlay
{
    private const double Gap = 4;
    private const double Edge = 8;

    private readonly Ref<Element> _list = new();
    private bool _toSelected;

    public Ref<Element>? Anchor { get; set; }
    public double MaxHeight { get; set; } = 240;
    public NodeList? Children { get; set; }

    protected override string Kind => "menu";

    protected override TimeSpan ExitDuration => TimeSpan.FromMilliseconds(120);

    protected override Node BuildPanel()
    {
        if (!Open) _toSelected = true;
        UseEffect(ShowSelected, new object());
        return new Div
        {
            Ref = _list,
            Class = "m-menu-panel",
            Style = Place(),
            Children = Children ?? [],
        };
    }

    private string Place()
    {
        if (Anchor?.Current is not { Root: { } root } anchor) return "";
        var page = root.RootElement.BoundingRect;
        var field = anchor.BoundingRect;
        var below = page.Bottom - field.Bottom - Gap - Edge;
        var above = field.Top - page.Top - Gap - Edge;
        var isBelow = below >= Math.Min(MaxHeight, 160) || below >= above;
        var height = Math.Max(0, Math.Min(MaxHeight, isBelow ? below : above));
        var vertical = isBelow
            ? FormattableString.Invariant($"top: {field.Bottom - page.Top + Gap:0.#}px;")
            : FormattableString.Invariant($"bottom: {page.Bottom - field.Top + Gap:0.#}px;");
        return FormattableString.Invariant($"left: {field.Left - page.Left:0.#}px; width: {field.Width:0.#}px; max-height: {height:0.#}px; ") + vertical;
    }

    /// <summary>Opens at the choice that is made already.</summary>
    private Action? ShowSelected()
    {
        if (!_toSelected || !Open || _list.Current is not { } list) return null;
        _toSelected = false;
        foreach (var row in list.Children)
        {
            if (row.HasClass("selected")) list.ScrollController?.ScrollIntoView(row);
        }
        return null;
    }
}
