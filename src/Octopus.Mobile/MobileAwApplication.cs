using AwA.Arc;
using AwA.Arc.Mobile;
using AwA.Arc.QrCode;
using AwA.Arc.Special;
using AwA.Arc.Terminal;
using AwA.Arc.Video;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;

namespace Octopus.Mobile;

/// <summary>
/// The phone application. On a phone the shell is the single view; started on a desktop (the preview head) it sits in a
/// window the size of a phone. What it shows comes from <see cref="MobileHost"/>, which the head sets before.
/// </summary>
/// <param name="platform">The platform of a head that has its own window; the desktop preview finds it by itself.</param>
/// <param name="bridge">Replaces the platform's services (tests).</param>
public sealed class MobileAwApplication(PlatformBackend? platform = null, MobilePlatformBridge? bridge = null) : Application
{
    /// <summary>The preview window: a current phone's size in points.</summary>
    public const double PreviewWidth = 390;
    public const double PreviewHeight = 844;

    private BackgroundNotificationMonitor? _notificationMonitor;
    private LiveStatusCoordinator? _liveStatusCoordinator;
    private IAppearancePreference? _appearance;

    public MobileShell? Shell { get; private set; }

    public MobilePlatformBridge? PlatformBridge { get; private set; }

    public override void Initialize()
    {
        RegisterStyles();
        AttachPlatform(platform ?? Lifetime?.PlatformBackend);
        MobilePreferences.Current.ApplyTheme();
    }

    /// <summary>
    /// The styles of the controls the phone app uses, and its own after them: at the same specificity the later rule
    /// wins, so the order matters.
    /// </summary>
    public static void RegisterStyles()
    {
        ArcMobileControls.Register();
        ArcControls.RegisterPrimitives();
        ArcSpecialSurfacesControls.Register();
        ArcTerminalControls.Register();
        ArcQrCodeControls.Register();
        ArcVideoControls.Register();
        ArcTheme.Register();
        AwAUIGlobalStyles.Register();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        UiSynchronizationContext.Install();
        _notificationMonitor = new BackgroundNotificationMonitor(MobileHost.Workspace, static () => MobileHost.Notifications);
        MobileHost.NotificationMonitor = _notificationMonitor;
        _liveStatusCoordinator = new LiveStatusCoordinator(MobileHost.Workspace, static () => MobileHost.LiveStatus);
        MobileHost.LiveStatusCoordinator = _liveStatusCoordinator;

        Shell = CreateShell();
        switch (Lifetime)
        {
            case SingleViewApplicationLifetime single:
                FollowAppearance(single.Window.GetFeature<IAppearancePreference>());
                single.MainView = Shell;
                break;

            case DesktopApplicationLifetime desktop:
                if (PlatformBridge?.Platform is null) AttachPlatform(desktop.PlatformBackend);
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = "Octopus",
                    Size = new Size((float)PreviewWidth, (float)PreviewHeight),
                    MinWidth = 320,
                    MinHeight = 568,
                    Resizable = true,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                })
                {
                    Content = Shell,
                };
                break;
        }

        // Once per start and quietly: a newer version shows in the "Me" tab; nothing downloads without a tap.
        MobileHost.Updater.CheckQuietlyAsync().SafeFireAndForget("UPDATE");
    }

    public override void OnExit(int exitCode)
    {
        FollowAppearance(null);
        _notificationMonitor?.Dispose();
        _liveStatusCoordinator?.Dispose();
        MobileHost.NotificationMonitor = null;
        MobileHost.LiveStatusCoordinator = null;
        if (bridge is null) PlatformBridge?.Dispose();
        if (ReferenceEquals(MobileHost.PlatformBridge, PlatformBridge)) MobileHost.PlatformBridge = null;
        PlatformBridge = null;
        Shell = null;
    }

    public static MobileShell CreateShell() => new(MobileHost.Workspace, MobileHost.Account, MobileHost.OpenBrowser, MobileHost.Updater);

    /// <summary>The window of the desktop preview only exists after the application started; its head passes it on.</summary>
    public void FollowAppearance(IAppearancePreference? appearance)
    {
        _appearance?.PrefersDarkChanged -= OnPrefersDarkChanged;
        _appearance = appearance;
        if (appearance is null) return;
        appearance.PrefersDarkChanged += OnPrefersDarkChanged;
        OnPrefersDarkChanged(appearance.PrefersDark);
    }

    private void AttachPlatform(PlatformBackend? backend)
    {
        if (bridge is null) PlatformBridge?.Dispose();
        PlatformBridge = bridge ?? new MobilePlatformBridge(backend);
        MobileHost.PlatformBridge = PlatformBridge;
    }

    private static void OnPrefersDarkChanged(bool dark)
    {
        if (MobilePreferences.SystemPrefersDark == dark) return;
        MobilePreferences.SystemPrefersDark = dark;
        MobilePreferences.Current.ApplyTheme();
    }
}
