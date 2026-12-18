using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.AwAUI.Shell;

/// <summary>
/// Manages borderless custom window chrome (<see cref="WindowDecorations.None"/>) for desktop AwAUI windows:
/// drag-move, 8-edge drag-resize, minimize/maximize-restore/close actions, and platform caption button geometry.
/// 1:1 AwAUI counterpart of <c>Octopus.App.Shell.Chrome.WindowChrome</c>.
/// </summary>
public sealed class AwWindowChromeController
{
    public AwWindowChromeController(Window? window = null, WindowCaptionStyle? captionStyleOverride = null)
    {
        Window = window;
        CaptionStyle = captionStyleOverride ?? (OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows);
    }

    public Window? Window { get; private set; }

    public WindowCaptionStyle CaptionStyle { get; }

    public bool IsFrameless => Window?.Decorations == WindowDecorations.None;

    public bool IsMaximized => Window?.WindowState == WindowState.Maximized;

    public double LeftTrafficLightInset => CaptionStyle == WindowCaptionStyle.MacOS && Window?.Decorations == WindowDecorations.ExtendClientArea
        ? 72.0
        : 0.0;

    public void Attach(Window window, bool borderless = true)
    {
        ArgumentNullException.ThrowIfNull(window);
        Window = window;
        if (!window.IsShown)
        {
            window.Decorations = borderless ? WindowDecorations.None : WindowDecorations.System;
        }
    }

    public bool BeginDragMove()
    {
        if (Window is null || Window.IsClosed)
        {
            return false;
        }

        return Window.BeginDragMove();
    }

    public bool BeginDragResize(WindowResizeEdge edge)
    {
        if (Window is null || Window.IsClosed || !Window.Resizable || Window.IsMaximized)
        {
            return false;
        }

        return Window.BeginDragResize(edge);
    }

    public bool Minimize()
    {
        if (Window is null || Window.IsClosed)
        {
            return false;
        }

        return Window.Minimize();
    }

    public bool ToggleMaximize()
    {
        if (Window is null || Window.IsClosed)
        {
            return false;
        }

        return Window.ToggleMaximize();
    }

    public void Close()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        Window.Close();
    }

    public void RestoreForeground()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(Window);
    }
}
