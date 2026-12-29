using Octopus.Core.Agents;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>
/// Quota standing summary for one subscription account, used by quota-aware scheduling modes
/// (<see cref="ProviderSubscriptionSwitchModes.Smart"/>, <see cref="ProviderSubscriptionSwitchModes.Pace"/>,
/// <see cref="ProviderSubscriptionSwitchModes.Usage"/>).
/// </summary>
public sealed record AccountQuotaStanding(
    bool Known,
    double UsedPercent,
    int Band,
    DateTimeOffset? ResetsAtUtc,
    double? PacePerHour)
{
    public static AccountQuotaStanding Unknown { get; } = new(false, 0, 0, null, null);

    /// <summary>Snapshots older than this are treated as unknown so stale numbers never distort scheduling.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(6);

    public static AccountQuotaStanding Of(ProviderSubscriptionAccount account, DateTimeOffset now)
    {
        var snapshot = account.Quota;
        if (snapshot is null || now - snapshot.FetchedAtUtc > StaleAfter)
        {
            return Unknown;
        }

        // Ignore windows whose reset timestamp has already elapsed.
        var session = IsLiveWindow(snapshot.Session, now) ? snapshot.Session : null;
        var weekly = IsLiveWindow(snapshot.Weekly, now) ? snapshot.Weekly : null;
        if (session is null && weekly is null)
        {
            return Unknown;
        }

        // The most constrained active window decides the account's standing.
        var deciding = session is not null && weekly is not null
            ? (session.UsedPercent >= weekly.UsedPercent ? session : weekly)
            : (session ?? weekly)!;

        var used = Math.Clamp(deciding.UsedPercent, 0, 100);
        var band = used >= 98 ? 2 : used >= 90 ? 1 : 0;

        // Pace is computed against weekly allowance when present (else session): remaining % per hour until reset.
        double? pace = null;
        var paceWindow = weekly ?? session;
        if (paceWindow is { ResetsAtUtc: { } reset } && reset > now)
        {
            var hoursLeft = Math.Max(0.25, (reset - now).TotalHours);
            pace = Math.Max(0, 100 - Math.Clamp(paceWindow.UsedPercent, 0, 100)) / hoursLeft;
        }

        return new AccountQuotaStanding(true, used, band, deciding.ResetsAtUtc, pace);
    }

    private static bool IsLiveWindow(ProviderQuotaWindow? window, DateTimeOffset now) =>
        window is not null && (window.ResetsAtUtc is null || window.ResetsAtUtc > now);
}

/// <summary>
/// Multi-account scheduler for subscription providers: selects accounts according to
/// <see cref="ProviderSubscriptionSwitchModes"/>, tracks in-flight concurrency, and keeps conversations
/// sticky to one account while prompt cache remains valuable.
/// </summary>
public sealed class SubscriptionAccountScheduler(TimeProvider? timeProvider = null)
{
    public static readonly TimeSpan BindingTtl = TimeSpan.FromHours(1);
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(5);
    public const int MaxBindings = 4096;
    public const double PaceTolerance = 0.9;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _inflight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> _recent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Binding> _bindings = new(StringComparer.Ordinal);
    private DateTimeOffset _nextSweep;

    private sealed class Binding(string accountId, DateTimeOffset lastUsed)
    {
        public string AccountId { get; set; } = accountId;
        public DateTimeOffset LastUsed { get; set; } = lastUsed;
    }

    /// <summary>One request's active hold on a subscription account; disposing releases its in-flight slot.</summary>
    public sealed class Lease(SubscriptionAccountScheduler owner, string accountId, string reason) : IDisposable
    {
        private int _released;

