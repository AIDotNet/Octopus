using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json.Nodes;
using AwAUI.Platform;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;
using Octopus.Core.SystemMetrics;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Remote.Protocol;
using Octopus.Ssh;

namespace Octopus.App.Runtime;

/// <summary>The fleet workbench: what it shows, and what its buttons do.</summary>
public sealed partial class AwWorkbenchRuntime : IFleetHost
{
    private const int ProbeSeconds = 8;
    private const int MaxFleetOutput = 20_000;
    private static readonly TimeSpan FleetCommandTime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, (double? Cpu, double? Memory, string? Os)> _fleetLoad = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, double>> _fleetQuota = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Stamp, FleetWorktreeFacts Facts)> _fleetWorktrees = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _fleetFetching = new(StringComparer.Ordinal);
    private static readonly TimeSpan FleetBadgeDelay = TimeSpan.FromMilliseconds(400);
    private AwDeviceDispatchGate? _fleetGate;
    private int _fleetBadgeQueued;
    private FleetWorkbenchState? _fleetState;
    private DateTimeOffset _fleetQuotaReadAt;
    private readonly FleetTurnClock _fleetTurns = new(TimeProvider.System);

    public bool IsFleetMode { get; private set; }

    /// <summary>Made when the page is first opened.</summary>
    public FleetWorkbenchState? FleetState => _fleetState;

    public event EventHandler? FleetChanged;

    public int WaitingDispatches => AwAppHost.TryGetExisting<AwDeviceDispatchGate>()?.Waiting ?? 0;

    private RemoteClientRuntime? FleetClients => _remoteHost?.ClientRuntime ?? AwAppHost.TryGetExisting<RemoteClientRuntime>();

    public void OpenFleet()
    {
        if (_disposed)
        {
            return;
        }

        if (_fleetState is null)
        {
            var assets = new FleetAssetCatalog(FleetAssetDirectory, ReadPluginFleetAssets);
            _fleetState = new FleetWorkbenchState(this, _settings, assets, new AwHostDispatcherAdapter(_platformServices.Dispatcher));
            _ = _fleetState.ReloadAssetsAsync();
        }

        IsSettingsOpen = false;
        SidebarState.IsBotMode = false;
        IsPluginMarketplaceMode = false;
        SidebarState.IsPluginMarketplaceActive = false;
        IsFleetMode = true;
        SidebarState.IsFleetActive = true;
        _fleetState.Refresh();
        SyncActiveDockVisibility();
        CloseTransientPopovers();
        NotifyStateChanged();
    }

    public void CloseFleet()
    {
        if (!IsFleetMode && !SidebarState.IsFleetActive)
        {
            return;
        }

        LeaveFleetMode();
        SyncActiveDockVisibility();
        NotifyStateChanged();
    }

    private void LeaveFleetMode()
    {
        IsFleetMode = false;
        SidebarState.IsFleetActive = false;
    }

    private void OnSidebarFleetRequested(object? sender, EventArgs e)
    {
        if (SidebarState.IsFleetActive) OpenFleet();
        else CloseFleet();
    }

    private void DisposeFleet()
    {
        _fleetState?.Dispose();
        _fleetGate?.Changed -= OnFleetSourceChanged;
        _fleetGate = null;
    }

    public void ToggleFleet()
    {
        if (IsFleetMode) CloseFleet();
        else OpenFleet();
    }

    /// <summary>Looks and rooms are data; plugins that bring only those never start.</summary>
    private static IReadOnlyList<FleetPluginAsset> ReadPluginFleetAssets() => AwAppHost.TryGetExisting<IPluginCatalog>() is not { } plugins
        ? []
        : [.. plugins.Packages.Where(static p => p is { Status: PluginStatus.Enabled, Manifest: not null })
            .SelectMany(static p => p.Manifest!.Contributes.FleetAssets.Select(a => new FleetPluginAsset(p.Id, p.Manifest.Name, Path.Combine(p.Directory, a.Path))))];

    private string FleetAssetDirectory => Path.Combine(_paths.DataDirectory, "fleet-assets");

    private void OnFleetSourceChanged(object? sender, EventArgs e) => OnFleetSourceChanged();

    private void OnFleetSourceChanged(object? sender, string itemId) => OnFleetSourceChanged();

    /// <summary>Tells the page, and updates the number on the rail, which is shown without the page.</summary>
    private void OnFleetSourceChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (IsFleetMode) FleetChanged?.Invoke(this, EventArgs.Empty);
        if (Interlocked.Exchange(ref _fleetBadgeQueued, 1) == 0)
        {
            _ = SyncFleetBadgeSoonAsync();
        }
    }

    /// <summary>Everything the app does comes past here; counting once in a while is enough.</summary>
    private async Task SyncFleetBadgeSoonAsync()
    {
        await Task.Delay(FleetBadgeDelay).ConfigureAwait(false);
        Volatile.Write(ref _fleetBadgeQueued, 0);
        RunOnUi(() =>
        {
            if (!_disposed) SyncFleetBadge();
        });
    }

    private void SyncFleetBadge()
    {
        if (_fleetGate is null && AwAppHost.TryGetExisting<AwDeviceDispatchGate>() is { } gate)
        {
            _fleetGate = gate;
            gate.Changed += OnFleetSourceChanged;
        }

        var (tasks, _) = ReadFleetTasks();
        SidebarState.FleetNeedsCount = tasks.Count(static t => t.NeedsUser) + WaitingDispatches;
    }

    private (IReadOnlyList<FleetTask> Tasks, IReadOnlyList<FleetSession> Sessions) ReadFleetTasks()
    {
        var activity = ActivityService;
        foreach (var device in SidebarState.Devices)
        {
            _fleetTurns.SeeDevice(ResolveDeviceKey(device), device.Kind == AwDeviceKind.Local || device.Status is AwDeviceConnectionStatus.Online or AwDeviceConnectionStatus.SshReady);
        }

        var sent = _settings.Current.Fleet.SentTasks.ToHashSet(StringComparer.Ordinal);
        return FleetTasks.Read(
            _projects.Projects,
            id => FleetActivityOf(id, activity),
            w => _fleetWorktrees.TryGetValue(w.Id, out var known) ? known.Facts : null,
            _fleetFetching.ContainsKey,
            FleetClients?.LocalDeviceId,
            (item, device, isActive) => _fleetTurns.Since(item.Id, device, isActive, item.CreatedAt),
            sent.Contains);
    }

    /// <summary>A background session reports nothing while its agent starts. It would look finished before it has begun.</summary>
    private ItemActivity FleetActivityOf(string itemId, IItemActivityService? service) =>
        service?.Of(itemId) is { } known and not (ItemActivity.Idle or ItemActivity.Done) ? known
        : EffectiveHeadlessAcpManager?.Find(itemId) is { IsBusyForHandoff: true } ? ItemActivity.Working
        : ItemActivity.Idle;

    public FleetSnapshot ReadFleet()
    {
        var clients = FleetClients;
        var (tasks, sessions) = ReadFleetTasks();
        // The cards show the first ones. Only the day counts, so rows do not change places while agents work.
        var projects = _projects.Projects.Where(static p => !p.IsHidden)
            .OrderByDescending(p => p.Id == _projects.Current?.Id)
            .ThenByDescending(static p => p.Items.Select(static i => (i.LastActivityAt ?? i.CreatedAt).LocalDateTime.Date).DefaultIfEmpty().Max())
            .ToList();
        var locals = projects.Where(static p => DeviceKeys.Of(p) == DeviceKeys.Local).ToList();
        var devices = SidebarState.Devices.Select(device =>
        {
            var key = ResolveDeviceKey(device);
            var hostId = device.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud ? device.Id : null;
            var client = hostId is null ? null : clients?.ClientOf(hostId);
            var load = _fleetLoad.GetValueOrDefault(key);
            var online = device.Kind == AwDeviceKind.Local || device.Status == AwDeviceConnectionStatus.Online;
            return new FleetDevice(
                key,
                device.Name,
                device.Kind,
                device.Status,
                device.StatusText,
                client?.Info?.Os is { Length: > 0 } os ? os.ToLowerInvariant() : device.Kind == AwDeviceKind.Cloud ? "linux" : load.Os,
                online && client?.LastRtt is { } rtt ? Math.Max(1, (int)rtt.TotalMilliseconds) : null,
                device.IsCollabAllowed == true,
                ReadFleetAgents(key, hostId, clients),
                [.. projects.Where(p => DeviceKeys.Of(p) == key).Select(p => new FleetProject(
                    p.Id,
                    p.Name,
                    p.Path,
                    p.Workspaces.Count,
                    p.Items.Count(static i => i.Kind == ProjectItemKind.Agent),
                    hostId is null ? null : locals.FirstOrDefault(l => l.DeviceRepos.Any(r => r.HostId == hostId && r.RemoteProjectId == p.RemoteId))?.Id))],
                online ? load.Cpu : null,
                online ? load.Memory : null);
        }).ToList();
        return new FleetSnapshot(devices, tasks, sessions);
    }

    private List<FleetAgent> ReadFleetAgents(string key, string? hostId, RemoteClientRuntime? clients)
    {
        var quota = _fleetQuota.GetValueOrDefault(key);
        double? Left(string id) => quota is not null && quota.TryGetValue(id, out var left) ? left : null;
        if (hostId is not null)
        {
            return [.. (clients?.AgentsOf(hostId) ?? []).Where(static a => a.SupportsAcp)
                .Select(a => new FleetAgent(a.Id, string.IsNullOrWhiteSpace(a.Name) ? a.Id : a.Name, Left(a.Id)))];
        }

        return key != DeviceKeys.Local
            ? []
            : [.. (AgentScanner?.Current.Installations ?? []).Select(a => _agentCatalog.Find(a.AgentId)).OfType<AgentDefinition>().Where(static a => a.SupportsAcp)
                .Select(a => new FleetAgent(a.Id, a.Name, Left(a.Id)))];
    }

    public async Task PollFleetAsync(CancellationToken cancellationToken)
    {
        var clients = FleetClients;
        var online = SidebarState.Devices
            .Where(static d => d.Kind == AwDeviceKind.Local || (d.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud && d.Status == AwDeviceConnectionStatus.Online))
            .Select(d => (Key: ResolveDeviceKey(d), HostId: d.Kind == AwDeviceKind.Local ? null : d.Id)).ToList();
        var readQuota = DateTimeOffset.UtcNow - _fleetQuotaReadAt > TimeSpan.FromMinutes(1);
        if (readQuota) _fleetQuotaReadAt = DateTimeOffset.UtcNow;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(ProbeSeconds));
        await Task.WhenAll(
        [
            .. online.Select(d => ReadFleetLoadAsync(d.Key, d.HostId, clients, limit.Token)),
            .. readQuota ? online.Select(d => ReadFleetQuotaAsync(d.Key, d.HostId, clients, limit.Token)) : [],
            ProbeFleetWorktreesAsync(clients, limit.Token),
            ProbeWorktreesHereAsync(limit.Token),
        ]).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        OnFleetSourceChanged();
        RunOnUi(SyncFleetBadge);
    }

    private async Task ReadFleetLoadAsync(string key, string? hostId, RemoteClientRuntime? clients, CancellationToken cancellationToken)
    {
        // Asking about a machine that is not connected would connect it.
        if ((hostId is not null && clients?.ClientOf(hostId) is not { SupportsSystemMetrics: true })
            || AwAppHost.TryGet<IPluginSystemService>() is not { } metrics)
        {
            _ = _fleetLoad.TryRemove(key, out _);
            return;
        }

        try
        {
            var load = await metrics.GetSnapshotAsync(
                key, new SystemMetricsRequest { IncludeDisk = false, IncludeNetwork = false, IncludeProcesses = false }, cancellationToken).ConfigureAwait(false);
            _fleetLoad[key] = (Rounded(load.Cpu?.UsagePercent), Rounded(load.Memory?.UsedPercent), load.Host.Os);
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            _ = _fleetLoad.TryRemove(key, out _);
        }

        static double? Rounded(double? percent) => percent is { } p ? Math.Round(Math.Clamp(p, 0, 100)) : null;
    }

    private async Task ReadFleetQuotaAsync(string key, string? hostId, RemoteClientRuntime? clients, CancellationToken cancellationToken)
    {
        if (hostId is null)
        {
            _fleetQuota[key] = (_pluginHost?.UsageRegistry.All ?? [])
                .Select(static s => (s.AgentId, Used: MostUsed(s.Snapshot)))
                .Where(static s => s.Used is not null)
                .GroupBy(static s => s.AgentId, StringComparer.Ordinal)
                // Several accounts: the one with the most left decides whether the agent can still work.
                .ToDictionary(static g => g.Key, static g => Math.Round(Math.Clamp(100 - g.Min(static s => s.Used!.Value), 0, 100)), StringComparer.Ordinal);
            return;
        }

        if (clients?.ClientOf(hostId) is not { SupportsUsageSummary: true } client)
        {
            return;
        }

        try
        {
            var summary = await client.GetUsageSummaryAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            _fleetQuota[key] = summary.Agents.Where(static a => a.Windows.Any(static w => !w.Reset))
                .GroupBy(static a => a.AgentId, StringComparer.Ordinal)
                .ToDictionary(
                    static g => g.Key,
                    static g => Math.Round(Math.Clamp(100 - g.Min(static a => a.Windows.Where(static w => !w.Reset).Max(static w => w.UsedPercent)), 0, 100)),
                    StringComparer.Ordinal);
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            // The last known numbers stay.
        }

        static double? MostUsed(JsonObject snapshot) => (snapshot["windows"] as JsonArray)?
            .Select(static w => w?["usedPercent"] is JsonValue value && value.TryGetValue<double>(out var used) ? used : (double?)null)
            .Max();
    }

    /// <summary>Finds out whether finished worktrees on other machines hold work that is not here yet. Asked once per finished turn.</summary>
    private async Task ProbeFleetWorktreesAsync(RemoteClientRuntime? clients, CancellationToken cancellationToken)
    {
        if (clients is null || AwAppHost.TryGet<IDeviceWorkspaces>() is not { } devices)
        {
            return;
        }

        var activity = ActivityService;
        var asked = await _platformServices.Dispatcher.InvokeAsync(() => Task.FromResult(
            _projects.Projects.SelectMany(static p => p.Workspaces.Select(w => (Project: p, Workspace: w)))
                .Where(x => x.Workspace.Device is { Missing: false, HostId.Length: > 0 } d && clients.ClientOf(d.HostId) is not null)
                .Select(x => (x.Workspace, Items: x.Project.Items.Where(i => i.WorkspaceId == x.Workspace.Id).ToList()))
                .Where(x => x.Items.Count > 0 && x.Items.All(i => activity?.Of(i.Id) is not (ItemActivity.Working or ItemActivity.Waiting)))
                .Select(static x => (x.Workspace, Stamp: $"{x.Items.Max(static i => i.LastCompletedAt):O}|{x.Workspace.SyncState}|{x.Workspace.FetchedHeadSha}"))
                .Where(x => !_fleetWorktrees.TryGetValue(x.Workspace.Id, out var known) || known.Stamp != x.Stamp)
                .ToList()), cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(asked.Select(async x =>
        {
            var status = await devices.GetStatusAsync(x.Workspace, cancellationToken).ConfigureAwait(false);
            if (status.Reachable)
            {
                var isKnown = status.HeadSha is null
                    || string.Equals(status.HeadSha, x.Workspace.FetchedHeadSha, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(status.HeadSha, x.Workspace.InitialHead, StringComparison.OrdinalIgnoreCase);
                _fleetWorktrees[x.Workspace.Id] = (x.Stamp, new FleetWorktreeFacts(status.Exists && (status.ChangedFiles > 0 || !isKnown)));
            }
        })).ConfigureAwait(false);
    }

    private static bool IsFleetProbeFailure(Exception e) =>
        e is IOException or RemoteException or TimeoutException or OperationCanceledException or NotSupportedException
            or InvalidOperationException or System.ComponentModel.Win32Exception;

    public async Task<string?> DispatchAsync(FleetDispatch dispatch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        // The project is already on the machine: nothing has to be sent there, and the result stays there.
        var atHome = dispatch.SessionId is null ? _projects.Projects.FirstOrDefault(p => p.Id == dispatch.ProjectId && DeviceKeys.Of(p) == dispatch.DeviceKey) : null;
        if (dispatch.DeviceKey == DeviceKeys.Local)
        {
            return atHome is null
                ? AppLangResources.Get(AppLangResourceKind.FleetReasonSameMachine)
                : await StartHereAsync(atHome, dispatch, cancellationToken).ConfigureAwait(false);
        }

        var (kind, hostId) = DeviceKeys.Parse(dispatch.DeviceKey);
        if (kind != ProjectLocationKind.Remote || hostId is null)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetReasonNoOctopus);
        }

        if (atHome is not null)
        {
            return await StartInRemoteProjectAsync(hostId, atHome, dispatch, cancellationToken).ConfigureAwait(false);
        }

        // The user read the full text next to the machine's name a moment ago; do not ask the same thing twice.
        using var approval = AwAppHost.TryGet<AwDeviceDispatchGate>()?.Approve(hostId, dispatch.Text);
        return dispatch.SessionId is { } sessionId
            ? await HandOverSessionAsync(sessionId, hostId, dispatch, cancellationToken).ConfigureAwait(false)
            : await StartOnDeviceAsync(hostId, dispatch, cancellationToken).ConfigureAwait(false);
    }

    public FleetAgentModels ReadAgentModels(string deviceKey, string agentId, string? projectId = null)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return FleetAgentModels.Empty;
        }

        if (deviceKey == DeviceKeys.Local)
        {
            if (_agentCatalog.Find(agentId) is not { } def)
            {
                return FleetAgentModels.Empty;
            }

            var project = !string.IsNullOrWhiteSpace(projectId)
                ? _projects.Projects.FirstOrDefault(p => p.Id == projectId)
                : null;
            var engineCatalog = GetOrCreateEngineCatalog();
            var context = BuildEngineContext(project, def.Id, item: null);
            var backends = engineCatalog.ListBackends(def, context);
            var effectiveBackend = ResolveDefaultBackendRef(def, backends, item: null, project);
            var models = BuildModelsForEngine(engineCatalog, def, effectiveBackend, context);
            var defaultModel = _settings.Current.Agents.ProfileOf(def.Id).Model;
            if (string.IsNullOrWhiteSpace(defaultModel))
            {
                defaultModel = _settings.Current.Agents.DefaultModel;
            }

            return new FleetAgentModels(
                [.. models.Select(static m => new FleetModelOption(m.Id, m.Label))],
                string.IsNullOrWhiteSpace(defaultModel) ? null : defaultModel);
        }

        if (DeviceKeys.Parse(deviceKey) is (ProjectLocationKind.Remote, { } hostId)
            && FleetClients?.AgentsOf(hostId).FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase)) is { } remoteAgent)
        {
            if (FleetClients?.DispatchModels(hostId, remoteAgent) is { Count: > 0 } shared)
            {
                return new FleetAgentModels([.. shared.Select(static m => new FleetModelOption(m.Id, m.EffectiveLabel))], shared[0].Id);
            }
            var provider = !string.IsNullOrWhiteSpace(remoteAgent.DefaultBackend)
                ? remoteAgent.Providers.FirstOrDefault(p => string.Equals(AgentBackendRefs.Provider(p.Id), remoteAgent.DefaultBackend, StringComparison.Ordinal))
                : null;
            IReadOnlyList<FleetModelOption> options = provider is { Models.Count: > 0 }
                ? [.. provider.Models.Where(static m => !string.IsNullOrWhiteSpace(m.Id)).Select(static m => new FleetModelOption(m.Id, string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label))]
                : [.. remoteAgent.Models.Where(static m => !string.IsNullOrWhiteSpace(m.Id)).Select(static m => new FleetModelOption(m.Id, string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label))];
            return new FleetAgentModels(options, string.IsNullOrWhiteSpace(remoteAgent.DefaultModel) ? null : remoteAgent.DefaultModel);
        }

        return FleetAgentModels.Empty;
    }

    public async Task<IReadOnlyList<string>> PickAttachmentsAsync(CancellationToken cancellationToken)
    {
        if (_disposed || !_platformServices.StoragePicker.IsSupported)
        {
            return [];
        }

        try
        {
            var files = await _platformServices.StoragePicker.OpenFilesAsync(
                new FilePickerOptions
                {
                    Title = AppLangResources.Get(AppLangResourceKind.AgentGuiAttachImage),
                    AllowMultiple = true,
                },
                cancellationToken).ConfigureAwait(false);
            return [.. files.Select(static f => f.Path).Where(static p => !string.IsNullOrWhiteSpace(p))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>The way agents delegate: the session gets the answer when the other machine is done.</summary>
    private static async Task<string?> HandOverSessionAsync(string sessionId, string hostId, FleetDispatch dispatch, CancellationToken cancellationToken)
    {
        if (AwAppHost.TryGet<Octopus.Runtime.Headless.HeadlessCollabHandler>() is not { } collab)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetReasonOffline);
        }

        var args = new JsonObject
        {
            ["device"] = hostId,
            ["agent_id"] = dispatch.AgentId,
            ["prompt"] = dispatch.Text,
            ["permission"] = dispatch.Permission,
            // Fetching is a step of its own on the workbench.
            ["auto_fetch"] = false,
        };
        if (NormalizeModelId(dispatch.ModelId) is { } modelId)
        {
            args["model"] = modelId;
        }

        var result = await collab.CallToolAsync(
            sessionId,
            "delegate_task",
            args,
            cancellationToken).ConfigureAwait(false);
        // The shape of an MCP tool result: errors are a sentence in the text.
        return result["isError"]?.GetValue<bool>() == true ? result["content"]?[0]?["text"]?.GetValue<string>() ?? "?" : null;
    }

    private async Task<string?> StartOnDeviceAsync(string hostId, FleetDispatch dispatch, CancellationToken cancellationToken)
    {
        if (_projects.Projects.FirstOrDefault(p => p.Id == dispatch.ProjectId) is not { } project
            || EnsureRemoteProjectsBridge() is not { } bridge
            || AwAppHost.TryGet<IDeviceWorkspaces>() is not { } devices)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetReasonOffline);
        }

        ProjectWorkspace? workspace = null;
        string error;
        try
        {
            var made = await Task.Run(
                () => devices.CreateForSessionAsync(
                    project, hostId, NewTaskBranch(dispatch.AgentId),
                    project.Path, includeUncommitted: false, progress: null, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            workspace = made.Workspace;
            if (workspace is null)
            {
                return made.Error ?? "?";
            }

            var modelId = NormalizeModelId(dispatch.ModelId);
            var payload = new AwComposerSendPayload(
                dispatch.Text,
                ToFleetAttachmentChips(dispatch.Attachments),
                ModeId: "",
                CustomAgentId: null,
                ModelId: modelId ?? "",
                PermissionId: dispatch.Permission,
                EffortIndex: 0,
                FastMode: false,
                ThinkingEnabled: false);
            var (item, deliveryError) = await bridge.StartDeviceSessionAsync(
                workspace,
                dispatch.AgentId,
                new AgentLaunchOptions { Permission = dispatch.Permission, Model = modelId, ModelPinned = modelId is not null },
                FirstLine(dispatch.Text, dispatch.Attachments),
                payload,
                cancellationToken).ConfigureAwait(false);
            // It runs in the background; opening its card shows the conversation.
            item.TabClosed = true;
            await ChangeProjectsAsync(() => _projects.AddItem(project, item, activate: false)).ConfigureAwait(false);
            SyncFromProjectService();
            return deliveryError;
        }
        catch (OperationCanceledException)
        {
            error = AppLangResources.Get(AppLangResourceKind.SessionDeviceCancelled);
        }
        catch (Exception e) when (IsDeviceSessionFailure(e))
        {
            error = e.Message;
        }

        if (workspace is not null)
        {
            _ = await devices.RemoveAsync(project, workspace, force: true, deleteBranch: true, forceDeleteBranch: true, CancellationToken.None).ConfigureAwait(false);
        }

        return error;
    }

    private (Project Project, ProjectWorkspace Workspace, IDeviceWorkspaces Devices)? FindFleetWorktree(FleetTask task) =>
        _projects.Projects.FirstOrDefault(p => p.Id == task.ProjectId) is { } project
        && ExecutionTargets.FindWorkspace(project, task.WorkspaceId) is { Device: not null } workspace
        && AwAppHost.TryGet<IDeviceWorkspaces>() is { } devices
            ? (project, workspace, devices)
            : null;

    public async Task<string?> FetchWorkAsync(FleetTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (FindFleetWorktree(task) is not var (project, workspace, devices) || !_fleetFetching.TryAdd(workspace.Id, true))
        {
            return null;
        }

        OnFleetSourceChanged();
        try
        {
            var status = await devices.GetStatusAsync(workspace, CancellationToken.None).ConfigureAwait(false);
            if (status.ChangedFiles > 0 && !await Dialogs.ConfirmAsync(
                    AppLangResources.Get(AppLangResourceKind.SessionDeviceFetchDirtyTitle),
                    AppLangResources.Format(AppLangResourceKind.SessionDeviceFetchDirtyBody, workspace.Device!.HostName, status.ChangedFiles),
                    AppLangResources.Get(AppLangResourceKind.SessionDeviceFetchDirtyConfirm)).ConfigureAwait(false))
            {
                return null;
            }

            var fetched = await devices.FetchBackAsync(project, workspace, commitDirty: status.ChangedFiles > 0, CancellationToken.None).ConfigureAwait(false);
            if (fetched.Succeeded) _ = _fleetWorktrees.TryRemove(workspace.Id, out _);
            return fetched.Succeeded ? null : AppLangResources.Format(AppLangResourceKind.SessionDeviceFetchFailed, fetched.Error ?? status.Error ?? "?");
        }
        finally
        {
            _ = _fleetFetching.TryRemove(workspace.Id, out _);
            OnFleetSourceChanged();
        }
    }

    public async Task<string?> MergeWorkAsync(FleetTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (FindTaskWorktreeHere(task) is var (own, worktree))
        {
            return await MergeWorktreeHereAsync(task, own, worktree).ConfigureAwait(false);
        }

        if (FindFleetWorktree(task) is not var (project, workspace, _) || workspace.FetchedLocalBranch is not { Length: > 0 } branch
            || await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false) is not { } root)
        {
            return null;
        }

        var status = await _git.GetStatusAsync(root).ConfigureAwait(false);
        var into = status?.Branch ?? "HEAD";
        if (!await Dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.FleetMergeTitle),
                AppLangResources.Format(AppLangResourceKind.FleetMergeBody, branch, into, project.Name),
                AppLangResources.Get(AppLangResourceKind.FleetMerge)).ConfigureAwait(false))
        {
            return null;
        }

        var merged = await _git.MergeAsync(root, branch).ConfigureAwait(false);
        if (!merged.Succeeded)
        {
            return AppLangResources.Format(AppLangResourceKind.FleetMergeFailed, merged.Error ?? "?");
        }

        await ChangeProjectsAsync(() =>
        {
            workspace.SyncState = WorkspaceSyncState.Merged;
            _projects.UpdateWorkspace(project, workspace);
        }).ConfigureAwait(false);
        return null;
    }

    public async Task CleanWorkAsync(FleetTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (FindFleetWorktree(task) is var (project, workspace, _))
        {
            await ConfirmAndRemoveDeviceWorkspaceAsync(project, workspace).ConfigureAwait(false);
        }
        else if (FindTaskWorktreeHere(task) is var (own, worktree))
        {
            if (!await ConfirmAndRemoveWorkspaceAsync(own, worktree).ConfigureAwait(false)) return;
            // Git keeps a branch with commits that are merged nowhere.
            _ = await _git.DeleteBranchAsync(await _git.FindRepositoryRootAsync(own.Path).ConfigureAwait(false) ?? own.Path, worktree.Branch, force: false).ConfigureAwait(false);
            _ = _fleetWorktrees.TryRemove(worktree.Id, out _);
            await ForgetSentTaskAsync(task.Id).ConfigureAwait(false);
        }
        else if (task.IsSent)
        {
            await ForgetSentTaskAsync(task.Id).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<FleetApproval>> ReadApprovalsAsync(FleetTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (_agentSessions.TryGetValue(task.Id, out var controller))
        {
            return
            [
                .. controller.Bridge.PendingApprovals.Where(static a => !a.IsResolved).Select(static a => new FleetApproval(
                    a.Id,
                    a.Title,
                    FirstFilled(a.ToolArguments, a.Description, a.PlanMarkdown, a.QuestionPrompt),
                    a.WarningMessage.Length > 0 ? a.WarningMessage : null,
                    a.Kind == AwApprovalKind.ToolPermission ? "allow" : null,
                    a.Kind == AwApprovalKind.ToolPermission ? "reject" : null)),
            ];
        }

        if (EffectiveHeadlessAcpManager?.Find(task.Id) is { } conversation)
        {
            return [.. conversation.GetPendingApprovals().Select(ToFleetApproval)];
        }

        var (kind, hostId) = DeviceKeys.Parse(task.DeviceKey);
        if (kind != ProjectLocationKind.Remote || hostId is null || FleetClients?.ClientOf(hostId) is not { SupportsAcpInbox: true } client)
        {
            return [];
        }

        try
        {
            var pending = await client.ListPendingApprovalsAsync(cancellationToken).ConfigureAwait(false);
            return [.. pending.Where(a => a.ItemId == task.Id).Select(ToFleetApproval)];
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            return [];
        }

        static string FirstFilled(params ReadOnlySpan<string> texts)
        {
            foreach (var text in texts)
            {
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            return "";
        }
    }

    public async Task<string?> AnswerApprovalAsync(FleetTask task, FleetApproval approval, bool allow)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(approval);
        if (_agentSessions.TryGetValue(task.Id, out var controller))
        {
            _ = allow ? controller.Bridge.TryApprove(approval.Id) : controller.Bridge.TryReject(approval.Id);
            return null;
        }

        var option = allow ? approval.AllowOption : approval.RejectOption;
        if (option is not null && EffectiveHeadlessAcpManager?.Find(task.Id) is { } conversation)
        {
            await conversation.RespondAsync(new AcpRespondMessage { ItemId = task.Id, EntryId = approval.Id, OptionId = option }).ConfigureAwait(false);
            return null;
        }

        var (_, hostId) = DeviceKeys.Parse(task.DeviceKey);
        if (option is null || hostId is null || FleetClients?.ClientOf(hostId) is not { } client)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetReasonOffline);
        }

        try
        {
            await client.RespondAsync(new AcpRespondMessage { ItemId = task.Id, EntryId = approval.Id, OptionId = option }).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            return e.Message;
        }
    }

    public async Task ReconnectDeviceAsync(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.HostId is { } hostId)
        {
            _ = await ConnectAndSyncRemoteDeviceAsync(hostId, device.Kind == AwDeviceKind.Cloud).ConfigureAwait(false);
        }
    }

    public async Task<string?> DisconnectDeviceAsync(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.HostId is not { } hostId || FleetClients is not { } clients)
        {
            return null;
        }

        try
        {
            await clients.DisconnectAsync(hostId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or RemoteException)
        {
            return e.Message;
        }

        SyncFromProjectService();
        return null;
    }

    public bool CanRemoveDevice(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Kind switch
        {
            // Hosts from included files or patterns have no block of their own to delete.
            AwDeviceKind.Ssh => FindSshHost(device) is { Editable: true },
            // The account brings its cloud machines back.
            AwDeviceKind.Remote => device.HostId is { } hostId && FleetClients?.Hosts.Find(hostId) is not null,
            _ => false,
        };
    }

    public async Task<string?> RemoveDeviceAsync(FleetDevice device, string name)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!CanRemoveDevice(device))
        {
            return null;
        }

        var body = device.IsSsh
            ? AppLangResources.Format(AppLangResourceKind.FleetRemoveSshBody, FindSshHost(device)!.Alias)
            : AppLangResources.Get(AppLangResourceKind.FleetRemovePairedBody);
        if (device.Projects.Count > 0) body += "\n\n" + AppLangResources.Format(AppLangResourceKind.FleetRemoveProjects, device.Projects.Count);
        if (!await Dialogs.ConfirmAsync(
                AppLangResources.Format(AppLangResourceKind.FleetRemoveTitle, name),
                body,
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsRemove),
                isDanger: true).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            if (device.HostId is { } hostId)
            {
                if (FleetClients is { } clients) await clients.RemoveHostAsync(hostId).ConfigureAwait(false);
            }
            else if (FindSshHost(device) is { } host)
            {
                _sshHostCatalog!.Remove(host.Alias);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or RemoteException)
        {
            return device.IsSsh ? AppLangResources.Format(AppLangResourceKind.SettingsSshWriteFailed, e.Message) : e.Message;
        }

        // The sidebar would stay on a machine that is no longer in its list.
        if (_projects.ActiveDeviceKey == device.Key) await ChangeProjectsAsync(() => SidebarState.SelectDevice(DeviceKeys.Local)).ConfigureAwait(false);
        SyncFromProjectService();
        return null;
    }

    private SshHost? FindSshHost(FleetDevice device) => DeviceKeys.Parse(device.Key) is (ProjectLocationKind.Ssh, { } alias)
        ? _sshHostCatalog?.Current.Hosts.FirstOrDefault(h => string.Equals(h.Alias, alias, StringComparison.OrdinalIgnoreCase))
        : null;

    public Task<string?> AskDeviceNameAsync(string name) => Dialogs.PromptNameAsync(new AwNameInputDialogRequest(
        AppLangResources.Get(AppLangResourceKind.FleetRenameTitle),
        name,
        name,
        Description: AppLangResources.Get(AppLangResourceKind.FleetRenameNote),
        FieldLabel: AppLangResources.Get(AppLangResourceKind.FleetLookName)));

    public void OpenDeviceSettings(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        OpenSettings(device.IsSsh ? "ssh" : "general", device.HostId);
    }

    public void SetDeviceAllowed(FleetDevice device, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.HostId is { } hostId && device.IsAllowed != allowed
            && SidebarState.Devices.FirstOrDefault(d => d.Id == hostId) is { } entry)
        {
            OnSidebarDeviceCollabToggleRequested(this, entry);
        }
    }

    public async Task<FleetCommandResult> RunCommandAsync(FleetDevice device, string command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        var (kind, host) = DeviceKeys.Parse(device.Key);
        if (kind != ProjectLocationKind.Ssh || host is null || AwAppHost.TryGet<IProcessRunner>() is not { } runner)
        {
            return new FleetCommandResult(null, "", AppLangResources.Get(AppLangResourceKind.FleetReasonOffline));
        }

        try
        {
            // The command is the user's own shell line, so it goes to the shell of the host as it was typed.
            var arguments = SshCommands.Arguments(host, command, [.. SshCommands.Unattended, .. AwAppHost.TryGet<RemoteFiles>()?.SharedOptions ?? []]);
            var result = await runner.RunAsync("ssh", arguments, timeout: FleetCommandTime, cancellationToken: cancellationToken).ConfigureAwait(false);
            var output = string.Join('\n', new[] { result.StandardOutput.TrimEnd(), result.StandardError.TrimEnd() }.Where(static t => t.Length > 0));
            // The end of a long log says what happened.
            if (output.Length > MaxFleetOutput) output = "…" + output[^MaxFleetOutput..];
            return new FleetCommandResult(result.TimedOut ? null : result.ExitCode, output, result.TimedOut ? AppLangResources.Get(AppLangResourceKind.FleetCommandTimedOut) : null);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new FleetCommandResult(null, "", e.Message);
        }
    }

    public IReadOnlyList<FleetInstallable> ReadInstallable(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var isWindows = device.Os == "windows";
        return
        [
            .. _agentCatalog.Definitions.Where(a => a.SupportsAcp && device.Agents.All(i => i.Id != a.Id)).OrderBy(static a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(a => new FleetInstallable(a.Id, a.Name, CommandOf(a))),
        ];

        // Hints are ordered by preference; scripts for the other kind of shell are of no use.
        string? CommandOf(AgentDefinition agent) => agent.Detect.InstallHints.Select(static h => h.Command).FirstOrDefault(c =>
            !string.IsNullOrWhiteSpace(c) && !c.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && !(isWindows ? c.Contains("| bash", StringComparison.Ordinal) || c.Contains("| sh", StringComparison.Ordinal) || c.StartsWith("brew ", StringComparison.Ordinal)
                : c.Contains("iex", StringComparison.Ordinal) || c.StartsWith("winget ", StringComparison.Ordinal) || c.StartsWith("scoop ", StringComparison.Ordinal)));
    }

    public async Task<string?> PlanInstallAsync(string agentId) =>
        AwAppHost.TryGet<IAgentInstaller>() is { } installer && _agentCatalog.Find(agentId) is { } agent
            ? (await installer.PlanAsync(agent).ConfigureAwait(false))?.CommandLine
            : null;

    public async Task<string?> InstallAgentAsync(string agentId)
    {
        if (AwAppHost.TryGet<Settings.Agents.AgentCliUpdates>() is not { } updates)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetInstallNoCommand);
        }

        return await updates.InstallAsync(agentId).ConfigureAwait(false) is null ? AppLangResources.Get(AppLangResourceKind.FleetInstallNotStarted) : null;
    }

    public void CopyText(string text) => _ = _platformServices.Clipboard.SetTextAsync(text);

    public void OpenSession(string itemId)
    {
        CloseFleet();
        FocusSession(itemId);
    }

    public async Task OpenProjectAsync(string projectId)
    {
        CloseFleet();
        await SelectProjectAsync(projectId).ConfigureAwait(false);
    }

    public async Task OpenTerminalAsync(string projectId)
    {
        await OpenProjectAsync(projectId).ConfigureAwait(false);
        RunOnUi(() => _ = OpenTerminalTab());
    }

    public async Task<string?> SendProjectAsync(string projectId, FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.HostId is not { } hostId || _projects.Projects.FirstOrDefault(p => p.Id == projectId) is not { } project
            || AwAppHost.TryGet<IDeviceWorkspaces>() is not { } devices)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetReasonOffline);
        }

        var error = await Task.Run(() => devices.SendRepositoryAsync(project, hostId, CancellationToken.None)).ConfigureAwait(false);
        if (error is null)
        {
            _ = await ConnectAndSyncRemoteDeviceAsync(hostId, device.Kind == AwDeviceKind.Cloud).ConfigureAwait(false);
        }

        return error;
    }

    public async Task MakeAssetAsync(string kind, string? deviceName)
    {
        Directory.CreateDirectory(FleetAssetDirectory);
        if (_projects.Current is null || DeviceKeys.Of(_projects.Current) != DeviceKeys.Local)
        {
            // The files are written on this computer, so the session needs a project of this computer.
            var local = _projects.Projects.FirstOrDefault(static p => !p.IsHidden && DeviceKeys.Of(p) == DeviceKeys.Local);
            if (local is null)
            {
                _ = Dialogs.ConfirmAsync(
                    AppLangResources.Get(AppLangResourceKind.FleetMakeWithAi),
                    AppLangResources.Get(AppLangResourceKind.FleetMakeNeedsProject),
                    AppLangResources.Get(AppLangResourceKind.RemoteOk));
                return;
            }

            await SelectProjectAsync(local.Id).ConfigureAwait(false);
        }

        CloseFleet();
        RunOnUi(() => _ = OpenAgentTab(
            _settings.Current.Agents.DefaultAgentId ?? "claude",
            workingDirectory: FleetAssetDirectory,
            title: AppLangResources.Get(AppLangResourceKind.FleetMakeTabTitle),
            launch: new AgentLaunchOptions
            {
                Surface = AgentSurface.Gui,
                DraftSkill = AwBuiltinSkills.FleetAssets,
                DraftText = kind == FleetAsset.RoomKind ? AppLangResources.Get(AppLangResourceKind.FleetMakeRoomDraft)
                    : deviceName is null ? AppLangResources.Get(AppLangResourceKind.FleetMakeDeviceDraft)
                    : AppLangResources.Format(AppLangResourceKind.FleetMakeDeviceDraftFor, deviceName),
            }));
    }

    public async Task<string?> ExportAssetAsync(FleetAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        // A look with pictures is more than one file.
        var pictures = asset is { Folder: not null, Image: { } image } ? image.Files.Distinct(StringComparer.Ordinal).ToArray() : [];
        var (kind, extension) = pictures.Length > 0 ? ("ZIP", ".zip") : ("JSON", ".json");
        var file = await _platformServices.StoragePicker.SaveFileAsync(new FilePickerOptions
        {
            SuggestedFileName = asset.Id + extension,
            FileTypes = { new FilePickerFileType(kind) { Patterns = { "*" + extension } } },
        }).ConfigureAwait(false);
        if (file?.Path is not { Length: > 0 } path)
        {
            return null;
        }

        try
        {
            if (pictures.Length == 0)
            {
                await File.WriteAllTextAsync(path, FleetAssetReader.Write(asset)).ConfigureAwait(false);
                return null;
            }

            using var stream = File.Create(path);
            using var package = new ZipArchive(stream, ZipArchiveMode.Create);
            // Unpacked into the folder of looks it can be used as it is.
            using (var writer = new StreamWriter(package.CreateEntry($"{asset.Id}/{FleetAssetCatalog.FileName}").Open()))
            {
                await writer.WriteAsync(FleetAssetReader.Write(asset)).ConfigureAwait(false);
            }

            foreach (var name in pictures) _ = package.CreateEntryFromFile(Path.Combine(asset.Folder!, name), $"{asset.Id}/{name}");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }
}
