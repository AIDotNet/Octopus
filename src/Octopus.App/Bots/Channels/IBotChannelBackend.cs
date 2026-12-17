using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.App.Bots.Remote;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Remote.Protocol;
using Octopus.Storage;

namespace Octopus.App.Bots.Channels;

internal sealed record BotChannelDetailSnapshot(
    BotChannelBinding Binding,
    ChannelRuntimeStatus Status,
    ChannelCapabilities Capabilities,
    string PluginName,
    IReadOnlyList<ChannelConversation> Conversations,
    IReadOnlyList<ChannelAuditEntry> AuditLog,
    string Diagnostics);

/// <summary>
/// Unifies local (<c>BotChannelRuntime</c> / <c>IBotService</c>) and remote host (<c>RemoteHostClient</c>)
/// Bot channel operations for setup, detail view, and card actions.
/// </summary>
internal interface IBotChannelBackend : IDisposable
{
    bool IsLocal { get; }
    string BotId { get; }
    string HostLabel { get; }

    event Action<string>? PairingCompleted;

    Task<IReadOnlyList<ChannelProviderDescriptor>> ListProvidersAsync(CancellationToken cancellationToken = default);
    Task<VerifyBotChannelResultMessage> VerifyCredentialsAsync(string providerId, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellationToken = default);
    Task<BotChannelQrStartResultMessage> StartQrLoginAsync(string providerId, CancellationToken cancellationToken = default);
    Task<BotChannelQrPollResultMessage> PollQrLoginAsync(string providerId, string sessionId, CancellationToken cancellationToken = default);
    Task<CreateBotChannelResultMessage> CreateChannelAsync(CreateBotChannelMessage request, CancellationToken cancellationToken = default);
    Task<BotChannelDetailSnapshot?> GetDetailAsync(string bindingId, CancellationToken cancellationToken = default);
    Task UpdateAsync(UpdateBotChannelMessage update, CancellationToken cancellationToken = default);
    Task ReconnectAsync(string bindingId, CancellationToken cancellationToken = default);
    Task DecidePairingAsync(string bindingId, string code, bool approve, bool asOwner, CancellationToken cancellationToken = default);
    void OpenChat(string chatId);
}

internal sealed class LocalBotChannelBackend : IBotChannelBackend
{
    private readonly BotDefinition _bot;
    private readonly IBotService _bots;
    private readonly BotChannelRuntime _runtime;
    private readonly IBotChannelStore? _store;

    public LocalBotChannelBackend(BotDefinition bot, IBotService bots, BotChannelRuntime runtime, IBotChannelStore? store = null)
    {
        _bot = bot;
        _bots = bots;
        _runtime = runtime;
        _store = store;
        _runtime.PairingSucceeded += OnPairingSucceeded;
    }

    public bool IsLocal => true;
    public string BotId => _bot.Id;
    public string HostLabel => "Local";

    public event Action<string>? PairingCompleted;

    private void OnPairingSucceeded(string bindingId, string _) => PairingCompleted?.Invoke(bindingId);

