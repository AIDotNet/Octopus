using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Terminals;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PiCliMcpInjectorTests
{
    [Fact]
    public async Task CollabCliMcpInjector_PlansPiExtension_AndCleansUpOnLeaseDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var pi = catalog.Find("pi");
        Assert.NotNull(pi);
        Assert.Equal(AgentCliMcpModes.PiExtension, pi!.CliMcp?.Mode);
        Assert.Equal("0.99.0", pi.CliMcp?.MinVersion);

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        server.AttachHandler(new StubCollabToolHandler());
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "pi-item-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "pi",
            Title = "Pi Terminal",
        };

        var plan = injector.Plan(pi, item, fakeForwarder, "pi", installedVersion: "1.11.0");
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.Arguments.Count);
        Assert.Equal("--extension", plan.Arguments[0]);
        var extPath = plan.Arguments[1];
        Assert.EndsWith(".mjs", extPath, StringComparison.Ordinal);
        Assert.True(File.Exists(extPath));

        var token = plan.Environment[CollabMcpServer.TokenEnvVariable];
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(item.Id, plan.Environment[CollabMcpServer.ItemIdEnvVariable]);
        Assert.False(string.IsNullOrWhiteSpace(plan.Environment[CollabMcpServer.UrlEnvVariable]));

        var scriptText = await File.ReadAllTextAsync(extPath, ct);
        Assert.DoesNotContain(token, scriptText, StringComparison.Ordinal);
        Assert.Contains("registerMcpServer", scriptText, StringComparison.Ordinal);
        Assert.Contains("delete process.env[TOKEN_ENV]", scriptText, StringComparison.Ordinal);
        Assert.Contains("\"direct\"", scriptText, StringComparison.Ordinal);
        Assert.Contains("octopus-collab", scriptText, StringComparison.Ordinal);

        plan.Lease!.Dispose();
        Assert.False(File.Exists(extPath));
    }

    [Fact]
    public async Task CollabCliMcpInjector_PiExtension_FailsClosedBelowMinVersionOrUnknownVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var pi = catalog.Find("pi");
        Assert.NotNull(pi);

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        server.AttachHandler(new StubCollabToolHandler());
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "pi-item-old",
            Kind = ProjectItemKind.Agent,
            AgentId = "pi",
            Title = "Old Pi",
        };

        Assert.Null(injector.Plan(pi!, item, fakeForwarder, "pi", installedVersion: "0.98.9"));
        Assert.Null(injector.Plan(pi!, item, fakeForwarder, "pi", installedVersion: null));
        Assert.Null(injector.Plan(pi!, item, fakeForwarder, "not-pi", installedVersion: "1.11.0"));
    }

    [Fact]
    public void ItemLaunchService_PlansPiTerminalLaunch_WithExtension_OnCurrentMachine()
    {
        var piExe = FindExecutableOnPath("pi");
        var forwarderExe = FindBuiltSignalForwarder();
        if (string.IsNullOrWhiteSpace(piExe) || string.IsNullOrWhiteSpace(forwarderExe))
        {
            return;
        }

        var prevForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarderExe);
        AwAppHost.Reset();
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        var projectDir = Path.Combine(session.Paths.Root, "proj");
        Directory.CreateDirectory(projectDir);

        try
        {
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<ISettingsStore>(session.Settings));
                services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FixedPiScanner(piExe, "1.11.0")));
            };
            session.Settings.Update(s =>
            {
                s.Agents.Collab.Enabled = true;
                s.Agents.Collab.EnableTerminalBridge = true;
            });

            var server = AwAppHost.Get<CollabMcpServer>();
            server.AttachHandler(new StubCollabToolHandler());
            Assert.True(server.Start());

            var projects = AwAppHost.Get<IProjectService>();
            var project = projects.AddProject(projectDir, "proj");
            var item = new ProjectItem
            {
                Id = "pi-term-di-test",
                Kind = ProjectItemKind.Agent,
                AgentId = "pi",
                Title = "Pi Terminal",
                Surface = AgentSurface.Terminal,
            };
            projects.AddItem(project, item);

            var launchService = AwAppHost.Get<IItemLaunchService>();
            var planned = launchService.PlanLaunch(project, item, allowResume: false);
            using var lease = planned.Lease;
            var allArgs = string.Join(" ", planned.Spec.Arguments);
            Assert.Contains("--extension", allArgs, StringComparison.Ordinal);
            Assert.True(planned.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
        }
        finally
        {
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.Reset();
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, prevForwarder);
        }
    }

    [Fact]
    public async Task OpenAgentTerminalTab_UsesItemLaunchService_AndAttachesPiCollabMcpExtension()
    {
        var ct = TestContext.Current.CancellationToken;
        var piExe = FindExecutableOnPath("pi");
        var forwarderExe = FindBuiltSignalForwarder();
        if (string.IsNullOrWhiteSpace(piExe) || string.IsNullOrWhiteSpace(forwarderExe))
        {
            return;
        }

        var prevForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarderExe);
        AwAppHost.Reset();
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        var projectDir = Path.Combine(session.Paths.Root, "proj-open-term");
        Directory.CreateDirectory(projectDir);

        try
        {
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<ISettingsStore>(session.Settings));
                services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FixedPiScanner(piExe, "1.11.0")));
                services.Replace(ServiceDescriptor.Singleton<ITerminalConnectionFactory>(new NoopTerminalConnectionFactory()));
            };
            session.Settings.Update(s =>
            {
                s.Agents.Collab.Enabled = true;
                s.Agents.Collab.EnableTerminalBridge = true;
            });

            var server = AwAppHost.Get<CollabMcpServer>();
            server.AttachHandler(new StubCollabToolHandler());
            Assert.True(server.Start());

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            var project = await runtime.AddProjectAsync(projectDir, "Pi Term Project", activate: true, ct);

            var pane = runtime.OpenAgentTerminalTab("pi");
            Assert.NotNull(pane);

            var created = Assert.Single(project.Items);
            Assert.Equal(ProjectItemKind.Agent, created.Kind);
            Assert.Equal("pi", created.AgentId);
            Assert.Equal(AgentSurface.Terminal, created.Surface);
            Assert.Null(created.RunCommand);

            var termView = Assert.IsType<AwTerminalTabView>(pane!.Content);
            Assert.NotNull(termView.State.LaunchSpec);
            var allArgs = string.Join(" ", termView.State.LaunchSpec!.Arguments);
            Assert.Contains("--extension", allArgs, StringComparison.Ordinal);
            Assert.True(termView.State.LaunchSpec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            Assert.Contains(termView.State.AttachedMcpServers, static m => m.Name == CollabMcpServer.ServerName);
        }
        finally
        {
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.Reset();
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, prevForwarder);
        }
    }

    private sealed class NoopTerminalConnectionFactory : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            throw new InvalidOperationException("Connection start not expected in this test.");
    }

    private sealed class FixedPiScanner(string path, string version) : IAgentScanner
    {
        private readonly AgentScanResult _result = new()
        {
            ScannedAt = DateTimeOffset.UtcNow,
            Installations = [new AgentInstallation { AgentId = "pi", Path = path, Version = version }],
        };
        public AgentScanResult Current => _result;
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public AgentInstallation? Find(string agentId) =>
            string.Equals(agentId, "pi", StringComparison.OrdinalIgnoreCase) ? _result.Installations[0] : null;
    }

    [Fact]
    public async Task RealPi_ConnectsToCollabMcpServer_AndRegistersDirectTools_InCliAndGuiRpcModes()
    {
        var ct = TestContext.Current.CancellationToken;
        var piExe = FindExecutableOnPath("pi");
        var forwarderExe = FindBuiltSignalForwarder();
        if (string.IsNullOrWhiteSpace(piExe) || string.IsNullOrWhiteSpace(forwarderExe))
        {
            return;
        }

        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        var catalog = new AgentCatalog(session.Paths);
        var piDef = catalog.Find("pi")!;

        using var server = new CollabMcpServer();
        server.AttachHandler(new StubCollabToolHandler());
        Assert.True(server.Start());

        var tempDir = Directory.CreateTempSubdirectory("octopus-pi-e2e-").FullName;
        var cliReportPath = Path.Combine(tempDir, "cli-probe.json");
        var rpcReportPath = Path.Combine(tempDir, "rpc-probe.json");
        var probeExtPath = Path.Combine(tempDir, "probe-tools.mjs");

        var probeScript = """
            import fs from "node:fs";

            export default function (pi) {
              pi.registerCommand("probe-mcp", {
                description: "Wait for octopus-collab MCP tools and dump report",
                handler: async (_args, _ctx) => {
                  const reportPath = process.env.OCTOPUS_PROBE_REPORT_PATH;
                  const deadline = Date.now() + 8000;
                  let allTools = [];
                  let activeTools = [];
                  while (Date.now() < deadline) {
                    allTools = typeof pi.getAllTools === "function" ? pi.getAllTools().map(t => t.name) : [];
                    activeTools = typeof pi.getActiveTools === "function" ? pi.getActiveTools() : [];
                    if (allTools.some(n => n.startsWith("mcp__octopus_collab__"))) {
                      break;
                    }
                    await new Promise(r => setTimeout(r, 150));
                  }
                  const report = {
                    allMcpTools: allTools.filter(n => n.startsWith("mcp__octopus_collab__")),
                    activeMcpTools: activeTools.filter(n => n.startsWith("mcp__octopus_collab__")),
                    collabTokenInEnv: Object.prototype.hasOwnProperty.call(process.env, "OCTOPUS_COLLAB_TOKEN"),
                    rpcPayloadInEnv: Object.prototype.hasOwnProperty.call(process.env, "OCTOPUS_PI_RPC_MCP_SERVERS"),
                  };
                  if (reportPath) {
                    fs.writeFileSync(reportPath, JSON.stringify(report, null, 2));
                  }
                },
              });
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(probeExtPath, probeScript, ct);

        try
        {
            // 1. CLI path: CollabCliMcpInjector -> pi --mode rpc --extension <generated>
            using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
            var cliItem = new ProjectItem
            {
                Id = "pi-e2e-cli",
                Kind = ProjectItemKind.Agent,
                AgentId = "pi",
                Title = "Pi CLI E2E",
            };
            var cliPlan = injector.Plan(piDef, cliItem, forwarderExe, "pi", installedVersion: "1.11.0");
            Assert.NotNull(cliPlan);
            using (var cliLease = cliPlan!.Lease)
            {
                var cliEnv = CloneProcessEnvironment();
                foreach (var (k, v) in cliPlan.Environment)
                {
                    cliEnv[k] = v;
                }
                cliEnv["OCTOPUS_PROBE_REPORT_PATH"] = cliReportPath;

                var cliArgs = new List<string> { "--mode", "rpc", "--no-session" };
                cliArgs.AddRange(cliPlan.Arguments);
                cliArgs.Add("--extension");
                cliArgs.Add(probeExtPath);

                var cliRpcPlan = new AcpLaunchPlan(
                    Executable: piExe,
                    Arguments: cliArgs,
                    Environment: cliEnv,
                    UnsetEnvironment: [],
                    WorkingDirectory: tempDir,
                    DialectId: "generic",
                    PermissionStrategy: AcpPermissionStrategy.ClientApproval,
                    SourceLabel: "pi-cli-e2e",
                    AgentVersion: "1.11.0",
                    InitializeTimeout: TimeSpan.FromSeconds(30),
                    Transport: "pi-rpc");

                await using var cliSession = new PiRpcSession(cliRpcPlan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
                _ = await cliSession.StartAsync(tempDir, cancellationToken: ct);
                _ = await cliSession.PromptAsync("/probe-mcp", cancellationToken: ct);
            }

            Assert.True(File.Exists(cliReportPath), "CLI probe report was not written.");
            using (var cliDoc = JsonDocument.Parse(await File.ReadAllTextAsync(cliReportPath, ct)))
            {
                var allMcp = cliDoc.RootElement.GetProperty("allMcpTools").EnumerateArray().Select(e => e.GetString()!).ToList();
                var activeMcp = cliDoc.RootElement.GetProperty("activeMcpTools").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.Contains("mcp__octopus_collab__list_peers", allMcp);
                Assert.Contains("mcp__octopus_collab__delegate_task", allMcp);
                Assert.Contains("mcp__octopus_collab__list_peers", activeMcp);
                Assert.False(cliDoc.RootElement.GetProperty("collabTokenInEnv").GetBoolean());
            }

            // 2. GUI RPC path: PiRpcSession + production CollabMcpServer.BuildAcpServerConfig (Transport = "auto")
            var autoCollabConfig = server.BuildAcpServerConfig("pi-e2e-rpc", forwarderExe);
            Assert.NotNull(autoCollabConfig);
            Assert.Equal("auto", autoCollabConfig!.Transport);
            var rpcEnv = CloneProcessEnvironment();
            rpcEnv["OCTOPUS_PROBE_REPORT_PATH"] = rpcReportPath;

            var guiPlan = new AcpLaunchPlan(
                Executable: piExe,
                Arguments: ["--mode", "rpc", "--no-session", "--extension", probeExtPath],
                Environment: rpcEnv,
                UnsetEnvironment: [],
                WorkingDirectory: tempDir,
                DialectId: "generic",
                PermissionStrategy: AcpPermissionStrategy.ClientApproval,
                SourceLabel: "pi-rpc-e2e",
                AgentVersion: "1.11.0",
                InitializeTimeout: TimeSpan.FromSeconds(30),
                Transport: "pi-rpc");

            var guiCallbacks = new AcpSessionCallbacks
            {
                McpServers = [autoCollabConfig],
            };

            await using (var guiSession = new PiRpcSession(guiPlan, GenericAcpDialect.Instance, guiCallbacks))
            {
                var started = await guiSession.StartAsync(tempDir, cancellationToken: ct);
                Assert.Contains(
                    started.McpAttachments,
                    a => a.Name == CollabMcpServer.ServerName
                        && a.State == AcpMcpAttachmentState.Loaded
                        && a.EffectiveTransport == "http");
                _ = await guiSession.PromptAsync("/probe-mcp", cancellationToken: ct);
            }

            Assert.True(File.Exists(rpcReportPath), "GUI RPC probe report was not written.");
            using (var rpcDoc = JsonDocument.Parse(await File.ReadAllTextAsync(rpcReportPath, ct)))
            {
                var allMcp = rpcDoc.RootElement.GetProperty("allMcpTools").EnumerateArray().Select(e => e.GetString()!).ToList();
                var activeMcp = rpcDoc.RootElement.GetProperty("activeMcpTools").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.Contains("mcp__octopus_collab__list_peers", allMcp);
                Assert.Contains("mcp__octopus_collab__delegate_task", allMcp);
                Assert.Contains("mcp__octopus_collab__list_peers", activeMcp);
                Assert.False(rpcDoc.RootElement.GetProperty("rpcPayloadInEnv").GetBoolean());
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static Dictionary<string, string> CloneProcessEnvironment()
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

    private static string? FindExecutableOnPath(string name)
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

    private static string? FindBuiltSignalForwarder()
    {
        var fileName = OperatingSystem.IsWindows() ? "octopus-signal.exe" : "octopus-signal";
        var candidate = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(candidate)) return candidate;
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var built = Path.Combine(repoRoot, "src", "Octopus.SignalForwarder", "bin", "Debug", "net11.0", fileName);
        return File.Exists(built) ? built : null;
    }

    private sealed class StubCollabToolHandler : ICollabToolHandler
    {
        public JsonArray ListTools()
        {
            var tools = new JsonArray();
            tools.Add((JsonNode)MakeTool("list_peers", "List active sessions and agents."));
            tools.Add((JsonNode)MakeTool("delegate_task", "Assign a task asynchronously to another agent."));
            tools.Add((JsonNode)MakeTool("send_message", "Send a message to an existing session."));
            tools.Add((JsonNode)MakeTool("await_events", "Wait for delegated task or thread events."));
            return tools;
        }

        public Task<JsonObject> CallToolAsync(
            string callerItemId,
            string toolName,
            JsonObject? arguments,
            CancellationToken cancellationToken)
        {
            var content = new JsonArray();
            content.Add((JsonNode)new JsonObject
            {
                ["type"] = "text",
                ["text"] = $"{{\"caller\":\"{callerItemId}\",\"tool\":\"{toolName}\",\"ok\":true}}",
            });
            return Task.FromResult(new JsonObject { ["content"] = content });
        }

        private static JsonObject MakeTool(string name, string description) => new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(),
            },
        };
    }
}
