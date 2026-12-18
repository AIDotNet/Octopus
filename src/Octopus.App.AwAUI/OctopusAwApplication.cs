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
        ChromeController = chromeController;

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
                };
        }

        if (shell is OctopusAwShell awShell && awShell.ChromeController.Window is null)
        {
            awShell.ChromeController = chromeController;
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
                desktop.MainWindow = mainWindow;
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = shell;
                break;
        }
    }

    public override void OnExit(int exitCode)
    {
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
