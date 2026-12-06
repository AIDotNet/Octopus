using System.Text.Json.Serialization;
using Octopus.Cli.Control;

namespace Octopus.Cli;

internal sealed record VersionOutput(
    string Version,
    string Target,
    string Os,
    string Arch,
    string DataDirectory,
    string ServerUrl);

internal sealed record WhoAmIOutput(
    bool SignedIn,
    string? AccountId,
    string? AccountName,
    string? Email,
    string DeviceId,
    string DeviceName,
    string ServerUrl);

internal sealed record HostEntryOutput(
    string DeviceId,
    string Name,
    string Kind,
    bool Online,
    bool Paired,
    string? Platform,
    string? AppVersion,
    DateTimeOffset? LastSeenAt);

internal sealed record CloudMachineOutput(
    string Id,
    string Name,
    string State,
    string Stage,
    bool Online,
    string? DeviceId,
    string PlanName,
    string ImageVersion,
    long TotalTrafficBytes,
    long TrafficLimitBytes);

internal sealed record ProjectOutput(
    string Id,
    string Name,
    string Path,
    int ItemCount);

internal sealed record AgentOutput(
    string Id,
    string Name,
    bool Installed,
    string? ExecutablePath,
    string? Version);

internal sealed record DoctorCheckOutput(
    string Name,
    bool Ok,
    string Detail);

internal sealed record DoctorOutput(
    bool Healthy,
    string Version,
    string Target,
    string DataDirectory,
    string Shell,
    IReadOnlyList<DoctorCheckOutput> Checks);

internal sealed record UpdateCheckOutput(
    string CurrentVersion,
    string Target,
    string Channel,
    bool UpdateAvailable,
    string? LatestVersion,
    string? AssetName,
    long? AssetSize);

internal sealed record ServiceStatusOutput(
    string Platform,
    string ServiceName,
    bool Supported,
    bool Installed,
    bool Running,
    string Detail);

internal sealed record PairedDeviceOutput(
    string DeviceId,
    string Name,
    string Kind,
    bool Connected,
    DateTimeOffset PairedAt,
    DateTimeOffset LastSeenAt);

internal sealed record SimpleOkOutput(bool Ok, string Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(VersionOutput))]
[JsonSerializable(typeof(WhoAmIOutput))]
[JsonSerializable(typeof(HostEntryOutput[]))]
[JsonSerializable(typeof(CloudMachineOutput[]))]
[JsonSerializable(typeof(ProjectOutput[]))]
[JsonSerializable(typeof(AgentOutput[]))]
[JsonSerializable(typeof(DoctorOutput))]
[JsonSerializable(typeof(UpdateCheckOutput))]
[JsonSerializable(typeof(ServiceStatusOutput))]
[JsonSerializable(typeof(PairedDeviceOutput[]))]
[JsonSerializable(typeof(SimpleOkOutput))]
[JsonSerializable(typeof(DaemonStatusPayload))]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlResponse))]
[JsonSerializable(typeof(ControlPasswordResult))]
[JsonSerializable(typeof(ControlPairResult))]
[JsonSerializable(typeof(ControlDeviceEntry[]))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

/// <summary>Compact single-line JSON context for the line-delimited local control channel.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlResponse))]
[JsonSerializable(typeof(DaemonStatusPayload))]
[JsonSerializable(typeof(ControlPasswordResult))]
[JsonSerializable(typeof(ControlPairResult))]
[JsonSerializable(typeof(ControlDeviceEntry[]))]
internal sealed partial class ControlJsonContext : JsonSerializerContext;
