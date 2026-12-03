using System.Text.Json.Nodes;
using Octopus.App.AgentGui;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;

namespace Octopus.App.Bots.Channels;

/// <summary>Live runtime snapshot of one bound channel.</summary>
public sealed record ChannelRuntimeStatus(
    string BindingId,
    string BotId,
    string State,
    string? Detail,
    string? LastError,
    int TodayTurns,
    int ActiveConversations,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset UpdatedAt,
    bool LowActivityHint = false);

/// <summary>Discovered channel provider from an installed or built-in plugin.</summary>
public sealed record ChannelProviderDescriptor(
    string PluginId,
    string ChannelId,
    string ProviderId,
    string Title,
    string? Icon,
    string? Description,
    string PluginName,
    bool IsBuiltin,
    ChannelAuthContribution Auth,
    IReadOnlyList<ChannelSettingContribution> Settings,
    ChannelCapabilities Capabilities,
    PluginLocalized Localized);

/// <summary>Identifies the external IM origin of an agent turn.</summary>
public sealed record ChannelTurnOrigin(
    string OperationId,
    string BotId,
    string BindingId,
    string ProviderId,
    string PlatformName,
    string ConversationKey,
    string ConversationTitle,
    bool IsGroup,
    string SenderId,
    string SenderName,
    bool IsOwner,
    string? ReplyToMessageId,
    string ChatId,
    DateTimeOffset CreatedAt);

/// <summary>Result returned by a channel plugin's <c>channel.send</c> handler.</summary>
public sealed record ChannelSendResult(
    bool Ok,
    string? MessageId = null,
    string? StreamId = null,
    int? StatusCode = null,
    long? RetryAfterMs = null,
    string? ErrorCode = null,
    string? Error = null);

/// <summary>Outbound receipt tracked for UI display on channel replies.</summary>
public sealed record ChannelOutboundReceipt(
    string OperationId,
    string BindingId,
    string ConversationKey,
    string ChatId,
    string PlatformName,
    bool Delivered,
    bool BestEffort,
    bool Failed,
    string? Error,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Abstraction over delivering prompts to a Bot chat tab and observing its turn/approval events.
/// Production uses <see cref="AgentGuiTabViewModel"/>; tests can substitute an in-memory stub.
/// </summary>
public interface IChannelTurnTarget
{
    string ItemId { get; }
    event Action<string, string?>? TurnStarted;
    event Action<string, string?, string>? TurnStreaming;
    event Action<string, string?, string, string>? TurnActivity;
    event Action<string, string?, string?, bool, string?>? TurnFinished;
    event Action<AgentGuiPendingApproval>? PermissionApprovalAdded;
    event Action<string>? PermissionApprovalCleared;

    Task<bool> DeliverPromptAsync(
        string text,
        IEnumerable<string>? attachments,
        string? opId,
        string? permissionOverride,
        CancellationToken cancellationToken);

    void CancelActiveTurn();
}

internal sealed class AgentGuiChannelTurnTarget(AgentGuiTabViewModel vm) : IChannelTurnTarget
{
    public string ItemId => ((Collab.ICollabSessionBridge)vm).ItemId;

    public event Action<string, string?>? TurnStarted
    {
        add => vm.TurnStarted += value;
        remove => vm.TurnStarted -= value;
    }

    public event Action<string, string?, string>? TurnStreaming
    {
        add => vm.TurnStreaming += value;
        remove => vm.TurnStreaming -= value;
    }

    public event Action<string, string?, string, string>? TurnActivity
    {
        add => vm.TurnActivity += value;
        remove => vm.TurnActivity -= value;
    }

    public event Action<string, string?, string?, bool, string?>? TurnFinished
    {
        add => vm.TurnFinished += value;
        remove => vm.TurnFinished -= value;
    }

    public event Action<AgentGuiPendingApproval>? PermissionApprovalAdded
    {
        add => vm.PermissionApprovalAdded += value;
        remove => vm.PermissionApprovalAdded -= value;
    }

    public event Action<string>? PermissionApprovalCleared
    {
        add => vm.PermissionApprovalCleared += value;
        remove => vm.PermissionApprovalCleared -= value;
    }

    public Task<bool> DeliverPromptAsync(
        string text,
        IEnumerable<string>? attachments,
        string? opId,
        string? permissionOverride,
        CancellationToken cancellationToken) =>
        vm.DeliverPromptAsync(text, attachments, opId, permissionOverride, cancellationToken);

    public void CancelActiveTurn()
    {
        if (vm.CancelTurnCommand.CanExecute(null))
        {
            vm.CancelTurnCommand.Execute(null);
        }
    }
}

/// <summary>Delegate used by bridges to invoke channel plugin send operations.</summary>
public delegate Task<ChannelSendResult> ChannelSendDelegate(
    string bindingId,
    JsonObject command,
    CancellationToken cancellationToken);

/// <summary>
/// Optional speech-to-text transcriber used by <see cref="BotChannelRuntime"/> when an inbound audio attachment
/// does not carry a platform-provided transcript.
/// </summary>
public interface IChannelVoiceTranscriber
{
    Task<string?> TranscribeAsync(string audioFilePath, string? mimeType, CancellationToken cancellationToken);
}
