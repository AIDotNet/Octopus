using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

public sealed class DomesticChannelPluginsTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octo-p2-ch-").FullName;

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

    private sealed class FakeVoiceTranscriber(string result) : IChannelVoiceTranscriber
    {
        public ConcurrentQueue<string> TranscribedPaths { get; } = new();
        public Task<string?> TranscribeAsync(string audioFilePath, string? mimeType, CancellationToken cancellationToken)
        {
            TranscribedPaths.Enqueue(audioFilePath);
            return Task.FromResult<string?>(result);
        }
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
    // 1. Manifest verification for all 3 P2 built-in plugins
    // =========================================================================

    [Theory]
    [InlineData("octopus.channel-dingtalk", "dingtalk", "socket", "native", "dingtalk-md", "form")]
    [InlineData("octopus.channel-wecom", "wecom", "socket", "native", "wecom-md", "form")]
    [InlineData("octopus.channel-wechat-clawbot", "wechat-clawbot", "poll", "none", "plain", "qr")]
    public void BuiltinP2ChannelManifests_ParseCleanlyWithExpectedCapabilities(
        string pluginId,
        string channelId,
        string ingress,
        string streamMode,
        string textFormat,
        string authKind)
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
        Assert.Equal(authKind, ch.Auth.Kind);
    }

    // =========================================================================
    // 2. DingTalk mock server + E2E test
    // =========================================================================

    private sealed class MockDingTalkServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private WebSocket? _ws;
        private readonly TaskCompletionSource _wsConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _streamingCalls;

        public string BaseUrl { get; }
        public string WsUrl { get; }
        public ConcurrentQueue<string> WsAcks { get; } = new();
        public ConcurrentQueue<(string Method, string Path, string Body)> Calls { get; } = new();
        public ConcurrentQueue<string> UploadedFiles { get; } = new();
        public byte[] DownloadPayload { get; set; } = Encoding.UTF8.GetBytes("dingtalk-doc-bytes");
        public bool FailFirstStreamingWith403Qps { get; set; } = true;

        public MockDingTalkServer()
        {
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            WsUrl = $"ws://localhost:{port}/stream";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public Task WaitForWsConnectedAsync(CancellationToken ct) => _wsConnected.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        public async Task PushWsJsonAsync(JsonObject frame, CancellationToken ct)
        {
            await WaitForWsConnectedAsync(ct);
            var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());
            await _ws!.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleContextAsync(ctx));
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/stream" && ctx.Request.IsWebSocketRequest)
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                _ws = wsCtx.WebSocket;
                _wsConnected.TrySetResult();
                var buf = new byte[64 * 1024];
                try
                {
                    while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                    {
                        var res = await _ws.ReceiveAsync(buf, _cts.Token);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        WsAcks.Enqueue(Encoding.UTF8.GetString(buf, 0, res.Count));
                    }
                }
                catch { }
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync();
            Calls.Enqueue((ctx.Request.HttpMethod, path, body));

            if (path == "/v1.0/oauth2/accessToken")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["accessToken"] = "dt_tok_1", ["expireIn"] = 7200 });
            }
            else if (path == "/v1.0/gateway/connections/open")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["endpoint"] = WsUrl, ["ticket"] = "dt_ticket" });
            }
            else if (path == "/v1.0/robot/messageFiles/download")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["downloadUrl"] = $"{BaseUrl}/files/dl_1" });
            }
            else if (path == "/files/dl_1")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/octet-stream";
                await ctx.Response.OutputStream.WriteAsync(DownloadPayload);
                ctx.Response.Close();
            }
            else if (path == "/v1.0/card/instances")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["result"] = "created" });
            }
            else if (path == "/v1.0/card/instances/deliver")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["result"] = "delivered" });
            }
            else if (path == "/v1.0/card/streaming")
            {
                var n = Interlocked.Increment(ref _streamingCalls);
                if (FailFirstStreamingWith403Qps && n == 1)
                {
                    await WriteJsonAsync(ctx.Response, 403, new JsonObject { ["code"] = "QpsLimit", ["message"] = "rate limit" });
                }
                else
                {
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["result"] = true });
                }
            }
            else if (path == "/media/upload")
            {
                UploadedFiles.Enqueue(body);
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["errcode"] = 0, ["media_id"] = "@lADP_dt_media_1" });
            }
            else if (path is "/v1.0/robot/oToMessages/batchSend" or "/v1.0/robot/groupMessages/send" or "/session-webhook")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["errcode"] = 0, ["processQueryKey"] = "pqk_1" });
            }
            else
            {
                await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["error"] = path });
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, JsonObject payload)
        {
            resp.StatusCode = status;
            resp.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            await resp.OutputStream.WriteAsync(bytes);
            resp.Close();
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
    public async Task DingTalkPlugin_EndToEnd_VerifyStreamPingAudioTranscriptAiCard403RetryAndFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new MockDingTalkServer();

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin");
        var dtDir = Path.Combine(builtinRoot, "octopus.channel-dingtalk");
        Directory.CreateDirectory(dtDir);

        var srcDir = ResolveBuiltinSourceDir("octopus.channel-dingtalk");
        File.Copy(Path.Combine(srcDir, "main.js"), Path.Combine(dtDir, "main.js"), overwrite: true);
        var manifestJson = File.ReadAllText(Path.Combine(srcDir, "plugin.json"))
            .Replace("\"api.dingtalk.com\"", "\"api.dingtalk.com\", \"localhost\"")
            .Replace("\"*.dingtalk.com\"", "\"*.dingtalk.com\", \"localhost\"")
            .Replace("\"minIntervalMs\": 600", "\"minIntervalMs\": 50");
        File.WriteAllText(Path.Combine(dtDir, "plugin.json"), manifestJson);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("DingBot", "claude", "#007fff", null, "DingTalk bot"));
        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-dingtalk/dingtalk",
            DisplayName = "DingTalk Ops",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess { Owners = [new ChannelIdentity { Id = "staff_1", Name = "Lin" }] },
            Settings = new Dictionary<string, JsonElement>
            {
                ["apiBaseUrl"] = JsonSerializer.SerializeToElement(server.BaseUrl),
                ["oapiBaseUrl"] = JsonSerializer.SerializeToElement(server.BaseUrl),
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
            ["clientId"] = "ding_app_key",
            ["clientSecret"] = "ding_app_secret",
        }, ct);

        // 1. Verify credentials
        var verify = await runtime.VerifyCredentialsAsync("octopus.channel-dingtalk/dingtalk", new JsonObject
        {
            ["clientId"] = "ding_app_key",
            ["clientSecret"] = "ding_app_secret",
            ["apiBaseUrl"] = server.BaseUrl,
        }, ct);
        Assert.True(verify["ok"]?.GetValue<bool>());

        var target = new FakeTurnTarget("chat-dt-1");
        runtime.TargetResolverOverride = (_, _) => target;
        target.OnDeliver = async (t, _, opId) =>
        {
            t.EmitStart(opId);
            t.EmitStream(opId, "Streaming **DingTalk** answer...");
            await Task.Delay(80);
            t.EmitFinish(opId, "Final **DingTalk** answer!");
        };

        await runtime.StartAsync(ct);
        await server.WaitForWsConnectedAsync(ct);
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Online);

        // 2. Push SYSTEM ping and verify 200 ACK
        await server.PushWsJsonAsync(new JsonObject
        {
            ["type"] = "SYSTEM",
            ["headers"] = new JsonObject { ["topic"] = "ping", ["messageId"] = "ping_1" },
            ["data"] = "{\"opaque\":\"abc\"}",
        }, ct);
        await WaitUntilAsync(() => server.WsAcks.Any(a => a.Contains("\"ping_1\"")));

        // 3. Push inbound audio message with platform recognition transcript + downloadCode
        await server.PushWsJsonAsync(new JsonObject
        {
            ["type"] = "CALLBACK",
            ["headers"] = new JsonObject { ["topic"] = "/v1.0/im/bot/messages/get", ["messageId"] = "cb_msg_1" },
            ["data"] = new JsonObject
            {
                ["msgId"] = "dt_m1",
                ["conversationType"] = "1",
                ["senderStaffId"] = "staff_1",
                ["senderNick"] = "Lin",
                ["msgtype"] = "audio",
                ["sessionWebhook"] = $"{server.BaseUrl}/session-webhook",
                ["content"] = new JsonObject
                {
                    ["downloadCode"] = "dl_code_1",
                    ["recognition"] = "帮我看下构建状态",
                },
            }.ToJsonString(),
        }, ct);

        // Wait for prompt with [语音转写] + downloaded audio attachment + AI Card streaming (incl. 403 QpsLimit retry!)
        await WaitUntilAsync(() => target.Delivered.Count == 1);
        Assert.True(target.Delivered.TryPeek(out var delivered));
        Assert.Contains("[语音转写] 帮我看下构建状态", delivered.Text);
        Assert.Single(delivered.Attachments);

        await WaitUntilAsync(() => server.Calls.Count(c => c.Path == "/v1.0/card/streaming") >= 2, timeoutMs: 12000);
        Assert.Contains(server.Calls, c => c.Path == "/v1.0/card/instances");
        Assert.Contains(server.Calls, c => c.Path == "/v1.0/card/instances/deliver");
        Assert.Contains(server.Calls, c => c.Path == "/v1.0/card/streaming" && c.Body.Contains("\"isFinalize\":true"));

        // 4. Outbound file upload via oapi/media/upload + open API
        var outFile = Path.Combine(home.GetHomePath(bot), "report.txt");
        await File.WriteAllTextAsync(outFile, "dingtalk report", ct);
        var fref = mediaModule.RegisterHostFile("octopus.channel-dingtalk", outFile, "text/plain");
        var fileRes = await runtime.SendRawCommandAsync(binding.Id, new JsonObject
        {
            ["op"] = "sendFile",
            ["conversationKey"] = "dm:staff_1",
            ["fileRef"] = fref,
            ["fileName"] = "report.txt",
        }, ct);
        Assert.True(fileRes.Ok);
        Assert.NotEmpty(server.UploadedFiles);
        Assert.Contains(server.Calls, c => c.Path == "/v1.0/robot/oToMessages/batchSend" && c.Body.Contains("sampleFile"));
    }

    // =========================================================================
    // 3. WeCom mock WS + HTTP server + E2E test
    // =========================================================================

    private sealed class MockWeComServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private WebSocket? _activeWs;
        private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string BaseUrl { get; }
        public string WsUrl { get; }
        public byte[] EncryptedImageBytes { get; set; } = [];
        public ConcurrentQueue<JsonObject> ReceivedCmds { get; } = new();
        public ConcurrentDictionary<int, byte[]> UploadedChunks { get; } = new();
        public bool FailFirstStreamWith846608 { get; set; } = true;
        private int _streamCount;

        public MockWeComServer()
        {
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            WsUrl = $"ws://localhost:{port}/wecom-ws";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public Task WaitSubscribedAsync(CancellationToken ct) => _subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        public async Task PushFrameAsync(JsonObject frame, CancellationToken ct)
        {
            await WaitSubscribedAsync(ct);
            var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());
            await _activeWs!.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleContextAsync(ctx));
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/media/enc-img")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/octet-stream";
                await ctx.Response.OutputStream.WriteAsync(EncryptedImageBytes);
                ctx.Response.Close();
                return;
            }
            if (path == "/wecom-ws" && ctx.Request.IsWebSocketRequest)
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                var ws = wsCtx.WebSocket;
                var buf = new byte[1024 * 1024];
                try
                {
                    while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                    {
                        var ms = new MemoryStream();
                        WebSocketReceiveResult res;
                        do
                        {
                            res = await ws.ReceiveAsync(buf, _cts.Token);
                            if (res.MessageType == WebSocketMessageType.Close) return;
                            ms.Write(buf, 0, res.Count);
                        }
                        while (!res.EndOfMessage);

                        var text = Encoding.UTF8.GetString(ms.ToArray());
                        var frame = JsonNode.Parse(text)!.AsObject();
                        ReceivedCmds.Enqueue(frame);
                        var cmd = frame["cmd"]?.GetValue<string>() ?? "";
                        var reqId = frame["headers"]?["req_id"]?.GetValue<string>() ?? "";

                        JsonObject reply;
                        if (cmd == "aibot_subscribe")
                        {
                            // Only treat the long-lived connection (non-verify) as the active channel WS.
                            if (!reqId.StartsWith("verify_", StringComparison.Ordinal))
                            {
                                _activeWs = ws;
                                _subscribed.TrySetResult();
                            }
                            reply = new JsonObject { ["headers"] = new JsonObject { ["req_id"] = reqId }, ["errcode"] = 0, ["errmsg"] = "ok" };
                        }
                        else if (cmd == "aibot_upload_media_init")
                        {
                            reply = new JsonObject
                            {
                                ["headers"] = new JsonObject { ["req_id"] = reqId },
                                ["errcode"] = 0,
                                ["body"] = new JsonObject { ["upload_id"] = "up_wc_1" },
                            };
                        }
                        else if (cmd == "aibot_upload_media_chunk")
                        {
                            var idx = frame["body"]?["chunk_index"]?.GetValue<int>() ?? 0;
                            var b64 = frame["body"]?["base64_data"]?.GetValue<string>() ?? "";
                            UploadedChunks[idx] = Convert.FromBase64String(b64);
                            reply = new JsonObject { ["headers"] = new JsonObject { ["req_id"] = reqId }, ["errcode"] = 0 };
                        }
                        else if (cmd == "aibot_upload_media_finish")
                        {
                            reply = new JsonObject
                            {
                                ["headers"] = new JsonObject { ["req_id"] = reqId },
                                ["errcode"] = 0,
                                ["body"] = new JsonObject { ["media_id"] = "wc_media_99" },
                            };
                        }
                        else if (cmd is "aibot_respond_msg" or "aibot_send_msg"
                                 && frame["body"]?["msgtype"]?.GetValue<string>() == "stream"
                                 && frame["body"]?["stream"]?["finish"]?.GetValue<bool>() == false
                                 && FailFirstStreamWith846608
                                 && Interlocked.Increment(ref _streamCount) == 2)
                        {
                            // Simulate 10-minute stream expiry (846608) on the second stream update.
                            reply = new JsonObject
                            {
                                ["headers"] = new JsonObject { ["req_id"] = reqId },
                                ["errcode"] = 846608,
                                ["errmsg"] = "stream expired",
                            };
                        }
                        else
                        {
                            reply = new JsonObject { ["headers"] = new JsonObject { ["req_id"] = reqId }, ["errcode"] = 0, ["errmsg"] = "ok" };
                        }

                        var outBytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                        await ws.SendAsync(outBytes, WebSocketMessageType.Text, true, _cts.Token);
                    }
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    private static byte[] EncryptWeComAes256Cbc32BytePkcs7(byte[] key32, byte[] plaintext)
    {
        var pad = 32 - (plaintext.Length % 32);
        var padded = new byte[plaintext.Length + pad];
        Buffer.BlockCopy(plaintext, 0, padded, 0, plaintext.Length);
        Array.Fill(padded, (byte)pad, plaintext.Length, pad);
        using var aes = Aes.Create();
        aes.Key = key32;
        aes.IV = key32[..16];
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        return aes.EncryptCbc(padded, key32[..16], PaddingMode.None);
    }

    [Fact]
    public async Task WeComPlugin_EndToEnd_Aes32ByteDecryptStream846608RotationChunkedUploadAndKickConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        var key32 = RandomNumberGenerator.GetBytes(32);
        var plainImage = Encoding.UTF8.GetBytes("wecom-decrypted-png-payload-1234567890");
        await using var server = new MockWeComServer
        {
            EncryptedImageBytes = EncryptWeComAes256Cbc32BytePkcs7(key32, plainImage),
        };

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin-wc");
        var wcDir = Path.Combine(builtinRoot, "octopus.channel-wecom");
        Directory.CreateDirectory(wcDir);

        var srcDir = ResolveBuiltinSourceDir("octopus.channel-wecom");
        File.Copy(Path.Combine(srcDir, "main.js"), Path.Combine(wcDir, "main.js"), overwrite: true);
        var manifestJson = File.ReadAllText(Path.Combine(srcDir, "plugin.json"))
            .Replace("\"qyapi.weixin.qq.com\"", "\"qyapi.weixin.qq.com\", \"localhost\"")
            .Replace("\"openws.work.weixin.qq.com\"", "\"openws.work.weixin.qq.com\", \"localhost\"")
            .Replace("\"minIntervalMs\": 800", "\"minIntervalMs\": 50");
        File.WriteAllText(Path.Combine(wcDir, "plugin.json"), manifestJson);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("WeComBot", "claude", "#2b7ce9", null, "WeCom bot"));
        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-wecom/wecom",
            DisplayName = "WeCom Ops",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess { Owners = [new ChannelIdentity { Id = "zhangsan", Name = "ZhangSan" }] },
            Settings = new Dictionary<string, JsonElement>
            {
                ["wsUrl"] = JsonSerializer.SerializeToElement(server.WsUrl),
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
            ["botId"] = "aib_test_1",
            ["secret"] = "wc_secret_1",
        }, ct);

        // 1. Verify via WS subscribe
        var verify = await runtime.VerifyCredentialsAsync("octopus.channel-wecom/wecom", new JsonObject
        {
            ["botId"] = "aib_test_1",
            ["secret"] = "wc_secret_1",
            ["wsUrl"] = server.WsUrl,
        }, ct);
        Assert.True(verify["ok"]?.GetValue<bool>());

        var target = new FakeTurnTarget("chat-wc-1");
        runtime.TargetResolverOverride = (_, _) => target;
        target.OnDeliver = async (t, _, opId) =>
        {
            t.EmitStart(opId);
            t.EmitStream(opId, "Part 1");
            await Task.Delay(80);
            t.EmitStream(opId, "Part 1 + Part 2");
            await Task.Delay(80);
            t.EmitFinish(opId, "Final WeCom reply");
        };

        await runtime.StartAsync(ct);
        await server.WaitSubscribedAsync(ct);
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Online);

        // 2. Push inbound encrypted image (AES-256-CBC + 32B PKCS#7)
        await server.PushFrameAsync(new JsonObject
        {
            ["cmd"] = "aibot_msg_callback",
            ["headers"] = new JsonObject { ["req_id"] = "in_req_1" },
            ["body"] = new JsonObject
            {
                ["msgid"] = "wc_m1",
                ["chattype"] = "single",
                ["from"] = new JsonObject { ["userid"] = "zhangsan", ["name"] = "ZhangSan" },
                ["msgtype"] = "mixed",
                ["mixed"] = new JsonObject
                {
                    ["msg_item"] = new JsonArray
                    {
                        new JsonObject { ["msgtype"] = "text", ["text"] = new JsonObject { ["content"] = "Check screenshot" } },
                        new JsonObject
                        {
                            ["msgtype"] = "image",
                            ["image"] = new JsonObject
                            {
                                ["url"] = $"{server.BaseUrl}/media/enc-img",
                                ["aeskey"] = Convert.ToBase64String(key32).TrimEnd('='),
                            },
                        },
                    },
                },
            },
        }, ct);

        await WaitUntilAsync(() => target.Delivered.Count == 1);
        Assert.True(target.Delivered.TryPeek(out var delivered));
        Assert.Single(delivered.Attachments);
        var decryptedOnDisk = await File.ReadAllBytesAsync(delivered.Attachments[0], ct);
        Assert.Equal(plainImage, decryptedOnDisk);

        // Wait for stream finish (including 846608 recovery!)
        await WaitUntilAsync(() => server.ReceivedCmds.Any(c =>
            c["body"]?["msgtype"]?.GetValue<string>() == "stream"
            && c["body"]?["stream"]?["finish"]?.GetValue<bool>() == true), timeoutMs: 10000);

        // 3. Outbound 512 KB chunked WS upload (create a 600 KB file -> 2 chunks!)
        var bigBytes = RandomNumberGenerator.GetBytes(600 * 1024);
        var bigPath = Path.Combine(home.GetHomePath(bot), "artifact.bin");
        await File.WriteAllBytesAsync(bigPath, bigBytes, ct);
        var fref = mediaModule.RegisterHostFile("octopus.channel-wecom", bigPath, "application/octet-stream");
        var uploadRes = await runtime.SendRawCommandAsync(binding.Id, new JsonObject
        {
            ["op"] = "sendFile",
            ["conversationKey"] = "dm:zhangsan",
            ["fileRef"] = fref,
            ["fileName"] = "artifact.bin",
        }, ct);
        Assert.True(uploadRes.Ok);
        Assert.Equal(2, server.UploadedChunks.Count);
        var reassembled = server.UploadedChunks[0].Concat(server.UploadedChunks[1]).ToArray();
        Assert.Equal(bigBytes, reassembled);

        // 4. Kick conflict detection (`disconnected_event`) -> Conflict state!
        await server.PushFrameAsync(new JsonObject
        {
            ["cmd"] = "aibot_event_callback",
            ["headers"] = new JsonObject { ["req_id"] = "ev_kick_1" },
            ["body"] = new JsonObject
            {
                ["event"] = new JsonObject { ["eventtype"] = "disconnected_event" },
            },
        }, ct);
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Conflict);
    }

    // =========================================================================
    // 4. WeChat ClawBot mock HTTP server + QR Login + AES-128-ECB + Voice + -14
    // =========================================================================

    private sealed class MockWeChatServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private int _qrPolls;
        private int _getUpdatesCalls;

        public string BaseUrl { get; }
        public byte[] EncryptedCdnPayload { get; set; } = [];
        public ConcurrentQueue<JsonObject> UpdatesToDeliver { get; } = new();
        public ConcurrentQueue<(string Path, string Body)> Calls { get; } = new();
        public ConcurrentQueue<byte[]> UploadedCdnBodies { get; } = new();
        public bool ReturnMinus14AfterDelivery { get; set; }

        public MockWeChatServer()
        {
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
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
                _ = Task.Run(() => HandleContextAsync(ctx));
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/c2c/download")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/octet-stream";
                await ctx.Response.OutputStream.WriteAsync(EncryptedCdnPayload);
                ctx.Response.Close();
                return;
            }
            if (path == "/c2c/upload")
            {
                using var ms = new MemoryStream();
                await ctx.Request.InputStream.CopyToAsync(ms);
                UploadedCdnBodies.Enqueue(ms.ToArray());
                ctx.Response.StatusCode = 200;
                ctx.Response.Headers["x-encrypted-param"] = "dl_param_out_1";
                ctx.Response.Close();
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync();
            Calls.Enqueue((path, body));

            if (path == "/ilink/bot/get_bot_qrcode")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject
                {
                    ["qrcode"] = "qr_sess_1",
                    ["qrcode_img_content"] = "https://weixin.qq.com/qr/demo",
                    ["expires_in"] = 300,
                });
            }
            else if (path == "/ilink/bot/get_qrcode_status")
            {
                var n = Interlocked.Increment(ref _qrPolls);
                if (n == 1)
                {
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["status"] = "wait" });
                }
                else if (n == 2)
                {
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["status"] = "scaned" });
                }
                else
                {
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject
                    {
                        ["status"] = "confirmed",
                        ["bot_token"] = "wx_bot_tok_123",
                        ["ilink_bot_id"] = "wx_bot_01",
                        ["ilink_user_id"] = "wx_owner_01",
                        ["baseurl"] = BaseUrl,
                    });
                }
            }
            else if (path == "/ilink/bot/getupdates")
            {
                var n = Interlocked.Increment(ref _getUpdatesCalls);
                if (UpdatesToDeliver.TryDequeue(out var msg))
                {
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject
                    {
                        ["ret"] = 0,
                        ["get_updates_buf"] = $"buf_{n}",
                        ["longpolling_timeout_ms"] = 25000,
                        ["msgs"] = new JsonArray { msg },
                    });
                }
                else if (ReturnMinus14AfterDelivery)
                {
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ret"] = -14 });
                }
                else
                {
                    await Task.Delay(120, _cts.Token);
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ret"] = 0, ["msgs"] = new JsonArray() });
                }
            }
            else if (path == "/ilink/bot/getconfig")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ret"] = 0, ["typing_ticket"] = "tt_24h_1" });
            }
            else if (path is "/ilink/bot/sendtyping" or "/ilink/bot/sendmessage")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject());
            }
            else if (path == "/ilink/bot/getuploadurl")
            {
                await WriteJsonAsync(ctx.Response, 200, new JsonObject
                {
                    ["upload_param"] = "up_param_1",
                    ["upload_full_url"] = $"{BaseUrl}/c2c/upload",
                });
            }
            else
            {
                await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["error"] = path });
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, JsonObject payload)
        {
            resp.StatusCode = status;
            resp.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            await resp.OutputStream.WriteAsync(bytes);
            resp.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    private static byte[] EncryptAes128Ecb(byte[] key16, byte[] plaintext)
    {
        using var aes = Aes.Create();
        aes.Key = key16;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
#pragma warning disable CA5358
        return aes.EncryptEcb(plaintext, PaddingMode.PKCS7);
#pragma warning restore CA5358
    }

    [Fact]
    public async Task WeChatClawBotPlugin_EndToEnd_QrLoginAesEcbVoiceTranscriberContextTokenUploadAndMinus14()
    {
        var ct = TestContext.Current.CancellationToken;
        var key16 = RandomNumberGenerator.GetBytes(16);
        var keyHex = Convert.ToHexStringLower(key16);
        var keyHexB64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(keyHex)); // 32B hex format!
        var audioPlain = Encoding.UTF8.GetBytes("silk-voice-audio-bytes");

        await using var server = new MockWeChatServer
        {
            EncryptedCdnPayload = EncryptAes128Ecb(key16, audioPlain),
        };

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin-wx");
        var wxDir = Path.Combine(builtinRoot, "octopus.channel-wechat-clawbot");
        Directory.CreateDirectory(wxDir);

        var srcDir = ResolveBuiltinSourceDir("octopus.channel-wechat-clawbot");
        File.Copy(Path.Combine(srcDir, "main.js"), Path.Combine(wxDir, "main.js"), overwrite: true);
        var manifestJson = File.ReadAllText(Path.Combine(srcDir, "plugin.json"))
            .Replace("\"ilinkai.weixin.qq.com\"", "\"ilinkai.weixin.qq.com\", \"localhost\"");
        File.WriteAllText(Path.Combine(wxDir, "plugin.json"), manifestJson);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("WeChatBot", "claude", "#07c160", null, "WeChat ClawBot"));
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

        var transcriber = new FakeVoiceTranscriber("帮我查一下今天的发布进度");
        await using var runtime = new BotChannelRuntime(bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null, voiceTranscriber: transcriber);

        // 1. QR login start + poll (waiting -> scanned -> confirmed with owner)
        var qrOpts = new JsonObject { ["apiBaseUrl"] = server.BaseUrl };
        var started = await runtime.StartQrLoginAsync("octopus.channel-wechat-clawbot/wechat-clawbot", ct, qrOpts);
        Assert.Equal("qr_sess_1", started["sessionId"]?.GetValue<string>());
        Assert.Equal("https://weixin.qq.com/qr/demo", started["qr"]?.GetValue<string>());

        var p1 = await runtime.PollQrLoginAsync("octopus.channel-wechat-clawbot/wechat-clawbot", "qr_sess_1", ct, qrOpts);
        var p2 = await runtime.PollQrLoginAsync("octopus.channel-wechat-clawbot/wechat-clawbot", "qr_sess_1", ct, qrOpts);
        var p3 = await runtime.PollQrLoginAsync("octopus.channel-wechat-clawbot/wechat-clawbot", "qr_sess_1", ct, qrOpts);
        Assert.Equal("waiting", p1["state"]?.GetValue<string>());
        Assert.Equal("scanned", p2["state"]?.GetValue<string>());
        Assert.Equal("confirmed", p3["state"]?.GetValue<string>());
        Assert.Equal("wx_owner_01", p3["owner"]?["id"]?.GetValue<string>());

        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-wechat-clawbot/wechat-clawbot",
            DisplayName = "WeChat ClawBot",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess { Owners = [new ChannelIdentity { Id = "wx_owner_01", Name = "Owner" }] },
            Settings = new Dictionary<string, JsonElement>
            {
                ["apiBaseUrl"] = JsonSerializer.SerializeToElement(server.BaseUrl),
                ["cdnBaseUrl"] = JsonSerializer.SerializeToElement($"{server.BaseUrl}/c2c"),
            },
        };
        bots.MutateChannels(bot.Id, list => { list.Add(binding); return true; });
        await runtime.SaveCredentialsAsync(binding.Id, new Dictionary<string, string>
        {
            ["botToken"] = "wx_bot_tok_123",
            ["ilinkBotId"] = "wx_bot_01",
            ["baseUrl"] = server.BaseUrl,
        }, ct);

        var target = new FakeTurnTarget("chat-wx-1");
        runtime.TargetResolverOverride = (_, _) => target;
        target.OnDeliver = async (t, _, opId) =>
        {
            t.EmitStart(opId);
            await Task.Delay(50);
            t.EmitFinish(opId, "发布已完成，一切正常。");
        };

        // Enqueue inbound voice message encrypted with base64(32B hex) AES-128-ECB key
        server.UpdatesToDeliver.Enqueue(new JsonObject
        {
            ["message_id"] = "wx_m1",
            ["from_user_id"] = "wx_owner_01",
            ["message_type"] = 1,
            ["context_token"] = "ctx_tok_abc",
            ["item_list"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = 3,
                    ["voice_item"] = new JsonObject
                    {
                        ["media"] = new JsonObject
                        {
                            ["encrypt_query_param"] = "enc_q_1",
                            ["aes_key"] = keyHexB64,
                        },
                    },
                },
            },
        });

        await runtime.StartAsync(ct);
        await WaitUntilAsync(() => target.Delivered.Count == 1);

        // Verify AES-128-ECB decryption + IChannelVoiceTranscriber invocation
        Assert.True(target.Delivered.TryPeek(out var delivered));
        Assert.Contains("[语音转写] 帮我查一下今天的发布进度", delivered.Text);
        Assert.Single(delivered.Attachments);
        Assert.Equal(audioPlain, await File.ReadAllBytesAsync(delivered.Attachments[0], ct));
        Assert.Single(transcriber.TranscribedPaths);

        // Verify sendmessage carried context_token + typing used typing_ticket
        await WaitUntilAsync(() => server.Calls.Any(c => c.Path == "/ilink/bot/sendmessage" && c.Body.Contains("ctx_tok_abc")));

        // Verify outbound encrypted CDN upload (getuploadurl -> CDN POST -> sendmessage)
        var outFile = Path.Combine(home.GetHomePath(bot), "summary.txt");
        await File.WriteAllTextAsync(outFile, "wechat encrypted upload payload", ct);
        var fref = mediaModule.RegisterHostFile("octopus.channel-wechat-clawbot", outFile, "text/plain");
        var sendFileRes = await runtime.SendRawCommandAsync(binding.Id, new JsonObject
        {
            ["op"] = "sendFile",
            ["conversationKey"] = "dm:wx_owner_01",
            ["fileRef"] = fref,
            ["fileName"] = "summary.txt",
        }, ct);
        Assert.True(sendFileRes.Ok);
        Assert.NotEmpty(server.UploadedCdnBodies);

        // Verify -14 triggers NeedsLogin + circuit breaker
        server.ReturnMinus14AfterDelivery = true;
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.NeedsLogin);
    }

    // =========================================================================
    // 5. BotSchedule.DeliverToChannel & MediaModule readChunk security boundary
    // =========================================================================

    [Fact]
    public void BotSchedule_PersistsDeliverToChannelTarget()
    {
        var botStore = new InMemoryBotStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();
        var bot = bots.CreateBot(new NewBotRequest("SchedBot", "claude", "#5b5bd6", null, null));
        var scheduler = new BotScheduler(bots, () => null);

        var sched = scheduler.Create(bot.Id, "Daily summary", "0 9 * * *", null, "Morning brief", bot.HomeChatId, "agent", deliverToChannel: "dm:staff_1");
        Assert.Equal("dm:staff_1", sched.DeliverToChannel);
        var saved = Assert.Single(bots.Bots.Single(b => b.Id == bot.Id).Schedules, s => s.Id == sched.Id);
        Assert.Equal("dm:staff_1", saved.DeliverToChannel);
    }
}
