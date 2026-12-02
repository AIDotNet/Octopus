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
/// The projects of this app that live on another computer running Octopus (design/12-远程操作.md §7.2). The project
/// itself (its place on the rail, color, layout) is kept here; its terminals and agents are that computer's, and the
/// list kept here is brought in line with it whenever the host is connected or says something changed. What the person
/// does here (a new terminal, closing a tab, a new name) is done on the host.
/// </summary>
public sealed class RemoteProjects : IDisposable
{
    private readonly IProjectService _projects;
    private readonly RemoteClientRuntime _runtime;
    private readonly IItemActivityService _activity;
    private readonly IModelProviderService? _providers;
    private readonly IAgentCatalog? _catalog;
    private readonly Octopus.Storage.ISettingsStore? _settings;
    // The names the person gave, as last sent or received: only a change of one is sent to the host.
    private readonly Dictionary<string, string?> _customTitles = new(StringComparer.Ordinal);
    private bool _applying;

    public RemoteProjects(
        IProjectService projects,
        RemoteClientRuntime runtime,
        IItemActivityService activity,
        IModelProviderService? providers = null,
        IAgentCatalog? catalog = null,
        Octopus.Storage.ISettingsStore? settings = null)
    {
        _settings = settings;
        _projects = projects;
        _runtime = runtime;
        _activity = activity;
        _providers = providers;
        _catalog = catalog;
        projects.Changed += OnProjectsChanged;
        runtime.StateChanged += OnHostStateChanged;
        runtime.WorkspaceChanged += OnHostWorkspaceChanged;
        runtime.ItemChanged += OnHostItemChanged;
    }

    /// <summary>Set by <see cref="CloudAutoStartService"/> to identify Octopus Cloud host IDs without circular DI.</summary>
    internal Func<string, bool>? IsCloudHostCheck { get; set; }

    /// <summary>The client runtime managing live connections to paired remote hosts and Octopus Cloud.</summary>
    internal RemoteClientRuntime Runtime => _runtime;

    /// <summary>True when <paramref name="hostId"/> belongs to the user's Octopus Cloud computer.</summary>
    internal bool IsCloudHost(string hostId) => IsCloudHostCheck?.Invoke(hostId) == true;

