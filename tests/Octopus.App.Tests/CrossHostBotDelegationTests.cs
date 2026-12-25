using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CrossHostBotDelegationTests
{
    [Fact]
    public async Task DiscoverAsync_ClassifiesAuthorizedUnauthorizedOfflineAndUnsupported()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var store = new BotDelegationStore(Path.Combine(dir.Path, BotDelegationStore.FileName));
        var transport = new FakeCrossHostTransport();

        // Authorized cloud bot
        transport.AddHost(new CrossHostPeerInfo("cloud-1", "Octopus Cloud", IsCloud: true, IsConnected: true),
            new FakeCrossHostPeer(supportsExecution: true,
                bots: [new BotMessage { Id = "bot-auth", Name = "Cloud Reviewer", AgentId = "claude" },
                       new BotMessage { Id = "bot-deny", Name = "Cloud Ops", AgentId = "claude" },
                       new BotMessage { Id = "bot-term", Name = "Terminal Bot", AgentId = "bash-cli" }],
                agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui },
                         new AgentMessage { Id = "bash-cli", Name = "Shell", SupportsAcp = false, DefaultSurface = ItemSurfaces.Terminal }]));

        // Offline local desktop host
        transport.AddHost(new CrossHostPeerInfo("desk-offline", "Home Desktop", IsCloud: false, IsConnected: false), peer: null);

        // Online host without Bots/ACP GUI support
        transport.AddHost(new CrossHostPeerInfo("legacy-host", "Old Relay Host", IsCloud: false, IsConnected: true),
            new FakeCrossHostPeer(supportsExecution: false, bots: [], agents: []));

        using var service = new CrossHostBotDelegationService(store, transport);
        service.GrantAuthorization("local", "local-coord", "cloud-1", "bot-auth", BotDelegationScope.ReadOnly, note: "allow reviewer");

        var items = await service.DiscoverAsync("local-coord", ct);

        Assert.Collection(
            items.OrderBy(i => i.HostId, StringComparer.Ordinal).ThenBy(i => i.BotId ?? "", StringComparer.Ordinal),
            auth =>
            {
                Assert.Equal("cloud-1", auth.HostId);
                Assert.True(auth.IsCloud);
                Assert.Equal("bot-auth", auth.BotId);
                Assert.Equal(RemoteBotDiscoveryStatus.Authorized, auth.Status);
            },
            deny =>
            {
                Assert.Equal("cloud-1", deny.HostId);
                Assert.Equal("bot-deny", deny.BotId);
                Assert.Equal(RemoteBotDiscoveryStatus.Unauthorized, deny.Status);
            },
            term =>
            {
                Assert.Equal("cloud-1", term.HostId);
                Assert.Equal("bot-term", term.BotId);
                Assert.Equal(RemoteBotDiscoveryStatus.Unsupported, term.Status);
            },
            offline =>
            {
                Assert.Equal("desk-offline", offline.HostId);
                Assert.False(offline.IsCloud);
                Assert.Null(offline.BotId);
                Assert.Equal(RemoteBotDiscoveryStatus.HostOffline, offline.Status);
            },
            legacy =>
            {
                Assert.Equal("legacy-host", legacy.HostId);
                Assert.Null(legacy.BotId);
                Assert.Equal(RemoteBotDiscoveryStatus.Unsupported, legacy.Status);
            });
    }

    [Fact]
    public async Task DiscoverAsync_connects_to_a_paired_host_it_may_dial_and_tells_not_connected_from_offline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var transport = new FakeCrossHostTransport();
        var peer = new FakeCrossHostPeer(
            supportsExecution: true,
            bots: [new BotMessage { Id = "bot-b", Name = "Builder", AgentId = "claude" }],
            agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }]);
        transport.AddHost(new CrossHostPeerInfo("desk-online", "Online", IsCloud: false, IsConnected: false), peer);
        transport.AddHost(new CrossHostPeerInfo("desk-silent", "Silent", IsCloud: false, IsConnected: false), peer: null);
        transport.AddHost(new CrossHostPeerInfo("cloud-asleep", "Cloud", IsCloud: true, IsConnected: false) { CanConnect = false }, peer);
        transport.NeverAnswers.Add("desk-silent");
        using var service = new CrossHostBotDelegationService(
            new BotDelegationStore(Path.Combine(dir.Path, BotDelegationStore.FileName)),
            transport,
            connectTimeout: TimeSpan.FromMilliseconds(100));
        service.GrantAuthorization("local", "local-coord", "desk-online", "bot-b", BotDelegationScope.ReadOnly);

        var items = (await service.DiscoverAsync("local-coord", ct)).ToDictionary(static i => i.HostId);

        Assert.Equal("bot-b", items["desk-online"].BotId);
        Assert.Equal(RemoteBotDiscoveryStatus.Authorized, items["desk-online"].Status);
        Assert.Equal(RemoteBotDiscoveryStatus.HostOffline, items["desk-silent"].Status);
        Assert.Contains("did not answer", items["desk-silent"].Reason);
        Assert.Equal(RemoteBotDiscoveryStatus.HostNotConnected, items["cloud-asleep"].Status);
        Assert.DoesNotContain("cloud-asleep", transport.Dialed);
    }

    [Fact]
    public async Task BotDiscoverRemote_Mcp_ConnectsOnDemandToRealPairedHost_AndDistinguishesNotConnectedFromOffline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var identityProvider = new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths));
        var localIdentity = await identityProvider.GetAsync();
        using var clientRuntime = new RemoteClientRuntime(identityProvider, session.Settings);

        using var onlineKey = DeviceIdentity.Create();
        using var offlineKey = DeviceIdentity.Create();
        using var disconnectedKey = DeviceIdentity.Create();
        using var cloudKey = DeviceIdentity.Create();

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "2.0.1-test",
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityAcpGui,
                RemoteMethods.CapabilityBots,
            ],
        };

        var onlinePeers = new PairedPeerStore(null);
        onlinePeers.Add(localIdentity.PublicKey, new DeviceDescription("Host-A", DeviceKind.Desktop), []);
        var onlineHostService = new RemoteHostService(
            onlineKey,
            () => new DeviceDescription("Host-B", DeviceKind.Desktop),
            onlinePeers,
            new DiscoveryHostWorkspace(
                "Host-B",
                [
                    new BotMessage { Id = "bot-b-auth", Name = "Builder B", AgentId = "claude" },
                    new BotMessage { Id = "bot-b-unauth", Name = "Ops B", AgentId = "claude" },
                ]),
            hello);

        var disconnectedPeers = new PairedPeerStore(null);
        disconnectedPeers.Add(localIdentity.PublicKey, new DeviceDescription("Host-A", DeviceKind.Desktop), []);
        var disconnectedHostService = new RemoteHostService(
            disconnectedKey,
            () => new DeviceDescription("Host-Disconnected", DeviceKind.Desktop),
            disconnectedPeers,
            new DiscoveryHostWorkspace(
                "Host-Disconnected",
                [new BotMessage { Id = "bot-disc", Name = "Disconnected Bot", AgentId = "claude" }]),
            hello);

        var onlinePeer = clientRuntime.Hosts.Add(onlineKey.PublicKey, new DeviceDescription("Host-B", DeviceKind.Desktop), ["ws://192.0.2.50:47600/"]);
        var offlinePeer = clientRuntime.Hosts.Add(offlineKey.PublicKey, new DeviceDescription("Host-Offline", DeviceKind.Desktop), ["ws://192.0.2.51:47600/"]);
        var disconnectedPeer = clientRuntime.Hosts.Add(disconnectedKey.PublicKey, new DeviceDescription("Host-Disconnected", DeviceKind.Desktop), ["ws://192.0.2.52:47600/"]);
        var cloudPeer = clientRuntime.Hosts.Add(cloudKey.PublicKey, new DeviceDescription("Host-Cloud", DeviceKind.Desktop), ["ws://192.0.2.53:47600/"], PairedVia.Account);

        await clientRuntime.DisconnectAsync(disconnectedPeer.Id);

        var dialedHosts = new ConcurrentQueue<string>();
        var serveTasks = new ConcurrentBag<Task>();
        clientRuntime.Dial = (address, _) =>
        {
            dialedHosts.Enqueue(address.Host);
            switch (address.Host)
            {
                case "192.0.2.50":
                {
                    var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
                    serveTasks.Add(onlineHostService.ServeAsync(hostTransport, cancellationToken: ct));
                    return Task.FromResult<IMessageTransport>(clientTransport);
                }
                case "192.0.2.52":
                {
                    var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
                    serveTasks.Add(disconnectedHostService.ServeAsync(hostTransport, cancellationToken: ct));
                    return Task.FromResult<IMessageTransport>(clientTransport);
                }
                default:
                    return Task.FromException<IMessageTransport>(new IOException("Host is offline."));
            }
        };

        try
        {
            // Host-B starts disconnected locally (exact #489 repro condition).
            Assert.Equal(RemoteHostState.Disconnected, clientRuntime.StateOf(onlinePeer.Id));

            using var delegationService = new CrossHostBotDelegationService(clientRuntime, session.Paths);
            var catalog = new AgentCatalog(session.Paths);
            var scanner = new StubAgentScanner();
            var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
            using var botStore = new JsonBotStore(session.Paths);
            var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
            var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
            using var scheduler = new BotScheduler(botService, static () => null);
            using var mcp = new BotScheduleMcpServer(
                botService,
                scheduler,
                crossHostDelegation: () => delegationService);

            var callerBot = botService.CreateBot(new NewBotRequest("Coordinator", "claude", "#4F46E5", "blank", ""));
            var callerChat = callerBot.Chats[0];
            delegationService.GrantAuthorization("local", callerBot.Id, onlinePeer.Id, "bot-b-auth", BotDelegationScope.ReadOnly);

            var discoverResponse = await mcp.CallOnUiWithCancellationAsync(callerChat.Id, "bot_discover_remote", new JsonObject(), ct);
            Assert.False(discoverResponse["isError"]?.GetValue<bool>() ?? false);
            var payload = JsonNode.Parse(discoverResponse["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            var items = payload["items"]!.AsArray().Select(static n => n!.AsObject()).ToList();

            // Online paired desktop host was connected on demand and reports its Bots with grant status.
            Assert.Equal(RemoteHostState.Connected, clientRuntime.StateOf(onlinePeer.Id));
            var authBot = Assert.Single(items, i => i["host_id"]!.GetValue<string>() == onlinePeer.Id && i["bot_id"]?.GetValue<string>() == "bot-b-auth");
            Assert.Equal("authorized", authBot["status"]!.GetValue<string>());
            var unauthBot = Assert.Single(items, i => i["host_id"]!.GetValue<string>() == onlinePeer.Id && i["bot_id"]?.GetValue<string>() == "bot-b-unauth");
            Assert.Equal("unauthorized", unauthBot["status"]!.GetValue<string>());

            // Actually offline desktop host reports host_offline.
            var offlineItem = Assert.Single(items, i => i["host_id"]!.GetValue<string>() == offlinePeer.Id);
            Assert.Equal("host_offline", offlineItem["status"]!.GetValue<string>());

            // Manually disconnected desktop host and sleeping cloud host report host_not_connected without dialing.
            var discItem = Assert.Single(items, i => i["host_id"]!.GetValue<string>() == disconnectedPeer.Id);
            Assert.Equal("host_not_connected", discItem["status"]!.GetValue<string>());
            var cloudItem = Assert.Single(items, i => i["host_id"]!.GetValue<string>() == cloudPeer.Id);
            Assert.Equal("host_not_connected", cloudItem["status"]!.GetValue<string>());
            Assert.DoesNotContain("192.0.2.52", dialedHosts);
            Assert.DoesNotContain("192.0.2.53", dialedHosts);

            // Once the manually disconnected host is reconnected explicitly, discovery returns its Bot.
            await clientRuntime.ConnectAsync(disconnectedPeer.Id).WaitAsync(TimeSpan.FromSeconds(10), ct);
            var rediscoverResponse = await mcp.CallOnUiWithCancellationAsync(callerChat.Id, "bot_discover_remote", new JsonObject(), ct);
            var rediscoverItems = JsonNode.Parse(rediscoverResponse["content"]![0]!["text"]!.GetValue<string>())!["items"]!.AsArray()
                .Select(static n => n!.AsObject()).ToList();
            var discBot = Assert.Single(rediscoverItems, i => i["host_id"]!.GetValue<string>() == disconnectedPeer.Id && i["bot_id"]?.GetValue<string>() == "bot-disc");
            Assert.Equal("unauthorized", discBot["status"]!.GetValue<string>());
        }
        finally
        {
            await clientRuntime.DisconnectAllAsync();
            await onlineHostService.DisposeAsync();
            await disconnectedHostService.DisposeAsync();
        }
    }

    [Fact]
    public async Task DelegateAsync_EnforcesDefaultDenyScopeAndRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        var store = new BotDelegationStore(Path.Combine(dir.Path, BotDelegationStore.FileName), clock);
        var peer = new FakeCrossHostPeer(
            supportsExecution: true,
            bots: [new BotMessage { Id = "remote-bot", Name = "Cloud Analyst", AgentId = "claude" }],
            agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }],
            autoReply: _ => "All checks green.");
        var transport = new FakeCrossHostTransport();
        transport.AddHost(new CrossHostPeerInfo("cloud-1", "Cloud", IsCloud: true, IsConnected: true), peer);

        using var service = new CrossHostBotDelegationService(store, transport, time: clock, pollInterval: TimeSpan.FromMilliseconds(20));

        // 1. Default-deny without grant
        var denied = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Check logs", BotDelegationScope.ReadOnly),
            ct);
        Assert.False(denied.Accepted);
        Assert.Equal(CrossHostBotDelegationService.ErrorUnauthorized, denied.ErrorCode);
        Assert.Equal(BotDelegationTaskStatus.Rejected, denied.Task?.Status);
        Assert.Contains(service.ListAudit(denied.Task!.TaskId), a => a.Action == BotDelegationAuditAction.Rejected);
        Assert.Empty(peer.SentPrompts);

        // 2. Grant ReadOnly: ReadOnly succeeds, Workspace is denied
        var grant = service.GrantAuthorization("local", "bot-a", "cloud-1", "remote-bot", BotDelegationScope.ReadOnly);
        var scopeDenied = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Edit files", BotDelegationScope.Workspace),
            ct);
        Assert.False(scopeDenied.Accepted);
        Assert.Equal(CrossHostBotDelegationService.ErrorUnauthorized, scopeDenied.ErrorCode);

        var allowed = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Check status", BotDelegationScope.ReadOnly),
            ct);
        Assert.True(allowed.Accepted);
        var finished = await service.WaitForTaskAsync(allowed.Task!.TaskId, ct);
        Assert.Equal(BotDelegationTaskStatus.Completed, finished?.Status);

        // 3. Revoke grant: subsequent request is denied again
        Assert.True(service.RevokeAuthorization(grant.Id, "Owner revoked"));
        var afterRevoke = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Check again", BotDelegationScope.ReadOnly),
            ct);
        Assert.False(afterRevoke.Accepted);
        Assert.Equal(CrossHostBotDelegationService.ErrorUnauthorized, afterRevoke.ErrorCode);
        Assert.Contains(service.ListAudit(), a => a.Action == BotDelegationAuditAction.GrantRevoked);

        // 4. Expired grant is denied
        service.GrantAuthorization("local", "bot-a", "cloud-1", "remote-bot", BotDelegationScope.Workspace,
            expiresAt: clock.GetUtcNow().AddMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(10));
        var expired = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Check after expiry", BotDelegationScope.ReadOnly),
            ct);
        Assert.False(expired.Accepted);
        Assert.Equal(CrossHostBotDelegationService.ErrorUnauthorized, expired.ErrorCode);
    }

    [Fact]
    public async Task UpdateAuthorization_UpdatesScopeRecordsAuditAndPersists()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var storePath = Path.Combine(dir.Path, BotDelegationStore.FileName);
        var store = new BotDelegationStore(storePath);
        var peer = new FakeCrossHostPeer(
            supportsExecution: true,
            bots: [new BotMessage { Id = "remote-bot", Name = "Cloud Analyst", AgentId = "claude" }],
            agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }],
            autoReply: _ => "Updated workspace check passed.");
        var transport = new FakeCrossHostTransport();
        transport.AddHost(new CrossHostPeerInfo("cloud-1", "Cloud", IsCloud: true, IsConnected: true), peer);

        using var service = new CrossHostBotDelegationService(store, transport, pollInterval: TimeSpan.FromMilliseconds(20));
        var grant = service.GrantAuthorization("local", "bot-a", "cloud-1", "remote-bot", BotDelegationScope.ReadOnly, note: "initial");

        // Workspace is denied before upgrade
        var denied = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Edit files", BotDelegationScope.Workspace),
            ct);
        Assert.False(denied.Accepted);
        Assert.Equal(CrossHostBotDelegationService.ErrorUnauthorized, denied.ErrorCode);

        // Upgrade grant to Workspace
        var updated = service.UpdateAuthorization(grant.Id, BotDelegationScope.Workspace, note: "upgraded", updateNote: true);
        Assert.NotNull(updated);
        Assert.Equal(BotDelegationScope.Workspace, updated!.AllowedScope);
        Assert.Equal("upgraded", updated.Note);
        Assert.Contains(service.ListAudit(grant.Id), a => a.Action == BotDelegationAuditAction.GrantUpdated);

        var allowed = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "cloud-1", "remote-bot", "Edit files", BotDelegationScope.Workspace),
            ct);
        Assert.True(allowed.Accepted);
        var finished = await service.WaitForTaskAsync(allowed.Task!.TaskId, ct);
        Assert.Equal(BotDelegationTaskStatus.Completed, finished?.Status);

        // Persisted on disk
        var reloaded = new BotDelegationStore(storePath);
        var persisted = Assert.Single(reloaded.ListGrants());
        Assert.Equal(BotDelegationScope.Workspace, persisted.AllowedScope);
        Assert.Equal("upgraded", persisted.Note);
    }

    [Fact]
    public async Task DelegateAsync_RedactsSecretsAndAutoReturnsReportWithAuditTrail()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var store = new BotDelegationStore(Path.Combine(dir.Path, BotDelegationStore.FileName));
        var leakedSk = "sk-proj-1234567890abcdefghijklmnopqrstuvwxyz";
        var leakedBearer = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.abcdefghijkl";
        var peer = new FakeCrossHostPeer(
            supportsExecution: true,
            bots: [new BotMessage { Id = "remote-sec", Name = "Cloud SecOps", AgentId = "claude" }],
            agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }],
            autoReply: _ => $"Audit complete. Found key {leakedSk} and header Authorization: Bearer {leakedBearer}. All rotated.");

        var transport = new FakeCrossHostTransport();
        transport.AddHost(new CrossHostPeerInfo("cloud-1", "Octopus Cloud", IsCloud: true, IsConnected: true), peer);

        var returned = new List<BotDelegationTask>();
        using var service = new CrossHostBotDelegationService(
            store,
            transport,
            autoReturn: (task, _, _) =>
            {
                returned.Add(task);
                return Task.FromResult(true);
            },
            pollInterval: TimeSpan.FromMilliseconds(20));

        service.GrantAuthorization("local", "local-bot", "cloud-1", "remote-sec", BotDelegationScope.Workspace);

        var result = await service.DelegateAsync(
            new CrossHostBotDelegationRequest(
                SourceBotId: "local-bot",
                SourceBotName: "Local Architect",
                SourceChatId: "chat-origin",
                TargetHostId: "cloud-1",
                TargetBotId: "remote-sec",
                Prompt: "Verify API key rotation status.",
                Scope: BotDelegationScope.Workspace),
            ct);

        Assert.True(result.Accepted);
        Assert.NotNull(result.Task);

        // Prompt envelope states scope, local approval policy, and credential-stay-local security rule.
        Assert.Single(peer.SentPrompts);
        var sentPrompt = peer.SentPrompts[0].Text;
        Assert.Contains("Scope: workspace", sentPrompt);
        Assert.Contains("local approval policy", sentPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Keep all credentials", sentPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Verify API key rotation status.", sentPrompt);

        var completed = await service.WaitForTaskAsync(result.Task!.TaskId, ct);
        Assert.NotNull(completed);
        Assert.Equal(BotDelegationTaskStatus.Completed, completed!.Status);
        Assert.True(completed.AutoReturnDelivered);
        Assert.NotNull(completed.RedactedReport);
        Assert.DoesNotContain(leakedSk, completed.RedactedReport);
        Assert.DoesNotContain(leakedBearer, completed.RedactedReport);
        Assert.Contains(ChannelSecretRedactor.RedactedMarker, completed.RedactedReport);

        // Auto-return delivered back to the originating Bot chat.
        var delivered = Assert.Single(returned);
        Assert.Equal("chat-origin", delivered.SourceChatId);
        Assert.Equal(completed.TaskId, delivered.TaskId);
        var returnEnvelope = CrossHostBotDelegationService.BuildReturnEnvelope(delivered);
        Assert.DoesNotContain(leakedSk, returnEnvelope);
        Assert.DoesNotContain(leakedBearer, returnEnvelope);

        // Full audit trail recorded.
        var actions = service.ListAudit(completed.TaskId).Select(a => a.Action).ToHashSet();
        Assert.Contains(BotDelegationAuditAction.Requested, actions);
        Assert.Contains(BotDelegationAuditAction.Authorized, actions);
        Assert.Contains(BotDelegationAuditAction.Started, actions);
        Assert.Contains(BotDelegationAuditAction.Completed, actions);
        Assert.Contains(BotDelegationAuditAction.ResultReturned, actions);
    }

    [Fact]
    public async Task CancelTaskAsync_CancelsRemoteTurnWithoutDeliveringCompletion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var store = new BotDelegationStore(Path.Combine(dir.Path, BotDelegationStore.FileName));
        // No autoReply so the remote turn stays running until canceled.
        var peer = new FakeCrossHostPeer(
            supportsExecution: true,
            bots: [new BotMessage { Id = "remote-worker", Name = "Cloud Worker", AgentId = "claude" }],
            agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }],
            autoReply: null);

        var transport = new FakeCrossHostTransport();
        transport.AddHost(new CrossHostPeerInfo("cloud-1", "Cloud", IsCloud: true, IsConnected: true), peer);

        var returnedCount = 0;
        using var service = new CrossHostBotDelegationService(
            store,
            transport,
            autoReturn: (_, _, _) =>
            {
                Interlocked.Increment(ref returnedCount);
                return Task.FromResult(true);
            },
            pollInterval: TimeSpan.FromMilliseconds(20));

        service.GrantAuthorization("local", "local-bot", "cloud-1", "remote-worker", BotDelegationScope.ReadOnly);
        var started = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("local-bot", "Local", "chat-1", "cloud-1", "remote-worker", "Long running check"),
            ct);
        Assert.True(started.Accepted);

        var canceled = await service.CancelTaskAsync(started.Task!.TaskId, ct);
        Assert.True(canceled);

        var finalTask = await service.WaitForTaskAsync(started.Task.TaskId, ct);
        Assert.Equal(BotDelegationTaskStatus.Canceled, finalTask?.Status);
        Assert.False(finalTask?.AutoReturnDelivered);
        Assert.Equal(0, Volatile.Read(ref returnedCount));
        Assert.True(peer.CancelCount >= 1);
        Assert.DoesNotContain(service.ListAudit(started.Task.TaskId), a => a.Action == BotDelegationAuditAction.ResultReturned);
        Assert.Contains(service.ListAudit(started.Task.TaskId), a => a.Action == BotDelegationAuditAction.Canceled);
    }

    [Fact]
    public async Task McpToolsAndStoreReload_WorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);
        var storePath = Path.Combine(session.Paths.DataDirectory, BotDelegationStore.FileName);
        var store = new BotDelegationStore(storePath);

        var peer = new FakeCrossHostPeer(
            supportsExecution: true,
            bots: [new BotMessage { Id = "cloud-bot", Name = "Cloud Builder", AgentId = "claude" }],
            agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }],
            autoReply: _ => "Build green on cloud.");
        var transport = new FakeCrossHostTransport();
        transport.AddHost(new CrossHostPeerInfo("cloud-1", "Octopus Cloud", IsCloud: true, IsConnected: true), peer);

        var autoReturned = new TaskCompletionSource<BotDelegationTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var delegationService = new CrossHostBotDelegationService(
            store,
            transport,
            autoReturn: (task, _, _) =>
            {
                autoReturned.TrySetResult(task);
                return Task.FromResult(true);
            },
            pollInterval: TimeSpan.FromMilliseconds(20));

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var scheduler = new BotScheduler(botService, static () => null);
        using var mcp = new BotScheduleMcpServer(
            botService,
            scheduler,
            crossHostDelegation: () => delegationService);

        var callerBot = botService.CreateBot(new NewBotRequest(Name: "Coordinator", AgentId: "claude", Color: "#4F46E5", TemplateId: "blank", Soul: ""));
        var callerChat = callerBot.Chats[0];

        // 1. Discover shows unauthorized initially
        var discoverBefore = await mcp.CallOnUiWithCancellationAsync(callerChat.Id, "bot_discover_remote", new JsonObject(), ct);
        var beforeText = discoverBefore["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("unauthorized", beforeText);
        Assert.False(discoverBefore["isError"]?.GetValue<bool>() ?? false);

        // 2. Grant via service, then discover shows authorized
        var grant = delegationService.GrantAuthorization("local", callerBot.Id, "cloud-1", "cloud-bot", BotDelegationScope.ReadOnly);
        var discoverAfter = await mcp.CallOnUiWithCancellationAsync(callerChat.Id, "bot_discover_remote", new JsonObject(), ct);
        Assert.Contains("\"authorized\"", discoverAfter["content"]![0]!["text"]!.GetValue<string>());

        // 3. Delegate via MCP tool
        var delegateResult = await mcp.CallOnUiWithCancellationAsync(
            callerChat.Id,
            "bot_delegate_remote",
            new JsonObject
            {
                ["target_host"] = "cloud-1",
                ["target_bot"] = "cloud-bot",
                ["prompt"] = "Check CI status",
                ["scope"] = "read_only",
            },
            ct);
        Assert.False(delegateResult["isError"]?.GetValue<bool>() ?? false);
        var delegateJson = JsonNode.Parse(delegateResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        var taskId = delegateJson["task_id"]!.GetValue<string>();

        var returnedTask = await autoReturned.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(taskId, returnedTask.TaskId);

        // 4. Query status via MCP tool
        var statusResult = await mcp.CallOnUiWithCancellationAsync(
            callerChat.Id,
            "bot_delegation_status",
            new JsonObject { ["task_id"] = taskId },
            ct);
        var statusJson = JsonNode.Parse(statusResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.Equal("completed", statusJson["status"]!.GetValue<string>());
        Assert.True(statusJson["auto_return_delivered"]!.GetValue<bool>());
        Assert.Equal("Build green on cloud.", statusJson["redacted_report"]!.GetValue<string>());

        // 5. Cancel a new in-flight task via MCP tool
        peer.SetAutoReply(null);
        var delegate2 = await mcp.CallOnUiWithCancellationAsync(
            callerChat.Id,
            "bot_delegate_remote",
            new JsonObject
            {
                ["target_host"] = "cloud-1",
                ["target_bot"] = "cloud-bot",
                ["prompt"] = "Hold open",
            },
            ct);
        var task2Id = JsonNode.Parse(delegate2["content"]![0]!["text"]!.GetValue<string>())!["task_id"]!.GetValue<string>();
        var cancelResult = await mcp.CallOnUiWithCancellationAsync(
            callerChat.Id,
            "bot_delegation_cancel",
            new JsonObject { ["task_id"] = task2Id },
            ct);
        Assert.False(cancelResult["isError"]?.GetValue<bool>() ?? false);
        Assert.True(JsonNode.Parse(cancelResult["content"]![0]!["text"]!.GetValue<string>())!["canceled"]!.GetValue<bool>());

        // 6. Reload persistence from disk
        var reloadedStore = new BotDelegationStore(storePath);
        Assert.Contains(reloadedStore.ListGrants(), g => g.Id == grant.Id);
        Assert.Equal(BotDelegationTaskStatus.Completed, reloadedStore.GetTask(taskId)?.Status);
        Assert.Equal(BotDelegationTaskStatus.Canceled, reloadedStore.GetTask(task2Id)?.Status);
        Assert.NotEmpty(reloadedStore.ListAudit(taskId));
    }

    [Fact]
    public async Task Result_waits_for_a_busy_source_chat_and_is_delivered_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var peer = CreateReturnPeer();
        var busy = true;
        var delivered = 0;
        using var service = CreateReturnService(dir, peer, (_, commit, _) =>
        {
            if (Volatile.Read(ref busy) || !commit())
            {
                return Task.FromResult(false);
            }

            Interlocked.Increment(ref delivered);
            return Task.FromResult(true);
        });

        var taskId = await DelegateForReturnAsync(service, ct);
        var waiting = await service.WaitForTaskAsync(taskId, ct);
        Assert.Equal(BotDelegationTaskStatus.Completed, waiting?.Status);
        Assert.True(waiting?.AutoReturnPending);
        Assert.False(waiting?.AutoReturnDelivered);

        Volatile.Write(ref busy, false);
        var returned = await WaitForReturnAsync(service, taskId, ct);
        await Task.Delay(100, ct);

        Assert.True(returned.AutoReturnDelivered);
        Assert.Equal(1, Volatile.Read(ref delivered));
        Assert.Single(peer.SentPrompts);
        Assert.Single(service.ListAudit(taskId), a => a.Action == BotDelegationAuditAction.ResultReturned);
    }

    [Fact]
    public async Task Result_still_waiting_at_shutdown_is_delivered_after_a_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var peer = CreateReturnPeer();
        string taskId;
        using (var service = CreateReturnService(dir, peer, (_, _, _) => Task.FromResult(false)))
        {
            taskId = await DelegateForReturnAsync(service, ct);
            await service.WaitForTaskAsync(taskId, ct);
        }

        var reports = new List<string?>();
        using var restarted = CreateReturnService(dir, peer, (task, commit, _) =>
        {
            if (commit()) reports.Add(task.RedactedReport);
            return Task.FromResult(true);
        });
        restarted.ResumePendingReturns();
        restarted.ResumePendingReturns();
        await WaitForReturnAsync(restarted, taskId, ct);
        restarted.ResumePendingReturns();
        await Task.Delay(150, ct);

        Assert.Equal(["Done."], reports);
        Assert.Single(peer.SentPrompts);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task Failed_delivery_is_repeated_only_when_the_agent_never_took_the_prompt(bool refusedBeforeSend, int expectedAttempts)
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var attempts = 0;
        using var service = CreateReturnService(dir, CreateReturnPeer(), (_, commit, _) =>
        {
            Assert.True(commit());
            return Interlocked.Increment(ref attempts) > 1
                ? Task.FromResult(true)
                : Task.FromException<bool>(refusedBeforeSend ? new AcpPriorTurnNotIdleException() : new AcpException("Agent crashed mid-turn."));
        });

        var taskId = await DelegateForReturnAsync(service, ct);
        await service.WaitForTaskAsync(taskId, ct);
        await WaitUntilAsync(() => Volatile.Read(ref attempts) >= expectedAttempts, ct);
        await Task.Delay(150, ct);

        Assert.Equal(expectedAttempts, Volatile.Read(ref attempts));
        Assert.True(service.GetTask(taskId)?.AutoReturnDelivered);
        Assert.False(service.GetTask(taskId)?.AutoReturnPending);
        Assert.Contains(service.ListAudit(taskId), a => a.Action == BotDelegationAuditAction.Failed);
    }

    private static FakeCrossHostPeer CreateReturnPeer() => new(
        supportsExecution: true,
        bots: [new BotMessage { Id = "remote-bot", Name = "Remote", AgentId = "claude" }],
        agents: [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }],
        autoReply: _ => "Done.");

    private static CrossHostBotDelegationService CreateReturnService(TempDir dir, FakeCrossHostPeer peer, CrossHostAutoReturnHandler handler)
    {
        var transport = new FakeCrossHostTransport();
        transport.AddHost(new CrossHostPeerInfo("host-1", "Host", IsCloud: false, IsConnected: true), peer);
        return new CrossHostBotDelegationService(
            new BotDelegationStore(Path.Combine(dir.Path, BotDelegationStore.FileName)),
            transport,
            handler,
            pollInterval: TimeSpan.FromMilliseconds(20),
            returnRetryDelay: TimeSpan.FromMilliseconds(10));
    }

    private static async Task<string> DelegateForReturnAsync(CrossHostBotDelegationService service, CancellationToken ct)
    {
        service.GrantAuthorization("local", "bot-a", "host-1", "remote-bot", BotDelegationScope.ReadOnly);
        var result = await service.DelegateAsync(
            new CrossHostBotDelegationRequest("bot-a", "Local Bot", "chat-1", "host-1", "remote-bot", "Check status"), ct);
        Assert.True(result.Accepted);
        return result.Task!.TaskId;
    }

    private static async Task<BotDelegationTask> WaitForReturnAsync(CrossHostBotDelegationService service, string taskId, CancellationToken ct)
    {
        await WaitUntilAsync(() => service.GetTask(taskId) is { AutoReturnDelivered: true }, ct);
        return service.GetTask(taskId)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "octopus-del-test-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeCrossHostTransport : ICrossHostBotTransport
    {
        private readonly List<CrossHostPeerInfo> _hosts = [];
        private readonly Dictionary<string, ICrossHostBotPeer?> _peers = new(StringComparer.Ordinal);

        public string? LocalDeviceId => "dev-local-123";

        public void AddHost(CrossHostPeerInfo info, ICrossHostBotPeer? peer)
        {
            _hosts.Add(info);
            _peers[info.HostId] = peer;
        }

        public IReadOnlyList<CrossHostPeerInfo> ListPairedHosts() => _hosts;

        public HashSet<string> NeverAnswers { get; } = new(StringComparer.Ordinal);
        public List<string> Dialed { get; } = [];

        public async Task<ICrossHostBotPeer?> TryConnectAsync(string hostId, CancellationToken ct)
        {
            Dialed.Add(hostId);
            if (NeverAnswers.Contains(hostId)) await Task.Delay(Timeout.Infinite, ct);
            return _peers.GetValueOrDefault(hostId);
        }
    }

    private sealed class FakeCrossHostPeer(
        bool supportsExecution,
        IReadOnlyList<BotMessage> bots,
        IReadOnlyList<AgentMessage> agents,
        Func<string, string>? autoReply = null) : ICrossHostBotPeer
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, (long Seq, List<AcpEntryMessage> Entries, string State)> _chats = new(StringComparer.Ordinal);
        private Func<string, string>? _autoReply = autoReply;
        private int _cancelCount;

        public bool SupportsExecution => supportsExecution;
        public Task Completion => _completion.Task;
        public event Action<AcpUpdateMessage>? Updated;
        public List<(string ChatId, string Text)> SentPrompts { get; } = [];
        public int CancelCount => Volatile.Read(ref _cancelCount);

        public void SetAutoReply(Func<string, string>? reply) => _autoReply = reply;

        public Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct) => Task.FromResult(bots);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct) => Task.FromResult(agents);

        public Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct)
        {
            var id = $"remote-chat-{Guid.NewGuid():N}";
            _chats[id] = (1, [], AcpStates.Ready);
            return Task.FromResult(new BotChatMessage
            {
                Id = id,
                BotId = botId,
                Title = title,
                Surface = ItemSurfaces.Gui,
                IsOpen = true,
            });
        }

        public Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct) =>
            Task.FromResult(new BotChatMessage
            {
                Id = chatId,
                BotId = botId,
                Title = "Delegated",
                Surface = ItemSurfaces.Gui,
                IsOpen = true,
            });

        public Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct)
        {
            var state = _chats.GetValueOrDefault(chatId, (1, [], AcpStates.Ready));
            return Task.FromResult(new AcpSnapshotMessage
            {
                ItemId = chatId,
                Sequence = state.Seq,
                State = state.State,
                Entries = [.. state.Entries],
            });
        }

        public Task PromptAsync(string chatId, string text, CancellationToken ct)
        {
            SentPrompts.Add((chatId, text));
            var (seq, entries, _) = _chats[chatId];
            var userEntry = new AcpEntryMessage
            {
                Id = $"u-{seq + 1}",
                Kind = AcpEntryKinds.User,
                Text = text.Trim(),
            };
            entries.Add(userEntry);
            seq++;
            _chats[chatId] = (seq, entries, AcpStates.Working);
            Updated?.Invoke(new AcpUpdateMessage
            {
                ItemId = chatId,
                Sequence = seq,
                State = AcpStates.Working,
                Upserts = [userEntry],
            });

            if (_autoReply is { } responder)
            {
                var reply = responder(text);
                var assistantEntry = new AcpEntryMessage
                {
                    Id = $"a-{seq + 1}",
                    Kind = AcpEntryKinds.Assistant,
                    Text = reply,
                    IsStreaming = false,
                };
                entries.Add(assistantEntry);
                seq++;
                _chats[chatId] = (seq, entries, AcpStates.Ready);
                Updated?.Invoke(new AcpUpdateMessage
                {
                    ItemId = chatId,
                    Sequence = seq,
                    State = AcpStates.Ready,
                    Upserts = [assistantEntry],
                });
            }

            return Task.CompletedTask;
        }

        public Task CancelAsync(string chatId, CancellationToken ct)
        {
            Interlocked.Increment(ref _cancelCount);
            if (_chats.TryGetValue(chatId, out var current))
            {
                var nextSeq = current.Seq + 1;
                _chats[chatId] = (nextSeq, current.Entries, AcpStates.Ready);
                Updated?.Invoke(new AcpUpdateMessage
                {
                    ItemId = chatId,
                    Sequence = nextSeq,
                    State = AcpStates.Ready,
                });
            }

            return Task.CompletedTask;
        }
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class DiscoveryHostWorkspace(string name, IReadOnlyList<BotMessage> bots) : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new() { Name = name };

        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        public Task<IReadOnlyList<BotMessage>> ListBotsAsync() => Task.FromResult(bots);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>(
            [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, IsDefault = true, DefaultSurface = ItemSurfaces.Gui }]);
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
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
