using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.QrCode;
using AwA.Arc.Terminal;
using AwA.Arc.Video;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AwAUI.Appearance;
using Octopus.App.AwAUI.Composition;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Runtime;
using Octopus.App.AwAUI.Shell;
using Octopus.App.AwAUI.Windows;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.AwAUI;

/// <summary>
/// Cross-platform AwAUI application entry point for Octopus.
/// Supports both isolated test construction (preserving backward compatibility for unit tests)
/// and live desktop runtime construction backed by <see cref="AwAppHost"/> and <see cref="AwWorkbenchRuntime"/>.
/// </summary>
public sealed class OctopusAwApplication : Application
{
    private readonly ISettingsStore _settings;
    private readonly PlatformBackend? _platform;
    private readonly Func<AwThemeService, Node>? _shellFactory;
    private readonly Func<AwWorkbenchRuntime, Node>? _liveShellFactory;
    private readonly bool _initialDarkOverride;
    private readonly ShutdownMode _shutdownMode;
    private readonly bool _useLiveHost;
    private IDisposable? _windowPlacementTracker;
    private Window? _trackedMainWindow;

    public OctopusAwApplication()
        : this(settings: null, platform: null, shellFactory: null, initialDarkOverride: false, shutdownMode: ShutdownMode.OnLastWindowClose)
    {
    }

    public OctopusAwApplication(
        ISettingsStore? settings = null,
        PlatformBackend? platform = null,
        Func<AwThemeService, Node>? shellFactory = null,
        bool initialDarkOverride = false,
        ShutdownMode shutdownMode = ShutdownMode.OnLastWindowClose)
    {
        _settings = settings ?? new VolatileSettingsStore();
        _platform = platform;
        _shellFactory = shellFactory;
        _initialDarkOverride = initialDarkOverride;
        _shutdownMode = shutdownMode;
        _useLiveHost = false;
    }

    private OctopusAwApplication(
        PlatformBackend? platform,
        Func<AwWorkbenchRuntime, Node>? liveShellFactory,
        bool initialDarkOverride,
        ShutdownMode shutdownMode)
    {
        _settings = new VolatileSettingsStore();
        _platform = platform;
        _liveShellFactory = liveShellFactory;
        _initialDarkOverride = initialDarkOverride;
        _shutdownMode = shutdownMode;
        _useLiveHost = true;
    }

    /// <summary>
    /// Creates an <see cref="OctopusAwApplication"/> wired to the real <see cref="AwAppHost"/> DI container
    /// and <see cref="AwWorkbenchRuntime"/> coordinator for desktop execution and end-to-end integration tests.
    /// </summary>
    public static OctopusAwApplication CreateLive(
        PlatformBackend? platform = null,
        Func<AwWorkbenchRuntime, Node>? liveShellFactory = null,
        bool initialDarkOverride = false,
        ShutdownMode shutdownMode = ShutdownMode.OnLastWindowClose) =>
        new(platform, liveShellFactory, initialDarkOverride, shutdownMode);

    /// <summary>Active runtime Arc + Octopus theme service for this application instance.</summary>
    public AwThemeService? ThemeService { get; private set; }

    /// <summary>Active platform service adapters bound to this application's host backend.</summary>
    public AwPlatformServices? PlatformServices { get; private set; }

    /// <summary>Active live workbench runtime coordinator when booted via <see cref="CreateLive"/>.</summary>
    public AwWorkbenchRuntime? Runtime { get; private set; }

    /// <summary>Active window chrome controller attached to the desktop main window.</summary>
    public AwWindowChromeController? ChromeController { get; private set; }

    /// <summary>Manager tracking detached frameless session windows owned by this application.</summary>
    public DetachedSessionWindowManager? DetachedWindows { get; private set; }

    /// <summary>True when <see cref="AwWindowPlacementTracker"/> is currently attached to the desktop main window.</summary>
    public bool IsWindowPlacementTracked => _windowPlacementTracker is not null;

    /// <summary>True when the desktop system tray icon has been attached and shown.</summary>
    public bool IsTrayAttached { get; private set; }

    private ISettingsStore EffectiveSettings => Runtime?.Settings ?? _settings;

    private bool IsHeadlessPlatform =>
        string.Equals((PlatformServices?.Platform ?? _platform)?.Name, "Headless", StringComparison.OrdinalIgnoreCase);

