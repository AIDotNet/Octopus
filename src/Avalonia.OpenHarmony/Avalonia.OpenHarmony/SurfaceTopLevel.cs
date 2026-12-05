using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Input.TextInput;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering.Composition;

namespace Avalonia.OpenHarmony;

internal sealed unsafe partial class SurfaceTopLevel : ITopLevelImpl, IFramebufferPlatformSurface
{
    private const long MaximumPixels = 16_777_216;
    private readonly OpenHarmonyHost.PresentFrame _present;
    private readonly Action<string> _reportError;
    private readonly Func<int>? _getWindowId;
    private readonly TouchDevice _touch = new();
    private readonly IKeyboardDevice _keyboard = AvaloniaLocator.Current.GetRequiredService<IKeyboardDevice>();
    private readonly NativeTextInput? _textInput;
    private readonly ILauncher? _launcher;
    private readonly IStorageProvider? _storageProvider;
    private readonly OpenHarmonyCursorController? _cursorController;
    private readonly OpenHarmonyScreens _screens;
    private readonly OpenHarmonyNavigationManager _navigation = new();
    private readonly IPlatformRenderSurface[] _softwareSurfaces;
    private OpenHarmonyEgl.Window? _eglWindow;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private IInputRoot? _inputRoot;
    private PixelSize _pixelSize;
    private IntPtr _pixels;
    private bool _disposed;
    private OpenHarmonyNativeControlHost? _nativeControlHost;
    private long _nativeControlSurface;
    private bool _nativeControlInputEnabled = true;

    public SurfaceTopLevel(long surface, Compositor compositor, OpenHarmonyHost.PresentFrame present,
        Func<int>? getInputWindowId, Action<string> reportError, OpenHarmonyScreens screens,
        ILauncher? launcher, IStorageProvider? storageProvider, OpenHarmonyEgl.Window? eglWindow)
    {
        Surface = surface;
        _nativeControlSurface = surface;
        Compositor = compositor;
        _present = present;
        _reportError = reportError;
        _getWindowId = getInputWindowId;
        _launcher = launcher;
        _storageProvider = storageProvider;
        _screens = screens;
        _softwareSurfaces = [this];
        Surfaces = _softwareSurfaces;
        SetEglWindow(eglWindow);
        if (getInputWindowId is not null)
        {
            _textInput = new(this, getInputWindowId, reportError);
            _cursorController = new(getInputWindowId, _hardwareDiagnostics);
        }
    }

    public long Surface { get; }
    internal TopLevel? ControlRoot => _inputRoot?.FocusRoot as TopLevel;
    public Compositor Compositor { get; }
    public IPlatformRenderSurface[] Surfaces { get; private set; }
    public bool UsesEgl => _eglWindow is not null;
    public PixelSize PixelSize => _pixelSize;
    public Size ClientSize => new(_pixelSize.Width / RenderScaling, _pixelSize.Height / RenderScaling);
    internal OpenHarmonyInsetsManager Insets { get; } = new();
    internal OpenHarmonyInputPane InputPane { get; } = new();
    public double RenderScaling { get; private set; } = 1;
    public double DesktopScaling => RenderScaling;
    internal PixelPoint ScreenOrigin { get; set; }
    public IPlatformHandle? Handle => !_disposed && _getWindowId?.Invoke() is > 0 and var id
        ? new PlatformHandle(id, "OH_WindowManager window ID")
        : null;
    public Action<RawInputEventArgs>? Input { get; set; }
    public Action<ITopLevelImpl.PaintOptions?>? Paint { get; set; }
    public Action<Size, WindowResizeReason>? Resized { get; set; }
    public Action<double>? ScalingChanged { get; set; }
    public Action<WindowTransparencyLevel>? TransparencyLevelChanged { get; set; }
    public Action? Closed { get; set; }
    public Action? LostFocus { get; set; }
    public WindowTransparencyLevel TransparencyLevel => WindowTransparencyLevel.None;
    public AcrylicPlatformCompensationLevels AcrylicCompensationLevels => default;

