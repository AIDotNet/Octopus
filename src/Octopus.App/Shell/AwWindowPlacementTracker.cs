using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.Shell;

/// <summary>
/// Opens the main AwAUI window where it was last closed and persists its placement on move, state change,
/// focus change after resize, and close. Skips off-screen coordinates when a previously attached monitor is
/// no longer present. 1:1 AwAUI counterpart of <c>Octopus.App.Appearance.WindowPlacementTracker</c>.
/// </summary>
public static class AwWindowPlacementTracker
{
    public const double DefaultWindowWidth = 1280.0;
    public const double DefaultWindowHeight = 820.0;

    private const double WorkingAreaFillTolerance = 24.0;
    private const double NormalWidthRatio = 0.84;
    private const double NormalHeightRatio = 0.86;
    private const double MinimumWorkingAreaMargin = 32.0;

    public static IDisposable Track(Window window, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        var initialPlacement = settings.Current.Window;
        var positionRestored = RestoreCore(window, initialPlacement);

        void OnOpened(Window w)
        {
            if (w.WindowState == WindowState.Normal)
            {
                if (EnsureDistinctNormalBounds(w))
                {
                    Capture(w, settings);
                    return;
                }

                if (!positionRestored && initialPlacement is { IsMaximized: false })
                {
                    var savedPosition = new Point(initialPlacement.X, initialPlacement.Y);
                    var screens = w.Screens?.All;
                    if (screens is { Count: > 0 })
                    {
                        foreach (var screen in screens)
                        {
                            if (screen.WorkingArea.Contains(savedPosition))
                            {
                                w.Position = savedPosition;
                                w.EnsureOnScreen(screen);
                                break;
                            }
                        }
                    }
                }
            }
        }

        void OnPlacementEvent(Window w) => Capture(w, settings);
        window.Opened += OnOpened;
        window.PositionChanged += OnPlacementEvent;
        window.StateChanged += OnPlacementEvent;
        window.Deactivated += OnPlacementEvent;
        window.Closed += OnPlacementEvent;
        return new DetachHandle(window, OnOpened, OnPlacementEvent);
    }

    public static void Restore(Window window, WindowSettings? placement) =>
        _ = RestoreCore(window, placement);

    private static bool RestoreCore(Window window, WindowSettings? placement)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (placement is null)
        {
            return false;
        }

        var minW = window.MinWidth ?? 0;
        var minH = window.MinHeight ?? 0;
        var position = new Point(placement.X, placement.Y);
        var screens = window.Screens?.All;
        Screen? matchedScreen = null;
        if (screens is { Count: > 0 })
        {
            foreach (var screen in screens)
            {
                if (screen.WorkingArea.Contains(position))
                {
                    matchedScreen = screen;
                    break;
                }
            }
        }

        var referenceScreen = matchedScreen ?? window.CurrentScreen ?? window.Screens?.Primary;
        var clampedToNormal = false;
        if (placement.Width >= minW && placement.Height >= minH && placement.Width > 0 && placement.Height > 0)
        {
            var desiredSize = new Size((float)placement.Width, (float)placement.Height);
            if (referenceScreen is not null && FillsOrExceedsWorkingArea(desiredSize, referenceScreen.WorkingArea))
            {
                desiredSize = ComputeRestoredNormalSize(referenceScreen.WorkingArea, minW, minH);
                clampedToNormal = true;
            }

            window.Resize(desiredSize);
        }

        var positionRestored = false;
        if (!clampedToNormal && matchedScreen is not null)
        {
            window.StartupLocation = WindowStartupLocation.Manual;
            window.Position = position;
            positionRestored = true;
        }

        if (placement.IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }

