using Octopus.Mobile.Teams;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Remote;

// The team spaces of the account: what they have, and opening one of their computers. State belongs to the UI thread.
internal sealed partial class RemoteWorkspace
{
    // Computers opened from a team. They are not in the account's own list, so a refresh must not take them away.
    private readonly HashSet<string> _teamHostIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _teamMachineCounts = new(StringComparer.Ordinal);

    public IReadOnlyList<MobileTeamSpace> Teams { get; private set; } = [];

    public string? ActiveTeamId { get; private set; }

    public async Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default)
    {
        var listed = await CallCloudRelayAsync(relay => RelayTeamClient.ListTeamsAsync(relay, cancellationToken), cancellationToken).ConfigureAwait(false);
        return await UiAsync(() =>
        {
            Teams =
            [
                .. listed.Select(team => new MobileTeamSpace(
                    team.Id,
                    team.Name,
                    team.Slug,
                    team.Role,
                    team.Plan,
                    team.MemberCount ?? 0,
                    _teamMachineCounts.GetValueOrDefault(team.Id),
                    team.CreatedAt)),
            ];
            if (Teams.All(team => !string.Equals(team.Id, ActiveTeamId, StringComparison.Ordinal))) ActiveTeamId = null;
            return Teams;
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(string teamId, CancellationToken cancellationToken = default)
    {
        // A role may see one kind and not the other: what can be listed shows, and only when nothing can it is an error.
        var cloudTask = TryListAsync(relay => RelayTeamClient.ListCloudMachinesAsync(relay, teamId, cancellationToken), cancellationToken);
        var selfHostedTask = TryListAsync(relay => RelayTeamClient.ListSelfHostedHostsAsync(relay, teamId, cancellationToken), cancellationToken);
        var (cloud, cloudError) = await cloudTask.ConfigureAwait(false);
        var (selfHosted, selfHostedError) = await selfHostedTask.ConfigureAwait(false);
        if (cloudError is not null && selfHostedError is not null) throw new IOException(cloudError.Message, cloudError);

        List<MobileTeamMachine> machines =
        [
            .. cloud.Select(machine => new MobileTeamMachine(
                machine.Id,
                teamId,
                machine.Name,
                MobileTeamMachineKind.Cloud,
                machine.DeviceId,
                machine.State,
                machine.Online || string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase),
                machine.AccessLevel,
                machine.Region,
                [.. new[] { machine.Region, machine.PlanId }.OfType<string>().Where(tag => !string.IsNullOrWhiteSpace(tag))],
                machine.UpdatedAt ?? machine.CreatedAt)),
            .. selfHosted.Select(host => new MobileTeamMachine(
                host.Id,
                teamId,
                host.Name,
                MobileTeamMachineKind.SelfHosted,
                host.DeviceId,
                host.Status,
                host.Online,
                host.EffectiveAccessLevel,
                string.Join(' ', new[] { host.Os, host.Arch }.Where(part => !string.IsNullOrWhiteSpace(part))),
                host.Tags ?? [],
                host.LastSeenAt ?? host.CreatedAt)),
        ];
        await UiAsync(() =>
        {
            _teamMachineCounts[teamId] = machines.Count;
            Teams = [.. Teams.Select(team => string.Equals(team.Id, teamId, StringComparison.Ordinal) ? team with { MachineCount = machines.Count } : team)];
        }).ConfigureAwait(false);
        return machines;
    }

    public async Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(string teamId, CancellationToken cancellationToken = default)
    {
        var listed = await CallCloudRelayAsync(
            relay => RelayTeamClient.ListSharedSessionsAsync(relay, teamId, statusFilter: null, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return
        [
            .. listed.Select(session => new MobileTeamSession(
                session.Id,
                teamId,
                session.HostId,
                session.HostDeviceId,
                session.SessionId,
                session.Title,
                session.ProjectName,
                session.AgentId,
                session.Status,
                session.PendingApprovalCount,
                session.LastActivityAt)),
        ];
    }

    public void SetActiveTeam(string? teamId) => ActiveTeamId = string.IsNullOrWhiteSpace(teamId) ? null : teamId;

    public async Task<RemoteHost?> OpenTeamMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default)
    {
        var deviceId = string.IsNullOrWhiteSpace(machine.DeviceId) ? machine.Id : machine.DeviceId;
        var isCloud = machine.Kind == MobileTeamMachineKind.Cloud;
        var known = await UiAsync(() => Hosts.FirstOrDefault(host =>
            string.Equals(host.Id, deviceId, StringComparison.Ordinal)
            || (isCloud && string.Equals(host.CloudMachineId, machine.Id, StringComparison.Ordinal)))).ConfigureAwait(false);
        if (known is not null)
        {
            return known.IsCloud ? await ConnectCloudHostAsync(known, cancellationToken).ConfigureAwait(false) : known;
        }

        // Named before connecting, so that the refresh a new connection causes already keeps it.
        await UiAsync(() => _teamHostIds.Add(deviceId)).ConfigureAwait(false);
        if (isCloud && !string.IsNullOrWhiteSpace(machine.DeviceId)) await ConnectCloudWithRetryAsync(machine.DeviceId, cancellationToken).ConfigureAwait(false);
        return await UiAsync(() =>
        {
            if (!_states.TryGetValue(deviceId, out var state))
            {
                var host = new RemoteHost(deviceId, machine.Name, HostLink.Offline, isPaired: _connections.Hosts.Find(deviceId) is not null)
                {
                    Platform = machine.RegionOrOs,
                    IsCloud = isCloud,
                    CloudMachineId = isCloud ? machine.Id : null,
                    CloudState = isCloud ? machine.State : null,
                    LastSeen = machine.LastSeenAt,
                };
                _states[deviceId] = state = new HostState(host) { AccountOnline = machine.IsOnline };
                _knownHosts[deviceId] = host;
                _knownHostNames[deviceId] = machine.Name;
                Hosts.Add(host);
            }
            Sync(state);
            return state.Host;
        }).ConfigureAwait(false);
    }

    private void ForgetTeams()
    {
        Teams = [];
        ActiveTeamId = null;
        _teamHostIds.Clear();
        _teamMachineCounts.Clear();
    }

    private async Task<(IReadOnlyList<T> Items, IOException? Error)> TryListAsync<T>(
        Func<RelayEndpoint, Task<IReadOnlyList<T>>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await CallCloudRelayAsync(call, cancellationToken).ConfigureAwait(false), null);
        }
        catch (IOException e)
        {
            return ([], e);
        }
    }
}
