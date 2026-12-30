using System.Net;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class LlmGatewayTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Gateway_runs_both_directions_on_one_connection_and_rechecks_sharing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = DeviceIdentity.Create();
        using var b = DeviceIdentity.Create();
        using var upstream = new HttpClient(new FakeUpstream());
        var leaseEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var publisher = new RemoteLlmProxyHandler(new Resolver(a.Id, leaseEnded), upstream)
        {
            GatewayCatalog = id => id == a.Id ? [Offer()] : [],
            GatewayPreference = () => "auto",
        };
        var workspace = new Workspace { LlmGateway = publisher };
        await using var service = CreateHost(b, a, workspace);
        await using var client = await ConnectAsync(a, b, service, gateway: true, ct);
        using var dispatcher = new RemoteLlmProxyHandler(new Resolver(b.Id, null), upstream)
        {
            GatewayCatalog = id => id == b.Id ? [Offer()] : [],
            GatewayPreference = () => "local",
        };
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.GatewaysChanged += () => announced.TrySetResult();
        dispatcher.Attach(b.Id, client);
        await announced.Task.WaitAsync(Limit, ct);
        Assert.Equal(a.Id, Assert.Single(publisher.InboundGateways).Id);
        var inboundCatalog = await publisher.ReadInboundGatewayCatalogAsync(a.Id, ct);
        Assert.Null(inboundCatalog.Preference);
        Assert.Equal("codex", Assert.Single(inboundCatalog.Gateways).GatewayAgentId);
        var inbound = await publisher.OpenInboundGatewayAsync(a.Id, "codex", ct);
        Assert.True(client.SupportsLlmGateway);
        var catalog = await client.ReadGatewayCatalogAsync(ct);
        Assert.Equal("auto", catalog.Preference);
        var offered = Assert.Single(catalog.Gateways);
        Assert.Equal("codex", offered.GatewayAgentId);
        Assert.Empty(offered.GrantToken);
        Assert.Equal(b.Id, offered.GatewayDeviceId);
        Assert.Null(offered.LoopbackBaseUrl);

        var forward = await client.OpenLlmGatewayAsync("codex", ct);
        var networkGrant = Assert.Single(publisher.GrantsForHost(a.Id));
        Assert.NotEqual(networkGrant, forward.GrantToken);
        Assert.DoesNotContain(networkGrant, forward.LoopbackBaseUrl ?? "", StringComparison.Ordinal);
        var reopened = await client.OpenLlmGatewayAsync("codex", ct);
        Assert.Equal(forward.LoopbackBaseUrl, reopened.LoopbackBaseUrl);
        var request = new CreateItemMessage
        {
            Kind = ItemKinds.Agent,
            AgentId = "codex",
            OriginDeviceId = "untrusted",
            GatewayDeviceId = "untrusted",
        };
        await client.CreateItemAsync(request, ct);
        Assert.Null(request.TunnelProvider);
        Assert.Equal(a.Id, workspace.LastCreate?.GatewayDeviceId);
        var reverse = Assert.IsType<LlmTunnelProviderMessage>(workspace.LastCreate?.TunnelProvider);
        Assert.Equal(a.Id, reverse.GatewayDeviceId);
        Assert.Equal("codex", reverse.GatewayAgentId);
        Assert.Equal(inbound.LoopbackBaseUrl, reverse.LoopbackBaseUrl);

        using var local = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Limit };
        var replies = await Task.WhenAll(SendAsync(forward), SendAsync(reverse));
        Assert.All(replies, reply => Assert.Equal((HttpStatusCode.OK, "data: done\n\n"), reply));
        await leaseEnded.Task.WaitAsync(Limit, ct);

        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.GatewaysChanged += () => invalidated.TrySetResult();
        publisher.GatewayCatalog = _ => [];
        publisher.NotifyGatewayChanged();
        await invalidated.Task.WaitAsync(Limit, ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(forward)).Status);
        var refused = await Assert.ThrowsAsync<RemoteException>(() => client.OpenLlmGatewayAsync("codex", ct));
        Assert.Equal(RemoteMethods.NotAllowed, refused.Code);
        request.BackendRef = "account:mine";
        await client.CreateItemAsync(request, ct);
        Assert.Null(workspace.LastCreate?.TunnelProvider);

        async Task<(HttpStatusCode Status, string Body)> SendAsync(LlmTunnelProviderMessage gateway)
        {
            using var body = new StringContent(new string('x', 48000));
            using var result = await local.PostAsync(gateway.LoopbackBaseUrl + "/v1/responses", body, ct);
            return (result.StatusCode, await result.Content.ReadAsStringAsync(ct));
        }
    }

    [Fact]
    public async Task Gateway_rebinds_the_same_loopback_on_reconnect_and_keeps_its_grant_out_of_the_store()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = DeviceIdentity.Create();
        using var b = DeviceIdentity.Create();
        using var upstream = new HttpClient(new FakeUpstream());
        var workspace = new Workspace();
        await using var service = CreateHost(b, a, workspace);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "grants");
            var resolver = new Resolver(b.Id, null);
            using var dispatcher = new RemoteLlmProxyHandler(resolver, upstream, path) { GatewayCatalog = _ => [Offer()] };
            string? address;
            await using (var client = await ConnectAsync(a, b, service, gateway: true, ct))
            {
                dispatcher.Attach(b.Id, client);
                await client.CreateItemAsync(new CreateItemMessage { Kind = ItemKinds.Agent, AgentId = "codex" }, ct);
                address = workspace.LastCreate?.TunnelProvider?.LoopbackBaseUrl;
                Assert.NotNull(address);
                Assert.False(File.Exists(path));
                Assert.Throws<ArgumentException>(() => dispatcher.IssueGrant(b.Id, $"gateway:{b.Id}:codex"));
                var ordinary = dispatcher.GetOrIssueGrant(b.Id, "ordinary");
                Assert.Equal(2, dispatcher.GrantsForHost(b.Id).Count);
                using var restored = new RemoteLlmProxyHandler(resolver, upstream, path);
                Assert.Equal(ordinary, Assert.Single(restored.GrantsForHost(b.Id)));
            }

            await using var reconnected = await ConnectAsync(a, b, service, gateway: true, ct);
            dispatcher.Attach(b.Id, reconnected);
            using var local = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Limit };
            using var body = new StringContent(new string('x', 48000));
            using var result = await local.PostAsync(address + "/v1/responses", body, ct);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Bot_dispatch_discovers_the_agent_only_when_sharing_is_enabled_and_respects_pinned_backends()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = DeviceIdentity.Create();
        using var b = DeviceIdentity.Create();
        var workspace = new Workspace();
        await using var service = CreateHost(b, a, workspace);
        await using var client = await ConnectAsync(a, b, service, gateway: true, ct);
        using var dispatcher = new RemoteLlmProxyHandler(new Resolver(b.Id, null));
        dispatcher.Attach(b.Id, client);
        var request = new CreateBotChatMessage { BotId = "default" };
        await client.CreateBotChatAsync(request, ct);
        Assert.Equal(0, workspace.BotReads);
        Assert.Null(workspace.LastBotCreate?.TunnelProvider);

        dispatcher.GatewayCatalog = id => id == b.Id ? [Offer()] : [];
        await client.CreateBotChatAsync(request, ct);
        Assert.Equal(a.Id, workspace.LastBotCreate?.GatewayDeviceId);
        Assert.Equal("codex", workspace.LastBotCreate?.TunnelProvider?.GatewayAgentId);
        Assert.Null(request.TunnelProvider);
        await client.CreateBotChatAsync(new CreateBotChatMessage { BotId = "pinned" }, ct);
        Assert.Equal(1, workspace.BotReads);
        Assert.Null(workspace.LastBotCreate?.TunnelProvider);
    }

    [Fact]
    public async Task Gateway_default_may_only_designate_the_authenticated_dispatcher_or_auto()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = DeviceIdentity.Create();
        using var b = DeviceIdentity.Create();
        await using var service = CreateHost(b, a, new Workspace());
        await using var client = await ConnectAsync(a, b, service, gateway: true, ct);
        var refused = await Assert.ThrowsAsync<RemoteException>(() => SetAsync("someone-else"));
        Assert.Equal(RemoteMethods.NotAllowed, refused.Code);
        Assert.Equal(a.Id, (await SetAsync(a.Id)).GatewayPreference);
        Assert.Equal("auto", (await SetAsync("auto")).GatewayPreference);

        Task<HostSettingsSnapshotMessage> SetAsync(string preference) =>
            client.UpdateHostSettingsAsync(new UpdateHostSettingsMessage { GatewayPreference = preference }, ct);
    }

    [Fact]
    public async Task Legacy_tunnel_capability_does_not_advertise_agent_gateways()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = DeviceIdentity.Create();
        using var b = DeviceIdentity.Create();
        var workspace = new Workspace();
        await using var service = CreateHost(b, a, workspace);
        await using var client = await ConnectAsync(a, b, service, gateway: false, ct);
        Assert.True(client.SupportsLlmTunnel);
        Assert.False(client.SupportsLlmGateway);
        Assert.Empty(await client.ListLlmGatewaysAsync(ct));
        await client.CreateItemAsync(new CreateItemMessage { Kind = ItemKinds.Agent, AgentId = "codex" }, ct);
        Assert.Null(workspace.LastCreate?.GatewayDeviceId);
        await Assert.ThrowsAsync<RemoteException>(() =>
            client.UpdateHostSettingsAsync(new UpdateHostSettingsMessage { GatewayPreference = a.Id }, ct));
    }

    private static LlmTunnelProviderMessage Offer() => new()
    {
        GatewayAgentId = "codex",
        Protocol = "openaiResponses",
        DisplayName = "Gateway",
        Models = [new LlmTunnelModelMessage { Id = "test" }],
    };

    private static HelloMessage Hello(bool gateway)
    {
        var hello = new HelloMessage
        {
            AppVersion = "test",
            Protocol = RemoteProtocol.Version,
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityHostSettings, RemoteMethods.CapabilityLlmTunnel,
                RemoteMethods.CapabilityBots,
            ],
        };
        if (gateway) hello.Capabilities.Add(RemoteMethods.CapabilityLlmGateway);
        return hello;
    }

    private static RemoteHostService CreateHost(DeviceIdentity host, DeviceIdentity peer, Workspace workspace)
    {
        var peers = new PairedPeerStore(null);
        peers.Add(peer.PublicKey, new DeviceDescription("Controller", DeviceKind.Desktop));
        return new RemoteHostService(host, () => new DeviceDescription("Host", DeviceKind.Desktop), peers, workspace, Hello(true));
    }

    private static Task<RemoteHostClient> ConnectAsync(
        DeviceIdentity peer, DeviceIdentity host, RemoteHostService service, bool gateway, CancellationToken cancellationToken)
    {
        var (local, remote) = InMemoryTransport.CreatePair();
        _ = service.ServeAsync(remote);
        return RemoteHostClient.ConnectAsync(local, peer, new DeviceDescription("Controller", DeviceKind.Desktop),
            PeerExpectation.Paired(host.PublicKey), Hello(gateway), cancellationToken: cancellationToken).WaitAsync(Limit, cancellationToken);
    }

    private sealed class Resolver(string deviceId, TaskCompletionSource? leaseEnded) : ILlmTunnelProviderResolver
    {
        public Task<ResolvedTunnelUpstream?> ResolveUpstreamAsync(string providerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ResolvedTunnelUpstream?>(providerId == $"gateway:{deviceId}:codex"
                ? new ResolvedTunnelUpstream("openaiResponses", "https://example.invalid/v1", "test") { Lease = new Lease(leaseEnded) }
                : null);
    }

    private sealed class Lease(TaskCompletionSource? completion) : IDisposable
    {
        public void Dispose() => completion?.TrySetResult();
    }

    private sealed class FakeUpstream : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content;
            var correct = request.RequestUri?.AbsolutePath == "/v1/responses" && request.Headers.Authorization?.Parameter == "test"
                && content is not null && (await content.ReadAsByteArrayAsync(cancellationToken)).Length == 48000;
            return new HttpResponseMessage(correct ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
            {
                Content = new StringContent("data: done\n\n", System.Text.Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private sealed class Workspace : IHostWorkspace
    {
        public ILlmGatewayPublisher? LlmGateway { get; init; }
        public CreateItemMessage? LastCreate { get; private set; }
        public CreateBotChatMessage? LastBotCreate { get; private set; }
        public int BotReads { get; private set; }

        public Task<IReadOnlyList<BotMessage>> ListBotsAsync()
        {
            BotReads++;
            return Task.FromResult<IReadOnlyList<BotMessage>>(
                [new() { Id = "default", AgentId = "codex" }, new() { Id = "pinned", AgentId = "codex", BackendRef = "account:mine" }]);
        }

        public Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request)
        {
            LastBotCreate = request;
            return Task.FromResult(new BotChatMessage { Id = "chat" });
        }

        public Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(
            UpdateHostSettingsMessage request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HostSettingsSnapshotMessage { GatewayPreference = request.GatewayPreference });
        public HostInfoMessage Info { get; } = new() { Name = "Host", Os = "linux", AppVersion = "1.0.0-test", Home = "/srv" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request)
        {
            LastCreate = request;
            return Task.FromResult(new ItemMessage { Id = "item" });
        }
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
            throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new Noop());
        public Task<IDisposable> WatchAsync(string folder, Action<IReadOnlyList<string>?> changedWithPaths) =>
            Task.FromResult<IDisposable>(new Noop());

        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/srv");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }
}
