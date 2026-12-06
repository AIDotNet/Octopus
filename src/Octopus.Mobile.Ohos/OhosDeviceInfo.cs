using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Octopus.Mobile.Diagnostics;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// 读取 HarmonyOS NEXT 设备型号、系统版本、应用版本与物理内存信息。
/// 优先使用 ArkTS 宿主通过 <c>liboctopus_ohos_bridge.so</c> 注入的系统属性环境变量，
/// 其次回退至 OpenHarmony 系统参数库（<c>libbegetutil.z.so</c>）与 Linux <c>/proc</c> / <c>/etc</c> 节点。
/// </summary>
internal static class OhosDeviceInfo
{
    internal const string FilesDirEnvVar = "OCTOPUS_OHOS_FILES_DIR";
    internal const string DeviceModelEnvVar = "OCTOPUS_OHOS_DEVICE_MODEL";
    internal const string OsVersionEnvVar = "OCTOPUS_OHOS_OS_VERSION";
    internal const string AppVersionEnvVar = "OCTOPUS_OHOS_APP_VERSION";

    private static readonly Lazy<nint> BegetUtilHandle = new(static () =>
        NativeLibrary.TryLoad("libbegetutil.z.so", out var handle) ? handle : nint.Zero);

    private static readonly Lazy<nint> GetParameterExport = new(static () =>
        BegetUtilHandle.Value != nint.Zero
        && NativeLibrary.TryGetExport(BegetUtilHandle.Value, "GetParameter", out var symbol)
            ? symbol
            : nint.Zero);

    public static string GetDeviceModel()
    {
        if (ReadEnv(DeviceModelEnvVar) is { } fromBridge)
        {
            return fromBridge;
        }

        var marketName = TryGetOhosParameter("const.product.name");
        if (!string.IsNullOrWhiteSpace(marketName))
        {
            return marketName;
        }

        var brand = TryGetOhosParameter("const.product.brand") ?? TryGetOhosParameter("const.product.manufacturer");
        var model = TryGetOhosParameter("const.product.model");
        if (!string.IsNullOrWhiteSpace(model))
        {
            return FormatManufacturerAndModel(brand, model);
        }

        if (TryReadFirstLine("/proc/device-tree/model") is { } dtModel)
        {
            return dtModel;
        }

        if (TryReadFirstLine("/sys/devices/virtual/dmi/id/product_name") is { } dmiModel)
        {
            return dmiModel;
        }

        var machine = Environment.MachineName?.Trim();
        if (!string.IsNullOrWhiteSpace(machine)
            && !string.Equals(machine, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return machine;
        }

        return "HarmonyOS";
    }

    public static string GetDeviceDisplayName() => GetDeviceModel();

    public static string GetOsVersion()
    {
        if (ReadEnv(OsVersionEnvVar) is { } fromBridge)
        {
            return fromBridge;
        }

        var fullName = TryGetOhosParameter("const.ohos.fullname")
            ?? TryGetOhosParameter("const.product.software.version");
        var apiVersion = TryGetOhosParameter("const.ohos.apiversion");
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            return !string.IsNullOrWhiteSpace(apiVersion)
                && !fullName.Contains("API", StringComparison.OrdinalIgnoreCase)
                ? $"{fullName} (API {apiVersion})"
                : fullName;
        }

        if (!string.IsNullOrWhiteSpace(apiVersion))
        {
            return $"HarmonyOS API {apiVersion}";
        }

        if (TryReadOsReleasePrettyName() is { } prettyName)
        {
            return prettyName;
        }

        return RuntimeInformation.OSDescription;
    }

    public static string GetAppVersion() =>
        ReadEnv(AppVersionEnvVar) ?? MobileDiagnostics.AppVersion;

    public static long? TryReadTotalMemoryMb()
    {
        try
        {
            if (File.Exists("/proc/meminfo"))
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (!line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var span = line.AsSpan("MemTotal:".Length).Trim();
                    var spaceIdx = span.IndexOf(' ');
                    var numberPart = spaceIdx > 0 ? span[..spaceIdx] : span;
                    if (long.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)
                        && kb > 0)
                    {
                        return kb / 1024;
                    }

                    break;
                }
            }
        }
        catch
        {
        }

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

    private static string? ReadEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string FormatManufacturerAndModel(string? brand, string model)
    {
        var trimmedModel = model.Trim();
        var trimmedBrand = brand?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedBrand)
            || trimmedModel.StartsWith(trimmedBrand, StringComparison.OrdinalIgnoreCase))
        {
            return trimmedModel;
        }

        return $"{trimmedBrand} {trimmedModel}";
    }

    private static unsafe string? TryGetOhosParameter(string key)
    {
        var export = GetParameterExport.Value;
        if (export == nint.Zero)
        {
            return null;
        }

        try
        {
            var keyBytes = Encoding.UTF8.GetBytes(key + "\0");
            Span<byte> defaultBytes = [0];
            Span<byte> buffer = stackalloc byte[128];
            fixed (byte* keyPtr = keyBytes)
            fixed (byte* defPtr = defaultBytes)
            fixed (byte* bufPtr = buffer)
            {
                var fn = (delegate* unmanaged[Cdecl]<byte*, byte*, byte*, uint, int>)export;
                var result = fn(keyPtr, defPtr, bufPtr, (uint)buffer.Length);
                if (result <= 0)
                {
                    return null;
                }

                var zeroIdx = buffer.IndexOf((byte)0);
                var length = zeroIdx >= 0 ? zeroIdx : Math.Min(result, buffer.Length);
                var value = Encoding.UTF8.GetString(buffer[..length]).Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadFirstLine(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var raw = File.ReadAllText(path, Encoding.UTF8).Trim('\0', '\r', '\n', ' ', '\t');
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadOsReleasePrettyName()
    {
        try
        {
            if (!File.Exists("/etc/os-release"))
            {
                return null;
            }

            foreach (var line in File.ReadLines("/etc/os-release"))
            {
                if (!line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                {
                    continue;
                }

                var value = line["PRETTY_NAME=".Length..].Trim().Trim('"');
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch
        {
        }

        return null;
    }
}
