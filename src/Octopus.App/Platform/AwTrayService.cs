using AwAUI.Graphics;
using AwAUI.Platform;

namespace Octopus.App.Platform;

/// <summary>Platform-neutral system tray icon adapter backed by <see cref="TrayIconProvider"/>.</summary>
public sealed class AwTrayService : IDisposable
{
    private readonly AwUiDispatcher? _dispatcher;
    private readonly Lock _gate = new();
    private TrayIconProvider? _provider;
    private TrayIcon? _trayIcon;
    private int _ownerThreadId;
    private bool _disposed;

    public AwTrayService(TrayIconProvider? provider, AwUiDispatcher? dispatcher = null)
    {
        _provider = provider;
        _dispatcher = dispatcher;
    }

    public bool IsSupported => _provider is not null;

    public bool IsVisible => _trayIcon?.IsVisible ?? false;

    public TrayIcon? CurrentIcon => _trayIcon;

    public event Action? Clicked;

    public event Action? DoubleClicked;

    /// <summary>Attaches or replaces the backing <see cref="TrayIconProvider"/> after construction.</summary>
    public void Attach(TrayIconProvider? provider)
    {
        TrayIcon? oldIcon;
        lock (_gate)
        {
            if (_disposed || ReferenceEquals(_provider, provider))
            {
                return;
            }

            oldIcon = _trayIcon;
            _trayIcon = null;
            _provider = provider;
        }

        if (oldIcon is not null)
        {
            DetachAndDisposeIcon(oldIcon);
        }
    }

    /// <summary>Creates or updates the system tray icon when supported by the host platform.</summary>
    public bool Show(
        string? toolTip = null,
        NativeMenu? menu = null,
        Bitmap? icon = null,
        bool isTemplateIcon = false,
        TrayIconClickBehavior clickBehavior = TrayIconClickBehavior.PlatformDefault)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_provider is null)
        {
            return false;
        }

        if (ShouldMarshalToUiThread())
        {
            _dispatcher!.Post(() =>
            {
                if (!_disposed && _provider is not null)
                {
                    ApplyShowOnCurrentThread(toolTip, menu, icon, isTemplateIcon, clickBehavior);
                }
            });
            return true;
        }

        if (!CanTouchNativeTrayOnCurrentThread())
        {
            return false;
        }

        ApplyShowOnCurrentThread(toolTip, menu, icon, isTemplateIcon, clickBehavior);
        return true;
    }

    public void Hide()
    {
        TrayIcon? icon;
        lock (_gate)
        {
            icon = _trayIcon;
        }

        if (icon is null)
        {
            return;
        }

        if (ShouldMarshalToUiThread())
        {
            _dispatcher!.Post(() =>
            {
                if (!_disposed && ReferenceEquals(_trayIcon, icon))
                {
                    icon.IsVisible = false;
                }
            });
            return;
        }

        if (!CanTouchNativeTrayOnCurrentThread())
        {
            return;
        }

        icon.IsVisible = false;
    }

    public void Dispose()
    {
        TrayIcon? oldIcon;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            oldIcon = _trayIcon;
            _trayIcon = null;
        }

        if (oldIcon is not null)
        {
            DetachAndDisposeIcon(oldIcon);
        }
    }

    private void ApplyShowOnCurrentThread(
        string? toolTip,
        NativeMenu? menu,
        Bitmap? icon,
        bool isTemplateIcon,
        TrayIconClickBehavior clickBehavior)
    {
        TrayIcon? trayIcon;
        lock (_gate)
        {
            if (_disposed || _provider is null)
            {
                return;
            }

            if (_trayIcon is null)
            {
                _ownerThreadId = Environment.CurrentManagedThreadId;
                _trayIcon = _provider.Create();
                _trayIcon.Clicked += OnClicked;
                _trayIcon.DoubleClicked += OnDoubleClicked;
            }

            trayIcon = _trayIcon;
        }

        trayIcon.ToolTip = toolTip;
        trayIcon.Menu = menu;
        trayIcon.Icon = icon;
        trayIcon.IsTemplateIcon = isTemplateIcon;
        trayIcon.ClickBehavior = clickBehavior;
        trayIcon.IsVisible = true;
    }

    private void DetachAndDisposeIcon(TrayIcon icon)
    {
        icon.Clicked -= OnClicked;
        icon.DoubleClicked -= OnDoubleClicked;

        // AppKit's NSStatusItem._uninstall aborts with SIGILL if invoked from a .NET ThreadPool worker (#532).
        if (ShouldMarshalToUiThread())
        {
            _dispatcher!.Post(icon.Dispose);
            return;
        }

        if (!CanTouchNativeTrayOnCurrentThread())
        {
            return;
        }

        icon.Dispose();
    }

    private bool ShouldMarshalToUiThread() =>
        _dispatcher is { IsAttached: true, IsShutDown: false } dispatcher && !dispatcher.CheckAccess();

    private bool CanTouchNativeTrayOnCurrentThread()
    {
        if (_dispatcher is { IsAttached: true, IsShutDown: false } dispatcher)
        {
            return dispatcher.CheckAccess();
        }

        var ownerThread = Volatile.Read(ref _ownerThreadId);
        return ownerThread == 0 || ownerThread == Environment.CurrentManagedThreadId;
    }

    private void OnClicked() => Clicked?.Invoke();

    private void OnDoubleClicked() => DoubleClicked?.Invoke();
}
