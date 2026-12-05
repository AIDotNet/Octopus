using System.Net;
using System.Net.Security;
using Avalonia.Platform.Storage;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS 平台能力装配：默认使用加密持久化存储（<see cref="OhosMobileStore"/>）驱动真实
/// <see cref="MobileRemote"/>，并保留显式环境变量开关（<c>OCTOPUS_OHOS_DEMO=1</c>）用于离线调试回退。
/// 尚未接入原生 ArkTS Kit 的能力（扫码、语音、触觉反馈、自更新）均安全降级且不暴露误导入口。
/// </summary>
internal static class OhosPlatform
{
    private const string DemoModeEnvVar = "OCTOPUS_OHOS_DEMO";
    private const string DataDirOverrideEnvVar = "OCTOPUS_OHOS_DATA_DIR";
    private const string BundledRootsResourceName = "Octopus.Mobile.Ohos.ca_roots.pem";
    private const string SystemCertDirectory = "/etc/security/certificates";

    private static int s_initialized;
    private static MobileRemote? s_remote;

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

        // Avalonia.OpenHarmony 的 bridge.configureFiles 会将 FONTCONFIG_FILE 指向 <UIAbilityContext.filesDir>/avalonia-fonts.conf。
        var fontConfig = Environment.GetEnvironmentVariable("FONTCONFIG_FILE")?.Trim();
        if (!string.IsNullOrWhiteSpace(fontConfig)
            && fontConfig.EndsWith("avalonia-fonts.conf", StringComparison.Ordinal))
        {
            var sandboxFilesDir = Path.GetDirectoryName(fontConfig);
            if (!string.IsNullOrWhiteSpace(sandboxFilesDir))
            {
                return Path.Combine(sandboxFilesDir, "octopus-ohos");
            }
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

    /// <summary>
    /// 在 Avalonia 启动前完成诊断、TLS 根证书、真实 <see cref="MobileRemote"/>（或显式 Demo 模式）与平台接缝装配。
    /// </summary>
    public static void Configure(ILauncher? launcher, IStorageProvider? storageProvider, Action<string> report)
    {
        if (Interlocked.Exchange(ref s_initialized, 1) != 0)
        {
            return;
        }

        var dataDirectory = ResolveDataDirectory();
        Directory.CreateDirectory(dataDirectory);

        OhosDiagnosticsPlatform.Install(dataDirectory, launcher, storageProvider, report);
        MobilePreferences.Current.Load(dataDirectory);
        Shell.MobileNavigationStack.UsesSystemBackGesture = true;
        ConfigureTlsTrust(report);

        if (IsDemoModeEnabled())
        {
            MobileDiagnostics.Info("LIFE", $"{DemoModeEnvVar} is enabled; launching with DemoWorkspace.");
            report($"Octopus OHOS starting in demo mode ({DemoModeEnvVar}=1).");
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            var store = new OhosMobileStore(dataDirectory);
            var deviceName = OhosDeviceInfo.GetDeviceDisplayName();
            var remote = new MobileRemote(store, deviceName);
            remote.Load();
            s_remote = remote;
            MobileHost.Workspace = remote.Workspace;
            MobileHost.Account = remote.Account;
        }

        MobileHost.OpenBrowser = address => OpenBrowser(launcher, address, report);
        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;

        // TODO(ohos): 接入 HarmonyOS 应用市场/应用内更新检查（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.Updater = MobileUpdater.Unsupported;

        // 当前 HAP 模板尚未集成 AudioCapturer / Core Speech Kit，默认无引擎使语音入口保持隐藏。
        MobileHost.Voice = new VoiceService();

        // 当前 HAP 模板未声明 VIBRATE 权限及 SensorServiceKit 桥接，保持无副作用降级。
        MobileHost.Haptic = static _ => { };

        // 当前 HAP 模板未集成 Scan Kit，保持 null 使扫码入口保持隐藏。
        MobileHost.ScanQrCode = null;

        MobileHost.SaveDownloadedFile = (topLevel, sourcePath, fileName, mimeType, ct) =>
            OhosFileDownload.SaveAsync(topLevel, storageProvider, dataDirectory, sourcePath, fileName, mimeType, ct);
    }

    /// <summary>
    /// Alpine musl OpenSSL 默认在 <c>/etc/ssl/certs</c> 查找 CA，而 HarmonyOS 根证书位于
    /// <c>/etc/security/certificates</c> 且可能缺失部分公共根证书。这里同时补充默认证书目录环境变量
    /// 与内置 <c>ca_roots.pem</c> 链验证回退（仅在系统链校验失败时启用，不绕过主机名校验）。
    /// </summary>
    private static void ConfigureTlsTrust(Action<string> report)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSL_CERT_DIR"))
                && Directory.Exists(SystemCertDirectory))
            {
                Environment.SetEnvironmentVariable("SSL_CERT_DIR", SystemCertDirectory);
            }

            using var stream = typeof(OhosPlatform).Assembly.GetManifestResourceStream(BundledRootsResourceName);
            if (stream is null)
            {
                return;
            }

            using var reader = new StreamReader(stream);
            var roots = RelayHttp.LoadPemCertificates(reader.ReadToEnd());
            if (roots.Count == 0)
            {
                return;
            }

            var validator = RelayHttp.CreateCustomRootsValidator(roots);
            RelayHttp.WebSocketCertificateValidationCallback = validator;
            RelayHttp.HandlerFactory = automaticDecompression => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10),
                AutomaticDecompression = automaticDecompression ? DecompressionMethods.All : DecompressionMethods.None,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = validator,
                },
            };
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("NET", $"Could not configure HarmonyOS bundled TLS roots: {ex.Message}");
            report($"TLS root setup warning: {ex.Message}");
        }
    }

    private static void OpenBrowser(ILauncher? launcher, Uri address, Action<string> report)
    {
        if (launcher is null || address.Scheme is not ("https" or "http"))
        {
            return;
        }

        _ = launcher.LaunchUriAsync(address).ContinueWith(
            task =>
            {
                if (task.Exception is { } ex)
                {
                    report($"OpenBrowser failed: {ex.GetBaseException().Message}");
                }
            },
            TaskScheduler.Default);
    }
}
