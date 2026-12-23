using Octopus.App.Localization;
using Octopus.Remote.Protocol;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Stands in while there is no connection to the conversation's device: whatever its owner cannot do some other way fails
/// with a message for the user instead of vanishing.
/// </summary>
public sealed class AwDisconnectedConversationEndpoint(string itemId) : IAwConversationEndpoint
{
    public string ItemId => itemId;

    public Func<string, CancellationToken, Task>? OnSendPrompt { get; init; }

    public Func<CancellationToken, Task>? OnCancelTurn { get; init; }

    public Func<CancellationToken, Task>? OnReconnect { get; init; }

    public Func<CancellationToken, Task>? OnReset { get; init; }

    public Task SendPromptAsync(AwComposerSendPayload payload, bool immediate, CancellationToken cancellationToken) =>
        // Only the text gets through here, so a prompt with files must not look as if it had been sent whole.
        OnSendPrompt is null || payload.Attachments.Count > 0 ? NotConnected() : OnSendPrompt(payload.Text.Trim(), cancellationToken);

    public Task CancelTurnAsync(CancellationToken cancellationToken) => OnCancelTurn?.Invoke(cancellationToken) ?? NotConnected();

    public Task ReconnectAsync(bool clearResumeSession, CancellationToken cancellationToken) =>
        OnReconnect?.Invoke(cancellationToken) ?? NotConnected();

    public Task ResetAsync(CancellationToken cancellationToken) => OnReset?.Invoke(cancellationToken) ?? NotConnected();

    public Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken) => NotConnected();

    public Task SetOptionAsync(AcpSetOptionMessage option, CancellationToken cancellationToken) => NotConnected();

    public Task ManageQueueAsync(AcpQueueActionMessage action, CancellationToken cancellationToken) => NotConnected();

    public Task StopSubagentAsync(string subagentId, CancellationToken cancellationToken) => NotConnected();

    public Task RetryTurnAsync(string entryId, CancellationToken cancellationToken) => NotConnected();

    private static Task NotConnected() =>
        Task.FromException(new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteNotConnected)));
}
