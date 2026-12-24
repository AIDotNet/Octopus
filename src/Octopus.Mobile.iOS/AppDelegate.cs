using AwA.Arc;
using AwA.Arc.Fonts;
using AwA.Arc.Video;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.iOS;
using AwAUI.Platform;
using AwAUI.Rhi.Metal;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Voice;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Shared AwAUI single-view host attachment invoked by both <see cref="AppDelegate"/> and
/// <see cref="SceneDelegate"/> (iOS 27 <c>UIApplicationSceneManifest</c> lifecycle).
/// </summary>
internal static class IosHostBootstrap
{
    private static RenderBackend? s_renderer;

    /// <summary>Before the first window: what the app runs on, from this phone's keychain (or made-up data with --demo).</summary>
    public static void ConfigureProcess(bool demo)
    {
        IosDiagnosticsPlatform.Install();
        ArcVideo.Backend = IosVideoBackend.Instance;

        MobileHost.OpenBrowser = OpenBrowser;
        MobileHost.SupportsAppleSignIn = true;
        MobileHost.SupportsExternalTopUp = false;
        MobileHost.Haptic = IosHaptics.Perform;
        var notifications = new IosNotificationPlatform();
        MobileHost.Notifications = notifications;
        MobileHost.LiveStatus = new IosLiveStatusPlatform();
        var systemTools = new IosSystemToolsPlatform();
        MobileHost.SystemTools = systemTools;

        // Library/Application Support: kept, backed up, never shown to the person in the Files app.
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Octopus");
        Directory.CreateDirectory(directory);
        if (demo)
        {
            MobilePreferences.Current.Load(directory);
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            var store = new KeychainMobileStore(directory);
            var remote = new MobileRemote(store, DeviceName());
            remote.Load();
            MobileHost.Workspace = remote.Workspace;
            MobileHost.Account = remote.Account;
            MobileHost.NativeAppleSignIn = IosAuth.SignInWithAppleAsync;
            MobileHost.AuthenticateInBrowser = IosAuth.AuthenticateInBrowserAsync;
            MobileHost.ScanQrCode = IosQrScanner.ScanAsync;
            MobileHost.PickImage = IosImagePicker.PickAsync;
            MobileHost.Voice = new VoiceService(store, new IosSpeechDictation(), () => new IosAudioCapture(),
                account: remote.GetServerAsync, signedIn: () => remote.Account.IsSignedIn);
            var widgetDirectory = IosSystemToolsPlatform.ResolveWidgetSnapshotDirectory(directory);
            MobileHost.WidgetSnapshot = new JsonMobileWidgetSnapshotStore(widgetDirectory, _ => systemTools.RefreshSystemTools());
            systemTools.SyncControlCenterOverridesToPreferences();
            MobileHost.PushTokens = new IosPushTokenProvider();
            MobileHost.SaveDownloadedFile = IosFileDownload.SaveAsync;
        }

        notifications.InstallDelegate();
    }

    /// <summary>What a computer shows for this phone. Since iOS 16 the name the person gave it needs an entitlement; without, it is "iPhone".</summary>
    private static string DeviceName() => UIDevice.CurrentDevice.Name?.Trim() is { Length: > 0 } name ? name : "iPhone";

    public static void SyncControlCenterOverrides() => (MobileHost.SystemTools as IosSystemToolsPlatform)?.SyncControlCenterOverridesToPreferences();

    public static void SyncMuteToControlCenter() => (MobileHost.SystemTools as IosSystemToolsPlatform)?.SyncPreferencesMuteToControlCenter();

    public static IDisposable Attach(IosPlatform platform)
    {
        var window = (IosWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile",
        });

        // Prefer hardware Metal GPU rendering on iOS with automatic fallback to software rasterization.
        const long mib = 1024L * 1024L;
        var renderer = MetalRenderer.Create(preferGpu: true);
        renderer.ConfigureCacheOptions(new RenderCacheOptions
        {
            MaxGpuResourceBytes = 32 * mib,
            MaxGpuImageCacheBytes = 12 * mib,
            MaxGpuLayerCacheBytes = 10 * mib,
            MaxRasterImageCacheBytes = 12 * mib,
            MaxGlyphCacheBytes = 4 * mib,
        });
        s_renderer = renderer;

        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        fonts.SystemFonts = platform.GetService<SystemFontProvider>() ?? SystemFonts.Default;
        var textEngine = new DefaultTextEngine(fonts);

