using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;

namespace Octopus.Acp.Tests;

public sealed class PiRpcSessionTests
{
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

    [Theory]
    [InlineData("0.98.9", false)]
    [InlineData("0.99.0", true)]
    [InlineData("1.11.0", true)]
    public async Task Pi_catalog_resolves_native_pi_rpc_transport_and_enforces_min_version(string version, bool shouldResolve)
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var piDef = new AgentCatalog(paths).Find("pi")!;
        Assert.Equal("native", piDef.Acp!.Mode);
        Assert.Equal("pi-rpc", piDef.Acp.Transport);
        Assert.Equal("0.99.0", piDef.Acp.MinVersion);

        var resolver = new AcpLaunchResolver(new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi" }), new FakeLoginEnv());
        var install = new AgentInstallation { AgentId = "pi", Path = "/usr/local/bin/pi", Version = version };

        if (!shouldResolve)
        {
            Assert.False(resolver.CanLaunchAcp(piDef, install, new AgentSettings()));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                resolver.ResolveAsync(piDef, install, new AgentSettings(), Path.GetTempPath(), PermissionModes.Default, cancellationToken: ct));
            return;
        }

        Assert.True(resolver.CanLaunchAcp(piDef, install, new AgentSettings()));
        var plan = await resolver.ResolveAsync(piDef, install, new AgentSettings(), Path.GetTempPath(), PermissionModes.Default, cancellationToken: ct);
        Assert.Equal("/usr/local/bin/pi", plan.Executable);
        Assert.Equal("pi-rpc", plan.Transport);
        Assert.Equal(["--mode", "rpc"], plan.Arguments);

