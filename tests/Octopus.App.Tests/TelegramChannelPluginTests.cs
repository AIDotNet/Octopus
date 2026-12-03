using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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

public sealed class TelegramChannelPluginTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octo-tg-test-").FullName;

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
        public int CancelCount { get; private set; }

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

        public void CancelActiveTurn() => CancelCount++;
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

    private sealed class MockTelegramServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private int _nextMsgId = 1000;

        public string BaseUrl { get; }
        public ConcurrentQueue<JsonObject> PendingUpdates { get; } = new();
        public ConcurrentQueue<string> RawUrls { get; } = new();
        public ConcurrentQueue<(string Method, JsonObject? Body, string RawBody)> Calls { get; } = new();
        public bool ReturnConflictOnPoll { get; set; }
        public int FailNextSendWith429Count { get; set; }
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public MockTelegramServer()
        {
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(() => ServeAsync(_cts.Token));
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
                _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                var rawUrl = ctx.Request.RawUrl ?? "";
                RawUrls.Enqueue(rawUrl);
                // Real Telegram Bot API rejects percent-encoded colons (%3A) with HTTP 404.
                if (rawUrl.Contains("%3A", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(ctx, 404, """{"ok":false,"error_code":404,"description":"Not Found"}""", ct);
                    return;
                }
                var path = ctx.Request.Url?.AbsolutePath ?? "";
                if (path.StartsWith("/file/bot", StringComparison.Ordinal))
                {
                    var idx = path.IndexOf('/', "/file/bot".Length);
                    var filePath = idx >= 0 ? path[(idx + 1)..] : "";
                    if (Files.TryGetValue(filePath, out var data))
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

                var method = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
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
                Calls.Enqueue((method, bodyObj, rawBody));

                if (method == "getMe")
                {
                    await WriteJsonAsync(ctx, 200, """{"ok":true,"result":{"id":999001,"is_bot":true,"first_name":"OpsDemo","username":"ops_demo_bot"}}""", ct);
                    return;
                }

                if (method == "getWebhookInfo")
                {
                    await WriteJsonAsync(ctx, 200, """{"ok":true,"result":{"url":"https://stale.example/webhook"}}""", ct);
                    return;
                }

                if (method == "deleteWebhook")
                {
                    await WriteJsonAsync(ctx, 200, """{"ok":true,"result":true}""", ct);
                    return;
                }

                if (method == "setMyCommands")
                {
                    await WriteJsonAsync(ctx, 200, """{"ok":true,"result":true}""", ct);
                    return;
                }

                if (method == "getUpdates")
                {
                    if (ReturnConflictOnPoll)
                    {
                        await WriteJsonAsync(ctx, 409, """{"ok":false,"error_code":409,"description":"Conflict: terminated by other getUpdates request"}""", ct);
                        return;
                    }

                    // Drain queued updates, or wait briefly before returning empty list
                    var batch = new JsonArray();
                    var deadline = DateTimeOffset.UtcNow.AddMilliseconds(150);
                    while (DateTimeOffset.UtcNow < deadline && PendingUpdates.IsEmpty && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(15, ct);
                    }
                    while (PendingUpdates.TryDequeue(out var upd))
                    {
                        batch.Add(upd);
                    }
                    var resp = new JsonObject { ["ok"] = true, ["result"] = batch };
                    await WriteJsonAsync(ctx, 200, resp.ToJsonString(), ct);
                    return;
                }

                if (method == "getFile")
                {
                    var fileId = bodyObj?["file_id"]?.GetValue<string>() ?? "f1";
                    var resp = new JsonObject
                    {
                        ["ok"] = true,
                        ["result"] = new JsonObject
                        {
                            ["file_id"] = fileId,
                            ["file_path"] = $"docs/{fileId}.txt",
                        },
                    };
                    await WriteJsonAsync(ctx, 200, resp.ToJsonString(), ct);
                    return;
                }

                if (method is "sendMessage" && FailNextSendWith429Count > 0)
                {
                    FailNextSendWith429Count--;
                    ctx.Response.Headers["Retry-After"] = "0";
                    await WriteJsonAsync(ctx, 429, """{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 1","parameters":{"retry_after":0.05}}""", ct);
                    return;
                }

                if (method is "sendMessage" or "editMessageText" or "sendDocument" or "sendPhoto")
                {
                    var msgId = Interlocked.Increment(ref _nextMsgId);
                    var resp = new JsonObject
                    {
                        ["ok"] = true,
                        ["result"] = new JsonObject { ["message_id"] = msgId },
                    };
                    await WriteJsonAsync(ctx, 200, resp.ToJsonString(), ct);
                    return;
                }

                await WriteJsonAsync(ctx, 200, """{"ok":true,"result":true}""", ct);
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
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    private static string ResolveBuiltinTelegramSourceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.App", "BuiltinPlugins", "octopus.channel-telegram");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/Octopus.App/BuiltinPlugins/octopus.channel-telegram");
    }

    [Fact]
    public void BuiltinTelegramManifest_ParsesWithZeroErrorsAndWarnings()
    {
        var srcDir = ResolveBuiltinTelegramSourceDir();
        var read = PluginManifestReader.ReadPackage(srcDir, PluginSource.Builtin, requireDirectoryName: true);
        Assert.NotNull(read.Manifest);
        Assert.Empty(read.Issues);
        Assert.Equal("octopus.channel-telegram", read.Manifest!.Id);
        Assert.Single(read.Manifest.Contributes.Channels);
        var ch = read.Manifest.Contributes.Channels[0];
        Assert.Equal("telegram", ch.Id);
        Assert.Equal("draft", ch.Capabilities.Streaming.Mode);
        Assert.Equal("telegram-html", ch.Capabilities.Text.Format);
        Assert.Equal(25, ch.Capabilities.Streaming.IdleExpireSec);
        Assert.Equal(3000, ch.Capabilities.Streaming.GroupMinIntervalMs);
    }

    [Fact]
    public async Task TelegramPlugin_EndToEnd_VerifyDraftGroupMentionStopApprovalFilesAndConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new MockTelegramServer();
        server.Files["docs/doc_1.txt"] = Encoding.UTF8.GetBytes("hello from telegram attachment");

        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin");
        var tgDir = Path.Combine(builtinRoot, "octopus.channel-telegram");
        Directory.CreateDirectory(tgDir);

        // Copy real built-in main.js verbatim; only add localhost to net.hosts for local mock testing.
        var srcDir = ResolveBuiltinTelegramSourceDir();
        File.Copy(Path.Combine(srcDir, "main.js"), Path.Combine(tgDir, "main.js"), overwrite: true);
        var manifestJson = File.ReadAllText(Path.Combine(srcDir, "plugin.json"))
            .Replace("\"api.telegram.org\"", "\"api.telegram.org\", \"localhost\"");
        File.WriteAllText(Path.Combine(tgDir, "plugin.json"), manifestJson);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("OpsBot", "claude", "#5b5bd6", null, "Telegram test bot"));
        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-telegram/telegram",
            DisplayName = "Telegram Ops",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = 0 },
            Access = new ChannelAccess
            {
                Owners = [new ChannelIdentity { Id = "7001", Name = "Alice" }],
                AllowedGroups = ["-100555", "thread:-100555:77"],
                GroupPolicy = ChannelGroupPolicies.Mention,
            },
            Settings = new Dictionary<string, JsonElement>
            {
                ["apiBaseUrl"] = JsonSerializer.SerializeToElement(server.BaseUrl),
                ["pollTimeoutSec"] = JsonSerializer.SerializeToElement(1),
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
            [new EnvModule(hostInfo, settings), new StorageModule(), new NetModule(), channelsModule, mediaModule, new CryptoModule()],
            pluginPaths);
        await plugins.StartAsync();

        const string realisticToken = "123456:ABC-DEF_test";
        await using var runtime = new BotChannelRuntime(bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null);
        await runtime.SaveCredentialsAsync(binding.Id, new Dictionary<string, string> { ["token"] = realisticToken }, ct);

        // 1. Verify credentials via real plugin (realistic colon token must not be percent-encoded)
        var verify = await runtime.VerifyCredentialsAsync("octopus.channel-telegram/telegram", new JsonObject
        {
            ["token"] = realisticToken,
            ["settings"] = new JsonObject { ["apiBaseUrl"] = server.BaseUrl },
        }, ct);
        Assert.True(verify["ok"]?.GetValue<bool>() == true);
        Assert.Equal("@ops_demo_bot", verify["accountId"]?.GetValue<string>());
        Assert.Contains(server.RawUrls, u => u.Contains($"/bot{realisticToken}/getMe", StringComparison.Ordinal));
        Assert.DoesNotContain(server.RawUrls, u => u.Contains("%3A", StringComparison.OrdinalIgnoreCase));

        // Wire target factory
        var targets = new ConcurrentDictionary<string, FakeTurnTarget>(StringComparer.Ordinal);
        runtime.TargetResolverOverride = (_, chatId) => targets.GetOrAdd(chatId, id => new FakeTurnTarget(id));

        await runtime.StartAsync(ct);

        // Wait for channel online + stale webhook cleanup + setMyCommands
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Online, 5000, ct);
        Assert.Contains(server.Calls, c => c.Method == "deleteWebhook");
        Assert.Contains(server.Calls, c => c.Method == "setMyCommands");

        // 2. Owner DM with document attachment -> draft streaming + approval + final sendMessage (with 429 retry!)
        FakeTurnTarget? dmTarget = null;
        var approvalResolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TargetResolverOverride = (_, chatId) => targets.GetOrAdd(chatId, id =>
        {
            var t = new FakeTurnTarget(id);
            t.OnDeliver = async (target, prompt, opId) =>
            {
                if (prompt.Contains("hello dm"))
                {
                    dmTarget = target;
                    target.EmitStart(opId);
                    target.EmitStream(opId, "Working on **draft**");
                    await Task.Delay(50, ct);
                    // Emit approval request to verify inline keyboard + callback_query
                    target.EmitApproval(new AgentGuiPendingApproval(
                        "ap_tg_1",
                        target.ItemId,
                        "Deploy release",
                        "deploy --prod",
                        null,
                        [new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" }],
                        opt => approvalResolved.TrySetResult(opt)));
                    await approvalResolved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    server.FailNextSendWith429Count = 1;
                    target.EmitFinish(opId, "All **done**!");
                }
                else if (prompt.Contains("long task"))
                {
                    target.EmitStart(opId);
                    target.EmitStream(opId, "Still working...");
                }
                else if (prompt.Contains("check group"))
                {
                    target.EmitStart(opId);
                    target.EmitStream(opId, "Group step 1");
                    await Task.Delay(50, ct);
                    target.EmitFinish(opId, "Group **final**!");
                }
            };
            return t;
        });

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        server.PendingUpdates.Enqueue(new JsonObject
        {
            ["update_id"] = 101,
            ["message"] = new JsonObject
            {
                ["message_id"] = 501,
                ["date"] = nowUnix,
                ["chat"] = new JsonObject { ["id"] = 7001, ["type"] = "private" },
                ["from"] = new JsonObject { ["id"] = 7001, ["is_bot"] = false, ["first_name"] = "Alice", ["username"] = "alice" },
                ["caption"] = "hello dm",
                ["document"] = new JsonObject { ["file_id"] = "doc_1", ["file_name"] = "spec.txt", ["mime_type"] = "text/plain", ["file_size"] = 30 },
            },
        });

        // Wait for draft + inline button approval card
        await WaitUntilAsync(() => server.Calls.Any(c => c.Method == "sendMessageDraft"), 5000, ct);
        await WaitUntilAsync(() => server.Calls.Any(c => c.Method == "sendMessage" && c.Body?["reply_markup"] is not null), 5000, ct);

        var draftCall = server.Calls.First(c => c.Method == "sendMessageDraft");
        Assert.True(draftCall.Body?["can_stop"]?.GetValue<bool>() == true);

        // Verify inbound attachment was downloaded into Bot inbox
        Assert.NotNull(dmTarget);
        Assert.True(dmTarget!.Delivered.TryPeek(out var dmDelivery));
        Assert.Single(dmDelivery.Attachments);
        Assert.True(File.Exists(dmDelivery.Attachments[0]));

        // Simulate owner clicking inline approval button via callback_query
        var approvalCard = server.Calls.First(c => c.Method == "sendMessage" && c.Body?["reply_markup"] is not null);
        var cbData = approvalCard.Body!["reply_markup"]!["inline_keyboard"]![0]![0]!["callback_data"]!.GetValue<string>();
        server.PendingUpdates.Enqueue(new JsonObject
        {
            ["update_id"] = 102,
            ["callback_query"] = new JsonObject
            {
                ["id"] = "cbq_1",
                ["from"] = new JsonObject { ["id"] = 7001, ["first_name"] = "Alice" },
                ["message"] = new JsonObject { ["message_id"] = 1001, ["chat"] = new JsonObject { ["id"] = 7001, ["type"] = "private" } },
                ["data"] = cbData,
            },
        });

        Assert.Equal("allow_once", await approvalResolved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await WaitUntilAsync(() => server.Calls.Any(c => c.Method == "answerCallbackQuery"), 5000, ct);
        // Verify approval resolution clears inline keyboard explicitly via inline_keyboard: []
        await WaitUntilAsync(() => server.Calls.Any(c =>
            c.Method == "editMessageText"
            && c.Body?["reply_markup"]?["inline_keyboard"] is JsonArray arr
            && arr.Count == 0), 5000, ct);
        await WaitUntilAsync(() => server.Calls.Any(c => c.Method == "sendMessage" && (c.Body?["text"]?.GetValue<string>() ?? "").Contains("<b>done</b>")), 5000, ct);

        // 3. stopped_message_generation cancels an active in-progress turn
        var cancelRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prevCancelCount = dmTarget!.CancelCount;
        server.PendingUpdates.Enqueue(new JsonObject
        {
            ["update_id"] = 103,
            ["message"] = new JsonObject
            {
                ["message_id"] = 502,
                ["date"] = nowUnix,
                ["chat"] = new JsonObject { ["id"] = 7001, ["type"] = "private" },
                ["from"] = new JsonObject { ["id"] = 7001, ["is_bot"] = false, ["first_name"] = "Alice", ["username"] = "alice" },
                ["text"] = "long task",
            },
        });
        await WaitUntilAsync(() => server.Calls.Any(c => c.Method == "sendMessageDraft" && (c.Body?["text"]?.GetValue<string>() ?? "").Contains("Still working")), 5000, ct);
        server.PendingUpdates.Enqueue(new JsonObject
        {
            ["update_id"] = 104,
            ["stopped_message_generation"] = new JsonObject
            {
                ["chat"] = new JsonObject { ["id"] = 7001, ["type"] = "private" },
                ["draft_id"] = 1,
            },
        });
        await WaitUntilAsync(() => dmTarget!.CancelCount > prevCancelCount, 5000, ct);
        _ = cancelRequested;

        // 4. Group @mention policy + group degradation from draft -> edit
        server.PendingUpdates.Enqueue(new JsonObject
        {
            ["update_id"] = 105,
            ["message"] = new JsonObject
            {
                ["message_id"] = 601,
                ["date"] = nowUnix,
                ["chat"] = new JsonObject { ["id"] = -100555, ["type"] = "supergroup", ["title"] = "Ops Group" },
                ["from"] = new JsonObject { ["id"] = 7001, ["is_bot"] = false, ["first_name"] = "Alice" },
                ["text"] = "ignored without mention",
            },
        });
        server.PendingUpdates.Enqueue(new JsonObject
        {
            ["update_id"] = 106,
            ["message"] = new JsonObject
            {
                ["message_id"] = 602,
                ["message_thread_id"] = 77,
                ["date"] = nowUnix,
                ["chat"] = new JsonObject { ["id"] = -100555, ["type"] = "supergroup", ["title"] = "Ops Group" },
                ["from"] = new JsonObject { ["id"] = 7001, ["is_bot"] = false, ["first_name"] = "Alice" },
                ["text"] = "@ops_demo_bot check group",
            },
        });

        await WaitUntilAsync(() => server.Calls.Any(c => c.Method == "editMessageText" && (c.Body?["text"]?.GetValue<string>() ?? "").Contains("<b>final</b>")), 5000, ct);
        Assert.Contains(server.Calls, c => c.Method == "sendMessage" && c.Body?["message_thread_id"]?.GetValue<int>() == 77);
        Assert.DoesNotContain(targets.Values.SelectMany(t => t.Delivered), d => d.Text.Contains("ignored without mention"));

        // 5. Outbound file transfer via MCP helper (sendDocument multipart upload)
        var outFile = Path.Combine(home.EnsureHome(bot), "report.txt");
        File.WriteAllText(outFile, "release ok");
        var dmChatId = dmTarget!.ItemId;
        var (fileOk, _) = await runtime.SendFileFromAgentAsync(dmChatId, "report.txt", "Daily report", ct);
        Assert.True(fileOk);
        Assert.Contains(server.Calls, c => c.Method == "sendDocument" && c.RawBody.Contains("release ok", StringComparison.Ordinal));

        // 6. Offset persisted in channel state
        var savedState = channelStore.Read(binding.Id);
        Assert.True(savedState.PluginState.TryGetValue("offset", out var offsetElem) && offsetElem.GetInt32() >= 106);

        // 7. HTTP 409 switches status to conflict and stops polling
        server.ReturnConflictOnPoll = true;
        await WaitUntilAsync(() => runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Conflict, 5000, ct);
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
