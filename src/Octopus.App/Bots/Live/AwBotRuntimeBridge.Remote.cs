using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Live;

/// <summary>Snapshot of cross-host delegation state (grants, recent tasks, audit) for either a local or remote/Cloud Bot.</summary>
public sealed record AwBotCrossHostStateSnapshot(
    bool IsRemote,
    bool IsConnected,
    bool IsSupported,
    string SourceHostId,
    string SourceHostName,
    IReadOnlyList<BotDelegationGrant> Grants,
    IReadOnlyList<BotDelegationTask> Tasks,
    IReadOnlyList<BotDelegationAuditEntry> Audit,
    string? Error = null);

/// <summary>One candidate target host/Bot row shown in the cross-host delegation section.</summary>
public sealed record AwBotCrossHostTargetItem(
    string HostId,
    string HostName,
    bool IsCloud,
    bool IsLocalDevice,
    bool IsReversePending,
    string? BotId,
    string? BotName,
    string? AgentId,
    RemoteBotDiscoveryStatus Status,
    string? Reason = null);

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
        // When the user is viewing a remote/cloud device, resolve the remote host's Bot first so a local Bot with
        // the same ID cannot hijack remote channel or setting mutations (#540).
        if (IsActiveDeviceRemote && ActiveRemoteHostId is { Length: > 0 } activeHostId)
        {
            lock (_gate)
            {
                if (FindRemoteBotLocked(botId, activeHostId) is { } activeRemote)
                {
                    return activeRemote;
                }
            }
        }

        if (_bots.Bots.Any(b => string.Equals(b.Id, botId, StringComparison.Ordinal)))
        {
            return null;
        }

        lock (_gate)
        {
            return FindRemoteBotLocked(botId);
        }
    }

    private static async Task EnsureChannelRuntimeAndRestartAsync(
        BotChannelRuntime runtime,
        string bindingId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await runtime.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }

        await runtime.RestartChannelAsync(bindingId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AwChannelProviderOption>> ListChannelProvidersAsync(
        string? botId,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(botId) && FindRemoteOnlyBot(botId) is { } remote)
        {
            if (ResolveRemoteClient(remote.HostDeviceKey) is not { } client || !client.SupportsBots)
            {
                return [];
            }

            try
            {
                var remoteProviders = await client.ListBotChannelProvidersAsync(cancellationToken).ConfigureAwait(false);
                var result = new List<AwChannelProviderOption>(remoteProviders.Count);
                foreach (var p in remoteProviders)
                {
                    var id = !string.IsNullOrWhiteSpace(p.ProviderId)
                        ? p.ProviderId
                        : !string.IsNullOrWhiteSpace(p.ChannelId)
                            ? p.ChannelId
                            : p.PluginId;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var fields = new List<AwChannelAuthField>(p.AuthFields.Count);
                    foreach (var f in p.AuthFields)
                    {
                        if (string.IsNullOrWhiteSpace(f.Key))
                        {
                            continue;
                        }

                        fields.Add(new AwChannelAuthField(
                            f.Key,
                            string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                            IsSecret: string.Equals(f.Type, "password", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(f.Type, "secret", StringComparison.OrdinalIgnoreCase),
                            Placeholder: f.Placeholder,
                            Help: f.Help,
                            HelpUrl: f.HelpUrl));
                    }

                    result.Add(new AwChannelProviderOption(
                        Id: id,
                        Title: string.IsNullOrWhiteSpace(p.Title) ? id : p.Title,
                        Description: p.Description ?? string.Empty,
                        AuthKind: string.IsNullOrWhiteSpace(p.AuthKind) ? "form" : p.AuthKind,
                        IconName: string.IsNullOrWhiteSpace(p.Icon) ? id : p.Icon,
                        AuthFields: fields,
                        IsBuiltIn: p.IsBuiltin));
                }

                return result;
            }
            catch (Exception ex) when (IsRemoteFailure(ex))
            {
                return [];
            }
        }

        return AwBotUiHelpers.BuildChannelProviders();
    }

    private static bool IsRemoteFailure(Exception e) => e is IOException
        or InvalidOperationException
        or NotSupportedException
        or TimeoutException
        or OperationCanceledException
        or RemoteException;

    private static string HostOfflineMessage => AwBotUiHelpers.L(AppLangResourceKind.BotChannelsRemoteOfflineHint);

    private static string DeleteOfflineMessage => AwBotUiHelpers.L(AppLangResourceKind.BotRemoteDeleteOfflineError);

    private static string DeleteUnsupportedMessage => AwBotUiHelpers.L(AppLangResourceKind.BotRemoteDeleteUnsupportedError);

    private void ReportRemoteFailure(BotDefinition bot, string reason) => RemoteActionFailed?.Invoke(bot.Name, reason);

    private bool TryStartRemoteBotDelete(string botId, out Task<bool>? pending, CancellationToken cancellationToken = default)
    {
        pending = null;
        if (FindRemoteOnlyBot(botId) is not { } remote)
        {
            return false;
        }

        if (ResolveRemoteClient(remote.HostDeviceKey) is not { } client)
        {
            ReportRemoteFailure(remote, DeleteOfflineMessage);
            return false;
        }

        if (!client.SupportsBots)
        {
            ReportRemoteFailure(remote, DeleteUnsupportedMessage);
            return false;
        }

        pending = DeleteRemoteBotCoreAsync(remote, client, cancellationToken);
        return true;
    }

    private async Task<bool> DeleteRemoteBotCoreAsync(
        BotDefinition remote,
        RemoteHostClient client,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteBotAsync(remote.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            var reason = ex is RemoteException { Code: RemoteProtocol.MethodNotFound }
                ? DeleteUnsupportedMessage
                : (string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
            ReportRemoteFailure(remote, reason);
            await ReloadHostBotsAsync(remote).ConfigureAwait(false);
            return false;
        }

        RemoveCachedRemoteBot(remote);
        await ReloadHostBotsAsync(remote).ConfigureAwait(false);
        return true;
    }

    private void RemoveCachedRemoteBot(BotDefinition remote)
    {
        var hostId = NormalizeRemoteHostId(remote.HostDeviceKey);
        var changed = false;
        lock (_gate)
        {
            if (!_disposed && _remoteBotsByHost.TryGetValue(hostId, out var bots))
            {
                var removed = bots.RemoveAll(b => string.Equals(b.Id, remote.Id, StringComparison.Ordinal)) > 0;
                if (removed)
                {
                    changed = true;
                    _remoteShareLinks.Remove(remote.Id);
                    if (_remoteHostSyncStates.TryGetValue(hostId, out var prev))
                    {
                        _remoteHostSyncStates[hostId] = prev with { BotCount = bots.Count };
                    }

                    if (string.Equals(_selectedRemoteBotId, remote.Id, StringComparison.Ordinal))
                    {
                        var next = bots.FirstOrDefault();
                        _selectedRemoteBotId = next?.Id;
                        _selectedRemoteChatId = next is not null ? ResolvePreferredChatId(next) : null;
                    }
                }
            }
        }

        if (changed)
        {
            DispatchSync();
        }
    }

    // ---------------------------------------------------------------- Cross-host delegation (local & remote hosts, #510)

    public string ResolveHostDisplayName(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey)
            || string.Equals(hostDeviceKey.Trim(), "local", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveLocalDeviceName();
        }

        var normalized = NormalizeRemoteHostId(hostDeviceKey);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return ResolveLocalDeviceName();
        }

        if (RemoteHostSyncStates.FirstOrDefault(s => string.Equals(s.HostId, normalized, StringComparison.Ordinal)) is
            { HostName.Length: > 0 } synced)
        {
            return synced.HostName;
        }

        return ResolveFriendlyHostName(normalized, null);
    }

    public async Task<AwBotCrossHostStateSnapshot> LoadCrossHostDelegationStateAsync(
        BotDefinition bot,
        CrossHostBotDelegationService? overrideLocalService = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        var localIdentity = await ResolveLocalDeviceIdentityAsync(cancellationToken).ConfigureAwait(false);
        var localName = localIdentity?.DeviceName ?? ResolveLocalDeviceName();

        if (!AwBotUiHelpers.IsRemote(bot))
        {
            var service = overrideLocalService ?? CrossHostDelegation;
            if (service is null)
            {
                return new AwBotCrossHostStateSnapshot(
                    IsRemote: false,
                    IsConnected: true,
                    IsSupported: false,
                    SourceHostId: localIdentity?.DeviceId ?? CrossHostBotDelegationService.LocalHostAlias,
                    SourceHostName: localName,
                    Grants: [],
                    Tasks: [],
                    Audit: []);
            }

            var grants = service.ListGrants(includeInactive: false)
                .Where(g => string.Equals(g.SourceBotId, bot.Id, StringComparison.Ordinal)
                    || string.Equals(g.SourceBotId, "*", StringComparison.Ordinal))
                .ToList();
            var tasks = service.ListTasks(bot.Id, limit: 10);
            var audit = service.ListAudit(limit: 12)
                .Where(a => string.Equals(a.SourceBotId, bot.Id, StringComparison.Ordinal)
                    || string.Equals(a.SourceBotId, "*", StringComparison.Ordinal))
                .ToList();

            return new AwBotCrossHostStateSnapshot(
                IsRemote: false,
                IsConnected: true,
                IsSupported: true,
                SourceHostId: service.LocalDeviceId ?? localIdentity?.DeviceId ?? CrossHostBotDelegationService.LocalHostAlias,
                SourceHostName: localName,
                Grants: grants,
                Tasks: tasks,
                Audit: audit);
        }

        var hostId = NormalizeRemoteHostId(bot.HostDeviceKey);
        var hostName = ResolveHostDisplayName(bot.HostDeviceKey);
        var client = ResolveRemoteClient(bot.HostDeviceKey);
        if (client is null)
        {
            return new AwBotCrossHostStateSnapshot(
                IsRemote: true,
                IsConnected: false,
                IsSupported: false,
                SourceHostId: hostId,
                SourceHostName: hostName,
                Grants: [],
                Tasks: [],
                Audit: [],
                Error: AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteOffline));
        }

        if (!client.SupportsBotDelegation)
        {
            return new AwBotCrossHostStateSnapshot(
                IsRemote: true,
                IsConnected: true,
                IsSupported: false,
                SourceHostId: hostId,
                SourceHostName: hostName,
                Grants: [],
                Tasks: [],
                Audit: [],
                Error: AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteUnsupported));
        }

        try
        {
            var remoteState = await client.GetBotDelegationStateAsync(bot.Id, taskLimit: 10, auditLimit: 12, cancellationToken)
                .ConfigureAwait(false);
            var resolvedHostId = string.IsNullOrWhiteSpace(remoteState.HostDeviceId) ? hostId : remoteState.HostDeviceId;
            var resolvedHostName = string.IsNullOrWhiteSpace(remoteState.HostName) ? hostName : remoteState.HostName;
            return new AwBotCrossHostStateSnapshot(
                IsRemote: true,
                IsConnected: true,
                IsSupported: true,
                SourceHostId: resolvedHostId,
                SourceHostName: resolvedHostName,
                Grants: [.. remoteState.Grants.Select(MapDelegationGrant)],
                Tasks: [.. remoteState.Tasks.Select(MapDelegationTask)],
                Audit: [.. remoteState.Audit.Select(MapDelegationAudit)]);
        }
        catch (Exception ex) when (IsRemoteFailure(ex))
        {
            var reason = ex is RemoteException { Code: RemoteProtocol.MethodNotFound }
                ? AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteUnsupported)
                : AwBotUiHelpers.Format(AppLangResourceKind.BotCrossHostLoadFailed, ex.Message);
            return new AwBotCrossHostStateSnapshot(
                IsRemote: true,
                IsConnected: true,
                IsSupported: ex is not RemoteException { Code: RemoteProtocol.MethodNotFound },
                SourceHostId: hostId,
                SourceHostName: hostName,
                Grants: [],
                Tasks: [],
                Audit: [],
                Error: reason);
        }
    }

    public async Task<IReadOnlyList<AwBotCrossHostTargetItem>> DiscoverCrossHostDelegationTargetsAsync(
        BotDefinition bot,
        IReadOnlyList<BotDelegationGrant> activeGrants,
        CrossHostBotDelegationService? overrideLocalService = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(activeGrants);

        if (!AwBotUiHelpers.IsRemote(bot))
        {
            var service = overrideLocalService ?? CrossHostDelegation;
            if (service is null)
            {
                return [];
            }

            var items = await service.DiscoverAsync(bot.Id, cancellationToken).ConfigureAwait(false);
            return
            [
                .. items.Select(static i => new AwBotCrossHostTargetItem(
                    HostId: i.HostId,
                    HostName: i.HostName,
                    IsCloud: i.IsCloud,
                    IsLocalDevice: false,
                    IsReversePending: false,
                    BotId: i.BotId,
                    BotName: i.BotName,
                    AgentId: i.AgentId,
                    Status: i.Status,
                    Reason: i.Reason)),
            ];
        }

        var client = ResolveRemoteClient(bot.HostDeviceKey);
        if (client is null || !client.SupportsBotDelegation)
        {
            return [];
        }

        var sourceHostId = NormalizeRemoteHostId(bot.HostDeviceKey);
        var sourceHostName = ResolveHostDisplayName(bot.HostDeviceKey);
        var localIdentity = await ResolveLocalDeviceIdentityAsync(cancellationToken).ConfigureAwait(false);
        var remoteItems = await client.DiscoverBotDelegationTargetsAsync(bot.Id, cancellationToken).ConfigureAwait(false);

        var targets = new List<AwBotCrossHostTargetItem>(remoteItems.Count);
        var hostsWithConcreteBots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in remoteItems)
        {
            var isLocal = !string.IsNullOrWhiteSpace(localIdentity?.DeviceId)
                && string.Equals(item.HostId, localIdentity.Value.DeviceId, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(item.BotId))
            {
                hostsWithConcreteBots.Add(item.HostId);
            }

            targets.Add(new AwBotCrossHostTargetItem(
                HostId: item.HostId,
                HostName: isLocal && !string.IsNullOrWhiteSpace(localIdentity?.DeviceName) ? localIdentity.Value.DeviceName : item.HostName,
                IsCloud: item.IsCloud,
                IsLocalDevice: isLocal,
                IsReversePending: false,
                BotId: item.BotId,
                BotName: item.BotName,
                AgentId: item.AgentId,
                Status: ParseDiscoveryStatus(item.Status),
                Reason: item.Reason));
        }

        // Always include the owner's local desktop Bots as selectable targets for a remote/Cloud Bot (#510),
        // even before reverse access is connected from the remote host back to this desktop.
        var localBots = _bots.Bots.Where(static b => !AwBotUiHelpers.IsRemote(b)).ToList();
        if (localIdentity is { DeviceId.Length: > 0 } local && !hostsWithConcreteBots.Contains(local.DeviceId) && localBots.Count > 0)
        {
            targets.RemoveAll(t => string.Equals(t.HostId, local.DeviceId, StringComparison.Ordinal) && t.BotId is null);
            var reverseHint = AwBotUiHelpers.Format(AppLangResourceKind.BotCrossHostReversePendingHint, sourceHostName);
            var insertAt = 0;
            foreach (var localBot in localBots)
            {
                var authorized = HasActiveGrantForTarget(activeGrants, local.DeviceId, localBot.Id);
                targets.Insert(insertAt++, new AwBotCrossHostTargetItem(
                    HostId: local.DeviceId,
                    HostName: local.DeviceName,
                    IsCloud: false,
                    IsLocalDevice: true,
                    IsReversePending: true,
                    BotId: localBot.Id,
                    BotName: localBot.Name,
                    AgentId: localBot.AgentId,
                    Status: authorized ? RemoteBotDiscoveryStatus.Authorized : RemoteBotDiscoveryStatus.Unauthorized,
                    Reason: reverseHint));
            }

            hostsWithConcreteBots.Add(local.DeviceId);
        }

        // Also surface other paired hosts' cached Bots (excluding the source Bot's own host) when the remote host
        // hasn't discovered concrete Bots for them yet, so the owner can pre-authorize cross-host rules cleanly.
        List<(string HostId, string HostName, bool IsCloud, BotDefinition Bot)> otherHostBots = [];
        lock (_gate)
        {
            foreach (var (otherHostId, hostBots) in _remoteBotsByHost)
            {
                if (string.Equals(otherHostId, sourceHostId, StringComparison.Ordinal)
                    || hostsWithConcreteBots.Contains(otherHostId)
                    || hostBots.Count == 0)
                {
                    continue;
                }

                var sync = _remoteHostSyncStates.TryGetValue(otherHostId, out var s) ? s : null;
                var otherName = !string.IsNullOrWhiteSpace(sync?.HostName)
                    ? sync.HostName
                    : ResolveFriendlyHostName(otherHostId, null);
                var otherIsCloud = sync?.IsCloud == true;
                foreach (var otherBot in hostBots)
                {
                    otherHostBots.Add((otherHostId, otherName, otherIsCloud, otherBot));
                }
            }
        }

        if (otherHostBots.Count > 0)
        {
            var addedHosts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (otherHostId, otherName, otherIsCloud, otherBot) in otherHostBots)
            {
                if (addedHosts.Add(otherHostId))
                {
                    targets.RemoveAll(t => string.Equals(t.HostId, otherHostId, StringComparison.Ordinal) && t.BotId is null);
                }

                var authorized = HasActiveGrantForTarget(activeGrants, otherHostId, otherBot.Id);
                targets.Add(new AwBotCrossHostTargetItem(
                    HostId: otherHostId,
                    HostName: otherName,
                    IsCloud: otherIsCloud,
                    IsLocalDevice: false,
                    IsReversePending: true,
                    BotId: otherBot.Id,
                    BotName: otherBot.Name,
                    AgentId: otherBot.AgentId,
                    Status: authorized ? RemoteBotDiscoveryStatus.Authorized : RemoteBotDiscoveryStatus.Unauthorized,
                    Reason: AwBotUiHelpers.Format(AppLangResourceKind.BotCrossHostReversePendingHint, sourceHostName)));
            }
        }

        return targets;
    }

    public async Task<BotDelegationGrant> GrantCrossHostDelegationAsync(
        BotDefinition bot,
        string targetHostId,
        string targetBotId,
        BotDelegationScope scope,
        string? note = null,
        CrossHostBotDelegationService? overrideLocalService = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        if (!AwBotUiHelpers.IsRemote(bot))
        {
            var service = overrideLocalService ?? CrossHostDelegation
                ?? throw new InvalidOperationException("Cross-host delegation service is unavailable.");
            return service.GrantAuthorization(
                CrossHostBotDelegationService.LocalHostAlias,
                bot.Id,
                targetHostId,
                targetBotId,
                scope,
                note: note);
        }

        var client = ResolveRemoteClient(bot.HostDeviceKey)
            ?? throw new InvalidOperationException(AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteOffline));
        var created = await client.GrantBotDelegationAsync(
            new GrantBotDelegationMessage
            {
                SourceBotId = bot.Id,
                TargetHostId = targetHostId,
                TargetBotId = targetBotId,
                AllowedScope = CrossHostBotDelegationService.FormatScopeName(scope),
                Note = note,
            },
            cancellationToken).ConfigureAwait(false);
        return MapDelegationGrant(created);
    }

    public async Task<BotDelegationGrant?> UpdateCrossHostDelegationGrantAsync(
        BotDefinition bot,
        string grantId,
        BotDelegationScope scope,
        string? note = null,
        CrossHostBotDelegationService? overrideLocalService = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        if (!AwBotUiHelpers.IsRemote(bot))
        {
            var service = overrideLocalService ?? CrossHostDelegation
                ?? throw new InvalidOperationException("Cross-host delegation service is unavailable.");
            return service.UpdateAuthorization(grantId, scope, note: note, updateNote: note is not null);
        }

        var client = ResolveRemoteClient(bot.HostDeviceKey)
            ?? throw new InvalidOperationException(AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteOffline));
        var updated = await client.UpdateBotDelegationGrantAsync(
            new UpdateBotDelegationGrantMessage
            {
                GrantId = grantId,
                AllowedScope = CrossHostBotDelegationService.FormatScopeName(scope),
                Note = note,
                UpdateNote = note is not null,
            },
            cancellationToken).ConfigureAwait(false);
        return MapDelegationGrant(updated);
    }

    public async Task RevokeCrossHostDelegationGrantAsync(
        BotDefinition bot,
        string grantId,
        string? reason = null,
        CrossHostBotDelegationService? overrideLocalService = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        if (!AwBotUiHelpers.IsRemote(bot))
        {
            var service = overrideLocalService ?? CrossHostDelegation;
            service?.RevokeAuthorization(grantId, reason);
            return;
        }

        var client = ResolveRemoteClient(bot.HostDeviceKey)
            ?? throw new InvalidOperationException(AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteOffline));
        await client.RevokeBotDelegationGrantAsync(grantId, reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CancelCrossHostDelegationTaskAsync(
        BotDefinition bot,
        string taskId,
        CrossHostBotDelegationService? overrideLocalService = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        if (!AwBotUiHelpers.IsRemote(bot))
        {
            var service = overrideLocalService ?? CrossHostDelegation;
            return service is not null && await service.CancelTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
        }

        var client = ResolveRemoteClient(bot.HostDeviceKey)
            ?? throw new InvalidOperationException(AwBotUiHelpers.L(AppLangResourceKind.BotCrossHostRemoteOffline));
        return await client.CancelBotDelegationTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
    }

    private string ResolveLocalDeviceName()
    {
        var runtime = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null;
        return !string.IsNullOrWhiteSpace(runtime?.LocalDeviceName)
            ? runtime.LocalDeviceName
            : Environment.MachineName;
    }

    private async Task<(string DeviceId, string DeviceName)?> ResolveLocalDeviceIdentityAsync(CancellationToken cancellationToken)
    {
        if (LocalDeviceIdentityResolver is { } custom)
        {
            return await custom(cancellationToken).ConfigureAwait(false);
        }

        var runtime = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null;
        var name = !string.IsNullOrWhiteSpace(runtime?.LocalDeviceName)
            ? runtime.LocalDeviceName
            : Environment.MachineName;
        var deviceId = runtime?.LocalDeviceId;
        if (string.IsNullOrWhiteSpace(deviceId)
            && AwAppHost.IsInitialized
            && AwAppHost.TryGetExisting<RemoteIdentityProvider>() is { } identityProvider)
        {
            try
            {
                var identity = await identityProvider.GetAsync().ConfigureAwait(false);
                deviceId = identity.Id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
        }

        return string.IsNullOrWhiteSpace(deviceId) ? null : (deviceId, name);
    }

    private static bool HasActiveGrantForTarget(IReadOnlyList<BotDelegationGrant> grants, string hostId, string botId) =>
        grants.Any(g =>
            string.Equals(g.TargetHostId, hostId, StringComparison.Ordinal)
            && (string.Equals(g.TargetBotId, botId, StringComparison.Ordinal)
                || string.Equals(g.TargetBotId, "*", StringComparison.Ordinal)));

    private static BotDelegationGrant MapDelegationGrant(BotDelegationGrantMessage message) => new()
    {
        Id = message.Id,
        SourceHostId = message.SourceHostId,
        SourceBotId = message.SourceBotId,
        TargetHostId = message.TargetHostId,
        TargetBotId = message.TargetBotId,
        AllowedScope = CrossHostBotDelegationService.TryParseScope(message.AllowedScope, out var scope)
            ? scope
            : BotDelegationScope.ReadOnly,
        ScopeDescription = message.ScopeDescription,
        CreatedAt = message.CreatedAt,
        ExpiresAt = message.ExpiresAt,
        RevokedAt = message.RevokedAt,
        Note = message.Note,
    };

    private static BotDelegationTask MapDelegationTask(BotDelegationTaskMessage message) => new()
    {
        TaskId = message.TaskId,
        SourceHostId = message.SourceHostId,
        SourceBotId = message.SourceBotId,
        SourceBotName = message.SourceBotName,
        SourceChatId = message.SourceChatId,
        TargetHostId = message.TargetHostId,
        TargetHostName = message.TargetHostName,
        TargetBotId = message.TargetBotId,
        TargetBotName = message.TargetBotName,
        TargetChatId = message.TargetChatId,
        Title = message.Title,
        Scope = CrossHostBotDelegationService.TryParseScope(message.Scope, out var scope)
            ? scope
            : BotDelegationScope.ReadOnly,
        ScopeDescription = message.ScopeDescription,
        Status = Enum.TryParse<BotDelegationTaskStatus>(message.Status, ignoreCase: true, out var status)
            ? status
            : BotDelegationTaskStatus.PendingAuthorization,
        CreatedAt = message.CreatedAt,
        StartedAt = message.StartedAt,
        CompletedAt = message.CompletedAt,
        RedactedReport = message.RedactedReport,
        Error = message.Error,
        AutoReturnDelivered = message.AutoReturnDelivered,
        AutoReturnPending = message.AutoReturnPending,
        GrantId = message.GrantId,
    };

    private static BotDelegationAuditEntry MapDelegationAudit(BotDelegationAuditMessage message) => new(
        Id: message.Id,
        Timestamp: message.Timestamp,
        Direction: Enum.TryParse<BotDelegationDirection>(message.Direction, ignoreCase: true, out var direction)
            ? direction
            : BotDelegationDirection.Outbound,
        TaskId: message.TaskId,
        SourceHostId: message.SourceHostId,
        SourceBotId: message.SourceBotId,
        TargetHostId: message.TargetHostId,
        TargetBotId: message.TargetBotId,
        Scope: CrossHostBotDelegationService.TryParseScope(message.Scope, out var scope)
            ? scope
            : BotDelegationScope.ReadOnly,
        Action: Enum.TryParse<BotDelegationAuditAction>(message.Action, ignoreCase: true, out var action)
            ? action
            : BotDelegationAuditAction.Requested,
        Detail: message.Detail);

    private static RemoteBotDiscoveryStatus ParseDiscoveryStatus(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "authorized" => RemoteBotDiscoveryStatus.Authorized,
            "unauthorized" => RemoteBotDiscoveryStatus.Unauthorized,
            "host_offline" or "hostoffline" => RemoteBotDiscoveryStatus.HostOffline,
            "host_not_connected" or "hostnotconnected" => RemoteBotDiscoveryStatus.HostNotConnected,
            _ => RemoteBotDiscoveryStatus.Unsupported,
        };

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

    internal async Task<bool> SaveRemoteConnectorTokenAsync(
        string hostDeviceKey, string botId, string connectorId, string token, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096) return false;

        // Bot and binding ids can coincide across hosts. Never resolve a credential edit via the active device.
        var hostId = NormalizeRemoteHostId(hostDeviceKey);
        if (string.IsNullOrWhiteSpace(hostId)) return false;
        BotDefinition? bot;
        lock (_gate)
        {
            bot = FindRemoteBotLocked(botId, hostId);
        }

        if (bot is null || bot.HostDeviceKey != hostDeviceKey
            || bot.Connectors.FirstOrDefault(c => c.Id == connectorId) is not { AuthMode: "bearer" } binding
            || !AwBotUiHelpers.CanSetUpConnector(bot, binding)
            || ResolveRemoteClient(hostDeviceKey) is not { } client)
        {
            return false;
        }

        var result = await client.ConfigureBotConnectorAsync(new ConfigureBotConnectorMessage
        {
            BotId = bot.Id,
            ConnectorId = binding.Id,
            AppId = binding.AppId,
            Url = binding.Url,
            Transport = binding.Transport,
            VariableValue = binding.VariableValue,
            BearerToken = token.Trim(),
        }, cancellationToken).ConfigureAwait(false);
        await ReloadHostBotsAsync(bot).ConfigureAwait(false);
        return result.Id == bot.Id && result.Connectors.Any(c => c.Id == binding.Id && c.AppId == binding.AppId && c.HasSecret);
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