        var application = new MobileAwApplication(platform: platform);
        var lifetime = new SingleViewApplicationLifetime(window, platform, renderer, textEngine)
        {
            HostConfigured = host =>
            {
                host.Root.UseArcFonts();
                ArcTheme.Attach(host.Root);

                if (application.PlatformBridge is { } bridge)
                {
                    bridge.AttachWindow(window);
                    host.SafeAreaChanged += bridge.SafeArea.UpdateSafeArea;
                }

                // The application follows the window's dark mode by itself (MobileAwApplication.FollowAppearance).
                ApplyNativeInterfaceStyle();
            },
        };

        var attachment = lifetime.Attach(application);
        return new IosHostSession(attachment, renderer);
    }

    public static void ApplyNativeInterfaceStyle()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            var style = MobilePreferences.Current.ThemeMode switch
            {
                MobileThemeMode.Dark => UIUserInterfaceStyle.Dark,
                MobileThemeMode.Light => UIUserInterfaceStyle.Light,
                _ => UIUserInterfaceStyle.Unspecified,
            };
            foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
            {
                if (scene is UIWindowScene windowScene)
                {
                    foreach (var window in windowScene.Windows)
                    {
                        window.OverrideUserInterfaceStyle = style;
                    }
                }
            }
        });
    }

    public static void TrimMemory() => s_renderer?.TrimMemory(aggressive: true);

    private static void OpenBrowser(Uri address)
    {
        if (address.Scheme is not ("https" or "http")) return;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            UIApplication.SharedApplication.OpenUrl(new NSUrl(address.AbsoluteUri), new UIApplicationOpenUrlOptions(), null));
    }

    private sealed class IosHostSession(IDisposable attachment, RenderBackend renderer) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (ReferenceEquals(s_renderer, renderer))
            {
                s_renderer = null;
            }
            attachment.Dispose();
            renderer.Dispose();
        }
    }
}

/// <summary>
/// iOS UIApplicationDelegate built on <see cref="AwAUIAppDelegate"/> with scene configuration,
/// background grace task, <c>NWPathMonitor</c> network transitions, and Control Center sync.
/// </summary>
[Register("AppDelegate")]
public sealed class AppDelegate : AwAUIAppDelegate
{
    private static readonly TimeSpan BackgroundSocketGraceWindow = TimeSpan.FromSeconds(28);

    private Network.NWPathMonitor? _networkMonitor;
    private bool _networkPathSeen;
    private nint _backgroundTaskId = UIApplication.BackgroundTaskInvalid;
    private CancellationTokenSource? _backgroundGraceCts;
    private NSObject? _memoryWarningObserver;
    private bool _prefsSubscribed;

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        StartNetworkMonitor();
        if (!_prefsSubscribed)
        {
            _prefsSubscribed = true;
            MobilePreferences.Current.Changed += OnPreferencesChanged;
        }

        _memoryWarningObserver ??= UIApplication.Notifications.ObserveDidReceiveMemoryWarning((_, _) =>
        {
            MobileDiagnostics.NoteMemoryWarning("iOS.DidReceiveMemoryWarning");
            IosHostBootstrap.TrimMemory();
        });

