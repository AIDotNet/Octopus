using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Platform.Storage;
using Octopus.Mobile.Diagnostics;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS NEXT 诊断平台适配：读取真实设备与系统信息、挂载进程未处理异常与未观察任务异常钩子，
/// 并通过系统文件保存选择器（或系统文件启动器回退）导出诊断日志压缩包。
/// </summary>
internal sealed class OhosDiagnosticsPlatform(
    string dataDirectory,
    ILauncher? launcher = null,
    IStorageProvider? storageProvider = null) : IMobileDiagnosticsPlatform
{
    private static int s_hooksInstalled;

    public string LogDirectory { get; } = Path.Combine(dataDirectory, "logs");

    public string ExportDirectory { get; } = Path.Combine(dataDirectory, "exports");

    public bool CanShareFiles => storageProvider is { CanSave: true } || launcher is not null;

    public static void Install(
        string dataDirectory,
        ILauncher? launcher = null,
        IStorageProvider? storageProvider = null,
        Action<string>? report = null)
    {
        var platform = new OhosDiagnosticsPlatform(dataDirectory, launcher, storageProvider);
        MobileDiagnostics.Initialize(platform);
        InstallPlatformHooks(report);
    }

    public DeviceEnvironmentInfo GetEnvironment() => new(
        Platform: "HarmonyOS",
        OsVersion: OhosDeviceInfo.GetOsVersion(),
        DeviceModel: OhosDeviceInfo.GetDeviceModel(),
        Architecture: RuntimeInformation.ProcessArchitecture.ToString(),
        AppVersion: OhosDeviceInfo.GetAppVersion(),
        RuntimeDescription: RuntimeInformation.FrameworkDescription,
        IsNativeAot: !RuntimeFeature.IsDynamicCodeSupported,
        TotalMemoryMb: OhosDeviceInfo.TryReadTotalMemoryMb());

    public async Task<bool> ShareFileAsync(string filePath, string title, string mimeType)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        var fileName = Path.GetFileName(filePath);
        if (storageProvider is { CanSave: true })
        {
            try
            {
                var ext = Path.GetExtension(fileName);
                var options = new FilePickerSaveOptions
                {
                    Title = string.IsNullOrWhiteSpace(title) ? fileName : title,
                    SuggestedFileName = fileName,
                    DefaultExtension = string.IsNullOrWhiteSpace(ext) ? null : ext.TrimStart('.'),
                    ShowOverwritePrompt = true,
                };
                if (!string.IsNullOrWhiteSpace(ext))
                {
                    options.FileTypeChoices =
                    [
                        new FilePickerFileType(string.IsNullOrWhiteSpace(mimeType) ? "Archive" : mimeType)
                        {
                            Patterns = ["*" + ext],
                            MimeTypes = string.IsNullOrWhiteSpace(mimeType) ? null : [mimeType],
                        },
                    ];
                }

                using var picked = await storageProvider.SaveFilePickerAsync(options).ConfigureAwait(false);
                if (picked is null)
                {
                    return false;
                }

                await using var source = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    65536,
                    useAsync: true);
                await using var destination = await picked.OpenWriteAsync().ConfigureAwait(false);
                if (destination.CanSeek)
                {
                    try
                    {
                        destination.SetLength(0);
                    }
                    catch (IOException)
                    {
                    }
                }

                await source.CopyToAsync(destination).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken: default).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Warn("DIAG", $"HarmonyOS SaveFilePicker export failed, trying launcher fallback: {ex.Message}");
            }
        }

        if (launcher is not null && storageProvider is not null)
        {
            try
            {
                var fileUri = new Uri(Path.GetFullPath(filePath));
                using var storageFile = await storageProvider.TryGetFileFromPathAsync(fileUri).ConfigureAwait(false);
                if (storageFile is not null)
                {
                    return await launcher.LaunchFileAsync(storageFile).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Error("DIAG", "HarmonyOS launcher diagnostic export failed", ex);
            }
        }

        return false;
    }

    private static void InstallPlatformHooks(Action<string>? report)
    {
        if (Interlocked.Exchange(ref s_hooksInstalled, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            MobileDiagnostics.RecordCrash("Ohos.AppDomain.UnhandledException", e.ExceptionObject, e.IsTerminating);
            SafeReport(report, $"UnhandledException (terminating={e.IsTerminating}): {DescribeExceptionObject(e.ExceptionObject)}");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (!e.Observed)
            {
                MobileDiagnostics.RecordUnobserved(e.Exception);
                e.SetObserved();
            }

            SafeReport(report, $"UnobservedTaskException: {DescribeExceptionObject(e.Exception)}");
        };
    }

    private static string DescribeExceptionObject(object? exceptionObject) =>
        exceptionObject switch
        {
            Exception ex => $"{ex.GetType().Name}: {ex.Message}",
            not null => exceptionObject.GetType().Name,
            null => "Unknown exception",
        };

    private static void SafeReport(Action<string>? report, string message)
    {
        if (report is null)
        {
            return;
        }

        try
        {
            report(message);
        }
        catch
        {
        }
    }
}
