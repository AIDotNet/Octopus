using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Octopus.Mobile.Diagnostics;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS NEXT 诊断平台适配：记录运行环境元数据并在应用沙箱临时目录保存诊断日志。
/// </summary>
internal sealed class OhosDiagnosticsPlatform(string dataDirectory) : IMobileDiagnosticsPlatform
{
    public string LogDirectory { get; } = Path.Combine(dataDirectory, "logs");

    public string ExportDirectory { get; } = Path.Combine(dataDirectory, "exports");

    // TODO(ohos): 接入 HarmonyOS Share Kit 导出诊断包（见 packaging/ohos/PORTING-NOTES.md）。
    public bool CanShareFiles => false;

    public static void Install(string dataDirectory) =>
        MobileDiagnostics.Initialize(new OhosDiagnosticsPlatform(dataDirectory));

    public DeviceEnvironmentInfo GetEnvironment() => new(
        Platform: "HarmonyOS",
        OsVersion: RuntimeInformation.OSDescription,
        DeviceModel: "HarmonyOS Device",
        Architecture: RuntimeInformation.ProcessArchitecture.ToString(),
        AppVersion: MobileDiagnostics.AppVersion,
        RuntimeDescription: RuntimeInformation.FrameworkDescription,
        IsNativeAot: !RuntimeFeature.IsDynamicCodeSupported,
        TotalMemoryMb: TryReadTotalMemoryMb());

    // TODO(ohos): 接入系统分享面板以导出诊断压缩包（见 packaging/ohos/PORTING-NOTES.md）。
    public Task<bool> ShareFileAsync(string filePath, string title, string mimeType) =>
        Task.FromResult(false);

    private static long? TryReadTotalMemoryMb()
    {
        try
        {
            var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return bytes > 0 ? bytes / (1024 * 1024) : null;
        }
        catch
        {
            return null;
        }
    }
}
