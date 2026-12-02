using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Terminal;

namespace Octopus.App.Remote;

/// <summary>
/// The projects and project groups of this app that live on another computer running Octopus (design/12-远程操作.md §7.2).
/// Their metadata, group membership, appearance (color, icon, thumbnail) and sessions are reconciled from the host on
/// initial connection/pairing, reconnect, and every workspace change notification. What the person does here (a new
/// terminal, closing a tab, renaming an item, moving a project between groups) is forwarded to the host.
/// </summary>
public sealed class RemoteProjects : IDisposable
{
    private const int MaxConcurrentIconFetches = 4;

    private readonly IProjectService _projects;
    private readonly RemoteClientRuntime _runtime;
    private readonly IItemActivityService _activity;
    private readonly IModelProviderService? _providers;
    private readonly IAgentCatalog? _catalog;
    private readonly IProjectIconStore? _icons;
    // The names the person gave, as last sent or received: only a change of one is sent to the host.
    private readonly Dictionary<string, string?> _customTitles = new(StringComparer.Ordinal);
    private readonly Lock _syncGate = new();
    private readonly Dictionary<string, HostSyncState> _hostStates = new(StringComparer.Ordinal);
    private bool _applying;
    private bool _disposed;

    private sealed class HostSyncState
    {
        public RemoteHostClient? LastConnectedClient;
        public long Generation;
        public Task<int>? ActiveTask;
        public TaskCompletionSource<int>? PendingNext;
    }

    public RemoteProjects(
        IProjectService projects,
        RemoteClientRuntime runtime,
        IItemActivityService activity,
        IModelProviderService? providers = null,
        IAgentCatalog? catalog = null,
        IProjectIconStore? icons = null)
    {
        _projects = projects;
        _runtime = runtime;
        _activity = activity;
        _providers = providers;
        _catalog = catalog;
        _icons = icons;
        projects.Changed += OnProjectsChanged;
        runtime.StateChanged += OnHostStateChanged;
        runtime.WorkspaceChanged += OnHostWorkspaceChanged;
        runtime.ItemChanged += OnHostItemChanged;

        // If any paired hosts connected before RemoteProjects was instantiated, sync them immediately.
        foreach (var hostId in runtime.ConnectedHostIds())
        {
            if (runtime.ClientOf(hostId) is { } client)
            {
                OnHostConnected(hostId, client);
            }
        }
    }

    /// <summary>Set by <see cref="CloudAutoStartService"/> to identify Octopus Cloud host IDs without circular DI.</summary>
    internal Func<string, bool>? IsCloudHostCheck { get; set; }

    /// <summary>The client runtime managing live connections to paired remote hosts and Octopus Cloud.</summary>
    internal RemoteClientRuntime Runtime => _runtime;

    /// <summary>True when <paramref name="hostId"/> belongs to the user's Octopus Cloud computer.</summary>
    internal bool IsCloudHost(string hostId) => IsCloudHostCheck?.Invoke(hostId) == true;

