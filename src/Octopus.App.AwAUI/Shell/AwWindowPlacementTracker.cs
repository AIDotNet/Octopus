using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.AwAUI.Shell;

/// <summary>
/// Opens the main AwAUI window where it was last closed and persists its placement on close.
/// Skips off-screen coordinates when a previously attached monitor is no longer present.
/// 1:1 AwAUI counterpart of <c>Octopus.App.Appearance.WindowPlacementTracker</c>.
/// </summary>
public static class AwWindowPlacementTracker
{
    public static IDisposable Track(Window window, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        Restore(window, settings.Current.Window);

        void OnClosed(Window w) => Capture(w, settings);
        window.Closed += OnClosed;
        return new DetachHandle(window, OnClosed);
    }

    public static void Restore(Window window, WindowSettings? placement)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (placement is null)
        {
            return;
        }

        var minW = window.MinWidth ?? 0;
        var minH = window.MinHeight ?? 0;
        if (placement.Width >= minW && placement.Height >= minH && placement.Width > 0 && placement.Height > 0)
        {
            window.Resize(new Size((float)placement.Width, (float)placement.Height));
        }

        var position = new Point(placement.X, placement.Y);
        var screens = window.Screens?.All;
        if (screens is { Count: > 0 })
        {
            foreach (var screen in screens)
            {
                if (screen.WorkingArea.Contains(position))
                {
                    window.StartupLocation = WindowStartupLocation.Manual;
                    window.Position = position;
                    break;
                }
            }
        }

        if (placement.IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }

    public static WindowSettings Capture(Window window, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        var previous = settings.Current.Window;
        var maximized = window.WindowState == WindowState.Maximized;
        // A maximized window keeps its prior normal bounds so un-maximizing restores the expected geometry.
        var placement = maximized && previous is not null
            ? new WindowSettings
            {
                X = previous.X,
                Y = previous.Y,
                Width = previous.Width,
                Height = previous.Height,
                IsMaximized = true,
            }
            : new WindowSettings
            {
                X = (int)MathF.Round(window.Position.X),
                Y = (int)MathF.Round(window.Position.Y),
                Width = window.ClientSize.Width,
                Height = window.ClientSize.Height,
                IsMaximized = maximized,
            };

        settings.Update(s => s.Window = placement);
        return placement;
    }

    private sealed class DetachHandle(Window window, Action<Window> handler) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            window.Closed -= handler;
        }
    }
}
