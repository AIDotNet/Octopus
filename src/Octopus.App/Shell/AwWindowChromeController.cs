using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Shell;

/// <summary>
/// Manages frameless / extended-client-area custom window chrome (<see cref="WindowDecorations.ExtendClientArea"/> on macOS and Windows,
/// <see cref="WindowDecorations.None"/> on Linux) for desktop AwAUI windows:
/// OS non-client hit testing (top drag strip, Windows Aero Snap &amp; Windows 11 Snap Layouts, 8-edge resize borders),
/// drag-move, 8-edge drag-resize, minimize/maximize-restore/close actions, and platform caption button geometry.
/// 1:1 AwAUI counterpart of <c>Octopus.App.Shell.Chrome.WindowChrome</c>.
/// </summary>
public sealed class AwWindowChromeController : IDisposable
{
    public const double DefaultTopRowHeight = 40.0;
    public const double DefaultResizeBorderThickness = 6.0;
    public const double MacTrafficLightMinimumInset = 72.0;

    private bool _disposed;
    private WindowState _lastKnownWindowState = WindowState.Normal;
    private int _stateChangedVersion;

    public AwWindowChromeController(
        Window? window = null,
        WindowCaptionStyle? captionStyleOverride = null,
        bool? supportsSnapLayoutsOverride = null,
        bool? usesClientResizeGripsOverride = null,
        bool? preferExtendedClientAreaOverride = null)
    {
        CaptionStyle = captionStyleOverride ?? (OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows);
        SupportsSnapLayouts = supportsSnapLayoutsOverride ?? OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        UsesClientResizeGrips = usesClientResizeGripsOverride ?? OperatingSystem.IsWindows();
        PreferExtendedClientArea = preferExtendedClientAreaOverride ?? (CaptionStyle == WindowCaptionStyle.MacOS || OperatingSystem.IsWindows());
        if (window is not null)
        {
            Window = window;
            _lastKnownWindowState = window.WindowState;
            SubscribeWindowEvents(window);
        }
    }

    public static WindowDecorations PreferredFramelessDecorations =>
        GetPreferredFramelessDecorations(
            OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows,
            OperatingSystem.IsWindows());

    public static WindowDecorations GetPreferredFramelessDecorations(WindowCaptionStyle style) =>
        GetPreferredFramelessDecorations(style, isWindows: style == WindowCaptionStyle.Windows && OperatingSystem.IsWindows());

    /// <summary>
    /// Returns <see cref="WindowDecorations.ExtendClientArea"/> on macOS and Windows so Windows retains
    /// <c>WS_OVERLAPPEDWINDOW</c> (<c>WS_THICKFRAME</c> + <c>WS_MAXIMIZEBOX</c>) for native Aero Snap on drag,
    /// native 8-edge resize borders, and Win11 Snap Layouts (#534), while Linux uses <see cref="WindowDecorations.None"/>.
    /// </summary>
    public static WindowDecorations GetPreferredFramelessDecorations(WindowCaptionStyle style, bool isWindows) =>
        style == WindowCaptionStyle.MacOS || isWindows
            ? WindowDecorations.ExtendClientArea
            : WindowDecorations.None;

    public Window? Window { get; private set; }

    public WindowCaptionStyle CaptionStyle { get; }

    /// <summary>
    /// True on macOS and Windows where frameless windows default to <see cref="WindowDecorations.ExtendClientArea"/>
    /// instead of <see cref="WindowDecorations.None"/> (#534).
    /// </summary>
    public bool PreferExtendedClientArea { get; }

    /// <summary>
    /// True on Windows 11+ where returning <see cref="WindowHitTestKind.MaximizeButton"/> enables the native
    /// Snap Layouts flyout. False on Windows 10 and Linux so maximize button clicks stay on the standard client path (#483).
    /// </summary>
    public bool SupportsSnapLayouts { get; }

    /// <summary>
    /// True on Windows where <see cref="WindowDecorations.None"/> creates a <c>WS_POPUP</c> window without
    /// <c>WS_THICKFRAME</c>: Win32 <c>DefWindowProc</c> ignores <c>WM_NCHITTEST</c> resize borders and hides
    /// resize cursors on such windows, so perimeter edges must resolve as <see cref="WindowHitTestKind.Client"/>
    /// and route through the mounted <c>.octopus-resize-grip-*</c> overlays (<see cref="BeginDragResize"/>) (#531).
    /// </summary>
    public bool UsesClientResizeGrips { get; }

    public double TopRowHeight { get; set; } = DefaultTopRowHeight;

    public double ResizeBorderThickness { get; set; } = DefaultResizeBorderThickness;

    public bool IsFrameless => Window?.Decorations is WindowDecorations.None or WindowDecorations.ExtendClientArea;