        public string AccountId { get; } = accountId;
        public string Reason { get; } = reason;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(AccountId);
            }
        }
    }

    /// <summary>
    /// Selects an account for <see cref="ProviderSubscriptionSwitchModes.Manual"/> or
    /// <see cref="ProviderSubscriptionSwitchModes.Failover"/> (without using the balanced/quota scheduler).
    /// </summary>
    public static ProviderSubscriptionAccount? SelectSequential(
        IReadOnlyList<ProviderSubscriptionAccount> accounts,
        string? pinnedAccountId,
        DateTimeOffset now,
        IReadOnlyCollection<string>? exclude = null)
    {
        var ordered = OrderAccounts(accounts);
        var filtered = exclude is { Count: > 0 }
            ? ordered.Where(a => !exclude.Contains(a.Id)).ToList()
            : ordered;
        if (filtered.Count == 0)
        {
            return null;
        }

        return (pinnedAccountId is null ? null : filtered.FirstOrDefault(a => string.Equals(a.Id, pinnedAccountId, StringComparison.Ordinal) && a.IsUsable(now)))
            ?? filtered.FirstOrDefault(a => a.IsCurrent && a.IsUsable(now))
            ?? filtered.FirstOrDefault(a => a.IsUsable(now))
            ?? filtered.FirstOrDefault(a => a.Enabled && a.Status == SubscriptionAccountStatus.Active)
            ?? filtered.FirstOrDefault(a => a.Enabled);
    }

    /// <summary>
    /// Picks the next usable account and acquires an in-flight lease.
    /// Returns null when no usable account remains outside <paramref name="exclude"/>.
    /// </summary>
    public Lease? Pick(
        string providerId,
        IReadOnlyList<ProviderSubscriptionAccount> accounts,
        string switchMode,
        string? stickyKey = null,
        IReadOnlyCollection<string>? exclude = null,
        string? pinnedAccountId = null)
    {
        var now = _clock.GetUtcNow();
        var mode = ProviderSubscriptionSwitchModes.Normalize(switchMode);

        if (!ProviderSubscriptionSwitchModes.UsesScheduler(mode) || !string.IsNullOrWhiteSpace(pinnedAccountId))
        {
            var chosen = SelectSequential(accounts, pinnedAccountId, now, exclude);
            if (chosen is null || !chosen.IsUsable(now))
            {
                return null;
            }

            lock (_gate)
            {
                RecordPickLocked(chosen.Id, now);
            }

            return new Lease(this, chosen.Id, pinnedAccountId is not null ? "pinned" : "current");
        }

        var candidates = OrderAccounts(accounts)
            .Where(a => a.IsUsable(now) && exclude?.Contains(a.Id) != true)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        lock (_gate)
        {
            var bindingKey = string.IsNullOrWhiteSpace(stickyKey) ? null : $"{providerId}\n{stickyKey.Trim()}";
            Binding? binding = null;
            if (bindingKey is not null)
            {
                SweepBindingsLocked(now);
                if (_bindings.TryGetValue(bindingKey, out binding) && now - binding.LastUsed > BindingTtl)
                {
                    _bindings.Remove(bindingKey);
                    binding = null;
                }
            }

            var isQuotaMode = ProviderSubscriptionSwitchModes.IsQuotaAware(mode);
            var bound = binding is null ? null : candidates.FirstOrDefault(a => string.Equals(a.Id, binding.AccountId, StringComparison.Ordinal));
            if (bound is not null && isQuotaMode)
            {
                var standing = AccountQuotaStanding.Of(bound, now);
                // Drop sticky affinity if the bound account is nearly spent (>= 98%).
                if (standing.Known && standing.Band >= 2)
                {
                    bound = null;
                }
            }

            ProviderSubscriptionAccount chosen;
            string reason;
            if (bound is not null)
            {
                chosen = bound;
                reason = "affinity";
            }
            else if (isQuotaMode)
            {
                (chosen, reason) = PickQuotaAwareLocked(mode, candidates, now);
            }
            else
            {
                chosen = candidates
                    .OrderBy(a => _inflight.GetValueOrDefault(a.Id))
                    .ThenBy(a => RecentCountLocked(a.Id, now))
                    .ThenBy(a => a.SortOrder)
                    .ThenBy(a => a.CreatedAt)
                    .ThenBy(a => a.Id, StringComparer.Ordinal)
                    .First();
                reason = candidates.Count == 1 ? "only_one" : "balanced";
            }

            if (bindingKey is not null)
            {
                if (binding is null)
                {
                    _bindings[bindingKey] = new Binding(chosen.Id, now);
                }
                else
                {
                    binding.AccountId = chosen.Id;
                    binding.LastUsed = now;
                }
            }

            RecordPickLocked(chosen.Id, now);
            return new Lease(this, chosen.Id, reason);
        }
    }

    public int InFlight(string accountId)
    {
        lock (_gate)
        {
            return _inflight.GetValueOrDefault(accountId);
        }
    }

    public string? BoundAccount(string providerId, string stickyKey)
    {
        lock (_gate)
        {
            return _bindings.TryGetValue($"{providerId}\n{stickyKey.Trim()}", out var b) ? b.AccountId : null;
        }
    }

    private (ProviderSubscriptionAccount Account, string Reason) PickQuotaAwareLocked(
        string mode,
        List<ProviderSubscriptionAccount> candidates,
        DateTimeOffset now)
    {
        if (candidates.Count == 1)
        {
            return (candidates[0], "only_one");
        }

        var entries = candidates
            .Select((a, idx) => (Account: a, Standing: AccountQuotaStanding.Of(a, now), Recent: RecentCountLocked(a.Id, now), InFlight: _inflight.GetValueOrDefault(a.Id), Index: idx))
            .ToList();

        if (entries.All(static e => !e.Standing.Known))
        {
            var fallback = entries.OrderBy(static e => e.InFlight).ThenBy(static e => e.Recent).ThenBy(static e => e.Index).First();
            return (fallback.Account, "order");
        }

        var healthy = entries.Where(static e => e.Standing is { Known: true, Band: 0 }).ToList();
        if (healthy.Count > 0)
        {
            return mode switch
            {
                ProviderSubscriptionSwitchModes.Usage => (
                    healthy.OrderBy(static e => e.Standing.UsedPercent)
                        .ThenBy(static e => e.InFlight)
                        .ThenBy(static e => e.Recent)
                        .ThenBy(static e => e.Index)
                        .First().Account,
                    "least_used"),

                ProviderSubscriptionSwitchModes.Pace => PickByPace(healthy),

                // Smart: window renewing soonest (hour granularity), then least used.
                _ => (
                    healthy.OrderBy(static e => e.Standing.ResetsAtUtc is { } r ? r.UtcTicks / TimeSpan.TicksPerHour : long.MaxValue)
                        .ThenBy(static e => e.Standing.UsedPercent)
                        .ThenBy(static e => e.InFlight)
                        .ThenBy(static e => e.Recent)
                        .ThenBy(static e => e.Index)
                        .First().Account,
                    "soonest_reset"),
            };
        }

        var unknown = entries.Where(static e => !e.Standing.Known).ToList();
        if (unknown.Count > 0)
        {
            var picked = unknown.OrderBy(static e => e.InFlight).ThenBy(static e => e.Recent).ThenBy(static e => e.Index).First();
            return (picked.Account, "quota_unknown");
        }

        var nearLimit = entries.OrderBy(static e => e.Standing.Band)
            .ThenBy(static e => e.Standing.UsedPercent)
            .ThenBy(static e => e.InFlight)
            .ThenBy(static e => e.Index)
            .First();
        return (nearLimit.Account, "near_limit");
    }

    private static (ProviderSubscriptionAccount Account, string Reason) PickByPace(
        List<(ProviderSubscriptionAccount Account, AccountQuotaStanding Standing, int Recent, int InFlight, int Index)> healthy)
    {
        var withPace = healthy.Where(static e => e.Standing.PacePerHour is not null)
            .OrderByDescending(static e => e.Standing.PacePerHour!.Value)
            .ThenBy(static e => e.Index)
            .ToList();
        if (withPace.Count == 0)
        {
            var least = healthy.OrderBy(static e => e.Standing.UsedPercent).ThenBy(static e => e.Recent).ThenBy(static e => e.Index).First();
            return (least.Account, "least_used");
        }

        var lead = withPace[0].Standing.PacePerHour!.Value;
        var alike = withPace.TakeWhile(e => e.Standing.PacePerHour!.Value >= lead * PaceTolerance).ToList();
        var best = alike.OrderBy(static e => e.InFlight).ThenBy(static e => e.Recent).ThenBy(static e => e.Index).First();
        return (best.Account, "pace");
    }

    private static List<ProviderSubscriptionAccount> OrderAccounts(IReadOnlyList<ProviderSubscriptionAccount> accounts) =>
        accounts
            .OrderBy(static a => a.SortOrder)
            .ThenBy(static a => a.CreatedAt)
            .ThenBy(static a => a.Id, StringComparer.Ordinal)
            .ToList();

    private void RecordPickLocked(string accountId, DateTimeOffset now)
    {
        _inflight[accountId] = _inflight.GetValueOrDefault(accountId) + 1;
        if (!_recent.TryGetValue(accountId, out var queue))
        {
            queue = new Queue<DateTimeOffset>();
            _recent[accountId] = queue;
        }

        queue.Enqueue(now);
        RecentCountLocked(accountId, now);
    }

    private int RecentCountLocked(string accountId, DateTimeOffset now)
    {
        if (!_recent.TryGetValue(accountId, out var queue))
        {
            return 0;
        }

        while (queue.Count > 0 && now - queue.Peek() > RecentWindow)
        {
            queue.Dequeue();
        }

        return queue.Count;
    }

    private void Release(string accountId)
    {
        lock (_gate)
        {
            var left = _inflight.GetValueOrDefault(accountId) - 1;
            if (left > 0)
            {
                _inflight[accountId] = left;
            }
            else
            {
                _inflight.Remove(accountId);
            }
        }
    }

    private void SweepBindingsLocked(DateTimeOffset now)
    {
        if (_bindings.Count == 0)
        {
            return;
        }

        if (now >= _nextSweep)
        {
            _nextSweep = now + SweepInterval;
            var stale = new List<string>();
            foreach (var (key, binding) in _bindings)
            {
                if (now - binding.LastUsed > BindingTtl)
                {
                    stale.Add(key);
                }
            }

            foreach (var key in stale)
            {
                _bindings.Remove(key);
            }
        }

        if (_bindings.Count < MaxBindings)
        {
            return;
        }

        foreach (var key in _bindings.OrderBy(static kv => kv.Value.LastUsed).Take(_bindings.Count - MaxBindings + 1).Select(static kv => kv.Key).ToList())
        {
            _bindings.Remove(key);
        }
    }
}
