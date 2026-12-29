using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Remote;

/// <summary>
/// Optional desktop-app bridge allowing <see cref="Headless.HeadlessHostWorkspace"/> to attach remote clients
/// directly to an already-open live desktop GUI conversation (sharing its timeline, live streaming deltas,
/// approvals, prompts, and stop controls) instead of refusing with <see cref="RemoteMethods.Conflict"/> or
/// shutting down the desktop's ACP subprocess.
/// </summary>
public interface IDesktopConversationHost
{
    /// <summary>True when any open live desktop conversation currently has an active turn running.</summary>
    bool HasActiveAgentTurns { get; }

    /// <summary>
    /// Attaches to an already-open live desktop conversation for <paramref name="itemId"/>, or returns
    /// <see langword="null"/> when the desktop does not currently hold a live conversation for that item.
    /// </summary>
    Task<IAcpAttachment?> TryAttachAsync(
        string itemId,
        Action<AcpUpdateMessage> updated,
        bool reconnect = false,
        CancellationToken cancellationToken = default);

    /// <summary>Reads an older timeline page from a live desktop conversation, or returns <see langword="null"/> if not held.</summary>
    Task<AcpHistoryMessage?> TryReadHistoryAsync(
        AcpHistoryRequestMessage request,
        CancellationToken cancellationToken = default);

    /// <summary>Delivers or queues a prompt on a live desktop conversation. Returns <see langword="false"/> if not held.</summary>
    Task<bool> TryPromptAsync(
        AcpPromptMessage prompt,
        string? promptWithMentionContext = null,
        CancellationToken cancellationToken = default);

    /// <summary>Cancels the active turn on a live desktop conversation. Returns <see langword="false"/> if not held.</summary>
    Task<bool> TryCancelTurnAsync(
        AcpCancelMessage request,
        CancellationToken cancellationToken = default);

    /// <summary>Answers an unresolved approval or question card on a live desktop conversation. Returns <see langword="false"/> if not held.</summary>
    Task<bool> TryRespondAsync(
        AcpRespondMessage answer,
        CancellationToken cancellationToken = default);

    /// <summary>Updates a composer option (model, mode, permission, effort, fast, thinking, custom) on a live desktop conversation.</summary>
    Task<bool> TrySetOptionAsync(
        AcpSetOptionMessage option,
        CancellationToken cancellationToken = default);

    /// <summary>Reorders, removes, clears, or immediately dispatches queued prompts on a live desktop conversation.</summary>
    Task<bool> TryManageQueueAsync(
        AcpQueueActionMessage action,
        CancellationToken cancellationToken = default);

    /// <summary>Retries a turn on a live desktop conversation. Returns <see langword="false"/> if not held.</summary>
    Task<bool> TryRetryTurnAsync(
        AcpRetryTurnMessage request,
        CancellationToken cancellationToken = default);

    /// <summary>Switches the active agent on a live desktop conversation. Returns <see langword="false"/> if not held.</summary>
    Task<bool> TrySwitchAgentAsync(
        AcpSwitchAgentMessage request,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Lists unresolved permission and plan approval cards across all open live desktop conversations.</summary>
    IReadOnlyList<PendingApprovalMessage> ListPendingApprovals();
}
