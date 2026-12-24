using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A line icon of <see cref="Size"/> px (16 unless a style rule says otherwise) in the text color, or in <see cref="Color"/> (a CSS color).</summary>
public sealed partial class Glyph : Component
{
    public SvgDocument? Icon { get; set; }
    public double? Size { get; set; }
    public string? Color { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override Node Build()
    {
        if (Icon is null) return new Fragment();
        var style = (Size is { } size ? FormattableString.Invariant($"width: {size}px; height: {size}px;") : "")
            + (string.IsNullOrEmpty(Color) ? "" : $" color: {Color};") + (Style is null ? "" : " " + Style);
        return KitParts.Icon(Icon, "").With("glyph", Class, Name, style);
    }
}
