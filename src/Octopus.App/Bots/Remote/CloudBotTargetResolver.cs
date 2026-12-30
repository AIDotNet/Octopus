using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Sidebar;
using Octopus.Core.Bots;
using Octopus.Remote.Client;

namespace Octopus.App.Bots.Remote;

public sealed record CloudBotTarget(
    bool IsCloud,
    string HostDeviceId,
    string? MachineId,
    string? TeamId,
    bool DesktopEnabled,
    bool IsHibernated,
    string? CloudState)
{
    public static readonly CloudBotTarget NotCloud = new(false, string.Empty, null, null, false, false, null);
}

/// <summary>
/// Resolves whether a <see cref="BotDefinition"/> (or the currently active host device in the desktop shell)
/// runs on an Octopus Cloud machine (personal or team-owned), its desktop entitlement, and its live
/// <see cref="RemoteHostClient"/>.
/// </summary>
public static class CloudBotTargetResolver
{
    public static CloudBotTarget Resolve(BotDefinition? bot, AwDeviceEntry? activeDevice = null)
    {
        // 1. Check explicit remote HostDeviceKey on the BotDefinition first (shared/remote cloud bots).
        if (bot is not null && AwBotUiHelpers.IsRemote(bot))
        {
            var rawKey = bot.HostDeviceKey?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(rawKey))
            {
                var fromBotKey = ResolveByHostKey(rawKey);
                if (fromBotKey.IsCloud)
                {
                    return fromBotKey;
                }

                // The shell may know this very host as a cloud device before the cloud service has loaded its machine.
                // A bot on any other host must not borrow the active cloud device.
                return activeDevice is { Kind: AwDeviceKind.Cloud }
                    && string.Equals(NormalizeHostId(activeDevice.Id), NormalizeHostId(rawKey), StringComparison.Ordinal)
                    ? FromDevice(activeDevice)
                    : ResolveByPairing(NormalizeHostId(rawKey));
            }
        }

        // 2. Check the active host device when explicitly supplied, or fall back to shell sidebar device only when bot is null.
        // Avoid reaching into ambient sidebar Cloud state when resolving a specific local bot with activeDevice == null.
        var effectiveDevice = activeDevice;
        if (effectiveDevice is null && bot is null && AwAppHost.IsInitialized)
        {
            effectiveDevice = AwAppHost.TryGetExisting<AwSidebarState>()?.CurrentDevice;
        }

        if (effectiveDevice is { Kind: AwDeviceKind.Cloud })
        {
            var fromDevice = ResolveByHostKey(effectiveDevice.Id);
            if (fromDevice.IsCloud)
            {
                return fromDevice;
            }

            return FromDevice(effectiveDevice);
        }

        return CloudBotTarget.NotCloud;
    }

    private static CloudBotTarget FromDevice(AwDeviceEntry device) => new(
        IsCloud: true,
        HostDeviceId: NormalizeHostId(device.Id),
        MachineId: device.Id.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase) ? device.Id["cloud:".Length..] : null,
        TeamId: null,
        DesktopEnabled: true,
        IsHibernated: string.Equals(device.CloudState, "hibernated", StringComparison.OrdinalIgnoreCase)
            || device.Status == AwDeviceConnectionStatus.Offline,
        CloudState: device.CloudState);

    /// <summary>Cloud hosts are paired through the account, so the pairing alone tells them from other machines.</summary>
    private static CloudBotTarget ResolveByPairing(string hostId)
    {
        if (!AwAppHost.IsInitialized
            || AwAppHost.TryGetExisting<RemoteClientRuntime>() is not { } clients
            || !clients.IsCloudHost(hostId))
        {
            return CloudBotTarget.NotCloud;
        }

        return new CloudBotTarget(
            IsCloud: true,
            HostDeviceId: hostId,
            MachineId: null,
            TeamId: null,
            DesktopEnabled: true,
            IsHibernated: clients.ClientOf(hostId) is null,
            CloudState: null);
    }

    private static CloudBotTarget ResolveByHostKey(string rawKey)
    {
        var hostId = NormalizeHostId(rawKey);
        if (AwAppHost.IsInitialized)
        {
            if (AwAppHost.TryGetExisting<AwCloudServices>()?.AutoStart is { } cloud
                && cloud.Machine is { } personalMachine
                && (cloud.IsCloudHost(hostId)
                    || (!string.IsNullOrWhiteSpace(personalMachine.DeviceId) && string.Equals(personalMachine.DeviceId, hostId, StringComparison.Ordinal))
                    || string.Equals(rawKey, $"cloud:{personalMachine.Id}", StringComparison.OrdinalIgnoreCase)))
            {
                var hibernated = string.Equals(personalMachine.State, "hibernated", StringComparison.OrdinalIgnoreCase);
                return new CloudBotTarget(
                    IsCloud: true,
                    HostDeviceId: personalMachine.DeviceId ?? hostId,
                    MachineId: personalMachine.Id,
                    TeamId: null,
                    DesktopEnabled: true,
                    IsHibernated: hibernated,
                    CloudState: personalMachine.State);
            }

            if (AwAppHost.TryGetExisting<AwCloudServices>()?.TeamSync is { } teamSync)
            {
                foreach (var tm in teamSync.CloudMachines)
                {
                    if ((!string.IsNullOrWhiteSpace(tm.DeviceId) && string.Equals(tm.DeviceId, hostId, StringComparison.Ordinal))
                        || string.Equals(rawKey, $"cloud:{tm.Id}", StringComparison.OrdinalIgnoreCase))
                    {
                        var hibernated = string.Equals(tm.State, "hibernated", StringComparison.OrdinalIgnoreCase);
                        return new CloudBotTarget(
                            IsCloud: true,
                            HostDeviceId: tm.DeviceId ?? hostId,
                            MachineId: tm.Id,
                            TeamId: tm.TeamId,
                            DesktopEnabled: true,
                            IsHibernated: hibernated,
                            CloudState: tm.State);
                    }
                }
            }
        }

        if (rawKey.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: hostId,
                MachineId: rawKey["cloud:".Length..],
                TeamId: null,
                DesktopEnabled: true,
                IsHibernated: true,
                CloudState: "hibernated");
        }

        return CloudBotTarget.NotCloud;
    }

    public static RemoteHostClient? ResolveClient(string? hostDeviceId, Func<string?, RemoteHostClient?>? bridgeResolver = null)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId))
        {
            return null;
        }

        if (bridgeResolver?.Invoke(hostDeviceId) is { } fromBridge && !fromBridge.Completion.IsCompleted)
        {
            return fromBridge;
        }

        if (!AwAppHost.IsInitialized)
        {
            return null;
        }

        var runtime = AwAppHost.TryGetExisting<RemoteClientRuntime>();
        if (runtime is null)
        {
            return null;
        }

        var normalized = NormalizeHostId(hostDeviceId);
        var resolved = runtime.ClientOf(hostDeviceId) ?? runtime.ClientOf(normalized);
        return resolved is not null && !resolved.Completion.IsCompleted ? resolved : null;
    }

    private static string NormalizeHostId(string hostDeviceKey)
    {
        var trimmed = hostDeviceKey.Trim();
        if (trimmed.StartsWith("remote:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["remote:".Length..];
        }

        if (trimmed.StartsWith("host:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["host:".Length..];
        }

        if (trimmed.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["cloud:".Length..];
        }

        return trimmed;
    }
}
