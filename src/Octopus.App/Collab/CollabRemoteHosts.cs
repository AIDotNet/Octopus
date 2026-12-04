using System.Runtime.CompilerServices;
using Octopus.App.Remote;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Collab;

/// <summary>
/// The paired Octopus hosts the collaboration bus can reach. Cross-host delegation only uses messages hosts already
/// answer for phones (<c>item/create</c> and <c>acp/*</c>), so it needs nothing new from the host.
/// </summary>
public interface ICollabRemoteHosts
{
    /// <summary>The connection to <paramref name="hostId"/>, made when there is none. Throws when it cannot be reached.</summary>
    Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct);

    string HostName(string hostId);

    /// <summary>This computer's immutable device id, when loaded (design/29: passed in OriginDeviceId to prevent self-origin badges).</summary>
    string? LocalDeviceId => null;

    /// <summary>Asks the sidebar to bring that host's projects in line (a delegate was started there).</summary>
    void RequestSync(string hostId);

    /// <summary>Raised when a paired host or Octopus Cloud finishes connecting, so restored remote delegations can re-attach.</summary>
    event Action<string>? HostConnected
    {
        add { }
        remove { }
    }

    /// <summary>Paired desktop computers, with whether they are connected and the agents they offered when last connected.</summary>
    IReadOnlyList<Tools.CollabDeviceInfo> ListDevices() => [];

    /// <summary>
    /// Makes a branch workspace of the local <paramref name="project"/> on <paramref name="hostId"/> for a delegate:
    /// branch <paramref name="branch"/> from the HEAD of <paramref name="baseDirectory"/> here (commits the device lacks
    /// are sent), and the model source the agent should start with there (design/27 §7.4, D4).
    /// </summary>
    Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
        Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct) =>
        throw new NotSupportedException("Branch workspaces on other computers are not available.");

    Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
        Project project,
        string hostId,
        string agentId,
        string branch,
        string baseDirectory,
        string? originSession,
        string? originSessionId,
        CancellationToken ct) =>
        PrepareDeviceWorkspaceAsync(project, hostId, agentId, branch, baseDirectory, ct);

    Task<Octopus.App.Services.Workspaces.DeviceWorkspaceStatus> GetDeviceWorkspaceStatusAsync(
        Project project, ProjectWorkspace workspace, CancellationToken ct) =>
        throw new NotSupportedException("Branch workspaces on other computers are not available.");

    Task<Octopus.App.Services.Workspaces.DeviceFetchResult> FetchDeviceWorkspaceAsync(
        Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken ct) =>
        throw new NotSupportedException("Branch workspaces on other computers are not available.");

    Task<Octopus.App.Services.Workspaces.DeviceWorkspaceRemoval> RemoveDeviceWorkspaceAsync(
        Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken ct) =>
        throw new NotSupportedException("Branch workspaces on other computers are not available.");

    Task ForgetDeviceWorkspaceAsync(Project project, ProjectWorkspace workspace) =>
        throw new NotSupportedException("Branch workspaces on other computers are not available.");
}

/// <summary>A branch workspace made on another computer for a delegate, recorded in the local project.</summary>
public sealed record CollabDeviceWorkspace(
    ProjectWorkspace Workspace,
    string BaseCommit,
    LlmTunnelProviderMessage? TunnelProvider,
    string? BackendRef);

/// <summary>One paired host, as far as the collaboration bus uses it.</summary>
public interface ICollabRemoteHost
{
    /// <summary>The host shows its GUI conversations (<c>acp.gui</c>); without it a delegate cannot be followed.</summary>
    bool SupportsAcpGui { get; }

    /// <summary>True when the host verifies collaboration identity before cancelling an active turn (<c>acp.collabCancel</c>).</summary>
    bool SupportsScopedCancel => false;

