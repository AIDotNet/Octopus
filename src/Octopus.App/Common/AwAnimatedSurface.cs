using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>Repaint requests from indicators that animate on a retained <see cref="DrawingSurface"/>.</summary>
internal static class AwAnimatedSurface
{
    /// <summary>
    /// Repaints the surface unless it is hidden. Tabs and projects in the background stay mounted under <c>display:none</c>, so
    /// their spinners keep ticking; asking for a repaint there would draw the whole window again for something nobody can see.
    /// A surface that is shown again is recorded afresh and picks up the current state by itself.
    /// </summary>
    public static void InvalidateIfRendered(this Ref<Element> surface)
    {
        if (surface.Current is DrawingSurfaceElement { IsRendered: true } element)
        {
            element.InvalidatePaint();
        }
    }
}
