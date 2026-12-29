using Octopus.Core.Agents;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>Live credentials and routing headers resolved for one upstream subscription request.</summary>
public sealed record ResolvedSubscriptionCredentials(
    string AccountId,
    string AccessToken,
    string? ChatGptAccountId,
    string ClientVersion,
    string UserAgent,
    string? HttpProxy,
    bool CanRefresh,
    SubscriptionAccountScheduler.Lease? Lease = null) : IDisposable
{
    public void Dispose() => Lease?.Dispose();
}

/// <summary>Non-secret preview of one local Codex CLI login discovered on disk for explicit user import.</summary>
public sealed record LocalCodexAccountCandidate(
    string SourceLabel,
    string Directory,
    string AuthFilePath,
    string? Email,
    string? Plan,
    string? ChatGptAccountId,
    bool IsExpired,
    string? AlreadyImportedAs);

/// <summary>Active browser PKCE login session listening on localhost 1455/1457.</summary>
public sealed class SubscriptionBrowserLoginHandle(
    string state,
    string authorizeUrl,
    int port,
    Task<SubscriptionLoginOutcome> completion,
    Func<Task> cancelAsync) : IAsyncDisposable
{
    public string State { get; } = state;
    public string AuthorizeUrl { get; } = authorizeUrl;
    public int Port { get; } = port;
    public Task<SubscriptionLoginOutcome> Completion { get; } = completion;

    public Task CancelAsync() => cancelAsync();

    public async ValueTask DisposeAsync() => await cancelAsync().ConfigureAwait(false);
}

public sealed record SubscriptionLoginOutcome(
    bool Succeeded,
    ProviderSubscriptionAccount? Account,
    string Message,
    bool Adopted = false);

/// <summary>Active device-code authorization session for environments where ports 1455/1457 are unavailable.</summary>
public sealed record SubscriptionDeviceLoginHandle(
    string SessionId,
    string UserCode,
    string VerificationUrl,
    int IntervalSeconds,
    DateTimeOffset ExpiresAtUtc);

public enum SubscriptionDevicePollStatus
{
    Pending,
    Completed,
    Expired,
    Denied,
    Failed,
}

public sealed record SubscriptionDevicePollOutcome(
    SubscriptionDevicePollStatus Status,
    ProviderSubscriptionAccount? Account = null,
    string? Message = null);

public enum SubscriptionImportItemStatus
{
    Ready,
    Imported,
    Updated,
    Duplicate,
    InvalidFormat,
    Failed,
}

public sealed record SubscriptionImportItemResult(
    int Index,
    string MaskedToken,
    SubscriptionImportItemStatus Status,
    string? Message,
    ProviderSubscriptionAccount? Account = null);

public sealed record SubscriptionBatchImportResult(
    IReadOnlyList<SubscriptionImportItemResult> Items,
    int ImportedCount,
    int DuplicateCount,
    int FailedCount);

public sealed record SubscriptionExportResult(string Text, int ExportedCount, int SkippedCount);

/// <summary>
/// Manages multi-account OAuth subscriptions for managed model providers (starting with ChatGPT / Codex):
/// browser PKCE &amp; deviceauth login, explicit local Codex &amp; batch credential import, per-account token
/// refresh, multi-account scheduling/failover, quota probing, and rate-limit reset credits.
/// </summary>
public interface IProviderSubscriptionService
{
    /// <summary>Resolves the effective Codex client version (<c>override ?? max(installed, 0.180.0)</c>).</summary>
    string ResolveCodexClientVersion(ModelProviderRecord? provider = null);

    IReadOnlyList<ProviderSubscriptionAccount> ListAccounts(string providerId);

    Task<bool> HasUsableOrEnabledAccountAsync(string providerId, CancellationToken cancellationToken = default);

    Task<ResolvedSubscriptionCredentials> ResolveCredentialsAsync(
        ModelProviderRecord provider,
        string? stickyKey = null,
        IReadOnlyCollection<string>? excludeAccountIds = null,
        string? pinnedAccountId = null,
        CancellationToken cancellationToken = default);

