using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class RemoteProjectItemLifecycleTests
{
    [Fact]
    public void Remote_session_sending_while_reconnecting_queues_prompt_and_delivers_once_reconnected_517()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct, extraCapabilities: [RemoteMethods.CapabilityUpload]);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);
        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: "antigravity", title: "Antigravity CLI", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        var remoteView = Assert.IsType<AwRemoteAgentGuiTabView>(opened!.Content);
        var state = remoteView.State;
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);

        var tempFile = Path.Combine(Path.GetTempPath(), $"octopus-517-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tempFile, "attachment content");
        try
        {
            var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.HostWorkspace.OnAttachConversationAsync = _ =>
            {
                reconnectEntered.TrySetResult();
                return reconnectGate.Task;
            };

            remoteView.OnReconnect!();
            WaitFor(reconnectEntered.Task, TimeSpan.FromSeconds(5), ct);
            WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connecting, TimeSpan.FromSeconds(5), ct);

            var attachment = new AwAttachmentChip("att-1", Path.GetFileName(tempFile), tempFile);
            var quote = new AwQuoteChip("q-1", "assistant", "Earlier output", "msg-1");
            var payload = new AwComposerSendPayload(
                Text: AwComposerState.FormatQuotedPrompt([quote], "Long prompt written during reconnect"),
                Attachments: [attachment],
                ModeId: string.Empty,
                CustomAgentId: null,
                ModelId: string.Empty,
                PermissionId: string.Empty,
                EffortIndex: 0,
                FastMode: false,
                ThinkingEnabled: false,
                Quotes: [quote],
                RawText: "Long prompt written during reconnect");

            // Simulate AwAgentComposerView clearing the draft immediately on Send.
            state.Session.Composer.InputText = string.Empty;
            remoteView.OnSend!(payload);

            // While reconnecting, the prompt must be visibly queued and not yet sent.
            WaitUntil(() => state.Session.QueuedPrompts.HasQueuedPrompts, TimeSpan.FromSeconds(5), ct);
            Assert.Single(state.Session.QueuedPrompts.QueuedPrompts);
            Assert.Contains("Long prompt written during reconnect", state.Session.QueuedPrompts.FirstQueuedPreview, StringComparison.Ordinal);
            Assert.Empty(harness.HostWorkspace.Prompts);

            // Finish reconnect -> pending prompt is flushed automatically once.
            harness.HostWorkspace.OnAttachConversationAsync = null;
            reconnectGate.TrySetResult();

            WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected && harness.HostWorkspace.Prompts.Count == 1,
                TimeSpan.FromSeconds(5), ct);
            WaitUntil(() => !state.Session.QueuedPrompts.HasQueuedPrompts, TimeSpan.FromSeconds(5), ct);

            var delivered = Assert.Single(harness.HostWorkspace.Prompts);
            Assert.Contains("Long prompt written during reconnect", delivered.Text, StringComparison.Ordinal);
            Assert.NotNull(delivered.Attachments);
            Assert.Single(delivered.Attachments);
            Assert.Equal(string.Empty, state.Session.Composer.InputText);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void Remote_session_sending_while_reconnecting_restores_draft_when_reconnect_fails_517()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);
        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: "antigravity", title: "Antigravity CLI", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        var remoteView = Assert.IsType<AwRemoteAgentGuiTabView>(opened!.Content);
        var state = remoteView.State;
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);

        var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HostWorkspace.OnAttachConversationAsync = _ =>
        {
            reconnectEntered.TrySetResult();
            return reconnectGate.Task;
        };

        remoteView.OnReconnect!();
        WaitFor(reconnectEntered.Task, TimeSpan.FromSeconds(5), ct);
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connecting, TimeSpan.FromSeconds(5), ct);

        var attachment = new AwAttachmentChip("att-2", "spec.md", "/tmp/spec.md");
        var quote = new AwQuoteChip("q-2", "assistant", "Previous answer", "msg-2");
        var payload = new AwComposerSendPayload(
            Text: AwComposerState.FormatQuotedPrompt([quote], "Do not lose this long message"),
            Attachments: [attachment],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            Quotes: [quote],
            RawText: "Do not lose this long message");

        remoteView.OnSend!(payload);
        WaitUntil(() => state.Session.QueuedPrompts.HasQueuedPrompts, TimeSpan.FromSeconds(5), ct);

        // Fail reconnect with a non-retryable RemoteException so offline transition happens immediately.
        reconnectGate.TrySetException(new RemoteException(RemoteMethods.NotFound, "Session unavailable during reconnect"));

        WaitUntil(
            () => state.LifecycleState == AwRemoteLifecycleState.Offline
                && state.Session.Composer.InputText == "Do not lose this long message",
            TimeSpan.FromSeconds(5),
            ct);

        Assert.False(state.Session.QueuedPrompts.HasQueuedPrompts);
        Assert.Equal("Do not lose this long message", state.Session.Composer.InputText);
        Assert.Single(state.Session.Composer.Attachments);
        Assert.Equal("spec.md", state.Session.Composer.Attachments[0].Label);
        Assert.Single(state.Session.Composer.Quotes);
        Assert.Equal("Previous answer", state.Session.Composer.Quotes[0].Text);
        Assert.True(state.HasErrorBanner);
        Assert.Empty(harness.HostWorkspace.Prompts);
    }

    [Fact]
    public void Remote_session_send_failure_restores_draft_without_double_sending_on_reconnect_517()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct, extraCapabilities: [RemoteMethods.CapabilityUpload]);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);
        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: "antigravity", title: "Antigravity CLI", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        var remoteView = Assert.IsType<AwRemoteAgentGuiTabView>(opened!.Content);
        var state = remoteView.State;
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);

        var tempFile = Path.Combine(Path.GetTempPath(), $"octopus-517-mid-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tempFile, "notes content");
        try
        {
            // Simulate RPC failure right as the user hits Send (after upload succeeds).
            harness.HostWorkspace.PromptFailure = new IOException("connection reset mid-send");
            var attachment = new AwAttachmentChip("att-3", Path.GetFileName(tempFile), tempFile);
            var quote = new AwQuoteChip("q-3", "user", "Quoted context", "msg-3");
            var payload = new AwComposerSendPayload(
                Text: AwComposerState.FormatQuotedPrompt([quote], "Important prompt that hit a disconnect"),
                Attachments: [attachment],
                ModeId: string.Empty,
                CustomAgentId: null,
                ModelId: string.Empty,
                PermissionId: string.Empty,
                EffortIndex: 0,
                FastMode: false,
                ThinkingEnabled: false,
                Quotes: [quote],
                RawText: "Important prompt that hit a disconnect");

            state.Session.Composer.InputText = string.Empty;
            remoteView.OnSend!(payload);

            WaitUntil(
                () => state.HasErrorBanner && state.Session.Composer.InputText == "Important prompt that hit a disconnect",
                TimeSpan.FromSeconds(5),
                ct);

            Assert.Contains("connection reset mid-send", state.ErrorBanner!, StringComparison.Ordinal);
            Assert.Single(state.Session.Composer.Attachments);
            Assert.Single(state.Session.Composer.Quotes);
            Assert.False(state.Session.QueuedPrompts.HasQueuedPrompts);

            // Reconnecting after a mid-send failure must NOT automatically re-send (prevents double-send).
            harness.HostWorkspace.PromptFailure = null;
            remoteView.OnReconnect!();
            WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);
            Assert.Empty(harness.HostWorkspace.Prompts);
            Assert.Equal("Important prompt that hit a disconnect", state.Session.Composer.InputText);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void Remote_session_removing_queued_prompt_during_reconnect_cancels_delivery_517()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);
        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: "antigravity", title: "Antigravity CLI", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        var remoteView = Assert.IsType<AwRemoteAgentGuiTabView>(opened!.Content);
        var state = remoteView.State;
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);

        var reconnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HostWorkspace.OnAttachConversationAsync = _ =>
        {
            reconnectEntered.TrySetResult();
            return reconnectGate.Task;
        };

        remoteView.OnReconnect!();
        WaitFor(reconnectEntered.Task, TimeSpan.FromSeconds(5), ct);

        var payload = new AwComposerSendPayload(
            Text: "Cancel before reconnect completes",
            Attachments: [],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            RawText: "Cancel before reconnect completes");

        remoteView.OnSend!(payload);
        WaitUntil(() => state.Session.QueuedPrompts.HasQueuedPrompts, TimeSpan.FromSeconds(5), ct);
        var pendingId = state.Session.QueuedPrompts.QueuedPrompts[0].Id;

        remoteView.OnRemoveQueuedItem!(pendingId);
        WaitUntil(() => !state.Session.QueuedPrompts.HasQueuedPrompts, TimeSpan.FromSeconds(5), ct);

        harness.HostWorkspace.OnAttachConversationAsync = null;
        reconnectGate.TrySetResult();
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);

        Assert.Empty(harness.HostWorkspace.Prompts);
    }

    [Fact]
    public void Remote_session_sending_while_offline_restores_draft_and_attachments_517()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);
        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: "antigravity", title: "Antigravity CLI", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        var remoteView = Assert.IsType<AwRemoteAgentGuiTabView>(opened!.Content);
        var state = remoteView.State;
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Connected, TimeSpan.FromSeconds(5), ct);

        // Disconnect and refuse re-dial so host is genuinely offline.
        harness.AllowDial = false;
        WaitFor(harness.ClientRuntime.DisconnectAsync(harness.HostId), TimeSpan.FromSeconds(5), ct);
        WaitUntil(() => state.LifecycleState == AwRemoteLifecycleState.Offline, TimeSpan.FromSeconds(5), ct);

        var attachment = new AwAttachmentChip("att-off", "diagram.png", "/tmp/diagram.png");
        var payload = new AwComposerSendPayload(
            Text: "Draft typed while offline",
            Attachments: [attachment],
            ModeId: string.Empty,
            CustomAgentId: null,
            ModelId: string.Empty,
            PermissionId: string.Empty,
            EffortIndex: 0,
            FastMode: false,
            ThinkingEnabled: false,
            RawText: "Draft typed while offline");

        remoteView.OnSend!(payload);

        WaitUntil(
            () => state.HasErrorBanner && state.Session.Composer.InputText == "Draft typed while offline",
            TimeSpan.FromSeconds(5),
            ct);

        Assert.Equal(AwRemoteLifecycleState.Offline, state.LifecycleState);
        Assert.Single(state.Session.Composer.Attachments);
        Assert.Equal("diagram.png", state.Session.Composer.Attachments[0].Label);
        Assert.Empty(harness.HostWorkspace.Prompts);
    }
}
