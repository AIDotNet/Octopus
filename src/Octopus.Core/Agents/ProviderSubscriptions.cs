using System.Text.Json.Serialization;

namespace Octopus.Core.Agents;

/// <summary>Authentication scheme used by a managed <see cref="ModelProviderRecord"/>.</summary>
public enum ProviderAuthKind
{
    /// <summary>Static API key stored in <c>ISecretStore</c> (or keyless local server).</summary>
    ApiKey,

    /// <summary>OAuth subscription backed by one or more managed accounts with token refresh and scheduling.</summary>
    OAuthSubscription,
}

/// <summary>Lifecycle state of a single subscription account's OAuth grant.</summary>
public enum SubscriptionAccountStatus
{
    /// <summary>Grant is active and usable for inference or token refresh.</summary>
    Active,

    /// <summary>Refresh failed with a non-revocation OAuth error; re-login is recommended.</summary>
    Expired,

    /// <summary>Upstream permanently rejected the grant (<c>invalid_grant</c>); re-login is required.</summary>
    Revoked,
}

/// <summary>Well-known subscription families supported by <see cref="ProviderSubscriptionConfig.Kind"/>.</summary>
public static class ProviderSubscriptionKinds
{
    public const string OpenAICodex = "openai-codex";

    public static bool IsOpenAICodex(string? kind) =>
        !string.IsNullOrWhiteSpace(kind)
        && (string.Equals(kind.Trim(), OpenAICodex, StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind.Trim(), "openai-subscription", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Account selection and failover strategies for multi-account subscription providers.</summary>
public static class ProviderSubscriptionSwitchModes
{
    /// <summary>Always uses the current account until the user switches manually.</summary>
    public const string Manual = "manual";

    /// <summary>Uses the current account; on 429/401/403 cools it down and promotes the next usable account.</summary>
    public const string Failover = "failover";

    /// <summary>Spreads new conversations across usable accounts (fewest in-flight first) with sticky session affinity.</summary>
    public const string Balanced = "balanced";

    /// <summary>Quota-aware: prefers the usable account whose quota window resets soonest.</summary>
    public const string Smart = "smart";

    /// <summary>Quota-aware: prefers the usable account with the most remaining allowance per hour until reset.</summary>
    public const string Pace = "pace";

    /// <summary>Quota-aware: prefers the usable account with the lowest utilization percentage.</summary>
    public const string Usage = "usage";

    public static readonly IReadOnlyList<string> All = [Manual, Failover, Balanced, Smart, Pace, Usage];

    public static bool IsQuotaAware(string? mode) => mode is Smart or Pace or Usage;

    public static bool UsesScheduler(string? mode) => mode is Balanced or Smart or Pace or Usage;

    public static bool SupportsFailover(string? mode) => mode is Failover or Balanced or Smart or Pace or Usage;

    public static string Normalize(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return Failover;
        }

        var trimmed = mode.Trim().ToLowerInvariant();
        foreach (var candidate in All)
        {
            if (string.Equals(candidate, trimmed, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return Failover;
    }
}

/// <summary>Origin tags for how a subscription account was added.</summary>
public static class ProviderSubscriptionSources
{
    public const string Login = "login";
    public const string DeviceAuth = "device_auth";
    public const string Local = "local";
    public const string Token = "token";
    public const string Batch = "batch";
}

/// <summary>One rate-limit quota window (for example 5-hour session window or 7-day weekly window).</summary>
public sealed class ProviderQuotaWindow
{
    public double UsedPercent { get; set; }
    public DateTimeOffset? ResetsAtUtc { get; set; }
    public int? WindowMinutes { get; set; }

    public ProviderQuotaWindow Clone() => new()
    {
        UsedPercent = UsedPercent,
        ResetsAtUtc = ResetsAtUtc,
        WindowMinutes = WindowMinutes,
    };
}

/// <summary>Cached non-secret quota snapshot for a subscription account.</summary>
public sealed class ProviderQuotaSnapshot
{
    public DateTimeOffset FetchedAtUtc { get; set; }
    public ProviderQuotaWindow? Session { get; set; }
    public ProviderQuotaWindow? Weekly { get; set; }
    public string? PlanLabel { get; set; }
    public DateTimeOffset? LastFailureAtUtc { get; set; }
    public int ConsecutiveFailures { get; set; }
    public string? LastFailureError { get; set; }

    public ProviderQuotaSnapshot Clone() => new()
    {
        FetchedAtUtc = FetchedAtUtc,
        Session = Session?.Clone(),
        Weekly = Weekly?.Clone(),
        PlanLabel = PlanLabel,
        LastFailureAtUtc = LastFailureAtUtc,
        ConsecutiveFailures = ConsecutiveFailures,
        LastFailureError = LastFailureError,
    };
}

/// <summary>One Codex rate-limit reset credit returned by <c>/wham/rate-limit-reset-credits</c>.</summary>
public sealed class ProviderResetCreditItem
{
    public string Id { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public DateTimeOffset? RedeemedAtUtc { get; set; }

    public ProviderResetCreditItem Clone() => new()
    {
        Id = Id,
        Status = Status,
        ExpiresAtUtc = ExpiresAtUtc,
        RedeemedAtUtc = RedeemedAtUtc,
    };
}

/// <summary>Cached non-secret reset-credit inventory for a Codex subscription account.</summary>
public sealed class ProviderResetCreditsSnapshot
{
    public DateTimeOffset FetchedAtUtc { get; set; }
    public int AvailableCount { get; set; }
    public List<ProviderResetCreditItem> Credits { get; set; } = [];

    public ProviderResetCreditsSnapshot Clone() => new()
    {
        FetchedAtUtc = FetchedAtUtc,
        AvailableCount = AvailableCount,
        Credits = [.. Credits.Select(static c => c.Clone())],
    };
}

/// <summary>
/// Non-secret metadata for one subscription account stored under <see cref="ProviderSubscriptionConfig.Accounts"/>.
/// OAuth tokens live exclusively in <c>ISecretStore</c>.
/// </summary>
public sealed class ProviderSubscriptionAccount
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Email { get; set; }
    public string? Plan { get; set; }

    /// <summary>Upstream workspace/account identifier extracted from JWT claims (e.g. <c>chatgpt_account_id</c>).</summary>
    public string? UpstreamAccountId { get; set; }

    public SubscriptionAccountStatus Status { get; set; } = SubscriptionAccountStatus.Active;
    public bool Enabled { get; set; } = true;
    public bool IsCurrent { get; set; }
    public int SortOrder { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public DateTimeOffset? LastRefreshAtUtc { get; set; }
    public DateTimeOffset? CooldownUntilUtc { get; set; }

    /// <summary>
    /// Last error or cooldown reason. Auth rejections start with <c>"401 "</c> or <c>"403 "</c> so quota recovery
    /// does not mistake them for a rate-limit cooldown.
    /// </summary>
    public string? LastError { get; set; }

    public string? Source { get; set; }
    public string? HttpProxy { get; set; }
    public ProviderQuotaSnapshot? Quota { get; set; }
    public ProviderResetCreditsSnapshot? ResetCredits { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool IsAuthCooldown =>
        LastError is { } reason
        && (reason.StartsWith("401 ", StringComparison.Ordinal) || reason.StartsWith("403 ", StringComparison.Ordinal));

    public bool IsCooling(DateTimeOffset now) => CooldownUntilUtc > now;

    public bool IsUsable(DateTimeOffset now) =>
        Enabled && Status == SubscriptionAccountStatus.Active && !IsCooling(now);

    public ProviderSubscriptionAccount Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Email = Email,
        Plan = Plan,
        UpstreamAccountId = UpstreamAccountId,
        Status = Status,
        Enabled = Enabled,
        IsCurrent = IsCurrent,
        SortOrder = SortOrder,
        ExpiresAtUtc = ExpiresAtUtc,
        LastRefreshAtUtc = LastRefreshAtUtc,
        CooldownUntilUtc = CooldownUntilUtc,
        LastError = LastError,
        Source = Source,
        HttpProxy = HttpProxy,
        Quota = Quota?.Clone(),
        ResetCredits = ResetCredits?.Clone(),
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}

/// <summary>Subscription-specific configuration and multi-account pool metadata for a <see cref="ModelProviderRecord"/>.</summary>
public sealed class ProviderSubscriptionConfig
{
    public string Kind { get; set; } = ProviderSubscriptionKinds.OpenAICodex;
    public string SwitchMode { get; set; } = ProviderSubscriptionSwitchModes.Failover;
    public string? ClientVersionOverride { get; set; }
    public List<ProviderSubscriptionAccount> Accounts { get; set; } = [];

    public ProviderSubscriptionConfig Clone() => new()
    {
        Kind = Kind,
        SwitchMode = SwitchMode,
        ClientVersionOverride = ClientVersionOverride,
        Accounts = [.. Accounts.Select(static a => a.Clone())],
    };
}
