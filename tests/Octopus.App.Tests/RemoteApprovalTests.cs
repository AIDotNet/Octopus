using Octopus.App.AgentGui;
using Octopus.App.Remote;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteApprovalTests
{
    [Theory]
    [InlineData("once")]
    [InlineData("deny")]
    public void Remote_permission_forwards_the_host_option(string option)
    {
        var replies = new List<AcpRespondMessage>();
        var entry = new AcpEntryMessage
        {
            Id = "request",
            Kind = AcpEntryKinds.Permission,
            Permission = new AcpPermissionMessage
            {
                Title = "Run command",
                Detail = "git status",
                Options =
                [
                    new() { Id = "once", Detail = "allow_once", Label = "Once" },
                    new() { Id = "deny", Detail = "reject_once", Label = "Deny" },
                ],
            },
        };
        var item = AwRemoteProjectsBridge.CreateTimelineMessage(entry, new(), "task", replies.Add, _ => Assert.Fail());
        var card = Assert.IsType<AwApprovalCardState>(item.Approval);
        Assert.Equal("git status", card.Description);
        Assert.Contains(card.ActionOptions, o => o.Id == option);
        card.OnSelectActionOption?.Invoke(card, option);
        var reply = Assert.Single(replies);
        Assert.Equal(("task", "request", option), (reply.ItemId, reply.EntryId, reply.OptionId));

        entry.Permission.IsResolved = true;
        var resolved = AwRemoteProjectsBridge.CreateTimelineMessage(entry, new(), "task", replies.Add, _ => Assert.Fail());
        Assert.True(resolved.Approval?.IsResolved);
    }

    [Fact]
    public void Remote_question_forwards_answers_by_field_id()
    {
        var replies = new List<AcpRespondMessage>();
        var entry = new AcpEntryMessage
        {
            Id = "question",
            Kind = AcpEntryKinds.Question,
            Question = new AcpQuestionMessage
            {
                Fields = [new() { Id = "target", Prompt = "Branch?", AllowFreeText = true }],
            },
        };
        var item = AwRemoteProjectsBridge.CreateTimelineMessage(entry, new(), "task", replies.Add, _ => Assert.Fail());
        var card = Assert.IsType<AwApprovalCardState>(item.Approval);
        Assert.Equal("Branch?", card.QuestionPrompt);
        card.OnSubmitAnswer?.Invoke(card, "main");
        var reply = Assert.Single(replies);
        Assert.NotNull(reply.Answers);
        Assert.Equal("main", Assert.Single(reply.Answers["target"]));
    }
}