    public bool IsMaximized => Window?.WindowState == WindowState.Maximized;

    public bool IsFullScreen => Window?.WindowState == WindowState.FullScreen;

    /// <summary>
    /// Horizontal space reserved at the top-left corner for native macOS traffic-light buttons when running
    /// with <see cref="WindowDecorations.ExtendClientArea"/> (0 in fullscreen or on Windows/Linux).
    /// </summary>
    public double LeftTrafficLightInset
    {
        get
        {
            if (CaptionStyle != WindowCaptionStyle.MacOS
                || Window is null
                || Window.Decorations != WindowDecorations.ExtendClientArea
                || Window.WindowState == WindowState.FullScreen)
            {
                return 0.0;
            }

            return Math.Max(MacTrafficLightMinimumInset, Window.TitleBarInsets.Left);
        }
    }

    /// <summary>
    /// True when the application must render custom Min/Max/Close caption buttons:
    /// false on macOS when <see cref="WindowDecorations.ExtendClientArea"/> provides native traffic lights;
    /// true on Windows/Linux (top-right buttons) or on macOS when <see cref="WindowDecorations.None"/> is used.
    /// </summary>
    public bool ShowCustomCaptionButtons
    {
        get
        {
            if (Window is { Decorations: WindowDecorations.System })
            {
                return false;
            }

            if (CaptionStyle == WindowCaptionStyle.MacOS)
            {
                return Window?.Decorations == WindowDecorations.None;
            }

            return true;
        }
    }

    /// <summary>
    /// True when invisible 8-edge perimeter resize grips should be mounted inside the root layout
    /// (<see cref="WindowDecorations.None"/> on a resizable non-maximized, non-fullscreen window).
    /// </summary>
    public bool ShowResizeGrips =>
        Window is { Decorations: WindowDecorations.None, Resizable: true }
        && Window.WindowState is not (WindowState.Maximized or WindowState.FullScreen);

    /// <summary>Raised when window state or native title-bar insets change.</summary>
    public event EventHandler? Changed;

    public void Attach(Window window, bool borderless = true)
    {
        var decorations = borderless
            ? (PreferExtendedClientArea ? WindowDecorations.ExtendClientArea : WindowDecorations.None)
            : WindowDecorations.System;
        Attach(window, decorations);
    }