    public void Resize(int width, int height, double scaling)
    {
        if ((long)width * height > MaximumPixels || !double.IsFinite(scaling) || scaling <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid framebuffer geometry.");
        var size = new PixelSize(width, height);
        if (_eglWindow is null && (_pixels == IntPtr.Zero || _pixelSize != size))
        {
            var newBuffer = (IntPtr)NativeMemory.AllocZeroed(checked((nuint)width * (nuint)height * 4));
            NativeMemory.Free((void*)_pixels);
            _pixels = newBuffer;
        }
        if (_pixelSize == size && RenderScaling == scaling)
            return;
        _pixelSize = size;
        _eglWindow?.Resize(size, scaling);
        if (RenderScaling != scaling)
        {
            RenderScaling = scaling;
            ScalingChanged?.Invoke(RenderScaling);
        }
        Resized?.Invoke(ClientSize, WindowResizeReason.Unspecified);
        _nativeControlHost?.RefreshAttachments();
        // Avalonia 12.2+ ITopLevelImpl.Paint 接收 PaintOptions?，传 null 表示按默认行为请求完整重绘（FlushRenderPass = false）。
        Paint?.Invoke(null);
        _cursorController?.Invalidate();
    }

    internal void SetEglWindow(OpenHarmonyEgl.Window? window)
    {
        _eglWindow?.Dispose();
        _eglWindow = window;
        Surfaces = window is null ? _softwareSurfaces : [window];
        if (window is not null)
        {
            NativeMemory.Free((void*)_pixels);
            _pixels = IntPtr.Zero;
        }
    }

    public IFramebufferRenderTarget CreateFramebufferRenderTarget() => new FramebufferRenderTarget(this, null);

    internal IFramebufferRenderTarget CreateFramebufferRenderTarget(Func<bool> canRender) =>
        new FramebufferRenderTarget(this, canRender);

    private sealed class FramebufferRenderTarget(SurfaceTopLevel owner, Func<bool>? canRender) : IFramebufferRenderTarget
    {
        public PlatformRenderTargetState State => owner._disposed || owner.UsesEgl
            ? PlatformRenderTargetState.Corrupted
            : canRender?.Invoke() == false ? PlatformRenderTargetState.NotReadyWillWakeupRenderLoop
            : PlatformRenderTargetState.Ready;

        public ILockedFramebuffer Lock(IRenderTarget.RenderTargetSceneInfo sceneInfo, out FramebufferLockProperties properties)
        {
            properties = default;
            var size = owner._pixelSize;
            var pixels = owner._pixels;
            var stride = checked(size.Width * 4);
            var dpi = 96 * owner.RenderScaling;
            return new LockedFramebuffer(pixels, size, stride, new Vector(dpi, dpi), PixelFormat.Rgba8888, AlphaFormat.Premul,
                () => owner._present(owner.Surface, pixels, size.Width, size.Height, stride));
        }

        public void Dispose() { }
    }

    public void Touch(long contact, TouchPhase phase, double x, double y,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        if (_inputRoot == null || !double.IsFinite(x) || !double.IsFinite(y))
            return;
        var kind = phase switch
        {
            TouchPhase.Begin => RawPointerEventType.TouchBegin,
            TouchPhase.Move => RawPointerEventType.TouchUpdate,
            TouchPhase.End => RawPointerEventType.TouchEnd,
            _ => RawPointerEventType.TouchCancel
        };
        var raw = new RawTouchEventArgs(_touch, (ulong)_clock.ElapsedMilliseconds, _inputRoot, kind,
            new Point(x / RenderScaling, y / RenderScaling), modifiers & RawInputModifiers.KeyboardMask, contact);
        if (phase == TouchPhase.Begin && contact < 0)
            raw.PlatformInputEventCookie = new OpenHarmonyTextDragGesture(contact);
        Input?.Invoke(raw);
    }

    public void SetInputRoot(IInputRoot inputRoot) => _inputRoot = inputRoot;
    internal void SetInputMethodActive(bool active)
    {
        if (!active)
            CancelPenInput();
        _textInput?.SetInputMethodActive(active);
    }
    internal bool RequestBack() => _navigation.RequestBack();

    internal void InsertText(string text)
    {
        if (_inputRoot is { } root)
            Input?.Invoke(new RawTextInputEventArgs(_keyboard, (ulong)_clock.ElapsedMilliseconds, root, text));
    }

    internal void PressKey(Key key)
    {
        if (_inputRoot is not { } root)
            return;
        var time = (ulong)_clock.ElapsedMilliseconds;
        Input?.Invoke(new RawKeyEventArgs(_keyboard, time, root, RawKeyEventType.KeyDown, key,
            RawInputModifiers.None, PhysicalKey.None, null));
        Input?.Invoke(new RawKeyEventArgs(_keyboard, time, root, RawKeyEventType.KeyUp, key,
            RawInputModifiers.None, PhysicalKey.None, null));
    }
    public Point PointToClient(PixelPoint point) => (point - ScreenOrigin).ToPoint(RenderScaling);
    public PixelPoint PointToScreen(Point point) => PixelPoint.FromPoint(point, RenderScaling) + ScreenOrigin;
    public void SetCursor(ICursorImpl? cursor) => _cursorController?.SetCursor(cursor);
    // Avalonia hosts popups in its overlay when the platform has no native popup surface.
    public IPopupImpl? CreatePopup() => null;
    // The app background API does not control the freeform window container.
    public void SetTransparencyLevelHint(IReadOnlyList<WindowTransparencyLevel> levels) { }
    public void SetFrameThemeVariant(PlatformThemeVariant? themeVariant) { }
    public object? TryGetFeature(Type featureType)
    {
        if (featureType == typeof(INativeControlHostImpl))
        {
            if (!_disposed && _nativeControlHost == null && NativeControlApi.Supports(_nativeControlSurface))
            {
                _nativeControlHost = new(this, _reportError);
                _nativeControlHost.SetSurface(_nativeControlSurface);
                _nativeControlHost.SetInputEnabled(_nativeControlInputEnabled);
            }
            return _disposed ? null : _nativeControlHost;
        }
        if (featureType == typeof(IClipboard))
            return OpenHarmonyClipboard.Instance;
        if (featureType == typeof(ITextInputMethodImpl))
            return _textInput;
        if (featureType == typeof(ILauncher))
            return _launcher;
        if (featureType == typeof(IStorageProvider))
            return _storageProvider;
        if (featureType == typeof(ISystemNavigationManagerImpl))
            return _navigation;
        if (featureType == typeof(IScreenImpl))
            return _screens;
        if (featureType == typeof(IInsetsManager))
            return Insets;
        if (featureType == typeof(IInputPane))
            return InputPane;
        return null;
    }

    internal void SetNativeControlSurface(long token)
    {
        _nativeControlSurface = token;
        _nativeControlHost?.SetSurface(token);
    }

    internal void SetNativeControlInputEnabled(bool enabled)
    {
        _nativeControlInputEnabled = enabled;
        _nativeControlHost?.SetInputEnabled(enabled);
    }

    public void Dispose()
    {
        _disposed = true;
        _nativeControlHost?.Dispose();
        CancelInboundDrag();
        Insets.Dispose();
        _textInput?.Dispose();
        _eglWindow?.Dispose();
        NativeMemory.Free((void*)_pixels);
        _pixels = IntPtr.Zero;
        _touch.Dispose();
        _mouse.Dispose();
        _pen.Dispose();
        Closed?.Invoke();
    }
}
