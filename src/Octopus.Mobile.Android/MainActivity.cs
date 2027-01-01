using System.Net;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Opengl;
using Android.Runtime;
using Android.Util;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwA.Arc.Video;
using AwAUI.Android;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Platform;
using AwAUI.Rhi.Gles;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Remote.Desktop.Odp;
using Octopus.Remote.Relay;
using AndroidBuild = Android.OS.Build;
using AndroidContext = Android.Content.Context;
using SystemUri = System.Uri;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android process entry point: initializes bundled TLS roots, hardware-backed Android Keystore secret store,
/// preferences, and <see cref="MobileHost"/> platform hooks before <see cref="MainActivity"/> mounts AwAUI.
/// </summary>
[global::Android.App.Application]
public sealed class AndroidApp : global::Android.App.Application
{
    public AndroidApp(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();

        // First, so that crashes while starting, native exits and early network errors are recorded.
        AndroidDiagnosticsPlatform.Install(this);
        ConfigureBundledRoots();

        RelayHttp.HandlerFactory = static automaticDecompression => new BundledRootsAndroidMessageHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = automaticDecompression ? DecompressionMethods.All : DecompressionMethods.None,
        };

        ConfigureHost(this);
        OdpVideoDecoderRegistry.RegisterFactory(static () => new AndroidMediaCodecH264Decoder());
    }

    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.RunningLow) MobileDiagnostics.NoteMemoryWarning($"Android.OnTrimMemory.{level}");
    }

    private void ConfigureBundledRoots()
    {
        try
        {
            using var stream = Resources?.OpenRawResource(Resource.Raw.ca_roots);
            if (stream is null) return;
            using var reader = new StreamReader(stream);
            var roots = RelayHttp.LoadPemCertificates(reader.ReadToEnd());
            if (roots.Count > 0)
            {
                AndroidTlsTrust.Initialize(roots);
                RelayHttp.WebSocketCertificateChainPolicyFactory = AndroidTlsTrust.CreateWebSocketChainPolicy;
                RelayHttp.WebSocketCertificateValidationCallback = null;
            }
        }
        catch (Exception ex) when (ex is IOException or Java.Lang.Exception)
        {
            MobileDiagnostics.Warn("NET", $"Could not load bundled root CAs: {ex.Message}");
        }
    }

    private static void ConfigureHost(AndroidContext context)
    {
        // The app's own files folder: no other app can read it, and it goes with the app when it is removed.
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "octopus");
        Directory.CreateDirectory(directory);

        var store = new KeystoreMobileStore(directory);
        var remote = new MobileRemote(store, DeviceName());
        remote.Load();
        MobileHost.Workspace = remote.Workspace;
        MobileHost.Account = remote.Account;
        remote.SetLanAccessProvider(MainActivity.EnsureLanAccessAsync);
        WifiNetworkObserver.Register(context, remote, static () => MainActivity.EnsureLanAccessAsync(interactive: false));

        ArcVideo.Backend = AndroidVideoBackend.Instance;
        MobileHost.OpenBrowser = address => OpenBrowser(context, address);
        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;
        MobileHost.ScanQrCode = () => AndroidQrScanner.ScanAsync(context);
        MobileHost.SuppressBackgroundTransition = static () => AndroidQrScanner.IsActive;
        MobileHost.Voice = new VoiceService(store, new AndroidSpeechDictation(context), () => new AndroidAudioCapture(),
            account: remote.GetServerAsync, signedIn: () => remote.Account.IsSignedIn);
        MobileHost.Haptic = AndroidHaptics.Perform;
        MobileHost.Notifications = new AndroidNotificationPlatform(context);
        MobileHost.LiveStatus = new AndroidLiveStatusPlatform(context);
        MobileHost.PushTokens = new AndroidPushTokenProvider(directory);
        MobileHost.SystemTools = new AndroidSystemToolsPlatform(context);
        MobileHost.WidgetSnapshot = new JsonMobileWidgetSnapshotStore(directory, _ => MobileHost.SystemTools.RefreshSystemTools());
        MobileHost.Updater = MobileUpdater.Create(new AndroidUpdatePlatform(context), MobileHost.OpenBrowser);
        MobileHost.SaveDownloadedFile = (storage, sourcePath, fileName, mimeType, ct) =>
            AndroidFileDownload.SaveAsync(context, storage, sourcePath, fileName, mimeType, ct);
    }

    /// <summary>What a computer shows for this phone: "Google Pixel 9", the maker and the model.</summary>
    private static string DeviceName()
    {
        var maker = AndroidBuild.Manufacturer ?? "";
        var model = AndroidBuild.Model ?? "Android";
        return model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) || maker.Length == 0
            ? model
            : $"{char.ToUpperInvariant(maker[0])}{maker[1..]} {model}";
    }

    private static void OpenBrowser(AndroidContext context, SystemUri address)
    {
        if (address.Scheme is not ("https" or "http")) return;
        var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(address.AbsoluteUri));
        intent.AddFlags(ActivityFlags.NewTask);
        try
        {
            context.StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
        }
    }
}

