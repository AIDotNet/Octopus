using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Agents.Accounts;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>
/// Full lifecycle manager for multi-account OAuth subscription providers (starting with ChatGPT / Codex).
/// Persists non-secret metadata in <see cref="IProviderStore"/> and OAuth tokens exclusively in <see cref="ISecretStore"/>.
/// </summary>
public sealed class ProviderSubscriptionService : IProviderSubscriptionService, IDisposable
{
    public const string SecretServiceName = "Octopus/provider-accounts";
    public static readonly TimeSpan RefreshLead = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CooledRecheckInterval = TimeSpan.FromMinutes(5);

    private readonly IProviderStore _store;
    private readonly ISecretStore _secrets;
    private readonly CodexOAuthClient _oauth;
    private readonly CodexSubscriptionQuotaService _quota;
    private readonly SubscriptionAccountScheduler _scheduler;
    private readonly IAgentScanner? _scanner;
    private readonly IAgentCatalog? _catalog;
    private readonly IAgentAccountService? _agentAccounts;
    private readonly TimeProvider _clock;
    private readonly string _home;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingDeviceLogin> _deviceLogins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoopbackCaptureListener> _activeListeners = new(StringComparer.Ordinal);

    private sealed record PendingDeviceLogin(
        string SessionId,
        string ProviderId,
        string? ReloginAccountId,
        string DeviceAuthId,
        string UserCode,
        string? HttpProxy,
        DateTimeOffset ExpiresAtUtc);

