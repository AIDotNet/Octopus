using System.Text.Json;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CompactionNoticeTests
{
    [Fact]
    public void Summary_chunks_stay_in_one_notice_between_streamed_paragraphs()
    {
        var state = new AwAgentGuiTabState();
        using var bridge = new AwAgentTurnBridge(state);
        bridge.BeginSession(2);
        var epoch = bridge.BeginUserTurn("review");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Before", "before"));
        bridge.EnqueueEvent(Chunk("c", "Context"));
        bridge.EnqueueEvent(Chunk("c", " "));
        bridge.EnqueueEvent(Chunk("c", "saved."));
        bridge.EnqueueEvent(new AcpCompactionEvent(new AcpCompactionUpdate { CompactionId = "c", Status = "completed" }));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "After", "after"));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        Assert.DoesNotContain(state.Messages, static m => m.Kind == AwTimelineItemKind.System);
        var assistant = Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant);
        Assert.Collection(assistant.Segments,
            s => Assert.Equal("Before", Assert.IsType<AwMarkdownSegment>(s).Text),
            s => Assert.Equal("Context saved.", Assert.IsType<AwNoticeSegment>(s).Text),
            s => Assert.Equal("After", Assert.IsType<AwMarkdownSegment>(s).Text));
    }

    [Fact]
    public void Replay_groups_by_compaction_id_and_a_complete_snapshot_replaces_the_partial_summary()
    {
        var state = new AwAgentGuiTabState();
        using var bridge = new AwAgentTurnBridge(state);
        var generation = bridge.BeginSession(2);
        bridge.BeginHistoryReplay(generation, acceptReplay: true);
        bridge.EnqueueEvent(Chunk("first", "Draft") with { IsReplay = true });
        bridge.EnqueueEvent(Chunk("second", "Other") with { IsReplay = true });
        bridge.EnqueueEvent(Chunk("second", " summary") with { IsReplay = true });
        using var doc = JsonDocument.Parse("""
            { "compactionId":"first", "status":"completed", "summary":[{"type":"text","text":"Final summary"}] }
            """);
        bridge.EnqueueEvent(new AcpCompactionEvent(AcpProtocolParser.ParseCompactionUpdate("compaction_update", doc.RootElement)) { IsReplay = true });
        bridge.FinishHistoryReplay(generation);

        Assert.Equal(["Final summary", "Other summary"], state.Messages.Select(static m => m.Text));
    }

    private static AcpCompactionEvent Chunk(string id, string text)
    {
        using var doc = JsonDocument.Parse($$$"""
            { "compactionId":"{{{id}}}", "content":{"type":"text","text":"{{{text}}}"} }
            """);
        return new AcpCompactionEvent(AcpProtocolParser.ParseCompactionUpdate("compaction_summary_chunk", doc.RootElement));
    }
}
