using Octopus.App.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Headless;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Attaches a desktop <see cref="AwAgentGuiTabState"/> / <see cref="AwAgentGuiTabView"/> directly to an existing
/// live <see cref="HeadlessAcpConversation"/> (for example a background collaboration child task started via
/// <see cref="HeadlessCollabHandler"/>) without spawning a second concurrent ACP subprocess for the same session.
/// </summary>
public sealed class AwHeadlessConversationAdapter : AwConversationAdapter
{
    private readonly HeadlessAcpConversation _conversation;
    private IAcpAttachment? _attachment;

    public AwHeadlessConversationAdapter(
        HeadlessAcpConversation conversation,
        AwAgentGuiTabState state,
        AwUiDispatcher? dispatcher = null,
        AwCollabBridge? collabBridge = null,
        Action? onActivityStateChanged = null)
        : base(state, new HeadlessEndpoint(conversation, collabBridge), dispatcher, onActivityStateChanged)
    {
        _conversation = conversation;
    }

    public HeadlessAcpConversation Conversation => _conversation;

    public bool IsAttached => _attachment is not null && !IsDisposed;

    public bool IsBusy => _conversation.IsBusy;

    public bool IsConnected => _conversation.IsConnected;

    /// <summary>
    /// Attaches to the live <see cref="HeadlessAcpConversation"/>, hydrates the initial <see cref="AcpSnapshotMessage"/>
    /// onto <see cref="AwConversationAdapter.State"/>, and subscribes to incremental <see cref="AcpUpdateMessage"/> frames.
    /// </summary>
    public void Attach()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_attachment is not null)
        {
            return;
        }

        var attachment = _conversation.Attach(ApplyUpdate);
        _attachment = attachment;
        ApplySnapshot(attachment.Snapshot);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            Interlocked.Exchange(ref _attachment, null)?.Dispose();
        }
    }

    private sealed class HeadlessEndpoint(HeadlessAcpConversation conversation, AwCollabBridge? collabBridge) : IAwConversationEndpoint
    {
        private readonly HeadlessAcpConversation _conversation = conversation ?? throw new ArgumentNullException(nameof(conversation));

        public string ItemId => _conversation.ItemId;

        public async Task SendPromptAsync(AwComposerSendPayload payload, bool immediate, CancellationToken cancellationToken)
        {
            await AwPastedImages.WhenSavedAsync(payload.Attachments, cancellationToken).ConfigureAwait(false);
            var displayText = payload.Text.Trim();
            string? agentText = null;
            if (collabBridge is not null && payload.Mentions is { Count: > 0 } mentions)
            {
                var enriched = collabBridge.AppendMentionContext(ItemId, displayText, mentions);
                if (!string.Equals(enriched, displayText, StringComparison.Ordinal))
                {
                    agentText = enriched;
                }
            }

            var attachments = payload.Attachments
                .Select(static a => a.FullPath)
                .OfType<string>()
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            await _conversation.EnqueuePromptAsync(
                new AcpPromptMessage
                {
                    ItemId = ItemId,
                    Text = displayText,
                    Attachments = attachments.Count > 0 ? attachments : null,
                    Immediate = immediate,
                },
                agentText: agentText).ConfigureAwait(false);
        }

        public Task CancelTurnAsync(CancellationToken cancellationToken) => _conversation.CancelTurnAsync();

        public Task ReconnectAsync(bool clearResumeSession, CancellationToken cancellationToken) =>
            _conversation.ReconnectAsync(clearResumeSession);

        public Task ResetAsync(CancellationToken cancellationToken) => _conversation.ResetConversationAsync();

        public Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken) => _conversation.RespondAsync(answer);

        public Task SetOptionAsync(AcpSetOptionMessage option, CancellationToken cancellationToken) => _conversation.SetOptionAsync(option);

        public Task ManageQueueAsync(AcpQueueActionMessage action, CancellationToken cancellationToken) => _conversation.ManageQueueAsync(action);

        public Task StopSubagentAsync(string subagentId, CancellationToken cancellationToken)
        {
            _conversation.StopSubagent(subagentId);
            return Task.CompletedTask;
        }

        public Task RetryTurnAsync(string entryId, CancellationToken cancellationToken) => _conversation.RetryTurnAsync(entryId);
    }
}