    /// <summary>
    /// True when the host attributes GUI turns to collaboration deliveries (<c>collab.remote</c>): the mirror can trust
    /// the structured correlation instead of parsing the envelope. Older hosts leave it false and keep the text fallback.
    /// </summary>
    bool SupportsCollabRemote => false;

    /// <summary>
    /// True when the host sends typed stop kinds on assistant turns (<c>collab.stopReasons</c>). Older hosts leave it
    /// false and the mirror falls back to the raw stop reason, inventing no exit reason it cannot prove.
    /// </summary>
    bool SupportsCollabStopReasons => false;

    /// <summary>Completes when the connection ends.</summary>
    Task Completion { get; }

    event Action<AcpUpdateMessage>? AcpUpdated;

    Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct);
    Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct);
    Task DetachConversationAsync(string itemId, CancellationToken ct);
    Task SendPromptAsync(string itemId, string text, CancellationToken ct);
    Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) =>
        SendPromptAsync(itemId, text, ct);
    Task CancelTurnAsync(string itemId, CancellationToken ct);
    Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
        CancelTurnAsync(itemId, ct);
    Task RespondAsync(AcpRespondMessage answer, CancellationToken ct);
}

/// <summary>The real hosts: the desktop's device-side connections (<see cref="RemoteClientRuntime"/>).</summary>
public sealed class RuntimeCollabRemoteHosts : ICollabRemoteHosts, IDisposable
{
    private readonly RemoteClientRuntime _runtime;
    private readonly RemoteProjects? _projects;
    private readonly Octopus.App.Services.Workspaces.IDeviceWorkspaceOperations? _devices;
    // One adapter per live client, so every remote session of a host shares one AcpUpdated subscription.
    private readonly ConditionalWeakTable<RemoteHostClient, ClientAdapter> _adapters = new();

    public RuntimeCollabRemoteHosts(
        RemoteClientRuntime runtime,
        RemoteProjects? projects,
        Octopus.App.Services.Workspaces.IDeviceWorkspaceOperations? devices = null)
    {
        _runtime = runtime;
        _projects = projects;
        _devices = devices;
        _runtime.StateChanged += OnRuntimeStateChanged;
    }

    public event Action<string>? HostConnected;

    private void OnRuntimeStateChanged(string hostId)
    {
        if (_runtime.StateOf(hostId) == RemoteHostState.Connected)
        {
            HostConnected?.Invoke(hostId);
        }
    }

    public string? LocalDeviceId => _runtime.LocalDeviceId;

    public IReadOnlyList<Tools.CollabDeviceInfo> ListDevices() =>
    [
        .. _runtime.Hosts.Peers
            .Where(p => Octopus.Remote.Security.DeviceKindExtensions.IsHost(p.Kind))
            .Select(p => new Tools.CollabDeviceInfo(
                p.Id,
                p.Name,
                _runtime.StateOf(p.Id) == RemoteHostState.Connected,
                [.. _runtime.AgentsOf(p.Id).Select(a => new Tools.CollabDeviceAgentInfo(a.Id, a.Name, a.IsDefault))])),
    ];