        var launched = base.FinishedLaunching(application, launchOptions);
        MobileDiagnostics.AttachDispatcher();
        if (MobileHost.PushTokens is IosPushTokenProvider) application.RegisterForRemoteNotifications();
        return launched;
    }

    [Export("application:didRegisterForRemoteNotificationsWithDeviceToken:")]
    public void RegisteredForRemoteNotifications(UIApplication application, NSData deviceToken) =>
        (MobileHost.PushTokens as IosPushTokenProvider)?.UpdateApnsDeviceToken(deviceToken);

    [Export("application:didFailToRegisterForRemoteNotificationsWithError:")]
    public void FailedToRegisterForRemoteNotifications(UIApplication application, NSError error) =>
        MobileDiagnostics.Warn("PUSH", $"APNs registration unavailable: {error.LocalizedDescription}");

    public override UISceneConfiguration GetConfiguration(
        UIApplication application,
        UISceneSession connectingSceneSession,
        UISceneConnectionOptions options)
    {
        var config = new UISceneConfiguration("Default Configuration", connectingSceneSession.Role)
        {
            DelegateType = typeof(SceneDelegate),
        };
        return config;
    }

    protected override IDisposable? OnAttachPlatform(IosPlatform platform) =>
        IosHostBootstrap.Attach(platform);

    public override void DidEnterBackground(UIApplication application)
    {
        base.DidEnterBackground(application);
        IosHostBootstrap.TrimMemory();
        MobileHost.RefreshLiveStatus();
        BeginBackgroundGraceTask();
        MobileHost.NotifyBackgrounded();
    }

    public override void WillEnterForeground(UIApplication application)
    {
        base.WillEnterForeground(application);
        EndBackgroundGraceTask();
        IosHostBootstrap.ApplyNativeInterfaceStyle();
        IosHostBootstrap.SyncControlCenterOverrides();
        MobileHost.NotifyForegrounded();
        MobileHost.RefreshLiveStatus();
    }

    private static void OnPreferencesChanged()
    {
        IosHostBootstrap.ApplyNativeInterfaceStyle();
        IosHostBootstrap.SyncMuteToControlCenter();
    }

    private void StartNetworkMonitor()
    {
        if (_networkMonitor is not null) return;
        try
        {
            var monitor = new Network.NWPathMonitor();
            monitor.SetQueue(CoreFoundation.DispatchQueue.DefaultGlobalQueue);
            monitor.SnapshotHandler = path =>
            {
                if (!_networkPathSeen)
                {
                    _networkPathSeen = true;
                    return;
                }

                if (path.Status == Network.NWPathStatus.Satisfied)
                {
                    MobileHost.NotifyNetworkChanged();
                }
            };
            monitor.Start();
            _networkMonitor = monitor;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }
    }

    private void BeginBackgroundGraceTask()
    {
        EndBackgroundGraceTask();
        try
        {
            var taskId = UIApplication.SharedApplication.BeginBackgroundTask(
                "OctopusBackgroundNotifications",
                EndBackgroundGraceTask);
            if (taskId == UIApplication.BackgroundTaskInvalid) return;
            _backgroundTaskId = taskId;

            var cts = new CancellationTokenSource();
            _backgroundGraceCts = cts;
            _ = Task.Delay(BackgroundSocketGraceWindow, cts.Token).ContinueWith(
                t =>
                {
                    if (!t.IsCanceled)
                    {
                        UIApplication.SharedApplication.BeginInvokeOnMainThread(EndBackgroundGraceTask);
                    }
                },
                TaskScheduler.Default);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }
    }

    private void EndBackgroundGraceTask()
    {
        var cts = Interlocked.Exchange(ref _backgroundGraceCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }

        var taskId = _backgroundTaskId;
        if (taskId == UIApplication.BackgroundTaskInvalid) return;
        _backgroundTaskId = UIApplication.BackgroundTaskInvalid;
        try
        {
            UIApplication.SharedApplication.EndBackgroundTask(taskId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }
    }
}

/// <summary>
/// UIWindowSceneDelegate built on <see cref="AwAUISceneDelegate"/> for modern UIKit scene lifecycles.
/// </summary>
[Register("SceneDelegate")]
public sealed class SceneDelegate : AwAUISceneDelegate
{
    protected override IDisposable? OnAttachPlatform(IosPlatform platform) =>
        IosHostBootstrap.Attach(platform);

    public override void DidBecomeActive(UIScene scene)
    {
        base.DidBecomeActive(scene);
        IosHostBootstrap.ApplyNativeInterfaceStyle();
        IosHostBootstrap.SyncControlCenterOverrides();
        MobileHost.NotifyForegrounded();
        MobileHost.RefreshLiveStatus();
    }

    public override void DidEnterBackground(UIScene scene)
    {
        base.DidEnterBackground(scene);
        IosHostBootstrap.TrimMemory();
        MobileHost.RefreshLiveStatus();
        MobileHost.NotifyBackgrounded();
    }
}

public static class Program
{
    private static void Main(string[] args)
    {
        var isDemo = args.Contains("--demo", StringComparer.OrdinalIgnoreCase)
            || NSProcessInfo.ProcessInfo.Arguments.Contains("--demo", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("OCTOPUS_DEMO"), "1", StringComparison.Ordinal);
        IosHostBootstrap.ConfigureProcess(isDemo);
        IosApplication.Configure(IosHostBootstrap.Attach);
        UIApplication.Main(args, null, typeof(AppDelegate));
    }
}
