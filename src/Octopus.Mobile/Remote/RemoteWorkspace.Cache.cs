using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Local disk/memory cache hydration and incremental workspace/sync persistence (Phases 1 & 2).
internal sealed partial class RemoteWorkspace
{
    private string? _lastCacheScopeKey;

    private string? CurrentCacheScopeKey()
    {
        if (_session.Account is { } account)
        {
            var identity = !string.IsNullOrWhiteSpace(account.Name) ? account.Name : "account";
            return $"{_settings.Server}\0{identity}";
        }
        return _settings.LocalOnly ? "local-only" : null;
    }

    /// <summary>
    /// Hydrates cached hosts, cloud machine metadata, projects, sessions, bots, bot groups, and agent catalogs
    /// from local disk before any network request completes so cold startup renders immediately (stale-while-revalidate).
    /// Safe to call from startup before the first frame or from the UI thread.
    /// </summary>
    public void HydrateFromCache()
    {
        if (_disposed) return;
        var scopeKey = CurrentCacheScopeKey();
        if (scopeKey is null) return;
        _lastCacheScopeKey = scopeKey;

        var index = _workspaceCache.TryLoadIndex(scopeKey);
        if (index is null) return;

        var hostSnapshots = new Dictionary<string, CachedHostWorkspaceSnapshot>(StringComparer.Ordinal);
        foreach (var summary in index.Hosts)
        {
            if (_workspaceCache.TryLoadHost(summary.Id) is { } snap)
            {
                hostSnapshots[summary.Id] = snap;
            }
        }

        Ui(() => ApplyCachedWorkspaceIndex(index, hostSnapshots));
    }

    private void ApplyCachedWorkspaceIndex(
        CachedWorkspaceIndex index,
        Dictionary<string, CachedHostWorkspaceSnapshot> hostSnapshots)
    {
        if (_disposed || Hosts.Count > 0) return;

        _cloudEnabled = index.CloudEnabled;
        _cloudMachine = index.CloudMachine is { } cm ? FromCachedCloudMachine(cm) : null;
        if (index.Hosts.Count > 0 || index.OtherDevices.Count > 0)
        {
            Volatile.Write(ref _devicesETag, index.DevicesETag);
        }
        if (index.CloudEnabled || index.CloudMachine is not null)
        {
            Volatile.Write(ref _cloudMachinesETag, index.CloudMachinesETag);
        }
        if (index.OtherDevices.Count > 0)
        {
            ReplaceValues(OtherDevices, [.. index.OtherDevices.Select(static d =>
                new AccountDevice(d.Id, d.Name, d.IsCurrent, d.IsOnline, d.LastSeen, d.Platform))]);
        }

        foreach (var summary in index.Hosts)
        {
            if (_states.ContainsKey(summary.Id)) continue;
            var host = new RemoteHost(summary.Id, summary.Name, HostLink.Offline, summary.IsPaired)
            {
                LastSeen = summary.LastSeen,
                Platform = summary.Platform,
                IsCloud = summary.IsCloud,
                CloudMachineId = summary.CloudMachineId,
                CloudState = summary.CloudState,
                CloudStage = summary.CloudStage,
                DesktopEnabled = summary.DesktopEnabled,
                AcceptsPassword = summary.AcceptsPassword,
            };
            var state = new HostState(host)
            {
                AccountOnline = summary.AccountOnline,
            };
            host.IsAccountOnline = summary.AccountOnline;
            _states[summary.Id] = state;
            _knownHosts[summary.Id] = host;
            _knownHostNames[summary.Id] = host.Name;
            Hosts.Add(host);

            if (hostSnapshots.TryGetValue(summary.Id, out var snap))
            {
                ApplyCachedHostSnapshotOnUi(state, snap);
            }
        }

        if (_cloudEnabled || _cloudMachine is not null)
        {
            CloudChanged?.Invoke();
        }
    }

    private void ApplyCachedHostSnapshotOnUi(HostState state, CachedHostWorkspaceSnapshot snap)
    {
        if (snap.Agents.Count > 0) ApplyAgents(state, snap.Agents);
        if (snap.ProjectGroups.Count > 0) ApplyProjectGroups(state.Host, snap.ProjectGroups);
        if (snap.Projects.Count > 0)
        {
            var items = snap.ItemsByProject.ToDictionary(
                static kv => kv.Key,
                static kv => (IReadOnlyList<ItemMessage>)kv.Value,
                StringComparer.Ordinal);
            Apply(state, client: null, snap.Projects, items, markHostSynced: false);
        }
        if (snap.Bots.Count > 0) ApplyBots(state.Host, snap.Bots);
        if (snap.BotGroups.Count > 0) ApplyBotGroups(state.Host, snap.BotGroups);
        state.HasHydratedCache = true;
    }

