using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CodexComputerUsePipeSyncTests
{
    [Fact]
    public async Task Codex_session_auto_reconnects_preserving_session_and_timeline_when_cua_pipe_rotates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var fakeHome = Path.Combine(session.Paths.Root, "home");
        var nativeCodexDir = Path.Combine(fakeHome, ".codex");
        Directory.CreateDirectory(nativeCodexDir);
        var nativeConfigPath = Path.Combine(nativeCodexDir, "config.toml");

        const string pipeA = @"\\.\pipe\codex-computer-use-11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string pipeB = @"\\.\pipe\codex-computer-use-22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        await WriteNativeCodexConfigAsync(nativeConfigPath, pipeA, ct);

        var catalog = new AgentCatalog(session.Paths);
        var codex = catalog.Find("codex")!;
        var materializer = new ProviderMaterializer(session.Paths, fakeHome);
        var provider = new ModelProviderRecord
        {
            Id = "codex-cua-provider",
            Name = "Relay",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://relay.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };
        var mat = materializer.Materialize(codex, provider, "sk-cua");
        var isolatedHome = mat.Environment["CODEX_HOME"];
        var isolatedConfigPath = Path.Combine(isolatedHome, "config.toml");

        var startedCount = 0;
        var resumedIds = new List<string?>();
        var observedPipesAtStart = new List<string?>();
        var factory = new FuncTransportFactory(_ =>
        {
            var fake = new LiveAcpSessionTests.InMemoryFakeAgentTransport
            {
                Initialized = new AcpInitializeResult
                {
                    AgentCapabilities = new AcpAgentCapabilities { LoadSession = true },
                },
            };
            fake.OnPrompt = (_, _, written, _) =>
            {
                written?.Invoke();
                fake.Emit(new AcpTextDeltaEvent("message", "ok", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            return new TrackingStartTransport(fake, req =>
            {
                startedCount++;
                resumedIds.Add(req.ResumeSessionId);
                observedPipesAtStart.Add(CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfigPath));
            });
        });

        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        await using var controller = new AwAcpSessionController(state, factory, catalog)
        {
            AppDataDirectory = session.Paths.Root,
            UserHomeDirectory = fakeHome,
            AccountEnvironment = mat.Environment,
            CodexWindowsPipeEnumerator = () => [],
        };

        await controller.StartAsync(cancellationToken: ct);
        Assert.Equal(1, startedCount);
        Assert.Equal(pipeA, observedPipesAtStart[0]);

        await controller.SendPromptAsync("first turn", cancellationToken: ct);
        Assert.Equal(1, startedCount);
        var messageCountAfterFirstTurn = state.Messages.Count;

        // Simulate Codex Desktop restart rotating SKY_CUA_NATIVE_PIPE_DIRECTORY in native ~/.codex/config.toml.
        await WriteNativeCodexConfigAsync(nativeConfigPath, pipeB, ct);

        await controller.SendPromptAsync("second turn using cua_repl", cancellationToken: ct);

        Assert.Equal(2, startedCount);
        Assert.Equal(controller.SessionId, resumedIds[1]);
        Assert.Equal(pipeB, observedPipesAtStart[1]);
        Assert.Equal(pipeB, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfigPath));
        Assert.True(state.Messages.Count > messageCountAfterFirstTurn, "Existing timeline messages must be preserved across auto-reconnect.");
    }

    [Fact]
    public async Task Codex_session_surfaces_reconnect_banner_and_syncs_config_on_mid_turn_cua_pipe_error()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var fakeHome = Path.Combine(session.Paths.Root, "home");
        var nativeCodexDir = Path.Combine(fakeHome, ".codex");
        Directory.CreateDirectory(nativeCodexDir);
        var nativeConfigPath = Path.Combine(nativeCodexDir, "config.toml");

        const string pipeA = @"\\.\pipe\codex-computer-use-aaaa";
        const string pipeB = @"\\.\pipe\codex-computer-use-bbbb";
        await WriteNativeCodexConfigAsync(nativeConfigPath, pipeA, ct);

        var catalog = new AgentCatalog(session.Paths);
        var codex = catalog.Find("codex")!;
        var materializer = new ProviderMaterializer(session.Paths, fakeHome);
        var provider = new ModelProviderRecord
        {
            Id = "codex-cua-midturn",
            Name = "Relay",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://relay.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };
        var mat = materializer.Materialize(codex, provider, "sk-midturn");
        var isolatedHome = mat.Environment["CODEX_HOME"];
        var isolatedConfigPath = Path.Combine(isolatedHome, "config.toml");

        LiveAcpSessionTests.InMemoryFakeAgentTransport? currentTransport = null;
        var factory = new FuncTransportFactory(_ =>
        {
            currentTransport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
            {
                Initialized = new AcpInitializeResult
                {
                    AgentCapabilities = new AcpAgentCapabilities { LoadSession = true },
                },
            };
            return currentTransport;
        });

        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        await using var controller = new AwAcpSessionController(state, factory, catalog)
        {
            AppDataDirectory = session.Paths.Root,
            UserHomeDirectory = fakeHome,
            AccountEnvironment = mat.Environment,
            CodexWindowsPipeEnumerator = () => [],
        };

        await controller.StartAsync(cancellationToken: ct);
        Assert.Null(state.ErrorBanner);

        // Codex Desktop restarts mid-turn and updates native config.toml while node_repl still holds pipeA.
        await WriteNativeCodexConfigAsync(nativeConfigPath, pipeB, ct);

        currentTransport!.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "call-cua-1",
            Name = "cua_repl",
            Status = "failed",
            TextOutputs =
            [
                "Error: Computer Use native pipe is unavailable: failed to connect native pipe: 系统找不到指定的文件。 (os error 2)",
            ],
        }));

        Assert.Equal(pipeB, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfigPath));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiCodexCuaPipeChanged), state.ErrorBanner);

        // Clicking Reconnect (RefreshModelsAsync) restarts the transport with the updated config and clears the banner.
        await controller.RefreshModelsAsync(ct);
        Assert.Null(state.ErrorBanner);
        Assert.Equal(pipeB, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfigPath));
    }

    private static Task WriteNativeCodexConfigAsync(string path, string pipeValue, CancellationToken ct) =>
        File.WriteAllTextAsync(
            path,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeValue.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """,
            ct);

    private sealed class FuncTransportFactory(Func<string, IAwAgentTransport> create) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => create(agentId);
    }

    private sealed class TrackingStartTransport(
        LiveAcpSessionTests.InMemoryFakeAgentTransport inner,
        Action<AwAgentTransportStartRequest> onStart) : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add => inner.EventReceived += value;
            remove => inner.EventReceived -= value;
        }

        public bool IsConnected => inner.IsConnected;
        public string? SessionId => inner.SessionId;
        public int ProtocolVersion => inner.ProtocolVersion;
        public string SourceLabel => inner.SourceLabel;
        public AcpSessionModeState? Modes => inner.Modes;
        public AcpSessionModelState? Models => inner.Models;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => inner.ConfigOptions;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => inner.AvailableCommands;
        public AcpInitializeResult? Initialized => inner.Initialized;

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            onStart(request);
            return inner.StartAsync(request, callbacks, cancellationToken);
        }

        public Task<AcpPromptResult> PromptAsync(
            string promptText,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            inner.PromptAsync(promptText, attachments, onPromptWritten, cancellationToken);

        public Task CancelAsync(CancellationToken cancellationToken = default) => inner.CancelAsync(cancellationToken);
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => inner.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => inner.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => inner.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => inner.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public Task<AcpSessionListResult> ListSessionsAsync(string? cwd = null, string? cursor = null, CancellationToken cancellationToken = default) => inner.ListSessionsAsync(cwd, cursor, cancellationToken);
        public Task LogoutAsync(CancellationToken cancellationToken = default) => inner.LogoutAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
