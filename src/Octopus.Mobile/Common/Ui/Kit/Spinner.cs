using AwA.Arc;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A turning ring; it only turns while it is shown.</summary>
public sealed partial class Spinner : Component
{
    public double? Size { get; set; }
    public string? Color { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override Node Build()
    {
        var style = (Size is { } size ? FormattableString.Invariant($"width: {size}px; height: {size}px;") : "")
            + (string.IsNullOrEmpty(Color) ? "" : $" color: {Color};") + (Style is null ? "" : " " + Style);
        return KitParts.Icon(ArcIcons.LoaderCircle, "").With("glyph spinner", Class, Name, style);
    }
}
