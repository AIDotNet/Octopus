using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Live;

/// <summary>
/// Edits of remote and cloud Bots. Their data lives on the host, so each edit is sent there and the Bots are read back;
/// nothing is written to the local store or keychain.
/// </summary>
public sealed partial class AwBotRuntimeBridge
{
    private readonly Dictionary<string, string> _remoteShareLinks = new(StringComparer.Ordinal);

    /// <summary>Raised with the Bot's name and the reason when its host did not carry out an edit.</summary>
    public event Action<string, string>? RemoteActionFailed;

    /// <summary>The cached Bot when <paramref name="botId"/> belongs to a host rather than the local store.</summary>
    private BotDefinition? FindRemoteOnlyBot(string botId)
    {
        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            return null;
        }

        lock (_gate)
        {
            return FindRemoteBotLocked(botId);
        }
    }

    private static bool IsRemoteFailure(Exception e) => e is IOException
        or InvalidOperationException
        or NotSupportedException
        or TimeoutException
        or OperationCanceledException
        or RemoteException;

    private static string HostOfflineMessage => AwBotUiHelpers.L(AppLangResourceKind.BotChannelsRemoteOfflineHint);

    private void ReportRemoteFailure(BotDefinition bot, string reason) => RemoteActionFailed?.Invoke(bot.Name, reason);

    /// <summary>Starts an edit on the host without waiting for it; false when the host is not connected.</summary>
    private bool SendToHost(BotDefinition bot, Func<RemoteHostClient, Task> edit)
    {
        if (ResolveRemoteClient(bot.HostDeviceKey) is not { } client)
        {
            ReportRemoteFailure(bot, HostOfflineMessage);
            return false;
        }

        _ = SendToHostAsync(bot, client, edit);
        return true;
    }

    private async Task<bool> SendToHostAsync(BotDefinition bot, RemoteHostClient client, Func<RemoteHostClient, Task> edit)
    {
        var succeeded = true;
        try
        {
            await edit(client).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            succeeded = false;
            ReportRemoteFailure(bot, ex.Message);
        }

        // Read back either way: a request that timed out may still have been carried out.
        await ReloadHostBotsAsync(bot).ConfigureAwait(false);
        return succeeded;
    }

    private Task<bool> ReloadHostBotsAsync(BotDefinition bot)
    {
        var hostId = NormalizeRemoteHostId(bot.HostDeviceKey);
        var state = RemoteHostSyncStates.FirstOrDefault(s => string.Equals(s.HostId, hostId, StringComparison.Ordinal));
        return SyncRemoteHostBotsAsync(hostId, state?.HostName, state?.IsCloud == true);
    }

    // ---------------------------------------------------------------- Chats

    public void RenameChat(string botId, string chatId, string? title)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            SendToHost(remote, client => client.RenameBotChatAsync(botId, chatId, title));
            return;
        }

        _bots.RenameChat(botId, chatId, title);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void DeleteChat(string botId, string chatId)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            SendToHost(remote, client => client.DeleteBotChatAsync(botId, chatId));
            return;
        }

        _bots.DeleteChat(botId, chatId);
        _botStore.Flush();
        SyncSnapshots();
    }

    // ---------------------------------------------------------------- Connectors

    public void SetConnectorEnabled(string botId, string connectorId, bool enabled)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            SendToHost(remote, client => client.ToggleBotConnectorAsync(botId, connectorId, enabled));
            return;
        }

        _bots.SetConnectorEnabled(botId, connectorId, enabled);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void AddConnector(string botId, string appId)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            SendToHost(remote, client => client.ConfigureBotConnectorAsync(new ConfigureBotConnectorMessage { BotId = botId, AppId = appId }));
            return;
        }

        _bots.AddConnector(botId, appId);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void RemoveConnector(string botId, string connectorId)
    {
        ThrowIfDisposed();
        if (FindRemoteOnlyBot(botId) is { } remote)
        {
            SendToHost(remote, client => client.RemoveBotConnectorAsync(botId, connectorId));
            return;
        }

        _bots.RemoveConnector(botId, connectorId);
        _botStore.Flush();
        SyncSnapshots();
    }

    // ---------------------------------------------------------------- Work items

    private static string ToWireStatus(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Working => "working",
        BotWorkItemStatus.NeedsYou => "needsYou",
        BotWorkItemStatus.Done => "done",
        BotWorkItemStatus.Canceled => "canceled",
        _ => "planned",
    };

    /// <summary>
    /// Returns a stand-in for the item the host is creating, so the dialog can close; the real one arrives with the reload.
    /// Hosts keep no dates, priority or progress from a create request, so none are sent.
    /// </summary>
    private BotWorkItem? AddRemoteWorkItem(
        BotDefinition remote,
        string title,
        BotWorkItemStatus status,
        string? question,
        IReadOnlyList<string>? options,
        string? chatId,
        string? meta)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var request = new CreateBotItemMessage
        {
            BotId = remote.Id,
            Title = title.Trim(),
            Status = ToWireStatus(status),
            Question = question,
            Options = options is null ? [] : [.. options],
            ChatId = chatId,
            Meta = meta,
        };
        return SendToHost(remote, client => client.CreateBotItemAsync(request))
            ? new BotWorkItem { Title = request.Title, Status = status, Question = question }
            : null;
    }

    private BotWorkItem? UpdateRemoteWorkItem(
        BotDefinition remote,
        string itemId,
        string? title,
        BotWorkItemStatus? status,
        string? question,
        bool updateQuestion)
    {
        if (remote.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal)) is not { } current)
        {
            return null;
        }

        var request = new UpdateBotItemMessage
        {
            BotId = remote.Id,
            ItemId = itemId,
            Title = title?.Trim(),
            Status = status is { } next ? ToWireStatus(next) : null,
            Question = question,
            UpdateQuestion = updateQuestion,
        };
        return SendToHost(remote, client => client.UpdateBotItemAsync(request)) ? current : null;
    }

    // ---------------------------------------------------------------- Channels

    private static BotChannelBinding CopyChannelSettings(BotChannelBinding source) => new()
    {
        Id = source.Id,
        ProviderId = source.ProviderId,
        Enabled = source.Enabled,
        Permission = source.Permission,
        DailyTurnLimit = source.DailyTurnLimit,
        Access = new ChannelAccess
        {
            GroupPolicy = source.Access.GroupPolicy,
            Owners = [.. source.Access.Owners],
            Allowed = [.. source.Access.Allowed],
        },
        Delivery = new ChannelDelivery
        {
            StreamMode = source.Delivery.StreamMode,
            GroupStreamMode = source.Delivery.GroupStreamMode,
            Progress = source.Delivery.Progress,
            LongReplyAsFile = source.Delivery.LongReplyAsFile,
            SyncDesktopReplies = source.Delivery.SyncDesktopReplies,
        },
    };

    /// <summary>The host protocol has no way to edit the owner and allow lists, so those changes are not sent.</summary>
    private async Task<bool> UpdateRemoteChannelAsync(
        BotDefinition remote,
        string bindingId,
        Action<BotChannelBinding> mutate,
        CancellationToken cancellationToken)
    {
        if (remote.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal)) is not { } before)
        {
            return false;
        }

        var after = CopyChannelSettings(before);
        mutate(after);
        var update = new UpdateBotChannelMessage
        {
            BotId = remote.Id,
            BindingId = bindingId,
            Enabled = after.Enabled != before.Enabled ? after.Enabled : null,
            Permission = after.Permission != before.Permission ? after.Permission : null,
            DailyTurnLimit = after.DailyTurnLimit != before.DailyTurnLimit ? after.DailyTurnLimit : null,
            GroupPolicy = after.Access.GroupPolicy != before.Access.GroupPolicy ? after.Access.GroupPolicy : null,
            StreamMode = after.Delivery.StreamMode != before.Delivery.StreamMode ? after.Delivery.StreamMode : null,
            GroupStreamMode = after.Delivery.GroupStreamMode != before.Delivery.GroupStreamMode ? after.Delivery.GroupStreamMode : null,
            Progress = after.Delivery.Progress != before.Delivery.Progress ? after.Delivery.Progress : null,
            LongReplyAsFile = after.Delivery.LongReplyAsFile != before.Delivery.LongReplyAsFile ? after.Delivery.LongReplyAsFile : null,
            SyncDesktopReplies = after.Delivery.SyncDesktopReplies != before.Delivery.SyncDesktopReplies ? after.Delivery.SyncDesktopReplies : null,
        };
        var changed = update.Enabled is not null || update.Permission is not null || update.DailyTurnLimit is not null
            || update.GroupPolicy is not null || update.StreamMode is not null || update.GroupStreamMode is not null
            || update.Progress is not null || update.LongReplyAsFile is not null || update.SyncDesktopReplies is not null;
        if (!changed)
        {
            return false;
        }

        if (ResolveRemoteClient(remote.HostDeviceKey) is not { } client)
        {
            ReportRemoteFailure(remote, HostOfflineMessage);
            return false;
        }

        return await SendToHostAsync(remote, client, c => c.UpdateBotChannelAsync(update, cancellationToken)).ConfigureAwait(false);
    }

    private BotDefinition? FindRemoteChannelOwner(string bindingId)
    {
        lock (_gate)
        {
            return _remoteBotsByHost.Values
                .SelectMany(static bots => bots)
                .FirstOrDefault(b => b.Channels.Any(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal)));
        }
    }

    private bool DecideRemotePairing(BotDefinition remote, string bindingId, string code, bool approve, bool asOwner) =>
        SendToHost(remote, client => client.DecideBotChannelPairingAsync(new DecideBotChannelPairingMessage
        {
            BotId = remote.Id,
            BindingId = bindingId,
            Code = code,
            Approve = approve,
            AsOwner = asOwner,
        }));

    private async Task<AwChannelVerifyResult> VerifyRemoteChannelAsync(
        BotDefinition remote,
        string providerId,
        IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken)
    {
        if (ResolveRemoteClient(remote.HostDeviceKey) is not { } client)
        {
            return new AwChannelVerifyResult(Ok: false, Error: HostOfflineMessage);
        }

        try
        {
            var result = await client.VerifyBotChannelAsync(
                new VerifyBotChannelMessage { ProviderId = providerId, Credentials = new(credentials, StringComparer.Ordinal) },
                cancellationToken).ConfigureAwait(false);
            return new AwChannelVerifyResult(result.Ok, result.AccountId, result.DisplayName, result.Error);
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            return new AwChannelVerifyResult(Ok: false, Error: ex.Message);
        }
    }

    private async Task<AwChannelQrSession> StartRemoteChannelQrAsync(
        BotDefinition remote,
        string providerId,
        CancellationToken cancellationToken)
    {
        if (ResolveRemoteClient(remote.HostDeviceKey) is not { } client)
        {
            return new AwChannelQrSession(string.Empty, string.Empty, 0, HostOfflineMessage);
        }

        try
        {
            var result = await client.StartBotChannelQrAsync(providerId, cancellationToken).ConfigureAwait(false);
            return new AwChannelQrSession(result.SessionId, result.QrUrl ?? string.Empty, result.ExpiresInSec);
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            return new AwChannelQrSession(string.Empty, string.Empty, 0, ex.Message);
        }
    }

    private async Task<AwChannelQrPollResult> PollRemoteChannelQrAsync(
        BotDefinition remote,
        string providerId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (ResolveRemoteClient(remote.HostDeviceKey) is not { } client)
        {
            return new AwChannelQrPollResult("failed", Message: HostOfflineMessage);
        }

        try
        {
            var result = await client.PollBotChannelQrAsync(providerId, sessionId, cancellationToken).ConfigureAwait(false);
            var owner = result.Owner is { Id.Length: > 0 } identity ? ToChannelIdentity(identity) : null;
            return new AwChannelQrPollResult(
                result.State.ToLowerInvariant(), result.AccountId, result.DisplayName, result.Message, result.Credentials, owner);
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            return new AwChannelQrPollResult("failed", Message: ex.Message);
        }
    }

    /// <summary>Creates the channel on the host, which also keeps the credentials. Throws when the host refuses.</summary>
    private async Task<AwCreatedChannelResult> CreateRemoteChannelAsync(
        BotDefinition remote,
        CreateBotChannelMessage request,
        CancellationToken cancellationToken)
    {
        var client = ResolveRemoteClient(remote.HostDeviceKey) ?? throw new InvalidOperationException(HostOfflineMessage);
        var result = await client.CreateBotChannelAsync(request, cancellationToken).ConfigureAwait(false);
        await ReloadHostBotsAsync(remote).ConfigureAwait(false);

        var created = result.Bot.Channels.FirstOrDefault(c => string.Equals(c.Id, result.BindingId, StringComparison.Ordinal))
            ?? new BotChannelMessage
            {
                Id = result.BindingId,
                ProviderId = request.ProviderId,
                DisplayName = request.DisplayName ?? string.Empty,
                Permission = request.Permission ?? ChannelPermissions.Ask,
            };
        return new AwCreatedChannelResult(
            ProjectChannel(remote, MapRemoteChannel(created)),
            result.PairingCode,
            BuildPairingDeepLink(request.ProviderId, request.AccountId, result.PairingCode),
            IsPaired: request.Owner is not null);
    }

    private static string? BuildPairingDeepLink(string providerId, string? accountId, string pairingCode)
    {
        if (string.IsNullOrWhiteSpace(pairingCode)
            || !providerId.Contains("telegram", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(accountId))
        {
            return null;
        }

        return $"https://t.me/{accountId.TrimStart('@')}?start=pair-{pairingCode.Replace("-", string.Empty, StringComparison.Ordinal)}";
    }

    private static ChannelIdentity ToChannelIdentity(BotChannelIdentityMessage message) => new()
    {
        Id = message.Id,
        Name = message.Name,
        Handle = message.Handle,
        AddedAt = message.AddedAt,
    };

    private static BotChannelBinding MapRemoteChannel(BotChannelMessage message) => new()
    {
        Id = message.Id,
        ProviderId = message.ProviderId,
        DisplayName = message.DisplayName,
        AccountId = message.AccountId,
        Enabled = message.Enabled,
        Permission = ChannelPermissions.Normalize(message.Permission),
        DailyTurnLimit = message.DailyTurnLimit,
        Access = new ChannelAccess
        {
            GroupPolicy = ChannelGroupPolicies.Normalize(message.GroupPolicy),
            Owners = [.. message.Owners.Select(ToChannelIdentity)],
            Allowed = [.. message.Allowed.Select(ToChannelIdentity)],
            PendingRequests =
            [
                .. message.PendingRequests.Select(static r => new ChannelPendingRequest
                {
                    Code = r.Code,
                    Sender = ToChannelIdentity(r.Sender),
                    ConversationKey = r.ConversationKey,
                    SampleMessage = r.SampleMessage,
                    CreatedAt = r.CreatedAt,
                    ExpiresAt = r.ExpiresAt,
                }),
            ],
        },
        Delivery = new ChannelDelivery
        {
            StreamMode = ChannelStreamModes.Normalize(message.StreamMode),
            GroupStreamMode = ChannelStreamModes.Normalize(message.GroupStreamMode),
            Progress = ChannelProgressModes.Normalize(message.Progress),
            LongReplyAsFile = message.LongReplyAsFile,
            SyncDesktopReplies = message.SyncDesktopReplies,
        },
    };
}
