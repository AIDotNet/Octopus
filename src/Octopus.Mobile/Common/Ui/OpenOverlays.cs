using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Common.Ui;

/// <summary>Something open above a page that the system's back closes before it leaves the page.</summary>
public interface IOpenOverlay
{
    /// <summary>Closes it, unless it has to be answered; back stops at it either way.</summary>
    void DismissByBack();
}

/// <summary>
/// The sheets, dialogs and menus that are open now, in the order they opened. Pages that are covered stay mounted, so
/// an overlay counts for back only while the page it belongs to is the one on top. UI thread only.
/// </summary>
internal static class OpenOverlays
{
    private static readonly List<Component> Open = [];

    public static void Add(Component overlay)
    {
        if (!Open.Contains(overlay)) Open.Add(overlay);
    }

    public static void Remove(Component overlay) => Open.Remove(overlay);

    /// <summary>The overlay on <paramref name="page"/> that opened last.</summary>
    public static IOpenOverlay? TopOn(Component page)
    {
        for (var i = Open.Count - 1; i >= 0; i--)
        {
            if (Open[i] is IOpenOverlay overlay && IsWithin(Open[i], page)) return overlay;
        }
        return null;
    }

    private static bool IsWithin(Component component, Component page)
    {
        for (var current = component; current is not null; current = current.ParentComponent)
        {
            if (ReferenceEquals(current, page)) return true;
        }
        return false;
    }
}