    /// <summary>Captures current host/device/cloud index on the UI thread and persists it asynchronously off-thread.</summary>
    private void PersistWorkspaceIndexFromUi()
    {
        var scopeKey = CurrentCacheScopeKey();
        if (scopeKey is null) return;
        _lastCacheScopeKey = scopeKey;

        var snapshot = new CachedWorkspaceIndex
        {
            ScopeKey = scopeKey,
            UpdatedAt = DateTimeOffset.UtcNow,
            DevicesETag = Volatile.Read(ref _devicesETag),
            CloudMachinesETag = Volatile.Read(ref _cloudMachinesETag),
            CloudEnabled = _cloudEnabled,
            CloudMachine = _cloudMachine is { } cm ? ToCachedCloudMachine(cm) : null,
            Hosts =
            [
                .. Hosts.Where(h => !_teamHostIds.Contains(h.Id)).Select(h => new CachedHostSummary
                {
                    Id = h.Id,
                    Name = h.Name,
                    IsPaired = h.IsPaired,
                    AccountOnline = _states.TryGetValue(h.Id, out var st) && st.AccountOnline,
                    AcceptsPassword = h.AcceptsPassword,
                    LastSeen = h.LastSeen,
                    Platform = h.Platform,
                    IsCloud = h.IsCloud,
                    CloudMachineId = h.CloudMachineId,
                    CloudState = h.CloudState,
                    CloudStage = h.CloudStage,
                    DesktopEnabled = h.DesktopEnabled,
                }),
            ],
            OtherDevices =
            [
                .. OtherDevices.Select(static d => new CachedAccountDevice
                {
                    Id = d.Id,
                    Name = d.Name,
                    IsCurrent = d.IsCurrent,
                    IsOnline = d.IsOnline,
                    LastSeen = d.LastSeen,
                    Platform = d.Platform,
                }),
            ],
        };

        _ = Task.Run(() => _workspaceCache.SaveIndex(snapshot));
    }

    private void ClearAllLocalCaches()
    {
        _lastCacheScopeKey = null;
        Volatile.Write(ref _devicesETag, null);
        Volatile.Write(ref _lastDevices, null);
        Volatile.Write(ref _cloudMachinesETag, null);
        Volatile.Write(ref _lastCloudResult, null);
        ClearBotGroupRoomCache();
        _ = Task.Run(() =>
        {
            _workspaceCache.ClearAll();
            _conversationCache.ClearAll();
        });
    }

    private void RemoveHostLocalCaches(string hostId)
    {
        ClearBotGroupRoomCache(hostId);
        _ = Task.Run(() =>
        {
            _workspaceCache.RemoveHost(hostId);
            _conversationCache.RemoveHost(hostId);
        });
    }

    private static CachedHostWorkspaceSnapshot MergeWorkspaceSyncIntoCache(
        string hostId,
        CachedHostWorkspaceSnapshot? previous,
        WorkspaceSyncMessage sync)
    {
        var next = new CachedHostWorkspaceSnapshot
        {
            Version = MobileWorkspaceCache.SchemaVersion,
            HostId = hostId,
            UpdatedAt = DateTimeOffset.UtcNow,
            AgentsHash = sync.AgentsHash ?? previous?.AgentsHash,
            Agents = sync.Agents ?? (previous is not null ? [.. previous.Agents] : []),
            ProjectsHash = sync.ProjectsHash ?? previous?.ProjectsHash,
            Projects = sync.Projects ?? (previous is not null ? [.. previous.Projects] : []),
            ProjectGroups = sync.Projects is not null
                ? sync.ProjectGroups ?? []
                : previous is not null ? [.. previous.ProjectGroups] : [],
            ItemHashes = sync.ItemHashes is not null
                ? new Dictionary<string, string>(sync.ItemHashes, StringComparer.Ordinal)
                : previous is not null
                    ? new Dictionary<string, string>(previous.ItemHashes, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal),
            ItemsByProject = previous is not null
                ? previous.ItemsByProject.ToDictionary(static kv => kv.Key, static kv => new List<ItemMessage>(kv.Value), StringComparer.Ordinal)
                : new Dictionary<string, List<ItemMessage>>(StringComparer.Ordinal),
            BotsHash = sync.BotsHash ?? previous?.BotsHash,
            Bots = sync.Bots ?? (previous is not null ? [.. previous.Bots] : []),
            BotGroupsHash = sync.BotGroupsHash ?? previous?.BotGroupsHash,
            BotGroups = sync.BotGroups ?? (previous is not null ? [.. previous.BotGroups] : []),
        };

        if (sync.RemovedProjectIds is { Count: > 0 } removed)
        {
            foreach (var removedId in removed)
            {
                next.ItemsByProject.Remove(removedId);
                next.ItemHashes.Remove(removedId);
            }
        }

        if (sync.Items is { Count: > 0 } changedItems)
        {
            foreach (var (projectId, projectItems) in changedItems)
            {
                next.ItemsByProject[projectId] = projectItems;
            }
        }

        // Keep ItemsByProject pruned to active projects whenever Projects changed.
        if (sync.Projects is not null)
        {
            var activeIds = next.Projects.Select(static p => p.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var staleId in next.ItemsByProject.Keys.Where(id => !activeIds.Contains(id)).ToList())
            {
                next.ItemsByProject.Remove(staleId);
                next.ItemHashes.Remove(staleId);
            }
        }

        return next;
    }

