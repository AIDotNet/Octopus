using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.HarmonyOS;
using AwAUI.HarmonyOS.Interop;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS host bridge delegating ArkUI/NAPI capabilities (URI launcher, system bars, haptics, wakeup)
/// from <see cref="OhosPlatform"/> back to the ArkTS EntryAbility shell.
/// </summary>
public sealed class OctopusOhosHostBridge : OhosHostBridge
{
    private readonly DefaultOhosHostBridge _fallback = new();

    public Action<int, int>? KeyboardRequested { get; set; }
    public override void ShowSoftKeyboard(OhosSoftKeyboardConfig config) =>
        KeyboardRequested?.Invoke((int)config.KeyboardType, (int)config.EnterKeyType);

    public override void HideSoftKeyboard() => KeyboardRequested?.Invoke(-1, 0);

    public Action? WakeupRequested { get; set; }
    public Action? VSyncRequested { get; set; }
    public Action<OhosSystemBarsState>? SystemBarsApplied { get; set; }
    public Action<HapticFeedbackKind>? HapticsPerformed { get; set; }
    internal Func<FilePickerOptions, Task<IReadOnlyList<StorageFile>>>? FilePicker { get; init; }
    public override Task<IReadOnlyList<StorageFile>> OpenFilesAsync(FilePickerOptions options) =>
        FilePicker?.Invoke(options) ?? base.OpenFilesAsync(options);

    public Func<Uri, Task<bool>>? LaunchUriHandler { get; set; }
    public Action? ExitRequested { get; set; }

    public override void RequestWakeup() => WakeupRequested?.Invoke();

    // A frame posted through OhosDispatcher can re-enter Drain while a previous frame is still rendering.
    public override bool PreferHostVSync => VSyncRequested is not null;

    public override void RequestVSync() => VSyncRequested?.Invoke();

    public override void ApplySystemBars(OhosSystemBarsState state) => SystemBarsApplied?.Invoke(state);

    public override void PerformHaptics(HapticFeedbackKind kind) => HapticsPerformed?.Invoke(kind);

    public override Task<bool> LaunchUriAsync(Uri uri) =>
        LaunchUriHandler is not null ? LaunchUriHandler(uri) : _fallback.LaunchUriAsync(uri);

    public override void ExitApplication() => ExitRequested?.Invoke();

    public override Task<string?> GetClipboardTextAsync() => _fallback.GetClipboardTextAsync();

    public override Task<bool> SetClipboardTextAsync(string text) => _fallback.SetClipboardTextAsync(text);

    public override Task<string?> GetClipboardHtmlAsync() => _fallback.GetClipboardHtmlAsync();

    public override Task<bool> SetClipboardHtmlAsync(string html) => _fallback.SetClipboardHtmlAsync(html);

    public override Task<bool> ClearClipboardAsync() => _fallback.ClearClipboardAsync();
}

/// <summary>
/// Manages the HarmonyOS <see cref="AwAUI.HarmonyOS.OhosPlatform"/> lifecycle and mounts
/// <see cref="MobileAwApplication"/> via <see cref="SingleViewApplicationLifetime"/> with zero
/// <c>Avalonia.OpenHarmony</c> dependency. All <c>awaui_ohos_*</c> surface/input/IME/a11y/window C ABI
/// entry points are exported directly by <c>AwAUI.HarmonyOS</c> once <see cref="OhosNativeHost.Attach"/> runs.
/// </summary>
public sealed class OhosAwHost : IDisposable
{
    private const string DataDirOverrideEnvVar = "OCTOPUS_OHOS_DATA_DIR";
    private const string DemoModeEnvVar = "OCTOPUS_OHOS_DEMO";

    private readonly IDisposable _attachment;
    private readonly SoftwareRenderBackend _renderer;
    private bool _disposed;

    private OhosAwHost(
        OhosPlatform platform,
        OhosWindow window,
        MobileAwApplication application,
        SingleViewApplicationLifetime lifetime,
        SoftwareRenderBackend renderer,
        OhosMobileStore store,
        IDisposable attachment)
    {
        Platform = platform;
        Window = window;
        Application = application;
        Lifetime = lifetime;
        _renderer = renderer;
        Store = store;
        _attachment = attachment;
    }

    public OhosPlatform Platform { get; }

    public OhosWindow Window { get; }

    public MobileAwApplication Application { get; }

    public SingleViewApplicationLifetime Lifetime { get; }

    public OhosMobileStore Store { get; }

