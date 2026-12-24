using Octopus.Remote.Relay;

namespace Octopus.Mobile.Teams;

/// <summary>
/// SQLite-free coordinator for Octopus Team spaces on mobile (<c>design/team/07</c> §2):
/// manages Personal/Team space switching, team hosts (cloud + self-hosted), colleague presence,
/// shared sessions, pending approvals &amp; budget requests, and push notification subscriptions.
/// </summary>
public sealed class MobileTeamCoordinator(
    Func<CancellationToken, Task<RelayEndpoint?>> endpointProvider,
    HttpClient? httpClient = null)
{
    public event EventHandler? Changed;

    public IReadOnlyList<TeamSummaryInfo> Teams { get; private set; } = [];
    public string? ActiveTeamId { get; private set; }
    public bool IsTeamSpace => !string.IsNullOrWhiteSpace(ActiveTeamId);
    public TeamSummaryInfo? ActiveTeam => string.IsNullOrWhiteSpace(ActiveTeamId)
        ? null
        : Teams.FirstOrDefault(t => string.Equals(t.Id, ActiveTeamId, StringComparison.Ordinal));

    public IReadOnlyList<TeamCloudMachineInfo> CloudMachines { get; private set; } = [];
    public IReadOnlyList<TeamSelfHostedHostInfo> SelfHostedHosts { get; private set; } = [];
    public IReadOnlyList<TeamPresenceInfo> Presence { get; private set; } = [];
    public IReadOnlyList<TeamSharedSessionInfo> SharedSessions { get; private set; } = [];
    public IReadOnlyList<TeamSessionApprovalInfo> PendingApprovals { get; private set; } = [];
    public IReadOnlyList<TeamBudgetRequestInfo> PendingBudgetRequests { get; private set; } = [];
    public string? LastError { get; private set; }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        LastError = null;
        var endpoint = await endpointProvider(cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            ClearAll();
            return;
        }

        try
        {
            Teams = await RelayTeamClient.ListTeamsAsync(endpoint, cancellationToken, httpClient).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ActiveTeamId)
                && Teams.All(t => !string.Equals(t.Id, ActiveTeamId, StringComparison.Ordinal)))
            {
                ActiveTeamId = null;
            }

            if (!string.IsNullOrWhiteSpace(ActiveTeamId))
            {
                await RefreshActiveTeamCoreAsync(endpoint, ActiveTeamId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ClearTeamData();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SelectTeamAsync(string? teamId, CancellationToken cancellationToken = default)
    {
        ActiveTeamId = string.IsNullOrWhiteSpace(teamId) ? null : teamId.Trim();
        if (ActiveTeamId is null)
        {
            ClearTeamData();
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var endpoint = await endpointProvider(cancellationToken).ConfigureAwait(false);
        if (endpoint is not null)
        {
            await RefreshActiveTeamCoreAsync(endpoint, ActiveTeamId, cancellationToken).ConfigureAwait(false);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> ResolveToolApprovalAsync(string approvalId, bool approve, string? note = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveTeamId)) return false;
        var endpoint = await endpointProvider(cancellationToken).ConfigureAwait(false);
        if (endpoint is null) return false;

        await RelayTeamClient.ResolveApprovalAsync(endpoint, ActiveTeamId, approvalId, approve, note, cancellationToken, httpClient).ConfigureAwait(false);
        await RefreshActiveTeamCoreAsync(endpoint, ActiveTeamId, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<bool> ReviewBudgetRequestAsync(string requestId, bool approve, long? approvedMicros = null, string? note = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveTeamId)) return false;
        var endpoint = await endpointProvider(cancellationToken).ConfigureAwait(false);
        if (endpoint is null) return false;

        await RelayTeamClient.ReviewBudgetRequestAsync(endpoint, ActiveTeamId, requestId, approve, approvedMicros, note, cancellationToken, httpClient).ConfigureAwait(false);
        await RefreshActiveTeamCoreAsync(endpoint, ActiveTeamId, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<bool> RegisterPushTokenAsync(string deviceId, string platform, string pushToken, CancellationToken cancellationToken = default)
    {
        var endpoint = await endpointProvider(cancellationToken).ConfigureAwait(false);
        if (endpoint is null) return false;

        await RelayTeamClient.UpsertPushSubscriptionAsync(endpoint, deviceId, platform, pushToken, cancellationToken: cancellationToken, httpClient: httpClient).ConfigureAwait(false);
        return true;
    }

    private async Task RefreshActiveTeamCoreAsync(RelayEndpoint endpoint, string teamId, CancellationToken ct)
    {
        var cloudTask = SafeAsync(() => RelayTeamClient.ListCloudMachinesAsync(endpoint, teamId, ct, httpClient), []);
        var selfTask = SafeAsync(() => RelayTeamClient.ListSelfHostedHostsAsync(endpoint, teamId, ct, httpClient), []);
        var presenceTask = SafeAsync(() => RelayTeamClient.ListPresenceAsync(endpoint, teamId, ct, httpClient), []);
        var sessionsTask = SafeAsync(() => RelayTeamClient.ListSharedSessionsAsync(endpoint, teamId, null, ct, httpClient), []);
        var approvalsTask = SafeAsync(() => RelayTeamClient.ListApprovalsAsync(endpoint, teamId, "pending", ct, httpClient), []);
        var budgetsTask = SafeAsync(() => RelayTeamClient.ListBudgetRequestsAsync(endpoint, teamId, "pending", ct, httpClient), []);

        await Task.WhenAll(cloudTask, selfTask, presenceTask, sessionsTask, approvalsTask, budgetsTask).ConfigureAwait(false);

        CloudMachines = cloudTask.Result;
        SelfHostedHosts = selfTask.Result;
        Presence = presenceTask.Result;
        SharedSessions = sessionsTask.Result;
        PendingApprovals = approvalsTask.Result;
        PendingBudgetRequests = budgetsTask.Result;
    }

    private void ClearAll()
    {
        Teams = [];
        ActiveTeamId = null;
        ClearTeamData();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ClearTeamData()
    {
        CloudMachines = [];
        SelfHostedHosts = [];
        Presence = [];
        SharedSessions = [];
        PendingApprovals = [];
        PendingBudgetRequests = [];
    }

    private static async Task<IReadOnlyList<T>> SafeAsync<T>(Func<Task<IReadOnlyList<T>>> call, IReadOnlyList<T> fallback)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch
        {
            return fallback;
        }
    }
}
