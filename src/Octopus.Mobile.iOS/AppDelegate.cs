using Avalonia;
using Avalonia.iOS;
using Octopus.Mobile.Common;
using Octopus.Mobile.Remote;

namespace Octopus.Mobile.iOS;

/// <summary>The iOS app. The pages are the shared ones of src/Octopus.Mobile.</summary>
[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<MobileApp>
{
    private NSObject? _didEnterBackgroundObserver;
    private NSObject? _willEnterForegroundObserver;
    private NSObject? _sceneDidActivateObserver;
    private NSObject? _windowDidBecomeVisibleObserver;
    private NSObject? _memoryWarningObserver;
    private bool _themeSubscribed;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        _didEnterBackgroundObserver ??= UIApplication.Notifications.ObserveDidEnterBackground((_, _) => MobileHost.NotifyBackgrounded());
        _willEnterForegroundObserver ??= UIApplication.Notifications.ObserveWillEnterForeground((_, _) =>
        {
            ApplyNativeInterfaceStyle();
            MobileHost.NotifyForegrounded();
        });
        // With UIApplicationSceneManifest, UIWindow is created in AvaloniaSceneDelegate.WillConnect AFTER AfterSetup;
        // observing scene activation and window visibility ensures cold launch and scene reconnect pick up the theme.
        _sceneDidActivateObserver ??= UIScene.Notifications.ObserveDidActivate((_, _) => ApplyNativeInterfaceStyle());
        _windowDidBecomeVisibleObserver ??= UIWindow.Notifications.ObserveDidBecomeVisible((_, _) => ApplyNativeInterfaceStyle());
        _memoryWarningObserver ??= UIApplication.Notifications.ObserveDidReceiveMemoryWarning((_, _) => Diagnostics.MobileDiagnostics.NoteMemoryWarning("iOS.DidReceiveMemoryWarning"));
        if (!_themeSubscribed)
        {
            _themeSubscribed = true;
            MobilePreferences.Current.Changed += ApplyNativeInterfaceStyle;
        }
        return base.CustomizeAppBuilder(builder)
            .UseOctopusMobile()
            .AfterSetup(_ =>
            {
                Diagnostics.MobileDiagnostics.AttachDispatcher();
                ApplyNativeInterfaceStyle();
            });
    }

    private static void ApplyNativeInterfaceStyle()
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
}

public static class Program
{
    private static void Main(string[] args)
    {
        IosDiagnosticsPlatform.Install();
        UseRealHosts();
        UIApplication.Main(args, null, typeof(AppDelegate));
    }

    /// <summary>Before Avalonia starts: the real hosts and account, on this phone's keychain (<see cref="KeychainMobileStore"/>).</summary>
    private static void UseRealHosts()
    {
        // Library/Application Support: kept, backed up, never shown to the person in the Files app.
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Octopus");
        var store = new KeychainMobileStore(directory);
        var remote = new MobileRemote(store, DeviceName());
        remote.Load();
        MobileHost.Workspace = remote.Workspace;
        MobileHost.Account = remote.Account;
        MobileHost.OpenBrowser = OpenBrowser;
        MobileHost.SupportsAppleSignIn = true;
        MobileHost.SupportsExternalTopUp = false;
        MobileHost.NativeAppleSignIn = IosAuth.SignInWithAppleAsync;
        MobileHost.AuthenticateInBrowser = IosAuth.AuthenticateInBrowserAsync;
        MobileHost.ScanQrCode = IosQrScanner.ScanAsync;
        MobileHost.PickImage = IosImagePicker.PickAsync;
        MobileHost.Voice = new Voice.VoiceService(store, new IosSpeechDictation(), () => new IosAudioCapture(),
            account: remote.GetServerAsync, signedIn: () => remote.Account.IsSignedIn);
        MobileHost.Haptic = IosHaptics.Perform;
        MobileHost.SaveDownloadedFile = IosFileDownload.SaveAsync;
    }

    /// <summary>What a computer shows for this phone. Since iOS 16 the name the person gave it needs an entitlement; without, it is "iPhone".</summary>
    private static string DeviceName() => UIDevice.CurrentDevice.Name is { Length: > 0 } name ? name : "iPhone";

    // Only ever a web address (the sign-in page), handed to the system's browser.
    private static void OpenBrowser(Uri address)
    {
        if (address.Scheme is not ("https" or "http")) return;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            UIApplication.SharedApplication.OpenUrl(new NSUrl(address.AbsoluteUri), new UIApplicationOpenUrlOptions(), null));
    }
}
