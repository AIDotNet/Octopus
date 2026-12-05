using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Files;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS 阶段性内存密钥存储桩：在接入系统 Asset Store / HUKS 密钥库之前保持接口可用。
/// </summary>
// TODO(ohos): 接入 HarmonyOS Asset Store / HUKS 持久化密钥与真实 MobileRemote（见 packaging/ohos/PORTING-NOTES.md）。
internal sealed class InMemoryMobileStore(string dataDirectory) : IMobileStore
{
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public string DataDirectory { get; } = dataDirectory;

    public Task<string?> GetSecretAsync(string name) =>
        Task.FromResult(_secrets.TryGetValue(name, out var value) ? value : null);

    public Task SetSecretAsync(string name, string? value)
    {
        if (value is null)
        {
            _secrets.TryRemove(name, out _);
        }
        else
        {
            _secrets[name] = value;
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// HarmonyOS 平台能力装配（第一阶段里程碑使用 DemoWorkspace，无网络/TLS 依赖，其余平台接缝提供最小可用桩）。
/// </summary>
internal static class OhosPlatform
{
    private static int s_initialized;

    public static string ResolveDataDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }

        return Path.Combine(baseDir, "octopus-ohos");
    }

    /// <summary>
    /// 在 Avalonia 启动前装配演示工作区与最小平台桩，避免未实现的原生能力导致应用崩溃。
    /// </summary>
    public static void ConfigureDemo(ILauncher? launcher, Action<string> report)
    {
        if (Interlocked.Exchange(ref s_initialized, 1) != 0)
        {
            return;
        }

        var dataDirectory = ResolveDataDirectory();
        OhosDiagnosticsPlatform.Install(dataDirectory);
        MobilePreferences.Current.Load(dataDirectory);

        // 第一阶段里程碑：使用本地 DemoWorkspace / DemoAccount，不触发 TLS / libcrypto 链路
        // TODO(ohos): 补齐 musl libcrypto.so 与 HUKS 密钥库后切换到 MobileRemote（见 packaging/ohos/PORTING-NOTES.md）。
        _ = new InMemoryMobileStore(dataDirectory);
        MobileHost.Workspace = new DemoWorkspace();
        MobileHost.Account = new DemoAccount();

        // TODO(ohos): 完善系统浏览器 OAuth 回跳（octopus://auth-callback）深度链接（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.OpenBrowser = address => OpenBrowser(launcher, address, report);
        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;

        // TODO(ohos): 接入 HarmonyOS 应用内更新/应用市场检查（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.Updater = MobileUpdater.Unsupported;

        // TODO(ohos): 接入 HarmonyOS AudioCapturer 与 Core Speech Kit 语音识别（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.Voice = new VoiceService();

        // TODO(ohos): 接入 HarmonyOS 线性马达触觉反馈（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.Haptic = static _ => { };

        // TODO(ohos): 接入 HarmonyOS Scan Kit 扫码（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.ScanQrCode = null;

        // TODO(ohos): 接入 HarmonyOS FilePicker / 系统下载目录保存（见 packaging/ohos/PORTING-NOTES.md）。
        MobileHost.SaveDownloadedFile = SaveDownloadedFileStubAsync;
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

    private static Task<SavedFileResult> SaveDownloadedFileStubAsync(
        TopLevel? topLevel,
        string sourcePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken) =>
        Task.FromResult(new SavedFileResult(SavedFileOutcome.Cancelled));
}
