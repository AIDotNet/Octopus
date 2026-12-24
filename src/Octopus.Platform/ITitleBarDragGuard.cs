namespace Octopus.Platform;

/// <summary>
/// Stops the OS from moving the window on its own when a press lands on app content drawn under a transparent
/// title bar, so dragging a tab there does not drag the window too. Never throws.
/// </summary>
public interface ITitleBarDragGuard
{
    /// <summary>
    /// Leaves window dragging to the app for every content view of the UI toolkit. Call it after the toolkit's
    /// platform has started and before the first window is created: the OS caches the drag region per window.
    /// </summary>
    /// <returns><see langword="true"/> when the guard is in place.</returns>
    bool Install();
}

/// <summary>No-op for platforms where the app already answers the non-client hit test, and for headless tests.</summary>
public sealed class NoTitleBarDragGuard : ITitleBarDragGuard
{
    public bool Install() => false;
}
