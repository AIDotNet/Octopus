using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class BotDelegationRpcTests
{
    private static async Task<(RemoteHostService Service, RemoteHostClient Client, FakeDelegationWorkspace Workspace)> ConnectAsync(
        bool supportsDelegation,
        CancellationToken cancellationToken)
    {
        var hostIdentity = DeviceIdentity.Create();
        var clientIdentity = DeviceIdentity.Create();
        var peerStore = new PairedPeerStore(null);
        peerStore.Add(clientIdentity.PublicKey, new DeviceDescription("Desktop", DeviceKind.Desktop));

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.0-test",
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityBots,
                RemoteMethods.CapabilityBotDelegation,
            ],
        };

        var workspace = new FakeDelegationWorkspace(supportsDelegation);
        var service = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Octopus Cloud", DeviceKind.Cloud),
            peerStore,
            workspace,
            hello);

        var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
        _ = service.ServeAsync(hostEnd);

        var client = await RemoteHostClient.ConnectAsync(
            clientEnd,
            clientIdentity,
            new DeviceDescription("Desktop", DeviceKind.Desktop),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            hello,
            cancellationToken: cancellationToken);
        return (service, client, workspace);
    }

    [Fact]
    public async Task Delegation_rpcs_round_trip_read_discover_grant_update_revoke_and_cancel()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, workspace) = await ConnectAsync(supportsDelegation: true, ct);
        await using (service)
        await using (client)
        {
            Assert.True(client.SupportsBotDelegation);

            var discovered = await client.DiscoverBotDelegationTargetsAsync("cloud-bot", ct);
            var target = Assert.Single(discovered);
            Assert.Equal("desk-1", target.HostId);
            Assert.Equal("local-bot-a", target.BotId);

            var created = await client.GrantBotDelegationAsync(
                new GrantBotDelegationMessage
                {
                    SourceBotId = "cloud-bot",
                    TargetHostId = "desk-1",
                    TargetBotId = "local-bot-a",
                    AllowedScope = "read_only",
                    Note = "Initial grant",
                },
                ct);
            Assert.Equal("cloud-bot", created.SourceBotId);
            Assert.Equal("desk-1", created.TargetHostId);
            Assert.Equal("local-bot-a", created.TargetBotId);
            Assert.Equal("read_only", created.AllowedScope);

            var updated = await client.UpdateBotDelegationGrantAsync(
                new UpdateBotDelegationGrantMessage
                {
                    GrantId = created.Id,
                    AllowedScope = "workspace",
                    Note = "Elevated scope",
                    UpdateNote = true,
                },
                ct);
            Assert.Equal(created.Id, updated.Id);
            Assert.Equal("workspace", updated.AllowedScope);
            Assert.Equal("Elevated scope", updated.Note);

            var state = await client.GetBotDelegationStateAsync("cloud-bot", cancellationToken: ct);
            Assert.Equal("cloud-host-1", state.HostDeviceId);
            Assert.Equal("Octopus Cloud", state.HostName);
            var active = Assert.Single(state.Grants);
            Assert.Equal("workspace", active.AllowedScope);

            await client.RevokeBotDelegationGrantAsync(created.Id, "Owner revoked", ct);
            var afterRevoke = await client.GetBotDelegationStateAsync("cloud-bot", cancellationToken: ct);
            Assert.Empty(afterRevoke.Grants);

            var canceled = await client.CancelBotDelegationTaskAsync("del-123", ct);
            Assert.True(canceled);
            Assert.Contains("del-123", workspace.CanceledTasks);
        }
    }

    [Fact]
    public async Task Host_without_delegation_support_strips_capability_and_client_fails_closed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, _) = await ConnectAsync(supportsDelegation: false, ct);
        await using (service)
        await using (client)
        {
            Assert.False(client.SupportsBotDelegation);

            var ex = await Assert.ThrowsAsync<RemoteException>(() => client.GetBotDelegationStateAsync("cloud-bot", cancellationToken: ct));
            Assert.Equal(RemoteProtocol.MethodNotFound, ex.Code);
        }
    }

    [Fact]
    public void Team_rpc_policy_allows_viewer_read_and_requires_maintainer_for_delegation_mutations()
    {
        var viewer = new TeamConnectionPrincipal(
            "team-1",
            "acct-v",
            "Viewer",
            "viewer",
            1,
            new HashSet<string>(StringComparer.Ordinal),
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5));
        var maintainer = new TeamConnectionPrincipal(
            "team-1",
            "acct-m",
            "Maintainer",
            "maintainer",
            1,
            new HashSet<string>(["config.edit"], StringComparer.Ordinal),
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.True(HostRpcAccessPolicy.CheckRpc(viewer, RemoteMethods.BotDelegationState).Allowed);
        Assert.True(HostRpcAccessPolicy.CheckRpc(viewer, RemoteMethods.BotDelegationDiscover).Allowed);
        Assert.False(HostRpcAccessPolicy.CheckRpc(viewer, RemoteMethods.BotDelegationGrant).Allowed);
        Assert.False(HostRpcAccessPolicy.CheckRpc(viewer, RemoteMethods.BotDelegationUpdate).Allowed);
        Assert.False(HostRpcAccessPolicy.CheckRpc(viewer, RemoteMethods.BotDelegationRevoke).Allowed);
        Assert.False(HostRpcAccessPolicy.CheckRpc(viewer, RemoteMethods.BotDelegationTaskCancel).Allowed);

        Assert.True(HostRpcAccessPolicy.CheckRpc(maintainer, RemoteMethods.BotDelegationGrant).Allowed);
        Assert.True(HostRpcAccessPolicy.CheckRpc(maintainer, RemoteMethods.BotDelegationUpdate).Allowed);
        Assert.True(HostRpcAccessPolicy.CheckRpc(maintainer, RemoteMethods.BotDelegationRevoke).Allowed);
        Assert.True(HostRpcAccessPolicy.CheckRpc(maintainer, RemoteMethods.BotDelegationTaskCancel).Allowed);
    }

    private sealed class FakeDelegationWorkspace(bool supportsDelegation) : IHostWorkspace
    {
        private readonly List<BotDelegationGrantMessage> _grants = [];
        public List<string> CanceledTasks { get; } = [];

        public bool SupportsBotDelegation => supportsDelegation;

        public HostInfoMessage Info => new() { Name = "Octopus Cloud", Os = "linux", AppVersion = "1.0.0-test", Home = "/home/octopus" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        public Task<BotDelegationStateMessage> GetBotDelegationStateAsync(
            BotDelegationStateRequestMessage request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BotDelegationStateMessage
            {
                HostDeviceId = "cloud-host-1",
                HostName = "Octopus Cloud",
                Grants = [.. _grants.Where(g => g.RevokedAt is null && g.SourceBotId == request.BotId)],
            });

        public Task<BotDelegationDiscoveryListMessage> DiscoverBotDelegationTargetsAsync(
            BotRefMessage request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BotDelegationDiscoveryListMessage
            {
                Items =
                [
                    new BotDelegationDiscoveryItemMessage
                    {
                        HostId = "desk-1",
                        HostName = "Owner Desktop",
                        IsCloud = false,
                        BotId = "local-bot-a",
                        BotName = "Local Coder",
                        AgentId = "claude",
                        Status = _grants.Any(g => g.RevokedAt is null && g.SourceBotId == request.BotId && g.TargetBotId == "local-bot-a")
                            ? "authorized"
                            : "unauthorized",
                    },
                ],
            });

        public Task<BotDelegationGrantMessage> GrantBotDelegationAsync(
            GrantBotDelegationMessage request,
            CancellationToken cancellationToken = default)
        {
            var grant = new BotDelegationGrantMessage
            {
                Id = "grant-" + Guid.NewGuid().ToString("N")[..8],
                SourceHostId = "local",
                SourceBotId = request.SourceBotId,
                TargetHostId = request.TargetHostId,
                TargetBotId = request.TargetBotId,
                AllowedScope = request.AllowedScope,
                Note = request.Note,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _grants.Add(grant);
            return Task.FromResult(grant);
        }

        public Task<BotDelegationGrantMessage> UpdateBotDelegationGrantAsync(
            UpdateBotDelegationGrantMessage request,
            CancellationToken cancellationToken = default)
        {
            var grant = _grants.FirstOrDefault(g => g.Id == request.GrantId && g.RevokedAt is null)
                ?? throw new RemoteException(RemoteMethods.NotFound, "Not found.");
            grant.AllowedScope = request.AllowedScope;
            if (request.UpdateNote)
            {
                grant.Note = request.Note;
            }

            return Task.FromResult(grant);
        }

        public Task RevokeBotDelegationGrantAsync(
            RevokeBotDelegationGrantMessage request,
            CancellationToken cancellationToken = default)
        {
            var grant = _grants.FirstOrDefault(g => g.Id == request.GrantId && g.RevokedAt is null)
                ?? throw new RemoteException(RemoteMethods.NotFound, "Not found.");
            grant.RevokedAt = DateTimeOffset.UtcNow;
            return Task.CompletedTask;
        }

        public Task<CancelBotDelegationTaskResultMessage> CancelBotDelegationTaskAsync(
            CancelBotDelegationTaskMessage request,
            CancellationToken cancellationToken = default)
        {
            CanceledTasks.Add(request.TaskId);
            return Task.FromResult(new CancelBotDelegationTaskResultMessage { Canceled = true });
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path) => throw new NotSupportedException();
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();
    }
}
