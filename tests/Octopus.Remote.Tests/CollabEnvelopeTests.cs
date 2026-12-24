using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class CollabEnvelopeTests
{
    [Fact]
    public void A_task_delegated_from_another_computer_reads_as_who_where_and_what()
    {
        var text = "[Octopus Collab Task #task_3_ab12 · Thread #t_4_cd34 · Delegated by @Claude Code · Lead · From device MacBook Pro]\n"
            + "Run the integration suite and report failures.\n\n"
            + "When finished (or if you need clarification from the delegating agent), conclude with a concise summary or your question.";

        var envelope = CollabEnvelope.TryParse(text);

        Assert.NotNull(envelope);
        Assert.Equal("Collab Task · Delegated by @Claude Code · Lead", envelope.Header);
        Assert.Equal("MacBook Pro", envelope.FromDevice);
        Assert.Equal("Run the integration suite and report failures.", envelope.Body);
    }

    [Fact]
    public void A_reply_drops_ids_rounds_and_instructions_and_an_ordinary_prompt_is_not_an_envelope()
    {
        var reply = CollabEnvelope.TryParse(
            "[Octopus Collab · From @Codex · Login @ Build Server · Thread #t_2_a0e3 · Round 2/6]\nSQLite or Postgres?\n\n"
            + "(This message comes from another computer: conclude this turn with your answer and Octopus relays it back automatically; reply_thread cannot reach this thread.)");
        Assert.NotNull(reply);
        Assert.Equal("Collab · From @Codex · Login @ Build Server", reply.Header);
        Assert.Null(reply.FromDevice);
        Assert.Equal("SQLite or Postgres?", reply.Body);

        Assert.Null(CollabEnvelope.TryParse("计算一下 1+1"));
        Assert.Null(CollabEnvelope.TryParse("[Octopus Collab without a closing bracket\nbody"));
    }

    [Fact]
    public void Every_envelope_the_bus_builds_parses_back_to_its_body_without_the_footer()
    {
        var built = new (string Text, string Body, string HeaderStart)[]
        {
            (CollabEnvelope.Delegation("task_1_ab", "t_2_cd", "Claude Code · Lead", "Write tests", ["a.cs"]), "Write tests\n\nRelevant files:\n- a.cs", "Collab Task · Delegated by @Claude Code · Lead"),
            (CollabEnvelope.Delegation("task_1_ab", "t_2_cd", "Lead", "Run CI", [], fromDevice: "MacBook"), "Run CI", "Collab Task · Delegated by @Lead"),
            (CollabEnvelope.Delegation("task_1_ab", "t_2_cd", "Lead", "Audit", [], readOnly: true), "Audit", "Collab Task · Delegated by @Lead · Read-Only Mode"),
            (CollabEnvelope.Message("t_2_cd", "Codex", 1, 6, "camelCase?", expectReply: true), "camelCase?", "Collab · From @Codex"),
            (CollabEnvelope.Message("t_2_cd", "Codex", 1, 6, "camelCase?", expectReply: true, toRemote: true), "camelCase?", "Collab · From @Codex"),
            (CollabEnvelope.Reply("t_2_cd", "API", "Codex", 2, 6, "agreed", "Yes."), "Yes.", "Collab Reply · From @Codex"),
            (CollabEnvelope.Reply("t_2_cd", "API", "Codex", 2, 6, "agreed", "Which DB?", autoReportedFromSessionId: "s1"), "Which DB?", "Collab Reply · From @Codex"),
            (CollabEnvelope.Signal(["Task #1 done", "Task #2 done"]), "- Task #1 done\n- Task #2 done", "Collab Signal · 2 updates"),
            (CollabEnvelope.Interjection("t_2_cd", "Ship it."), "Ship it.", "Collab · User Interjection"),
        };
        foreach (var (text, body, headerStart) in built)
        {
            var parsed = CollabEnvelope.TryParse(text);
            Assert.NotNull(parsed);
            Assert.Equal(body.Replace("\n", Environment.NewLine, StringComparison.Ordinal).ReplaceLineEndings("\n"), parsed.Body.ReplaceLineEndings("\n"));
            Assert.StartsWith(headerStart, parsed.Header, StringComparison.Ordinal);
        }
        Assert.Equal("MacBook", CollabEnvelope.TryParse(built[1].Text)!.FromDevice);
        Assert.True(CollabEnvelope.TryParse(built[5].Text)!.IsInternalSignal);
        Assert.True(CollabEnvelope.TryParse(built[7].Text)!.IsInternalSignal);
        Assert.False(CollabEnvelope.TryParse(built[0].Text)!.IsInternalSignal);
    }

    [Fact]
    public void TryExtractCorrelation_and_AcpCancelMessage_round_trip_structured_ids()
    {
        var delegation = CollabEnvelope.Delegation("task_1_ab", "t_2_cd", "Lead", "Run tests", []);
        var corr = CollabEnvelope.TryExtractCorrelation(delegation);
        Assert.NotNull(corr);
        Assert.Equal("t_2_cd", corr.Value.ThreadId);
        Assert.Equal("task_1_ab", corr.Value.TaskId);
        Assert.Null(CollabEnvelope.TryExtractCorrelation("ordinary prompt"));

        var cancel = new AcpCancelMessage
        {
            ItemId = "item-1",
            CollabThreadId = "t_2_cd",
            CollabTaskId = "task_1_ab",
            CollabDeliveryId = "dlv_9_ef",
        };
        var json = System.Text.Json.JsonSerializer.Serialize(cancel, RemoteJsonContext.Default.AcpCancelMessage);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, RemoteJsonContext.Default.AcpCancelMessage);
        Assert.NotNull(back);
        Assert.Equal("item-1", back.ItemId);
        Assert.Equal("t_2_cd", back.CollabThreadId);
        Assert.Equal("task_1_ab", back.CollabTaskId);
        Assert.Equal("dlv_9_ef", back.CollabDeliveryId);
    }

    [Fact]
    public void TryExtractCorrelation_preserves_sender_label_across_envelope_kinds()
    {
        var delegation = CollabEnvelope.Delegation("task_1_ab", "t_2_cd", "Claude Code · Origin lead", "Run tests", [],
            fromDevice: "Origin Mac", deliveryId: "dlv_3_ef");
        var delCorr = CollabEnvelope.TryExtractCorrelation(delegation);
        Assert.NotNull(delCorr);
        Assert.Equal("t_2_cd", delCorr.Value.ThreadId);
        Assert.Equal("task_1_ab", delCorr.Value.TaskId);
        Assert.Equal("Claude Code · Origin lead", delCorr.Value.FromLabel);
        Assert.True(delCorr.Value.ExpectsReply);

        var message = CollabEnvelope.Message("t_2_cd", "Claude Code · Reviewer B", 2, 6, "Continue.", expectReply: true, toRemote: true, deliveryId: "dlv_4_gh");
        var msgCorr = CollabEnvelope.TryExtractCorrelation(message);
        Assert.NotNull(msgCorr);
        Assert.Equal("t_2_cd", msgCorr.Value.ThreadId);
        Assert.Equal("Claude Code · Reviewer B", msgCorr.Value.FromLabel);
        Assert.True(msgCorr.Value.ExpectsReply);

        var reply = CollabEnvelope.Reply("t_2_cd", "Schema Review", "Codex · Worker", 3, 6, "continue", "Next step.");
        var replyCorr = CollabEnvelope.TryExtractCorrelation(reply);
        Assert.NotNull(replyCorr);
        Assert.Equal("t_2_cd", replyCorr.Value.ThreadId);
        Assert.Equal("Codex · Worker", replyCorr.Value.FromLabel);
        Assert.True(replyCorr.Value.ExpectsReply);
    }

    [Fact]
    public void A_peer_message_and_task_carry_the_sender_title_and_id()
    {
        var message = CollabEnvelope.TryParse(CollabEnvelope.PeerMessage("agent-c039306a", "部署 [生产] | \"灰度\"\n第二行", "thr_1", "我们撞车了\n\n1. 先对齐"));
        Assert.NotNull(message);
        Assert.Equal(CollabEnvelopeKind.Message, message.Kind);
        Assert.Equal("部署 [生产] | '灰度' 第二行", message.FromLabel);
        Assert.Equal("agent-c039306a", message.FromSessionId);
        Assert.Equal("我们撞车了\n\n1. 先对齐", message.Body);
        Assert.False(message.IsInternalSignal);

        var task = CollabEnvelope.TryParse(CollabEnvelope.PeerTask("task_1", "agent-1", "Lead", "thr_2", "Audit the parser"));
        Assert.NotNull(task);
        Assert.Equal(CollabEnvelopeKind.Task, task.Kind);
        Assert.Equal("Lead", task.FromLabel);
        Assert.Equal("agent-1", task.FromSessionId);
        Assert.Equal("Audit the parser", task.Body);
    }

    [Fact]
    public void A_peer_message_saved_before_titles_existed_falls_back_to_the_session_id()
    {
        var old = CollabEnvelope.TryParse("[Message from peer session agent-c039306a | thread=thr_758a4c44da76]\nhello");
        Assert.NotNull(old);
        Assert.Equal("agent-c039306a", old.FromLabel);
        Assert.Equal("agent-c039306a", old.FromSessionId);
        Assert.Equal("hello", old.Body);

        var bot = CollabEnvelope.TryParse("[Cross-Bot Message from \"Release Bot\" (id=b1, chat_id=c1)]\nship it");
        Assert.NotNull(bot);
        Assert.Equal("Release Bot", bot.FromLabel);
        Assert.Null(bot.FromSessionId);

        Assert.Null(CollabEnvelope.TryParse("[Message from peer session, says the user]\nhello"));
        Assert.Null(CollabEnvelope.TryParse("[Delegated task list]\n- a"));
    }

    [Fact]
    public void Bus_envelopes_expose_their_kind_and_sender()
    {
        Assert.Equal(CollabEnvelopeKind.Task, CollabEnvelope.TryParse(CollabEnvelope.Delegation("task_1", "t_2", "Lead", "Run CI", []))!.Kind);
        Assert.Equal(CollabEnvelopeKind.Notice, CollabEnvelope.TryParse(CollabEnvelope.Signal(["done"]))!.Kind);
        var reply = CollabEnvelope.TryParse(CollabEnvelope.Reply("t_2", "API", "Codex", 2, 6, "agreed", "Yes."));
        Assert.Equal(CollabEnvelopeKind.Reply, reply!.Kind);
        Assert.Equal("Codex", reply.FromLabel);
        var message = CollabEnvelope.TryParse(CollabEnvelope.Message("t_2", "Codex", 1, 6, "camelCase?", expectReply: true));
        Assert.Equal(CollabEnvelopeKind.Message, message!.Kind);
        Assert.Equal("Codex", message.FromLabel);
    }

    [Theory]
    [InlineData("a\nb", "a\nb")]
    [InlineData("a\nb\nc", "a\nb…")]
    [InlineData("0123456789", "0123456789")]
    [InlineData("0123456789x", "0123456789…")]
    [InlineData("012345678😀", "012345678…")]
    public void Preview_cuts_at_the_line_or_character_limit_and_leaves_short_text_alone(string body, string expected) =>
        Assert.Equal(expected, CollabEnvelope.TryParse(CollabEnvelope.PeerMessage("s1", "Lead", "t1", body))!.Preview(maxLines: 2, maxChars: 10));
}
