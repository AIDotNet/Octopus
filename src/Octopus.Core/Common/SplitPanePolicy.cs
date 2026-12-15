namespace Octopus.Core.Common;

/// <summary>
/// Caps the number of tab groups a dock may split into. The dock lives in one window (and therefore on one screen);
/// an extended display that is not actually usable must not produce an unbounded number of panes.
/// </summary>
public static class SplitPanePolicy
{
    /// <summary>Maximum tab groups on a single screen.</summary>
    public const int MaxPanesPerScreen = 4;

    /// <summary>Beyond this many screens an extended-display configuration is treated as invalid.</summary>
    public const int MaxSupportedScreens = 4;

    /// <summary>Falls back to a single screen for missing, zero or unsupported screen counts.</summary>
    public static int EffectiveScreenCount(int screenCount) =>
        screenCount > 0 && screenCount <= MaxSupportedScreens ? screenCount : 1;

    /// <summary>The largest number of tab groups allowed for <paramref name="screenCount"/> screens.</summary>
    public static int MaxPanes(int screenCount) => EffectiveScreenCount(screenCount) * MaxPanesPerScreen;

    /// <summary>Whether another tab group may be created.</summary>
    public static bool CanAddPane(int existingPaneCount, int screenCount) =>
        existingPaneCount < MaxPanes(screenCount);
}
