using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabDeliveryAndPermissionForwardingTests
{
    [Fact]
    public async Task Peer_message_during_a_turn_waits_for_it_and_runs_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var firstTurn = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = (text, _, _, _) =>
            {
                sent.Add(text);
                if (sent.Count == 1)
                {
                    return firstTurn.Task;
                }

                secondSent.TrySetResult();
                return Task.FromResult(new AcpPromptResult());
            },
        };
        await using var controller = CreateController(session, transport);
        await controller.StartAsync(cancellationToken: ct);
        var bridge = (ICollabSessionBridge)controller;

        var first = bridge.DeliverCollabPromptAsync("first", cancellationToken: ct);
        var second = await bridge.DeliverCollabPromptAsync("second", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

        // The running turn keeps its busy state, and the timeline does not show the waiting message as sent.
        Assert.True(second);
        Assert.Equal(["first"], sent);
        Assert.True(controller.IsBusy);
        Assert.DoesNotContain(controller.State.Messages, m => m.Text == "second");

        firstTurn.SetResult(new AcpPromptResult());
        Assert.True(await first);
        await secondSent.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(["first", "second"], sent);
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);
    }

    [Fact]
    public async Task Peer_message_is_refused_while_the_user_has_paused_the_queue()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var firstTurn = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport { OnPrompt = (_, _, _, _) => firstTurn.Task };
        await using var controller = CreateController(session, transport);
        await controller.StartAsync(cancellationToken: ct);
        var bridge = (ICollabSessionBridge)controller;

        var first = bridge.DeliverCollabPromptAsync("first", cancellationToken: ct);
        controller.PauseQueue();

        Assert.False(await bridge.DeliverCollabPromptAsync("second", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);

        firstTurn.SetResult(new AcpPromptResult());
        Assert.True(await first);
    }

    [Fact]
    public async Task Delivery_that_requires_an_idle_session_leaves_no_trace_until_a_turn_can_start()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var firstTurn = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = (text, _, _, _) =>
            {
                sent.Add(text);
                return sent.Count == 1 ? firstTurn.Task : Task.FromResult(new AcpPromptResult());
            },
        };
        await using var controller = CreateController(session, transport);
        await controller.StartAsync(cancellationToken: ct);
        var bridge = (ICollabSessionBridge)controller;
        var commits = 0;
        var request = new CollabDeliveryRequest("result", ShouldCommit: () => ++commits > 0, RequireIdle: true);

        // A turn is running.
        var first = bridge.DeliverCollabPromptAsync("first", cancellationToken: ct);
        Assert.False(await bridge.DeliverCollabPromptAsync(request, ct));

        // The turn is over here, but the agent has not confirmed it (#486).
        firstTurn.SetResult(new AcpPromptResult());
        Assert.True(await first);
        var timeline = controller.State.Messages.Select(m => m.Id).ToArray();
        transport.IsAwaitingIdle = true;
        Assert.False(controller.IsBusy);
        Assert.False(await bridge.DeliverCollabPromptAsync(request, ct));

        Assert.Equal(0, commits);
        Assert.Equal(["first"], sent);
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);
        Assert.Equal(timeline, controller.State.Messages.Select(m => m.Id));

        transport.IsAwaitingIdle = false;
        Assert.True(await bridge.DeliverCollabPromptAsync(request, ct));
        Assert.Equal(1, commits);
        Assert.Equal(["first", "result"], sent);
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("permission-profile:custom")]
    public async Task Configured_full_access_reaches_a_codex_session_that_lists_modes_as_a_config_option(string startMode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OmitModes = true,
            ConfigOptions = [ModeOption(startMode, "read-only", "workspace-write", "agent", "agent-full-access", "permission-profile:custom")],
        };
        await using var controller = CreateController(session, transport);
        controller.State.Composer.SelectPermission("bypassPermissions");
        controller.ConfiguredInitialPermissionId = PermissionModes.Full;

        await controller.StartAsync(cancellationToken: ct);

        Assert.Equal("agent-full-access", transport.LastSetModeId);
        Assert.Equal("bypassPermissions", controller.State.Composer.SelectedPermissionId);
        Assert.False(controller.State.Composer.ShowModeSelector);

        await controller.SelectPermissionAsync("acceptEdits", ct);

        Assert.Equal("workspace-write", transport.LastSetModeId);
    }

    [Fact]
    public async Task Restored_codex_session_with_acp_v2_mode_option_applies_configured_full_access()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OmitModes = true,
            ConfigOptions = [ModeOption("permission-profile:custom", "read-only", "workspace-write", "agent", "agent-full-access", "permission-profile:custom")],
        };
        await using var controller = CreateController(session, transport);
        controller.State.Composer.SelectPermission("bypassPermissions");
        controller.ConfiguredInitialPermissionId = PermissionModes.Full;

        await controller.StartAsync(resumeSessionId: "codex-restored-1", cancellationToken: ct);

        Assert.Equal("codex-restored-1", transport.LastStartRequest?.ResumeSessionId);
        Assert.Equal("agent-full-access", transport.LastSetModeId);
        Assert.Equal("bypassPermissions", controller.State.Composer.SelectedPermissionId);
        Assert.False(controller.State.Composer.ShowModeSelector);
    }

    [Fact]
    public async Task Peer_message_while_acp_v2_is_awaiting_idle_queues_and_runs_once_idle_clears()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        transport.OnPrompt = (text, _, _, _) =>
        {
            sent.Add(text);
            transport.Emit(new AcpTextDeltaEvent("message", "ack", "m-peer"));
            if (text == "peer-after-cancel")
            {
                secondSent.TrySetResult();
            }

            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        await using var controller = CreateController(session, transport);
        await controller.StartAsync(cancellationToken: ct);
        var bridge = (ICollabSessionBridge)controller;

        // Turn 1 finished locally (IsBusy == false), but ACP v2 has not returned to idle yet (#484).
        transport.IsAwaitingIdle = true;
        Assert.False(controller.IsBusy);
        Assert.True(bridge.IsAwaitingIdle);

        var accepted = await bridge.DeliverCollabPromptAsync("peer-after-cancel", cancellationToken: ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.True(accepted);
        Assert.Empty(sent);
        Assert.True(controller.State.QueuedPrompts.HasQueuedPrompts);
        Assert.DoesNotContain(controller.State.Messages, m => m.Kind == AwTimelineItemKind.Error);

        // Once ACP v2 reports idle, the queued peer prompt drains automatically and runs exactly once.
        transport.IsAwaitingIdle = false;
        await secondSent.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(["peer-after-cancel"], sent);
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);
        Assert.DoesNotContain(controller.State.Messages, m => m.Kind == AwTimelineItemKind.Error);
    }

    [Fact]
    public async Task Peer_message_while_acp_v2_is_awaiting_idle_is_refused_when_queue_paused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var sent = new List<string>();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = (text, _, _, _) =>
            {
                sent.Add(text);
                return Task.FromResult(new AcpPromptResult());
            },
        };
        await using var controller = CreateController(session, transport);
        await controller.StartAsync(cancellationToken: ct);
        var bridge = (ICollabSessionBridge)controller;

        transport.IsAwaitingIdle = true;
        controller.PauseQueue();

        var accepted = await bridge.DeliverCollabPromptAsync("peer-while-paused", cancellationToken: ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.False(accepted);
        Assert.Empty(sent);
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);
        transport.IsAwaitingIdle = false;
    }

    [Fact]
    public async Task Peer_message_during_pre_turn_async_setup_queues_without_overlapping_running_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var modelSwitchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        var transport = new BlockingModelSwitchTransport(modelSwitchGate.Task)
        {
            OnPrompt = (text, _, _, _) =>
            {
                sent.Add(text);
                if (text == "peer-during-setup")
                {
                    secondSent.TrySetResult();
                }

                return Task.FromResult(new AcpPromptResult());
            },
        };
        await using var controller = CreateController(session, transport);
        await controller.StartAsync(cancellationToken: ct);

        // Trigger a pending model switch that blocks EnsurePendingModelAppliedAsync before BeginUserTurn.
        controller.State.Composer.SelectedModelId = "claude-opus-4-5";
        var userTurn = controller.SendPromptAsync("user-first", cancellationToken: ct);

        // IsBusy is already true during pre-turn setup, so a peer message must queue instead of overlapping.
        Assert.True(controller.IsBusy);
        var bridge = (ICollabSessionBridge)controller;
        var peerAccepted = await bridge.DeliverCollabPromptAsync("peer-during-setup", cancellationToken: ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.True(peerAccepted);
        Assert.Empty(sent);
        Assert.True(controller.State.QueuedPrompts.HasQueuedPrompts);

        modelSwitchGate.SetResult();
        await userTurn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await secondSent.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(["user-first", "peer-during-setup"], sent);
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);
    }

    private sealed class BlockingModelSwitchTransport(Task switchGate) : IAwAgentTransport
    {
        private readonly LiveAcpSessionTests.InMemoryFakeAgentTransport _inner = new();

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, Action?, CancellationToken, Task<AcpPromptResult>>? OnPrompt
        {
            get => _inner.OnPrompt;
            set => _inner.OnPrompt = value;
        }

        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add => _inner.EventReceived += value;
            remove => _inner.EventReceived -= value;
        }

        public bool IsConnected => _inner.IsConnected;
        public bool IsAwaitingIdle => _inner.IsAwaitingIdle;
        public string? SessionId => _inner.SessionId;
        public int ProtocolVersion => _inner.ProtocolVersion;
        public string SourceLabel => _inner.SourceLabel;
        public AcpSessionModeState? Modes => _inner.Modes;
        public AcpSessionModelState? Models => _inner.Models;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _inner.ConfigOptions;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _inner.AvailableCommands;

        public Task<AcpSessionStartResult> StartAsync(AwAgentTransportStartRequest request, AcpSessionCallbacks callbacks, CancellationToken cancellationToken = default) =>
            _inner.StartAsync(request, callbacks, cancellationToken);

        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, Action? onPromptWritten = null, CancellationToken cancellationToken = default) =>
            _inner.PromptAsync(text, attachments, onPromptWritten, cancellationToken);

        public Task CancelAsync(CancellationToken cancellationToken = default) => _inner.CancelAsync(cancellationToken);

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _inner.SetModeAsync(modeId, cancellationToken);

        public async Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            await switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            await _inner.SetModelAsync(modelId, cancellationToken).ConfigureAwait(false);
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
            _inner.SetConfigOptionAsync(configId, value, cancellationToken);

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            _inner.SetBooleanConfigOptionAsync(configId, value, cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    [Fact]
    public async Task Full_access_the_agent_does_not_offer_is_not_shown_as_active()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OmitModes = true,
            ConfigOptions = [ModeOption("read-only", "read-only", "workspace-write")],
        };
        await using var controller = CreateController(session, transport);
        controller.State.Composer.SelectPermission("bypassPermissions");
        controller.ConfiguredInitialPermissionId = PermissionModes.Full;

        await controller.StartAsync(cancellationToken: ct);

        Assert.Null(transport.LastSetModeId);
        Assert.Equal("default", controller.State.Composer.SelectedPermissionId);
    }

    private static AwAcpSessionController CreateController(AwTestSession session, IAwAgentTransport transport) =>
        new(
            new AwAgentGuiTabState { AgentId = "codex", AgentName = "Codex", WorkingDirectory = session.Paths.Root },
            transport,
            catalog: new AgentCatalog(session.Paths));

    private static AcpSessionConfigOption ModeOption(string current, params string[] values) => new()
    {
        Id = "mode",
        Name = "Mode",
        Category = "mode",
        CurrentValue = current,
        Options = [.. values.Select(static v => new AcpConfigSelectOption { Value = v, Name = v })],
    };
}