    /// <summary>The last sync of each project, for tests to wait on.</summary>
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
        await SyncAsync(project);
        return project;
    }

    /// <summary>
    /// Pulls existing projects from a connected remote/cloud host (such as a newly provisioned Cloud machine's
    /// default <c>~/workspace</c> project) when this desktop does not yet list any projects for that host.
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

        IReadOnlyList<ProjectMessage> remoteList;
        try
        {
            remoteList = await client.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            return 0;
        }

        if (remoteList.Count == 0) return 0;

        var added = new List<Project>();
        await OnUi(() =>
        {
            var existingIds = _projects.Projects
                .Where(p => string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(p.RemoteId))
                .Select(p => p.RemoteId!)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var remote in remoteList)
            {
                if (existingIds.Contains(remote.Id)) continue;
                var proj = _projects.AddRemoteProject(hostId, remote.Id, remote.Path, remote.Name);
                added.Add(proj);
            }
        }).ConfigureAwait(false);

        if (added.Count > 0)
        {
            await Task.WhenAll(added.Select(SyncAsync)).ConfigureAwait(false);
        }
        return added.Count;
    }

    /// <summary>Starts a terminal or agent in a project on its host; it becomes the tab in front here.</summary>
    public Task<ProjectItem?> CreateItemAsync(Project project, string? agentId = null, AgentLaunchOptions? launch = null) =>
        CreateItemAsync(project, ExecutionTargets.For(project, (ProjectWorkspace?)null), agentId, launch);

    /// <summary>
    /// The model source an agent of <paramref name="hostId"/> starts with in a workspace of this computer's
    /// <paramref name="project"/> there (D4): a tunnelled provider of this computer when one fits; null for the host's own.
    /// </summary>
    internal string? DeviceBackend(Project project, string hostId, string agentId, RemoteHostClient client)
    {
        if (_catalog is null || _settings is null) return null;
        return DeviceBackendDefaults.Resolve(
            agentId, project, _providers, _catalog, _settings.Current.Agents.ProfileOf(agentId),
            client.SupportsLlmTunnel, cloudOnly: IsCloudHost(hostId));
    }

    /// <summary>
    /// The provider handed to the host for a <c>tunnel:&lt;id&gt;</c> backend (with a grant bound to that host); null
    /// for any other backend. Throws when the host cannot tunnel or the provider may not be tunnelled.
    /// </summary>
    internal LlmTunnelProviderMessage? TunnelProviderFor(string hostId, RemoteHostClient client, string? backendRef, bool isCloudHost)
    {
        if (AgentBackendRefs.TryParseTunnel(backendRef, out var providerId)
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
            return new LlmTunnelProviderMessage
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
        return null;
    }

    /// <summary>
    /// Starts a terminal or agent where <paramref name="target"/> says: a project on a host, or a branch workspace of a
    /// local project that lives on another computer (design/27). It becomes the tab in front here.
    /// </summary>
    public async Task<ProjectItem?> CreateItemAsync(Project project, ExecutionTarget target, string? agentId = null, AgentLaunchOptions? launch = null)
    {
        if (!target.IsRemote || target.HostId is not { } hostId || target.RemoteProjectId is not { } remoteId) return null;
        var client = _runtime.Hosts.Find(hostId) is not null
            ? await _runtime.ConnectAsync(hostId)
            : await _runtime.ConnectCloudAsync(hostId);
        if (target.IsDeviceWorkspace && !client.SupportsWorkspaces)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The device does not support branch workspaces. Update Octopus on that device.");
        }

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

            if (target.IsDeviceWorkspace && launch?.BackendRef is null && !AgentBackendRefs.TryParseTunnel(effectiveRef, out _))
            {
                // A branch workspace of a local project on that computer, with no source chosen: a provider of this
                // one through the tunnel when one fits (D4), else that computer's own configuration.
                effectiveRef = DeviceBackend(project, hostId, agentId, client);
            }
            tunnelProvider = TunnelProviderFor(hostId, client, effectiveRef, isCloudHost);
        }

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = remoteId,
            WorkspaceId = target.RemoteWorkspaceId,
            Kind = agentId is null ? ItemKinds.Terminal : ItemKinds.Agent,
            AgentId = agentId,
            Model = launch?.Model,
            Effort = launch?.Effort,
            Prompt = launch?.Prompt,
            Surface = requestedSurface,
            TunnelProvider = tunnelProvider,
        });
        if (target.IsDeviceWorkspace) await SyncDeviceWorkspacesAsync(hostId, client);
        else await SyncAsync(project);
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

    /// <summary>What a terminal tab of an item on <paramref name="hostId"/> starts with.</summary>
    public ITerminalConnectionFactory TerminalFactory(string hostId, ProjectItem item) =>
        new HostTerminalFactory(_runtime, hostId, item.Id);

    /// <summary>Brings every project of the host in line with it (after it connected, or said something changed).</summary>
    public Task SyncHostAsync(string hostId)
    {
        var mirrors = _projects.Projects.Where(p => p.RemoteHost == hostId).ToList().Select(SyncAsync);
        var device = _runtime.ClientOf(hostId) is { } client ? SyncDeviceWorkspacesAsync(hostId, client) : Task.CompletedTask;
        return LastSync = Task.WhenAll(mirrors.Append(device));
    }

    /// <summary>
    /// The workspaces of local projects that live on <paramref name="hostId"/> (design/27 §5.3), each as the host has
    /// it now: a workspace the host no longer has is marked missing (never dropped silently); its sessions are the
    /// host's sessions of that workspace.
    /// </summary>
    private async Task SyncDeviceWorkspacesAsync(string hostId, RemoteHostClient client)
    {
        var bound = await OnUi(() => _projects.Projects
            .Where(ProjectLocation.IsOnThisComputer)
            .SelectMany(p => p.Workspaces
                .Where(w => w.Device is { } d && d.HostId == hostId && d.RemoteProjectId.Length > 0)
                .Select(w => (Project: p, Workspace: w)))
            .ToList());
        if (bound.Count == 0) return;

        IReadOnlyList<ProjectMessage> hostProjects;
        try { hostProjects = await client.ListProjectsAsync(); }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException) { return; }
        var hostWorkspaces = hostProjects.ToDictionary(
            p => p.Id,
            p => (p.Workspaces ?? []).Select(w => w.Id).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        foreach (var group in bound.GroupBy(b => b.Workspace.Device!.RemoteProjectId))
        {
            IReadOnlyList<ItemMessage> items;
            var projectGone = !hostWorkspaces.TryGetValue(group.Key, out var known);
            try { items = projectGone ? [] : await client.ListItemsAsync(group.Key); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { continue; }
            catch (RemoteException) { items = []; projectGone = true; }
            await OnUi(() =>
            {
                _applying = true;
                try
                {
                    foreach (var (project, workspace) in group)
                    {
                        if (!_projects.Projects.Contains(project) || !project.Workspaces.Contains(workspace)) continue;
                        var device = workspace.Device!;
                        var exists = !projectGone && known!.Contains(device.RemoteWorkspaceId);
                        _projects.SetWorkspaceDeviceMissing(project, workspace.Id, !exists);
                        var theirs = items.Where(i => i.WorkspaceId == device.RemoteWorkspaceId).ToList();
                        var ids = theirs.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                        foreach (var gone in project.Items.Where(i => i.WorkspaceId == workspace.Id && IsSession(i) && !ids.Contains(i.Id)).ToList())
                        {
                            _projects.RemoveItem(gone.Id);
                            _customTitles.Remove(gone.Id);
                        }
                        foreach (var message in theirs)
                        {
                            if (_projects.FindItem(message.Id) is null)
                            {
                                _projects.AddItem(project, NewMirror(message, workspace.Id, workspace.Path), activate: false);
                                _customTitles[message.Id] = null;
                            }
                            Apply(message);
                        }
                    }
                }
                finally
                {
                    _applying = false;
                }
            });
        }
    }

    /// <summary>True when a local project's device workspace already shows the host's sessions of that workspace.</summary>
    private bool IsClaimed(string hostId, string? remoteWorkspaceId) =>
        remoteWorkspaceId is { Length: > 0 }
        && _projects.Projects.Any(p => ProjectLocation.IsOnThisComputer(p) && ExecutionTargets.FindDeviceWorkspace(p, hostId, remoteWorkspaceId) is not null);

    private static ProjectItem NewMirror(ItemMessage message, string? workspaceId, string? workingDirectory)
    {
        var surface = ParseSurface(message.Surface);
        return new ProjectItem
        {
            Id = message.Id,
            Kind = message.Kind == ItemKinds.Agent ? ProjectItemKind.Agent : ProjectItemKind.Terminal,
            Title = message.Title,
            AgentId = message.AgentId,
            Surface = surface,
            Launch = message.Kind == ItemKinds.Agent ? new AgentLaunchOptions { Model = message.Model, Effort = message.Effort, Surface = surface } : null,
            ParentItemId = message.ParentItemId,
            CollabOriginDevice = message.OriginDevice,
            CollabOriginSession = message.OriginSession,
            WorkspaceId = workspaceId,
            WorkingDirectory = workingDirectory,
        };
    }

    public void Dispose()
    {
        _projects.Changed -= OnProjectsChanged;
        _runtime.StateChanged -= OnHostStateChanged;
        _runtime.WorkspaceChanged -= OnHostWorkspaceChanged;
        _runtime.ItemChanged -= OnHostItemChanged;
    }

    // The host's list is the truth: what it no longer has goes, what it has and is missing here comes, names follow.
    private async Task SyncAsync(Project project)
    {
        if (project.RemoteHost is not { } hostId || project.RemoteId is not { } remoteId || _runtime.ClientOf(hostId) is not { } client) return;
        IReadOnlyList<ItemMessage> items;
        try { items = await client.ListItemsAsync(remoteId); }
        catch (Exception e) when (e is IOException or RemoteException) { return; }
        // A session of a workspace that a local project shows as its own is shown there only (one row per id).
        items = await OnUi(() => items.Where(i => !IsClaimed(hostId, i.WorkspaceId)).ToList());
        await OnUi(() =>
        {
            if (!_projects.Projects.Contains(project)) return;
            _applying = true;
            try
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
                        _projects.AddItem(project, NewMirror(message, null, null), activate: project.ActiveItemId is null);
                        _customTitles[message.Id] = null;
                    }
                    Apply(message);
                }
            }
            finally
            {
                _applying = false;
            }
        });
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
        if (_runtime.StateOf(hostId) == RemoteHostState.Connected) _ = SyncHostAsync(hostId);
    }

    private void OnHostWorkspaceChanged(string hostId) => _ = SyncHostAsync(hostId);

    private void OnHostItemChanged(string hostId, ItemMessage message) => _ = OnUi(() =>
    {
        _applying = true;
        try { Apply(message); }
        finally { _applying = false; }
    });

    // What the person did here to a project on a host is done there.
    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Project is not { } project) return;
        if (project.RemoteHost is not { } hostId)
        {
            // A local project: only sessions of its workspaces on other computers are done there.
            if (e.Item is not { WorkspaceId: { Length: > 0 } wsId } || ExecutionTargets.FindWorkspace(project, wsId)?.Device is not { } device) return;
            hostId = device.HostId;
            if (e.Kind == ProjectChangeKind.CurrentProject) return;
        }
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
        }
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

    private static Task<T> OnUi<T>(Func<T> func) =>
        Dispatcher.UIThread.CheckAccess() ? Task.FromResult(func()) : Dispatcher.UIThread.InvokeAsync(func).GetTask();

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
