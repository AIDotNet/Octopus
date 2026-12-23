using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regenerating a reply rewinds to its prompt instead of appending the prompt once more.</summary>
public sealed class RetryTurnTests
{
    [Fact]
    public async Task Retry_replaces_the_reply_and_later_turns_and_resends_attachments()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var (transport, sent) = CreateTransport();
        var state = CreateState(session);
        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);
        var chip = new AwAttachmentChip("att-1", "shot.png", "/tmp/shot.png", IsImage: true);
        await controller.SendPromptAsync("first prompt", [chip], cancellationToken: ct);
        await controller.SendPromptAsync("second prompt", cancellationToken: ct);
        state.Composer.InputText = "unsent draft";

        await controller.RetryTurnAsync(FirstReply(state), cancellationToken: ct);

        Assert.Equal(["first prompt"], UserTexts(state));
        Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant);
        Assert.Equal("shot.png", Assert.Single(state.Messages[0].Attachments).Label);
        Assert.Equal(3, sent.Count);
        Assert.Equal("first prompt", sent[2].Text);
        Assert.Equal("/tmp/shot.png", Assert.Single(sent[2].Attachments!).Path);
        Assert.Equal(2, transport.StartCalledCount);
        Assert.Equal("unsent draft", state.Composer.InputText);
    }

    [Fact]
    public async Task Retry_of_a_later_reply_carries_only_the_earlier_turns_into_the_new_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var (transport, sent) = CreateTransport();
        var state = CreateState(session);
        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("first prompt", cancellationToken: ct);
        await controller.SendPromptAsync("second prompt", cancellationToken: ct);

        await controller.RetryTurnAsync(state.Messages[^1], cancellationToken: ct);

        Assert.Equal(["first prompt", "second prompt"], UserTexts(state));
        var resent = sent[^1].Text;
        Assert.StartsWith("<octopus-edited-context>", resent, StringComparison.Ordinal);
        Assert.Contains("first prompt", resent, StringComparison.Ordinal);
        Assert.EndsWith("second prompt", resent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retry_keeps_the_prompt_when_the_session_cannot_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var (transport, sent) = CreateTransport();
        var state = CreateState(session);
        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("first prompt", cancellationToken: ct);
        transport.StartFailure = new InvalidOperationException("agent is gone");

        await controller.RetryTurnAsync(FirstReply(state), cancellationToken: ct);

        Assert.Equal(["first prompt"], UserTexts(state));
        Assert.Contains(state.Messages, static m => m.Kind == AwTimelineItemKind.Error);
        Assert.Single(sent);
    }

    [Fact]
    public async Task Retry_leaves_the_restart_to_a_send_that_switches_agents()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var (transport, _) = CreateTransport();
        var state = CreateState(session);
        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("first prompt", cancellationToken: ct);
        var handedOver = new List<string>();

        await controller.RetryTurnAsync(
            FirstReply(state),
            (payload, _) =>
            {
                handedOver.Add(payload.Text);
                return Task.CompletedTask;
            },
            switchPending: true,
            cancellationToken: ct);

        Assert.Equal(["first prompt"], handedOver);
        Assert.Empty(state.Messages);
        Assert.False(controller.IsConnected);
        Assert.Equal(1, transport.StartCalledCount);
    }

    private static (LiveAcpSessionTests.InMemoryFakeAgentTransport Transport, List<(string Text, IReadOnlyList<AcpPromptAttachment>? Attachments)> Sent)
        CreateTransport()
    {
        var sent = new List<(string Text, IReadOnlyList<AcpPromptAttachment>? Attachments)>();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        transport.OnPrompt = (text, attachments, onWritten, _) =>
        {
            sent.Add((text, attachments));
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("assistant", $"reply {sent.Count}", $"m-{sent.Count}"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        return (transport, sent);
    }

    private static AwAgentGuiTabState CreateState(AwTestSession session) => new()
    {
        AgentId = "claude",
        AgentName = "Claude",
        WorkingDirectory = session.Paths.Root,
    };

    private static AwTimelineMessageItem FirstReply(AwAgentGuiTabState state) =>
        state.Messages.First(static m => m.Kind == AwTimelineItemKind.Assistant);

    private static string[] UserTexts(AwAgentGuiTabState state) =>
        [.. state.Messages.Where(static m => m.Kind == AwTimelineItemKind.User).Select(static m => m.VisibleUserText)];
}