    public override void Initialize()
    {
        ArcBundleControls.Register();
        ArcEditorControls.Register();
        ArcDockControls.Register();
        ArcTerminalControls.Register();
        ArcVideoControls.Register();
        ArcQrCodeControls.Register();
        ArcTheme.Register();
        OctopusThemeStyles.Register();

        if (_useLiveHost)
        {
            if (_platform is not null && !AwAppHost.IsInitialized)
            {
                AwAppHost.PlatformBackend = _platform;
            }

            PlatformServices = AwAppHost.Get<AwPlatformServices>();
            ThemeService = AwAppHost.Get<AwThemeService>();
            Runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            Runtime.InitializeAsync().GetAwaiter().GetResult();
        }
        else
        {
            PlatformServices = new AwPlatformServices(_platform);
            ThemeService = new AwThemeService(_settings, PlatformServices.AppearancePreference);
        }

        if (_initialDarkOverride)
        {
            ThemeService.SetTheme("dark");
        }
        else
        {
            ThemeService.ApplyCurrent();
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var themeService = ThemeService ?? new AwThemeService(_settings);
        var chromeController = new AwWindowChromeController();
        var detachedWindows = new DetachedSessionWindowManager();
        ChromeController = chromeController;
        DetachedWindows = detachedWindows;

        Node shell;
        if (_useLiveHost && Runtime is not null)
        {
            shell = _liveShellFactory is not null
                ? _liveShellFactory(Runtime)
                : new OctopusAwShell
                {
                    Runtime = Runtime,
                    ThemeService = themeService,
                    ChromeController = chromeController,
                    DetachedWindows = detachedWindows,
                };
        }
        else
        {
            shell = _shellFactory is not null
                ? _shellFactory(themeService)
                : new OctopusAwShell
                {
                    ThemeService = themeService,
                    ChromeController = chromeController,
                    DetachedWindows = detachedWindows,
                };
        }

        if (shell is OctopusAwShell awShell)
        {
            if (awShell.ChromeController.Window is null)
            {
                awShell.ChromeController = chromeController;
            }

            awShell.DetachedWindows = detachedWindows;
        }

        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.ShutdownMode = _shutdownMode;
                var decorations = AwWindowChromeController.PreferredFramelessDecorations;
                var mainWindow = new Window(new WindowOptions
                {
                    Title = "Octopus",
                    Size = new Size(1280, 820),
                    MinWidth = 720,
                    MinHeight = 480,
                    Decorations = decorations,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                })
                {
                    Content = shell,
                };
                chromeController.Attach(mainWindow, decorations);

                var effectiveSettings = EffectiveSettings;
                _windowPlacementTracker = AwWindowPlacementTracker.Track(mainWindow, effectiveSettings);
                _trackedMainWindow = mainWindow;
                mainWindow.Activated += OnMainWindowActivated;

                desktop.MainWindow = mainWindow;

                if (!IsHeadlessPlatform && effectiveSettings.Current.Tray.Enabled)
                {
                    AttachTray(desktop);
                }

                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = shell;
                break;
        }
    }

    /// <summary>
    /// Attaches the desktop system tray icon (Show / Hide / Quit) and wires foreground restoration
    /// through <see cref="ChromeController"/> (<see cref="WindowsMinimizeRestoreGuard"/>).
    /// </summary>
    public bool AttachTray(DesktopApplicationLifetime desktop)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        if (IsTrayAttached || PlatformServices?.Tray is not { IsSupported: true } tray)
        {
            return IsTrayAttached;
        }

        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.TrayShow),
            RestoreMainWindowForeground));
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.AccountDevicesHide),
            () => desktop.MainWindow?.Hide()));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.TrayQuit),
            () => desktop.Shutdown(0)));

        tray.Clicked += RestoreMainWindowForeground;
        tray.DoubleClicked += RestoreMainWindowForeground;
        IsTrayAttached = tray.Show(
            toolTip: "Octopus",
            menu: menu,
            isTemplateIcon: OperatingSystem.IsMacOS());
        return IsTrayAttached;
    }

    public override void OnExit(int exitCode)
    {
        _trackedMainWindow?.Activated -= OnMainWindowActivated;
        _trackedMainWindow = null;

        _windowPlacementTracker?.Dispose();
        _windowPlacementTracker = null;

        DetachedWindows?.Dispose();
        DetachedWindows = null;

        if (IsTrayAttached && PlatformServices?.Tray is { } tray)
        {
            tray.Clicked -= RestoreMainWindowForeground;
            tray.DoubleClicked -= RestoreMainWindowForeground;
            tray.Hide();
            IsTrayAttached = false;
        }

        ChromeController?.Dispose();
        ChromeController = null;

        if (_useLiveHost)
        {
            Runtime?.Dispose();
            Runtime = null;
            AwAppHost.FlushStores();
            AwAppHost.Reset();
            ThemeService = null;
            PlatformServices = null;
            return;
        }

        ThemeService?.Dispose();
        ThemeService = null;
        PlatformServices?.Dispose();
        PlatformServices = null;
    }

    private void OnMainWindowActivated(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            ChromeController?.RestoreForeground();
        }
    }

    private void RestoreMainWindowForeground() => ChromeController?.RestoreForeground();

    private sealed class VolatileSettingsStore : ISettingsStore
    {
        private readonly AppSettingsModel _current = new();

        public AppSettingsModel Current => _current;

        public event EventHandler? Changed;

        public void Load()
        {
        }

        public void Update(Action<AppSettingsModel> mutate)
        {
            ArgumentNullException.ThrowIfNull(mutate);
            mutate(_current);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Flush()
        {
        }
    }
}