        var factory = new AcpProcessSessionFactory(new AcpDialectRegistry());
        await using var session = factory.Create(plan, new AcpSessionCallbacks());
        Assert.IsType<PiRpcSession>(session);
    }

    [Fact]
    public void BuildMcpPayload_supports_stdio_and_http_and_skips_sse()
    {
        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "octopus-collab",
                Transport = "stdio",
                Command = "/opt/octopus/octopus-signal",
                Args = ["--mcp"],
                Env = new() { ["OCTOPUS_COLLAB_TOKEN"] = "secret-token-xyz" },
            },
            new()
            {
                Name = "remote-docs",
                Transport = "http",
                Url = "https://example.com/mcp",
                Headers = new() { ["Authorization"] = "Bearer abc" },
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
        Assert.Equal(3, report.Count);
        Assert.Equal(AcpMcpAttachmentState.Loaded, report[0].State);
        Assert.Equal("stdio", report[0].EffectiveTransport);
        Assert.Equal(AcpMcpAttachmentState.Loaded, report[1].State);
        Assert.Equal("http", report[1].EffectiveTransport);
        Assert.Equal(AcpMcpAttachmentState.SkippedUnsupportedTransport, report[2].State);

        using var doc = JsonDocument.Parse(payloadJson!);
        var collab = doc.RootElement.GetProperty("octopus-collab");
        Assert.Equal("/opt/octopus/octopus-signal", collab.GetProperty("command").GetString());
        Assert.Equal("direct", collab.GetProperty("exposure").GetString());
        var remote = doc.RootElement.GetProperty("remote-docs");
        Assert.Equal("streamable-http", remote.GetProperty("type").GetString());
        Assert.False(doc.RootElement.TryGetProperty("legacy-sse", out _));

        var extScript = PiRpcSession.GenerateMcpExtensionScript();
        Assert.DoesNotContain("secret-token-xyz", extScript, StringComparison.Ordinal);
        Assert.Contains("delete process.env[ENV_KEY]", extScript, StringComparison.Ordinal);
        Assert.Contains("registerMcpServer", extScript, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildMcpPayload_resolves_auto_transport_to_http_or_stdio_fallback()
    {
        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "octopus-collab",
                Transport = "auto",
                Url = "http://127.0.0.1:43210/mcp",
                Headers = new() { ["Authorization"] = "Bearer secret-tok" },
                Command = "/opt/octopus/octopus-signal",
                Args = ["--mcp"],
            },
            new()
            {
                Name = "stdio-only-auto",
                Transport = "auto",
                Command = "/opt/octopus/octopus-signal",
                Args = ["--mcp"],
            },
            new()
            {
                Name = "broken-auto",
                Transport = "auto",
            },
        };

        var (payloadJson, report) = PiRpcSession.BuildMcpPayload(servers);
        Assert.NotNull(payloadJson);
        Assert.Equal(3, report.Count);
        Assert.Equal(AcpMcpAttachmentState.Loaded, report[0].State);
        Assert.Equal("http", report[0].EffectiveTransport);
        Assert.Equal(AcpMcpAttachmentState.Loaded, report[1].State);
        Assert.Equal("stdio", report[1].EffectiveTransport);
        Assert.Equal(AcpMcpAttachmentState.SkippedInvalidConfig, report[2].State);

        using var doc = JsonDocument.Parse(payloadJson!);
        var collab = doc.RootElement.GetProperty("octopus-collab");
        Assert.Equal("streamable-http", collab.GetProperty("type").GetString());
        Assert.Equal("http://127.0.0.1:43210/mcp", collab.GetProperty("url").GetString());
        Assert.Equal("Bearer secret-tok", collab.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("direct", collab.GetProperty("exposure").GetString());

        var stdioFallback = doc.RootElement.GetProperty("stdio-only-auto");
        Assert.Equal("/opt/octopus/octopus-signal", stdioFallback.GetProperty("command").GetString());
    }

    [Fact]
    public async Task PiRpcSession_streams_events_injects_mcp_and_handles_controls_against_mock_rpc()
    {
        var ct = TestContext.Current.CancellationToken;
        var nodePath = FindExecutable("node");
        Assert.False(string.IsNullOrWhiteSpace(nodePath), "Node.js is required to run the mock Pi RPC test.");

        var tempDir = Directory.CreateTempSubdirectory("octopus-pi-mock-").FullName;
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
                    usage: { input: 10, output: 5, totalTokens: 15 },
                    assistantMessageEvent: { type: "text_delta", contentIndex: 1, delta: "Done!" },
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

        try
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string val)
                {
                    env[key] = val;
                }
            }

            var plan = new AcpLaunchPlan(
                Executable: nodePath!,
                Arguments: [mockScriptPath],
                Environment: env,
                UnsetEnvironment: [],
                WorkingDirectory: tempDir,
                DialectId: "generic",
                PermissionStrategy: AcpPermissionStrategy.ClientApproval,
                SourceLabel: "mock-pi",
                AgentVersion: "1.11.0",
                Transport: "pi-rpc");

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

            var events = new List<AcpRuntimeEvent>();
            string? createdExtPath = null;
            await using (var session = new PiRpcSession(plan, GenericAcpDialect.Instance, callbacks))
            {
                session.EventReceived += evt => events.Add(evt);
                var started = await session.StartAsync(tempDir, cancellationToken: ct);
                Assert.Equal("pi-sess-42", started.SessionId);
                Assert.Equal("anthropic/claude-sonnet-4", started.Models?.CurrentModelId);
                Assert.Single(started.ConfigOptions);
                Assert.Equal("medium", started.ConfigOptions[0].CurrentValue);
                Assert.Single(started.AvailableCommands!);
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

            // Extension file must be cleaned up on DisposeAsync.
            Assert.False(string.IsNullOrWhiteSpace(createdExtPath));
            Assert.False(File.Exists(createdExtPath));

            using var finalCapture = JsonDocument.Parse(await File.ReadAllTextAsync(capturePath, ct));
            Assert.Contains(
                finalCapture.RootElement.GetProperty("uiResponses").EnumerateArray(),
                r => r.GetProperty("id").GetString() == "ui-1" && r.GetProperty("cancelled").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PiRpcSession_connects_to_real_pi_cli_when_installed_and_loads_mcp_extension()
    {
        var ct = TestContext.Current.CancellationToken;
        var piExe = FindExecutable("pi");
        if (string.IsNullOrWhiteSpace(piExe))
        {
            return;
        }

        var tempDir = Directory.CreateTempSubdirectory("octopus-pi-live-").FullName;
        try
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string val)
                {
                    env[key] = val;
                }
            }

            var plan = new AcpLaunchPlan(
                Executable: piExe,
                Arguments: ["--mode", "rpc", "--no-session"],
                Environment: env,
                UnsetEnvironment: [],
                WorkingDirectory: tempDir,
                DialectId: "generic",
                PermissionStrategy: AcpPermissionStrategy.ClientApproval,
                SourceLabel: "pi --mode rpc",
                AgentVersion: "1.11.0",
                InitializeTimeout: TimeSpan.FromSeconds(30),
                Transport: "pi-rpc");

            var callbacks = new AcpSessionCallbacks
            {
                McpServers =
                [
                    new AcpMcpServerConfig
                    {
                        Name = "octopus-collab",
                        Transport = "stdio",
                        Command = OperatingSystem.IsWindows() ? "C:\\Windows\\System32\\cmd.exe" : "/bin/sh",
                        Args = ["--mcp"],
                        Env = new() { ["OCTOPUS_COLLAB_TOKEN"] = "live-smoke-token" },
                    },
                ],
            };

            await using var session = new PiRpcSession(plan, GenericAcpDialect.Instance, callbacks);
            var started = await session.StartAsync(tempDir, cancellationToken: ct);
            Assert.False(string.IsNullOrWhiteSpace(started.SessionId));
            Assert.Contains(started.AvailableCommands!, c => string.Equals(c.Name, "mcp", StringComparison.Ordinal));
            Assert.Contains(started.McpAttachments, a => a.Name == "octopus-collab" && a.State == AcpMcpAttachmentState.Loaded);
            Assert.DoesNotContain("Pi extension error", session.GetStderrSnapshot(), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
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