        return positionRestored;
    }

    /// <summary>
    /// Returns true when a normal-state window size already covers or overflows the screen's working area,
    /// which makes toggling between Normal and Maximized visually indistinguishable (#483).
    /// </summary>
    public static bool FillsOrExceedsWorkingArea(Size size, Rect workingArea)
    {
        if (workingArea.Width <= 0f || workingArea.Height <= 0f || size.Width <= 0f || size.Height <= 0f)
        {
            return false;
        }

        if (size.Width > workingArea.Width + 1f || size.Height > workingArea.Height + 1f)
        {
            return true;
        }

        return size.Width >= workingArea.Width - WorkingAreaFillTolerance
            && size.Height >= workingArea.Height - WorkingAreaFillTolerance;
    }

    /// <summary>
    /// Computes a clearly non-maximized normal window size that fits comfortably within <paramref name="workingArea"/>
    /// while honoring the window's minimum size constraints.
    /// </summary>
    public static Size ComputeRestoredNormalSize(
        Rect workingArea,
        double minWidth = 0,
        double minHeight = 0,
        double preferredWidth = DefaultWindowWidth,
        double preferredHeight = DefaultWindowHeight)
    {
        if (workingArea.Width <= 0f || workingArea.Height <= 0f)
        {
            return new Size((float)Math.Max(preferredWidth, minWidth), (float)Math.Max(preferredHeight, minHeight));
        }

        var maxNormalWidth = workingArea.Width > MinimumWorkingAreaMargin
            ? workingArea.Width - MinimumWorkingAreaMargin
            : workingArea.Width;
        var effectiveMinWidth = Math.Min(Math.Max(0.0, minWidth), workingArea.Width);
        var targetWidth = Math.Min(preferredWidth, Math.Floor(workingArea.Width * NormalWidthRatio));
        var width = Math.Clamp(targetWidth, effectiveMinWidth, Math.Max(effectiveMinWidth, maxNormalWidth));

        var maxNormalHeight = workingArea.Height > MinimumWorkingAreaMargin
            ? workingArea.Height - MinimumWorkingAreaMargin
            : workingArea.Height;
        var effectiveMinHeight = Math.Min(Math.Max(0.0, minHeight), workingArea.Height);
        var targetHeight = Math.Min(preferredHeight, Math.Floor(workingArea.Height * NormalHeightRatio));
        var height = Math.Clamp(targetHeight, effectiveMinHeight, Math.Max(effectiveMinHeight, maxNormalHeight));

        return new Size((float)width, (float)height);
    }

    /// <summary>
    /// Ensures a <see cref="WindowState.Normal"/> window does not remain sized to (or larger than) the full working area
    /// after launch or un-maximize, resizing and centering it onto its current screen when needed.
    /// </summary>
    public static bool EnsureDistinctNormalBounds(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.IsClosed || window.WindowState != WindowState.Normal)
        {
            return false;
        }

        var screen = window.CurrentScreen ?? window.Screens?.Primary;
        if (screen is null)
        {
            return false;
        }

        var workingArea = screen.WorkingArea;
        if (!FillsOrExceedsWorkingArea(window.ClientSize, workingArea))
        {
            return false;
        }

        var restoredSize = ComputeRestoredNormalSize(workingArea, window.MinWidth ?? 0, window.MinHeight ?? 0);
        if (MathF.Abs(restoredSize.Width - window.ClientSize.Width) < 1f
            && MathF.Abs(restoredSize.Height - window.ClientSize.Height) < 1f)
        {
            return false;
        }

        window.Resize(restoredSize);
        window.CenterOnScreen(screen);
        return true;
    }

    public static WindowSettings Capture(Window window, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        var previous = settings.Current.Window;
        if (window.WindowState == WindowState.Minimized && previous is not null)
        {
            return previous;
        }

        var maximized = window.WindowState == WindowState.Maximized;
        WindowSettings placement;
        if (maximized)
        {
            var screen = window.CurrentScreen ?? window.Screens?.Primary;
            if (previous is not null
                && (screen is null || !FillsOrExceedsWorkingArea(new Size((float)previous.Width, (float)previous.Height), screen.WorkingArea)))
            {
                // A maximized window keeps its prior normal bounds so un-maximizing restores the expected geometry.
                placement = new WindowSettings
                {
                    X = previous.X,
                    Y = previous.Y,
                    Width = previous.Width,
                    Height = previous.Height,
                    IsMaximized = true,
                };
            }
            else if (screen is not null)
            {
                var normalSize = ComputeRestoredNormalSize(screen.WorkingArea, window.MinWidth ?? 0, window.MinHeight ?? 0);
                var centeredX = (int)MathF.Round(screen.WorkingArea.X + Math.Max(0f, (screen.WorkingArea.Width - normalSize.Width) / 2f));
                var centeredY = (int)MathF.Round(screen.WorkingArea.Y + Math.Max(0f, (screen.WorkingArea.Height - normalSize.Height) / 2f));
                placement = new WindowSettings
                {
                    X = centeredX,
                    Y = centeredY,
                    Width = normalSize.Width,
                    Height = normalSize.Height,
                    IsMaximized = true,
                };
            }
            else
            {
                placement = new WindowSettings
                {
                    X = previous?.X ?? 0,
                    Y = previous?.Y ?? 0,
                    Width = DefaultWindowWidth,
                    Height = DefaultWindowHeight,
                    IsMaximized = true,
                };
            }
        }
        else
        {
            var size = window.ClientSize;
            if ((size.Width <= 0f || size.Height <= 0f) && previous is not null)
            {
                return previous;
            }

            placement = new WindowSettings
            {
                X = (int)MathF.Round(window.Position.X),
                Y = (int)MathF.Round(window.Position.Y),
                Width = size.Width,
                Height = size.Height,
                IsMaximized = false,
            };
        }

        if (previous is not null && PlacementEquals(previous, placement))
        {
            return previous;
        }

        settings.Update(s => s.Window = placement);
        return placement;
    }

    private static bool PlacementEquals(WindowSettings a, WindowSettings b) =>
        a.X == b.X
        && a.Y == b.Y
        && Math.Abs(a.Width - b.Width) < 0.5
        && Math.Abs(a.Height - b.Height) < 0.5
        && a.IsMaximized == b.IsMaximized;

    private sealed class DetachHandle(Window window, Action<Window> openedHandler, Action<Window> placementHandler) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            window.Opened -= openedHandler;
            window.PositionChanged -= placementHandler;
            window.StateChanged -= placementHandler;
            window.Deactivated -= placementHandler;
            window.Closed -= placementHandler;
        }
    }
}
