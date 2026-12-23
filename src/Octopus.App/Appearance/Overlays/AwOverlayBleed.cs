using System.Globalization;
using AwAUI;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Room an overlay needs outside the card it decorates. AwAUI repaints and culls by an element's own box, so anything drawn
/// past it is cut off or left behind; the surface is therefore laid out larger and the drawing uses the card inside it.
/// </summary>
internal readonly record struct AwOverlayBleed(float Top, float Side)
{
    /// <summary>Inline style that extends an <c>octopus-overlay-layer</c> beyond its host by this much.</summary>
    public string Style => string.Create(
        CultureInfo.InvariantCulture,
        $"top: {-Top:0.##}px; left: {-Side:0.##}px; right: auto; bottom: auto; width: calc(100% + {Side * 2f:0.##}px); height: calc(100% + {Top + Side:0.##}px);");

    /// <summary>The host's own box inside the enlarged surface.</summary>
    public Rect HostRect(Rect surface) => new(
        surface.X + Side,
        surface.Y + Top,
        MathF.Max(0f, surface.Width - (Side * 2f)),
        MathF.Max(0f, surface.Height - Top - Side));
}
