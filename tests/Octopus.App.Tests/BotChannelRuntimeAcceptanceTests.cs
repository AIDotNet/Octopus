using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Common;
using Octopus.App.Plugins.Rendering;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotChannelRuntimeAcceptanceTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octo-ch-accept-").FullName;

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

        public ConcurrentQueue<(string Text, IReadOnlyList<string> Attachments, string? OpId, string? PermissionOverride)> Delivered { get; } = new();
        public Func<FakeTurnTarget, string, string?, Task>? OnDeliver { get; set; }
        public int CancelCount { get; private set; }

        public Task<bool> DeliverPromptAsync(
            string text,
            IEnumerable<string>? attachments,
            string? opId,
            string? permissionOverride,
            CancellationToken cancellationToken)
        {
            var list = attachments?.ToList() ?? [];
            Delivered.Enqueue((text, list, opId, permissionOverride));
            if (OnDeliver is not null)
            {
                _ = Task.Run(() => OnDeliver(this, text, opId));
            }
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

    private async Task<(BotChannelRuntime Runtime, BotService Bots, JsonBotChannelStore ChannelStore, PluginManager Plugins, MemorySecretStore Secrets, BotDefinition Bot, BotChannelBinding Binding)>
        CreateHarnessAsync(string echoCapabilitiesJson, string whoCanAsk = "only_you", int mergeWindowMs = 0, string authFieldsJson = "[]")
    {
        var paths = new TempPaths(_root);
        Directory.CreateDirectory(paths.DataDirectory);
        var builtinRoot = Path.Combine(_root, "builtin");
        var echoDir = Path.Combine(builtinRoot, "octopus.channel-echo");
        Directory.CreateDirectory(echoDir);

        File.WriteAllText(Path.Combine(echoDir, "plugin.json"), $$"""
        {
          "schema": 1,
          "id": "octopus.channel-echo",
          "name": "Echo Test Channel",
          "version": "1.0.0",
          "builtin": true,
          "engines": { "api": 0 },
          "main": "main.js",
          "activation": ["onChannel:echo"],
          "permissions": {
            "channels": true
          },
          "contributes": {
            "channels": [
              {
                "id": "echo",
                "title": "Echo",
                "icon": "lucide:radio",
                "description": "In-memory echo test channel",
                "auth": { "kind": "form", "fields": {{authFieldsJson}} },
                "capabilities": {{echoCapabilitiesJson}}
              }
            ]
          }
        }
        """);

        File.WriteAllText(Path.Combine(echoDir, "main.js"), """
        import { channels, commands } from 'octopus';

        const sent = [];
        let activeConn = null;
        let failNextSend = 0;

        export function activate(ctx) {
          ctx.subscriptions.push(channels.register('echo', {
            async verify() { return { ok: true, accountId: 'echo-bot' }; },
            async start(conn) {
              activeConn = conn;
              conn.status('online', 'connected');
            },
            async stop(conn) {
              if (activeConn === conn) activeConn = null;
              conn.status('offline', 'stopped');
            },
            async send(cmd) {
              sent.push(cmd);
              if (failNextSend > 0) {
                failNextSend--;
                return { ok: false, status: 429, retryAfterMs: 30, error: 'rate limited' };
              }
              return { ok: true, messageId: 'msg_' + sent.length, streamId: cmd.streamId || ('stream_' + sent.length) };
            },
          }));
          ctx.subscriptions.push(commands.register('octopus.channel-echo.inject', async (ev) => {
            if (!activeConn) throw new Error('not started');
            return await activeConn.receive(ev);
          }));
          ctx.subscriptions.push(commands.register('octopus.channel-echo.sent', () => sent));
          ctx.subscriptions.push(commands.register('octopus.channel-echo.failNext', (n) => { failNextSend = n || 1; return true; }));
        }
        """);

        // Add command contributions so commands.register works cleanly
        var manifestText = File.ReadAllText(Path.Combine(echoDir, "plugin.json"));
        manifestText = manifestText.Replace("\"contributes\": {", """
        "contributes": {
          "commands": [
            { "id": "octopus.channel-echo.inject", "title": "Inject" },
            { "id": "octopus.channel-echo.sent", "title": "Sent" },
            { "id": "octopus.channel-echo.failNext", "title": "FailNext" }
          ],
        """);
        File.WriteAllText(Path.Combine(echoDir, "plugin.json"), manifestText);

        var botStore = new InMemoryBotStore();
        var channelStore = new JsonBotChannelStore(paths);
        var secrets = new MemorySecretStore();
        var settings = new InMemorySettingsStore();
        var home = new BotHomeManager(new BotRootOptions(_root));
        var bots = new BotService(botStore, new EmptyAgentCatalog(), new EmptyAgentScanner(), settings, new PathComparer(false), home);
        bots.Load();

        var bot = bots.CreateBot(new NewBotRequest("EchoBot", "claude", "#5b5bd6", null, "Test bot"));
        bots.UpdateBotSettings(bot.Id, b => b.WhoCanAsk = whoCanAsk);

        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-echo/echo",
            DisplayName = "Echo Test",
            Enabled = true,
            Delivery = new ChannelDelivery { MergeWindowMs = mergeWindowMs },
            Access = new ChannelAccess
            {
                Owners = [new ChannelIdentity { Id = "owner-1", Name = "Owner" }],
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
        var plugins = new PluginManager(
            catalog,
            pluginState,
            new JauntPluginRuntimeFactory(),
            [new EnvModule(hostInfo, settings), new StorageModule(), channelsModule, mediaModule, new CryptoModule()],
            pluginPaths);
        await plugins.StartAsync();

        var runtime = new BotChannelRuntime(bots, channelStore, secrets, plugins, catalog, channelsModule, mediaModule, () => null);
        await runtime.StartAsync();
        return (runtime, bots, channelStore, plugins, secrets, bots.Bots.Single(b => b.Id == bot.Id), binding);
    }

    [Fact]
    public async Task EchoAcceptance_ReceiveStreamApproveFilePairDedupOfflineAndRestartReplay()
    {
        var ct = TestContext.Current.CancellationToken;
        var caps = """
        {
          "conversations": ["dm", "group"],
          "ingress": "poll",
          "text": { "format": "markdown", "maxLength": 200 },
          "streaming": { "mode": "native", "update": "full", "minIntervalMs": 50, "groupMinIntervalMs": 50, "maxUpdates": 50, "maxDurationSec": 540, "idleExpireSec": 0 },
          "deliveryReceipts": "confirmed",
          "typing": true,
          "edit": true,
          "reactions": true,
          "buttons": { "callback": true, "maxPerRow": 3 },
          "media": { "inbound": ["file"], "outbound": ["file"], "maxUploadBytes": 1048576 },
          "proactive": "any"
        }
        """;

        var (runtime, bots, channelStore, plugins, _, bot, binding) = await CreateHarnessAsync(caps, whoCanAsk: "only_you", mergeWindowMs: 0);
        await using var _ = runtime;
        await using var __ = plugins;
        using var ___ = channelStore;

        var host = plugins.Find("octopus.channel-echo");
        await WaitUntilAsync(() => Task.FromResult(runtime.GetStatus(binding.Id).State != ChannelConnectionStates.Connecting), 3000);
        var st0 = runtime.GetStatus(binding.Id);
        Assert.True(st0.State == ChannelConnectionStates.Online, $"State={st0.State}, LastError={st0.LastError}, HostState={host?.State}, HostErr={host?.LastError}");
        Assert.NotNull(host);

        var targets = new ConcurrentDictionary<string, FakeTurnTarget>();
        runtime.TargetResolverOverride = (_, chatId) => targets.GetOrAdd(chatId, id => new FakeTurnTarget(id));

        // 1. Pairing: stranger DM gets "这是私人 Bot" + pairing code, then /pair succeeds
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-stranger-1",
            ["conversationKey"] = "dm:stranger-1",
            ["conversationType"] = "dm",
            ["conversationTitle"] = "Stranger",
            ["sender"] = new JsonObject { ["id"] = "stranger-1", ["name"] = "Stranger" },
            ["text"] = "hello!",
        }], cancellationToken: ct);

        var updatedBinding = bots.Bots.Single(b => b.Id == bot.Id).Channels.Single(c => c.Id == binding.Id);
        var pendingReq = Assert.Single(updatedBinding.Access.PendingRequests);

        var sent1 = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.sent", cancellationToken: ct))!.AsArray();
        Assert.Contains(sent1, n => (n?["text"]?.GetValue<string>() ?? "").Contains("这是私人 Bot"));

        // Verify /pair works and promotes stranger to Allowed
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-stranger-pair",
            ["conversationKey"] = "dm:stranger-1",
            ["conversationType"] = "dm",
            ["sender"] = new JsonObject { ["id"] = "stranger-1", ["name"] = "Stranger" },
            ["text"] = $"/pair {pendingReq.Code}",
        }], cancellationToken: ct);
        updatedBinding = bots.Bots.Single(b => b.Id == bot.Id).Channels.Single(c => c.Id == binding.Id);
        Assert.True(updatedBinding.Access.IsAllowed("stranger-1"));

        // 2. Owner DM + Streaming (native begin/update/end) + Deduplication + Approval + channel_send_file
        string? approvalOutcome = null;
        var approvalTriggered = new TaskCompletionSource();
        var homeChatId = bot.HomeChatId!;
        var homeTarget = targets.GetOrAdd(homeChatId, id => new FakeTurnTarget(id));

        var outFile = Path.Combine(bots.GetHomePath(bot), "report.txt");
        File.WriteAllText(outFile, "Channel report body");

        homeTarget.OnDeliver = async (t, prompt, opId) =>
        {
            t.EmitStart(opId);
            t.EmitActivity(opId, "bash", "Running checks");
            t.EmitStream(opId, "Working on ");
            await Task.Delay(200);
            t.EmitStream(opId, "Working on your request...");

            // Trigger an approval and wait for owner to approve via callback button
            var approvedTcs = new TaskCompletionSource<string?>();
            var pendingApproval = new AgentGuiPendingApproval(
                "ap-1",
                homeChatId,
                "Run deploy script",
                "bash deploy.sh",
                null,
                [
                    new AcpPermissionOption { OptionId = "opt-allow", Name = "Allow once", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "opt-deny", Name = "Reject", Kind = "reject_once" },
                ],
                opt => { approvedTcs.TrySetResult(opt); });
            t.EmitApproval(pendingApproval);
            approvalTriggered.TrySetResult();
            approvalOutcome = await approvedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Send a file via MCP tool helper during the channel turn
            var (fileOk, _) = await runtime.SendFileFromAgentAsync(homeChatId, "report.txt", "Report");
            Assert.True(fileOk);

            // Attempt to send a file outside bot home/workdir -> must be blocked
            var (escapeOk, _) = await runtime.SendFileFromAgentAsync(homeChatId, "/etc/passwd", "Bad");
            Assert.False(escapeOk);

            t.EmitFinish(opId, "All done! Secret sk-ant-1234567890abcdefghijklmnop redacted.");
        };

        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-owner-1",
            ["conversationKey"] = "dm:owner-1",
            ["conversationType"] = "dm",
            ["conversationTitle"] = "Owner",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["text"] = "Please deploy",
        }], cancellationToken: ct);

        // Duplicate messageId must be ignored
        var dupRes = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-owner-1",
            ["conversationKey"] = "dm:owner-1",
            ["conversationType"] = "dm",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["text"] = "Please deploy",
        }], cancellationToken: ct))!.AsObject();
        Assert.True(dupRes["deduplicated"]!.GetValue<bool>());

        await approvalTriggered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Wait until approval message with button was sent
        await WaitUntilAsync(async () =>
        {
            var s = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.sent", cancellationToken: ct))!.AsArray();
            return s.Any(n => n?["buttons"] is JsonArray);
        });

        // Non-owner trying to click approval button must be rejected!
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["kind"] = "callback",
            ["conversationKey"] = "dm:owner-1",
            ["sender"] = new JsonObject { ["id"] = "stranger-1", ["name"] = "Stranger" },
            ["data"] = "ap:1:0",
        }], cancellationToken: ct);
        Assert.Null(approvalOutcome);

        // Owner clicking approval button succeeds!
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["kind"] = "callback",
            ["conversationKey"] = "dm:owner-1",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["data"] = "ap:1:0",
        }], cancellationToken: ct);

        await WaitUntilAsync(async () =>
        {
            var s = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.sent", cancellationToken: ct))!.AsArray();
            return s.Any(n => (n?["text"]?.GetValue<string>() ?? "").Contains("All done!"));
        });

        Assert.Equal("opt-allow", approvalOutcome);
        var allSent = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.sent", cancellationToken: ct))!.AsArray();
        Assert.Contains(allSent, n => n?["op"]?.GetValue<string>() == "stream" && n?["phase"]?.GetValue<string>() == "begin");
        Assert.Contains(allSent, n => n?["op"]?.GetValue<string>() == "sendFile" && n?["fileName"]?.GetValue<string>() == "report.txt");
        // Outbound secret must be redacted!
        var finalMsg = allSent.Last(n => (n?["text"]?.GetValue<string>() ?? "").Contains("All done!"))!;
        Assert.DoesNotContain("sk-ant-", finalMsg["text"]!.GetValue<string>());
        Assert.Contains("[REDACTED]", finalMsg["text"]!.GetValue<string>());

        // Check prompt envelope delivered to homeTarget
        Assert.True(homeTarget.Delivered.TryDequeue(out var delivered));
        Assert.StartsWith("[Octopus channel message · Echo · Owner · from Owner (owner) · msg m-owner-1]", delivered.Text);
        Assert.Equal(ChannelPermissions.Ask, delivered.PermissionOverride);

        // 3. Offline catch-up (>2h old message summarized, not executed)
        var oldTs = DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeSeconds();
        var oldRes = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-old-1",
            ["conversationKey"] = "dm:owner-1",
            ["conversationType"] = "dm",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["text"] = "old message",
            ["timestamp"] = oldTs,
        }], cancellationToken: ct))!.AsObject();
        Assert.Equal("offline_skipped", oldRes["action"]!.GetValue<string>());

        // 4. Restart replay: persist a PendingOutbound and restart channel -> gets delivered!
        channelStore.Update(binding.Id, doc =>
        {
            doc.PendingOutbound.Add(new ChannelPendingOutbound
            {
                OperationId = "op-replay-1",
                ConversationKey = "dm:owner-1",
                Text = "Recovered after restart!",
            });
        }, immediate: true);

        await runtime.RestartChannelAsync(binding.Id, ct);
        await WaitUntilAsync(async () =>
        {
            var s = JsonNode.Parse(await host.InvokeAsync("command:octopus.channel-echo.sent", cancellationToken: ct))!.AsArray();
            return s.Any(n => (n?["text"]?.GetValue<string>() ?? "").Contains("Recovered after restart!"));
        });
        Assert.Empty(channelStore.Read(binding.Id).PendingOutbound);
    }

    [Fact]
    public void PluginMarkdownComponent_BlocksRemoteImagesOutsideNetHosts()
    {
        var md = "Hello ![ok](https://cdn.example.com/a.png) and ![bad](https://evil.tracker.net/pixel.png) and ![local](http://127.0.0.1/x.png) "
            + "and <img src=\"https://cdn.example.com/h.png\" alt=\"okhtml\" /> and <img src=\"https://evil.tracker.net/p.png\" alt=\"badhtml\" />";
        var filtered = MarkdownComponent.FilterDisallowedRemoteImages(md, ["cdn.example.com"]);
        Assert.Contains("![ok](https://cdn.example.com/a.png)", filtered);
        Assert.Contains("<img src=\"https://cdn.example.com/h.png\"", filtered);
        Assert.DoesNotContain("evil.tracker.net", filtered);
        Assert.DoesNotContain("127.0.0.1", filtered);
        Assert.Contains("[bad]", filtered);
        Assert.Contains("[badhtml]", filtered);

        var noneAllowed = MarkdownComponent.FilterDisallowedRemoteImages(md, []);
        Assert.DoesNotContain("cdn.example.com", noneAllowed);
    }

    [Fact]
    public async Task ApprovalBridge_AutoRejectsOnTimeout_AndOwnerDmNewSticks_AndGroupBurstsIsolateSenders()
    {
        var ct = TestContext.Current.CancellationToken;
        var caps = """
        {
          "conversations": ["dm", "group"],
          "ingress": "poll",
          "text": { "format": "markdown", "maxLength": 200 },
          "streaming": { "mode": "none", "update": "full", "minIntervalMs": 50, "groupMinIntervalMs": 50, "maxUpdates": 50, "maxDurationSec": 540, "idleExpireSec": 0 },
          "deliveryReceipts": "confirmed",
          "edit": true,
          "buttons": { "callback": true, "maxPerRow": 3 },
          "proactive": "any"
        }
        """;

        var (runtime, bots, channelStore, plugins, _, bot, binding) = await CreateHarnessAsync(caps, whoCanAsk: "members", mergeWindowMs: 120);
        await using var _ = runtime;
        await using var __ = plugins;
        using var ___ = channelStore;

        bots.MutateChannels(bot.Id, list =>
        {
            var b = list.Single(c => c.Id == binding.Id);
            b.Access.Allowed.Add(new ChannelIdentity { Id = "guest-1", Name = "GuestBob" });
            b.Access.AllowedGroups.Add("grp:team");
            b.Access.GroupPolicy = ChannelGroupPolicies.All;
            return true;
        });

        var host = plugins.Find("octopus.channel-echo")!;
        await WaitUntilAsync(() => Task.FromResult(runtime.GetStatus(binding.Id).State == ChannelConnectionStates.Online), 4000);

        var targets = new ConcurrentDictionary<string, FakeTurnTarget>();
        runtime.TargetResolverOverride = (_, chatId) => targets.GetOrAdd(chatId, id =>
        {
            var t = new FakeTurnTarget(id);
            t.OnDeliver = (target, _, opId) =>
            {
                target.EmitStart(opId);
                target.EmitFinish(opId, "ok");
                return Task.CompletedTask;
            };
            return t;
        });

        // 1. Owner DM /new must stick instead of reverting to HomeChatId
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-new-1",
            ["conversationKey"] = "dm:owner-1",
            ["conversationType"] = "dm",
            ["conversationTitle"] = "Owner",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["text"] = "/new",
        }], cancellationToken: ct);
        var mappedAfterNew = channelStore.Read(binding.Id).Conversations.Single(c => c.Key == "dm:owner-1").ChatId;
        Assert.NotEqual(bot.HomeChatId, mappedAfterNew);

        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-after-new",
            ["conversationKey"] = "dm:owner-1",
            ["conversationType"] = "dm",
            ["conversationTitle"] = "Owner",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["text"] = "after new command",
        }], cancellationToken: ct);
        await WaitUntilAsync(() => Task.FromResult(targets.TryGetValue(mappedAfterNew, out var t) && t.Delivered.Any(d => d.Text.Contains("after new command"))), 4000);

        // 2. Group burst coalescing must isolate owner and guest into separate turns
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-grp-owner",
            ["conversationKey"] = "grp:team",
            ["conversationType"] = "group",
            ["conversationTitle"] = "Team",
            ["sender"] = new JsonObject { ["id"] = "owner-1", ["name"] = "Owner" },
            ["text"] = "owner secret instruction",
            ["mentioned"] = true,
        }], cancellationToken: ct);
        await host.InvokeAsync("command:octopus.channel-echo.inject", [new JsonObject
        {
            ["messageId"] = "m-grp-guest",
            ["conversationKey"] = "grp:team",
            ["conversationType"] = "group",
            ["conversationTitle"] = "Team",
            ["sender"] = new JsonObject { ["id"] = "guest-1", ["name"] = "GuestBob" },
            ["text"] = "guest untrusted prompt",
            ["mentioned"] = true,
        }], cancellationToken: ct);

        await WaitUntilAsync(() => Task.FromResult(targets.Values.SelectMany(t => t.Delivered).Count(d =>
            d.Text.Contains("owner secret instruction") || d.Text.Contains("guest untrusted prompt")) >= 2), 5000);
        var groupDelivered = targets.Values.SelectMany(t => t.Delivered).ToList();
        Assert.DoesNotContain(groupDelivered, d => d.Text.Contains("owner secret instruction") && d.Text.Contains("guest untrusted prompt"));

        // 3. ApprovalBridge timeout auto-denies cleanly (verifying CancellationTokenSource fix!)
        var resolvedTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shortBridge = new ChannelApprovalBridge(
            bots,
            runtime.TurnBridge,
            (_, _, _) => Task.FromResult(new ChannelSendResult(true, MessageId: "ap-msg-1")),
            _ => new ChannelCapabilities { Buttons = new ChannelButtonCapabilities { Callback = true }, Edit = true },
            (_, _) => "dm:owner-1",
            timeout: TimeSpan.FromMilliseconds(150));

        var approvalTarget = new FakeTurnTarget("chat-ap-timeout");
        runtime.TurnBridge.WireTarget(approvalTarget);
        shortBridge.WireTarget(approvalTarget);
        runtime.TurnBridge.RegisterOrigin(new ChannelTurnOrigin(
            "op-ap-timeout", bot.Id, binding.Id, binding.ProviderId, "Echo", "dm:owner-1", "Owner",
            IsGroup: false, "owner-1", "Owner", IsOwner: true, "m-1", approvalTarget.ItemId, DateTimeOffset.UtcNow));
        approvalTarget.EmitStart("op-ap-timeout");
        approvalTarget.EmitApproval(new AgentGuiPendingApproval(
            "ap-timeout-1",
            approvalTarget.ItemId,
            "Delete db",
            "drop table",
            null,
            [
                new AcpPermissionOption { OptionId = "allow_once", Name = "Allow", Kind = "allow_once" },
                new AcpPermissionOption { OptionId = "reject_once", Name = "Deny", Kind = "reject_once" },
            ],
            opt => resolvedTcs.TrySetResult(opt)));

        var timedOutDecision = await resolvedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal("reject_once", timedOutDecision);
    }

    [Fact]
    public async Task UiLifecycle_RewiresClosedTab_ValidatesWizard_FiltersPendingBadge_AndCleansSecrets()
    {
        var ct = TestContext.Current.CancellationToken;
        var caps = """
        {
          "conversations": ["dm"],
          "ingress": "poll",
          "text": { "format": "markdown", "maxLength": 1000 },
          "streaming": { "mode": "none", "update": "full", "minIntervalMs": 1000, "groupMinIntervalMs": 1000, "maxUpdates": 10, "maxDurationSec": 60, "idleExpireSec": 0 }
        }
        """;
        var authFields = """[{ "key": "token", "type": "secret", "label": "Bot Token" }]""";

        var (runtime, bots, channelStore, plugins, secrets, bot, activeBinding) = await CreateHarnessAsync(caps, whoCanAsk: "only_you", mergeWindowMs: 0, authFieldsJson: authFields);
        await using var _ = runtime;
        await using var __ = plugins;
        using var ___ = channelStore;

        // 1. TotalNeedsAttentionCount ignores disabled channels and expired pending requests.
        bots.MutateChannels(bot.Id, list =>
        {
            var ch = list.First(c => c.Id == activeBinding.Id);
            ch.Access.PendingRequests.Add(new ChannelPendingRequest { Code = "VALID-1", Sender = new ChannelIdentity { Id = "u1" }, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30) });
            ch.Access.PendingRequests.Add(new ChannelPendingRequest { Code = "EXPIRED-1", Sender = new ChannelIdentity { Id = "u2" }, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5) });
            list.Add(new BotChannelBinding
            {
                Id = "ch_disabled1",
                ProviderId = "octopus.channel-echo/echo",
                DisplayName = "Echo Disabled",
                Enabled = false,
                Access = new ChannelAccess
                {
                    PendingRequests =
                    [
                        new ChannelPendingRequest { Code = "DISABLED-1", Sender = new ChannelIdentity { Id = "u3" }, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30) },
                    ],
                },
            });
            return true;
        });
        Assert.Equal(1, bots.TotalNeedsAttentionCount());

        // 2. WireTarget re-wires when a new tab instance with the same ItemId replaces a closed tab.
        var sentFinals = new ConcurrentQueue<string>();
        using var turnBridge = new ChannelTurnBridge(
            bots,
            channelStore,
            (_, cmd, _) =>
            {
                if (cmd["op"]?.GetValue<string>() == "send")
                {
                    sentFinals.Enqueue(cmd["text"]?.GetValue<string>() ?? "");
                }
                return Task.FromResult(new ChannelSendResult(true, MessageId: "m-1"));
            },
            _ => new ChannelCapabilities { Streaming = new ChannelStreamingCapabilities { Mode = "none" } },
            _ => "octopus.channel-echo");

        var approvalSent = new ConcurrentQueue<string>();
        using var approvalBridge = new ChannelApprovalBridge(
            bots,
            turnBridge,
            (_, cmd, _) =>
            {
                approvalSent.Enqueue(cmd["text"]?.GetValue<string>() ?? "");
                return Task.FromResult(new ChannelSendResult(true, MessageId: "ap-1"));
            },
            _ => new ChannelCapabilities(),
            (_, _) => "dm:owner");

        var oldTab = new FakeTurnTarget("chat-reopen-1");
        turnBridge.WireTarget(oldTab);
        approvalBridge.WireTarget(oldTab);

        var newTab = new FakeTurnTarget("chat-reopen-1");
        turnBridge.WireTarget(newTab);
        approvalBridge.WireTarget(newTab);

        turnBridge.RegisterOrigin(new ChannelTurnOrigin(
            "op-reopen", bot.Id, activeBinding.Id, activeBinding.ProviderId, "Echo", "dm:owner", "Owner",
            IsGroup: false, "owner", "Owner", IsOwner: true, "in-1", newTab.ItemId, DateTimeOffset.UtcNow));

        // Events on the old (closed) tab must be ignored; events on the new (reopened) tab must be handled.
        oldTab.EmitStart("op-reopen");
        Assert.False(turnBridge.TryGetActiveOriginForChat(newTab.ItemId, out var ignoredOrigin));
        Assert.Null(ignoredOrigin);

        newTab.EmitStart("op-reopen");
        Assert.True(turnBridge.TryGetActiveOriginForChat(newTab.ItemId, out var activeOrigin));
        Assert.NotNull(activeOrigin);

        newTab.EmitApproval(new AgentGuiPendingApproval(
            "ap-reopen-1",
            newTab.ItemId,
            "Run script",
            "echo hi",
            null,
            [new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" }],
            _ => { }));
        await WaitUntilAsync(() => Task.FromResult(!approvalSent.IsEmpty), 3000);

        newTab.EmitFinish("op-reopen", "Reopened tab final reply");
        await WaitUntilAsync(() => Task.FromResult(sentFinals.Any(t => t.Contains("Reopened tab final reply"))), 3000);

        // 3. Setup wizard blocks Step 2 -> Step 3 when required form fields are blank, and CleanupBindingAsync removes secrets & state.
        using var wizard = new ChannelSetupDialogViewModel(bot, bots, runtime);
        var provider = Assert.Single(wizard.Providers);
        wizard.SelectProvider(provider);
        Assert.Equal(2, wizard.Step);

        wizard.NextToStep3Command.Execute(null);
        Assert.Equal(2, wizard.Step);
        Assert.True(wizard.HasError);
        Assert.Contains("Token", wizard.StatusMessage ?? "", StringComparison.OrdinalIgnoreCase);

        wizard.AuthFields[0].Value = "tok_valid_123";
        wizard.NextToStep3Command.Execute(null);
        Assert.Equal(3, wizard.Step);
        Assert.False(wizard.HasError);

        // Save credentials & state, then verify CleanupBindingAsync deletes both.
        await runtime.SaveCredentialsAsync(activeBinding.Id, new Dictionary<string, string> { ["token"] = "tok_secret_xyz" }, ct);
        channelStore.Update(activeBinding.Id, d => d.DailyTurnCount = 5);
        channelStore.Flush();
        Assert.NotEmpty(await JsonBotChannelStore.LoadCredentialsBundleAsync(secrets, activeBinding.Id, ct));

        await runtime.CleanupBindingAsync(activeBinding.Id, activeBinding.ProviderId, ct);
        Assert.Empty(await JsonBotChannelStore.LoadCredentialsBundleAsync(secrets, activeBinding.Id, ct));
        Assert.Equal(0, channelStore.Read(activeBinding.Id).DailyTurnCount);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (await predicate().ConfigureAwait(false)) return;
            await Task.Delay(30).ConfigureAwait(false);
        }
        throw new TimeoutException("Condition did not become true within timeout.");
    }
}
