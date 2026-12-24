using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AwAUI.Platform;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// Diagnostics on HarmonyOS NEXT: what the device and the system are, the hooks for exceptions nobody handled, and
/// handing the exported archive over through the system's save picker.
/// </summary>
internal sealed class OhosDiagnosticsPlatform(string dataDirectory, StorageProvider? storage) : IMobileDiagnosticsPlatform
{
    private static int s_hooksInstalled;

    public string LogDirectory { get; } = Path.Combine(dataDirectory, "logs");

    public string ExportDirectory { get; } = Path.Combine(dataDirectory, "exports");

    public bool CanShareFiles => storage is { IsSupported: true } && storage.Capabilities.HasFlag(FilePickerCapabilities.SaveFile);

    public static void Install(string dataDirectory, StorageProvider? storage)
    {
        MobileDiagnostics.Initialize(new OhosDiagnosticsPlatform(dataDirectory, storage));
        InstallPlatformHooks();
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
        if (!CanShareFiles || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        try
        {
            var saved = await FileDownloading.SaveWithStorageAsync(storage, filePath, Path.GetFileName(filePath), mimeType, CancellationToken.None).ConfigureAwait(false);
            return saved.Outcome == SavedFileOutcome.Saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            MobileDiagnostics.Error("DIAG", "HarmonyOS diagnostic export failed", e);
            return false;
        }
    }

    private static void InstallPlatformHooks()
    {
        if (Interlocked.Exchange(ref s_hooksInstalled, 1) != 0) return;

        AppDomain.CurrentDomain.UnhandledException += static (_, e) =>
            MobileDiagnostics.RecordCrash("Ohos.AppDomain.UnhandledException", e.ExceptionObject, e.IsTerminating);

        TaskScheduler.UnobservedTaskException += static (_, e) =>
        {
            if (e.Observed) return;
            MobileDiagnostics.RecordUnobserved(e.Exception);
            e.SetObserved();
        };
    }
}