    public Task<IReadOnlyList<ChannelProviderDescriptor>> ListProvidersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_runtime.DiscoverProviders());

    public async Task<VerifyBotChannelResultMessage> VerifyCredentialsAsync(
        string providerId,
        IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken = default)
    {
        var creds = new JsonObject();
        foreach (var (k, v) in credentials)
        {
            creds[k] = v;
        }
        var res = await _runtime.VerifyCredentialsAsync(providerId, creds, cancellationToken);
        var ok = res["ok"]?.GetValue<bool>() ?? false;
        return new VerifyBotChannelResultMessage
        {
            Ok = ok,
            AccountId = res["accountId"]?.GetValue<string>() ?? res["username"]?.GetValue<string>(),
            DisplayName = res["displayName"]?.GetValue<string>(),
            Error = ok ? null : (res["error"]?.GetValue<string>() ?? "Verification failed."),
        };
    }

    public async Task<BotChannelQrStartResultMessage> StartQrLoginAsync(string providerId, CancellationToken cancellationToken = default)
    {
        var start = await _runtime.StartQrLoginAsync(providerId, cancellationToken);
        var qrUrl = start["qr"]?.GetValue<string>()
            ?? start["qrUrl"]?.GetValue<string>()
            ?? start["qrcode"]?.GetValue<string>();
        var sessionId = start["sessionId"]?.GetValue<string>() ?? "";
        var ttl = start["expiresInSec"]?.GetValue<int>() ?? 180;
        if (start["expiresAt"]?.GetValue<string>() is { Length: > 0 } expIso
            && DateTimeOffset.TryParse(expIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expAt))
        {
            ttl = Math.Max(10, (int)Math.Ceiling((expAt - DateTimeOffset.UtcNow).TotalSeconds));
        }
        return new BotChannelQrStartResultMessage
        {
            SessionId = sessionId,
            QrUrl = qrUrl,
            ExpiresInSec = ttl,
        };
    }

    public async Task<BotChannelQrPollResultMessage> PollQrLoginAsync(
        string providerId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var poll = await _runtime.PollQrLoginAsync(providerId, sessionId, cancellationToken);
        var result = new BotChannelQrPollResultMessage
        {
            State = (poll["state"]?.GetValue<string>() ?? "waiting").ToLowerInvariant(),
            Message = poll["message"]?.GetValue<string>(),
        };
        if (poll["credentials"] is JsonObject credsObj)
        {
            foreach (var (k, v) in credsObj)
            {
                if (v is JsonValue jv && jv.TryGetValue<string>(out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    result.Credentials[k] = val;
                }
            }
        }
        var token = poll["token"]?.GetValue<string>() ?? poll["botToken"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(token) && !result.Credentials.ContainsKey("token"))
        {
            result.Credentials["token"] = token;
        }
        if (poll["account"] is JsonObject accObj)
        {
            result.AccountId = accObj["handle"]?.GetValue<string>() ?? accObj["id"]?.GetValue<string>();
            result.DisplayName = accObj["name"]?.GetValue<string>();
        }
        else
        {
            result.AccountId = poll["accountId"]?.GetValue<string>();
        }
        if (poll["owner"] is JsonObject ownerObj && ownerObj["id"]?.GetValue<string>() is { Length: > 0 } ownerId)
        {
            result.Owner = new BotChannelIdentityMessage
            {
                Id = ownerId,
                Name = ownerObj["name"]?.GetValue<string>() ?? ownerId,
            };
        }
        return result;
    }

    public Task<CreateBotChannelResultMessage> CreateChannelAsync(
        CreateBotChannelMessage request,
        CancellationToken cancellationToken = default) =>
        BotChannelHostOperations.CreateAsync(_bots, _runtime, request, static b => new BotMessage { Id = b.Id, Name = b.Name }, cancellationToken);

    public Task<BotChannelDetailSnapshot?> GetDetailAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, _bot.Id, StringComparison.Ordinal));
        var binding = bot?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
        if (bot is null || binding is null)
        {
            return Task.FromResult<BotChannelDetailSnapshot?>(null);
        }
        var provider = _runtime.FindProvider(binding.ProviderId);
        var status = _runtime.GetStatus(bindingId);
        var caps = _runtime.ResolveCapabilities(bindingId);
        var state = _store?.Read(bindingId) ?? new BotChannelStateDocument();
        var snapshot = new BotChannelDetailSnapshot(
            binding,
            status,
            caps,
            provider?.PluginName ?? binding.ProviderId,
            [.. state.Conversations.OrderByDescending(c => c.LastInboundAt)],
            state.AuditLog,
            _runtime.BuildSanitizedDiagnostics(bindingId));
        return Task.FromResult<BotChannelDetailSnapshot?>(snapshot);
    }

    public Task UpdateAsync(UpdateBotChannelMessage update, CancellationToken cancellationToken = default)
    {
        BotChannelHostOperations.Update(_bots, update, static b => new BotMessage { Id = b.Id });
        return Task.CompletedTask;
    }

    public Task ReconnectAsync(string bindingId, CancellationToken cancellationToken = default) =>
        _runtime.RestartChannelAsync(bindingId, cancellationToken);

    public Task DecidePairingAsync(string bindingId, string code, bool approve, bool asOwner, CancellationToken cancellationToken = default)
    {
        if (approve) _runtime.ApprovePendingRequest(_bot.Id, bindingId, code, asOwner);
        else _runtime.RejectPendingRequest(_bot.Id, bindingId, code);
        return Task.CompletedTask;
    }

    public void OpenChat(string chatId) => _bots.OpenChat(_bot.Id, chatId);

    public void Dispose() => _runtime.PairingSucceeded -= OnPairingSucceeded;
}

