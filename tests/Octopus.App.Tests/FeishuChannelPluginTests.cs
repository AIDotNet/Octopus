using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Common;
using Octopus.Core.Agents;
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

public sealed class FeishuChannelPluginTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octo-fs-test-").FullName;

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

    /// <summary>Minimal C# protobuf helper matching pbbp2.Frame for local WebSocket test server.</summary>
    private static class MiniProto
    {
        public static byte[] EncodeFrame(ulong seqId, ulong logId, int service, int method, (string Key, string Value)[] headers, byte[] payload)
        {
            using var ms = new MemoryStream();
            WriteVarintField(ms, 1, seqId);
            WriteVarintField(ms, 2, logId);
            if (service != 0) WriteVarintField(ms, 3, (ulong)service);
            if (method != 0) WriteVarintField(ms, 4, (ulong)method);
            foreach (var (k, v) in headers)
            {
                using var hm = new MemoryStream();
                WriteBytesField(hm, 1, Encoding.UTF8.GetBytes(k));
                WriteBytesField(hm, 2, Encoding.UTF8.GetBytes(v));
                WriteBytesField(ms, 5, hm.ToArray());
            }
            WriteBytesField(ms, 8, payload);
            return ms.ToArray();
        }

        public static (ulong SeqId, ulong LogId, int Method, Dictionary<string, string> Headers, string PayloadText) DecodeFrame(byte[] data)
        {
            var pos = 0;
            ulong seqId = 0, logId = 0;
            var method = 0;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var payload = "";
            while (pos < data.Length)
            {
                var tag = (int)ReadVarint(data, ref pos);
                var field = tag >> 3;
                var wire = tag & 7;
                if (wire == 0)
                {
                    var v = ReadVarint(data, ref pos);
                    if (field == 1) seqId = v;
                    else if (field == 2) logId = v;
                    else if (field == 4) method = (int)v;
                }
                else if (wire == 2)
                {
                    var len = (int)ReadVarint(data, ref pos);
                    var slice = data.AsSpan(pos, len);
                    pos += len;
                    if (field == 5)
                    {
                        var hp = 0;
                        string hk = "", hv = "";
                        var hb = slice.ToArray();
                        while (hp < hb.Length)
                        {
                            var ht = (int)ReadVarint(hb, ref hp);
                            var hf = ht >> 3;
                            var hl = (int)ReadVarint(hb, ref hp);
                            var hs = Encoding.UTF8.GetString(hb, hp, hl);
                            hp += hl;
                            if (hf == 1) hk = hs;
                            else if (hf == 2) hv = hs;
                        }
                        if (!string.IsNullOrEmpty(hk)) headers[hk] = hv;
                    }
                    else if (field == 8)
                    {
                        payload = Encoding.UTF8.GetString(slice);
                    }
                }
            }
            return (seqId, logId, method, headers, payload);
        }

        private static void WriteVarintField(Stream s, int field, ulong val)
        {
            WriteVarint(s, (ulong)((field << 3) | 0));
            WriteVarint(s, val);
        }

        private static void WriteBytesField(Stream s, int field, byte[] bytes)
        {
            WriteVarint(s, (ulong)((field << 3) | 2));
            WriteVarint(s, (ulong)bytes.Length);
            s.Write(bytes, 0, bytes.Length);
        }

        private static void WriteVarint(Stream s, ulong v)
        {
            while (v >= 0x80)
            {
                s.WriteByte((byte)((v & 0x7f) | 0x80));
                v >>= 7;
            }
            s.WriteByte((byte)v);
        }

        private static ulong ReadVarint(byte[] data, ref int pos)
        {
            ulong res = 0;
            var shift = 0;
            while (pos < data.Length)
            {
                var b = data[pos++];
                res |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return res;
                shift += 7;
            }
            return res;
        }
    }

    private sealed class MockFeishuServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private WebSocket? _activeSocket;
        private readonly TaskCompletionSource _wsConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _nextCard;
        private int _nextMsg;
        private int _nextFile;

        public string BaseUrl { get; }
        public string WsUrl { get; }
        public ConcurrentQueue<(string Method, string Path, JsonObject? Body, string RawBody)> ApiCalls { get; } = new();
        public ConcurrentQueue<(ulong SeqId, ulong LogId, Dictionary<string, string> Headers, string PayloadText)> AckFrames { get; } = new();
        public Dictionary<string, byte[]> Resources { get; } = new(StringComparer.Ordinal);
        public int FailNextCardUpdateWith200850Count { get; set; }
        public int FailNextCardCreateWith99991663Count { get; set; }
        public int TokenIssueCount => _tokenIssueCount;
        private int _tokenIssueCount;

        public MockFeishuServer()
        {
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            WsUrl = $"ws://localhost:{port}/ws?service_id=42";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(() => ServeAsync(_cts.Token));
        }

        public Task WaitSocketConnectedAsync(CancellationToken ct) => _wsConnected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        public async Task PushEventAsync(ulong seqId, ulong logId, JsonObject eventEnvelope, CancellationToken ct)
        {
            await WaitSocketConnectedAsync(ct);
            var payload = Encoding.UTF8.GetBytes(eventEnvelope.ToJsonString());
            var frame = MiniProto.EncodeFrame(seqId, logId, service: 42, method: 1, [
                ("type", "event"),
                ("message_id", $"evt_{seqId}"),
            ], payload);
            await _activeSocket!.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
        }

        public async Task PushFragmentedEventAsync(ulong baseSeqId, string messageId, JsonObject eventEnvelope, CancellationToken ct)
        {
            await WaitSocketConnectedAsync(ct);
            var payload = Encoding.UTF8.GetBytes(eventEnvelope.ToJsonString());
            var mid = payload.Length / 2;
            var part0 = payload[..mid];
            var part1 = payload[mid..];
            var f0 = MiniProto.EncodeFrame(baseSeqId, baseSeqId + 100, service: 42, method: 1, [
                ("type", "event"),
                ("message_id", messageId),
                ("sum", "2"),
                ("seq", "0"),
            ], part0);
            var f1 = MiniProto.EncodeFrame(baseSeqId + 1, baseSeqId + 101, service: 42, method: 1, [
                ("type", "event"),
                ("message_id", messageId),
                ("sum", "2"),
                ("seq", "1"),
            ], part1);
            await _activeSocket!.SendAsync(f0, WebSocketMessageType.Binary, true, ct);
            await _activeSocket!.SendAsync(f1, WebSocketMessageType.Binary, true, ct);
        }

        public async Task PushRawDataFrameAsync(ulong seqId, byte[] rawPayload, CancellationToken ct)
        {
            await WaitSocketConnectedAsync(ct);
            var frame = MiniProto.EncodeFrame(seqId, seqId + 100, service: 42, method: 1, [
                ("type", "event"),
                ("message_id", $"raw_{seqId}"),
            ], rawPayload);
            await _activeSocket!.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
        }

        private static int GetFreePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            return ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        private async Task ServeAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().WaitAsync(ct); }
                catch { break; }
                _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                if (ctx.Request.IsWebSocketRequest)
                {
                    var wsCtx = await ctx.AcceptWebSocketAsync(null);
                    _activeSocket = wsCtx.WebSocket;
                    _wsConnected.TrySetResult();
                    var buf = new byte[64 * 1024];
                    while (_activeSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        var r = await _activeSocket.ReceiveAsync(buf, ct);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        if (r.MessageType == WebSocketMessageType.Binary && r.Count > 0)
                        {
                            var slice = buf[..r.Count];
                            var decoded = MiniProto.DecodeFrame(slice);
                            if (decoded.Method == 1)
                            {
                                AckFrames.Enqueue((decoded.SeqId, decoded.LogId, decoded.Headers, decoded.PayloadText));
                            }
                        }
                    }
                    return;
                }

                var path = ctx.Request.Url?.AbsolutePath ?? "";
                var httpMethod = ctx.Request.HttpMethod;

                if (httpMethod == "GET" && path.Contains("/resources/", StringComparison.Ordinal))
                {
                    var key = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                    if (Resources.TryGetValue(key, out var data))
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/octet-stream";
                        await ctx.Response.OutputStream.WriteAsync(data, ct);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                    return;
                }

                string rawBody;
                using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    rawBody = await sr.ReadToEndAsync(ct);
                }
                JsonObject? bodyObj = null;
                if (!string.IsNullOrWhiteSpace(rawBody) && rawBody.TrimStart().StartsWith('{'))
                {
                    try { bodyObj = JsonNode.Parse(rawBody) as JsonObject; } catch { }
                }
                ApiCalls.Enqueue((httpMethod, path, bodyObj, rawBody));

                if (path == "/open-apis/auth/v3/tenant_access_token/internal")
                {
                    var n = Interlocked.Increment(ref _tokenIssueCount);
                    await WriteJsonAsync(ctx, 200, $"{{\"code\":0,\"msg\":\"ok\",\"tenant_access_token\":\"t-fake-token-{n}\",\"expire\":7200}}", ct);
                    return;
                }
                if (path == "/open-apis/bot/v3/info/")
                {
                    await WriteJsonAsync(ctx, 200, """{"code":0,"bot":{"app_name":"FeishuOpsBot","open_id":"ou_bot_999"}}""", ct);
                    return;
                }
                if (path == "/callback/ws/endpoint")
                {
                    var resp = new JsonObject
                    {
                        ["code"] = 0,
                        ["data"] = new JsonObject
                        {
                            ["URL"] = WsUrl,
                            ["ClientConfig"] = new JsonObject { ["PingInterval"] = 60 },
                        },
                    };
                    await WriteJsonAsync(ctx, 200, resp.ToJsonString(), ct);
                    return;
                }
                if (httpMethod == "POST" && path == "/open-apis/cardkit/v1/cards")
                {
                    if (FailNextCardCreateWith99991663Count > 0)
                    {
                        FailNextCardCreateWith99991663Count--;
                        await WriteJsonAsync(ctx, 401, """{"code":99991663,"msg":"Invalid access token for authorization"}""", ct);
                        return;
                    }
                    var cardId = $"card_{Interlocked.Increment(ref _nextCard)}";
                    await WriteJsonAsync(ctx, 200, $"{{\"code\":0,\"data\":{{\"card_id\":\"{cardId}\"}}}}", ct);
                    return;
                }
                if (httpMethod == "PUT" && path.Contains("/open-apis/cardkit/v1/cards/", StringComparison.Ordinal))
                {
                    if (FailNextCardUpdateWith200850Count > 0)
                    {
                        FailNextCardUpdateWith200850Count--;
                        await WriteJsonAsync(ctx, 400, """{"code":200850,"msg":"streaming timeout"}""", ct);
                        return;
                    }
                    await WriteJsonAsync(ctx, 200, """{"code":0,"data":{}}""", ct);
                    return;
                }
                if (httpMethod == "PATCH" && path.Contains("/open-apis/cardkit/v1/cards/", StringComparison.Ordinal))
                {
                    await WriteJsonAsync(ctx, 200, """{"code":0,"data":{}}""", ct);
                    return;
                }
                if (httpMethod == "POST" && path == "/open-apis/im/v1/files")
                {
                    var fk = $"file_v2_{Interlocked.Increment(ref _nextFile)}";
                    await WriteJsonAsync(ctx, 200, $"{{\"code\":0,\"data\":{{\"file_key\":\"{fk}\"}}}}", ct);
                    return;
                }
                if (httpMethod == "POST" && path.StartsWith("/open-apis/im/v1/messages", StringComparison.Ordinal))
                {
                    var mid = $"om_{Interlocked.Increment(ref _nextMsg)}";
                    await WriteJsonAsync(ctx, 200, $"{{\"code\":0,\"data\":{{\"message_id\":\"{mid}\"}}}}", ct);
                    return;
                }
                await WriteJsonAsync(ctx, 200, """{"code":0,"data":{}}""", ct);
            }
            catch
            {
                try { ctx.Response.Close(); } catch { }
            }
        }

        private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, string json, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            ctx.Response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _activeSocket?.Abort(); } catch { }
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    private static string ResolveBuiltinFeishuSourceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.App", "BuiltinPlugins", "octopus.channel-feishu");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/Octopus.App/BuiltinPlugins/octopus.channel-feishu");
    }

    [Fact]
    public void BuiltinFeishuManifest_ParsesWithZeroErrorsAndWarnings()
    {
        var srcDir = ResolveBuiltinFeishuSourceDir();
        var read = PluginManifestReader.ReadPackage(srcDir, PluginSource.Builtin, requireDirectoryName: true);
        Assert.NotNull(read.Manifest);
        Assert.Empty(read.Issues);
        Assert.Equal("octopus.channel-feishu", read.Manifest!.Id);
        var ch = Assert.Single(read.Manifest.Contributes.Channels);
        Assert.Equal("feishu", ch.Id);
        Assert.Equal("socket", ch.Capabilities.Ingress);
        Assert.Equal("native", ch.Capabilities.Streaming.Mode);
        Assert.Equal("lark-md", ch.Capabilities.Text.Format);
        Assert.Equal(3000, ch.Capabilities.AckDeadlineMs);
        Assert.Equal(540, ch.Capabilities.Streaming.MaxDurationSec);
    }

    [Fact]
    public async Task FeishuPlugin_EndToEnd_VerifyProtobufAckCardKitStreaming200850RotationButtonsMentionAndFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new MockFeishuServer();
        server.Resources["file_in_1"] = Encoding.UTF8.GetBytes("feishu attachment payload");

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin");
        var fsDir = Path.Combine(builtinRoot, "octopus.channel-feishu");
        Directory.CreateDirectory(fsDir);

        // Copy real built-in main.js + protobuf.js verbatim; only allow localhost in test manifest for local mock server.
        var srcDir = ResolveBuiltinFeishuSourceDir();
        File.Copy(Path.Combine(srcDir, "main.js"), Path.Combine(fsDir, "main.js"), overwrite: true);
        File.Copy(Path.Combine(srcDir, "protobuf.js"), Path.Combine(fsDir, "protobuf.js"), overwrite: true);
        var manifestJson = File.ReadAllText(Path.Combine(srcDir, "plugin.json"))
            .Replace("\"open.feishu.cn\"", "\"open.feishu.cn\", \"localhost\"")
            .Replace("\"*.feishu.cn\"", "\"*.feishu.cn\", \"localhost\"")
            .Replace("\"minIntervalMs\": 800", "\"minIntervalMs\": 50")
            .Replace("\"groupMinIntervalMs\": 1000", "\"groupMinIntervalMs\": 50");
        File.WriteAllText(Path.Combine(fsDir, "plugin.json"), manifestJson);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("FeishuBot", "claude", "#3b82f6", null, "Feishu test bot"));
        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-feishu/feishu",
            DisplayName = "Feishu Ops",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess
            {
                Owners = [new ChannelIdentity { Id = "ou_owner_1", Name = "Alice" }],
                AllowedGroups = ["group:oc_grp_1"],
                GroupPolicy = ChannelGroupPolicies.Mention,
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
            catalog,
            pluginState,
            new JauntPluginRuntimeFactory(),
            [new EnvModule(hostInfo, settings), new StorageModule(), new NetModule(), new SocketModule(), channelsModule, mediaModule, new CryptoModule()],
            pluginPaths);
        await plugins.StartAsync();

        await using var runtime = new BotChannelRuntime(bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null);
        await runtime.SaveCredentialsAsync(binding.Id, new Dictionary<string, string>
        {
            ["appId"] = "cli_test_app",
            ["appSecret"] = "sec_test_123",
        }, ct);

        // 1. Verify credentials
        var verify = await runtime.VerifyCredentialsAsync("octopus.channel-feishu/feishu", new JsonObject
        {
            ["appId"] = "cli_test_app",
            ["appSecret"] = "sec_test_123",
            ["settings"] = new JsonObject { ["apiBaseUrl"] = server.BaseUrl },
        }, ct);
        Assert.True(verify["ok"]?.GetValue<bool>() == true);
        Assert.Equal("FeishuOpsBot", verify["displayName"]?.GetValue<string>());

        var targets = new ConcurrentDictionary<string, FakeTurnTarget>(StringComparer.Ordinal);
        FakeTurnTarget? dmTarget = null;
        var approvalResolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TargetResolverOverride = (_, chatId) => targets.GetOrAdd(chatId, id =>
        {
            var t = new FakeTurnTarget(id);
            t.OnDeliver = async (target, prompt, opId) =>
            {
                if (prompt.Contains("hello feishu"))
                {
                    dmTarget = target;
                    target.EmitStart(opId);
                    target.EmitStream(opId, "Step 1");
                    // Wait until stream.begin completes both POST /cardkit/v1/cards and POST /im/v1/messages
                    await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "POST" && c.Path.Contains("/im/v1/messages") && c.RawBody.Contains("card_1")), 10000, ct);
                    await Task.Delay(150, ct);
                    // Trigger 200850 streaming timeout on next update to verify clean rotation to card #2
                    server.FailNextCardUpdateWith200850Count = 1;
                    target.EmitStream(opId, "Step 1 and Step 2");
                    await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "PUT" && c.Path.Contains("/elements/md_content")), 10000, ct);
                    await Task.Delay(150, ct);
                    target.EmitStream(opId, "Step 1 and Step 2 and Step 3");
                    await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "POST" && c.Path.Contains("/im/v1/messages") && c.RawBody.Contains("card_2")), 10000, ct);
                    await Task.Delay(150, ct);
                    target.EmitApproval(new AgentGuiPendingApproval(
                        "ap_fs_1",
                        target.ItemId,
                        "Restart worker",
                        "systemctl restart worker",
                        null,
                        [new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" }],
                        opt => approvalResolved.TrySetResult(opt)));
                    await approvalResolved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    target.EmitFinish(opId, "All **complete**!");
                }
                else if (prompt.Contains("group question"))
                {
                    target.EmitStart(opId);
                    target.EmitStream(opId, "Group native card stream");
                    await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "POST" && c.Path == "/open-apis/cardkit/v1/cards" && c.RawBody.Contains("Group native card stream")), 10000, ct);
                    await Task.Delay(120, ct);
                    // Emit a multi-chunk final reply (> 4096 chars) to verify CardKit stream.end STILL closes streaming_mode=false!
                    var longFinal = string.Join("\n\n", Enumerable.Range(1, 90).Select(i => $"Paragraph {i}: " + new string('x', 60)));
                    target.EmitFinish(opId, longFinal);
                }
                else if (prompt.Contains("notes.txt"))
                {
                    target.EmitStart(opId);
                }
            };
            return t;
        });

        await runtime.StartAsync(ct);
        await server.WaitSocketConnectedAsync(ct);
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Online, 5000, ct);

        // 2. Push DM event via fragmented protobuf WebSocket frames (sum=2, seq=0/1) + 99991663 auto token refresh!
        var tokensBefore = server.TokenIssueCount;
        server.FailNextCardCreateWith99991663Count = 1;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        await server.PushFragmentedEventAsync(baseSeqId: 11, messageId: "frag_msg_1", new JsonObject
        {
            ["header"] = new JsonObject { ["event_type"] = "im.message.receive_v1" },
            ["event"] = new JsonObject
            {
                ["sender"] = new JsonObject
                {
                    ["sender_type"] = "user",
                    ["sender_id"] = new JsonObject { ["open_id"] = "ou_owner_1" },
                },
                ["message"] = new JsonObject
                {
                    ["message_id"] = "om_in_1",
                    ["chat_id"] = "oc_dm_1",
                    ["chat_type"] = "p2p",
                    ["message_type"] = "text",
                    ["content"] = """{"text":"hello feishu"}""",
                    ["create_time"] = nowMs,
                },
            },
        }, ct);

        // Verify malformed payload does NOT swallow error as 200 ACK (returns 500 instead).
        await server.PushRawDataFrameAsync(seqId: 99, Encoding.UTF8.GetBytes("{malformed-json"), ct);
        await WaitUntilAsync(() => server.AckFrames.Any(a => a.SeqId == 99 && a.PayloadText.Contains("500")), 5000, ct);

        // Verify immediate protobuf ACK frames for both fragments
        await WaitUntilAsync(() => server.AckFrames.Any(a => a.SeqId == 11 && a.PayloadText.Contains("200")), 5000, ct);
        await WaitUntilAsync(() => server.AckFrames.Any(a => a.SeqId == 12 && a.PayloadText.Contains("200")), 5000, ct);
        Assert.Contains(server.AckFrames, a => a.SeqId == 12 && a.Headers.ContainsKey("biz_rt"));

        // Wait for token auto-refresh on 99991663 + 2 cards created (card_1 rotated after 200850 -> card_2) + update_multi:true
        await WaitUntilAsync(() => server.TokenIssueCount > tokensBefore, 10000, ct);
        await WaitUntilAsync(() => server.ApiCalls.Count(c => c.Method == "POST" && c.Path == "/open-apis/cardkit/v1/cards") >= 3, 10000, ct);
        Assert.Contains(server.ApiCalls, c => c.Method == "POST" && c.Path == "/open-apis/cardkit/v1/cards" && c.RawBody.Contains("update_multi"));
        await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "POST" && c.Path.Contains("/im/v1/messages") && c.RawBody.Contains("callback_data")), 10000, ct);

        // Extract callback_data from approval card and push card.action.trigger event
        var approvalCall = server.ApiCalls.First(c => c.Method == "POST" && c.Path.Contains("/im/v1/messages") && c.RawBody.Contains("callback_data"));
        var cardContentStr = approvalCall.Body!["content"]!.GetValue<string>();
        var cardNode = JsonNode.Parse(cardContentStr)!;
        var cbData = cardNode["body"]!["elements"]![1]!["columns"]![0]!["elements"]![0]!["behaviors"]![0]!["value"]!["callback_data"]!.GetValue<string>();

        await server.PushEventAsync(seqId: 21, logId: 23, new JsonObject
        {
            ["header"] = new JsonObject { ["event_type"] = "card.action.trigger" },
            ["event"] = new JsonObject
            {
                ["operator"] = new JsonObject { ["open_id"] = "ou_owner_1" },
                ["context"] = new JsonObject { ["open_chat_id"] = "oc_dm_1" },
                ["action"] = new JsonObject
                {
                    ["value"] = new JsonObject { ["callback_data"] = cbData },
                },
            },
        }, ct);

        Assert.Equal("allow_once", await approvalResolved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "PATCH" && c.Path.Contains("/cardkit/v1/cards/") && c.RawBody.Contains("streaming_mode")), 5000, ct);

        // Verify strictly increasing sequence numbers per card on CardKit PUT/PATCH calls
        var seqsByCard = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var call in server.ApiCalls.Where(c => c.Path.StartsWith("/open-apis/cardkit/v1/cards/card_", StringComparison.Ordinal) && c.Body?["sequence"] is not null))
        {
            var cardId = call.Path.Split('/')[5];
            if (!seqsByCard.TryGetValue(cardId, out var list)) { list = []; seqsByCard[cardId] = list; }
            list.Add(call.Body!["sequence"]!.GetValue<int>());
        }
        Assert.NotEmpty(seqsByCard);
        foreach (var (_, seqs) in seqsByCard)
        {
            for (var i = 1; i < seqs.Count; i++) Assert.True(seqs[i] > seqs[i - 1], "CardKit sequence must strictly increase.");
        }

        // 3. Inbound file download via /resources/ + Outbound file upload via /open-apis/im/v1/files
        await server.PushEventAsync(seqId: 13, logId: 24, new JsonObject
        {
            ["header"] = new JsonObject { ["event_type"] = "im.message.receive_v1" },
            ["event"] = new JsonObject
            {
                ["sender"] = new JsonObject { ["sender_type"] = "user", ["sender_id"] = new JsonObject { ["open_id"] = "ou_owner_1" } },
                ["message"] = new JsonObject
                {
                    ["message_id"] = "om_in_file",
                    ["chat_id"] = "oc_dm_1",
                    ["chat_type"] = "p2p",
                    ["message_type"] = "file",
                    ["content"] = """{"file_key":"file_in_1","file_name":"notes.txt"}""",
                    ["create_time"] = nowMs,
                },
            },
        }, ct);
        await WaitUntilAsync(() => dmTarget!.Delivered.Any(d => d.Attachments.Count == 1 && File.Exists(d.Attachments[0])), 5000, ct);
        await WaitUntilAsync(() => runtime.TurnBridge.TryGetActiveOriginForChat(dmTarget!.ItemId, out _), 3000, ct);

        var outFile = Path.Combine(home.EnsureHome(bot), "summary.txt");
        File.WriteAllText(outFile, "feishu outbound file");
        var (fileOk, fileMsg) = await runtime.SendFileFromAgentAsync(dmTarget!.ItemId, "summary.txt", null, ct);
        Assert.True(fileOk, fileMsg);
        Assert.Contains(server.ApiCalls, c => c.Method == "POST" && c.Path == "/open-apis/im/v1/files" && c.RawBody.Contains("feishu outbound file"));

        // 4. Group @mention policy & native CardKit streaming NOT degraded in groups
        var cardsBeforeGroup = server.ApiCalls.Count(c => c.Method == "POST" && c.Path == "/open-apis/cardkit/v1/cards");
        await server.PushEventAsync(seqId: 14, logId: 25, new JsonObject
        {
            ["header"] = new JsonObject { ["event_type"] = "im.message.receive_v1" },
            ["event"] = new JsonObject
            {
                ["sender"] = new JsonObject { ["sender_type"] = "user", ["sender_id"] = new JsonObject { ["open_id"] = "ou_owner_1" } },
                ["message"] = new JsonObject
                {
                    ["message_id"] = "om_grp_nomention",
                    ["chat_id"] = "oc_grp_1",
                    ["chat_type"] = "group",
                    ["message_type"] = "text",
                    ["content"] = """{"text":"chatter without mention"}""",
                    ["create_time"] = nowMs,
                },
            },
        }, ct);
        var patchesBeforeGroup = server.ApiCalls.Count(c => c.Method == "PATCH" && c.Path.Contains("/cardkit/v1/cards/") && c.RawBody.Contains("streaming_mode"));
        await server.PushEventAsync(seqId: 15, logId: 26, new JsonObject
        {
            ["header"] = new JsonObject { ["event_type"] = "im.message.receive_v1" },
            ["event"] = new JsonObject
            {
                ["sender"] = new JsonObject { ["sender_type"] = "user", ["sender_id"] = new JsonObject { ["open_id"] = "ou_owner_1" } },
                ["message"] = new JsonObject
                {
                    ["message_id"] = "om_grp_mention",
                    ["chat_id"] = "oc_grp_1",
                    ["chat_type"] = "group",
                    ["message_type"] = "text",
                    ["content"] = """{"text":"@_user_1 group question"}""",
                    ["mentions"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["key"] = "@_user_1",
                            ["id"] = new JsonObject { ["open_id"] = "ou_bot_999" },
                        },
                    },
                    ["create_time"] = nowMs,
                },
            },
        }, ct);

        await WaitUntilAsync(() => server.ApiCalls.Count(c => c.Method == "POST" && c.Path == "/open-apis/cardkit/v1/cards") > cardsBeforeGroup, 10000, ct);
        // Verify multi-chunk final reply STILL closes the CardKit streaming card (PATCH /settings streaming_mode:false) AND sends follow-up chunk(s)!
        await WaitUntilAsync(() => server.ApiCalls.Count(c => c.Method == "PATCH" && c.Path.Contains("/cardkit/v1/cards/") && c.RawBody.Contains("streaming_mode")) > patchesBeforeGroup, 10000, ct);
        await WaitUntilAsync(() => server.ApiCalls.Any(c => c.Method == "POST" && c.Path.Contains("/im/v1/messages") && c.RawBody.Contains("(2/")), 10000, ct);
        Assert.DoesNotContain(targets.Values.SelectMany(t => t.Delivered), d => d.Text.Contains("chatter without mention"));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25, ct);
        }
        Assert.True(predicate(), $"Condition was not met within {timeoutMs} ms.");
    }
}
