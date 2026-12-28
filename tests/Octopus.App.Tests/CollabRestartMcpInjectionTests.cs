using AwA.Arc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabRestartMcpInjectionTests
{
    [Fact]
    public async Task Restart_restoring_agy_and_codex_acp_sessions_reinjects_live_octopus_collab_endpoint_and_fresh_token()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var projectDir = Path.Combine(paths.Root, "repo-collab-restart");
        Directory.CreateDirectory(projectDir);

        string agyItemId;
        string codexItemId;
        string? run1Endpoint;
        string? run1AgyAuth;
        string? run1CodexAuth;

        // Run 1: open agy and codex ACP sessions, verify octopus-collab MCP injection, then flush and shut down.
        {
            var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new RecordingTransportFactory(transports), ct);
            try
            {
                runtime.Settings.Update(static s => s.Agents.Collab.Enabled = true);
                await runtime.AddProjectAsync(projectDir, "repo-collab-restart", activate: true, ct);

                var agyPane = runtime.OpenAgentTab("agy", workingDirectory: projectDir);
                var codexPane = runtime.OpenAgentTab("codex", workingDirectory: projectDir);
                Assert.NotNull(agyPane);
                Assert.NotNull(codexPane);
                agyItemId = agyPane.Id;
                codexItemId = codexPane.Id;

                var agyController = runtime.FindAgentSession(agyItemId);
                var codexController = runtime.FindAgentSession(codexItemId);
                Assert.NotNull(agyController);
                Assert.NotNull(codexController);

                await agyController.EnsureStartedAsync(cancellationToken: ct);
                await codexController.EnsureStartedAsync(cancellationToken: ct);

                var server1 = AwAppHost.TryGetExisting<CollabMcpServer>();
                Assert.NotNull(server1);
                Assert.True(server1.IsRunning);
                run1Endpoint = server1.EndpointUrl;

                var agyReq1 = transports.First(t => t.LastStartRequest?.AgentId == "agy").LastStartRequest!;
                var codexReq1 = transports.First(t => t.LastStartRequest?.AgentId == "codex").LastStartRequest!;
                var agyCollab1 = Assert.Single(agyReq1.McpServers ?? [], static s => string.Equals(s.Name, CollabMcpServer.ServerName, StringComparison.OrdinalIgnoreCase));
                var codexCollab1 = Assert.Single(codexReq1.McpServers ?? [], static s => string.Equals(s.Name, CollabMcpServer.ServerName, StringComparison.OrdinalIgnoreCase));

                Assert.Equal(run1Endpoint, agyCollab1.Url);
                Assert.Equal(run1Endpoint, codexCollab1.Url);
                run1AgyAuth = agyCollab1.Headers["Authorization"];
                run1CodexAuth = codexCollab1.Headers["Authorization"];
                Assert.True(server1.TryAuthenticateBearer(run1AgyAuth, out var agyOwner1) && agyOwner1 == agyItemId);
                Assert.True(server1.TryAuthenticateBearer(run1CodexAuth, out var codexOwner1) && codexOwner1 == codexItemId);

                await runtime.ProjectService.FlushAsync();
            }
            finally
            {
                DisposeRuntimeHost(runtime);
            }
        }

        // Run 2: simulated restart/update over the same data directory (new CollabMcpServer port & tokens).
        {
            var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new RecordingTransportFactory(transports), ct);
            try
            {
                var server2 = AwAppHost.TryGetExisting<CollabMcpServer>();
                Assert.NotNull(server2);
                Assert.True(server2.IsRunning);
                var run2Endpoint = server2.EndpointUrl;
                Assert.False(string.IsNullOrWhiteSpace(run2Endpoint));

                // The active restored tab (codex) must already be materialized on startup with live octopus-collab,
                // and opening the other restored tab (agy) must also inject the live endpoint and fresh token.
                var codexController = runtime.FindAgentSession(codexItemId);
                Assert.NotNull(codexController);

                var restoredAgyItem = runtime.ProjectService.FindItem(agyItemId);
                Assert.NotNull(restoredAgyItem);
                Assert.NotNull(runtime.ActiveProjectDock);
                runtime.ActiveProjectDock.OpenItem(restoredAgyItem, activate: true);
                var agyController = runtime.FindAgentSession(agyItemId);
                Assert.NotNull(agyController);

                await agyController.EnsureStartedAsync(agyController.ConfiguredResumeSessionId, ct);
                await codexController.EnsureStartedAsync(codexController.ConfiguredResumeSessionId, ct);

                var agyReq2 = transports.Last(t => t.LastStartRequest?.AgentId == "agy").LastStartRequest!;
                var codexReq2 = transports.Last(t => t.LastStartRequest?.AgentId == "codex").LastStartRequest!;
                var agyCollab2 = Assert.Single(agyReq2.McpServers ?? [], static s => string.Equals(s.Name, CollabMcpServer.ServerName, StringComparison.OrdinalIgnoreCase));
                var codexCollab2 = Assert.Single(codexReq2.McpServers ?? [], static s => string.Equals(s.Name, CollabMcpServer.ServerName, StringComparison.OrdinalIgnoreCase));

                Assert.Equal(run2Endpoint, agyCollab2.Url);
                Assert.Equal(run2Endpoint, codexCollab2.Url);
                var run2AgyAuth = agyCollab2.Headers["Authorization"];
                var run2CodexAuth = codexCollab2.Headers["Authorization"];
                Assert.NotEqual(run1AgyAuth, run2AgyAuth);
                Assert.NotEqual(run1CodexAuth, run2CodexAuth);
                Assert.True(server2.TryAuthenticateBearer(run2AgyAuth, out var agyOwner2) && agyOwner2 == agyItemId);
                Assert.True(server2.TryAuthenticateBearer(run2CodexAuth, out var codexOwner2) && codexOwner2 == codexItemId);

                // Auto-approval predicate for built-in octopus-collab tools must be active on restored sessions.
                Assert.NotNull(agyController.Bridge.AutoApproveToolCall);
                Assert.True(agyController.Bridge.AutoApproveToolCall!(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-batch",
                    Name = "mcp(octopus-collab/batch_open)",
                    Kind = "other",
                }));
            }
            finally
            {
                DisposeRuntimeHost(runtime);
            }
        }
    }

    [Fact]
    public async Task Restored_session_replaces_stale_collab_mcp_url_and_token_with_live_server()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        session.Settings.Update(static s => s.Agents.Collab.Enabled = true);

        using var server = new CollabMcpServer();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new Octopus.App.AgentGui.AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity",
            WorkingDirectory = "/tmp",
        };
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            settings: session.Settings,
            itemId: "item-restored-agy")
        {
            ConfiguredResumeSessionId = "prior-session-123",
            CollabMcp = server,
            McpServerResolver = static (_, _) =>
            [
                new Octopus.Core.Agents.AcpMcpServerConfig
                {
                    Name = CollabMcpServer.ServerName,
                    Transport = "http",
                    Url = "http://127.0.0.1:1/mcp",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer stale-token-from-prior-run",
                    },
                    Enabled = true,
                },
            ],
        };

        // Start live server; controller start must overwrite stale prior-run endpoint & token with the live instance.
        Assert.True(server.Start());
        await controller.StartAsync(resumeSessionId: "prior-session-123", cancellationToken: ct);

        Assert.True(server.IsRunning);
        var collabCfg = Assert.Single(
            transport.LastStartRequest?.McpServers ?? [],
            static s => string.Equals(s.Name, CollabMcpServer.ServerName, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(server.EndpointUrl, collabCfg.Url);
        Assert.True(server.TryAuthenticateBearer(collabCfg.Headers["Authorization"], out var owner));
        Assert.Equal("item-restored-agy", owner);
        Assert.NotNull(controller.Bridge.AutoApproveToolCall);
    }

    private static async Task<AwWorkbenchRuntime> StartRuntimeOverPathsAsync(
        TempAppPaths paths,
        IAwAgentTransportFactory transportFactory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.Home);
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
            services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp => new AgentSessionService(
                sp.GetRequiredService<IAgentAccountDiscovery>(),
                [],
                [],
                sp.GetRequiredService<UserHome>().Path)));
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountDiscovery>(static sp => new AgentAccountDiscovery(
                sp.GetRequiredService<ISignalHub>(),
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                home: sp.GetRequiredService<UserHome>().Path)));
        };

        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        await runtime.InitializeAsync(cancellationToken);
        return runtime;
    }

    private static void DisposeRuntimeHost(AwWorkbenchRuntime runtime)
    {
        runtime.Dispose();
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
    }

    private sealed class RecordingTransportFactory(List<LiveAcpSessionTests.InMemoryFakeAgentTransport> created) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId)
        {
            var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
            {
                SourceLabel = $"{agentId}-acp",
            };
            created.Add(transport);
            return transport;
        }
    }
}
