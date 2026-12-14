using Octopus.Remote.Relay;

namespace Octopus.App.Remote;

public sealed partial class TeamSyncService
{
    public IReadOnlyList<TeamSelfHostedHostInfo> SelfHostedHosts { get; private set; } = [];
    public IReadOnlyList<TeamPresenceInfo> OnlinePresence { get; private set; } = [];
    public IReadOnlyList<TeamSharedSessionInfo> SharedSessions { get; private set; } = [];
    public IReadOnlyList<TeamSessionApprovalInfo> PendingApprovals { get; private set; } = [];
    public IReadOnlyList<TeamBudgetRequestInfo> PendingBudgetRequests { get; private set; } = [];

    /// <summary>
    /// Refreshes M1.5/M2 team collaboration telemetry (self-hosted hosts, colleague presence,
    /// shared sessions, pending tool approvals, and budget requests) for the active team space.
    /// </summary>
    public async Task RefreshCollaborationStateAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ActiveTeamId) || _relay is null)
        {
            return;
        }

        var teamId = ActiveTeamId;
        try
        {
            var endpoint = await _relay.GetAsync(fresh: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (endpoint is null) return;

            var hostsTask = SafeFetchAsync(() => RelayTeamClient.ListSelfHostedHostsAsync(endpoint, teamId, cancellationToken), []);
            var presenceTask = SafeFetchAsync(() => RelayTeamClient.ListPresenceAsync(endpoint, teamId, cancellationToken), []);
            var sessionsTask = SafeFetchAsync(() => RelayTeamClient.ListSharedSessionsAsync(endpoint, teamId, null, cancellationToken), []);
            var approvalsTask = SafeFetchAsync(() => RelayTeamClient.ListApprovalsAsync(endpoint, teamId, "pending", cancellationToken), []);
            var budgetsTask = SafeFetchAsync(() => RelayTeamClient.ListBudgetRequestsAsync(endpoint, teamId, "pending", cancellationToken), []);

            await Task.WhenAll(hostsTask, presenceTask, sessionsTask, approvalsTask, budgetsTask).ConfigureAwait(false);

            if (!string.Equals(ActiveTeamId, teamId, StringComparison.Ordinal)) return;

            SelfHostedHosts = hostsTask.Result;
            OnlinePresence = presenceTask.Result;
            SharedSessions = sessionsTask.Result;
            PendingApprovals = approvalsTask.Result;
            PendingBudgetRequests = budgetsTask.Result;
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation
        }
        catch
        {
            // Best-effort secondary telemetry refresh; never breaks primary team sync.
        }
    }

    public async Task<bool> ResolveApprovalAsync(string approvalId, bool approve, string? note = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ActiveTeamId) || _relay is null) return false;
        var endpoint = await _relay.GetAsync(fresh: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null) return false;

        await RelayTeamClient.ResolveApprovalAsync(endpoint, ActiveTeamId, approvalId, approve, note, cancellationToken).ConfigureAwait(false);
        await RefreshCollaborationStateAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> ReviewBudgetRequestAsync(string requestId, bool approve, long? approvedMicros = null, string? note = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ActiveTeamId) || _relay is null) return false;
        var endpoint = await _relay.GetAsync(fresh: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null) return false;

        await RelayTeamClient.ReviewBudgetRequestAsync(endpoint, ActiveTeamId, requestId, approve, approvedMicros, note, cancellationToken).ConfigureAwait(false);
        await RefreshCollaborationStateAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<TeamBudgetRequestInfo?> SubmitBudgetRequestAsync(string periodKind, long requestedMicros, string reason, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ActiveTeamId) || _relay is null) return null;
        var endpoint = await _relay.GetAsync(fresh: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null) return null;

        var created = await RelayTeamClient.SubmitBudgetRequestAsync(endpoint, ActiveTeamId, periodKind, requestedMicros, reason, cancellationToken).ConfigureAwait(false);
        await RefreshCollaborationStateAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }

    public async Task PublishPresenceAsync(
        string status = "online",
        string? activeHostId = null,
        string? activeHostName = null,
        string? activeSessionId = null,
        string? activeAgentId = null,
        string? activeProjectName = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ActiveTeamId) || _relay is null) return;
        try
        {
            var endpoint = await _relay.GetAsync(fresh: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (endpoint is null) return;

            await RelayTeamClient.UpdatePresenceAsync(
                endpoint, ActiveTeamId, status, activeHostId, activeHostName, activeSessionId, activeAgentId, activeProjectName, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Presence heartbeat is best-effort.
        }
    }

    private static async Task<IReadOnlyList<T>> SafeFetchAsync<T>(Func<Task<IReadOnlyList<T>>> fetch, IReadOnlyList<T> fallback)
    {
        try
        {
            return await fetch().ConfigureAwait(false);
        }
        catch
        {
            return fallback;
        }
    }
}