internal sealed class RemoteBotChannelBackend(
    SharedBotRowViewModel remote,
    SharedBotsViewModel shared,
    IReadOnlyList<ChannelProviderDescriptor>? cachedProviders = null) : IBotChannelBackend
{
    public bool IsLocal => false;
    public string BotId => remote.Id;
    public string HostLabel => "remote:" + remote.HostId;

    public event Action<string>? PairingCompleted
    {
        add { }
        remove { }
    }

    public async Task<IReadOnlyList<ChannelProviderDescriptor>> ListProvidersAsync(CancellationToken cancellationToken = default)
    {
        if (cachedProviders is { Count: > 0 })
        {
            return cachedProviders;
        }
        var providers = await shared.RunPanelChannelCallAsync(
            remote,
            static (client, ct) => client.ListBotChannelProvidersAsync(ct),
            ct: cancellationToken);
        return [.. providers.Select(SharedBotSnapshot.ToChannelProvider)];
    }

    public Task<VerifyBotChannelResultMessage> VerifyCredentialsAsync(
        string providerId,
        IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelCallAsync(
            remote,
            (client, ct) => client.VerifyBotChannelAsync(new VerifyBotChannelMessage
            {
                ProviderId = providerId,
                Credentials = new Dictionary<string, string>(credentials, StringComparer.Ordinal),
            }, ct),
            ct: cancellationToken);

    public Task<BotChannelQrStartResultMessage> StartQrLoginAsync(string providerId, CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelCallAsync(
            remote,
            (client, ct) => client.StartBotChannelQrAsync(providerId, ct),
            ct: cancellationToken);

    public Task<BotChannelQrPollResultMessage> PollQrLoginAsync(
        string providerId,
        string sessionId,
        CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelCallAsync(
            remote,
            (client, ct) => client.PollBotChannelQrAsync(providerId, sessionId, ct),
            ct: cancellationToken);

    public Task<CreateBotChannelResultMessage> CreateChannelAsync(
        CreateBotChannelMessage request,
        CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelCallAsync(
            remote,
            (client, ct) => client.CreateBotChannelAsync(request, ct),
            refreshAfter: true,
            ct: cancellationToken);

    public async Task<BotChannelDetailSnapshot?> GetDetailAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        var detail = await shared.RunPanelChannelCallAsync(
            remote,
            (client, ct) => client.GetBotChannelDetailAsync(remote.Id, bindingId, ct),
            ct: cancellationToken);
        var binding = SharedBotSnapshot.ToChannelBinding(detail.Channel);
        var status = SharedBotSnapshot.ToChannelStatus(remote.Id, detail.Channel);
        var caps = SharedBotSnapshot.ToChannelCapabilities(detail.Channel.Capabilities);
        return new BotChannelDetailSnapshot(
            binding,
            status,
            caps,
            string.IsNullOrWhiteSpace(detail.Channel.PluginName) ? binding.ProviderId : detail.Channel.PluginName,
            [.. detail.Conversations.Select(c => new ChannelConversation
            {
                Key = c.Key,
                Type = c.Type,
                Title = c.Title,
                ChatId = c.ChatId,
                LastInboundAt = c.LastInboundAt,
            })],
            [.. detail.AuditLog.Select(a => new ChannelAuditEntry
            {
                Timestamp = a.Timestamp,
                Kind = a.Kind,
                Summary = a.Summary,
                IsError = a.IsError,
            })],
            detail.Diagnostics);
    }

    public Task UpdateAsync(UpdateBotChannelMessage update, CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelMutationAsync(
            remote,
            (client, ct) => client.UpdateBotChannelAsync(update, ct).ContinueWith<BotMessage?>(t => t.Result, ct),
            cancellationToken);

    public Task ReconnectAsync(string bindingId, CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelCallAsync(
            remote,
            async (client, ct) =>
            {
                await client.ReconnectBotChannelAsync(remote.Id, bindingId, ct);
                return true;
            },
            refreshAfter: true,
            ct: cancellationToken);

    public Task DecidePairingAsync(string bindingId, string code, bool approve, bool asOwner, CancellationToken cancellationToken = default) =>
        shared.RunPanelChannelMutationAsync(
            remote,
            (client, ct) => client.DecideBotChannelPairingAsync(new DecideBotChannelPairingMessage
            {
                BotId = remote.Id,
                BindingId = bindingId,
                Code = code,
                Approve = approve,
                AsOwner = asOwner,
            }, ct).ContinueWith<BotMessage?>(t => t.Result, ct),
            cancellationToken);

    public void OpenChat(string chatId)
    {
        var row = remote.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
        row?.OpenCommand.Execute(null);
    }

    public void Dispose() { }
}
