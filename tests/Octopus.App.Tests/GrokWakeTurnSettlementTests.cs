using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

public sealed class GrokWakeTurnSettlementTests
{
    [Fact]
    public void Grok_wake_turn_keeps_the_follow_up_reply_and_stops_the_working_phrase()
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "grok",
            AgentName = "Grok",
            WorkingDirectory = Path.GetTempPath(),
        };
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, timeProvider: TimeProvider.System);
        bridge.BeginSession(protocolVersion: 1);

        var epoch = bridge.BeginUserTurn("Run the tests");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Tests are still running.", MessageId: null));
        bridge.FlushPendingEvents();
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        var first = Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant);
        Assert.False(first.IsStreaming);
        Assert.False(bridge.IsTurnActive);

        // A text-only wake reply is dropped on ACP v1 unless the remote turn is marked running first.
        bridge.EnqueueEvent(new AcpSessionStateEvent("running", null));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "2376 tests passed.", MessageId: null));
        bridge.FlushPendingEvents();

        var assistants = state.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        var wake = assistants[1];
        Assert.True(wake.IsStreaming);
        Assert.True(wake.ShowLiveStatus);
        Assert.True(state.IsBusy);

        bridge.EnqueueEvent(new AcpSessionStateEvent("idle", "end_turn"));
        bridge.FlushPendingEvents();

        Assert.False(wake.IsStreaming);
        Assert.False(wake.ShowLiveStatus);
        Assert.Contains("2376 tests passed.", wake.MarkdownText, StringComparison.Ordinal);
        Assert.False(state.IsBusy);
        Assert.False(state.Composer.IsTurnActive);
        Assert.False(bridge.IsTurnActive);
    }

    [Fact]
    public void Grok_wake_idle_does_not_settle_a_newer_user_turn()
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "grok",
            AgentName = "Grok",
            WorkingDirectory = Path.GetTempPath(),
        };
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, timeProvider: TimeProvider.System);
        bridge.BeginSession(protocolVersion: 1);

        var firstEpoch = bridge.BeginUserTurn("Start");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Started.", MessageId: null));
        bridge.FlushPendingEvents();
        bridge.EndUserTurn(firstEpoch, new AcpPromptResult { StopReason = "end_turn" });

        var secondEpoch = bridge.BeginUserTurn("Continue");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Still working.", MessageId: null));
        bridge.FlushPendingEvents();
        var active = state.Messages.Last(static m => m.Kind == AwTimelineItemKind.Assistant);
        Assert.True(active.IsStreaming);

        bridge.EnqueueEvent(new AcpSessionStateEvent("idle", "end_turn"));
        bridge.FlushPendingEvents();

        Assert.True(active.IsStreaming);
        Assert.True(bridge.IsTurnActive);
        bridge.EndUserTurn(secondEpoch, new AcpPromptResult { StopReason = "end_turn" });
        Assert.False(active.IsStreaming);
    }
}
