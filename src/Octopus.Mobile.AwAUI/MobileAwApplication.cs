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
using Octopus.Mobile.Demo;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile;

/// <summary>Outcome of invoking native iOS Sign in with Apple (<c>ASAuthorizationController</c>).</summary>
public enum NativeAppleSignInStatus
{
    Succeeded,
    Cancelled,
    Unavailable,
    Failed,
}

public sealed record NativeAppleSignInResult(
    NativeAppleSignInStatus Status,
    string? IdentityToken = null,
    string? AuthorizationCode = null,
    string? FullName = null,
    string? ErrorMessage = null);

/// <summary>
/// Shared platform-host seam configured by Android, iOS, HarmonyOS, Desktop preview, or Headless tests
/// before <see cref="MobileAwApplication"/> starts. Defaults to deterministic in-memory demo data.
/// </summary>
public static class MobileHost
{
    private static readonly object DeepLinkGate = new();
    private static Uri? s_pendingDeepLink;
    private static int s_backgrounded;

    public static IRemoteWorkspace Workspace { get; set; } = new DemoWorkspace();
    public static IAccountSession Account { get; set; } = new DemoAccount();
    public static MobileUpdater Updater { get; set; } = MobileUpdater.Unsupported;
    public static MobileVoiceService Voice { get; set; } = new();
    public static Action<Uri> OpenBrowser { get; set; } = static _ => { };
    public static Func<Task<string?>>? ScanQrCode { get; set; }
    public static bool SupportsAppleSignIn { get; set; } = OperatingSystem.IsIOS();
    public static bool SupportsExternalTopUp { get; set; } = !OperatingSystem.IsIOS();
    public static Func<CancellationToken, Task<NativeAppleSignInResult>>? NativeAppleSignIn { get; set; }
    public static MobilePlatformBridge? PlatformBridge { get; internal set; }

    public static bool IsBackgrounded => Volatile.Read(ref s_backgrounded) != 0;

    public static event Action<Uri>? DeepLinkReceived;
    public static event Action? Backgrounded;
    public static event Action? Foregrounded;

    public static void NotifyBackgrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 1) != 0) return;
        Workspace.OnAppBackgrounded();
        Backgrounded?.Invoke();
    }

    public static void NotifyForegrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 0) == 0) return;
        Workspace.OnAppForegrounded();
        Foregrounded?.Invoke();
    }

    public static void NotifyNetworkChanged()
    {
        if (IsBackgrounded) return;
        Workspace.OnNetworkChanged();
    }

    public static void HandleDeepLink(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;

        Action<Uri>? handlers;
        lock (DeepLinkGate)
        {
            handlers = DeepLinkReceived;
            if (handlers is null)
            {
                s_pendingDeepLink = uri;
            }
        }
        handlers?.Invoke(uri);
    }

    internal static Uri? TakePendingDeepLink()
    {
        lock (DeepLinkGate)
        {
            var pending = s_pendingDeepLink;
            s_pendingDeepLink = null;
            return pending;
        }
    }

    internal static void ResetForTests()
    {
        lock (DeepLinkGate)
        {
            s_pendingDeepLink = null;
        }
        Interlocked.Exchange(ref s_backgrounded, 0);
        Workspace = new DemoWorkspace();
        Account = new DemoAccount();
        Updater = MobileUpdater.Unsupported;
        Voice = new MobileVoiceService();
        OpenBrowser = static _ => { };
        ScanQrCode = null;
    }
}

/// <summary>
/// Cross-platform AwAUI mobile application entry point.
/// Registers all Arc &amp; Arc.Mobile controls, attaches <see cref="MobilePlatformBridge"/> to
/// <see cref="SingleViewApplicationLifetime"/> (phones) or <see cref="DesktopApplicationLifetime"/> (preview),
/// and mounts <see cref="MobileAwShell"/>.
/// </summary>
public sealed class MobileAwApplication : Application
{
    public const double PreviewWidth = 390;
    public const double PreviewHeight = 844;

    private readonly PlatformBackend? _platform;
    private readonly MobilePlatformBridge? _explicitBridge;
    private readonly Func<MobileAwShell>? _shellFactory;
    private readonly bool _ownsBridge;

    public MobileAwApplication()
        : this(platform: null, bridge: null, shellFactory: null)
    {
    }

    public MobileAwApplication(
        PlatformBackend? platform = null,
        MobilePlatformBridge? bridge = null,
        Func<MobileAwShell>? shellFactory = null)
    {
        _platform = platform;
        _explicitBridge = bridge;
        _ownsBridge = bridge is null;
        _shellFactory = shellFactory;
    }

    public MobilePlatformBridge? PlatformBridge { get; private set; }

    public MobileAwShell? Shell { get; private set; }

    public override void Initialize()
    {
        ArcMobileControls.Register();
        ArcBundleControls.Register();
        ArcTerminalControls.Register();
        ArcVideoControls.Register();
        ArcQrCodeControls.Register();
        ArcSpecialControls.Register();
        ArcTheme.Register();
        MobileThemeStyles.Register();

        PlatformBridge = _explicitBridge ?? new MobilePlatformBridge(_platform);
        MobileHost.PlatformBridge = PlatformBridge;

        MobilePreferences.Current.ApplyLanguage();
        MobilePreferences.Current.ApplyTheme();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var bridge = PlatformBridge ?? new MobilePlatformBridge(_platform);
        PlatformBridge = bridge;
        MobileHost.PlatformBridge = bridge;

        var shell = _shellFactory is not null
            ? _shellFactory()
            : CreateShell(bridge);
        Shell = shell;

        switch (Lifetime)
        {
            case SingleViewApplicationLifetime singleView:
                bridge.AttachWindow(singleView.Window);
                singleView.MainView = shell;
                break;

            case DesktopApplicationLifetime desktop:
                var window = new Window(new WindowOptions
                {
                    Title = "Octopus Mobile",
                    Size = new Size((float)PreviewWidth, (float)PreviewHeight),
                    MinWidth = 320,
                    MinHeight = 568,
                    Resizable = true,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                })
                {
                    Content = shell,
                };
                desktop.MainWindow = window;
                break;
        }
    }

    public override void OnExit(int exitCode)
    {
        if (_ownsBridge)
        {
            PlatformBridge?.Dispose();
        }
        if (ReferenceEquals(MobileHost.PlatformBridge, PlatformBridge))
        {
            MobileHost.PlatformBridge = null;
        }
        PlatformBridge = null;
        Shell = null;
    }

    public static MobileAwShell CreateShell(MobilePlatformBridge? bridge = null) =>
        new(
            MobileHost.Workspace,
            MobileHost.Account,
            MobileHost.Updater,
            MobileHost.Voice,
            bridge ?? MobileHost.PlatformBridge ?? new MobilePlatformBridge());
}
