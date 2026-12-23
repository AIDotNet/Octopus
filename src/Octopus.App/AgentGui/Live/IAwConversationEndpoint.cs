using Octopus.Remote.Protocol;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Where a conversation shown by <see cref="AwConversationAdapter"/> actually runs: in this process or on another
/// device. Everything the user can do in the composer goes through here, so both kinds offer the same operations.
/// </summary>
public interface IAwConversationEndpoint
{
    string ItemId { get; }

    Task SendPromptAsync(AwComposerSendPayload payload, bool immediate, CancellationToken cancellationToken);

    Task CancelTurnAsync(CancellationToken cancellationToken);

    Task ReconnectAsync(bool clearResumeSession, CancellationToken cancellationToken);

    /// <summary>Forgets the conversation so far and starts a fresh one.</summary>
    Task ResetAsync(CancellationToken cancellationToken);

    Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken);

    Task SetOptionAsync(AcpSetOptionMessage option, CancellationToken cancellationToken);

    Task ManageQueueAsync(AcpQueueActionMessage action, CancellationToken cancellationToken);

    Task StopSubagentAsync(string subagentId, CancellationToken cancellationToken);

    /// <summary>Regenerates the reply at <paramref name="entryId"/>, dropping it and everything after it.</summary>
    Task RetryTurnAsync(string entryId, CancellationToken cancellationToken);
}
