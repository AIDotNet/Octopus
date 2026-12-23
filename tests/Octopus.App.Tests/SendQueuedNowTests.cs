using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;
using FakeTransport = Octopus.App.Tests.LiveAcpSessionTests.InMemoryFakeAgentTransport;

namespace Octopus.App.Tests;

public sealed class SendQueuedNowTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SendQueuedNow_when_cancelled_turn_unwinds_late_keeps_new_turn_busy_without_error()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new FakeTransport();
        var state = CreateState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        var prompts = new PromptScript(transport, "first");
        var firstTurn = controller.SendPromptAsync("first", cancellationToken: ct);
        await prompts.FirstStarted.Task.WaitAsync(WaitTimeout, ct);

        var queued = controller.EnqueuePrompt(CreatePayload("steer"));
        var sendNow = controller.SendQueuedNowAsync(queued.Id, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTurn);
        await prompts.Started("steer").WaitAsync(WaitTimeout, ct);

        Assert.True(state.IsBusy);
        Assert.True(state.Composer.IsTurnActive);
        Assert.Null(state.ErrorBanner);
        Assert.DoesNotContain(state.Messages, static m => m.Kind == AwTimelineItemKind.Error);

        // The interrupted marker belongs to the old turn, so it sits above the new user message.
        var interrupted = IndexOf(state, static m => m.Kind == AwTimelineItemKind.Interrupted);
        var steer = IndexOf(state, static m => m.Kind == AwTimelineItemKind.User && m.Text == "steer");
        Assert.InRange(interrupted, 0, steer - 1);

        transport.Emit(new AcpTextDeltaEvent("message", "Steered reply.", "m-2"));
        prompts.Release.TrySetResult();
        await sendNow;

        Assert.Equal("Steered reply.", state.Messages[^1].MarkdownText);
        Assert.False(state.IsBusy);
    }

    [Fact]
    public async Task SendQueuedNow_runs_chosen_prompt_before_the_rest_of_the_queue()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new FakeTransport();
        var state = CreateState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        var prompts = new PromptScript(transport, "first");
        var firstTurn = controller.SendPromptAsync("first", cancellationToken: ct);
        await prompts.FirstStarted.Task.WaitAsync(WaitTimeout, ct);

        controller.EnqueuePrompt(CreatePayload("later"));
        var chosen = controller.EnqueuePrompt(CreatePayload("steer"));
        var sendNow = controller.SendQueuedNowAsync(chosen.Id, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTurn);
        await prompts.Started("steer").WaitAsync(WaitTimeout, ct);

        Assert.Equal(["first", "steer"], prompts.Sent);

        prompts.Release.TrySetResult();
        await sendNow;
        await prompts.Started("later").WaitAsync(WaitTimeout, ct);
        Assert.Equal(["first", "steer", "later"], prompts.Sent);
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("cancel")]
    [InlineData("end")]
    public void Settling_a_superseded_turn_leaves_the_active_turn_running(string outcome)
    {
        using var session = AwTestApp.Fresh();
        var state = CreateState(session.Paths.Root);
        using var bridge = new AwAgentTurnBridge(state);

        var oldEpoch = bridge.BeginUserTurn("old");
        var newEpoch = bridge.BeginUserTurn("new");
        var messageCount = state.Messages.Count;

        switch (outcome)
        {
            case "fail":
                bridge.FailUserTurn(oldEpoch, "late failure");
                break;
            case "cancel":
                bridge.CancelUserTurn(oldEpoch);
                break;
            default:
                bridge.EndUserTurn(oldEpoch, new AcpPromptResult { StopReason = "cancelled" });
                break;
        }

        Assert.True(state.IsBusy);
        Assert.True(state.Composer.IsTurnActive);
        Assert.True(bridge.IsTurnActive);
        Assert.Null(state.ErrorBanner);
        Assert.Equal(messageCount, state.Messages.Count);
        Assert.True(state.Messages[^1].IsStreaming);

        bridge.CancelUserTurn(newEpoch);
        Assert.False(state.IsBusy);
    }

    private static AwAgentGuiTabState CreateState(string root) => new()
    {
        AgentId = "claude",
        AgentName = "Claude",
        WorkingDirectory = root,
    };

    private static AwComposerSendPayload CreatePayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "claude-sonnet-4-5",
        PermissionId: "default",
        EffortIndex: 0,
        FastMode: false,
        ThinkingEnabled: false);

    private static int IndexOf(AwAgentGuiTabState state, Func<AwTimelineMessageItem, bool> match)
    {
        for (var i = 0; i < state.Messages.Count; i++)
        {
            if (match(state.Messages[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>First prompt runs until cancelled and then unwinds slowly; later prompts run until released.</summary>
    private sealed class PromptScript
    {
        private readonly Lock _gate = new();
        private readonly List<string> _sent = [];
        private readonly Dictionary<string, TaskCompletionSource> _started = [];

        public PromptScript(FakeTransport transport, string firstPrompt)
        {
            transport.OnPrompt = async (text, _, onWritten, token) =>
            {
                onWritten?.Invoke();
                lock (_gate)
                {
                    _sent.Add(text);
                }

                if (text == firstPrompt)
                {
                    FirstStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    catch (OperationCanceledException)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken.None);
                        throw;
                    }
                }

                StartedSource(text).TrySetResult();
                await Release.Task.WaitAsync(token);
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        }

        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (_gate)
                {
                    return [.. _sent];
                }
            }
        }

        public Task Started(string text) => StartedSource(text).Task;

        private TaskCompletionSource StartedSource(string text)
        {
            lock (_gate)
            {
                if (!_started.TryGetValue(text, out var source))
                {
                    source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _started[text] = source;
                }

                return source;
            }
        }
    }
}
