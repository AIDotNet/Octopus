using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class P3ChannelEcosystemTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octo-p3-ch-").FullName;

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }

    private sealed class TempPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class FakeTurnTarget(string itemId) : IChannelTurnTarget
    {
        public string ItemId { get; } = itemId;
        public event Action<string, string?>? TurnStarted;
        public event Action<string, string?, string>? TurnStreaming;
        public event Action<string, string?, string, string>? TurnActivity;
        public event Action<string, string?, string?, bool, string?>? TurnFinished;
        public event Action<AgentGuiPendingApproval>? PermissionApprovalAdded;
        public event Action<string>? PermissionApprovalCleared;

        public ConcurrentQueue<(string Text, IReadOnlyList<string> Attachments, string? OpId)> Delivered { get; } = new();
        public Func<FakeTurnTarget, string, string?, Task>? OnDeliver { get; set; }

        public Task<bool> DeliverPromptAsync(
            string text,
            IEnumerable<string>? attachments,
            string? opId,
            string? permissionOverride,
            CancellationToken cancellationToken)
        {
            Delivered.Enqueue((text, attachments?.ToList() ?? [], opId));
            if (OnDeliver is not null) _ = Task.Run(() => OnDeliver(this, text, opId));
            return Task.FromResult(true);
        }

        public void CancelActiveTurn() { }
        public void EmitStart(string? opId) => TurnStarted?.Invoke(ItemId, opId);
        public void EmitStream(string? opId, string md) => TurnStreaming?.Invoke(ItemId, opId, md);
        public void EmitActivity(string? opId, string kind, string title) => TurnActivity?.Invoke(ItemId, opId, kind, title);
        public void EmitFinish(string? opId, string? finalMd, bool cancelled = false, string? err = null) =>
            TurnFinished?.Invoke(ItemId, opId, finalMd, cancelled, err);
        public void EmitApproval(AgentGuiPendingApproval approval) => PermissionApprovalAdded?.Invoke(approval);
        public void EmitApprovalCleared(string approvalId) => PermissionApprovalCleared?.Invoke(approvalId);
    }

    private sealed class EmptyAgentCatalog : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => [new AgentDefinition { Id = "claude", Name = "Claude" }];
        public AgentDefinition? Find(string id) => Definitions.FirstOrDefault(a => a.Id == id);
        public void Reload() { }
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class EmptyAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken ct = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class MemoryPluginStateStore : IPluginStateStore
    {
        public PluginsDocument Current { get; } = new();
        public event EventHandler? Changed;
        public void Load() => Changed?.Invoke(this, EventArgs.Empty);
        public void Update(Action<PluginsDocument> mutate) { mutate(Current); Changed?.Invoke(this, EventArgs.Empty); }
    }

    private sealed class FakeBotGroupService : IBotGroupService
    {
        private readonly List<BotGroupDefinition> _groups = [];
        private readonly ConcurrentDictionary<string, List<BotGroupMessage>> _messages = new(StringComparer.Ordinal);
        public ConcurrentQueue<(string GroupId, string Text)> ReceivedPosts { get; } = new();

        public IReadOnlyList<BotGroupDefinition> Groups => _groups;
        public BotGroupDefinition? CurrentGroup => _groups.FirstOrDefault();
        public string? CurrentThreadId => null;
        public event EventHandler<BotGroupChangedEventArgs>? Changed;
        public event EventHandler<BotGroupStreamingEventArgs>? StreamingUpdated { add { } remove { } }

        public BotGroupDefinition AddGroup(string id, string name)
        {
            var g = new BotGroupDefinition { Id = id, Name = name, Revision = 1 };
            _groups.Add(g);
            _messages[id] = [];
            return g;
        }

        public void Load() { }
        public Task ResumePendingDeliveriesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public BotGroupDefinition? FindGroup(string groupId) => _groups.FirstOrDefault(g => g.Id == groupId);
        public BotGroupDefinition CreateGroup(CreateBotGroupRequest request) => throw new NotImplementedException();
        public Task<BotGroupDefinition> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<BotGroupDefinition> SetPermissionModeAsync(string groupId, string? permissionMode, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteGroupAsync(string groupId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<BotGroupThread> CreateThreadAsync(string groupId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteThreadAsync(string groupId, string threadId, CancellationToken ct = default) => Task.CompletedTask;
        public void SelectGroup(string groupId, string? threadId = null) { }
        public void SetGroupExpanded(string groupId, bool expanded) { }
        public void MarkGroupRead(string groupId) { }

        public BotGroupRoomPage ReadRoom(string groupId, string? threadId = null, long? beforeSequence = null, int limit = 60)
        {
            var g = FindGroup(groupId)!;
            var list = _messages.TryGetValue(groupId, out var msgs) ? msgs.Select(m => m.Copy()).ToList() : [];
            return new BotGroupRoomPage(g, threadId, list, [], HasEarlier: false);
        }

        public BotGroupRoomPage ReadRoomWindow(string groupId, string? threadId, long? oldestSequence, int limit)
            => ReadRoom(groupId, threadId, null, limit);

        public Task<BotGroupMessage> SendMessageAsync(string groupId, int revision, string text, string? threadId = null, string? messageId = null, CancellationToken ct = default)
        {
            ReceivedPosts.Enqueue((groupId, text));
            var msg = new BotGroupMessage
            {
                Id = messageId ?? Guid.NewGuid().ToString("N")[..10],
                GroupId = groupId,
                Text = text,
                Sequence = 1,
                Turns =
                [
                    new BotGroupTurn
                    {
                        OperationId = "gturn_1",
                        BotId = "bot_reviewer",
                        BotName = "Reviewer",
                        Status = BotGroupTurnStatus.Completed,
                        Reply = "LGTM from Bot Group!",
                    },
                ],
            };
            _messages[groupId].Add(msg);
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
            return Task.FromResult(msg);
        }

        public Task StopAsync(string groupId, string? threadId = null, string? botId = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAllRoomsAsync(string groupId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ContinueHandoffAsync(string groupId, string pausedMessageId, int extraHops = 3, CancellationToken ct = default) => Task.FromResult(false);
        public IReadOnlyList<BotGroupPendingApproval> GetPendingApprovals(string? groupId = null, string? threadId = null) => [];
        public bool RespondApproval(string approvalId, string? optionId) => false;
        public string? GetStreamingPreview(string operationId) => null;
        public IReadOnlyList<BotGroupImpactedFile> GetImpactedFiles(string groupId, string? threadId = null) => [];
        public int TotalPendingApprovalCount() => 0;
        public bool HasWorkingGroups() => false;
        public bool IsGroupWorking(string groupId) => false;
        public void OpenMemberSessionInspector(string botId, string chatId) { }
        public BotGroupMemberLiveActivity? GetMemberLiveActivity(string groupId, string? threadId, string botId) => null;
        public IReadOnlyList<BotGroupTraceStep> GetMemberTraceSteps(string groupId, string? threadId, string botId) => [];
        public string? ResolveHandoffContent(string groupId, BotGroupMessage message) => null;
    }

    private static string ResolveBuiltinSourceDir(string pluginId)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.App", "BuiltinPlugins", pluginId);
            if (File.Exists(Path.Combine(candidate, "plugin.json"))) return candidate;
        }
        throw new DirectoryNotFoundException($"Could not locate src/Octopus.App/BuiltinPlugins/{pluginId}");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 10000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(30);
        }
        Assert.True(predicate(), $"Condition not met within {timeoutMs}ms.");
    }

    // =========================================================================
    // 1. Manifest verification for all 4 P3 built-in plugins
    // =========================================================================

    [Theory]
    [InlineData("octopus.channel-bridge", "bridge", "socket", "native", "markdown")]
    [InlineData("octopus.channel-slack", "slack", "socket", "native", "slack-mrkdwn")]
    [InlineData("octopus.channel-discord", "discord", "socket", "edit", "markdown")]
    [InlineData("octopus.channel-qqbot", "qqbot", "socket", "native", "markdown")]
    public void BuiltinP3ChannelManifests_ParseCleanlyWithZeroIssues(
        string pluginId, string channelId, string ingress, string streamMode, string textFormat)
    {
        var srcDir = ResolveBuiltinSourceDir(pluginId);
        var read = PluginManifestReader.ReadPackage(srcDir, PluginSource.Builtin, requireDirectoryName: true);
        Assert.NotNull(read.Manifest);
        Assert.Empty(read.Issues);
        Assert.Equal(pluginId, read.Manifest!.Id);
        var ch = Assert.Single(read.Manifest.Contributes.Channels);
        Assert.Equal(channelId, ch.Id);
        Assert.Equal(ingress, ch.Capabilities.Ingress);
        Assert.Equal(streamMode, ch.Capabilities.Streaming.Mode);
        Assert.Equal(textFormat, ch.Capabilities.Text.Format);
    }

    // =========================================================================
    // 2. Local Bridge WebSocket Server + Bot Group Binding E2E
    // =========================================================================

    [Fact]
    public async Task LocalBridgeAndGroupBinding_AuthGuardInboundRoutingAndGroupReplyForwarding()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("BridgeHost", "claude", "#5b5bd6", null, null));
        var groups = new FakeBotGroupService();
        groups.AddGroup("grp_1", "Engineering Room");

        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-bridge/bridge",
            DisplayName = "Custom Python Bridge",
            Enabled = true,
            TargetGroupId = "grp_1",
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess { Owners = [new ChannelIdentity { Id = "u_1", Name = "Alice" }] },
        };
        bots.MutateChannels(bot.Id, list => { list.Add(binding); return true; });

        var pluginPaths = new PluginPaths(paths);
        var pluginState = new MemoryPluginStateStore();
        SemanticVersion.TryParse("1.0.0", out var ver);
        var hostInfo = PluginHostInfo.Current(ver);
        var catalog = new PluginCatalog(pluginPaths, pluginState, hostInfo, new PluginCatalogOptions { BuiltinRoots = [] });
        var channelsModule = new ChannelsModule();
        var mediaModule = new MediaModule(channelsModule);
        await using var plugins = new PluginManager(
            catalog, pluginState, new JauntPluginRuntimeFactory(),
            [new EnvModule(hostInfo, settings), new StorageModule(), new NetModule(), new SocketModule(), channelsModule, mediaModule, new CryptoModule()],
            pluginPaths);
        await plugins.StartAsync();

        await using var runtime = new BotChannelRuntime(
            bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null, groups: () => groups);

        var (endpoint, token) = runtime.IssueBridgeToken(binding.Id);
        Assert.StartsWith("ws://127.0.0.1:", endpoint);
        Assert.Equal(64, token.Length);

        // 1. Wrong token is rejected with 401
        using (var badWs = new ClientWebSocket())
        {
            badWs.Options.SetRequestHeader("Authorization", "Bearer wrong-token");
            await Assert.ThrowsAsync<WebSocketException>(() => badWs.ConnectAsync(new Uri(endpoint), ct));
        }

        // 2. Valid token connects, exchanges ping/pong, sends inbound message -> routes to Bot Group -> forwards reply back
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await ws.ConnectAsync(new Uri(endpoint), ct);
        await WaitUntilAsync(() => runtime.BridgeServer.IsConnected(binding.Id));

        var receivedOutbound = new ConcurrentQueue<JsonObject>();
        var pongReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[64 * 1024];
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                WebSocketReceiveResult r;
                try { r = await ws.ReceiveAsync(buf, ct); }
                catch { break; }
                if (r.MessageType == WebSocketMessageType.Close) break;
                var frame = JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, r.Count))!.AsObject();
                var t = frame["type"]?.GetValue<string>();
                if (t == "pong")
                {
                    pongReceived.TrySetResult();
                }
                else if (t == "send")
                {
                    receivedOutbound.Enqueue(frame);
                    var reply = new JsonObject
                    {
                        ["type"] = "sendResult",
                        ["id"] = frame["id"]?.GetValue<string>(),
                        ["result"] = new JsonObject { ["ok"] = true, ["messageId"] = "br_out_1" },
                    };
                    await ws.SendAsync(Encoding.UTF8.GetBytes(reply.ToJsonString()), WebSocketMessageType.Text, true, ct);
                }
            }
        }, ct);

        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"id\":\"p1\"}"), WebSocketMessageType.Text, true, ct);
        await pongReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var inboundFrame = new JsonObject
        {
            ["type"] = "receive",
            ["id"] = "in_1",
            ["event"] = new JsonObject
            {
                ["kind"] = "message",
                ["messageId"] = "m_br_1",
                ["conversationKey"] = "dm:u_1",
                ["conversationType"] = "dm",
                ["senderId"] = "u_1",
                ["senderName"] = "Alice",
                ["text"] = "@Reviewer please check this PR",
            },
        };
        await ws.SendAsync(Encoding.UTF8.GetBytes(inboundFrame.ToJsonString()), WebSocketMessageType.Text, true, ct);

        await WaitUntilAsync(() => groups.ReceivedPosts.Count == 1);
        Assert.True(groups.ReceivedPosts.TryPeek(out var post));
        Assert.Equal("grp_1", post.GroupId);
        Assert.Contains("@Reviewer please check this PR", post.Text);

        await WaitUntilAsync(() => !receivedOutbound.IsEmpty);
        Assert.Contains(receivedOutbound, f => f["command"]?["text"]?.GetValue<string>()?.Contains("LGTM from Bot Group!") == true);

        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
        try { await recvTask.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch { }
    }

    // =========================================================================
    // 3. Slack Socket Mode + Thread Delta Streaming + Webhook Opt-in Gate E2E
    // =========================================================================

    private sealed class MockSlackServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private WebSocket? _ws;
        private readonly TaskCompletionSource _wsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string BaseUrl { get; }
        public string WsUrl { get; }
        public ConcurrentQueue<(string Path, string Body)> Calls { get; } = new();
        public ConcurrentQueue<string> WsAcks { get; } = new();

        public MockSlackServer()
        {
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            WsUrl = $"ws://localhost:{port}/slack-ws";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public Task WaitWsReadyAsync(CancellationToken ct) => _wsReady.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        public async Task PushEnvelopeAsync(JsonObject envelope, CancellationToken ct)
        {
            await WaitWsReadyAsync(ct);
            await _ws!.SendAsync(Encoding.UTF8.GetBytes(envelope.ToJsonString()), WebSocketMessageType.Text, true, ct);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/slack-ws" && ctx.Request.IsWebSocketRequest)
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                _ws = wsCtx.WebSocket;
                _wsReady.TrySetResult();
                var buf = new byte[64 * 1024];
                try
                {
                    while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                    {
                        var r = await _ws.ReceiveAsync(buf, _cts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        WsAcks.Enqueue(Encoding.UTF8.GetString(buf, 0, r.Count));
                    }
                }
                catch { }
                return;
            }

            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await sr.ReadToEndAsync();
            Calls.Enqueue((path, body));

            var resp = path switch
            {
                "/api/auth.test" => new JsonObject { ["ok"] = true, ["user_id"] = "U_BOT", ["user"] = "octo_slack" },
                "/api/apps.connections.open" => new JsonObject { ["ok"] = true, ["url"] = WsUrl },
                "/api/chat.startStream" => new JsonObject { ["ok"] = true, ["ts"] = "1700000001.000100" },
                "/api/chat.appendStream" => new JsonObject { ["ok"] = true },
                "/api/chat.stopStream" => new JsonObject { ["ok"] = true },
                "/api/chat.postMessage" => new JsonObject { ["ok"] = true, ["ts"] = "1700000002.000100" },
                "/api/files.getUploadURLExternal" => new JsonObject { ["ok"] = true, ["upload_url"] = $"{BaseUrl}/upload-bin", ["file_id"] = "F_SLK_1" },
                "/api/files.completeUploadExternal" => new JsonObject { ["ok"] = true },
                _ => new JsonObject { ["ok"] = true },
            };
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(resp.ToJsonString()));
            ctx.Response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task SlackPlugin_EndToEnd_SocketModeThreadDeltaStreamAndWebhookOptInGate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new MockSlackServer();

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin-slk");
        var slkDir = Path.Combine(builtinRoot, "octopus.channel-slack");
        Directory.CreateDirectory(slkDir);

        var srcDir = ResolveBuiltinSourceDir("octopus.channel-slack");
        File.Copy(Path.Combine(srcDir, "main.js"), Path.Combine(slkDir, "main.js"), overwrite: true);
        var manifestJson = File.ReadAllText(Path.Combine(srcDir, "plugin.json"))
            .Replace("\"slack.com\"", "\"slack.com\", \"localhost\"")
            .Replace("\"*.slack.com\"", "\"*.slack.com\", \"localhost\"")
            .Replace("\"minIntervalMs\": 600", "\"minIntervalMs\": 50")
            .Replace("\"groupMinIntervalMs\": 1000", "\"groupMinIntervalMs\": 200");
        File.WriteAllText(Path.Combine(slkDir, "plugin.json"), manifestJson);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var threadTs = $"{nowSec}.000100";
        var msgTs = $"{nowSec}.000200";

        var bot = bots.CreateBot(new NewBotRequest("SlackBot", "claude", "#4a154b", null, null));
        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-slack/slack",
            DisplayName = "Slack Ops",
            Enabled = true,
            WebhookEnabled = false,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess
            {
                Owners = [new ChannelIdentity { Id = "U_ALICE", Name = "Alice" }],
                AllowedGroups = [$"thread:C_DEV:{threadTs}"],
                GroupPolicy = ChannelGroupPolicies.All,
            },
            Settings = new Dictionary<string, JsonElement>
            {
                ["apiBaseUrl"] = JsonSerializer.SerializeToElement(server.BaseUrl),
            },
        };
        bots.MutateChannels(bot.Id, list => { list.Add(binding); return true; });

        var pluginPaths = new PluginPaths(paths);
        var pluginState = new MemoryPluginStateStore();
        SemanticVersion.TryParse("1.0.0", out var ver);
        var hostInfo = PluginHostInfo.Current(ver);
        var catalog = new PluginCatalog(pluginPaths, pluginState, hostInfo, new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
        var channelsModule = new ChannelsModule();
        var mediaModule = new MediaModule(channelsModule);
        await using var plugins = new PluginManager(
            catalog, pluginState, new JauntPluginRuntimeFactory(),
            [new EnvModule(hostInfo, settings), new StorageModule(), new NetModule(), new SocketModule(), channelsModule, mediaModule, new CryptoModule()],
            pluginPaths);
        await plugins.StartAsync();

        await using var runtime = new BotChannelRuntime(bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null);
        await runtime.SaveCredentialsAsync(binding.Id, new Dictionary<string, string>
        {
            ["appToken"] = "xapp-test-1",
            ["botToken"] = "xoxb-test-1",
        }, ct);

        var target = new FakeTurnTarget("chat-slk-1");
        runtime.TargetResolverOverride = (_, _) => target;
        target.OnDeliver = async (t, _, opId) =>
        {
            t.EmitStart(opId);
            t.EmitStream(opId, "Hello ");
            await Task.Delay(320);
            t.EmitStream(opId, "Hello **Slack**!");
            await Task.Delay(250);
            t.EmitFinish(opId, "Hello **Slack**!");
        };

        await runtime.StartAsync(ct);
        await server.WaitWsReadyAsync(ct);
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Online);

        // 1. Webhook gate: disabled by default -> 403; enabled -> url_verification challenge succeeds
        var blocked = await runtime.HandleWebhookAsync(binding.Id, "POST", null, "{\"type\":\"url_verification\",\"challenge\":\"ch_1\"}", ct);
        Assert.Equal(403, blocked.StatusCode);

        bots.MutateChannels(bot.Id, list => { list.Single(c => c.Id == binding.Id).WebhookEnabled = true; return true; });
        var allowed = await runtime.HandleWebhookAsync(binding.Id, "POST", null, "{\"type\":\"url_verification\",\"challenge\":\"ch_1\"}", ct);
        Assert.Equal(200, allowed.StatusCode);
        Assert.Contains("ch_1", allowed.Body);

        // 2. Push thread message -> verifies chat.startStream + chat.appendStream (delta!) + chat.stopStream
        await server.PushEnvelopeAsync(new JsonObject
        {
            ["envelope_id"] = "env_slk_1",
            ["type"] = "events_api",
            ["payload"] = new JsonObject
            {
                ["event"] = new JsonObject
                {
                    ["type"] = "app_mention",
                    ["channel"] = "C_DEV",
                    ["thread_ts"] = threadTs,
                    ["ts"] = msgTs,
                    ["user"] = "U_ALICE",
                    ["text"] = "<@U_BOT> run diagnostics",
                },
            },
        }, ct);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!server.Calls.Any(c => c.Path == "/api/chat.stopStream") && sw.ElapsedMilliseconds < 10000)
        {
            await Task.Delay(40, ct);
        }
        var callDump = string.Join(", ", server.Calls.Select(c => $"{c.Path}:{c.Body}"));
        Assert.True(
            server.Calls.Any(c => c.Path == "/api/chat.stopStream"),
            $"Expected /api/chat.stopStream. Status={runtime.GetStatus(binding.Id).State}/{runtime.GetStatus(binding.Id).Detail}, Delivered={target.Delivered.Count}, WsAcks={server.WsAcks.Count}, Calls=[{callDump}]");
        Assert.Contains(server.WsAcks, a => a.Contains("env_slk_1"));
        Assert.Contains(server.Calls, c => c.Path == "/api/chat.startStream");
        Assert.Contains(server.Calls, c => c.Path == "/api/chat.appendStream" && c.Body.Contains("*Slack*!"));
    }

    // =========================================================================
    // 4. Discord Gateway v10 & QQ Bot Gateway E2E
    // =========================================================================

    private sealed class MockGatewayServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Func<string, string, JsonObject> _httpHandler;
        private readonly Func<WebSocket, CancellationToken, Task> _wsHandler;

        public string BaseUrl { get; }
        public string WsUrl { get; }
        public ConcurrentQueue<(string Method, string Path, string Body)> Calls { get; } = new();

        public MockGatewayServer(Func<string, string, JsonObject> httpHandler, Func<WebSocket, CancellationToken, Task> wsHandler)
        {
            _httpHandler = httpHandler;
            _wsHandler = wsHandler;
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            WsUrl = $"ws://localhost:{port}/gw";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path.TrimEnd('/') == "/gw" && ctx.Request.IsWebSocketRequest)
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                try { await _wsHandler(wsCtx.WebSocket, _cts.Token); } catch { }
                return;
            }
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await sr.ReadToEndAsync();
            Calls.Enqueue((ctx.Request.HttpMethod, path, body));
            var resp = _httpHandler(ctx.Request.HttpMethod, path);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(resp.ToJsonString()));
            ctx.Response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task DiscordAndQqBotPlugins_EndToEnd_GatewayHandshakeAndReplyDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var discordWsUrl = "";
        await using var discordServer = new MockGatewayServer(
            (method, path) => path switch
            {
                "/api/v10/users/@me" => new JsonObject { ["id"] = "D_BOT", ["username"] = "OctoDiscord" },
                "/api/v10/gateway/bot" => new JsonObject { ["url"] = discordWsUrl },
                _ => new JsonObject { ["id"] = "d_msg_out_1" },
            },
            async (ws, token) =>
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"op\":10,\"d\":{\"heartbeat_interval\":60000}}"), WebSocketMessageType.Text, true, token);
                var buf = new byte[16 * 1024];
                _ = await ws.ReceiveAsync(buf, token); // Identify op:2
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"op\":0,\"s\":1,\"t\":\"READY\",\"d\":{\"user\":{\"id\":\"D_BOT\"}}}"), WebSocketMessageType.Text, true, token);
                await Task.Delay(80, token);
                var msg = "{\"op\":0,\"s\":2,\"t\":\"MESSAGE_CREATE\",\"d\":{\"id\":\"dm_1\",\"channel_id\":\"ch_dm_1\",\"author\":{\"id\":\"u_d1\",\"username\":\"Bob\"},\"content\":\"hi discord\"}}";
                await ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, token);
                await Task.Delay(5000, token);
            });
        discordWsUrl = discordServer.WsUrl;

        var qqWsUrl = "";
        await using var qqServer = new MockGatewayServer(
            (method, path) => path switch
            {
                "/app/getAppAccessToken" => new JsonObject { ["access_token"] = "qq_tok_1", ["expires_in"] = 7200 },
                "/gateway" => new JsonObject { ["url"] = qqWsUrl },
                _ => new JsonObject { ["id"] = "qq_out_1" },
            },
            async (ws, token) =>
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"op\":10,\"d\":{\"heartbeat_interval\":60000}}"), WebSocketMessageType.Text, true, token);
                var buf = new byte[16 * 1024];
                _ = await ws.ReceiveAsync(buf, token); // Identify op:2
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"op\":0,\"s\":1,\"t\":\"READY\",\"d\":{}}"), WebSocketMessageType.Text, true, token);
                await Task.Delay(80, token);
                var msg = "{\"op\":0,\"s\":2,\"t\":\"C2C_MESSAGE_CREATE\",\"d\":{\"id\":\"qq_in_1\",\"author\":{\"user_openid\":\"openid_1\"},\"content\":\"hi qq\"}}";
                await ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, token);
                await Task.Delay(5000, token);
            });
        qqWsUrl = qqServer.WsUrl;

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin-dqq");
        foreach (var pid in new[] { "octopus.channel-discord", "octopus.channel-qqbot" })
        {
            var dst = Path.Combine(builtinRoot, pid);
            Directory.CreateDirectory(dst);
            var src = ResolveBuiltinSourceDir(pid);
            File.Copy(Path.Combine(src, "main.js"), Path.Combine(dst, "main.js"), overwrite: true);
            var mf = File.ReadAllText(Path.Combine(src, "plugin.json"))
                .Replace("\"discord.com\"", "\"discord.com\", \"localhost\"")
                .Replace("\"gateway.discord.gg\"", "\"gateway.discord.gg\", \"localhost\"")
                .Replace("\"bots.qq.com\"", "\"bots.qq.com\", \"localhost\"")
                .Replace("\"api.sgroup.qq.com\"", "\"api.sgroup.qq.com\", \"localhost\"")
                .Replace("\"minIntervalMs\": 1200", "\"minIntervalMs\": 50")
                .Replace("\"minIntervalMs\": 800", "\"minIntervalMs\": 50");
            File.WriteAllText(Path.Combine(dst, "plugin.json"), mf);
        }

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("MultiBot", "claude", "#5865f2", null, null));
        var discordBinding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-discord/discord",
            DisplayName = "Discord",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess { Owners = [new ChannelIdentity { Id = "u_d1", Name = "Bob" }] },
            Settings = new Dictionary<string, JsonElement> { ["apiBaseUrl"] = JsonSerializer.SerializeToElement(discordServer.BaseUrl) },
        };
        var qqBinding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-qqbot/qqbot",
            DisplayName = "QQ",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess { Owners = [new ChannelIdentity { Id = "openid_1", Name = "User1" }] },
            Settings = new Dictionary<string, JsonElement>
            {
                ["apiBaseUrl"] = JsonSerializer.SerializeToElement(qqServer.BaseUrl),
                ["tokenBaseUrl"] = JsonSerializer.SerializeToElement(qqServer.BaseUrl),
            },
        };
        bots.MutateChannels(bot.Id, list => { list.Add(discordBinding); list.Add(qqBinding); return true; });

        var pluginPaths = new PluginPaths(paths);
        var pluginState = new MemoryPluginStateStore();
        SemanticVersion.TryParse("1.0.0", out var ver);
        var hostInfo = PluginHostInfo.Current(ver);
        var catalog = new PluginCatalog(pluginPaths, pluginState, hostInfo, new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
        var channelsModule = new ChannelsModule();
        var mediaModule = new MediaModule(channelsModule);
        await using var plugins = new PluginManager(
            catalog, pluginState, new JauntPluginRuntimeFactory(),
            [new EnvModule(hostInfo, settings), new StorageModule(), new NetModule(), new SocketModule(), channelsModule, mediaModule, new CryptoModule()],
            pluginPaths);
        await plugins.StartAsync();

        await using var runtime = new BotChannelRuntime(bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null);
        await runtime.SaveCredentialsAsync(discordBinding.Id, new Dictionary<string, string> { ["token"] = "disc_tok_1" }, ct);
        await runtime.SaveCredentialsAsync(qqBinding.Id, new Dictionary<string, string> { ["appId"] = "102000", ["clientSecret"] = "qq_sec" }, ct);

        var target = new FakeTurnTarget("chat-dqq-1");
        runtime.TargetResolverOverride = (_, _) => target;
        target.OnDeliver = async (t, prompt, opId) =>
        {
            t.EmitStart(opId);
            t.EmitStream(opId, "Streaming...");
            await Task.Delay(250);
            t.EmitFinish(opId, prompt.Contains("discord") ? "Hello Discord!" : "Hello QQ!");
        };

        await runtime.StartAsync(ct);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!(discordServer.Calls.Any(c => c.Path.Contains("/messages") && c.Body.Contains("Hello Discord!"))
            && qqServer.Calls.Any(c => c.Path.Contains("/v2/users/openid_1/messages") && c.Body.Contains("\"state\":10") && c.Body.Contains("qq_in_1")))
            && sw.ElapsedMilliseconds < 10000)
        {
            await Task.Delay(40, ct);
        }
        var discDump = string.Join(", ", discordServer.Calls.Select(c => $"{c.Method} {c.Path}:{c.Body}"));
        var qqDump = string.Join(", ", qqServer.Calls.Select(c => $"{c.Method} {c.Path}:{c.Body}"));
        Assert.True(
            discordServer.Calls.Any(c => c.Path.Contains("/messages") && c.Body.Contains("Hello Discord!")),
            $"Discord failed. Status={runtime.GetStatus(discordBinding.Id).State}/{runtime.GetStatus(discordBinding.Id).Detail}, Calls=[{discDump}]");
        Assert.True(
            qqServer.Calls.Any(c => c.Path.Contains("/v2/users/openid_1/messages") && c.Body.Contains("\"state\":10") && c.Body.Contains("qq_in_1")),
            $"QQ failed. Status={runtime.GetStatus(qqBinding.Id).State}/{runtime.GetStatus(qqBinding.Id).Detail}, Calls=[{qqDump}]");
    }
}