    Task<ResolvedSubscriptionCredentials> RefreshAfterUnauthorizedAsync(
        ModelProviderRecord provider,
        string accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks <paramref name="accountId"/> on cooldown (optional) and returns the next usable account id for failover.
    /// In <see cref="ProviderSubscriptionSwitchModes.Failover"/> mode, promotes the next account to current.
    /// </summary>
    Task<string?> FailOverAsync(
        string providerId,
        string accountId,
        DateTimeOffset? cooldownUntil,
        string reason,
        IReadOnlyCollection<string> triedAccountIds,
        CancellationToken cancellationToken = default);

    void SetSwitchMode(string providerId, string switchMode);
    void SetClientVersionOverride(string providerId, string? clientVersion);
    void ActivateAccount(string providerId, string accountId);
    void SetAccountEnabled(string providerId, string accountId, bool enabled);
    void RenameAccount(string providerId, string accountId, string displayName);
    void SetAccountProxy(string providerId, string accountId, string? httpProxy);
    void ReorderAccounts(string providerId, IReadOnlyList<string> orderedAccountIds);
    void ClearCooldown(string providerId, string accountId);

    Task RemoveAccountAsync(string providerId, string accountId, CancellationToken cancellationToken = default);
    Task RemoveAllSecretsForProviderAsync(string providerId, CancellationToken cancellationToken = default);

    Task<ProviderSubscriptionAccount> ForceRefreshAccountAsync(string providerId, string accountId, CancellationToken cancellationToken = default);

    /// <summary>Starts a local loopback PKCE login on port 1455 or 1457.</summary>
    SubscriptionBrowserLoginHandle StartBrowserLogin(
        string providerId,
        string? reloginAccountId = null,
        string? httpProxy = null,
        bool selectAccount = true);

    /// <summary>Starts an OpenAI <c>deviceauth</c> login (no local callback port required).</summary>
    Task<SubscriptionDeviceLoginHandle> StartDeviceLoginAsync(
        string providerId,
        string? reloginAccountId = null,
        string? httpProxy = null,
        CancellationToken cancellationToken = default);

    Task<SubscriptionDevicePollOutcome> PollDeviceLoginAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    void CancelDeviceLogin(string sessionId);

    /// <summary>Discovers local Codex CLI logins (<c>~/.codex</c> and Octopus-managed Codex account dirs) without importing them.</summary>
    IReadOnlyList<LocalCodexAccountCandidate> DiscoverLocalCodexAccounts(string providerId);

    /// <summary>Explicitly imports the selected local Codex <c>auth.json</c> files into the provider's account pool.</summary>
    Task<SubscriptionBatchImportResult> ImportLocalCodexAccountsAsync(
        string providerId,
        IReadOnlyList<string> authFilePaths,
        CancellationToken cancellationToken = default);

    /// <summary>Imports pasted <c>auth.json</c> objects or <c>refresh_token</c> lines (supports dry-run preview).</summary>
    Task<SubscriptionBatchImportResult> ImportCredentialsAsync(
        string providerId,
        string text,
        string? httpProxy = null,
        bool dryRun = false,
        CancellationToken cancellationToken = default);

    Task<SubscriptionExportResult> ExportCredentialsAsync(
        string providerId,
        CancellationToken cancellationToken = default);

    Task<ProviderSubscriptionAccount> RefreshQuotaAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default);

    Task<ProviderResetCreditsSnapshot?> ListResetCreditsAsync(
        string providerId,
        string accountId,
        CancellationToken cancellationToken = default);

    Task<ProviderSubscriptionAccount> ConsumeResetCreditAsync(
        string providerId,
        string accountId,
        string? creditId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Re-checks cooling accounts and lifts cooldown early when quota headroom is restored.</summary>
    Task<int> RecheckCoolingAccountsAsync(CancellationToken cancellationToken = default);
}