    /// <summary>The last sync of each host or project, for tests to wait on.</summary>
    internal Task LastSync { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Adds a folder of a paired host as a project: the host makes the project (and the folder when it is missing), or
    /// returns the one that folder already is; it then appears here with the terminals and agents it has there.
    /// </summary>
    public async Task<Project> AddAsync(string hostId, string path, string? name)
    {
        var client = _runtime.Hosts.Find(hostId) is not null
            ? await _runtime.ConnectAsync(hostId)
            : await _runtime.ConnectCloudAsync(hostId);
        var created = await client.CreateProjectAsync(path, string.IsNullOrWhiteSpace(name) ? null : name, createFolder: true);
        var project = _projects.AddRemoteProject(hostId, created.Id, created.Path, string.IsNullOrWhiteSpace(name) ? created.Name : name!.Trim());
        await SyncHostAsync(hostId);
        return _projects.Projects.FirstOrDefault(p => p.RemoteHost == hostId && p.RemoteId == created.Id) ?? project;
    }

    /// <summary>
    /// Connects to a remote/cloud host if needed and reconciles its projects, groups, appearance metadata and sessions.
    /// Returns the number of newly added remote projects.
    /// </summary>
    public async Task<int> ImportHostProjectsAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return 0;
        var client = _runtime.ClientOf(hostId);
        if (client is null)
        {
            try
            {
                client = _runtime.Hosts.Find(hostId) is not null
                    ? await _runtime.ConnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false)
                    : await _runtime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
                return 0;
            }
        }
        return await EnqueueHostSyncAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a terminal or agent in a project on its host; it becomes the tab in front here.</summary>
    public async Task<ProjectItem?> CreateItemAsync(Project project, string? agentId = null, AgentLaunchOptions? launch = null)
    {
        if (project.RemoteHost is not { } hostId || project.RemoteId is not { } remoteId) return null;
        var client = _runtime.Hosts.Find(hostId) is not null
            ? await _runtime.ConnectAsync(hostId)
            : await _runtime.ConnectCloudAsync(hostId);

        LlmTunnelProviderMessage? tunnelProvider = null;
        string? requestedSurface = null;
        if (agentId is not null)
        {
            if (launch?.Surface == AgentSurface.Gui && client.SupportsAcpGui)
            {
                requestedSurface = ItemSurfaces.Gui;
            }
            else if (launch?.Surface == AgentSurface.Terminal)
            {
                requestedSurface = ItemSurfaces.Terminal;
            }
            else if (launch?.Surface is null && client.SupportsAcpGui)
            {
                var remoteAgent = _runtime.AgentsOf(hostId)
                    .FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase));
                if (remoteAgent is { SupportsAcp: true, DefaultSurface: ItemSurfaces.Gui })
                {
                    requestedSurface = ItemSurfaces.Gui;
                }
            }

            var isCloudHost = IsCloudHostCheck?.Invoke(hostId) == true;
            var effectiveRef = launch?.BackendRef;
            if (string.IsNullOrWhiteSpace(effectiveRef)
                && project.AgentBackends is not null
                && project.AgentBackends.TryGetValue(agentId, out var projectRef))
            {
                effectiveRef = projectRef;
            }

            if (isCloudHost)
            {
                // Cloud hosts temporarily require CoWork providers exclusively.
                if (!AgentBackendRefs.TryParseTunnel(effectiveRef, out var requestedPid)
                    || !CoWorkProviderIds.IsCoWorkProvider(requestedPid))
                {
                    var def = _catalog?.Find(agentId);
                    var coworkProvider = (def is { SupportsManagedProviders: true } && _providers is not null
                        ? _providers.ListCompatibleProviders(def, requireRemoteTunnel: true)
                            .FirstOrDefault(p => CoWorkProviderIds.IsCoWorkProvider(p.Id))
                        : null)
                        ?? throw new RemoteException(
                            RemoteMethods.NotAllowed,
                            "Octopus Cloud 仅支持使用 CoWork 提供商，请先绑定 CoWork 账号并同步模型。");
                    effectiveRef = AgentBackendRefs.Tunnel(coworkProvider.Id);
                }
            }

