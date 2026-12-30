using System.Runtime.InteropServices;
using System.Text.Json;
using AwAUI;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Services;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue562To565RegressionTests
{
    [Fact]
    public void Pi_acp_background_continuation_stops_streaming_on_running_false_and_ignores_late_notice_during_active_turn_564()
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "pi",
            AgentName = "Pi",
            WorkingDirectory = Path.GetTempPath(),
        };
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, timeProvider: TimeProvider.System);
        bridge.BeginSession(protocolVersion: 1);

        // 1. User completes a normal turn (end_turn).
        var firstEpoch = bridge.BeginUserTurn("Run check");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Initial reply", MessageId: null));
        bridge.FlushPendingEvents();
        bridge.EndUserTurn(firstEpoch, new AcpPromptResult { StopReason = "end_turn" });

        var initialAssistant = Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant);
        Assert.False(initialAssistant.IsStreaming);
        Assert.False(bridge.IsTurnActive);

        // 2. Pi continues running outside any user turn and emits a pending tool call + prose,
        // creating a lingering streaming assistant message.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "pi-bg-tool-1",
            Title = "Read file",
            Status = "pending",
        }));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Background follow-up result", MessageId: null));
        bridge.FlushPendingEvents();

        var assistants = state.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        var bgAssistant = assistants[1];
        Assert.True(bgAssistant.IsStreaming);
        Assert.Single(bgAssistant.ToolCalls, static t => t.Id == "pi-bg-tool-1");

        // 3. Pi finishes background continuation via session_info_update._meta.piAcp.running=false.
        using var stopMetaDoc = JsonDocument.Parse("""{"piAcp":{"running":false}}""");
        bridge.EnqueueEvent(new AcpSessionInfoUpdatedEvent(new AcpSessionInfoUpdate
        {
            Meta = stopMetaDoc.RootElement.Clone(),
        }));
        bridge.FlushPendingEvents();

        Assert.False(bgAssistant.IsStreaming);
        Assert.Contains("Background follow-up result", bgAssistant.MarkdownText, StringComparison.Ordinal);
        Assert.Single(bgAssistant.ToolCalls, static t => t.Id == "pi-bg-tool-1");

        // 4. If a new user turn is already active, a late running=false notice must be ignored.
        var secondEpoch = bridge.BeginUserTurn("Next question");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Still working...", MessageId: null));
        bridge.FlushPendingEvents();
        var activeAssistant = state.Messages.Last(static m => m.Kind == AwTimelineItemKind.Assistant);
        Assert.True(activeAssistant.IsStreaming);
        Assert.True(bridge.IsTurnActive);

        bridge.EnqueueEvent(new AcpSessionInfoUpdatedEvent(new AcpSessionInfoUpdate
        {
            Meta = stopMetaDoc.RootElement.Clone(),
        }));
        bridge.FlushPendingEvents();

        Assert.True(activeAssistant.IsStreaming);
        Assert.True(bridge.IsTurnActive);
        bridge.EndUserTurn(secondEpoch, new AcpPromptResult { StopReason = "end_turn" });
        Assert.False(activeAssistant.IsStreaming);
    }

    [Fact]
    public void Parser_extracts_pi_acp_running_state_from_session_info_meta_564()
    {
        using var runningFalse = JsonDocument.Parse("""{"piAcp":{"running":false}}""");
        Assert.True(AcpProtocolParser.TryGetPiAcpRunningState(runningFalse.RootElement, out var stateFalse));
        Assert.False(stateFalse);

        using var runningTrue = JsonDocument.Parse("""{"piAcp":{"running":true}}""");
        Assert.True(AcpProtocolParser.TryGetPiAcpRunningState(runningTrue.RootElement, out var stateTrue));
        Assert.True(stateTrue);

        using var missing = JsonDocument.Parse("""{"other":{"running":false}}""");
        Assert.False(AcpProtocolParser.TryGetPiAcpRunningState(missing.RootElement, out _));
        Assert.False(AcpProtocolParser.TryGetPiAcpRunningState(null, out _));
    }

    [Fact]
    public void Custom_provider_entering_openai_responses_url_auto_enables_endpoint_for_codex_562()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        using var providerService = new ModelProviderService(providerStore, secretStore);
        var catalog = new AgentCatalog(session.Paths);
        var codex = catalog.Find("codex")!;

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            ModelProviderService = providerService,
            AgentCatalog = catalog,
        };

        using var handle = session.MountNode(page, new Size(1040, 720));

        // 1. Add custom gateway (OpenAIResponses starts disabled by default).
        var created = page.AddCustomProvider();
        Assert.Empty(providerService.ListCompatibleProviders(codex));

        // 2. Typing a non-empty Base URL into OpenAI Responses and committing auto-enables OpenAIResponses for Codex.
        page.SetEndpointUrlDraft(created.Id, ProviderProtocol.OpenAIResponses, "https://gw.custom.example/v1");
        page.CommitEndpointUrlDraft(created.Id, ProviderProtocol.OpenAIResponses);
        session.PumpFrames(2);

        var updated = providerService.Find(created.Id);
        Assert.NotNull(updated);
        Assert.True(updated.SupportsProtocol(ProviderProtocol.OpenAIResponses));
        Assert.Single(providerService.ListCompatibleProviders(codex), p => p.Id == created.Id);

        // 3. Toggling another disabled endpoint (Anthropic) ON with an empty URL auto-prefills from the existing endpoint URL.
        page.ToggleEndpointEnabled(created.Id, ProviderProtocol.Anthropic, enabled: true);
        session.PumpFrames(2);

        var withAnthropic = providerService.Find(created.Id);
        Assert.NotNull(withAnthropic);
        Assert.True(withAnthropic.TryGetEndpoint(ProviderProtocol.Anthropic, out var anthropicEp, enabledOnly: true));
        Assert.False(string.IsNullOrWhiteSpace(anthropicEp?.BaseUrl));
    }

    [Fact]
    public void Unix_signal_guard_records_sighup_and_recent_helper_launches_without_exiting_563()
    {
        var tempLogs = Path.Combine(Path.GetTempPath(), "octopus-sighup-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempLogs);
        try
        {
            ProcessLaunchLog.Record(
                pid: 82859,
                fileName: "/usr/bin/git",
                arguments: ["-C", "/Users/alice/secret", "status", "--porcelain"]);

            using var guard = AwUnixSignalGuard.Install(tempLogs);
            guard.RecordSignal(PosixSignal.SIGHUP);
            guard.RecordSignal(PosixSignal.SIGHUP);

            Assert.Equal(2, guard.SighupCount);
            var logPath = Path.Combine(tempLogs, "signals.log");
            Assert.True(File.Exists(logPath));
            var content = File.ReadAllText(logPath);
            Assert.Contains("Ignored SIGHUP (#1", content, StringComparison.Ordinal);
            Assert.Contains("Ignored SIGHUP (#2", content, StringComparison.Ordinal);
            Assert.Contains("pid=82859 git -C <redacted> status --porcelain", content, StringComparison.Ordinal);
            Assert.DoesNotContain("alice", content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempLogs, recursive: true); }
            catch (IOException) { }
        }
    }
}
