using Avalonia.Controls;
using Avalonia.Input;

namespace Octopus.App.Windows;

/// <summary>
/// Borderless extended-client-area windows have no WM-drawn frame on Linux, so nothing hit-tests the resize
/// edges there: drag them manually (#384). Windows and macOS keep their native resize borders and never attach this.
/// </summary>
public static class LinuxResizeGrip
{
    private const double Margin = 6;

    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsLinux()) return;
        // Bubble (not tunnel) so controls flush against the edge — scrollbars, resize-friendly content — get the
        // press first; only unhandled presses on the outermost pixels become resize drags, like a native frame.
        window.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, Avalonia.Interactivity.RoutingStrategies.Bubble);
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Window window
            || e.Handled
            || window.WindowState != WindowState.Normal
            || !e.GetCurrentPoint(window).Properties.IsLeftButtonPressed)
        {
            return;
        }
        var point = e.GetPosition(window);
        var width = window.Bounds.Width;
        var height = window.Bounds.Height;
        var nearLeft = point.X < Margin;
        var nearRight = point.X > width - Margin;
        var nearTop = point.Y < Margin;
        var nearBottom = point.Y > height - Margin;
        WindowEdge? edge = (nearLeft, nearRight, nearTop, nearBottom) switch
        {
            (true, _, true, _) => WindowEdge.NorthWest,
            (_, true, true, _) => WindowEdge.NorthEast,
            (true, _, _, true) => WindowEdge.SouthWest,
            (_, true, _, true) => WindowEdge.SouthEast,
            (true, _, _, _) => WindowEdge.West,
            (_, true, _, _) => WindowEdge.East,
            (_, _, true, _) => WindowEdge.North,
            (_, _, _, true) => WindowEdge.South,
            _ => null,
        };
        if (edge is not null)
        {
            window.BeginResizeDrag(edge.Value, e);
            e.Handled = true;
        }
    }
}
