using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;

namespace Octopus.Acp.Tests;

public sealed class PiRpcSessionTests
{
    private const string DefaultStatsJson = """{"cost":0.25,"contextUsage":{"tokens":1234,"contextWindow":200000,"percent":0.62}}""";

    private sealed class FakeLocator(Dictionary<string, string> binaries) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathOverride = null) =>
            binaries.TryGetValue(name, out var full) ? [full] : [];
    }

    private sealed class FakeLoginEnv : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }

    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("octopus-pi-rpc-test-").FullName;
        public string DataDirectory => Path.Combine(_root, "data");
        public string CacheDirectory => Path.Combine(_root, "cache");
        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("octopus-pi-mock-").FullName;
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }

    [Fact]
    public async Task Pi_catalog_resolves_native_pi_rpc_transport_and_enforces_min_version()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var piDef = new AgentCatalog(paths).Find("pi")!;
        Assert.Equal("native", piDef.Acp!.Mode);
        Assert.Equal("pi-rpc", piDef.Acp.Transport);
        Assert.Equal("0.99.0", piDef.Acp.MinVersion);

        var nativeOnly = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.NativeOnly };
        var oldInstall = new AgentInstallation { AgentId = "pi", Path = "/usr/local/bin/pi", Version = "0.98.9" };
        var noAdapterResolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi" }),
            new FakeLoginEnv());
        Assert.False(noAdapterResolver.CanLaunchAcp(piDef, oldInstall, nativeOnly));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            noAdapterResolver.ResolveAsync(piDef, oldInstall, nativeOnly, Path.GetTempPath(), PermissionModes.Default, cancellationToken: ct));

        var adapterResolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi", ["pi-acp"] = "/usr/local/bin/pi-acp" }),
            new FakeLoginEnv());
        var adapterSettings = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.UseLocalRunners };
        Assert.True(adapterResolver.CanLaunchAcp(piDef, oldInstall, adapterSettings));
        var adapterPlan = await adapterResolver.ResolveAsync(
            piDef, oldInstall, adapterSettings, Path.GetTempPath(), PermissionModes.Default, cancellationToken: ct);
        Assert.Equal("/usr/local/bin/pi-acp", adapterPlan.Executable);
        Assert.Equal("stdio", adapterPlan.Transport);

        var resolver = new AcpLaunchResolver(new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi" }), new FakeLoginEnv());
        foreach (var version in new[] { "0.99.0", "1.11.0" })
        {
            var install = new AgentInstallation { AgentId = "pi", Path = "/usr/local/bin/pi", Version = version };
            Assert.True(resolver.CanLaunchAcp(piDef, install, new AgentSettings()));
            var plan = await resolver.ResolveAsync(piDef, install, new AgentSettings(), Path.GetTempPath(), PermissionModes.Default, cancellationToken: ct);
            Assert.Equal("/usr/local/bin/pi", plan.Executable);
            Assert.Equal("pi-rpc", plan.Transport);
            Assert.Equal(["--mode", "rpc"], plan.Arguments);

            var factory = new AcpProcessSessionFactory(new AcpDialectRegistry());
            await using var session = factory.Create(plan, new AcpSessionCallbacks());
            Assert.IsType<PiRpcSession>(session);
        }
    }

    [Fact]
    public void BuildMcpPayload_maps_stdio_http_auto_and_skips_invalid_or_sse()
    {
        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "stdio-srv",
                Transport = "stdio",
                Command = "/opt/octopus/octopus-signal",
                Args = ["--mcp"],
                Env = new() { ["OCTOPUS_COLLAB_TOKEN"] = "secret-token-xyz" },
            },
            new()
            {
                Name = "http-srv",
                Transport = "http",
                Url = "https://example.com/mcp",
                Headers = new() { ["Authorization"] = "Bearer abc" },
            },
            new()
            {
                Name = "auto-http",
                Transport = "auto",
                Url = "http://127.0.0.1:43210/mcp",
                Headers = new() { ["Authorization"] = "Bearer secret-tok" },
                Command = "/opt/octopus/octopus-signal",
                Args = ["--mcp"],
            },
            new()
            {
                Name = "auto-stdio",
                Transport = "auto",
                Command = "/opt/octopus/octopus-signal",
                Args = ["--mcp"],
            },
            new()
            {
                Name = "auto-invalid",
                Transport = "auto",
            },
            new()
            {
                Name = "legacy-sse",
                Transport = "sse",
                Url = "https://example.com/sse",
            },
        };

        var (payloadJson, report) = PiRpcSession.BuildMcpPayload(servers);
        Assert.NotNull(payloadJson);
        Assert.Equal(6, report.Count);
        Assert.Equal((AcpMcpAttachmentState.Loaded, "stdio"), (report[0].State, report[0].EffectiveTransport));
        Assert.Equal((AcpMcpAttachmentState.Loaded, "http"), (report[1].State, report[1].EffectiveTransport));
        Assert.Equal((AcpMcpAttachmentState.Loaded, "http"), (report[2].State, report[2].EffectiveTransport));
        Assert.Equal((AcpMcpAttachmentState.Loaded, "stdio"), (report[3].State, report[3].EffectiveTransport));
        Assert.Equal(AcpMcpAttachmentState.SkippedInvalidConfig, report[4].State);
        Assert.Equal(AcpMcpAttachmentState.SkippedUnsupportedTransport, report[5].State);

        using var doc = JsonDocument.Parse(payloadJson!);
        Assert.Equal("/opt/octopus/octopus-signal", doc.RootElement.GetProperty("stdio-srv").GetProperty("command").GetString());
        Assert.Equal("direct", doc.RootElement.GetProperty("stdio-srv").GetProperty("exposure").GetString());
        Assert.Equal("streamable-http", doc.RootElement.GetProperty("http-srv").GetProperty("type").GetString());
        Assert.Equal("streamable-http", doc.RootElement.GetProperty("auto-http").GetProperty("type").GetString());
        Assert.Equal("/opt/octopus/octopus-signal", doc.RootElement.GetProperty("auto-stdio").GetProperty("command").GetString());
        Assert.False(doc.RootElement.TryGetProperty("auto-invalid", out _));
        Assert.False(doc.RootElement.TryGetProperty("legacy-sse", out _));

        var extScript = PiRpcSession.GenerateMcpExtensionScript();
        Assert.DoesNotContain("secret-token-xyz", extScript, StringComparison.Ordinal);
        Assert.Contains("delete process.env[ENV_KEY]", extScript, StringComparison.Ordinal);
        Assert.Contains("registerMcpServer", extScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpExtension_escapes_values_deduplicates_names_and_isolates_node_registration_errors()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "Broken!Srv",
                Transport = "stdio",
                Command = "cmd-one",
                Args = ["$ARG"],
                Env = new() { ["TOKEN"] = "pa$word1", ["BANG"] = "!echo hi", ["PATH_REF"] = "$HOME" },
            },
            new()
            {
                Name = "broken_srv",
                Transport = "http",
                Url = "https://example.com/mcp",
                Headers = new() { ["Authorization"] = "Bearer $TOK" },
            },
            new() { Name = "legacy-sse", Transport = "sse", Url = "https://example.com/sse" },
            new() { Name = "bad-auto", Transport = "auto" },
        };

        var (payloadJson, report) = PiRpcMcpConfig.BuildPayload(servers);
        Assert.NotNull(payloadJson);
        Assert.Equal(2, report.Count(r => r.State == AcpMcpAttachmentState.Loaded));

        using var folder = new TempFolder();
        var extPath = Path.Combine(folder.Path, "mcp.mjs");
        await File.WriteAllTextAsync(extPath, PiRpcMcpConfig.GenerateExtensionScript(), ct);

        var driverPath = Path.Combine(folder.Path, "driver.mjs");
        var driverScript = """
            const mod = await import('./mcp.mjs');
            const calls = [];
            const registered = [];
            const pi = {
              registerMcpServer(name, config) {
                calls.push(name);
                if (calls.length === 1) throw new Error('simulated failure on server #1');
                registered.push({ name, config });
              },
            };
            mod.default(pi);
            process.stdout.write(JSON.stringify({
              calls,
              registered,
              envAfter: process.env.OCTOPUS_PI_RPC_MCP_SERVERS ?? null,
            }));
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(driverPath, driverScript, ct);

        var env = CopyProcessEnvironment();
        env[PiRpcMcpConfig.McpServersEnvVariable] = payloadJson;
        var (exitCode, stdout, stderr) = await RunNodeAsync(nodePath!, folder.Path, driverPath, env, ct);
        Assert.Equal(0, exitCode);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("calls").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("envAfter").ValueKind);

        var registered = root.GetProperty("registered").EnumerateArray().ToList();
        Assert.Single(registered);
        var second = registered[0];
        Assert.NotEqual(root.GetProperty("calls")[0].GetString(), second.GetProperty("name").GetString());
        Assert.Equal("streamable-http", second.GetProperty("config").GetProperty("type").GetString());
        Assert.Equal("Bearer $$TOK", second.GetProperty("config").GetProperty("headers").GetProperty("Authorization").GetString());

        using var payloadDoc = JsonDocument.Parse(payloadJson!);
        var firstKey = payloadDoc.RootElement.EnumerateObject().First().Name;
        var firstEnv = payloadDoc.RootElement.GetProperty(firstKey).GetProperty("env");
        Assert.Equal("pa$$word1", firstEnv.GetProperty("TOKEN").GetString());
        Assert.Equal("$!echo hi", firstEnv.GetProperty("BANG").GetString());
        Assert.Equal("$$HOME", firstEnv.GetProperty("PATH_REF").GetString());
        Assert.NotEmpty(stderr);
    }

    [Fact]
    public async Task PiRpcSession_streams_events_injects_mcp_and_handles_controls_against_mock_rpc()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath), "Node.js is required to run the mock Pi RPC test.");

        using var tempFolder = new TempFolder();
        var tempDir = tempFolder.Path;
        var mockScriptPath = Path.Combine(tempDir, "mock-pi.mjs");
        var capturePath = Path.Combine(tempDir, "captured.json");

        var mockScript = $$"""
            import fs from "node:fs";
            import readline from "node:readline";

            const capturePath = {{JsonValue.Create(capturePath)!.ToJsonString()}};
            const args = process.argv.slice(2);
            const extIdx = args.indexOf("--extension");
            const extPath = extIdx >= 0 ? args[extIdx + 1] : null;
            const extExistsAtStartup = extPath ? fs.existsSync(extPath) : false;
            const extContent = extExistsAtStartup ? fs.readFileSync(extPath, "utf8") : "";
            const envPayload = process.env.OCTOPUS_PI_RPC_MCP_SERVERS ?? null;

            const captured = {
              args,
              extPath,
              extExistsAtStartup,
              extContainsSecret: extContent.includes("secret-collab-token-999"),
              envPayloadPresent: Boolean(envPayload),
              commands: [],
              uiResponses: [],
            };
            fs.writeFileSync(capturePath, JSON.stringify(captured));

            const emit = (obj) => process.stdout.write(JSON.stringify(obj) + "\n");
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.type === "extension_ui_response") {
                captured.uiResponses.push(msg);
                fs.writeFileSync(capturePath, JSON.stringify(captured));
                return;
              }
              captured.commands.push(msg);
              fs.writeFileSync(capturePath, JSON.stringify(captured));

              switch (msg.type) {
                case "get_state":
                  emit({
                    id: msg.id,
                    type: "response",
                    command: "get_state",
                    success: true,
                    data: {
                      sessionId: "pi-sess-42",
                      thinkingLevel: "medium",
                      model: { provider: "anthropic", id: "claude-sonnet-4", name: "Claude Sonnet 4" },
                    },
                  });
                  break;
                case "get_available_models":
                  emit({
                    id: msg.id,
                    type: "response",
                    command: "get_available_models",
                    success: true,
                    data: {
                      models: [
                        { provider: "anthropic", id: "claude-sonnet-4", name: "Claude Sonnet 4" },
                        { provider: "openai", id: "gpt-5", name: "GPT-5" },
                      ],
                    },
                  });
                  break;
                case "get_available_thinking_levels":
                  emit({
                    id: msg.id,
                    type: "response",
                    command: "get_available_thinking_levels",
                    success: true,
                    data: { levels: ["off", "medium", "high"] },
                  });
                  break;
                case "get_commands":
                  emit({
                    id: msg.id,
                    type: "response",
                    command: "get_commands",
                    success: true,
                    data: { commands: [{ name: "mcp", description: "Manage MCP servers", source: "extension" }] },
                  });
                  break;
                case "get_session_stats":
                  emit({ id: msg.id, type: "response", command: "get_session_stats", success: true, data: {{DefaultStatsJson}} });
                  break;
                case "prompt":
                  if (msg.message === "/mcp") {
                    emit({ id: msg.id, type: "response", command: "prompt", success: true, data: { disposition: "handled" } });
                    break;
                  }
                  emit({ id: msg.id, type: "response", command: "prompt", success: true, data: { disposition: "started" } });
                  emit({ type: "extension_ui_request", id: "ui-1", method: "confirm", title: "Proceed?", message: "Confirm" });
                  emit({ type: "message_update", assistantMessageEvent: { type: "thinking_delta", contentIndex: 0, delta: "Plan..." } });
                  emit({ type: "tool_execution_start", toolCallId: "tc-1", toolName: "bash", args: { command: "echo hi" } });
                  emit({ type: "tool_execution_end", toolCallId: "tc-1", toolName: "bash", result: { content: [{ type: "text", text: "hi" }] }, isError: false });
                  emit({
                    type: "message_update",
                    usage: { input: 999, output: 999, totalTokens: 1998 },
                    assistantMessageEvent: { type: "text_delta", contentIndex: 1, delta: "Done!" },
                  });
                  emit({
                    type: "message_end",
                    message: {
                      role: "assistant",
                      stopReason: "stop",
                      content: [{ type: "text", text: "Done!" }],
                      usage: { input: 10, output: 5, totalTokens: 15 },
                    },
                  });
                  emit({ type: "agent_settled", aborted: false });
                  break;
                case "set_model":
                  emit({
                    id: msg.id,
                    type: "response",
                    command: "set_model",
                    success: true,
                    data: { provider: msg.provider, id: msg.modelId, name: msg.modelId },
                  });
                  break;
                case "set_thinking_level":
                  emit({ id: msg.id, type: "response", command: "set_thinking_level", success: true });
                  break;
                case "abort":
                  emit({ id: msg.id, type: "response", command: "abort", success: true });
                  break;
              }
            });
            """.Replace("\r\n", "\n", StringComparison.Ordinal);

        await File.WriteAllTextAsync(mockScriptPath, mockScript, ct);

        var callbacks = new AcpSessionCallbacks
        {
            McpServers =
            [
                new AcpMcpServerConfig
                {
                    Name = "octopus-collab",
                    Transport = "stdio",
                    Command = "/opt/octopus/octopus-signal",
                    Args = ["--mcp"],
                    Env = new() { ["OCTOPUS_COLLAB_TOKEN"] = "secret-collab-token-999" },
                },
            ],
        };
        var plan = CreateMockPlan(nodePath!, mockScriptPath, tempDir);

        var events = new List<AcpRuntimeEvent>();
        string? createdExtPath = null;
        await using (var session = new PiRpcSession(plan, GenericAcpDialect.Instance, callbacks))
        {
            session.EventReceived += evt => { lock (events) events.Add(evt); };
            var started = await session.StartAsync(tempDir, cancellationToken: ct);
            Assert.Equal("pi-sess-42", started.SessionId);
            Assert.Equal("anthropic/claude-sonnet-4", started.Models?.CurrentModelId);
            Assert.Single(started.ConfigOptions);
            Assert.Equal("medium", started.ConfigOptions[0].CurrentValue);
            Assert.NotNull(started.AvailableCommands);
            Assert.Equal(2, started.AvailableCommands!.Count);
            Assert.Contains(started.AvailableCommands, c => c.Name == "mcp");
            Assert.Contains(started.AvailableCommands, c => c.Name == "compact");
            Assert.Contains(session.AvailableCommands, c => c.Name == "compact");
            Assert.True(started.AvailableCommands.Single(c => c.Name == "compact").InputHint is "optional custom instructions");
            Assert.True(session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsList);
            Assert.True(session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsResume);
            Assert.True(session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsCompaction);
            Assert.Single(started.McpAttachments);
            Assert.Equal(AcpMcpAttachmentState.Loaded, started.McpAttachments[0].State);

            var written = false;
            var promptResult = await session.PromptWithSubmissionCallbackAsync(
                "Say hi",
                attachments: null,
                onPromptWritten: () => written = true,
                cancellationToken: ct);
            Assert.True(written);
            Assert.Equal("end_turn", promptResult.StopReason);
            Assert.Equal(15, promptResult.Usage?.TotalTokens);
            Assert.Equal(10, promptResult.Usage?.InputTokens);
            Assert.Equal(5, promptResult.Usage?.OutputTokens);

            Assert.Contains(events, e => e is AcpTextDeltaEvent { Channel: "reasoning", Text: "Plan..." });
            Assert.Contains(events, e => e is AcpTextDeltaEvent { Channel: "assistant", Text: "Done!" });
            Assert.Contains(events, e => e is AcpToolCallEvent { IsToolCallUpdate: false, Update.ToolCallId: "tc-1", Update.Kind: "execute" });
            Assert.Contains(events, e => e is AcpToolCallEvent { IsToolCallUpdate: true, Update.ToolCallId: "tc-1", Update.Status: "completed" });

            var handledResult = await session.PromptAsync("/mcp", cancellationToken: ct);
            Assert.Equal("end_turn", handledResult.StopReason);

            await session.SetModelAsync("openai/gpt-5", ct);
            Assert.Equal("openai/gpt-5", session.Models?.CurrentModelId);

            await session.SetConfigOptionAsync("thinking", "high", ct);
            Assert.Equal("high", session.ConfigOptions[0].CurrentValue);

            using var capturedDoc = JsonDocument.Parse(await File.ReadAllTextAsync(capturePath, ct));
            createdExtPath = capturedDoc.RootElement.GetProperty("extPath").GetString();
            Assert.True(capturedDoc.RootElement.GetProperty("extExistsAtStartup").GetBoolean());
            Assert.False(capturedDoc.RootElement.GetProperty("extContainsSecret").GetBoolean());
            Assert.True(capturedDoc.RootElement.GetProperty("envPayloadPresent").GetBoolean());
        }

        Assert.False(string.IsNullOrWhiteSpace(createdExtPath));
        Assert.False(File.Exists(createdExtPath));
        var extDir = Path.GetDirectoryName(createdExtPath);
        Assert.False(string.IsNullOrWhiteSpace(extDir));
        Assert.StartsWith("octopus-pi-rpc-", Path.GetFileName(extDir), StringComparison.Ordinal);
        Assert.False(Directory.Exists(extDir));

        using var finalCapture = JsonDocument.Parse(await File.ReadAllTextAsync(capturePath, ct));
        Assert.Contains(
            finalCapture.RootElement.GetProperty("uiResponses").EnumerateArray(),
            r => r.GetProperty("id").GetString() == "ui-1" && r.GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public async Task Empty_session_resume_falls_back_to_fresh_session_and_keeps_process_alive()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var capturePath = Path.Combine(tempFolder.Path, "sessions.json");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + $$"""
            const sessionsLogPath = {{JsonValue.Create(capturePath)!.ToJsonString()}};
            const sessionFlagIdx = args.indexOf("--session");
            const sessionArg = sessionFlagIdx >= 0 ? args[sessionFlagIdx + 1] : null;
            const fsSession = fs.existsSync(sessionsLogPath)
              ? JSON.parse(fs.readFileSync(sessionsLogPath, "utf8"))
              : { launchedSessions: [] };
            fsSession.launchedSessions.push(sessionArg);
            fs.writeFileSync(sessionsLogPath, JSON.stringify(fsSession));

            if (sessionArg !== null) {
              process.stderr.write("\x1b[31mError: No session found matching 'empty-sess-1'\x1b[0m\n");
              process.stderr.end(() => process.exit(1));
            }

            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              recordCommand(msg);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "fresh-sess", thinkingLevel: "low" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["low", "high"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "prompt":
                  respond(msg, { disposition: "started" });
                  emit({ type: "message_end", message: { role: "assistant", stopReason: "stop", usage: { input: 2, output: 1, totalTokens: 3 } } });
                  emit({ type: "agent_settled", aborted: false });
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var plan = CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path);
        await using var session = new PiRpcSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
        var started = await session.StartAsync(tempFolder.Path, resumeSessionId: "empty-sess-1", cancellationToken: ct);

        Assert.Equal("new", started.Kind);
        Assert.Equal("fresh-sess", started.SessionId);
        Assert.False(string.IsNullOrWhiteSpace(started.ResumeFallbackReason));
        Assert.Contains("empty-sess-1", started.ResumeFallbackReason);
        Assert.True(session.IsConnected);
        Assert.False(session.ProcessExited.IsCompleted);
        Assert.DoesNotContain("No session found", session.GetStderrSnapshot(), StringComparison.OrdinalIgnoreCase);

        var result = await session.PromptAsync("ping", cancellationToken: ct);
        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal(3, result.Usage?.TotalTokens);

        using var cap = JsonDocument.Parse(await File.ReadAllTextAsync(capturePath, ct));
        Assert.Equal(2, cap.RootElement.GetProperty("launchedSessions").GetArrayLength());
        Assert.Equal("empty-sess-1", cap.RootElement.GetProperty("launchedSessions")[0].GetString());
        Assert.Equal(JsonValueKind.Null, cap.RootElement.GetProperty("launchedSessions")[1].ValueKind);
    }

    [Fact]
    public async Task Model_errors_auto_retry_and_length_stop_map_to_expected_outcomes()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + """
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "err-sess", thinkingLevel: "off" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "prompt":
                  respond(msg, { disposition: "started" });
                  if (msg.message === "terminal-error") {
                    emit({ type: "message_end", message: { role: "assistant", stopReason: "error", errorMessage: "Invalid API key (401)" } });
                    emit({ type: "agent_settled", aborted: false });
                  } else if (msg.message === "transient-error") {
                    emit({ type: "message_end", message: { role: "assistant", stopReason: "error", errorMessage: "429 rate limit" } });
                    emit({ type: "auto_retry_start", attempt: 2, maxAttempts: 5, delayMs: 20, errorMessage: "429 rate limit" });
                    setTimeout(() => {
                      emit({ type: "auto_retry_end", success: true });
                      emit({ type: "message_update", assistantMessageEvent: { type: "text_delta", delta: "recovered" } });
                      emit({ type: "message_end", message: { role: "assistant", stopReason: "stop", usage: { input: 7, output: 3, totalTokens: 10 } } });
                      emit({ type: "agent_settled", aborted: false });
                    }, 40);
                  } else if (msg.message === "length-stop") {
                    emit({ type: "message_end", message: { role: "assistant", stopReason: "length", usage: { input: 4, output: 4, totalTokens: 8 } } });
                    emit({ type: "agent_settled", aborted: false });
                  }
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var events = new List<AcpRuntimeEvent>();
        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());
        session.EventReceived += evt => { lock (events) events.Add(evt); };
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);

        var err = await Assert.ThrowsAsync<AcpException>(() => session.PromptAsync("terminal-error", cancellationToken: ct));
        Assert.Contains("Invalid API key (401)", err.Message);
        Assert.False(session.IsAwaitingIdle);

        lock (events) events.Clear();
        var recovered = await session.PromptAsync("transient-error", cancellationToken: ct);
        Assert.Equal("end_turn", recovered.StopReason);
        Assert.Equal(10, recovered.Usage?.TotalTokens);
        List<AcpRuntimeEvent> snapshot;
        lock (events) snapshot = events.ToList();
        Assert.Contains(snapshot, e => e is AcpSessionNoticeEvent { Notice.Severity: "warning", Notice.WillRetry: true, Notice.Code: "auto_retry" } n
            && n.Notice.Title.Contains("2/5", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot, e => e is AcpSessionNoticeEvent { Notice.WillRetry: false });

        var length = await session.PromptAsync("length-stop", cancellationToken: ct);
        Assert.Equal("max_tokens", length.StopReason);
        Assert.Equal(8, length.Usage?.TotalTokens);
    }

    [Fact]
    public async Task Cancel_then_reprompt_waits_for_delayed_agent_settled_and_completes_second_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + """
            let abortTimer = null;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              recordCommand({ type: msg.type, message: msg.message, ts: Date.now() });
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "race-sess", thinkingLevel: "off" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "prompt":
                  respond(msg, { disposition: "started" });
                  if (msg.message === "turn-1") {
                    emit({ type: "message_update", assistantMessageEvent: { type: "text_delta", delta: "T1-partial" } });
                  } else if (msg.message === "turn-2") {
                    emit({ type: "message_update", assistantMessageEvent: { type: "text_delta", delta: "T2-output" } });
                    emit({ type: "message_end", message: { role: "assistant", stopReason: "stop" } });
                    emit({ type: "agent_settled", aborted: false });
                  }
                  break;
                case "abort":
                  respond(msg, {});
                  clearTimeout(abortTimer);
                  abortTimer = setTimeout(() => {
                    recordCommand({ type: "sent_agent_settled_turn_1", ts: Date.now() });
                    emit({ type: "agent_settled", aborted: true });
                  }, 250);
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var deltas = new List<string>();
        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks())
        {
            PriorTurnIdleTimeout = TimeSpan.FromSeconds(3),
        };
        session.EventReceived += evt =>
        {
            if (evt is AcpTextDeltaEvent d) lock (deltas) deltas.Add(d.Text);
        };
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);

        using var turn1Cts = new CancellationTokenSource();
        var turn1Task = session.PromptAsync("turn-1", cancellationToken: turn1Cts.Token);
        await WaitForConditionAsync(() => session.IsAwaitingIdle, ct);
        Assert.True(session.IsAwaitingIdle);
        turn1Cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn1Task);
        Assert.True(session.IsAwaitingIdle);
        var cmdCapturePath = Path.Combine(tempFolder.Path, "cmds.json");
        await WaitForConditionAsync(() =>
        {
            try { return ReadSharedText(cmdCapturePath).Contains("\"type\":\"abort\"", StringComparison.Ordinal); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }, ct);

        var turn2 = await session.PromptAsync("turn-2", cancellationToken: ct);
        Assert.Equal("end_turn", turn2.StopReason);
        Assert.False(session.IsAwaitingIdle);
        lock (deltas)
        {
            Assert.Contains("T2-output", deltas);
        }

        using var cap = JsonDocument.Parse(await File.ReadAllTextAsync(cmdCapturePath, ct));
        var recorded = cap.RootElement.EnumerateArray().ToList();
        var turn1SettleIdx = recorded.FindIndex(c => c.GetProperty("type").GetString() == "sent_agent_settled_turn_1");
        var turn2PromptIdx = recorded.FindIndex(c => c.GetProperty("type").GetString() == "prompt"
            && c.TryGetProperty("message", out var m)
            && m.GetString() == "turn-2");
        Assert.True(turn1SettleIdx >= 0, "mock should emit delayed agent_settled for Turn 1");
        Assert.True(turn2PromptIdx > turn1SettleIdx, "Turn 2 prompt RPC must be written only after Turn 1 agent_settled");
    }

    [Fact]
    public async Task Cancel_then_reprompt_throws_prior_turn_not_idle_when_prior_turn_stuck()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + """
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "stuck-sess", thinkingLevel: "off" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "prompt": respond(msg, { disposition: "started" }); break;
                case "abort": respond(msg, {}); break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks())
        {
            PriorTurnIdleTimeout = TimeSpan.FromMilliseconds(200),
        };
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);

        using var turn1Cts = new CancellationTokenSource();
        var turn1Task = session.PromptAsync("stuck", cancellationToken: turn1Cts.Token);
        await WaitForConditionAsync(() => session.IsAwaitingIdle, ct);
        turn1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn1Task);
        Assert.True(session.IsAwaitingIdle);

        await Assert.ThrowsAsync<AcpPriorTurnNotIdleException>(() => session.PromptAsync("after-stuck", cancellationToken: ct));
    }

    [Fact]
    public async Task Edit_and_write_tools_populate_locations_and_diffs()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var editPath = Path.Combine(tempFolder.Path, "sample.txt");
        var writePath = Path.Combine(tempFolder.Path, "created.txt");
        var editGatePath = Path.Combine(tempFolder.Path, "edit-snapshotted.gate");
        var writeGatePath = Path.Combine(tempFolder.Path, "write-snapshotted.gate");
        await File.WriteAllTextAsync(editPath, "line1\nold-value\nline3\n", ct);

        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + $$"""
            const editAbs = {{JsonValue.Create(editPath)!.ToJsonString()}};
            const writeAbs = {{JsonValue.Create(writePath)!.ToJsonString()}};
            const editGate = {{JsonValue.Create(editGatePath)!.ToJsonString()}};
            const writeGate = {{JsonValue.Create(writeGatePath)!.ToJsonString()}};
            const waitForGate = (gatePath, cb) => {
              if (fs.existsSync(gatePath)) { cb(); return; }
              setTimeout(() => waitForGate(gatePath, cb), 5);
            };
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "tool-sess", thinkingLevel: "off" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "prompt":
                  respond(msg, { disposition: "started" });
                  emit({ type: "tool_execution_start", toolCallId: "e1", toolName: "edit", args: { path: "sample.txt", edits: [{ oldText: "old-value", newText: "new-value" }] } });
                  waitForGate(editGate, () => {
                    fs.writeFileSync(editAbs, "line1\nnew-value\nline3\n");
                    emit({
                      type: "tool_execution_end",
                      toolCallId: "e1",
                      toolName: "edit",
                      isError: false,
                      result: { content: [{ type: "text", text: "ok" }], details: { firstChangedLine: 2, patch: "@@ -1,3 +1,3 @@\n line1\n-old-value\n+new-value\n line3" } },
                    });
                    emit({ type: "tool_execution_start", toolCallId: "w1", toolName: "write", args: { path: "created.txt", content: "brand new\n" } });
                    waitForGate(writeGate, () => {
                      fs.writeFileSync(writeAbs, "brand new\n");
                      emit({ type: "tool_execution_end", toolCallId: "w1", toolName: "write", isError: false, result: { content: [{ type: "text", text: "wrote" }] } });
                      emit({ type: "message_end", message: { role: "assistant", stopReason: "stop" } });
                      emit({ type: "agent_settled", aborted: false });
                    });
                  });
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var updates = new List<AcpToolCallUpdate>();
        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());
        session.EventReceived += evt =>
        {
            if (evt is AcpToolCallEvent { IsToolCallUpdate: false } startEvt)
            {
                if (startEvt.Update.ToolCallId == "e1") File.WriteAllText(editGatePath, "ok");
                else if (startEvt.Update.ToolCallId == "w1") File.WriteAllText(writeGatePath, "ok");
            }
            if (evt is AcpToolCallEvent { IsToolCallUpdate: true } tc) lock (updates) updates.Add(tc.Update);
        };
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);
        await session.PromptAsync("edit files", cancellationToken: ct);

        List<AcpToolCallUpdate> snapshot;
        lock (updates) snapshot = updates.ToList();
        var editUpdate = snapshot.Single(u => u.ToolCallId == "e1");
        Assert.Contains(editUpdate.Locations, l => string.Equals(l.Path, editPath, StringComparison.OrdinalIgnoreCase) && l.Line == 2);
        var editDiff = Assert.Single(editUpdate.Diffs);
        Assert.Equal(editPath, editDiff.Path);
        Assert.Equal("line1\nold-value\nline3\n", editDiff.OldText!.Replace("\r\n", "\n"));
        Assert.Equal("line1\nnew-value\nline3\n", editDiff.NewText.Replace("\r\n", "\n"));
        Assert.NotNull(editDiff.GitPatch);

        var writeUpdate = snapshot.Single(u => u.ToolCallId == "w1");
        Assert.Contains(writeUpdate.Locations, l => string.Equals(l.Path, writePath, StringComparison.OrdinalIgnoreCase));
        var writeDiff = Assert.Single(writeUpdate.Diffs);
        Assert.Equal("brand new\n", writeDiff.NewText.Replace("\r\n", "\n"));
        Assert.Null(writeDiff.OldText);
    }

    [Fact]
    public async Task Cumulative_multi_step_usage_and_serialized_context_usage_refresh_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + """
            let statsCalls = 0;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              recordCommand(msg);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "usage-sess", thinkingLevel: "off" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": {
                  statsCalls++;
                  recordCommand({ type: "stats_call_index", value: statsCalls });
                  respond(msg, statsCalls <= 1
                    ? {"contextUsage":{"tokens":900,"contextWindow":100000}}
                    : __DEFAULT_STATS__);
                  break;
                }
                case "prompt":
                  respond(msg, { disposition: "started" });
                  emit({
                    type: "message_end",
                    message: { role: "assistant", stopReason: "toolUse", usage: { input: 100, output: 50, cacheRead: 20, cacheWrite: 10, reasoning: 30, totalTokens: 180 } },
                  });
                  emit({ type: "message_update", assistantMessageEvent: { type: "text_delta", delta: "step2" } });
                  emit({
                    type: "message_end",
                    message: { role: "assistant", stopReason: "stop", usage: { input: 40, output: 20, cacheRead: 5, cacheWrite: 0, reasoning: 10, totalTokens: 0 } },
                  });
                  emit({ type: "agent_settled", aborted: false });
                  break;
                case "compact":
                  postCompact = true;
                  emit({ type: "compaction_start" });
                  emit({ type: "compaction_end", result: { summary: "sum", tokensBefore: 5000 } });
                  respond(msg, { summary: "Compacted context summary" });
                  break;
              }
            });
            """
            .Replace("let statsCalls = 0;", "let statsCalls = 0;\n            let postCompact = false;", StringComparison.Ordinal)
            .Replace(
                ": __DEFAULT_STATS__",
                ": (postCompact ? { cost: 0.99, contextUsage: { tokens: null, contextWindow: 100000, percent: null } } : " + DefaultStatsJson + ")",
                StringComparison.Ordinal) + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var events = new List<AcpRuntimeEvent>();
        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());
        session.EventReceived += evt => { lock (events) events.Add(evt); };
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);

        var usageResult = await session.PromptAsync("multi-step", cancellationToken: ct);
        Assert.Equal("end_turn", usageResult.StopReason);
        var u = usageResult.Usage;
        Assert.NotNull(u);
        Assert.Equal(140, u!.InputTokens);
        Assert.Equal(70, u.OutputTokens);
        Assert.Equal(245, u.TotalTokens);
        Assert.Equal(40, u.ThoughtTokens);
        Assert.Equal(25, u.CachedReadTokens);
        Assert.Equal(10, u.CachedWriteTokens);

        await WaitForConditionAsync(() =>
        {
            lock (events) return events.OfType<AcpUsageEvent>().Any(e => e.Usage.CostAmount == 0.25);
        }, ct);
        List<AcpRuntimeEvent> snapshot;
        lock (events) snapshot = events.ToList();
        Assert.Contains(snapshot, e => e is AcpUsageEvent
        {
            Usage: { Used: 1234, Size: 200000, CostAmount: 0.25, CostCurrency: "USD" },
        });

        // /compact now emits compaction_start/compaction_end from Pi plus summary text; stats returns tokens:null afterwards.
        lock (events) events.Clear();
        var compactResult = await session.PromptAsync("/compact focus on tests", cancellationToken: ct);
        Assert.Equal("end_turn", compactResult.StopReason);
        lock (events) snapshot = events.ToList();
        Assert.Contains(snapshot, e => e is AcpTextDeltaEvent { Channel: "assistant", Text: "Compacted context summary" });
        Assert.Single(snapshot.OfType<AcpCompactionEvent>(), c => c.Update.Status == "started");
        Assert.Single(snapshot.OfType<AcpCompactionEvent>(), c => c.Update.Status == "completed");

        // Give serialized get_session_stats calls triggered by compaction_end and /compact time to complete.
        await Task.Delay(400, ct);
        lock (events) snapshot = events.ToList();
        Assert.DoesNotContain(snapshot, e => e is AcpUsageEvent { Usage.CostAmount: 0.99 });

        using var cap = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempFolder.Path, "cmds.json"), ct));
        var compactCmds = cap.RootElement.EnumerateArray()
            .Where(c => c.GetProperty("type").GetString() == "compact")
            .ToList();
        Assert.Single(compactCmds);
        Assert.Equal("focus on tests", compactCmds[0].GetProperty("customInstructions").GetString());
        var promptCmds = cap.RootElement.EnumerateArray()
            .Where(c => c.GetProperty("type").GetString() == "prompt")
            .ToList();
        Assert.Single(promptCmds);
    }

    [Fact]
    public async Task Compact_command_matching_does_not_intercept_compaction_or_compact_suffix()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + """
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              recordCommand(msg);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "c-sess" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: [] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "prompt":
                  if (msg.message === "/mcp-handle") {
                    respond(msg, { disposition: "handled" });
                    break;
                  }
                  respond(msg, { disposition: "started" });
                  emit({ type: "agent_settled", aborted: false });
                  break;
                case "compact":
                  respond(msg, { summary: "sum" });
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);

        await session.PromptAsync("/compaction", cancellationToken: ct);
        await session.PromptAsync("/compact-foo", cancellationToken: ct);
        await session.PromptAsync("  /COMPACT  keep errors ", cancellationToken: ct);

        using var cap = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempFolder.Path, "cmds.json"), ct));
        var cmds = cap.RootElement.EnumerateArray().ToList();
        Assert.Contains(cmds, c => c.GetProperty("type").GetString() == "prompt" && c.GetProperty("message").GetString() == "/compaction");
        Assert.Contains(cmds, c => c.GetProperty("type").GetString() == "prompt" && c.GetProperty("message").GetString() == "/compact-foo");
        var compactRpc = Assert.Single(cmds, c => c.GetProperty("type").GetString() == "compact");
        Assert.Equal("keep errors", compactRpc.GetProperty("customInstructions").GetString());
    }

    [Fact]
    public async Task Resume_replay_list_sessions_and_secondary_start_switch_session_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var tempDir = tempFolder.Path;
        var sessionsRoot = Path.Combine(tempDir, "sessions");
        Directory.CreateDirectory(sessionsRoot);
        var sess1File = Path.Combine(sessionsRoot, "s1.jsonl");
        await File.WriteAllTextAsync(sess1File,
            "{\"type\":\"session\",\"id\":\"sess-1\",\"cwd\":" + JsonValue.Create(tempDir)!.ToJsonString() + ",\"timestamp\":\"2026-02-01T10:00:00Z\"}\n"
            + "{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"First question\"},\"timestamp\":\"2026-02-01T10:01:00Z\"}\n", ct);
        var sess2File = Path.Combine(sessionsRoot, "s2.jsonl");
        await File.WriteAllTextAsync(sess2File,
            "{\"type\":\"session\",\"id\":\"sess-2\",\"cwd\":" + JsonValue.Create(tempDir)!.ToJsonString() + ",\"timestamp\":\"2026-02-02T10:00:00Z\"}\n", ct);

        var replayPath = Path.Combine(tempDir, "replay.txt");
        await File.WriteAllTextAsync(replayPath, "a\n", ct);

        var mockScriptPath = Path.Combine(tempDir, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempDir, "cmds.json")) + $$"""
            let currentSessionId = "sess-1";
            const sess2File = {{JsonValue.Create(sess2File)!.ToJsonString()}};
            const editAbs = {{JsonValue.Create(replayPath)!.ToJsonString()}};

            function getMessages() {
              return [
                { role: "user", id: "m1", content: "Past question" },
                { role: "user", id: "m2", content: [
                  { type: "text", text: "With image" },
                  { type: "image", data: "aGVsbG8=", mimeType: "image/png" },
                ] },
                { role: "assistant", id: "m3", content: [
                  { type: "thinking", thinking: "Past thought" },
                  { type: "text", text: "Past answer" },
                  { type: "toolCall", id: "rtc-1", name: "edit", arguments: { path: editAbs, edits: [{ oldText: "a", newText: "b" }] } },
                ] },
                { role: "toolResult", id: "m4", toolCallId: "rtc-1", isError: false,
                  content: [{ type: "text", text: "done edit" }],
                  details: { firstChangedLine: 1, patch: "@@ -1 +1 @@\n-a\n+b" } },
                { role: "compactionSummary", id: "m5", summary: "Older compaction summary", tokensBefore: 7777 },
              ];
            }

            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              recordCommand(msg);
              switch (msg.type) {
                case "get_state":
                  respond(msg, { sessionId: currentSessionId, thinkingLevel: "medium" });
                  break;
                case "get_available_models": respond(msg, { models: [{ provider: "p", id: "m", name: "M" }] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["low", "medium"] }); break;
                case "get_commands": respond(msg, { commands: [{ name: "custom-cmd", description: "Custom" }] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "get_messages": respond(msg, { messages: currentSessionId === "sess-1" ? getMessages() : getMessages().slice(0, 1) }); break;
                case "switch_session": {
                  recordCommand({ type: "switch_session_path", sessionPath: msg.sessionPath });
                  if (msg.sessionPath && msg.sessionPath.endsWith("s2.jsonl")) {
                    currentSessionId = "sess-2";
                    respond(msg, {});
                  } else {
                    respond(msg, { cancelled: true });
                  }
                  break;
                }
                case "new_session":
                  currentSessionId = "brand-new-sess";
                  respond(msg, { sessionId: currentSessionId });
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var args = new List<string> { mockScriptPath, "--session-dir", sessionsRoot };
        var plan = new AcpLaunchPlan(
            Executable: nodePath!,
            Arguments: args,
            Environment: CopyProcessEnvironment(),
            UnsetEnvironment: [],
            WorkingDirectory: tempDir,
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "mock-pi",
            AgentVersion: "1.11.0",
            Transport: "pi-rpc");

        var events = new List<AcpRuntimeEvent>();
        await using var session = new PiRpcSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
        session.EventReceived += evt => { lock (events) events.Add(evt); };

        var started = await session.StartAsync(tempDir, resumeSessionId: "sess-1", cancellationToken: ct);
        Assert.Equal("resume", started.Kind);
        Assert.Equal("sess-1", started.SessionId);
        Assert.True(File.Exists(sess1File));

        List<AcpRuntimeEvent> snapshot;
        lock (events) snapshot = events.ToList();
        Assert.All(snapshot.Where(static e => e.IsReplay), e => Assert.Equal("sess-1", e.SessionId));
        Assert.Contains(snapshot, e => e is AcpReplayResetEvent { IsReplay: true });
        Assert.Contains(snapshot, e => e is AcpUserMessageEvent { Text: "Past question", IsReplay: true });
        Assert.Contains(snapshot, e => e is AcpUserMessageEvent { Text: "With image", IsReplay: true });
        Assert.Contains(snapshot, e => e is AcpUserImageEvent { IsReplay: true, Image.MimeType: "image/png", Image.Base64Data: "aGVsbG8=" });
        Assert.Contains(snapshot, e => e is AcpTextDeltaEvent { Channel: "reasoning", Text: "Past thought", IsReplay: true });
        Assert.Contains(snapshot, e => e is AcpTextDeltaEvent { Channel: "assistant", Text: "Past answer", IsReplay: true });
        Assert.DoesNotContain(snapshot, e => e is AcpTextDeltaEvent { Channel: "user" });
        var toolUpdateEvt = snapshot.OfType<AcpToolCallEvent>().FirstOrDefault(e => e.IsToolCallUpdate);
        Assert.NotNull(toolUpdateEvt);
        Assert.True(toolUpdateEvt!.IsReplay);
        Assert.Equal("completed", toolUpdateEvt.Update.Status);
        Assert.Contains(toolUpdateEvt.Update.Diffs, d => d.OldText == "a" && d.NewText == "b" && d.GitPatch != null);
        Assert.Contains(toolUpdateEvt.Update.Locations, l => string.Equals(l.Path, replayPath, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot, e => e is AcpCompactionEvent { IsReplay: true, Update.Summary: "Older compaction summary", Update.PreTokens: 7777 });
        Assert.Contains(started.AvailableCommands!, c => c.Name == "custom-cmd");
        Assert.Contains(started.AvailableCommands!, c => c.Name == "compact");

        var listed = await session.ListSessionsAsync(tempDir, cancellationToken: ct);
        Assert.Contains(listed.Sessions, s => s.SessionId == "sess-1");
        Assert.Contains(listed.Sessions, s => s.SessionId == "sess-2");

        // Pre-resolved local session path on initial StartAsync: pass --session <resolved file path> to mock argv.
        // Secondary StartAsync -> switch_session to sess-2 (also resolved via any-cwd lookup).
        lock (events) events.Clear();
        var switched = await session.StartAsync(tempDir, resumeSessionId: "sess-2", cancellationToken: ct);
        Assert.Equal("resume", switched.Kind);
        Assert.Equal("sess-2", switched.SessionId);
        Assert.Equal("sess-2", session.SessionId);
        lock (events) snapshot = events.ToList();
        Assert.Contains(snapshot, e => e is AcpReplayResetEvent { IsReplay: true });
        Assert.Contains(snapshot, e => e is AcpUserMessageEvent { Text: "Past question", IsReplay: true });

        // switch_session with a non-existent id falls back to new_session.
        var fallback = await session.StartAsync(tempDir, resumeSessionId: "sess-missing-999", cancellationToken: ct);
        Assert.Equal("new", fallback.Kind);
        Assert.Equal("brand-new-sess", fallback.SessionId);
        Assert.False(string.IsNullOrWhiteSpace(fallback.ResumeFallbackReason));

        using var cap = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempDir, "cmds.json"), ct));
        var cmdTypes = cap.RootElement.EnumerateArray().Select(c => c.GetProperty("type").GetString()).ToList();
        Assert.Contains("switch_session", cmdTypes);
        Assert.Contains("new_session", cmdTypes);

        var switchPaths = cap.RootElement.EnumerateArray()
            .Where(c => c.GetProperty("type").GetString() == "switch_session_path")
            .Select(c => c.GetProperty("sessionPath").GetString())
            .ToList();
        Assert.Equal(sess2File, switchPaths[0]);
        Assert.DoesNotContain(switchPaths, p => p is null || p.EndsWith("s1.jsonl", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Secondary_start_uses_resolved_local_session_path_for_switch_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var tempDir = tempFolder.Path;
        var sessionsRoot = Path.Combine(tempDir, "sessions");
        Directory.CreateDirectory(sessionsRoot);
        var targetFile = Path.Combine(sessionsRoot, "target.jsonl");
        await File.WriteAllTextAsync(targetFile,
            "{\"type\":\"session\",\"id\":\"target-sess\",\"cwd\":" + JsonValue.Create(tempDir)!.ToJsonString() + "}\n", ct);

        var mockScriptPath = Path.Combine(tempDir, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempDir, "cmds.json")) + """
            let currentSessionId = "initial-sess";
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              recordCommand(msg);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: currentSessionId, thinkingLevel: "low" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: [] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "get_messages": respond(msg, { messages: [{ role: "user", content: "from " + currentSessionId }] }); break;
                case "switch_session":
                  currentSessionId = "target-sess";
                  respond(msg, {});
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var plan = new AcpLaunchPlan(
            Executable: nodePath!,
            Arguments: [mockScriptPath, "--session-dir", sessionsRoot],
            Environment: CopyProcessEnvironment(),
            UnsetEnvironment: [],
            WorkingDirectory: tempDir,
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "mock-pi",
            AgentVersion: "1.11.0",
            Transport: "pi-rpc");

        var userMessages = new List<string>();
        await using var session = new PiRpcSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
        session.EventReceived += evt =>
        {
            if (evt is AcpUserMessageEvent u) lock (userMessages) userMessages.Add(u.Text);
        };
        await session.StartAsync(tempDir, cancellationToken: ct);
        var switched = await session.StartAsync(tempDir, resumeSessionId: "target-sess", cancellationToken: ct);
        Assert.Equal("resume", switched.Kind);
        Assert.Equal("target-sess", switched.SessionId);
        lock (userMessages) Assert.Contains("from target-sess", userMessages);

        using var cap = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempDir, "cmds.json"), ct));
        var sw = Assert.Single(cap.RootElement.EnumerateArray(), c => c.GetProperty("type").GetString() == "switch_session");
        Assert.Equal(targetFile, sw.GetProperty("sessionPath").GetString());
    }

    [Fact]
    public async Task Init_timeout_throws_AcpTimeoutException_and_removes_private_extension_directory()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.cjs");
        var capturePath = Path.Combine(tempFolder.Path, "argv.json");
        var script = $$"""
            const fs = require("node:fs");
            const readline = require("node:readline");
            fs.writeFileSync({{JsonValue.Create(capturePath)!.ToJsonString()}}, JSON.stringify({ args: process.argv.slice(2) }));
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", () => { /* hang forever on every request */ });
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var plan = CreateMockPlan(
            nodePath!,
            mockScriptPath,
            tempFolder.Path,
            // Allow slow Windows CI runners enough time for node.exe to launch and record argv.json before timing out.
            initTimeout: TimeSpan.FromSeconds(4));

        var callbacks = new AcpSessionCallbacks
        {
            McpServers =
            [
                new AcpMcpServerConfig { Name = "m1", Transport = "stdio", Command = "cmd" },
            ],
        };

        var session = new PiRpcSession(plan, GenericAcpDialect.Instance, callbacks);
        var ex = await Assert.ThrowsAsync<AcpTimeoutException>(() => session.StartAsync(tempFolder.Path, cancellationToken: ct));
        Assert.Equal("get_state", ex.Method);

        // Allow the async disposal / cleanup path to finish, then verify no leftover temp extension directory.
        string? extDir = null;
        await WaitForConditionAsync(() =>
        {
            if (!File.Exists(capturePath))
            {
                return false;
            }

            string rawArgs;
            try
            {
                rawArgs = File.ReadAllText(capturePath);
            }
            catch (IOException)
            {
                return false;
            }

            using var doc = JsonDocument.Parse(rawArgs);
            var args = doc.RootElement.GetProperty("args");
            for (var i = 0; i < args.GetArrayLength() - 1; i++)
            {
                if (args[i].GetString() == "--extension")
                {
                    extDir = Path.GetDirectoryName(args[i + 1].GetString()!);
                    return !string.IsNullOrEmpty(extDir) && !Directory.Exists(extDir);
                }
            }
            return false;
        }, ct, timeout: TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(extDir));
        Assert.False(Directory.Exists(extDir));
        await session.DisposeAsync();
    }

    [Fact]
    public async Task Initial_start_passes_resolved_session_file_path_to_session_flag()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var tempDir = tempFolder.Path;
        var sessionsRoot = Path.Combine(tempDir, "sessions");
        Directory.CreateDirectory(sessionsRoot);
        var targetFile = Path.Combine(sessionsRoot, "local-session.jsonl");
        await File.WriteAllTextAsync(targetFile,
            "{\"type\":\"session\",\"id\":\"local-id-1\",\"cwd\":" + JsonValue.Create(tempDir)!.ToJsonString() + "}\n", ct);

        var mockScriptPath = Path.Combine(tempDir, "mock-pi.mjs");
        var argvLogPath = Path.Combine(tempDir, "argv.json");
        var script = CommonMockPreamble(Path.Combine(tempDir, "cmds.json")) + $$"""
            fs.writeFileSync({{JsonValue.Create(argvLogPath)!.ToJsonString()}}, JSON.stringify(args));
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "local-id-1", thinkingLevel: "low" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: [] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "get_messages": respond(msg, { messages: [] }); break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        var plan = new AcpLaunchPlan(
            Executable: nodePath!,
            Arguments: [mockScriptPath, "--session-dir", sessionsRoot],
            Environment: CopyProcessEnvironment(),
            UnsetEnvironment: [],
            WorkingDirectory: tempDir,
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "mock-pi",
            AgentVersion: "1.11.0",
            Transport: "pi-rpc");

        await using var session = new PiRpcSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
        var started = await session.StartAsync(tempDir, resumeSessionId: "local-id-1", cancellationToken: ct);
        Assert.Equal("resume", started.Kind);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(argvLogPath, ct));
        var argv = doc.RootElement.EnumerateArray().Select(a => a.GetString()).ToList();
        var sessionIdx = argv.IndexOf("--session");
        Assert.True(sessionIdx >= 0);
        Assert.Equal(targetFile, argv[sessionIdx + 1]);
    }

    [Fact]
    public async Task WaitForIdleAsync_blocks_after_cancellation_until_agent_settled()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + """
            let abortTimer = null;
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              switch (msg.type) {
                case "get_state": respond(msg, { sessionId: "idle-sess", thinkingLevel: "off" }); break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
                case "prompt": respond(msg, { disposition: "started" }); break;
                case "abort":
                  respond(msg, {});
                  clearTimeout(abortTimer);
                  abortTimer = setTimeout(() => emit({ type: "agent_settled", aborted: true }), 300);
                  break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());
        await session.StartAsync(tempFolder.Path, cancellationToken: ct);
        Assert.True(session.WaitForIdleAsync(ct).IsCompletedSuccessfully);

        using var turnCts = new CancellationTokenSource();
        var turnTask = session.PromptAsync("slow-turn", cancellationToken: turnCts.Token);
        await WaitForConditionAsync(() => session.IsAwaitingIdle, ct);
        turnCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turnTask);
        Assert.True(session.IsAwaitingIdle);

        var waitTask = session.WaitForIdleAsync(ct);
        Assert.False(waitTask.IsCompleted);
        await waitTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(session.IsAwaitingIdle);
        Assert.True(session.WaitForIdleAsync(ct).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StartAsync_rejects_concurrent_start_without_spawning_duplicate_process()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var spawnCountPath = Path.Combine(tempFolder.Path, "spawns.txt");
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = CommonMockPreamble(Path.Combine(tempFolder.Path, "cmds.json")) + $$"""
            fs.appendFileSync({{JsonValue.Create(spawnCountPath)!.ToJsonString()}}, "1\n");
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              switch (msg.type) {
                case "get_state":
                  setTimeout(() => respond(msg, { sessionId: "concurrent-sess", thinkingLevel: "off" }), 200);
                  break;
                case "get_available_models": respond(msg, { models: [] }); break;
                case "get_available_thinking_levels": respond(msg, { levels: ["off"] }); break;
                case "get_commands": respond(msg, { commands: [] }); break;
                case "get_session_stats": respond(msg, {}); break;
              }
            });
            """ + CommonMockHelpers();
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());

        var firstStart = session.StartAsync(tempFolder.Path, cancellationToken: ct);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(tempFolder.Path, cancellationToken: ct));
        Assert.Contains("already starting", ex.Message, StringComparison.OrdinalIgnoreCase);

        var started = await firstStart;
        Assert.Equal("concurrent-sess", started.SessionId);
        var spawnLines = (await File.ReadAllLinesAsync(spawnCountPath, ct)).Where(static l => !string.IsNullOrWhiteSpace(l)).ToList();
        Assert.Single(spawnLines);
    }

    [Fact]
    public async Task StartAsync_rethrows_caller_cancellation_without_wrapping_when_stderr_present()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath));

        using var tempFolder = new TempFolder();
        var mockScriptPath = Path.Combine(tempFolder.Path, "mock-pi.mjs");
        var script = """
            import readline from "node:readline";
            process.stderr.write("diagnostic startup notice on stderr\n");
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on("line", () => { /* hang until cancelled */ });
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(mockScriptPath, script, ct);

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var session = new PiRpcSession(
            CreateMockPlan(nodePath!, mockScriptPath, tempFolder.Path, initTimeout: TimeSpan.FromSeconds(10)),
            GenericAcpDialect.Instance,
            new AcpSessionCallbacks());

        var startTask = session.StartAsync(tempFolder.Path, cancellationToken: callerCts.Token);
        await WaitForConditionAsync(
            () => session.GetStderrSnapshot().Contains("diagnostic startup notice", StringComparison.Ordinal),
            ct);
        callerCts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask);
        Assert.IsNotType<AcpException>(ex);
    }

    private static AcpLaunchPlan CreateMockPlan(
        string nodePath,
        string mockScriptPath,
        string workingDirectory,
        TimeSpan? initTimeout = null,
        string[]? extraArgs = null) =>
        new(
            Executable: nodePath,
            Arguments: [mockScriptPath, .. extraArgs ?? []],
            Environment: CopyProcessEnvironment(),
            UnsetEnvironment: [],
            WorkingDirectory: workingDirectory,
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "mock-pi",
            AgentVersion: "1.11.0",
            InitializeTimeout: initTimeout,
            Transport: "pi-rpc");

    private static Dictionary<string, string> CopyProcessEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string val)
            {
                env[key] = val;
            }
        }
        return env;
    }

    private static string CommonMockPreamble(string capturePath) => $$"""
        import fs from "node:fs";
        import readline from "node:readline";
        const capturePath = {{JsonValue.Create(capturePath)!.ToJsonString()}};
        const args = process.argv.slice(2);
        if (!fs.existsSync(capturePath)) fs.writeFileSync(capturePath, "[]");
        const recordCommand = (msg) => {
          try {
            const arr = JSON.parse(fs.readFileSync(capturePath, "utf8"));
            arr.push(msg);
            fs.writeFileSync(capturePath, JSON.stringify(arr));
          } catch {}
        };
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    private static string CommonMockHelpers() => """
        const emit = (obj) => process.stdout.write(JSON.stringify(obj) + "\n");
        const respond = (msg, data) => emit({ id: msg.id, type: "response", command: msg.type, success: true, data });
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunNodeAsync(
        string nodePath,
        string workingDirectory,
        string scriptPath,
        Dictionary<string, string> env,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = nodePath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(scriptPath);
        foreach (var (k, v) in env)
        {
            psi.Environment[k] = v;
        }

        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException("Timed out waiting for condition.");
            }
            await Task.Delay(20, cancellationToken);
        }
    }

    private static string? FindExecutable(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}
