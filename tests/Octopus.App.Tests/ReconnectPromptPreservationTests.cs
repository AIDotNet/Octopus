using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ReconnectPromptPreservationTests
{
    [Fact]
    public async Task ConversationAdapter_send_failure_on_disposed_connection_restores_draft_and_preserves_followup_text_517()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState();
        var endpoint = new FailingEndpoint("item-1", _ => Task.FromException(new ObjectDisposedException("RemoteConnection")));
        using var adapter = new AwConversationAdapter(state, endpoint);

        var attachment = new AwAttachmentChip("att-1", "report.md", "/tmp/report.md");
        var quote = new AwQuoteChip("q-1", "assistant", "Original reply", "m-1");
        var mention = new CollabMentionReference(CollabMentionKinds.Session, "sess-2", "@Codex", "codex");
        var payload = new AwComposerSendPayload(
            Text: AwComposerState.FormatQuotedPrompt([quote], "Please review @Codex"),
            Attachments: [attachment],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            Mentions: [mention],
            Quotes: [quote],
            RawText: "Please review @Codex");

        // User already began typing a follow-up while the previous send was in-flight and then failed.
        state.Composer.InputText = "also check tests";

        var sent = await adapter.SendPromptAsync(payload, cancellationToken: ct);

        Assert.False(sent);
        Assert.True(state.HasErrorBanner);
        Assert.Equal("Please review @Codex\n\nalso check tests", state.Composer.InputText);
        Assert.Single(state.Composer.Attachments);
        Assert.Equal("report.md", state.Composer.Attachments[0].Label);
        Assert.Single(state.Composer.Quotes);
        Assert.Equal("Original reply", state.Composer.Quotes[0].Text);
        Assert.Single(state.Composer.RestoredMentions);
        Assert.True(state.Composer.HasSessionMention);
    }

    [Fact]
    public async Task ConversationAdapter_send_while_disconnected_restores_text_attachments_quotes_skills_and_mentions_517()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState();
        var endpoint = new AwDisconnectedConversationEndpoint("item-2");
        using var adapter = new AwConversationAdapter(state, endpoint);

        var attachment = new AwAttachmentChip("att-2", "logs.txt", "/tmp/logs.txt");
        var quote = new AwQuoteChip("q-2", "user", "Error trace", "m-2");
        var payload = new AwComposerSendPayload(
            Text: AwComposerState.FormatQuotedPrompt([quote], "Analyze these logs"),
            Attachments: [attachment],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            Quotes: [quote],
            RawText: "Analyze these logs");

        var sent = await adapter.SendPromptAsync(payload, cancellationToken: ct);

        Assert.False(sent);
        Assert.True(state.HasErrorBanner);
        Assert.Equal("Analyze these logs", state.Composer.InputText);
        Assert.Single(state.Composer.Attachments);
        Assert.Single(state.Composer.Quotes);
    }

    [Fact]
    public async Task Local_acp_sending_while_reconnecting_queues_and_delivers_once_reconnected_517()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        var startCount = 0;
        var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentPrompts = new List<string>();

        var factory = new DelegateTransportFactory(_ =>
        {
            var idx = Interlocked.Increment(ref startCount);
            Func<CancellationToken, Task>? onStart = null;
            if (idx == 2)
            {
                onStart = async token =>
                {
                    reconnectEntered.TrySetResult();
                    await reconnectGate.Task.WaitAsync(token).ConfigureAwait(false);
                };
            }

            return new GatedFakeTransport
            {
                OnStart = onStart,
                OnPrompt = (text, _, onWritten, _) =>
                {
                    onWritten?.Invoke();
                    sentPrompts.Add(text);
                    return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                },
            };
        });

        await using var controller = new AwAcpSessionController(state, factory);
        await controller.StartAsync(cancellationToken: ct);

        // Start a reconnect (RefreshModelsAsync -> StartAsync) and hold it open.
        var reconnectTask = controller.RefreshModelsAsync(ct);
        await reconnectEntered.Task.WaitAsync(ct);
        Assert.True(controller.IsConnectInFlight);

        var payload = BuildPayload("Prompt sent while local ACP is reconnecting");
        var sendTask = controller.SendPromptAsync(payload, cancellationToken: ct);

        // Prompt must appear queued in UI while waiting for reconnect.
        await WaitUntilAsync(() => state.QueuedPrompts.HasQueuedPrompts, ct);
        Assert.Single(state.QueuedPrompts.QueuedPrompts);
        Assert.Empty(sentPrompts);

        // Finish reconnect -> prompt is dispatched automatically once.
        reconnectGate.TrySetResult();
        await reconnectTask.WaitAsync(ct);
        var result = await sendTask.WaitAsync(ct);

        Assert.Equal("end_turn", result.StopReason);
        Assert.Single(sentPrompts);
        Assert.Equal("Prompt sent while local ACP is reconnecting", sentPrompts[0]);
        Assert.False(state.QueuedPrompts.HasQueuedPrompts);
        Assert.Equal(string.Empty, state.Composer.InputText);
    }

    [Fact]
    public async Task Local_acp_sending_while_reconnecting_restores_draft_when_reconnect_fails_517()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        var startCount = 0;
        var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new DelegateTransportFactory(_ =>
        {
            var idx = Interlocked.Increment(ref startCount);
            Func<CancellationToken, Task>? onStart = null;
            if (idx == 2)
            {
                onStart = async token =>
                {
                    reconnectEntered.TrySetResult();
                    await reconnectGate.Task.WaitAsync(token).ConfigureAwait(false);
                };
            }

            return new GatedFakeTransport { OnStart = onStart };
        });

        await using var controller = new AwAcpSessionController(state, factory);
        await controller.StartAsync(cancellationToken: ct);

        var reconnectTask = controller.RefreshModelsAsync(ct);
        await reconnectEntered.Task.WaitAsync(ct);

        var attachment = new AwAttachmentChip("att-local", "patch.diff", "/tmp/patch.diff");
        var quote = new AwQuoteChip("q-local", "assistant", "Old message", "m-local");
        var payload = new AwComposerSendPayload(
            Text: AwComposerState.FormatQuotedPrompt([quote], "Keep my draft if reconnect fails"),
            Attachments: [attachment],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            Quotes: [quote],
            RawText: "Keep my draft if reconnect fails");

        var sendTask = controller.SendPromptAsync(payload, cancellationToken: ct);
        await WaitUntilAsync(() => state.QueuedPrompts.HasQueuedPrompts, ct);

        reconnectGate.TrySetException(new IOException("ACP subprocess crashed on restart"));

        await Assert.ThrowsAsync<IOException>(() => reconnectTask);
        await Assert.ThrowsAsync<IOException>(() => sendTask);

        Assert.False(state.QueuedPrompts.HasQueuedPrompts);
        Assert.Equal("Keep my draft if reconnect fails", state.Composer.InputText);
        Assert.Single(state.Composer.Attachments);
        Assert.Equal("patch.diff", state.Composer.Attachments[0].Label);
        Assert.Single(state.Composer.Quotes);
        Assert.Equal("Old message", state.Composer.Quotes[0].Text);
        Assert.True(state.HasErrorBanner);
    }

    [Fact]
    public async Task Local_acp_pre_write_failure_restores_draft_while_post_write_failure_does_not_517()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        var callIndex = 0;

        var transport = new GatedFakeTransport
        {
            OnPrompt = (_, _, onWritten, _) =>
            {
                var attempt = Interlocked.Increment(ref callIndex);
                if (attempt == 1)
                {
                    // Pre-write failure: pipe broke before prompt was written -> must restore draft.
                    return Task.FromException<AcpPromptResult>(new IOException("broken pipe before write"));
                }

                // Post-write failure: prompt WAS already accepted by agent -> must NOT restore draft (no double-send).
                onWritten?.Invoke();
                return Task.FromException<AcpPromptResult>(new AcpConnectionClosedException("disconnected mid-stream"));
            },
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        var preWritePayload = BuildPayload("Pre-write disconnected prompt");
        await Assert.ThrowsAsync<IOException>(() => controller.SendPromptAsync(preWritePayload, cancellationToken: ct));
        Assert.Equal("Pre-write disconnected prompt", state.Composer.InputText);

        state.Composer.InputText = string.Empty;
        var postWritePayload = BuildPayload("Already accepted prompt");
        await Assert.ThrowsAsync<AcpConnectionClosedException>(() => controller.SendPromptAsync(postWritePayload, cancellationToken: ct));
        Assert.Equal(string.Empty, state.Composer.InputText);
    }

    [Fact]
    public async Task Local_acp_removing_queued_prompt_during_reconnect_cancels_delivery_517()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        var startCount = 0;
        var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentPrompts = new List<string>();

        var factory = new DelegateTransportFactory(_ =>
        {
            var idx = Interlocked.Increment(ref startCount);
            Func<CancellationToken, Task>? onStart = null;
            if (idx == 2)
            {
                onStart = async token =>
                {
                    reconnectEntered.TrySetResult();
                    await reconnectGate.Task.WaitAsync(token).ConfigureAwait(false);
                };
            }

            return new GatedFakeTransport
            {
                OnStart = onStart,
                OnPrompt = (text, _, onWritten, _) =>
                {
                    onWritten?.Invoke();
                    sentPrompts.Add(text);
                    return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                },
            };
        });

        await using var controller = new AwAcpSessionController(state, factory);
        await controller.StartAsync(cancellationToken: ct);

        var reconnectTask = controller.RefreshModelsAsync(ct);
        await reconnectEntered.Task.WaitAsync(ct);

        var sendTask = controller.SendPromptAsync(BuildPayload("Do not send after removal"), cancellationToken: ct);
        await WaitUntilAsync(() => state.QueuedPrompts.HasQueuedPrompts, ct);
        var queuedId = state.QueuedPrompts.QueuedPrompts[0].Id;
        Assert.True(controller.RemoveQueuedPrompt(queuedId));

        reconnectGate.TrySetResult();
        await reconnectTask.WaitAsync(ct);
        var result = await sendTask.WaitAsync(ct);

        Assert.Equal("cancelled", result.StopReason);
        Assert.Empty(sentPrompts);
    }

    private static AwComposerSendPayload BuildPayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: string.Empty,
        CustomAgentId: null,
        ModelId: string.Empty,
        PermissionId: string.Empty,
        EffortIndex: 0,
        FastMode: false,
        ThinkingEnabled: false,
        RawText: text);

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for condition.");
            }

            await Task.Delay(15, ct).ConfigureAwait(false);
        }
    }

    private sealed class FailingEndpoint(string itemId, Func<CancellationToken, Task> onSend) : IAwConversationEndpoint
    {
        public string ItemId => itemId;

        public Task SendPromptAsync(AwComposerSendPayload payload, bool immediate, CancellationToken cancellationToken) =>
            onSend(cancellationToken);

        public Task CancelTurnAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ReconnectAsync(bool clearResumeSession, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ResetAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetOptionAsync(AcpSetOptionMessage option, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ManageQueueAsync(AcpQueueActionMessage action, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopSubagentAsync(string subagentId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RetryTurnAsync(string entryId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DelegateTransportFactory(Func<string, IAwAgentTransport> create) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => create(agentId);
    }

    private sealed class GatedFakeTransport : IAwAgentTransport
    {
        public bool IsConnected { get; private set; }

        public bool IsAwaitingIdle => false;

        public string? SessionId { get; private set; }

        public string SourceLabel => "fake";

        public int ProtocolVersion => 1;

        public AcpInitializeResult? Initialized => null;

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public IReadOnlyDictionary<string, string>? LaunchEnvironment => null;

        public Func<CancellationToken, Task>? OnStart { get; init; }

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, Action?, CancellationToken, Task<AcpPromptResult>>? OnPrompt { get; init; }

        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public async Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            if (OnStart is not null)
            {
                await OnStart(cancellationToken).ConfigureAwait(false);
            }

            SessionId = request.ResumeSessionId ?? "fake-sess-" + Guid.NewGuid().ToString("N")[..6];
            IsConnected = true;
            return new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
            };
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            if (OnPrompt is not null)
            {
                return OnPrompt(text, attachments, onPromptWritten, cancellationToken);
            }

            onPromptWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