    public static string ResolveDataDirectory()
    {
        var explicitDir = Environment.GetEnvironmentVariable(DataDirOverrideEnvVar)?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return explicitDir;
        }

        var filesDir = Environment.GetEnvironmentVariable(OhosDeviceInfo.FilesDirEnvVar)?.Trim();
        if (!string.IsNullOrWhiteSpace(filesDir))
        {
            return Path.Combine(filesDir, "octopus-ohos");
        }

        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Environment.GetEnvironmentVariable("XDG_CACHE_HOME")?.Trim();
        }

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }

        return Path.Combine(baseDir, "octopus-ohos");
    }

    public static bool IsDemoModeEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(DemoModeEnvVar)?.Trim();
        return string.Equals(raw, "1", StringComparison.Ordinal)
            || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "yes", StringComparison.OrdinalIgnoreCase);
    }

    public static OhosAwHost Start(
        int initialPixelWidth,
        int initialPixelHeight,
        double initialDensity,
        OhosHostBridge? hostBridge = null)
    {
        var width = Math.Max(1, initialPixelWidth);
        var height = Math.Max(1, initialPixelHeight);
        var density = OhosInputMapping.NormalizeScale(initialDensity);

        var dataDirectory = ResolveDataDirectory();
        Directory.CreateDirectory(dataDirectory);

        var platform = new OhosPlatform(hostBridge ?? new OctopusOhosHostBridge(), width, height, density);
        OhosNativeHost.Attach(platform);

        // First, so that a failure while starting is recorded.
        OhosDiagnosticsPlatform.Install(dataDirectory, platform.StorageProvider);
        MobilePreferences.Current.Load(dataDirectory);
        _ = OhosTlsTrust.Configure();
        var store = new OhosMobileStore(dataDirectory);
        ConfigureMobileHost(platform, store, dataDirectory);
        OdpVideoDecoderRegistry.RegisterFactory(OhosAvCodecH264Decoder.TryCreate);

        var window = platform.MainWindow ?? (OhosWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile",
        });
        window.SetExpectedFrameRateRange(OhosFrameRateRange.Adaptive);

        MobileHost.PreferReducedGlassEffects = true;
        MobileHost.PreferReducedMotion = true;
        const long mib = 1024L * 1024L;
        var renderer = new SoftwareRenderBackend();
        renderer.ConfigureCacheOptions(new RenderCacheOptions
        {
            MaxGpuResourceBytes = 32 * mib,
            MaxGpuImageCacheBytes = 12 * mib,
            MaxGpuLayerCacheBytes = 10 * mib,
            MaxRasterImageCacheBytes = 12 * mib,
            MaxGlyphCacheBytes = 4 * mib,
        });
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

                if (application.PlatformBridge is { } platformBridge)
                {
                    platformBridge.AttachWindow(window);
                    host.SafeAreaChanged += platformBridge.SafeArea.UpdateSafeArea;
                }

                host.LifecycleChanged += state => OnLifecycleChanged(window, state);
            },
        };

        var attachment = lifetime.Attach(application);
        return new OhosAwHost(platform, window, application, lifetime, renderer, store, attachment);
    }

    private static void ConfigureMobileHost(OhosPlatform platform, OhosMobileStore store, string dataDirectory)
    {
        if (IsDemoModeEnabled())
        {
            MobileDiagnostics.Info("LIFE", $"{DemoModeEnvVar} is enabled; launching with DemoWorkspace.");
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            var remote = new MobileRemote(store, OhosDeviceInfo.GetDeviceDisplayName());
            remote.Load();
            MobileHost.Workspace = remote.Workspace;
            MobileHost.Account = remote.Account;
        }

        MobileHost.HasSystemBackGesture = true;
        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;
        MobileHost.Updater = MobileUpdater.Unsupported;
        // The HAP has no recorder, speech or scan kit bridge yet: without an engine those buttons stay hidden.
        MobileHost.Voice = new VoiceService();
        MobileHost.ScanQrCode = null;
        MobileHost.SaveDownloadedFile = (storage, sourcePath, fileName, _, ct) =>
            OhosFileDownload.SaveAsync(storage ?? platform.StorageProvider, dataDirectory, sourcePath, fileName, ct);
        MobileHost.OpenBrowser = uri =>
        {
            if (uri.Scheme is not ("https" or "http") || platform.Launcher is not { } launcher) return;
            _ = launcher.LaunchUriAsync(uri).ContinueWith(
                static task =>
                {
                    if (task.Exception is { } ex)
                    {
                        MobileDiagnostics.Warn("LINK", $"OpenBrowser failed: {ex.GetBaseException().Message}");
                    }
                },
                TaskScheduler.Default);
        };
    }

    private static void OnLifecycleChanged(OhosWindow window, AppLifecycle state)
    {
        switch (state)
        {
            case AppLifecycle.Background:
                // Step down LTPO target frame rate to 30Hz idle when backgrounded for thermal discipline.
                window.SetExpectedFrameRateRange(OhosFrameRateRange.Idle);
                MobileHost.NotifyBackgrounded();
                break;

            case AppLifecycle.Active:
            case AppLifecycle.Foreground:
                window.SetExpectedFrameRateRange(OhosFrameRateRange.Adaptive);
                MobileHost.NotifyForegrounded();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _attachment.Dispose();
        OhosNativeHost.Detach(Platform);
        _renderer.Dispose();
        Platform.Dispose();
    }
}