    public void Attach(Window window, WindowDecorations decorations)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!ReferenceEquals(Window, window))
        {
            if (Window is not null)
            {
                UnsubscribeWindowEvents(Window);
            }

            Window = window;
            _lastKnownWindowState = window.WindowState;
            SubscribeWindowEvents(window);
        }

        if (!window.IsShown)
        {
            window.Decorations = decorations;
        }
        else
        {
            WindowsMinimizeRestoreGuard.EnsureMaximizeCapability(window);
        }

        if (window.Decorations is WindowDecorations.None or WindowDecorations.ExtendClientArea)
        {
            window.NonClientHitTest = HitTest;
        }
        else if (ReferenceEquals(window.NonClientHitTest, (Func<Point, WindowHitTestKind>)HitTest))
        {
            window.NonClientHitTest = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Native OS non-client hit-test callback wired to <see cref="Window.NonClientHitTest"/>.
    /// Supports 6px 8-edge resize borders (non-macOS / borderless non-maximized windows),
    /// top 40px drag strips (OS drag + double-click zoom/maximize), Windows 11 Snap Layouts on maximize buttons,
    /// while keeping all interactive buttons, inputs, tabs, and capsules as <see cref="WindowHitTestKind.Client"/>.
    /// </summary>
    public WindowHitTestKind HitTest(Point clientPoint)
    {
        var window = Window;
        if (window is null || window.IsClosed || !IsFrameless)
        {
            return WindowHitTestKind.Default;
        }

        var size = window.ClientSize;
        var needsCustomEdgeResize = (CaptionStyle != WindowCaptionStyle.MacOS || window.Decorations == WindowDecorations.None)
            && window.Resizable
            && window.WindowState == WindowState.Normal
            && size.Width > 0f
            && size.Height > 0f;

        if (needsCustomEdgeResize)
        {
            var border = (float)ResizeBorderThickness;
            var left = clientPoint.X >= 0f && clientPoint.X < border;
            var right = clientPoint.X <= size.Width && clientPoint.X >= size.Width - border;
            var top = clientPoint.Y >= 0f && clientPoint.Y < border;
            var bottom = clientPoint.Y <= size.Height && clientPoint.Y >= size.Height - border;

            if (top || bottom || left || right)
            {
                if (UsesClientResizeGrips && window.Decorations == WindowDecorations.None)
                {
                    return WindowHitTestKind.Client;
                }

                if (top && left) return WindowHitTestKind.ResizeNorthWest;
                if (top && right) return WindowHitTestKind.ResizeNorthEast;
                if (bottom && left) return WindowHitTestKind.ResizeSouthWest;
                if (bottom && right) return WindowHitTestKind.ResizeSouthEast;
                if (top) return WindowHitTestKind.ResizeNorth;
                if (bottom) return WindowHitTestKind.ResizeSouth;
                if (left) return WindowHitTestKind.ResizeWest;
                if (right) return WindowHitTestKind.ResizeEast;
            }
        }

        // Keep the macOS traffic-light safe zone out of caption drag handling so native window buttons stay responsive.
        var leftInset = LeftTrafficLightInset;
        if (leftInset > 0.0 && clientPoint.X >= 0f && clientPoint.X < leftInset && clientPoint.Y >= 0f && clientPoint.Y < TopRowHeight)
        {
            return WindowHitTestKind.Client;
        }

        if (window.Host is { } host)
        {
            var scale = host.ContentScale > 0 ? (float)host.ContentScale : 1f;
            var contentPoint = new Point(clientPoint.X / scale, clientPoint.Y / scale);
            var element = host.Pipeline.HitTest(contentPoint);
            if (element is not null)
            {
                var elementResult = ResolveElementHitTest(element);
                if (elementResult != WindowHitTestKind.Default)
                {
                    return elementResult;
                }
            }
        }

        if (clientPoint.Y >= 0f && clientPoint.Y < TopRowHeight)
        {
            return WindowHitTestKind.Caption;
        }

        return WindowHitTestKind.Client;
    }

    public bool BeginDragMove()
    {
        if (Window is null || Window.IsClosed || Window.WindowState == WindowState.FullScreen)
        {
            return false;
        }

        return Window.BeginDragMove();
    }

    public bool BeginDragResize(WindowResizeEdge edge)
    {
        if (Window is null || Window.IsClosed || !Window.Resizable || Window.IsMaximized || Window.WindowState == WindowState.FullScreen)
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

        var previousState = Window.WindowState;
        if (previousState is not (WindowState.Maximized or WindowState.FullScreen) && !Window.Resizable)
        {
            return false;
        }

        WindowsMinimizeRestoreGuard.EnsureMaximizeCapability(Window);
        _lastKnownWindowState = previousState;
        var stateVersionBefore = _stateChangedVersion;

        if (!Window.ToggleMaximize())
        {
            return false;
        }

        var currentState = Window.WindowState;
        if (_stateChangedVersion == stateVersionBefore && currentState != previousState)
        {
            var restoredFromMaximized = previousState == WindowState.Maximized && currentState == WindowState.Normal;
            _lastKnownWindowState = currentState;
            if (restoredFromMaximized)
            {
                _ = AwWindowPlacementTracker.EnsureDistinctNormalBounds(Window);
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        return true;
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Window is not null)
        {
            UnsubscribeWindowEvents(Window);
        }
    }

    private WindowHitTestKind ResolveElementHitTest(Element element)
    {
        var seenInteractive = false;
        for (var current = element; current is not null; current = current.Parent)
        {
            var slot = current.GetAttribute("data-slot");
            if (string.Equals(slot, "arc-caption-maximize", StringComparison.Ordinal))
            {
                // Expose MaximizeButton to Win32 WM_NCHITTEST on Windows 11+ so Snap Layouts flyout activates on hover.
                // On Windows 10, Linux, macOS, or non-resizable windows, resolve as Client even when Arc 0.4.1+ emits
                // data-window-region="maximize" so clicks follow the same direct client path as Minimize/Close (#483).
                return CaptionStyle != WindowCaptionStyle.MacOS
                    && SupportsSnapLayouts
                    && Window is not { Resizable: false }
                    ? WindowHitTestKind.MaximizeButton
                    : WindowHitTestKind.Client;
            }

            if (string.Equals(slot, "arc-caption-minimize", StringComparison.Ordinal)
                || string.Equals(slot, "arc-caption-close", StringComparison.Ordinal))
            {
                // Keep Arc caption minimize/close buttons on the direct client click path (#483) even when Arc 0.4.1+
                // sets data-window-region="minimize"/"close".
                return WindowHitTestKind.Client;
            }

            var region = current.GetAttribute("data-window-region");
            if (!string.IsNullOrEmpty(region))
            {
                var parsed = ParseRegion(region);
                if (parsed != WindowHitTestKind.Default)
                {
                    if (seenInteractive && parsed == WindowHitTestKind.Caption)
                    {
                        return WindowHitTestKind.Client;
                    }

                    return parsed;
                }
            }

            if (!seenInteractive && IsInteractiveElement(current))
            {
                seenInteractive = true;
            }
        }

        return seenInteractive ? WindowHitTestKind.Client : WindowHitTestKind.Default;
    }

    private static WindowHitTestKind ParseRegion(string region)
    {
        var span = region.AsSpan().Trim();
        if (span.Equals("caption", StringComparison.OrdinalIgnoreCase) || span.Equals("drag", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.Caption;
        }

        if (span.Equals("client", StringComparison.OrdinalIgnoreCase)
            || span.Equals("no-drag", StringComparison.OrdinalIgnoreCase)
            || span.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.Client;
        }

        if (span.Equals("minimize", StringComparison.OrdinalIgnoreCase) || span.Equals("min", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.MinimizeButton;
        }

        if (span.Equals("maximize", StringComparison.OrdinalIgnoreCase)
            || span.Equals("max", StringComparison.OrdinalIgnoreCase)
            || span.Equals("restore", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.MaximizeButton;
        }

        if (span.Equals("close", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.CloseButton;
        }

        if (span.Equals("sysmenu", StringComparison.OrdinalIgnoreCase) || span.Equals("system-menu", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.SystemMenu;
        }

        return WindowHitTestKind.Default;
    }

    private static bool IsInteractiveElement(Element element)
    {
        if (element.IsDisabled)
        {
            return false;
        }

        // Programmatic-only focus containers (tabindex="-1" on non-control shells such as octopus-shell) must not
        // classify the entire top drag strip as Client when walking ancestors during WM_NCHITTEST (#531).
        if (string.Equals(element.GetAttribute("data-slot"), "octopus-shell", StringComparison.Ordinal))
        {
            return false;
        }

        if (element.IsFocusable && (element.IsFocusableByDefault || element.TabIndex is null or >= 0))
        {
            return true;
        }

        if (element.Role is Role.Button or Role.Link or Role.TextBox or Role.CheckBox or Role.Radio or Role.Switch
            or Role.Slider or Role.ComboBox or Role.Option or Role.TreeItem or Role.Tab or Role.MenuItem)
        {
            return true;
        }

        var tag = element.Tag;
        if (string.Equals(tag, "button", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, "input", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, "textarea", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, "select", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(tag, "a", StringComparison.OrdinalIgnoreCase) && element.GetAttribute("href") is not null))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(element.GetAttribute("data-action")))
        {
            return true;
        }

        var roleAttr = element.GetAttribute("role");
        if (!string.IsNullOrEmpty(roleAttr))
        {
            var r = roleAttr.AsSpan().Trim();
            if (r.Equals("button", StringComparison.OrdinalIgnoreCase)
                || r.Equals("tab", StringComparison.OrdinalIgnoreCase)
                || r.Equals("link", StringComparison.OrdinalIgnoreCase)
                || r.Equals("textbox", StringComparison.OrdinalIgnoreCase)
                || r.Equals("combobox", StringComparison.OrdinalIgnoreCase)
                || r.Equals("menuitem", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var slot = element.GetAttribute("data-slot");
        if (string.Equals(slot, "arc-caption-minimize", StringComparison.Ordinal)
            || string.Equals(slot, "arc-caption-maximize", StringComparison.Ordinal)
            || string.Equals(slot, "arc-caption-close", StringComparison.Ordinal)
            || string.Equals(slot, "strip-add-button", StringComparison.Ordinal)
            || string.Equals(slot, "octopus-account-capsule", StringComparison.Ordinal)
            || string.Equals(slot, "panel-device-echo", StringComparison.Ordinal)
            || string.Equals(slot, "octopus-collapsed-lead", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private void SubscribeWindowEvents(Window window)
    {
        window.Opened += OnWindowOpened;
        window.TitleBarInsetsChanged += OnWindowChromeMetricsChanged;
        window.StateChanged += OnWindowStateChanged;
    }

    private void UnsubscribeWindowEvents(Window window)
    {
        window.Opened -= OnWindowOpened;
        window.TitleBarInsetsChanged -= OnWindowChromeMetricsChanged;
        window.StateChanged -= OnWindowStateChanged;
    }

    private void OnWindowOpened(Window window)
    {
        _lastKnownWindowState = window.WindowState;
        WindowsMinimizeRestoreGuard.EnsureMaximizeCapability(window);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowStateChanged(Window window)
    {
        _stateChangedVersion++;
        var previousState = _lastKnownWindowState;
        var currentState = window.WindowState;
        _lastKnownWindowState = currentState;

        if (previousState == WindowState.Maximized && currentState == WindowState.Normal)
        {
            _ = AwWindowPlacementTracker.EnsureDistinctNormalBounds(window);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowChromeMetricsChanged(Window _) => Changed?.Invoke(this, EventArgs.Empty);
}