/// <summary>
/// Main Android Activity built on <see cref="AwAUIAndroidActivity"/>:
/// hosts <see cref="MobileAwApplication"/> via <see cref="SingleViewApplicationLifetime"/>,
/// wires edge-to-edge safe areas, system bars, predictive back navigation, network change monitoring,
/// deep links, share intents, and native ML Kit QR scanning.
/// </summary>
[Activity(
    Label = "Octopus",
    MainLauncher = true,
    Icon = "@mipmap/octopus",
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density
        | ConfigChanges.FontScale
        | ConfigChanges.Keyboard
        | ConfigChanges.KeyboardHidden,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable], DataScheme = "octopus")]
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeType = "text/plain", Label = "Octopus")]
[MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
public sealed class MainActivity : AwAUIAndroidActivity
{
    private ConnectivityManager? _connectivityManager;
    private ConnectivityManager.NetworkCallback? _networkCallback;
    private RenderBackend? _renderer;
    private MobilePlatformBridge? _platformBridge;
    private AndroidWindow? _window;

    internal static WeakReference<MainActivity>? Current { get; private set; }

    internal static Task<bool> EnsureLanAccessAsync(bool interactive = false)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(37)) return Task.FromResult(true);
        if (MobileHost.IsBackgrounded || Current is not { } current || !current.TryGetTarget(out var activity)
            || activity.IsFinishing || activity.IsDestroyed)
        {
            return Task.FromResult(false);
        }

        const string permission = global::Android.Manifest.Permission.AccessLocalNetwork;
        if (!interactive && activity.ShouldShowRequestPermissionRationale(permission)) return Task.FromResult(false);
        return AndroidPermissions.EnsureAsync(permission);
    }

    protected override IDisposable? OnAttachPlatform(AndroidPlatform platform, Bundle? savedInstanceState)
    {
        Current = new WeakReference<MainActivity>(this);
        RegisterNetworkCallback();
        DispatchCustomIntent(Intent);

        var window = (AndroidWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile",
        });

        // Prefer hardware OpenGL ES 3 rendering on real Android GPUs (Adreno/Mali/Immortalis/host GPU).
        // When the OS GLES driver is CPU-emulated (e.g., Android Emulator SwiftShader/ANGLE or llvmpipe),
        // GlesRenderer disables PartialRaster and takes 2+ seconds per frame through software Vulkan/ANGLE;
        // AwAUI's native SoftwareRenderBackend with PartialRaster + FramebufferShift is orders of magnitude faster.
        const long mib = 1024L * 1024L;
        var glRenderer = ProbeGlRendererName();
        var useSoftware = IsSoftwareEmulatedGlRenderer(glRenderer);
        MobileHost.PreferReducedGlassEffects = useSoftware;
        MobileHost.PreferReducedMotion = useSoftware;
        var renderer = GlesRenderer.CreateDeferred(preferGpu: !useSoftware);
        renderer.ConfigureCacheOptions(new RenderCacheOptions
        {
            MaxGpuResourceBytes = 32 * mib,
            MaxGpuImageCacheBytes = 12 * mib,
            MaxGpuLayerCacheBytes = 10 * mib,
            MaxRasterImageCacheBytes = 12 * mib,
            MaxGlyphCacheBytes = 4 * mib,
        });
        _renderer = renderer;
        // Software fallback keeps the UI correct but costs 15+ ms per frame on a phone; without a log entry it just looks slow.
        renderer.Degraded += static message => Log.Warn("OctopusApp", "AwAUI renderer degraded: " + message);
        _window = window;
        Log.Info("OctopusApp", $"Android GL_RENDERER='{glRenderer ?? "(unknown)"}' -> selected AwAUI renderer='{renderer.Name}'");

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
                    _platformBridge = bridge;
                    bridge.AttachWindow(window);
                    host.SafeAreaChanged += bridge.SafeArea.UpdateSafeArea;
                    SyncSystemBarInsets(bridge);
                }

                // The application follows the window's dark mode and sets the system bars by itself.
            },
        };

        var attachment = lifetime.Attach(application);
        Window?.DecorView?.Post(() =>
        {
            Window?.DecorView?.RequestApplyInsets();
            if (_platformBridge is { } bridge)
            {
                SyncSystemBarInsets(bridge);
            }

            if (_renderer is GlesRenderBackend gles)
            {
                Log.Info("OctopusApp", $"AwAUI Android renderer: {gles.Name} (fallback={gles.IsSoftwareFallback}, reason={gles.FallbackReason ?? "none"})");
            }
        });
        return new AndroidHostSession(attachment, renderer, () =>
        {
            _renderer = null;
            _platformBridge = null;
            _window = null;
            UnregisterNetworkCallback();
        });
    }

    private static bool IsSoftwareEmulatedGlRenderer(string? glRenderer)
    {
        var env = Environment.GetEnvironmentVariable("AWAUI_RENDERER")?.Trim();
        if (string.Equals(env, "software", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(env, "gles", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "gpu", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(glRenderer)) return false;
        return glRenderer.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase)
            || glRenderer.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
            || glRenderer.Contains("softpipe", StringComparison.OrdinalIgnoreCase)
            || glRenderer.Contains("Software", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ProbeGlRendererName()
    {
        EGLDisplay? display = null;
        EGLSurface? surface = null;
        EGLContext? context = null;
        try
        {
            display = EGL14.EglGetDisplay(EGL14.EglDefaultDisplay);
            if (display is null || display == EGL14.EglNoDisplay) return null;

            var version = new int[2];
            if (!EGL14.EglInitialize(display, version, 0, version, 1)) return null;

            int[] configAttribs =
            [
                EGL14.EglRenderableType, EGL14.EglOpenglEs2Bit,
                EGL14.EglSurfaceType, EGL14.EglPbufferBit,
                EGL14.EglNone,
            ];
            var configs = new EGLConfig[1];
            var numConfigs = new int[1];
            if (!EGL14.EglChooseConfig(display, configAttribs, 0, configs, 0, 1, numConfigs, 0)
                || numConfigs[0] <= 0
                || configs[0] is null)
            {
                return null;
            }

            int[] contextAttribs = [EGL14.EglContextClientVersion, 2, EGL14.EglNone];
            context = EGL14.EglCreateContext(display, configs[0], EGL14.EglNoContext, contextAttribs, 0);
            if (context is null || context == EGL14.EglNoContext) return null;

            int[] surfaceAttribs = [EGL14.EglWidth, 1, EGL14.EglHeight, 1, EGL14.EglNone];
            surface = EGL14.EglCreatePbufferSurface(display, configs[0], surfaceAttribs, 0);
            if (surface is null || surface == EGL14.EglNoSurface) return null;

            if (!EGL14.EglMakeCurrent(display, surface, surface, context)) return null;
            return GLES20.GlGetString(GLES20.GlRenderer);
        }
        catch (Java.Lang.Exception)
        {
            return null;
        }
        finally
        {
            if (display is not null && display != EGL14.EglNoDisplay)
            {
                EGL14.EglMakeCurrent(display, EGL14.EglNoSurface, EGL14.EglNoSurface, EGL14.EglNoContext);
                if (surface is not null && surface != EGL14.EglNoSurface)
                {
                    EGL14.EglDestroySurface(display, surface);
                }

                if (context is not null && context != EGL14.EglNoContext)
                {
                    EGL14.EglDestroyContext(display, context);
                }

                EGL14.EglTerminate(display);
            }
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        Current = new WeakReference<MainActivity>(this);
        MobileHost.NotifyForegrounded();
        Window?.DecorView?.RequestApplyInsets();
        if (_platformBridge is { } bridge)
        {
            SyncSystemBarInsets(bridge);
        }
    }

    public override bool DispatchKeyEvent(global::Android.Views.KeyEvent? e)
    {
        // Some numeric keyboards send key events instead of commitText. AwAUI 0.3.29
        // skips text dispatch for those events while an input client is attached.
        if (e is { Action: global::Android.Views.KeyEventActions.Down, IsCtrlPressed: false, IsAltPressed: false, IsMetaPressed: false }
            && _window?.TextInput?.Client is { Options.InputMode: TextInputMode.Numeric, Options.IsReadOnly: false } client
            && e.UnicodeChar is >= '0' and <= '9' and var digit)
        {
            client.Commit(((char)digit).ToString());
            return true;
        }

        return base.DispatchKeyEvent(e);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus && _platformBridge is { } bridge)
        {
            SyncSystemBarInsets(bridge);
        }
    }

    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.RunningLow)
        {
            _renderer?.TrimMemory(aggressive: level >= TrimMemory.UiHidden);
        }
    }

    protected override void OnStop()
    {
        base.OnStop();
        // Launching our own full-screen QrScannerActivity covers MainActivity without leaving the app.
        if (!AndroidQrScanner.IsActive)
        {
            _renderer?.TrimMemory(aggressive: true);
            MobileHost.NotifyBackgrounded();
        }
    }

    private void SyncSystemBarInsets(MobilePlatformBridge bridge)
    {
        bridge.RefreshSafeAreaFromWindow();
        var decorView = Window?.DecorView;
        var rootInsets = decorView?.RootWindowInsets;
        if (rootInsets is null) return;

        var density = Math.Max(1.0, _window?.RenderScale ?? Resources?.DisplayMetrics?.Density ?? 1.0);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var bars = rootInsets.GetInsets(global::Android.Views.WindowInsets.Type.SystemBars() | global::Android.Views.WindowInsets.Type.DisplayCutout());
            if (bars is not null)
            {
                bridge.SafeArea.UpdateSafeArea(new Thickness(
                    bars.Left / density,
                    bars.Top / density,
                    bars.Right / density,
                    bars.Bottom / density));
            }
        }
        else
        {
#pragma warning disable CA1422 // Fallback for Android 7-10 where WindowInsets.Type is unavailable.
            bridge.SafeArea.UpdateSafeArea(new Thickness(
                rootInsets.SystemWindowInsetLeft / density,
                rootInsets.SystemWindowInsetTop / density,
                rootInsets.SystemWindowInsetRight / density,
                rootInsets.SystemWindowInsetBottom / density));
#pragma warning restore CA1422
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        AndroidPermissions.Complete(requestCode, grantResults);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        DispatchCustomIntent(intent);
    }

    private void RegisterNetworkCallback()
    {
        if (_networkCallback is not null || !OperatingSystem.IsAndroidVersionAtLeast(24)) return;
        try
        {
            if (GetSystemService(ConnectivityService) is not ConnectivityManager manager) return;
            var callback = new NetworkChangeCallback();
            manager.RegisterDefaultNetworkCallback(callback);
            _connectivityManager = manager;
            _networkCallback = callback;
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.RuntimeException)
        {
        }
    }

    private void UnregisterNetworkCallback()
    {
        if (_connectivityManager is { } manager && _networkCallback is { } callback)
        {
            try
            {
                manager.UnregisterNetworkCallback(callback);
            }
            catch (Exception ex) when (ex is Java.Lang.IllegalArgumentException or Java.Lang.RuntimeException)
            {
            }

            callback.Dispose();
        }

        _networkCallback = null;
        _connectivityManager = null;
    }

    private static void DispatchCustomIntent(Intent? intent)
    {
        if (intent is null) return;
        if (string.Equals(intent.Action, Intent.ActionSend, StringComparison.Ordinal))
        {
            var sharedText = intent.GetStringExtra(Intent.ExtraText);
            var subject = intent.GetStringExtra(Intent.ExtraSubject);
            if (!string.IsNullOrWhiteSpace(sharedText) || !string.IsNullOrWhiteSpace(subject))
            {
                MobileHost.HandleDeepLink(ShareDispatchDeepLink.BuildDispatchUri(sharedText, subject));
            }

            return;
        }

        if (intent.DataString is { Length: > 0 } raw && SystemUri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            MobileHost.HandleDeepLink(uri);
        }
    }

    private sealed class NetworkChangeCallback : ConnectivityManager.NetworkCallback
    {
        private int _seenInitial;

        public override void OnAvailable(Network network)
        {
            if (Interlocked.Exchange(ref _seenInitial, 1) == 0) return;
            MobileHost.NotifyNetworkChanged();
        }

        public override void OnLost(Network network)
        {
            if (Volatile.Read(ref _seenInitial) == 0) return;
            MobileHost.NotifyNetworkChanged();
        }
    }

    private sealed class AndroidHostSession(IDisposable attachment, RenderBackend renderer, Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            onDispose();
            attachment.Dispose();
            renderer.Dispose();
        }
    }
}
