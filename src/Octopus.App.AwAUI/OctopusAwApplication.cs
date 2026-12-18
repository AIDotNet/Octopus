using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.Terminal;
using AwA.Arc.Video;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AwAUI.Appearance;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Shell;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.AwAUI;

/// <summary>
/// Cross-platform AwAUI application entry point for Octopus.
/// Supports both <see cref="DesktopApplicationLifetime"/> and <see cref="SingleViewApplicationLifetime"/>
/// while maintaining 1:1 visual parity with <c>AwAUI.Arc</c>.
/// </summary>
public sealed class OctopusAwApplication : Application
{
    private readonly ISettingsStore _settings;
    private readonly PlatformBackend? _platform;
    private readonly Func<AwThemeService, Node>? _shellFactory;
    private readonly bool _initialDarkOverride;
    private readonly ShutdownMode _shutdownMode;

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
    }

    /// <summary>Active runtime Arc + Octopus theme service for this application instance.</summary>
    public AwThemeService? ThemeService { get; private set; }

    /// <summary>Active platform service adapters bound to this application's host backend.</summary>
    public AwPlatformServices? PlatformServices { get; private set; }

    public override void Initialize()
    {
        ArcBundleControls.Register();
        ArcEditorControls.Register();
        ArcDockControls.Register();
        ArcTerminalControls.Register();
        ArcVideoControls.Register();
        ArcTheme.Register();
        OctopusThemeStyles.Register();

        PlatformServices = new AwPlatformServices(_platform);
        ThemeService = new AwThemeService(_settings, PlatformServices.AppearancePreference);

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
        var shell = _shellFactory is not null
            ? _shellFactory(themeService)
            : new OctopusAwShell { ThemeService = themeService };

        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.ShutdownMode = _shutdownMode;
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = "Octopus",
                    Size = new Size(1280, 820),
                    MinWidth = 720,
                    MinHeight = 480,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                })
                {
                    Content = shell,
                };
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = shell;
                break;
        }
    }

    public override void OnExit(int exitCode)
    {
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