    public ProviderSubscriptionService(
        IProviderStore store,
        ISecretStore secrets,
        CodexOAuthClient? oauth = null,
        CodexSubscriptionQuotaService? quota = null,
        SubscriptionAccountScheduler? scheduler = null,
        IAgentScanner? scanner = null,
        IAgentCatalog? catalog = null,
        IAgentAccountService? agentAccounts = null,
        TimeProvider? timeProvider = null,
        string? home = null)
    {
        _store = store;
        _secrets = secrets;
        _clock = timeProvider ?? TimeProvider.System;
        _oauth = oauth ?? new CodexOAuthClient();
        _quota = quota ?? new CodexSubscriptionQuotaService(_clock);
        _scheduler = scheduler ?? new SubscriptionAccountScheduler(_clock);
        _scanner = scanner;
        _catalog = catalog;
        _agentAccounts = agentAccounts;
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public string ResolveCodexClientVersion(ModelProviderRecord? provider = null)
    {
        var installedVersion = _scanner?.Find("codex")?.Version;
        return CodexSubscriptionProtocol.ResolveClientVersion(
            provider?.Subscription?.ClientVersionOverride,
            installedVersion);
    }

    public IReadOnlyList<ProviderSubscriptionAccount> ListAccounts(string providerId)
    {
        var provider = FindProvider(providerId);
        if (provider?.Subscription?.Accounts is not { Count: > 0 } accounts)
        {
            return [];
        }

        return accounts
            .OrderBy(static a => a.SortOrder)
            .ThenBy(static a => a.CreatedAt)
            .ThenBy(static a => a.Id, StringComparer.Ordinal)
            .Select(static a => a.Clone())
            .ToList();
    }

    public async Task<bool> HasUsableOrEnabledAccountAsync(string providerId, CancellationToken cancellationToken = default)
    {
        var accounts = ListAccounts(providerId);
        if (accounts.Count == 0)
        {
            return false;
        }

        foreach (var account in accounts)
        {
            if (!account.Enabled || account.Status == SubscriptionAccountStatus.Revoked)
            {
                continue;
            }

            if (await ReadSecretAsync(providerId, account.Id, cancellationToken).ConfigureAwait(false) is { } secret
                && (!string.IsNullOrWhiteSpace(secret.AccessToken) || !string.IsNullOrWhiteSpace(secret.RefreshToken)))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<ResolvedSubscriptionCredentials> ResolveCredentialsAsync(
        ModelProviderRecord provider,
        string? stickyKey = null,
        IReadOnlyCollection<string>? excludeAccountIds = null,
        string? pinnedAccountId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var currentProvider = FindProvider(provider.Id) ?? provider;
        var accounts = currentProvider.Subscription?.Accounts ?? [];
        if (accounts.Count == 0)
        {
            throw new SubscriptionAuthException("", $"Provider '{currentProvider.Name}' has no signed-in subscription accounts.");
        }

        var mode = ProviderSubscriptionSwitchModes.Normalize(currentProvider.Subscription?.SwitchMode);
        var lease = _scheduler.Pick(currentProvider.Id, accounts, mode, stickyKey, excludeAccountIds, pinnedAccountId);
        ProviderSubscriptionAccount? chosen;
        if (lease is not null)
        {
            chosen = accounts.FirstOrDefault(a => string.Equals(a.Id, lease.AccountId, StringComparison.Ordinal));
        }
        else
        {
            chosen = SubscriptionAccountScheduler.SelectSequential(accounts, pinnedAccountId, _clock.GetUtcNow(), excludeAccountIds);
        }

        if (chosen is null)
        {
            lease?.Dispose();
            throw new SubscriptionAuthException(
                pinnedAccountId ?? "",
                $"All subscription accounts for '{currentProvider.Name}' are disabled or excluded.");
        }

        try
        {
            var (accessToken, chatGptAccountId, canRefresh, proxy) =
                await GetValidTokenInternalAsync(currentProvider.Id, chosen, forceRefresh: false, cancellationToken).ConfigureAwait(false);
            var clientVersion = ResolveCodexClientVersion(currentProvider);
            return new ResolvedSubscriptionCredentials(
                chosen.Id,
                accessToken,
                chatGptAccountId,
                clientVersion,
                CodexSubscriptionProtocol.UserAgentFor(clientVersion),
                proxy,
                canRefresh,
                lease);
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    public async Task<ResolvedSubscriptionCredentials> RefreshAfterUnauthorizedAsync(
        ModelProviderRecord provider,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var currentProvider = FindProvider(provider.Id) ?? provider;
        var account = currentProvider.Subscription?.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
            ?? throw new SubscriptionAuthException(accountId, "Subscription account no longer exists.");

        var (accessToken, chatGptAccountId, canRefresh, proxy) =
            await GetValidTokenInternalAsync(currentProvider.Id, account, forceRefresh: true, cancellationToken).ConfigureAwait(false);
        var clientVersion = ResolveCodexClientVersion(currentProvider);
        return new ResolvedSubscriptionCredentials(
            account.Id,
            accessToken,
            chatGptAccountId,
            clientVersion,
            CodexSubscriptionProtocol.UserAgentFor(clientVersion),
            proxy,
            canRefresh);
    }

    public Task<string?> FailOverAsync(
        string providerId,
        string accountId,
        DateTimeOffset? cooldownUntil,
        string reason,
        IReadOnlyCollection<string> triedAccountIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? nextAccountId = null;
        var now = _clock.GetUtcNow();

        _store.Update(doc =>
        {
            var provider = doc.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
            if (provider?.Subscription is not { } sub)
            {
                return;
            }

            var failed = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (failed is not null && cooldownUntil is not null)
            {
                failed.CooldownUntilUtc = cooldownUntil;
                failed.LastError = reason;
                failed.UpdatedAt = now;
            }

            var mode = ProviderSubscriptionSwitchModes.Normalize(sub.SwitchMode);
            if (!ProviderSubscriptionSwitchModes.SupportsFailover(mode))
            {
                return;
            }

            var next = sub.Accounts
                .OrderBy(static a => a.SortOrder)
                .ThenBy(static a => a.CreatedAt)
                .FirstOrDefault(a =>
                    !string.Equals(a.Id, accountId, StringComparison.Ordinal)
                    && !triedAccountIds.Contains(a.Id)
                    && a.IsUsable(now));

            if (next is null)
            {
                return;
            }

            nextAccountId = next.Id;
            if (string.Equals(mode, ProviderSubscriptionSwitchModes.Failover, StringComparison.Ordinal))
            {
                foreach (var acc in sub.Accounts)
                {
                    acc.IsCurrent = string.Equals(acc.Id, next.Id, StringComparison.Ordinal);
                }
            }
        });

        return Task.FromResult(nextAccountId);
    }

    public void SetSwitchMode(string providerId, string switchMode)
    {
        var normalized = ProviderSubscriptionSwitchModes.Normalize(switchMode);
        MutateSubscription(providerId, sub => sub.SwitchMode = normalized);
    }

    public void SetClientVersionOverride(string providerId, string? clientVersion)
    {
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(clientVersion))
        {
            if (!CodexSubscriptionProtocol.TryParseSemVer(clientVersion, out _, out var parsed))
            {
                throw new ArgumentException("Client version must be a semantic version such as 0.180.0.", nameof(clientVersion));
            }

            normalized = parsed;
        }

        MutateSubscription(providerId, sub => sub.ClientVersionOverride = normalized);
    }

    public void ActivateAccount(string providerId, string accountId)
    {
        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is null)
            {
                return;
            }

            target.Enabled = true;
            target.UpdatedAt = now;
            foreach (var acc in sub.Accounts)
            {
                acc.IsCurrent = string.Equals(acc.Id, target.Id, StringComparison.Ordinal);
            }
        });
    }

    public void SetAccountEnabled(string providerId, string accountId, bool enabled)
    {
        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is null)
            {
                return;
            }

            target.Enabled = enabled;
            if (!enabled)
            {
                target.IsCurrent = false;
            }

            target.UpdatedAt = now;
        });
    }

    public void RenameAccount(string providerId, string accountId, string displayName)
    {
        var trimmed = displayName?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is not null)
            {
                target.DisplayName = trimmed;
                target.UpdatedAt = now;
            }
        });
    }

    public void SetAccountProxy(string providerId, string accountId, string? httpProxy)
    {
        var normalized = CodexSubscriptionProtocol.NormalizeProxyUrl(httpProxy);
        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is not null)
            {
                target.HttpProxy = normalized;
                target.UpdatedAt = now;
            }
        });
    }

    public void ReorderAccounts(string providerId, IReadOnlyList<string> orderedAccountIds)
    {
        ArgumentNullException.ThrowIfNull(orderedAccountIds);
        MutateSubscription(providerId, sub =>
        {
            var order = 0;
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in orderedAccountIds)
            {
                var match = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
                if (match is not null && assigned.Add(match.Id))
                {
                    match.SortOrder = order++;
                }
            }

            foreach (var remaining in sub.Accounts.Where(a => !assigned.Contains(a.Id)).OrderBy(static a => a.SortOrder))
            {
                remaining.SortOrder = order++;
            }

            sub.Accounts.Sort(static (a, b) => a.SortOrder.CompareTo(b.SortOrder));
        });
    }

    public void ClearCooldown(string providerId, string accountId)
    {
        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is not null)
            {
                target.CooldownUntilUtc = null;
                target.LastError = null;
                target.UpdatedAt = now;
            }
        });
    }

    public async Task RemoveAccountAsync(string providerId, string accountId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(accountId))
        {
            return;
        }

        if (_secrets.IsAvailable)
        {
            await _secrets.DeleteAsync(SecretServiceName, SecretKey(providerId, accountId), cancellationToken).ConfigureAwait(false);
        }

        MutateSubscription(providerId, sub =>
        {
            sub.Accounts.RemoveAll(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
        });
    }

    public async Task RemoveAllSecretsForProviderAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (!_secrets.IsAvailable || string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        foreach (var account in ListAccounts(providerId))
        {
            await _secrets.DeleteAsync(SecretServiceName, SecretKey(providerId, account.Id), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ProviderSubscriptionAccount> ForceRefreshAccountAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var provider = RequireCodexProvider(providerId);
        var account = provider.Subscription!.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
            ?? throw new SubscriptionAuthException(accountId, "Subscription account not found.");

        _ = await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: true, cancellationToken).ConfigureAwait(false);
        return ListAccounts(provider.Id).First(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
    }

    public SubscriptionBrowserLoginHandle StartBrowserLogin(
        string providerId,
        string? reloginAccountId = null,
        string? httpProxy = null,
        bool selectAccount = true)
    {
        _ = RequireCodexProvider(providerId);
        var normalizedProxy = CodexSubscriptionProtocol.NormalizeProxyUrl(httpProxy);
        if (normalizedProxy is null && !string.IsNullOrWhiteSpace(reloginAccountId))
        {
            normalizedProxy = ListAccounts(providerId).FirstOrDefault(a => string.Equals(a.Id, reloginAccountId, StringComparison.Ordinal))?.HttpProxy;
        }

        var state = OAuthPkce.NewState();
        var (verifier, challenge) = OAuthPkce.Create();
        var completion = new TaskCompletionSource<SubscriptionLoginOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        LoopbackCaptureListener? listener = null;

        var timeoutCts = new CancellationTokenSource(LoginTimeout);
        var timeoutDisposed = 0;
        void CleanupTimeout()
        {
            if (Interlocked.Exchange(ref timeoutDisposed, 1) == 0)
            {
                try { timeoutCts.Cancel(); } catch (ObjectDisposedException) { }
                try { timeoutCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        _ = timeoutCts.Token.Register(() =>
        {
            if (completion.TrySetResult(new SubscriptionLoginOutcome(false, null, "Login timed out before callback was received.")))
            {
                CleanupTimeout();
                _ = DisposeListenerAsync(state);
            }
        });

        listener = LoopbackCaptureListener.TryStart(
            CodexSubscriptionProtocol.LoopbackPorts,
            CodexSubscriptionProtocol.LoopbackPath,
            async query =>
            {
                var returnedState = query.GetValueOrDefault("state", "");
                if (!string.Equals(returnedState, state, StringComparison.Ordinal))
                {
                    return new LoopbackCaptureResult(false, "OAuth state mismatch. Please retry login from Octopus.");
                }

                var error = query.GetValueOrDefault("error", "");
                if (!string.IsNullOrWhiteSpace(error))
                {
                    var desc = query.GetValueOrDefault("error_description", "");
                    var msg = string.IsNullOrWhiteSpace(desc) ? $"Authorization denied: {error}" : $"Authorization denied: {error} ({desc})";
                    CleanupTimeout();
                    completion.TrySetResult(new SubscriptionLoginOutcome(false, null, msg));
                    return new LoopbackCaptureResult(false, msg);
                }

                var code = query.GetValueOrDefault("code", "");
                if (string.IsNullOrWhiteSpace(code))
                {
                    var msg = "Callback did not include an authorization code.";
                    CleanupTimeout();
                    completion.TrySetResult(new SubscriptionLoginOutcome(false, null, msg));
                    return new LoopbackCaptureResult(false, msg);
                }

                try
                {
                    var redirectUri = listener!.RedirectUri;
                    var token = await _oauth.ExchangeCodeAsync(code, verifier, redirectUri, normalizedProxy, CancellationToken.None).ConfigureAwait(false);
                    var (account, adopted) = await PersistLoginAsync(
                        providerId,
                        reloginAccountId,
                        token,
                        ProviderSubscriptionSources.Login,
                        normalizedProxy,
                        adoptByIdentity: reloginAccountId is null,
                        cancellationToken: CancellationToken.None).ConfigureAwait(false);

                    // Best-effort initial quota snapshot so cards populate immediately.
                    try
                    {
                        account = await RefreshQuotaAsync(providerId, account.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OAuthProtocolException or SubscriptionAuthException or HttpRequestException)
                    {
                    }

                    var message = $"Signed in as {account.DisplayName}.";
                    CleanupTimeout();
                    completion.TrySetResult(new SubscriptionLoginOutcome(true, account, message, adopted));
                    return new LoopbackCaptureResult(true, message);
                }
                catch (Exception ex) when (ex is OAuthProtocolException or HttpRequestException or InvalidOperationException)
                {
                    var msg = $"Token exchange failed: {ex.Message}";
                    CleanupTimeout();
                    completion.TrySetResult(new SubscriptionLoginOutcome(false, null, msg));
                    return new LoopbackCaptureResult(false, msg);
                }
            },
            onCompleted: () => _ = DisposeListenerAsync(state));

        if (listener is null)
        {
            CleanupTimeout();
            throw new InvalidOperationException(
                "Codex browser login requires localhost port 1455 or 1457, and both ports are currently in use. " +
                "Close any active Codex login process or use Device Code login instead.");
        }

        _activeListeners[state] = listener;
        var authorizeUrl = CodexOAuthClient.BuildAuthorizeUrl(listener.RedirectUri, state, challenge, selectAccount);

        async Task CancelAsync()
        {
            CleanupTimeout();
            completion.TrySetResult(new SubscriptionLoginOutcome(false, null, "Login cancelled."));
            await DisposeListenerAsync(state).ConfigureAwait(false);
        }

        return new SubscriptionBrowserLoginHandle(state, authorizeUrl, listener.Port, completion.Task, CancelAsync);
    }

    public async Task<SubscriptionDeviceLoginHandle> StartDeviceLoginAsync(
        string providerId,
        string? reloginAccountId = null,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        _ = RequireCodexProvider(providerId);
        var normalizedProxy = CodexSubscriptionProtocol.NormalizeProxyUrl(httpProxy);
        if (normalizedProxy is null && !string.IsNullOrWhiteSpace(reloginAccountId))
        {
            normalizedProxy = ListAccounts(providerId).FirstOrDefault(a => string.Equals(a.Id, reloginAccountId, StringComparison.Ordinal))?.HttpProxy;
        }

        var start = await _oauth.StartDeviceAuthAsync(normalizedProxy, cancellationToken).ConfigureAwait(false);
        var sessionId = OAuthPkce.NewState();
        var expiresAt = _clock.GetUtcNow().AddSeconds(Math.Max(60, start.ExpiresInSeconds));
        _deviceLogins[sessionId] = new PendingDeviceLogin(
            sessionId,
            providerId,
            reloginAccountId,
            start.DeviceAuthId,
            start.UserCode,
            normalizedProxy,
            expiresAt);

        return new SubscriptionDeviceLoginHandle(
            sessionId,
            start.UserCode,
            start.VerificationUrl,
            start.IntervalSeconds,
            expiresAt);
    }

    public async Task<SubscriptionDevicePollOutcome> PollDeviceLoginAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_deviceLogins.TryGetValue(sessionId, out var pending))
        {
            return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Expired, Message: "Device login session expired or not found.");
        }

        if (_clock.GetUtcNow() > pending.ExpiresAtUtc)
        {
            _deviceLogins.TryRemove(sessionId, out _);
            return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Expired, Message: "Device code expired. Start a new login.");
        }

        var poll = await _oauth.PollDeviceAuthAsync(pending.DeviceAuthId, pending.UserCode, pending.HttpProxy, cancellationToken).ConfigureAwait(false);
        switch (poll.Kind)
        {
            case DeviceAuthPollKind.Pending:
                return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Pending);

            case DeviceAuthPollKind.Expired:
                _deviceLogins.TryRemove(sessionId, out _);
                return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Expired, Message: poll.Description ?? poll.Error ?? "Device code expired.");

            case DeviceAuthPollKind.Denied:
                _deviceLogins.TryRemove(sessionId, out _);
                return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Denied, Message: poll.Description ?? poll.Error ?? "Authorization denied.");

            case DeviceAuthPollKind.Failed:
                _deviceLogins.TryRemove(sessionId, out _);
                return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Failed, Message: poll.Description ?? poll.Error ?? "Device authorization failed.");

            case DeviceAuthPollKind.Granted when poll.Grant is not null:
                _deviceLogins.TryRemove(sessionId, out _);
                try
                {
                    var token = await _oauth.ExchangeDeviceGrantAsync(poll.Grant, pending.HttpProxy, cancellationToken).ConfigureAwait(false);
                    var (account, _) = await PersistLoginAsync(
                        pending.ProviderId,
                        pending.ReloginAccountId,
                        token,
                        ProviderSubscriptionSources.DeviceAuth,
                        pending.HttpProxy,
                        adoptByIdentity: pending.ReloginAccountId is null,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    try
                    {
                        account = await RefreshQuotaAsync(pending.ProviderId, account.Id, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OAuthProtocolException or SubscriptionAuthException or HttpRequestException)
                    {
                    }

                    return new SubscriptionDevicePollOutcome(
                        SubscriptionDevicePollStatus.Completed,
                        account,
                        $"Signed in as {account.DisplayName}.");
                }
                catch (Exception ex) when (ex is OAuthProtocolException or HttpRequestException)
                {
                    return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Failed, Message: ex.Message);
                }

            default:
                return new SubscriptionDevicePollOutcome(SubscriptionDevicePollStatus.Failed, Message: "Unexpected device poll state.");
        }
    }

    public void CancelDeviceLogin(string sessionId) =>
        _deviceLogins.TryRemove(sessionId, out _);

    public IReadOnlyList<LocalCodexAccountCandidate> DiscoverLocalCodexAccounts(string providerId)
    {
        var existingAccounts = ListAccounts(providerId);
        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenAuthFiles = new HashSet<string>(pathComparer);
        var sources = new List<(string Label, string Dir)>();

        // 1. Explicit CODEX_HOME environment variable if set.
        var envCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(envCodexHome))
        {
            sources.Add(("CODEX_HOME", SignalAccounts.NormalizeDirectory(envCodexHome, _home)));
        }

        // 2. Native default ~/.codex directory.
        var defaultCodexDir = Path.Combine(_home, ".codex");
        sources.Add(("~/.codex", defaultCodexDir));

        // 3. Octopus-managed & external Codex CLI directories from AgentAccountService.
        if (_agentAccounts is not null && _catalog?.Find("codex") is { } codexDef)
        {
            foreach (var acc in _agentAccounts.GetAccounts(codexDef))
            {
                if (string.IsNullOrWhiteSpace(acc.Directory))
                {
                    continue;
                }

                var label = acc.IsDefaultOrigin
                    ? "~/.codex"
                    : $"Codex · {acc.Label}";
                sources.Add((label, SignalAccounts.NormalizeDirectory(acc.Directory, _home)));
            }
        }

        var now = _clock.GetUtcNow();
        var candidates = new List<LocalCodexAccountCandidate>();

        foreach (var (label, dir) in sources)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var authPath = Path.Combine(dir, "auth.json");
            if (!seenAuthFiles.Add(authPath) || !File.Exists(authPath))
            {
                continue;
            }

            string json;
            try
            {
                json = File.ReadAllText(authPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var creds = CodexAuthFileParser.Parse(json, out _);
            if (creds is null)
            {
                continue;
            }

            var expiresAt = CodexSubscriptionProtocol.ExtractExpiresAt(creds.AccessToken);
            var isExpired = expiresAt is not null && expiresAt <= now;
            var existing = FindMatchingAccount(existingAccounts, creds.AccountId, creds.Email);

            candidates.Add(new LocalCodexAccountCandidate(
                label,
                dir,
                authPath,
                creds.Email,
                creds.Plan,
                creds.AccountId,
                isExpired,
                existing?.DisplayName));
        }

        return candidates;
    }

    public async Task<SubscriptionBatchImportResult> ImportLocalCodexAccountsAsync(
        string providerId,
        IReadOnlyList<string> authFilePaths,
        CancellationToken cancellationToken = default)
    {
        _ = RequireCodexProvider(providerId);
        ArgumentNullException.ThrowIfNull(authFilePaths);

        var items = new List<SubscriptionImportItemResult>(authFilePaths.Count);
        var imported = 0;
        var duplicates = 0;
        var failed = 0;

        for (var i = 0; i < authFilePaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = authFilePaths[i];
            var index = i + 1;
            var label = Path.GetFileName(Path.GetDirectoryName(path) ?? path);

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                failed++;
                items.Add(new SubscriptionImportItemResult(index, label, SubscriptionImportItemStatus.Failed, "auth.json file not found."));
                continue;
            }

            string text;
            try
            {
                text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                items.Add(new SubscriptionImportItemResult(index, label, SubscriptionImportItemStatus.Failed, ex.Message));
                continue;
            }

            var creds = CodexAuthFileParser.Parse(text, out var parseError);
            if (creds is null)
            {
                failed++;
                items.Add(new SubscriptionImportItemResult(index, label, SubscriptionImportItemStatus.InvalidFormat, parseError ?? "Invalid Codex auth.json."));
                continue;
            }

            try
            {
                var token = new OAuthTokenResult(
                    creds.AccessToken,
                    creds.RefreshToken,
                    CodexSubscriptionProtocol.ExtractExpiresInSeconds(creds.AccessToken, _clock.GetUtcNow()),
                    creds.IdToken,
                    null);
                var (account, adopted) = await PersistLoginAsync(
                    providerId,
                    reloginAccountId: null,
                    token,
                    ProviderSubscriptionSources.Local,
                    httpProxy: null,
                    adoptByIdentity: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                string? warning = null;
                try
                {
                    account = await RefreshQuotaAsync(providerId, account.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OAuthProtocolException or SubscriptionAuthException or HttpRequestException)
                {
                    warning = ex.Message;
                }

                imported++;
                items.Add(new SubscriptionImportItemResult(
                    index,
                    account.Email ?? account.DisplayName,
                    adopted ? SubscriptionImportItemStatus.Updated : SubscriptionImportItemStatus.Imported,
                    adopted ? $"Updated existing account '{account.DisplayName}'." : warning,
                    account));
            }
            catch (Exception ex) when (ex is OAuthProtocolException or HttpRequestException or InvalidOperationException)
            {
                failed++;
                items.Add(new SubscriptionImportItemResult(index, label, SubscriptionImportItemStatus.Failed, ex.Message));
            }
        }

        return new SubscriptionBatchImportResult(items, imported, duplicates, failed);
    }

    public async Task<SubscriptionBatchImportResult> ImportCredentialsAsync(
        string providerId,
        string text,
        string? httpProxy = null,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        _ = RequireCodexProvider(providerId);
        var normalizedProxy = CodexSubscriptionProtocol.NormalizeProxyUrl(httpProxy);
        var entries = CodexCredentialImportParser.SplitEntries(text);
        if (entries.Count == 0)
        {
            return new SubscriptionBatchImportResult([], 0, 0, 0);
        }

        if (entries.Count > CodexCredentialImportParser.MaxBatchImport)
        {
            throw new ArgumentException(
                $"At most {CodexCredentialImportParser.MaxBatchImport} entries may be imported per batch.",
                nameof(text));
        }

        // Collect existing tokens to skip exact duplicates cleanly.
        var knownTokens = new List<(string Token, string Name)>();
        foreach (var existing in ListAccounts(providerId))
        {
            var secret = await ReadSecretAsync(providerId, existing.Id, cancellationToken).ConfigureAwait(false);
            if (secret is null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(secret.RefreshToken))
            {
                knownTokens.Add((secret.RefreshToken, existing.DisplayName));
            }

            if (!string.IsNullOrEmpty(secret.AccessToken))
            {
                knownTokens.Add((secret.AccessToken, existing.DisplayName));
            }
        }

        var source = entries.Count == 1 ? ProviderSubscriptionSources.Token : ProviderSubscriptionSources.Batch;
        var items = new List<SubscriptionImportItemResult>(entries.Count);
        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);
        var imported = 0;
        var duplicates = 0;
        var failed = 0;

        for (var i = 0; i < entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = entries[i];
            var index = i + 1;

            var parsed = CodexCredentialImportParser.Classify(entry, out var formatError);
            if (parsed is null)
            {
                failed++;
                items.Add(new SubscriptionImportItemResult(
                    index,
                    entry.StartsWith('{') ? "{…}" : CodexSubscriptionProtocol.MaskToken(entry),
                    SubscriptionImportItemStatus.InvalidFormat,
                    formatError));
                continue;
            }

            var dedupeKey = parsed.RefreshToken;
            var masked = parsed.Email ?? CodexSubscriptionProtocol.MaskToken(dedupeKey);
            if (!seenInBatch.Add(dedupeKey))
            {
                duplicates++;
                items.Add(new SubscriptionImportItemResult(index, masked, SubscriptionImportItemStatus.Duplicate, "Duplicate entry in this batch."));
                continue;
            }

            var existingMatch = knownTokens.FirstOrDefault(k =>
                TokensEqual(k.Token, dedupeKey)
                || (!string.IsNullOrEmpty(parsed.AccessToken) && TokensEqual(k.Token, parsed.AccessToken)));
            if (existingMatch.Token is not null)
            {
                duplicates++;
                items.Add(new SubscriptionImportItemResult(index, masked, SubscriptionImportItemStatus.Duplicate, $"Already imported as '{existingMatch.Name}'."));
                continue;
            }

            if (dryRun)
            {
                imported++;
                items.Add(new SubscriptionImportItemResult(index, masked, SubscriptionImportItemStatus.Ready, null));
                continue;
            }

            try
            {
                OAuthTokenResult token;
                if (parsed.Kind == ParsedCodexCredentialKind.RefreshToken)
                {
                    token = await _oauth.RefreshAsync(parsed.RefreshToken, normalizedProxy, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(token.RefreshToken))
                    {
                        token = token with { RefreshToken = parsed.RefreshToken };
                    }
                }
                else
                {
                    token = new OAuthTokenResult(
                        parsed.AccessToken,
                        parsed.RefreshToken,
                        CodexSubscriptionProtocol.ExtractExpiresInSeconds(parsed.AccessToken, _clock.GetUtcNow()),
                        parsed.IdToken,
                        null);
                }

                var (account, adopted) = await PersistLoginAsync(
                    providerId,
                    reloginAccountId: null,
                    token,
                    source,
                    normalizedProxy,
                    adoptByIdentity: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                knownTokens.Add((dedupeKey, account.DisplayName));
                string? warning = null;
                try
                {
                    account = await RefreshQuotaAsync(providerId, account.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OAuthProtocolException or SubscriptionAuthException or HttpRequestException)
                {
                    warning = ex.Message;
                }

                imported++;
                items.Add(new SubscriptionImportItemResult(
                    index,
                    account.Email ?? masked,
                    adopted ? SubscriptionImportItemStatus.Updated : SubscriptionImportItemStatus.Imported,
                    adopted ? $"Updated existing account '{account.DisplayName}'." : warning,
                    account));
            }
            catch (Exception ex) when (ex is OAuthProtocolException or HttpRequestException or InvalidOperationException)
            {
                failed++;
                items.Add(new SubscriptionImportItemResult(index, masked, SubscriptionImportItemStatus.Failed, ex.Message));
            }
        }

        return new SubscriptionBatchImportResult(items, imported, duplicates, failed);
    }

    public async Task<SubscriptionExportResult> ExportCredentialsAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var accounts = ListAccounts(providerId);
        var sb = new StringBuilder();
        var exported = 0;
        var skipped = 0;

        foreach (var account in accounts)
        {
            var secret = await ReadSecretAsync(providerId, account.Id, cancellationToken).ConfigureAwait(false);
            var token = !string.IsNullOrWhiteSpace(secret?.RefreshToken) ? secret.RefreshToken : secret?.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
            {
                skipped++;
                continue;
            }

            var safeName = account.DisplayName.ReplaceLineEndings(" ");
            sb.Append("# ").Append(safeName).Append('\n').Append(token).Append('\n');
            exported++;
        }

        return new SubscriptionExportResult(sb.ToString(), exported, skipped);
    }

    public async Task<ProviderSubscriptionAccount> RefreshQuotaAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var provider = RequireCodexProvider(providerId);
        var account = provider.Subscription!.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
            ?? throw new SubscriptionAuthException(accountId, "Subscription account not found.");

        var clientVersion = ResolveCodexClientVersion(provider);
        var (accessToken, chatGptAccountId, _, proxy) =
            await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: false, cancellationToken).ConfigureAwait(false);

        ProviderQuotaSnapshot? snapshot;
        try
        {
            snapshot = await _quota.ProbeUsageAsync(accessToken, clientVersion, chatGptAccountId, proxy, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                // One forced refresh on genuine JSON 401/403 before marking the grant revoked.
                var (refreshedToken, refreshedAccountId, _, refreshedProxy) =
                    await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                snapshot = await _quota.ProbeUsageAsync(refreshedToken, clientVersion, refreshedAccountId, refreshedProxy, cancellationToken).ConfigureAwait(false);
                if (snapshot is null)
                {
                    MarkAccountStatus(provider.Id, account.Id, SubscriptionAccountStatus.Revoked, "401 Upstream rejected usage probe after token refresh.");
                    throw new SubscriptionAuthException(account.Id, "Codex rejected this account after refresh; please sign in again.");
                }
            }
        }
        catch (OAuthProtocolException ex)
        {
            RecordQuotaFailure(provider.Id, account.Id, ex.Message);
            throw;
        }

        var now = _clock.GetUtcNow();
        MutateSubscription(provider.Id, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, account.Id, StringComparison.Ordinal));
            if (target is null)
            {
                return;
            }

            target.Quota = snapshot;
            if (!string.IsNullOrWhiteSpace(snapshot.PlanLabel))
            {
                target.Plan = snapshot.PlanLabel;
            }

            // Lift rate-limit cooldown early if quota headroom is back.
            if (target.IsCooling(now) && !target.IsAuthCooldown && CodexSubscriptionQuotaService.HasHeadroom(snapshot))
            {
                target.CooldownUntilUtc = null;
                target.LastError = null;
            }

            target.UpdatedAt = now;
        });

        return ListAccounts(provider.Id).First(a => string.Equals(a.Id, account.Id, StringComparison.Ordinal));
    }

    public async Task<ProviderResetCreditsSnapshot?> ListResetCreditsAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var provider = RequireCodexProvider(providerId);
        var account = provider.Subscription!.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
            ?? throw new SubscriptionAuthException(accountId, "Subscription account not found.");

        var clientVersion = ResolveCodexClientVersion(provider);
        var (accessToken, chatGptAccountId, _, proxy) =
            await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: false, cancellationToken).ConfigureAwait(false);

        var credits = await _quota.ListResetCreditsAsync(accessToken, clientVersion, chatGptAccountId, proxy, cancellationToken).ConfigureAwait(false);
        if (credits is null)
        {
            // One forced refresh on genuine auth rejection before returning null.
            try
            {
                var (refreshedToken, refreshedAccountId, _, refreshedProxy) =
                    await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                credits = await _quota.ListResetCreditsAsync(refreshedToken, clientVersion, refreshedAccountId, refreshedProxy, cancellationToken).ConfigureAwait(false);
            }
            catch (SubscriptionAuthException)
            {
                throw;
            }
            catch (Exception ex) when (ex is OAuthProtocolException or HttpRequestException)
            {
                return null;
            }
        }

        if (credits is null)
        {
            return null;
        }

        var now = _clock.GetUtcNow();
        MutateSubscription(provider.Id, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, account.Id, StringComparison.Ordinal));
            if (target is not null)
            {
                target.ResetCredits = credits.Clone();
                target.UpdatedAt = now;
            }
        });

        return credits;
    }

    public async Task<ProviderSubscriptionAccount> ConsumeResetCreditAsync(
        string providerId,
        string accountId,
        string? creditId = null,
        CancellationToken cancellationToken = default)
    {
        var provider = RequireCodexProvider(providerId);
        var account = provider.Subscription!.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal))
            ?? throw new SubscriptionAuthException(accountId, "Subscription account not found.");

        var clientVersion = ResolveCodexClientVersion(provider);
        var (accessToken, chatGptAccountId, _, proxy) =
            await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: false, cancellationToken).ConfigureAwait(false);

        var ok = await _quota.ConsumeResetCreditAsync(accessToken, clientVersion, creditId, chatGptAccountId, proxy, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            var (refreshedToken, refreshedAccountId, _, refreshedProxy) =
                await GetValidTokenInternalAsync(provider.Id, account, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            ok = await _quota.ConsumeResetCreditAsync(refreshedToken, clientVersion, creditId, refreshedAccountId, refreshedProxy, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                throw new SubscriptionAuthException(account.Id, "Upstream rejected the reset credit request; please sign in again.");
            }
        }

        var now = _clock.GetUtcNow();
        MutateSubscription(provider.Id, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, account.Id, StringComparison.Ordinal));
            if (target?.ResetCredits is not { } credits)
            {
                return;
            }

            foreach (var card in credits.Credits)
            {
                if (creditId is null || string.Equals(card.Id, creditId, StringComparison.Ordinal))
                {
                    if (string.Equals(card.Status, "available", StringComparison.OrdinalIgnoreCase))
                    {
                        card.Status = "redeemed";
                        card.RedeemedAtUtc = now;
                        break;
                    }
                }
            }

            if (credits.AvailableCount > 0)
            {
                credits.AvailableCount--;
            }

            target.UpdatedAt = now;
        });

        try
        {
            return await RefreshQuotaAsync(provider.Id, account.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OAuthProtocolException or SubscriptionAuthException or HttpRequestException)
        {
            return ListAccounts(provider.Id).First(a => string.Equals(a.Id, account.Id, StringComparison.Ordinal));
        }
    }

    public async Task<int> RecheckCoolingAccountsAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var checkedCount = 0;

        foreach (var provider in _store.Current.Providers)
        {
            if (!provider.Enabled || !provider.IsCodexSubscription || provider.Subscription is not { } sub)
            {
                continue;
            }

            foreach (var account in sub.Accounts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!account.Enabled || account.Status != SubscriptionAccountStatus.Active
                    || !account.IsCooling(now) || account.IsAuthCooldown)
                {
                    continue;
                }

                // Do not wake idle expired tokens in the background.
                if (account.ExpiresAtUtc is not { } exp || exp - now <= RefreshLead)
                {
                    continue;
                }

                var lastCheck = account.Quota?.LastFailureAtUtc > account.Quota?.FetchedAtUtc
                    ? account.Quota?.LastFailureAtUtc
                    : account.Quota?.FetchedAtUtc;
                if (lastCheck is not null && now - lastCheck.Value < CooledRecheckInterval)
                {
                    continue;
                }

                checkedCount++;
                try
                {
                    await RefreshQuotaAsync(provider.Id, account.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OAuthProtocolException or SubscriptionAuthException or HttpRequestException)
                {
                }
            }
        }

        return checkedCount;
    }

    private async Task<(string AccessToken, string? ChatGptAccountId, bool CanRefresh, string? HttpProxy)> GetValidTokenInternalAsync(
        string providerId,
        ProviderSubscriptionAccount account,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var secret = await ReadSecretAsync(providerId, account.Id, cancellationToken).ConfigureAwait(false);
        if (!forceRefresh && IsFresh(account, secret, now))
        {
            var acctId = account.UpstreamAccountId ?? CodexSubscriptionProtocol.ExtractChatGptAccountId(secret!.AccessToken);
            return (secret!.AccessToken, acctId, !string.IsNullOrWhiteSpace(secret.RefreshToken), account.HttpProxy);
        }

        var lockKey = SecretKey(providerId, account.Id);
        var gate = _refreshLocks.GetOrAdd(lockKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var latestAccount = ListAccounts(providerId).FirstOrDefault(a => string.Equals(a.Id, account.Id, StringComparison.Ordinal)) ?? account;
            var latestSecret = await ReadSecretAsync(providerId, latestAccount.Id, cancellationToken).ConfigureAwait(false);
            now = _clock.GetUtcNow();
            if (!forceRefresh && IsFresh(latestAccount, latestSecret, now))
            {
                var freshAcctId = latestAccount.UpstreamAccountId ?? CodexSubscriptionProtocol.ExtractChatGptAccountId(latestSecret!.AccessToken);
                return (latestSecret!.AccessToken, freshAcctId, !string.IsNullOrWhiteSpace(latestSecret.RefreshToken), latestAccount.HttpProxy);
            }

            if (string.IsNullOrWhiteSpace(latestSecret?.RefreshToken))
            {
                MarkAccountStatus(providerId, latestAccount.Id, SubscriptionAccountStatus.Expired, "Missing refresh token; please sign in again.");
                throw new SubscriptionAuthException(latestAccount.Id, "Account has no refresh token; please sign in again.");
            }

            OAuthTokenResult refreshed;
            try
            {
                refreshed = await _oauth.RefreshAsync(latestSecret.RefreshToken, latestAccount.HttpProxy, cancellationToken).ConfigureAwait(false);
            }
            catch (OAuthProtocolException ex)
            {
                var nextStatus = ex.IsInvalidGrant ? SubscriptionAccountStatus.Revoked : SubscriptionAccountStatus.Expired;
                MarkAccountStatus(providerId, latestAccount.Id, nextStatus, $"Refresh failed ({ex.Error}).");
                throw new SubscriptionAuthException(latestAccount.Id, $"Token refresh failed ({ex.Error}); please sign in again.");
            }

            var updatedSecret = new SubscriptionTokenSecret
            {
                AccessToken = refreshed.AccessToken,
                RefreshToken = !string.IsNullOrWhiteSpace(refreshed.RefreshToken) ? refreshed.RefreshToken : latestSecret.RefreshToken,
                IdToken = !string.IsNullOrWhiteSpace(refreshed.IdToken) ? refreshed.IdToken : latestSecret.IdToken,
            };
            await WriteSecretAsync(providerId, latestAccount.Id, updatedSecret, cancellationToken).ConfigureAwait(false);

            var identity = CodexSubscriptionProtocol.ExtractIdentity(updatedSecret.AccessToken, updatedSecret.IdToken);
            var expiresAt = ResolveExpiresAt(refreshed, identity, now);
            MutateSubscription(providerId, sub =>
            {
                var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, latestAccount.Id, StringComparison.Ordinal));
                if (target is null)
                {
                    return;
                }

                target.Status = SubscriptionAccountStatus.Active;
                target.ExpiresAtUtc = expiresAt;
                target.LastRefreshAtUtc = now;
                target.UpdatedAt = now;
                if (!string.IsNullOrWhiteSpace(identity.Email)) target.Email = identity.Email;
                if (!string.IsNullOrWhiteSpace(identity.Plan)) target.Plan = identity.Plan;
                if (!string.IsNullOrWhiteSpace(identity.ChatGptAccountId)) target.UpstreamAccountId = identity.ChatGptAccountId;
                if (target.IsAuthCooldown)
                {
                    target.CooldownUntilUtc = null;
                    target.LastError = null;
                }
            });

            var resolvedAccountId = identity.ChatGptAccountId ?? latestAccount.UpstreamAccountId;
            return (updatedSecret.AccessToken, resolvedAccountId, !string.IsNullOrWhiteSpace(updatedSecret.RefreshToken), latestAccount.HttpProxy);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(ProviderSubscriptionAccount Account, bool Adopted)> PersistLoginAsync(
        string providerId,
        string? reloginAccountId,
        OAuthTokenResult token,
        string source,
        string? httpProxy,
        bool adoptByIdentity,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var identity = CodexSubscriptionProtocol.ExtractIdentity(token.AccessToken, token.IdToken);
        var expiresAt = ResolveExpiresAt(token, identity, now);

        var existingAccounts = ListAccounts(providerId);
        ProviderSubscriptionAccount? target = null;
        var adopted = false;

        if (!string.IsNullOrWhiteSpace(reloginAccountId))
        {
            target = existingAccounts.FirstOrDefault(a => string.Equals(a.Id, reloginAccountId, StringComparison.Ordinal));
        }
        else if (adoptByIdentity)
        {
            target = FindMatchingAccount(existingAccounts, identity.ChatGptAccountId, identity.Email);
            adopted = target is not null;
        }

        var isNew = target is null;
        var accountId = target?.Id ?? GenerateAccountId();

        var existingSecret = isNew ? null : await ReadSecretAsync(providerId, accountId, cancellationToken).ConfigureAwait(false);
        var secret = new SubscriptionTokenSecret
        {
            AccessToken = token.AccessToken,
            RefreshToken = !string.IsNullOrWhiteSpace(token.RefreshToken) ? token.RefreshToken : existingSecret?.RefreshToken,
            IdToken = !string.IsNullOrWhiteSpace(token.IdToken) ? token.IdToken : existingSecret?.IdToken,
        };
        await WriteSecretAsync(providerId, accountId, secret, cancellationToken).ConfigureAwait(false);

        ProviderSubscriptionAccount? saved = null;
        MutateSubscription(providerId, sub =>
        {
            var existing = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (existing is null)
            {
                var nextOrder = sub.Accounts.Count == 0 ? 0 : sub.Accounts.Max(static a => a.SortOrder) + 1;
                var displayName = !string.IsNullOrWhiteSpace(identity.Email)
                    ? identity.Email
                    : !string.IsNullOrWhiteSpace(identity.ChatGptAccountId)
                        ? $"Codex ({identity.ChatGptAccountId[..Math.Min(8, identity.ChatGptAccountId.Length)]})"
                        : $"Codex #{sub.Accounts.Count + 1}";

                existing = new ProviderSubscriptionAccount
                {
                    Id = accountId,
                    DisplayName = displayName,
                    Email = identity.Email,
                    Plan = identity.Plan,
                    UpstreamAccountId = identity.ChatGptAccountId,
                    Status = SubscriptionAccountStatus.Active,
                    Enabled = true,
                    IsCurrent = sub.Accounts.Count == 0,
                    SortOrder = nextOrder,
                    ExpiresAtUtc = expiresAt,
                    LastRefreshAtUtc = now,
                    Source = source,
                    HttpProxy = httpProxy,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                sub.Accounts.Add(existing);
            }
            else
            {
                var followsAutoName = string.IsNullOrWhiteSpace(existing.DisplayName)
                    || string.Equals(existing.DisplayName, existing.Email, StringComparison.OrdinalIgnoreCase);
                if (followsAutoName && !string.IsNullOrWhiteSpace(identity.Email))
                {
                    existing.DisplayName = identity.Email;
                }

                existing.Email = identity.Email ?? existing.Email;
                existing.Plan = identity.Plan ?? existing.Plan;
                existing.UpstreamAccountId = identity.ChatGptAccountId ?? existing.UpstreamAccountId;
                existing.Status = SubscriptionAccountStatus.Active;
                existing.ExpiresAtUtc = expiresAt;
                existing.LastRefreshAtUtc = now;
                existing.CooldownUntilUtc = null;
                existing.LastError = null;
                if (httpProxy is not null)
                {
                    existing.HttpProxy = httpProxy;
                }

                existing.UpdatedAt = now;
            }

            saved = existing.Clone();
        });

        return (saved ?? throw new InvalidOperationException($"Provider '{providerId}' not found."), adopted);
    }

    private static ProviderSubscriptionAccount? FindMatchingAccount(
        IReadOnlyList<ProviderSubscriptionAccount> accounts,
        string? chatGptAccountId,
        string? email)
    {
        if (!string.IsNullOrWhiteSpace(chatGptAccountId))
        {
            var byUpstreamId = accounts.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.UpstreamAccountId)
                && string.Equals(a.UpstreamAccountId, chatGptAccountId, StringComparison.Ordinal));
            if (byUpstreamId is not null)
            {
                return byUpstreamId;
            }
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            return accounts.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.Email)
                && string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(chatGptAccountId)
                    || string.IsNullOrWhiteSpace(a.UpstreamAccountId)
                    || string.Equals(a.UpstreamAccountId, chatGptAccountId, StringComparison.Ordinal)));
        }

        return null;
    }

    private static bool IsFresh(ProviderSubscriptionAccount account, SubscriptionTokenSecret? secret, DateTimeOffset now)
    {
        if (account.Status != SubscriptionAccountStatus.Active
            || secret is null
            || string.IsNullOrWhiteSpace(secret.AccessToken))
        {
            return false;
        }

        var hasRefresh = !string.IsNullOrWhiteSpace(secret.RefreshToken);
        var exp = account.ExpiresAtUtc ?? CodexSubscriptionProtocol.ExtractExpiresAt(secret.AccessToken);
        if (exp is null)
        {
            return true;
        }

        return exp.Value - now > (hasRefresh ? RefreshLead : TimeSpan.Zero);
    }

    private static DateTimeOffset ResolveExpiresAt(OAuthTokenResult token, CodexJwtIdentity identity, DateTimeOffset now)
    {
        if (token.ExpiresInSeconds is { } seconds and > 0)
        {
            return now.AddSeconds(seconds);
        }

        return identity.ExpiresAtUtc ?? now.AddHours(1);
    }

    private void MarkAccountStatus(string providerId, string accountId, SubscriptionAccountStatus status, string error)
    {
        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is null)
            {
                return;
            }

            target.Status = status;
            target.LastError = error;
            target.UpdatedAt = now;
        });
    }

    private void RecordQuotaFailure(string providerId, string accountId, string error)
    {
        var now = _clock.GetUtcNow();
        MutateSubscription(providerId, sub =>
        {
            var target = sub.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (target is null)
            {
                return;
            }

            target.Quota ??= new ProviderQuotaSnapshot { FetchedAtUtc = DateTimeOffset.MinValue };
            target.Quota.LastFailureAtUtc = now;
            target.Quota.ConsecutiveFailures++;
            target.Quota.LastFailureError = error;
            target.UpdatedAt = now;
        });
    }

    private ModelProviderRecord? FindProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        var trimmed = providerId.Trim();
        return _store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.Ordinal))
            ?? _store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private ModelProviderRecord RequireCodexProvider(string providerId)
    {
        var provider = FindProvider(providerId)
            ?? throw new InvalidOperationException($"Provider '{providerId}' does not exist.");
        if (!provider.IsCodexSubscription)
        {
            throw new InvalidOperationException($"Provider '{provider.Name}' is not a Codex OAuth subscription provider.");
        }

        provider.Subscription ??= new ProviderSubscriptionConfig();
        return provider;
    }

    private void MutateSubscription(string providerId, Action<ProviderSubscriptionConfig> mutate)
    {
        _store.Update(doc =>
        {
            var provider = doc.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
            if (provider is null || !provider.IsOAuthSubscription)
            {
                return;
            }

            provider.Subscription ??= new ProviderSubscriptionConfig();
            mutate(provider.Subscription);
        });
    }

    private async Task<SubscriptionTokenSecret?> ReadSecretAsync(string providerId, string accountId, CancellationToken cancellationToken)
    {
        if (!_secrets.IsAvailable)
        {
            return null;
        }

        var raw = await _secrets.GetAsync(SecretServiceName, SecretKey(providerId, accountId), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(raw, SubscriptionSecretJsonContext.Default.SubscriptionTokenSecret);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task WriteSecretAsync(string providerId, string accountId, SubscriptionTokenSecret secret, CancellationToken cancellationToken)
    {
        if (!_secrets.IsAvailable)
        {
            throw new InvalidOperationException("OS secret store is unavailable; cannot persist subscription credentials.");
        }

        var payload = JsonSerializer.Serialize(secret, SubscriptionSecretJsonContext.Default.SubscriptionTokenSecret);
        await _secrets.SetAsync(SecretServiceName, SecretKey(providerId, accountId), payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task DisposeListenerAsync(string state)
    {
        if (_activeListeners.TryRemove(state, out var listener))
        {
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string SecretKey(string providerId, string accountId) => $"{providerId.Trim()}/{accountId.Trim()}";

    private static string GenerateAccountId() => "sub_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    private static bool TokensEqual(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    public void Dispose()
    {
        foreach (var (state, _) in _activeListeners)
        {
            if (_activeListeners.TryRemove(state, out var listener))
            {
                listener.Dispose();
            }
        }

        foreach (var (_, gate) in _refreshLocks)
        {
            gate.Dispose();
        }

        _refreshLocks.Clear();
    }
}
