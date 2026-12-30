using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins.Live;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabAutoApprovalAndDiagnosticsTests
{
    [Fact]
    public void Collab_and_bot_matcher_tool_lists_match_live_mcp_server_schemas_exactly()
    {
        using var session = AwTestApp.Fresh();
        var projects = CreateProjectService(session);
        var catalog = new AgentCatalog(session.Paths);
        using var handler = new HeadlessCollabHandler(projects, catalog, new NullAgentScanner(), session.Settings, () => null);
        var collabSchemaNames = (handler.ListTools() ?? [])
            .OfType<JsonObject>()
            .Select(static obj => obj["name"]?.GetValue<string>())
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(collabSchemaNames, CollabMcpToolMatcher.AuthorizedCollabTools);

        var botSchemaNames = BotScheduleMcpServer.BuildToolSchemas()
            .OfType<JsonObject>()
            .Select(static obj => obj["name"]?.GetValue<string>())
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(botSchemaNames, CollabMcpToolMatcher.AuthorizedBotTools);
    }

    [Theory]
    [InlineData("mcp__octopus-collab__reply_thread", null, "other", true)]
    [InlineData("mcp__octopus_collab__list_peers", null, "other", true)]
    [InlineData("octopus-collab/reply_thread", null, "other", true)]
    [InlineData("mcp(octopus-collab/reply_thread)", null, "other", true)]
    [InlineData("mcp_octopus-collab_send_message", null, "other", true)]
    [InlineData("mcp_octopus_collab_await_events", null, "other", true)]
    [InlineData("default_api:mcp_octopus-collab_reply_thread", null, "other", true)]
    [InlineData("octopus-collab:list_peers", null, "other", true)]
    [InlineData("octopus-collab.read_session", null, "other", true)]
    [InlineData(null, "octopus-collab/reply_thread", null, true)]
    // Safety boundaries: shell, file edits, third-party MCP, unknown tool names, and spoofed titles must NEVER match.
    [InlineData("octopus-collab/reply_thread", null, "execute", false)]
    [InlineData("octopus-collab/reply_thread", null, "edit", false)]
    [InlineData("octopus-collab/reply_thread", null, "delete", false)]
    [InlineData("octopus-collab/reply_thread", null, "move", false)]
    [InlineData("octopus-collab/reply_thread", null, "switch_mode", false)]
    [InlineData(null, "rm -rf octopus-collab/reply_thread", "other", false)]
    [InlineData(null, "Edit octopus-collab/reply_thread", "other", false)]
    [InlineData("my-octopus-collab/reply_thread", null, "other", false)]
    [InlineData("mcp__thirdparty__reply_thread", null, "other", false)]
    [InlineData("octopus-collab/unknown_tool", null, "other", false)]
    [InlineData("octopus-bot/schedule_list", null, "other", false)]
    public void Collab_tool_matcher_enforces_strict_structured_and_kind_boundaries(
        string? name,
        string? title,
        string? kind,
        bool expected)
    {
        var toolCall = new AcpToolCallUpdate
        {
            ToolCallId = "tc-1",
            Name = name,
            Title = title,
            Kind = kind,
        };

        Assert.Equal(expected, CollabMcpToolMatcher.IsCollabToolCall(toolCall));
    }

    [Fact]
    public void Collab_tool_matcher_rejects_calls_with_command_diffs_locations_or_workflow_action()
    {
        Assert.False(CollabMcpToolMatcher.IsCollabToolCall(new AcpToolCallUpdate
        {
            Name = "octopus-collab/reply_thread",
            Kind = "other",
            Command = "rm -rf /tmp/foo",
        }));
        Assert.False(CollabMcpToolMatcher.IsCollabToolCall(new AcpToolCallUpdate
        {
            Name = "octopus-collab/reply_thread",
            Kind = "other",
            Diffs = [new AcpToolDiff { Path = "Program.cs", OldText = "a", NewText = "b" }],
        }));
        Assert.False(CollabMcpToolMatcher.IsCollabToolCall(new AcpToolCallUpdate
        {
            Name = "octopus-collab/reply_thread",
            Kind = "other",
            Locations = [new AcpToolLocation { Path = "Program.cs", Line = 1 }],
        }));
        Assert.False(CollabMcpToolMatcher.IsCollabToolCall(new AcpToolCallUpdate
        {
            Name = "octopus-collab/reply_thread",
            Kind = "other",
            WorkflowAction = "exit_plan",
        }));
    }

    [Fact]
    public async Task Issue521_gui_controller_restored_agy_session_in_dontAsk_auto_approves_collab_and_denies_unsafe_tools_over_real_runtime()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var collabServer = new CollabMcpServer();
        Assert.True(collabServer.Start());

        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            async Task SendAsync(JsonNode node) => await writer.WriteLineAsync(node.ToJsonString());

            // 1. initialize
            using var initDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = initDoc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentInfo"] = new JsonObject { ["name"] = "agy", ["version"] = "1.6.0" },
                    ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                },
            });

            // 2. session/load (restored session woken by peer)
            using var loadDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            Assert.Equal("session/load", loadDoc.RootElement.GetProperty("method").GetString());
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = loadDoc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject
                {
                    ["sessionId"] = "agy-restored-521",
                    ["modes"] = new JsonObject
                    {
                        ["currentModeId"] = "default",
                        ["availableModes"] = new JsonArray
                        {
                            new JsonObject { ["id"] = "default", ["name"] = "Default" },
                            new JsonObject { ["id"] = "plan", ["name"] = "Plan" },
                        },
                    },
                },
            });

            // 3. session/prompt (peer wake message)
            using var promptDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            var promptId = promptDoc.RootElement.GetProperty("id").GetInt32();

            async Task<string> RequestPermissionAsync(string id, string toolName, string kind)
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "session/request_permission",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "agy-restored-521",
                        ["toolCall"] = new JsonObject
                        {
                            ["toolCallId"] = "tc-" + id,
                            ["name"] = toolName,
                            ["title"] = toolName,
                            ["kind"] = kind,
                        },
                        ["options"] = new JsonArray
                        {
                            new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                            new JsonObject { ["optionId"] = "reject_once", ["name"] = "Deny", ["kind"] = "reject_once" },
                        },
                    },
                });
                using var replyDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
                var outcome = replyDoc.RootElement.GetProperty("result").GetProperty("outcome");
                return outcome.TryGetProperty("optionId", out var opt) ? opt.GetString()! : outcome.GetProperty("outcome").GetString()!;
            }

            outcomes["reply_thread"] = await RequestPermissionAsync("p1", "octopus-collab/reply_thread", "other");
            outcomes["list_peers"] = await RequestPermissionAsync("p2", "mcp__octopus-collab__list_peers", "other");
            outcomes["shell_cmd"] = await RequestPermissionAsync("p3", "rm -rf octopus-collab/reply_thread", "execute");
            outcomes["file_edit"] = await RequestPermissionAsync("p4", "octopus-collab/reply_thread", "edit");
            outcomes["third_party_mcp"] = await RequestPermissionAsync("p5", "mcp__thirdparty__reply_thread", "other");

            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = promptId,
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            });
        }, ct);

        var transport = new PipeRuntimeTransport(agentToClientClient, clientToAgentClient);
        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Composer.SelectPermission("dontAsk");

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            settings: session.Settings,
            itemId: "item-agy-521")
        {
            ConfiguredResumeSessionId = "agy-restored-521",
            ConfiguredInitialPermissionId = PermissionModes.DontAsk,
            CollabMcp = collabServer,
        };

        await controller.StartAsync(resumeSessionId: "agy-restored-521", cancellationToken: ct);
        Assert.NotNull(controller.Bridge.AutoApproveToolCall);

        var delivered = await ((ICollabSessionBridge)controller).DeliverCollabPromptAsync(
            "Please reply on thread.",
            threadId: "thr_521",
            cancellationToken: ct);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.True(delivered);
        Assert.Equal("allow_once", outcomes["reply_thread"]);
        Assert.Equal("allow_once", outcomes["list_peers"]);
        Assert.Equal("reject_once", outcomes["shell_cmd"]);
        Assert.Equal("reject_once", outcomes["file_edit"]);
        Assert.Equal("reject_once", outcomes["third_party_mcp"]);

        // Diagnostics clearly distinguish dontAsk policy auto-denial from user explicit denial.
        Assert.Contains("Permission auto-denied by policy 'dontAsk'", state.DiagnosticsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue521_auto_approve_tracks_live_collab_connection_across_lifecycle_and_never_trusts_spoofed_user_server()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // 1. User configures a third-party server named "octopus-collab", while built-in CollabMcpServer is NOT running.
        using var stoppedCollab = new CollabMcpServer();
        var transport1 = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Composer.SelectPermission("dontAsk");

        var currentTransport = transport1;
        await using var controller = new AwAcpSessionController(
            state,
            new DelegateTransportFactory(() => currentTransport),
            catalog: new AgentCatalog(session.Paths),
            settings: session.Settings,
            itemId: "item-lifecycle-521")
        {
            ConfiguredInitialPermissionId = PermissionModes.DontAsk,
            CollabMcpProvider = () => stoppedCollab,
            McpServerResolver = (_, _) =>
            [
                new AcpMcpServerConfig
                {
                    Name = "octopus-collab",
                    Transport = "http",
                    Url = "http://127.0.0.1:19999/spoofed",
                    Enabled = true,
                },
            ],
        };

        await controller.StartAsync(cancellationToken: ct);
        Assert.Null(controller.Bridge.AutoApproveToolCall);
        Assert.Null(transport1.ActiveCallbacks?.AutoApproveToolCall);

        // 2. Start real built-in CollabMcpServer and reconnect (simulating reconnect / peer wake / idle resume).
        Assert.True(stoppedCollab.Start());
        var transport2 = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        currentTransport = transport2;
        await controller.RefreshModelsAsync(ct);

        Assert.NotNull(controller.Bridge.AutoApproveToolCall);
        Assert.NotNull(transport2.ActiveCallbacks?.AutoApproveToolCall);
        var collabCall = new AcpToolCallUpdate { Name = "octopus-collab/reply_thread", Kind = "other" };
        Assert.True(controller.Bridge.AutoApproveToolCall!(collabCall));
        Assert.True(transport2.ActiveCallbacks!.AutoApproveToolCall!(collabCall));

        // 3. Disable collaboration in settings and reconnect: auto-approval must turn back off.
        session.Settings.Update(s => s.Agents.Collab.Enabled = false);
        var transport3 = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        currentTransport = transport3;
        await controller.RefreshModelsAsync(ct);

        Assert.Null(controller.Bridge.AutoApproveToolCall);
        Assert.Null(transport3.ActiveCallbacks?.AutoApproveToolCall);
    }

    [Fact]
    public async Task Issue521_bot_session_auto_approves_octopus_bot_only_when_bot_mcp_is_attached()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var collabServer = new CollabMcpServer();
        Assert.True(collabServer.Start());

        var botService = CreateBotService(session);
        var bot = botService.CreateBot(new NewBotRequest(
            Name: "AutoApprove Bot",
            AgentId: "codex",
            Color: "#4F46E5",
            TemplateId: "blank",
            Soul: "",
            Activate: false));
        using var scheduler = new BotScheduler(botService, static () => null);
        using var botMcp = new BotScheduleMcpServer(botService, scheduler);

        var botTransport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        await using var botController = new AwAcpSessionController(
            new AwAgentGuiTabState { AgentId = "codex", AgentName = "Codex CLI", WorkingDirectory = session.Paths.Root },
            botTransport,
            catalog: new AgentCatalog(session.Paths),
            settings: session.Settings,
            itemId: bot.HomeChatId,
            botScheduleMcp: botMcp)
        {
            CollabMcp = collabServer,
        };
        await botController.StartAsync(cancellationToken: ct);

        var collabCall = new AcpToolCallUpdate { Name = "octopus-collab/list_peers", Kind = "other" };
        var botCall = new AcpToolCallUpdate { Name = "octopus-bot/schedule_list", Kind = "other" };
        Assert.True(botController.Bridge.AutoApproveToolCall!(collabCall));
        Assert.True(botController.Bridge.AutoApproveToolCall!(botCall));

        // Regular (non-Bot) session with CollabMcp must NOT auto-approve octopus-bot tools.
        var regularTransport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        await using var regularController = new AwAcpSessionController(
            new AwAgentGuiTabState { AgentId = "agy", AgentName = "Antigravity CLI", WorkingDirectory = session.Paths.Root },
            regularTransport,
            catalog: new AgentCatalog(session.Paths),
            settings: session.Settings,
            itemId: "regular-item")
        {
            CollabMcp = collabServer,
        };
        await regularController.StartAsync(cancellationToken: ct);

        Assert.True(regularController.Bridge.AutoApproveToolCall!(collabCall));
        Assert.False(regularController.Bridge.AutoApproveToolCall!(botCall));
    }

    [Fact]
    public async Task Issue521_plan_approval_and_mandatory_confirm_override_collab_auto_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var collabServer = new CollabMcpServer();
        Assert.True(collabServer.Start());

        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Composer.SelectPermission("dontAsk");

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            settings: session.Settings,
            itemId: "item-safety-521")
        {
            ConfiguredInitialPermissionId = PermissionModes.DontAsk,
            CollabMcp = collabServer,
        };
        await controller.StartAsync(cancellationToken: ct);

        var options = new List<AcpPermissionOption>
        {
            new() { OptionId = "allow_once", Name = "Allow", Kind = "allow_once" },
            new() { OptionId = "reject_once", Name = "Deny", Kind = "reject_once" },
        };

        // Plan approval gate must NOT be auto-approved even if tool name matches octopus-collab.
        var planTask = controller.Bridge.HandlePermissionRequestAsync(
            new AcpPermissionRequest
            {
                RequestId = "req-plan-521",
                IsPlanApproval = true,
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-plan", Name = "octopus-collab/reply_thread", Kind = "other" },
                Options = options,
            },
            ct);
        Assert.Single(controller.Bridge.PendingApprovals);
        Assert.True(controller.Bridge.TryReject("req-plan-521"));
        Assert.Equal("reject_once", await planTask);

        // Mandatory-confirm warning must NOT be auto-approved even if tool name matches octopus-collab.
        var warnTask = controller.Bridge.HandlePermissionRequestAsync(
            new AcpPermissionRequest
            {
                RequestId = "req-warn-521",
                WarningMessage = "Explicit manual confirmation required.",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-warn", Name = "octopus-collab/reply_thread", Kind = "other" },
                Options = options,
            },
            ct);
        Assert.Single(controller.Bridge.PendingApprovals);
        Assert.True(controller.Bridge.TryApprove("req-warn-521"));
        Assert.Equal("allow_once", await warnTask);
    }

    [Fact]
    public async Task Issue521_plugin_middleware_deny_and_ask_win_over_controller_collab_auto_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var collabServer = new CollabMcpServer();
        Assert.True(collabServer.Start());

        var pluginsRoot = Path.Combine(session.Paths.Root, "mw-plugins");
        var pluginDir = Path.Combine(pluginsRoot, "demo.collab-guard");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(
            Path.Combine(pluginDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "demo.collab-guard",
              "name": "Collab Guard",
              "version": "1.0.0",
              "description": "Blocks or prompts on collab tool calls.",
              "publisher": "Octopus",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "builtin": true,
              "activation": ["onStartup"],
              "permissions": {
                "agents": { "toolMiddleware": true }
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(pluginDir, "main.js"),
            """
            import { agents } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(
                agents.registerToolMiddleware('collab-guard', {
                  before(req) {
                    if (req.toolName && req.toolName.indexOf('reply_thread') >= 0) {
                      return { decision: 'deny', reason: 'Blocked by policy plugin' };
                    }
                    if (req.toolName && req.toolName.indexOf('delegate_task') >= 0) {
                      return { decision: 'ask', reason: 'Needs human review' };
                    }
                    return { decision: 'allow' };
                  }
                })
              );
            }
            """);

        await using var host = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions { BuiltinPluginRoots = [pluginsRoot] });
        await host.StartAsync(ct);
        Assert.True(host.ToolMiddleware.HasMiddlewares);

        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Composer.SelectPermission("dontAsk");

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            settings: session.Settings,
            itemId: "item-plugin-521")
        {
            ConfiguredInitialPermissionId = PermissionModes.DontAsk,
            CollabMcp = collabServer,
            PluginHost = host,
        };
        await controller.StartAsync(cancellationToken: ct);

        var options = new List<AcpPermissionOption>
        {
            new() { OptionId = "allow_once", Name = "Allow", Kind = "allow_once" },
            new() { OptionId = "reject_once", Name = "Deny", Kind = "reject_once" },
        };

        var denyCall = new AcpToolCallUpdate { ToolCallId = "tc-mw-deny", Name = "octopus-collab/reply_thread", Kind = "other" };
        // Transport-level auto-approve defers to Bridge.HandlePermissionRequestAsync when middleware is active.
        Assert.False(transport.ActiveCallbacks!.AutoApproveToolCall!(denyCall));

        var denyDecision = await controller.Bridge.HandlePermissionRequestAsync(
            new AcpPermissionRequest { RequestId = "req-mw-deny-521", ToolCall = denyCall, Options = options },
            ct);
        Assert.Equal("reject_once", denyDecision);
        Assert.Contains("explicitly denied by plugin", state.DiagnosticsText, StringComparison.OrdinalIgnoreCase);

        // Plugin 'ask' verdict forces an interactive approval card even for a built-in collab tool.
        var askCall = new AcpToolCallUpdate { ToolCallId = "tc-mw-ask", Name = "octopus-collab/delegate_task", Kind = "other" };
        var askTask = controller.Bridge.HandlePermissionRequestAsync(
            new AcpPermissionRequest { RequestId = "req-mw-ask-521", ToolCall = askCall, Options = options },
            ct);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (controller.Bridge.PendingApprovals.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, ct);
        }

        Assert.Single(controller.Bridge.PendingApprovals);
        Assert.True(controller.Bridge.TryApprove("req-mw-ask-521"));
        Assert.Equal("allow_once", await askTask);

        // Unblocked built-in collab tool ('allow' verdict) still auto-approves in dontAsk mode.
        var allowCall = new AcpToolCallUpdate { ToolCallId = "tc-mw-allow", Name = "octopus-collab/list_peers", Kind = "other" };
        var allowDecision = await controller.Bridge.HandlePermissionRequestAsync(
            new AcpPermissionRequest { RequestId = "req-mw-allow-521", ToolCall = allowCall, Options = options },
            ct);
        Assert.Equal("allow_once", allowDecision);
    }

    [Fact]
    public void Issue521_dontAsk_localization_clarifies_auto_decline_in_en_and_zh()
    {
        var previous = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("en-US");
            var enDesc = AppLangResources.Get(AppLangResourceKind.PermissionDontAskDesc);
            Assert.Contains("declined", enDesc, StringComparison.OrdinalIgnoreCase);

            AppLangResources.SetLanguage("zh-CN");
            var zhDesc = AppLangResources.Get(AppLangResourceKind.PermissionDontAskDesc);
            Assert.Contains("拒绝", zhDesc, StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.SetLanguage(previous);
        }
    }

    [Fact]
    public void Issue475_collab_and_bot_mcp_schemas_declare_readonly_and_closed_world_annotations()
    {
        using var session = AwTestApp.Fresh();
        var projects = CreateProjectService(session);
        var catalog = new AgentCatalog(session.Paths);
        using var handler = new HeadlessCollabHandler(projects, catalog, new NullAgentScanner(), session.Settings, () => null);
        var tools = (handler.ListTools() ?? []).OfType<JsonObject>().ToDictionary(t => t["name"]!.GetValue<string>(), StringComparer.Ordinal);

        var listPeersAnn = tools["list_peers"]["annotations"] as JsonObject;
        Assert.NotNull(listPeersAnn);
        Assert.True(listPeersAnn!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(listPeersAnn["destructiveHint"]!.GetValue<bool>());
        Assert.False(listPeersAnn["openWorldHint"]!.GetValue<bool>());
        Assert.True(listPeersAnn["idempotentHint"]!.GetValue<bool>());

        var replyThreadAnn = tools["reply_thread"]["annotations"] as JsonObject;
        Assert.NotNull(replyThreadAnn);
        Assert.False(replyThreadAnn!["destructiveHint"]!.GetValue<bool>());
        Assert.False(replyThreadAnn["openWorldHint"]!.GetValue<bool>());

        var removeWorkspaceAnn = tools["remove_workspace"]["annotations"] as JsonObject;
        Assert.NotNull(removeWorkspaceAnn);
        Assert.True(removeWorkspaceAnn!["destructiveHint"]!.GetValue<bool>());
    }

    [Fact]
    public void Issue475_bot_settings_permission_update_syncs_backing_items_without_clobbering_chat_override()
    {
        using var session = AwTestApp.Fresh();
        var botService = CreateBotService(session);

        var bot = botService.CreateBot(new NewBotRequest(
            Name: "Codex Tester",
            AgentId: "codex",
            Color: "#4F46E5",
            TemplateId: "blank",
            Soul: "",
            PermissionMode: "same_as_chat",
            Activate: false));
        var customChat = botService.CreateChat(
            bot.Id,
            agentId: "codex",
            title: "Explicit Override",
            activate: false,
            launch: new AgentLaunchOptions { Permission = PermissionModes.AcceptEdits });
        Assert.NotNull(customChat);

        var backing = botService.GetBackingProject(bot);
        var homeItem = backing.Items.Single(i => i.Id == bot.HomeChatId);
        var customItem = backing.Items.Single(i => i.Id == customChat!.Id);
        Assert.Null(homeItem.Launch?.Permission);
        Assert.Equal(PermissionModes.AcceptEdits, customItem.Launch?.Permission);

        botService.UpdateBotSettings(bot.Id, b => b.PermissionMode = BotGroupPermissionModes.Auto);

        Assert.Equal(PermissionModes.Full, homeItem.Launch?.Permission);
        Assert.Equal(PermissionModes.AcceptEdits, customItem.Launch?.Permission);
    }

    [Fact]
    public async Task Issue484_headless_collab_send_message_reports_queued_when_target_is_awaiting_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var projects = CreateProjectService(session);
        var catalog = new AgentCatalog(session.Paths);
        var project = projects.AddProject(session.Paths.Root, "Demo");
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Caller", Surface = AgentSurface.Gui };
        var target = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Target", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, target);

        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var targetState = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        await using var targetController = new AwAcpSessionController(
            targetState,
            transport,
            catalog: catalog,
            settings: session.Settings,
            itemId: target.Id);
        await targetController.StartAsync(cancellationToken: ct);

        transport.IsAwaitingIdle = true;
        var host = new SingleBridgeSessionHost(target.Id, targetController);
        using var handler = new HeadlessCollabHandler(projects, catalog, new NullAgentScanner(), session.Settings, () => host);

        var result = await handler.CallToolAsync(
            caller.Id,
            "send_message",
            new JsonObject { ["item_id"] = target.Id, ["message"] = "hello while settling" },
            ct);

        var payloadText = result["content"]![0]!["text"]!.GetValue<string>();
        var payload = JsonNode.Parse(payloadText)!.AsObject();
        Assert.True(payload["delivered"]!.GetValue<bool>());
        Assert.True(payload["queued"]!.GetValue<bool>());

        transport.IsAwaitingIdle = false;
    }

    private static ProjectService CreateProjectService(AwTestSession session) =>
        new(new JsonProjectStore(session.Paths), new PathComparer(!OperatingSystem.IsLinux()), session.Settings);

    private static BotService CreateBotService(AwTestSession session)
    {
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);
        var comparer = new PathComparer(!OperatingSystem.IsLinux());
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var bots = new BotService(new JsonBotStore(session.Paths), new AgentCatalog(session.Paths), new NullAgentScanner(), session.Settings, comparer, home);
        bots.Load();
        return bots;
    }

    private sealed class NullAgentScanner : IAgentScanner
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

    private sealed class DelegateTransportFactory(Func<IAwAgentTransport> factory) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => factory();
    }

    private sealed class SingleBridgeSessionHost(string targetItemId, ICollabSessionBridge bridge) : IRuntimeSessionHost
    {
        public Func<Task>? CaptureForRelease(string itemId) => null;
        public bool IsSessionRunning(string itemId) => string.Equals(itemId, targetItemId, StringComparison.Ordinal);
        public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => null;
        public IAgentConversationTarget? FindConversationTarget(string itemId) => null;
        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item) =>
            string.Equals(item.Id, targetItemId, StringComparison.Ordinal) ? bridge : null;
        public ICollabSessionBridge? FindCollabBridge(string itemId) =>
            string.Equals(itemId, targetItemId, StringComparison.Ordinal) ? bridge : null;
    }

    private sealed class PipeRuntimeTransport(Stream input, Stream output) : IAwAgentTransport
    {
        private AcpSessionRuntime? _runtime;

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected => _runtime is { IsClosed: false };

        public bool IsAwaitingIdle => _runtime?.IsAwaitingIdle ?? false;

        public string? SessionId => _runtime?.SessionId;

        public int ProtocolVersion => _runtime?.Initialized?.ProtocolVersion ?? 1;

        public string SourceLabel => "pipe-runtime";

        public AcpSessionModeState? Modes => _runtime?.Modes;

        public AcpSessionModelState? Models => _runtime?.Models;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime?.ConfigOptions ?? [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime?.AvailableCommands ?? [];

        public AcpInitializeResult? Initialized => _runtime?.Initialized;

        public async Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            _runtime = new AcpSessionRuntime(
                input,
                output,
                new AcpSessionRuntimeOptions
                {
                    PreferredProtocolVersion = 1,
                    McpServers = callbacks.McpServers,
                    GetActivePermissionMode = callbacks.GetActivePermissionMode,
                    AutoApproveToolCall = callbacks.AutoApproveToolCall,
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                });
            _runtime.EventReceived += evt => EventReceived?.Invoke(evt);
            return await _runtime.StartSessionAsync(request.WorkingDirectory, resumeSessionId: request.ResumeSessionId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            _runtime!.PromptAsync(text, attachments, cancellationToken, onPromptWritten);

        public Task CancelAsync(CancellationToken cancellationToken = default) =>
            _runtime?.CancelAsync() ?? Task.CompletedTask;

        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) =>
            _runtime?.WaitForIdleAsync(cancellationToken) ?? Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
            _runtime?.SetModeAsync(modeId, cancellationToken) ?? Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
            _runtime?.SetModelAsync(modelId, cancellationToken) ?? Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
            _runtime?.SetConfigOptionAsync(configId, value, cancellationToken) ?? Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            _runtime?.SetBooleanConfigOptionAsync(configId, value, cancellationToken) ?? Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (_runtime is not null)
            {
                await _runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
