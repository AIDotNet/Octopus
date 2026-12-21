using Octopus.App.Composition;
using Octopus.App.Remote;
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
/// Resolves whether a <see cref="BotDefinition"/> runs on an Octopus Cloud machine (personal or team-owned),
/// its desktop entitlement, and its live <see cref="RemoteHostClient"/>.
/// </summary>
public static class CloudBotTargetResolver
{
    public static CloudBotTarget Resolve(BotDefinition? bot)
    {
        if (bot is null || !AwBotUiHelpers.IsRemote(bot))
        {
            return CloudBotTarget.NotCloud;
        }

        var rawKey = bot.HostDeviceKey?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return CloudBotTarget.NotCloud;
        }

        var hostId = NormalizeHostId(rawKey);
        if (AwAppHost.IsInitialized)
        {
            if (AwAppHost.TryGetExisting<AwCloudAutoStartService>() is { } cloud
                && cloud.Machine is { } personalMachine
                && (cloud.IsCloudHost(hostId)
                    || (!string.IsNullOrWhiteSpace(personalMachine.DeviceId) && string.Equals(personalMachine.DeviceId, hostId, StringComparison.Ordinal))
                    || string.Equals(rawKey, $"cloud:{personalMachine.Id}", StringComparison.OrdinalIgnoreCase)))
            {
                var hibernated = string.Equals(personalMachine.State, "hibernated", StringComparison.OrdinalIgnoreCase);
                var entitled = personalMachine.DesktopEnabled || personalMachine.Plan.DesktopEnabled;
                return new CloudBotTarget(
                    IsCloud: true,
                    HostDeviceId: personalMachine.DeviceId ?? hostId,
                    MachineId: personalMachine.Id,
                    TeamId: null,
                    DesktopEnabled: entitled,
                    IsHibernated: hibernated,
                    CloudState: personalMachine.State);
            }

            if (AwAppHost.TryGetExisting<AwTeamSyncBridge>() is { } teamSync)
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
                            DesktopEnabled: tm.DesktopEnabled,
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
                DesktopEnabled: false,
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

        if (bridgeResolver?.Invoke(hostDeviceId) is { } fromBridge)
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
        return runtime.ClientOf(hostDeviceId) ?? runtime.ClientOf(normalized);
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

        return trimmed;
    }
}