/// <summary>
/// NativeAOT C ABI entry points invoked by the ArkTS/C++ NAPI shell alongside the standard
/// <c>awaui_ohos_*</c> exports provided directly by <see cref="AwAUI.HarmonyOS.Interop.OhosNativeHost"/>.
/// </summary>
public static class OhosNativeEntry
{
    private static readonly Lock Gate = new();
    private static OhosAwHost? s_host;
    private static readonly OhosFilePicker Picker = new();

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_init", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int Init(int pixelWidth, int pixelHeight, double density,
        delegate* unmanaged[Cdecl]<int, void> request, delegate* unmanaged[Cdecl]<int, int, void> keyboard,
        delegate* unmanaged[Cdecl]<int, int, byte*, int, int> service)
    {
        lock (Gate)
        {
            if (s_host is not null)
            {
                return 1;
            }

            try
            {
                var bridge = new OctopusOhosHostBridge
                {
                    WakeupRequested = () => request(0),
                    VSyncRequested = () => request(1),
                    KeyboardRequested = (type, enter) => keyboard(type, enter),
                    FilePicker = options => Picker.OpenAsync(options, (id, images) => service(id, images ? 1 : 0, null, 0) != 0),
                    LaunchUriHandler = uri =>
                    {
                        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http")) return Task.FromResult(false);
                        var bytes = Encoding.UTF8.GetBytes(uri.AbsoluteUri);
                        fixed (byte* ptr = bytes)
                        {
                            return Task.FromResult(service(0, 2, ptr, bytes.Length) != 0);
                        }
                    },
                };
                s_host = OhosAwHost.Start(pixelWidth, pixelHeight, density, bridge);
                return 1;
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Error("LIFE", "octopus_ohos_init failed", ex);
                return 0;
            }
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_file_result", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe void FileResult(int id, int status, byte* name, int nameLength, byte* data, int length)
    {
        var filename = name is not null && nameLength is > 0 and <= 4096 ? Encoding.UTF8.GetString(name, nameLength) : "";
        Picker.Complete(id, status, filename, new ReadOnlySpan<byte>(data, length));
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_cursor_text", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int CursorText(int before, char* buffer, int capacity)
    {
        var ime = s_host?.Window.OhosTextInput;
        if (buffer is null || capacity <= 0 || ime?.Client is not { } client) return 0;
        var options = client.Options;
        if (options.IsPassword || options.IsSensitive || options.ContentType == TextInputContentType.OneTimeCode) return 0;
        var count = Math.Min(4096, capacity);
        var text = before != 0 ? ime.GetLeftTextOfCursor(count) : ime.GetRightTextOfCursor(count);
        var length = Math.Min(count, text.Length);
        text.AsSpan(0, length).CopyTo(new Span<char>(buffer, length));
        return length;
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_shutdown", CallConvs = [typeof(CallConvCdecl)])]
    public static void Shutdown()
    {
        OhosAwHost? host;
        lock (Gate)
        {
            host = s_host;
            s_host = null;
        }

        Picker.Cancel();
        host?.Dispose();
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_open_uri", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int OpenUri(byte* utf8Uri, int byteLength)
    {
        if (utf8Uri is null || byteLength is <= 0 or > 65_536)
        {
            return 0;
        }

        var raw = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(utf8Uri, byteLength));
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return 0;
        }

        MobileHost.HandleDeepLink(uri);
        return 1;
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_notify_network_changed", CallConvs = [typeof(CallConvCdecl)])]
    public static void NotifyNetworkChanged() => MobileHost.NotifyNetworkChanged();
}