    private static CachedHostWorkspaceSnapshot BuildHostSnapshotFromLegacyLoad(
        string hostId,
        IReadOnlyList<AgentMessage> agents,
        IReadOnlyList<ProjectMessage> projects,
        IReadOnlyList<ProjectGroupMessage> projectGroups,
        Dictionary<string, IReadOnlyList<ItemMessage>> items,
        IReadOnlyList<BotMessage> bots,
        IReadOnlyList<BotGroupMessageDto> botGroups)
    {
        var itemsByProject = new Dictionary<string, List<ItemMessage>>(items.Count, StringComparer.Ordinal);
        var itemHashes = new Dictionary<string, string>(items.Count, StringComparer.Ordinal);
        foreach (var (projectId, projectItems) in items)
        {
            List<ItemMessage> list = [.. projectItems];
            itemsByProject[projectId] = list;
            itemHashes[projectId] = SyncDigest.ComputeItems(list);
        }

        return new CachedHostWorkspaceSnapshot
        {
            Version = MobileWorkspaceCache.SchemaVersion,
            HostId = hostId,
            UpdatedAt = DateTimeOffset.UtcNow,
            AgentsHash = SyncDigest.ComputeAgents(agents),
            Agents = [.. agents],
            ProjectsHash = SyncDigest.ComputeProjects(projects, projectGroups.Count > 0 ? projectGroups : null),
            Projects = [.. projects],
            ProjectGroups = [.. projectGroups],
            ItemHashes = itemHashes,
            ItemsByProject = itemsByProject,
            BotsHash = SyncDigest.ComputeBots(bots),
            Bots = [.. bots],
            BotGroupsHash = SyncDigest.ComputeBotGroups(botGroups),
            BotGroups = [.. botGroups],
        };
    }

    private static CachedCloudMachine ToCachedCloudMachine(MobileCloudMachine m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        DeviceId = m.DeviceId,
        State = m.State,
        Stage = m.Stage,
        Online = m.Online,
        Throttled = m.Throttled,
        CpuMilli = m.CpuMilli,
        MemoryMb = m.MemoryMb,
        DiskGb = m.DiskGb,
        TrafficGb = m.TrafficGb,
        TotalTrafficBytes = m.TotalTrafficBytes,
        TrafficLimitBytes = m.TrafficLimitBytes,
        DiskPeakBytes = m.DiskPeakBytes,
        DiskLimitBytes = m.DiskLimitBytes,
        LastError = m.LastError,
        DesktopEnabled = m.DesktopEnabled,
    };

    private static MobileCloudMachine FromCachedCloudMachine(CachedCloudMachine m) => new(
        Id: m.Id,
        Name: m.Name,
        DeviceId: m.DeviceId,
        State: m.State,
        Stage: m.Stage,
        Online: m.Online,
        Throttled: m.Throttled,
        CpuMilli: m.CpuMilli,
        MemoryMb: m.MemoryMb,
        DiskGb: m.DiskGb,
        TrafficGb: m.TrafficGb,
        TotalTrafficBytes: m.TotalTrafficBytes,
        TrafficLimitBytes: m.TrafficLimitBytes,
        DiskPeakBytes: m.DiskPeakBytes,
        DiskLimitBytes: m.DiskLimitBytes,
        LastError: m.LastError,
        DesktopEnabled: m.DesktopEnabled);
}