            if (AgentBackendRefs.TryParseTunnel(effectiveRef, out var providerId)
                && _providers is not null
                && _runtime.LlmProxy is not null)
            {
                if (!client.SupportsLlmTunnel)
                {
                    throw new RemoteException(RemoteMethods.NotAllowed, "The remote host does not support encrypted API tunneling. Update Octopus on the remote host.");
                }
                var provider = _providers.Find(providerId);
                if (provider is null || !provider.Enabled || !provider.AllowRemoteTunnel)
                {
                    throw new RemoteException(RemoteMethods.NotAllowed, "The selected local model provider is disabled or does not allow remote tunneling.");
                }
                if (isCloudHost && !CoWorkProviderIds.IsCoWorkProvider(provider.Id))
                {
                    throw new RemoteException(
                        RemoteMethods.NotAllowed,
                        "Octopus Cloud 仅支持使用 CoWork 提供商，请先绑定 CoWork 账号并同步模型。");
                }
                var grantToken = _runtime.LlmProxy.IssueGrant(hostId, provider.Id);
                tunnelProvider = new LlmTunnelProviderMessage
                {
                    GrantToken = grantToken,
                    DisplayName = provider.Name,
                    Protocol = ProviderProtocolNames.ToConfigName(provider.Protocol),
                    AuthEnvPreference = provider.AuthEnvPreference,
                    IsolateConfigDir = provider.IsolateConfigDir,
                    EnableAutoModeServer = provider.EnableAutoModeServer,
                    Models =
                    [
                        .. provider.Models.Where(m => m.Enabled).Select(m => new LlmTunnelModelMessage
                        {
                            Id = m.Id,
                            DisplayName = m.DisplayName,
                            Tier = m.Tier.ToString(),
                            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                        }),
                    ],
                };
            }
        }

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = remoteId,
            Kind = agentId is null ? ItemKinds.Terminal : ItemKinds.Agent,
            AgentId = agentId,
            Model = launch?.Model,
            Effort = launch?.Effort,
            Prompt = launch?.Prompt,
            Surface = requestedSurface,
            TunnelProvider = tunnelProvider,
        });
        await SyncAsync(project);
        if (_projects.FindItem(created.Id) is not { } item) return null;
        if (tunnelProvider is not null && item.Launch is not null)
        {
            item.Launch.BackendRef = launch?.BackendRef;
        }
        _projects.ActivateItem(item.Id);
        return item;
    }

    /// <summary>What a terminal tab of an item on a host starts with.</summary>
    public ITerminalConnectionFactory TerminalFactory(Project project, ProjectItem item) =>
        new HostTerminalFactory(_runtime, project.RemoteHost ?? "", item.Id);

    /// <summary>Brings every project, group, icon and item of the host in line with it (after connect or change notification).</summary>
    public Task SyncHostAsync(string hostId) => EnqueueHostSyncAsync(hostId);

    public void Dispose()
    {
        List<TaskCompletionSource<int>> waiters;
        lock (_syncGate)
        {
            _disposed = true;
            waiters = [];
            foreach (var state in _hostStates.Values)
            {
                state.Generation++;
                state.LastConnectedClient = null;
                if (state.PendingNext is { } next)
                {
                    waiters.Add(next);
                    state.PendingNext = null;
                }
            }
            _hostStates.Clear();
        }
        foreach (var waiter in waiters) waiter.TrySetResult(0);
        _projects.Changed -= OnProjectsChanged;
        _runtime.StateChanged -= OnHostStateChanged;
        _runtime.WorkspaceChanged -= OnHostWorkspaceChanged;
        _runtime.ItemChanged -= OnHostItemChanged;
    }

    private Task<int> EnqueueHostSyncAsync(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return Task.FromResult(0);
        Task<int> task;
        lock (_syncGate)
        {
            if (_disposed) return Task.FromResult(0);
            if (!_hostStates.TryGetValue(hostId, out var state))
            {
                _hostStates[hostId] = state = new HostSyncState();
            }
            if (state.ActiveTask is null)
            {
                task = state.ActiveTask = RunHostSyncLoopAsync(hostId, state);
            }
            else
            {
                state.PendingNext ??= new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = state.PendingNext.Task;
            }
        }
        LastSync = task;
        return task;
    }

    private async Task<int> RunHostSyncLoopAsync(string hostId, HostSyncState state)
    {
        var firstResult = 0;
        TaskCompletionSource<int>? currentWaiter = null;
        try
        {
            while (true)
            {
                int added;
                try
                {
                    added = await SyncHostOnceAsync(hostId, state).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
                {
                    added = 0;
                }

                if (currentWaiter is null)
                {
                    firstResult = added;
                }
                else
                {
                    currentWaiter.TrySetResult(added);
                    currentWaiter = null;
                }

                lock (_syncGate)
                {
                    if (!_disposed && state.PendingNext is { } next)
                    {
                        currentWaiter = next;
                        state.PendingNext = null;
                        continue;
                    }
                    state.ActiveTask = null;
                    return firstResult;
                }
            }
        }
        finally
        {
            TaskCompletionSource<int>? orphan;
            lock (_syncGate)
            {
                if (state.ActiveTask is { IsCompleted: true })
                {
                    state.ActiveTask = null;
                }
                orphan = state.PendingNext;
                state.PendingNext = null;
            }
            currentWaiter?.TrySetResult(0);
            orphan?.TrySetResult(0);
        }
    }

    private bool IsCurrent(string hostId, HostSyncState state, RemoteHostClient client, long generation)
    {
        lock (_syncGate)
        {
            if (_disposed || state.Generation != generation) return false;
        }
        return ReferenceEquals(_runtime.ClientOf(hostId), client);
    }

    private async Task<int> SyncHostOnceAsync(string hostId, HostSyncState state)
    {
        if (_runtime.ClientOf(hostId) is not { } client) return 0;
        long generation;
        lock (_syncGate)
        {
            if (_disposed) return 0;
            generation = ++state.Generation;
        }

        ProjectListMessage projectList;
        try
        {
            projectList = await client.ListProjectsWithGroupsAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            return 0;
        }

        if (!IsCurrent(hostId, state, client, generation)) return 0;

        var remoteProjects = projectList.Projects ?? [];
        var itemPairs = await Task.WhenAll(remoteProjects.Select(async rp =>
        {
            try
            {
                var items = await client.ListItemsAsync(rp.Id).ConfigureAwait(false);
                return (ProjectId: rp.Id, Items: (IReadOnlyList<ItemMessage>?)items);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
                return (ProjectId: rp.Id, Items: (IReadOnlyList<ItemMessage>?)null);
            }
        })).ConfigureAwait(false);

        if (!IsCurrent(hostId, state, client, generation)) return 0;

        var hasGroups = client.SupportsProjectGroups || projectList.Groups is not null;
        IReadOnlyList<RemoteProjectGroupSnapshot>? groupSnapshots = hasGroups
            ? (projectList.Groups ?? [])
                .Select(g => new RemoteProjectGroupSnapshot(g.Id, g.Name, g.Color, g.MergeWorkspaces))
                .ToList()
            : null;

        var projectSnapshots = new List<RemoteProjectSnapshot>(remoteProjects.Count);
        var missingIcons = new List<(string RemoteProjectId, string RemoteImageKey, string LocalFileName)>();
        var activeLocalImages = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rp in remoteProjects)
        {
            string? cachedLocalImage = null;
            if (!string.IsNullOrWhiteSpace(rp.Image))
            {
                var expectedLocal = ProjectIconStore.RemoteFileName(hostId, rp.Image);
                activeLocalImages.Add(expectedLocal);
                if (_icons is not null && _icons.Exists(expectedLocal))
                {
                    cachedLocalImage = expectedLocal;
                }
                else if (_icons is not null && client.SupportsProjectIcons)
                {
                    missingIcons.Add((rp.Id, rp.Image, expectedLocal));
                }
            }
            projectSnapshots.Add(new RemoteProjectSnapshot(
                rp.Id,
                rp.Path,
                rp.Name,
                rp.Color,
                rp.Icon,
                rp.Image,
                cachedLocalImage,
                rp.GroupId,
                MapWorkspaces(rp.Workspaces)));
        }

        var syncResult = new RemoteHostSyncResult(0, 0, 0, new Dictionary<string, Project>(StringComparer.Ordinal));
        await OnUi(() =>
        {
            if (_disposed || !IsCurrent(hostId, state, client, generation)) return;
            _applying = true;
            try
            {
                syncResult = _projects.SyncRemoteHost(hostId, projectSnapshots, groupSnapshots);
                foreach (var (remoteProjectId, items) in itemPairs)
                {
                    if (items is null || !syncResult.ProjectsByRemoteId.TryGetValue(remoteProjectId, out var project))
                    {
                        continue;
                    }
                    ApplyProjectItems(project, items);
                }
                foreach (var staleId in _customTitles.Keys.Where(id => _projects.FindItem(id) is null).ToList())
                {
                    _customTitles.Remove(staleId);
                }
            }
            finally
            {
                _applying = false;
            }
        }).ConfigureAwait(false);

        if (missingIcons.Count > 0 && _icons is not null && IsCurrent(hostId, state, client, generation))
        {
            var fetchedLock = new Lock();
            using var throttle = new SemaphoreSlim(MaxConcurrentIconFetches, MaxConcurrentIconFetches);
            await Task.WhenAll(missingIcons.Select(async icon =>
            {
                await throttle.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed || !IsCurrent(hostId, state, client, generation)) return;
                    var localFile = await FetchAndCacheIconAsync(hostId, client, icon.RemoteProjectId, icon.RemoteImageKey, icon.LocalFileName).ConfigureAwait(false);
                    if (localFile is null) return;
                    lock (fetchedLock) activeLocalImages.Add(localFile);
                    await OnUi(() =>
                    {
                        if (_disposed || !IsCurrent(hostId, state, client, generation)) return;
                        if (syncResult.ProjectsByRemoteId.TryGetValue(icon.RemoteProjectId, out var project)
                            && _projects.Projects.Contains(project))
                        {
                            _applying = true;
                            try
                            {
                                _projects.SetRemoteProjectImage(project.Id, localFile);
                            }
                            finally
                            {
                                _applying = false;
                            }
                        }
                    }).ConfigureAwait(false);
                }
                finally
                {
                    throttle.Release();
                }
            })).ConfigureAwait(false);
        }

        if (_icons is not null && IsCurrent(hostId, state, client, generation))
        {
            await OnUi(() =>
            {
                foreach (var p in _projects.Projects)
                {
                    if (string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(p.Image))
                    {
                        activeLocalImages.Add(p.Image);
                    }
                }
            }).ConfigureAwait(false);
            _icons.PruneByPrefix(ProjectIconStore.RemoteHostPrefix(hostId), activeLocalImages);
        }

        return syncResult.AddedProjects;
    }

    private async Task<string?> FetchAndCacheIconAsync(
        string hostId,
        RemoteHostClient client,
        string remoteProjectId,
        string expectedRemoteImage,
        string expectedLocalFile)
    {
        if (_icons is null) return null;
        if (_icons.Exists(expectedLocalFile)) return expectedLocalFile;
        try
        {
            var response = await client.GetProjectIconAsync(remoteProjectId).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response.Image) || string.IsNullOrWhiteSpace(response.Data))
            {
                return null;
            }
            const int maxBase64Chars = ((RemoteMethods.ProjectIconMaxBytes + 2) / 3) * 4 + 16;
            if (response.Data.Length > maxBase64Chars)
            {
                return null;
            }
            var bytes = Convert.FromBase64String(response.Data);
            if (bytes.Length is <= 0 or > RemoteMethods.ProjectIconMaxBytes)
            {
                return null;
            }
            var actualLocalFile = string.Equals(response.Image, expectedRemoteImage, StringComparison.Ordinal)
                ? expectedLocalFile
                : ProjectIconStore.RemoteFileName(hostId, response.Image);
            return _icons.SaveBytes(actualLocalFile, bytes) ? actualLocalFile : null;
        }
        catch (Exception e) when (e is IOException or RemoteException or FormatException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static IReadOnlyList<ProjectWorkspace>? MapWorkspaces(List<WorkspaceMessage>? workspaces)
    {
        if (workspaces is not { Count: > 0 }) return null;
        return
        [
            .. workspaces.Select(ws => new ProjectWorkspace
            {
                Id = ws.Id,
                Name = ws.Name,
                Branch = ws.Branch,
                Path = ws.Path,
                Task = string.IsNullOrWhiteSpace(ws.TaskKind) && string.IsNullOrWhiteSpace(ws.TaskTitle) && string.IsNullOrWhiteSpace(ws.TaskUrl)
                    ? null
                    : new WorkspaceTaskLink
                    {
                        Kind = ws.TaskKind switch
                        {
                            "issue" => WorkspaceTaskKind.GitHubIssue,
                            "pr" => WorkspaceTaskKind.GitHubPr,
                            "url" => WorkspaceTaskKind.Url,
                            _ => WorkspaceTaskKind.Note,
                        },
                        Key = ws.TaskKey ?? "",
                        Title = ws.TaskTitle ?? "",
                        Url = ws.TaskUrl,
                    },
            }),
        ];
    }

    // The host's list is the truth: what it no longer has goes, what it has and is missing here comes, names follow.
    private async Task SyncAsync(Project project)
    {
        if (project.RemoteHost is not { } hostId || project.RemoteId is not { } remoteId || _runtime.ClientOf(hostId) is not { } client) return;
        IReadOnlyList<ItemMessage> items;
        try { items = await client.ListItemsAsync(remoteId); }
        catch (Exception e) when (e is IOException or RemoteException) { return; }
        await OnUi(() =>
        {
            if (!_projects.Projects.Contains(project)) return;
            _applying = true;
            try
            {
                ApplyProjectItems(project, items);
            }
            finally
            {
                _applying = false;
            }
        });
    }

    private void ApplyProjectItems(Project project, IReadOnlyList<ItemMessage> items)
    {
        var known = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in project.Items.Where(i => IsSession(i) && !known.Contains(i.Id)).ToList())
        {
            _projects.RemoveItem(gone.Id);
            _customTitles.Remove(gone.Id);
        }
        foreach (var message in items)
        {
            if (_projects.FindItem(message.Id) is null)
            {
                var parsedSurface = ParseSurface(message.Surface);
                _projects.AddItem(project, new ProjectItem
                {
                    Id = message.Id,
                    Kind = message.Kind == ItemKinds.Agent ? ProjectItemKind.Agent : ProjectItemKind.Terminal,
                    Title = message.Title,
                    AgentId = message.AgentId,
                    WorkspaceId = message.WorkspaceId,
                    Surface = parsedSurface,
                    Launch = message.Kind == ItemKinds.Agent ? new AgentLaunchOptions { Model = message.Model, Effort = message.Effort, Surface = parsedSurface } : null,
                    ParentItemId = message.ParentItemId,
                    CollabOriginDevice = message.OriginDevice,
                    CollabOriginSession = message.OriginSession,
                }, activate: project.ActiveItemId is null);
                _customTitles[message.Id] = null;
            }
            Apply(message);
        }
    }

    // One item as the host has it now: its name, and what it is doing.
    private void Apply(ItemMessage message)
    {
        if (_projects.FindItem(message.Id) is not { } item) return;
        // Who started it, as the host knows. A parent this computer set (its own agent delegated there) is kept.
        if (message.ParentItemId is { } parent) item.ParentItemId = parent;
        if (message.OriginDevice is { } device)
        {
            item.CollabOriginDevice = device;
            item.CollabOriginSession = message.OriginSession;
        }
        if (ParseSurface(message.Surface) is { } surface) item.Surface = surface;
        if (item.Title != message.Title && string.IsNullOrEmpty(item.CustomTitle)) _projects.SetItemTitle(item.Id, message.Title);
        _activity.ReportRemote(item.Id, message.Activity switch
        {
            ItemActivities.Working => ItemActivity.Working,
            ItemActivities.Waiting => ItemActivity.Waiting,
            ItemActivities.Error => ItemActivity.Error,
            _ => ItemActivity.Idle,
        });
    }

    private static AgentSurface? ParseSurface(string? surface) => surface switch
    {
        ItemSurfaces.Gui => AgentSurface.Gui,
        ItemSurfaces.Terminal => AgentSurface.Terminal,
        _ => null,
    };

    private void OnHostStateChanged(string hostId)
    {
        if (_runtime.ClientOf(hostId) is { } client && _runtime.StateOf(hostId) == RemoteHostState.Connected)
        {
            OnHostConnected(hostId, client);
            return;
        }
        lock (_syncGate)
        {
            if (_hostStates.TryGetValue(hostId, out var state))
            {
                state.LastConnectedClient = null;
                state.Generation++;
            }
        }
    }

    private void OnHostConnected(string hostId, RemoteHostClient client)
    {
        lock (_syncGate)
        {
            if (_disposed) return;
            if (!_hostStates.TryGetValue(hostId, out var state))
            {
                _hostStates[hostId] = state = new HostSyncState();
            }
            // Ignore secondary StateChanged notifications (such as agent catalog load) for the same live connection.
            if (ReferenceEquals(state.LastConnectedClient, client)) return;
            state.LastConnectedClient = client;
        }
        _ = SyncHostAsync(hostId);
    }

    private void OnHostWorkspaceChanged(string hostId) => _ = SyncHostAsync(hostId);

    private void OnHostItemChanged(string hostId, ItemMessage message) => _ = OnUi(() =>
    {
        _applying = true;
        try { Apply(message); }
        finally { _applying = false; }
    });

    // What the person did here to a project or group on a host is done there.
    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind == ProjectChangeKind.Groups && !_applying && e.Project is null && e.Group is { RemoteHost: { } groupHostId } group)
        {
            ForwardGroupMutation(groupHostId, group);
            return;
        }
        if (e.Project is not { RemoteHost: { } hostId } project) return;
        switch (e.Kind)
        {
            case ProjectChangeKind.CurrentProject:
                // Looking at it: its host is wanted from now on, and connected in the background.
                _ = ConnectQuietlyAsync(hostId);
                break;
            case ProjectChangeKind.Items when !_applying && e.Item is { } removed && IsSession(removed) && !project.Items.Contains(removed):
                _customTitles.Remove(removed.Id);
                _ = OnHostAsync(hostId, client => client.RemoveItemAsync(removed.Id));
                break;
            case ProjectChangeKind.ItemTitle when !_applying && e.Item is { } renamed && IsSession(renamed):
                var custom = string.IsNullOrWhiteSpace(renamed.CustomTitle) ? null : renamed.CustomTitle;
                if (_customTitles.TryGetValue(renamed.Id, out var sent) && sent == custom) break;
                _customTitles[renamed.Id] = custom;
                _ = OnHostAsync(hostId, client => client.RenameItemAsync(renamed.Id, custom));
                break;
            case ProjectChangeKind.Groups when !_applying && project.RemoteId is { } remoteProjectId:
                var targetGroup = project.GroupId is null
                    ? null
                    : _projects.Groups.FirstOrDefault(g => g.Id == project.GroupId && string.Equals(g.RemoteHost, hostId, StringComparison.Ordinal));
                if (project.GroupId is null || targetGroup?.RemoteId is not null)
                {
                    var targetRemoteGroupId = targetGroup?.RemoteId;
                    _ = OnHostAsync(hostId, client => client.SupportsProjectGroups
                        ? client.SetProjectGroupAsync(remoteProjectId, targetRemoteGroupId)
                        : Task.CompletedTask);
                }
                break;
        }
    }

    private void ForwardGroupMutation(string hostId, ProjectGroup group)
    {
        var exists = _projects.Groups.Contains(group);
        if (!exists)
        {
            if (group.RemoteId is { } removedRemoteId)
            {
                _ = OnHostAsync(hostId, client => client.SupportsProjectGroups
                    ? client.DeleteProjectGroupAsync(removedRemoteId)
                    : Task.CompletedTask);
            }
            return;
        }
        if (group.RemoteId is { } remoteId)
        {
            var update = new UpdateProjectGroupMessage
            {
                GroupId = remoteId,
                Name = group.Name,
                Color = group.Color,
                ClearColor = group.Color is null,
                MergeWorkspaces = group.MergeWorkspaces,
            };
            _ = OnHostAsync(hostId, client => client.SupportsProjectGroups
                ? client.UpdateProjectGroupAsync(update)
                : Task.CompletedTask);
            return;
        }

        // Newly created remote group on this device: create on host, then bind its RemoteId and resync.
        var memberRemoteIds = _projects.Projects
            .Where(p => string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal)
                && string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(p.RemoteId))
            .Select(p => p.RemoteId!)
            .ToList();
        var create = new CreateProjectGroupMessage
        {
            Name = group.Name,
            Color = group.Color,
            MergeWorkspaces = group.MergeWorkspaces,
            ProjectIds = memberRemoteIds.Count > 0 ? memberRemoteIds : null,
        };
        _ = OnHostAsync(hostId, async client =>
        {
            if (!client.SupportsProjectGroups) return;
            var created = await client.CreateProjectGroupAsync(create).ConfigureAwait(false);
            await OnUi(() =>
            {
                if (_projects.Groups.Contains(group))
                {
                    group.RemoteId = created.Id;
                }
            }).ConfigureAwait(false);
            await SyncHostAsync(hostId).ConfigureAwait(false);
        });
    }

    /// <summary>Connects a host in the background: a failure only shows in the host's state, and is retried.</summary>
    public async Task ConnectQuietlyAsync(string hostId)
    {
        try
        {
            if (_runtime.Hosts.Find(hostId) is not null) await _runtime.ConnectAsync(hostId);
            else await _runtime.ConnectCloudAsync(hostId);
        }
        catch (Exception e) when (e is IOException or Octopus.Remote.Security.HandshakeException or ObjectDisposedException) { /* shown by the host's state; retried in the background */ }
    }

    private async Task OnHostAsync(string hostId, Func<RemoteHostClient, Task> action)
    {
        try { await action(await _runtime.ConnectAsync(hostId)); }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException) { }
    }

    private static bool IsSession(ProjectItem item) => item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent;

    private static Task OnUi(Action action)
    {
        if (!Dispatcher.UIThread.CheckAccess()) return Dispatcher.UIThread.InvokeAsync(action).GetTask();
        action();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts the terminal of an item on a host. While the host is not connected the terminal says so and ends; starting
    /// it again (Enter in the tab) tries again, and the host is being reconnected in the background meanwhile.
    /// </summary>
    private sealed class HostTerminalFactory(RemoteClientRuntime runtime, string hostId, string itemId) : ITerminalConnectionFactory
    {
        private RemoteHostClient? _client;
        private ITerminalConnectionFactory? _inner;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            if (runtime.ClientOf(hostId) is not { } client)
            {
                _ = Reconnect();
                var why = runtime.ErrorOf(hostId) ?? "Not connected to the host.";
                return new Unavailable(runtime.HostName(hostId) + ": " + why);
            }
            // The client's own factory knows that a start after the program ended means "run it again": kept per connection.
            if (!ReferenceEquals(client, _client)) (_client, _inner) = (client, client.OpenTerminal(itemId));
            return _inner!.Start(spec, columns, rows);
        }

        private async Task Reconnect()
        {
            try { await runtime.ConnectAsync(hostId); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    /// <summary>A terminal that only says why there is nothing to show.</summary>
    private sealed class Unavailable(string message) : ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => 0;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return System.Text.Encoding.UTF8.GetBytes("\u001b[31m" + message + "\u001b[0m\r\n");
            await Task.CompletedTask;
            _exit.TrySetResult(new TerminalExit(null, null));
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(new TerminalExit(null, null));
            return ValueTask.CompletedTask;
        }
    }
}
