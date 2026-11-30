using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Bots.Remote;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteBotNativeCardsTests
{
    [AvaloniaFact]
    public async Task Native_permission_card_waits_for_host_confirmation_and_failure_remains_retryable()
    {
        var pending = new TaskCompletionSource<bool>();
        var sent = new List<AcpRespondMessage>();
        using var entry = new RemoteBotEntryViewModel(Permission(), response =>
        {
            sent.Add(response);
            return sent.Count == 1 ? pending.Task : Task.FromResult(true);
        }, _ => { }, _ => { })
        { IsConnected = true };
        var card = Assert.IsType<PermissionCardItem>(entry.DisplayItem);
        card.CancelCommand.Execute(null);
        Assert.False(card.IsResolved);
        Assert.Empty(sent);
        Assert.True(entry.HasError);
        card.Actions.Single().ChooseCommand.Execute(null);
        Assert.False(card.IsResolved);
        Assert.True(entry.IsResponding);
        pending.SetResult(false);
        await entry.PendingResponse;
        Assert.False(card.IsResolved);
        Assert.True(entry.HasError);
        card.Actions.Single().ChooseCommand.Execute(null);
        await entry.PendingResponse;
        Assert.True(card.IsResolved);
        Assert.Equal(2, sent.Count);
        Assert.All(sent, response => Assert.Equal("allow", response.OptionId));
        entry.Update(Permission());
        Assert.True(card.IsResolved);
    }

    [AvaloniaFact]
    public async Task Native_question_card_preserves_answers_and_never_sends_unsupported_cancel_or_decline()
    {
        AcpRespondMessage? sent = null;
        using var entry = new RemoteBotEntryViewModel(Question(), response =>
        {
            sent = response;
            return Task.FromResult(true);
        }, _ => { }, _ => { })
        { IsConnected = true };
        var card = Assert.IsType<QuestionCardItem>(entry.DisplayItem);
        card.Fields[0].Choices[1].ToggleCommand.Execute(null);
        card.Fields[1].FreeText = "my answer";
        entry.Update(Question());
        Assert.Same(card, entry.DisplayItem);
        Assert.True(card.Fields[0].Choices[1].IsSelected);
        Assert.Equal("my answer", card.Fields[1].FreeText);
        card.CancelCommand.Execute(null);
        Assert.False(card.IsResolved);
        Assert.Null(sent);
        card.DeclineCommand.Execute(null);
        Assert.False(card.IsResolved);
        Assert.Null(sent);
        card.SubmitCommand.Execute(null);
        await entry.PendingResponse;
        Assert.True(card.IsResolved);
        Assert.Equal(["b"], sent!.Answers!["choice"]);
        Assert.Empty(sent.Answers["text"]);
        Assert.Equal("my answer", sent.FreeText!["text"]);
    }

    [AvaloniaFact]
    public async Task Disconnect_or_disposal_does_not_confirm_or_send_a_stale_card()
    {
        var pending = new TaskCompletionSource<bool>();
        var calls = 0;
        using var entry = new RemoteBotEntryViewModel(Permission(), _ => { calls++; return pending.Task; }, _ => { }, _ => { }) { IsConnected = true };
        var card = Assert.IsType<PermissionCardItem>(entry.DisplayItem);
        card.Actions[0].ChooseCommand.Execute(null);
        entry.IsConnected = false;
        pending.SetResult(true);
        await entry.PendingResponse;
        Assert.False(card.IsResolved);
        card.Actions[0].ChooseCommand.Execute(null);
        Assert.Equal(1, calls);
        entry.Dispose();
        card.Actions[0].ChooseCommand.Execute(null);
        Assert.Equal(1, calls);
    }

    [AvaloniaFact]
    public void Remote_timeline_uses_the_original_permission_and_question_templates()
    {
        using var permission = new RemoteBotEntryViewModel(Permission(), _ => Task.FromResult(true), _ => { }, _ => { }) { IsConnected = true };
        using var question = new RemoteBotEntryViewModel(Question(), _ => Task.FromResult(true), _ => { }, _ => { }) { IsConnected = true };
        var view = new RemoteBotConversationView();
        view.FindControl<AgentTimelineView>("TimelineView")!.ItemsSource = new[] { permission, question };
        var window = new Window { Width = 800, Height = 650, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var borders = view.GetVisualDescendants().OfType<Border>().ToArray();
            Assert.Contains(borders, b => b.Classes.Contains("permCard") && ReferenceEquals(b.DataContext, permission.DisplayItem));
            Assert.Contains(borders, b => b.Classes.Contains("questionCard") && ReferenceEquals(b.DataContext, question.DisplayItem));
        }
        finally { window.Close(); }
    }

    private static AcpEntryMessage Permission() => new()
    {
        Id = "permission",
        Kind = AcpEntryKinds.Permission,
        Permission = new AcpPermissionMessage
        {
            Title = "Read file",
            Options = [new AcpOptionMessage { Id = "allow", Label = "Allow once", Detail = "allow_once" }],
        },
    };

    private static AcpEntryMessage Question() => new()
    {
        Id = "question",
        Kind = AcpEntryKinds.Question,
        Question = new AcpQuestionMessage
        {
            Title = "Choose",
            Fields =
            [
                new AcpQuestionFieldMessage { Id = "choice", Prompt = "Choice", Choices = [new() { Id = "a", Label = "A" }, new() { Id = "b", Label = "B" }] },
                new AcpQuestionFieldMessage { Id = "text", Prompt = "Details", AllowFreeText = true },
            ],
        },
    };
}