    public Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
        Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct) =>
        PrepareDeviceWorkspaceAsync(project, hostId, agentId, branch, baseDirectory, originSession: null, originSessionId: null, ct);

    public async Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
        Project project,
        string hostId,
        string agentId,
        string branch,
        string baseDirectory,
        string? originSession,
        string? originSessionId,
        CancellationToken ct)
    {
        if (_devices is null || _projects is null) throw new NotSupportedException("Branch workspaces on other computers are not available.");
        var made = await _devices.CreateDelegatedAsync(project, hostId, branch, baseDirectory, originSession, originSessionId, ct).ConfigureAwait(false);
        if (made is not { Succeeded: true, Workspace: { } workspace }) throw new InvalidOperationException(made.Error ?? "The branch workspace could not be made.");
        var client = await ConnectClientAsync(hostId, ct).ConfigureAwait(false);
        var backend = _projects.DeviceBackend(project, hostId, agentId, client);
        var tunnel = _projects.TunnelProviderFor(hostId, client, backend);
        return new CollabDeviceWorkspace(workspace, workspace.InitialHead ?? "", tunnel, tunnel is null ? null : backend);
    }

    public Task<Octopus.App.Services.Workspaces.DeviceWorkspaceStatus> GetDeviceWorkspaceStatusAsync(
        Project project, ProjectWorkspace workspace, CancellationToken ct)
    {
        if (_devices is null) throw new NotSupportedException("Branch workspaces on other computers are not available.");
        return _devices.GetStatusAsync(project, workspace, ct);
    }

    public Task<Octopus.App.Services.Workspaces.DeviceFetchResult> FetchDeviceWorkspaceAsync(
        Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken ct)
    {
        if (_devices is null) throw new NotSupportedException("Branch workspaces on other computers are not available.");
        return _devices.FetchBackAsync(project, workspace, commitDirty, cancellationToken: ct);
    }

    public Task<Octopus.App.Services.Workspaces.DeviceWorkspaceRemoval> RemoveDeviceWorkspaceAsync(
        Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken ct)
    {
        if (_devices is null) throw new NotSupportedException("Branch workspaces on other computers are not available.");
        return _devices.RemoveAsync(project, workspace, force, deleteBranch, forceDeleteBranch, ct);
    }

    public Task ForgetDeviceWorkspaceAsync(Project project, ProjectWorkspace workspace)
    {
        if (_devices is null) throw new NotSupportedException("Branch workspaces on other computers are not available.");
        return _devices.ForgetAsync(project, workspace);
    }

    public async Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct)
    {
        var client = await ConnectClientAsync(hostId, ct).ConfigureAwait(false);
        return _adapters.GetValue(client, c => new ClientAdapter(c));
    }

    private Task<RemoteHostClient> ConnectClientAsync(string hostId, CancellationToken ct)
    {
        var task = _runtime.Hosts.Find(hostId) is not null
            ? _runtime.ConnectAsync(hostId)
            : _runtime.ConnectCloudAsync(hostId);
        return task.WaitAsync(ct);
    }

    public string HostName(string hostId) => _runtime.HostName(hostId);

    public void RequestSync(string hostId)
    {
        if (_projects is null) return;
        _ = Task.Run(async () =>
        {
            try { await _projects.SyncHostAsync(hostId).ConfigureAwait(false); }
            catch { /* the sidebar catches up on the host's next change */ }
        });
    }

    public void Dispose()
    {
        _runtime.StateChanged -= OnRuntimeStateChanged;
    }

    private sealed class ClientAdapter : ICollabRemoteHost
    {
        private readonly RemoteHostClient _client;

        public ClientAdapter(RemoteHostClient client)
        {
            _client = client;
            _client.AcpUpdated += update => AcpUpdated?.Invoke(update);
        }

        public bool SupportsAcpGui => _client.SupportsAcpGui;
        public bool SupportsScopedCancel => _client.SupportsAcpCollabCancel;
        public bool SupportsCollabRemote => _client.SupportsCollabRemote;
        public bool SupportsCollabStopReasons => _client.SupportsCollabStopReasons;
        public Task Completion => _client.Completion;
        public event Action<AcpUpdateMessage>? AcpUpdated;

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) => _client.CreateItemAsync(request, ct);
        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) => _client.AttachConversationAsync(itemId, ct);
        public Task DetachConversationAsync(string itemId, CancellationToken ct) => _client.DetachConversationAsync(itemId, ct);
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => _client.SendPromptAsync(itemId, text, null, ct);
        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) =>
            _client.SendPromptAsync(itemId, text, attachments: null, mentions: null, immediate: false, collabDeliveryId, ct);
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => _client.CancelTurnAsync(itemId, ct);
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            _client.CancelTurnAsync(itemId, collabThreadId, collabTaskId, collabDeliveryId, ct);
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => _client.RespondAsync(answer, ct);
    }
}
