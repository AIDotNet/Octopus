using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupMentionParserTests
{
    private static readonly BotGroupNamedMember[] Members =
    [
        new("planner", "@Planner-GPT"),
        new("coder", "@Coder-DS"),
        new("qa", "QA"),
    ];

    [Theory]
    [InlineData("@Coder-DS")]
    [InlineData("@@Coder-DS")]
    [InlineData("＠coder-ds")]
    public void The_draft_and_the_sent_message_resolve_the_same_handle_and_keep_its_original_span(string handle)
    {
        var draft = handle + " please review";
        var preview = BotGroupMentionParser.ResolveDraftAudience(draft, new(), Members, out var spans);
        var sent = BotGroupMentionParser.ResolveAudience(draft, new(), Members);
        Assert.Equal(["coder"], preview.BotIds);
        Assert.Equal(preview.BotIds, sent.BotIds);
        var span = Assert.Single(spans);
        Assert.Equal(handle, draft[span.Start..span.End]);
        Assert.Equal("@Coder-DS please review", BotGroupMentionParser.PrependReplyMention("coder", "please review", Members));
    }

    [Fact]
    public void Conflicting_handles_are_ambiguous_even_in_an_explicit_command()
    {
        BotGroupNamedMember[] members = [.. Members, new("another", "Coder-DS")];
        var sent = BotGroupMentionParser.ResolveAudience("@Coder-DS start", new(), members);
        Assert.Equal(BotGroupAudienceError.AmbiguousMention, sent.Error);
        Assert.Empty(BotGroupMentionParser.ExtractReplyMentions("/handoff @Coder-DS start", members, "planner", true));
    }

    [Theory]
    [InlineData("@Coder-DS I0-B-002 已完成，请等待复核。")]
    [InlineData("@Coder-DS I0-B-002 请不要开始。")]
    [InlineData("@Coder-DS I0-B-002 已正式下发。")]
    [InlineData("@Coder-DS 2026-12-29 请开始。")]
    [InlineData("请告诉 @Coder-DS I0-B-002 请开始。")]
    [InlineData("例如：@Coder-DS I0-B-002 请开始。")]
    [InlineData("@Coder-DS.example I0-B-002 请开始。")]
    [InlineData("@Coder-DS-backup I0-B-002 请开始。")]
    [InlineData("> @Coder-DS I0-B-002 请开始。")]
    [InlineData("~~~\n@Coder-DS I0-B-002 请开始。\n~~~")]
    [InlineData("<quoted_room_history>\n@Coder-DS I0-B-002 请开始。\n</quoted_room_history>")]
    [InlineData("“@Coder-DS I0-B-002 请开始。”")]
    [InlineData("@Planner-GPT I0-B-002 请开始。")]
    [InlineData("@everyone I0-B-002 请开始。")]
    public void A_status_report_example_or_ordinary_mention_is_not_an_assignment(string reply)
    {
        Assert.Empty(BotGroupMentionParser.ExtractReplyMentions(reply, Members, "planner"));
    }

    [Fact]
    public void Direct_assignments_preserve_markdown_and_stop_at_the_next_recipient()
    {
        const string brief = "**I0-B-002 已正式下发，请立即开始编码。**\r\n\r\n任务：验证。\r\n1. 输出报告。";
        const string reply = "@Coder-DS " + brief + "\r\n@QA JOB-3 is assigned to you. Please start testing.";
        var assignments = BotGroupMentionParser.ExtractReplyMentions(reply, Members, "planner");
        Assert.Equal(["coder", "qa"], assignments.Select(m => m.BotId));
        Assert.Equal(brief, assignments[0].TaskText);
        Assert.Equal("JOB-3 is assigned to you. Please start testing.", assignments[1].TaskText);
        Assert.False(assignments[0].IsCommand);
    }

    [Fact]
    public void A_command_takes_priority_over_an_invitation_and_a_numbered_instruction()
    {
        const string reply = "Hello @Coder-DS.\n@Coder-DS I0-B-002 请开始。\n/handoff @@Coder-DS I0-B-002 implement";
        var task = Assert.Single(BotGroupMentionParser.ExtractReplyMentions(reply, Members, "planner", true));
        Assert.True(task.IsCommand);
        Assert.Equal("I0-B-002 implement", task.TaskText);
        Assert.Equal("@@Coder-DS I0-B-002 implement", reply[task.Start..]);
    }
}
