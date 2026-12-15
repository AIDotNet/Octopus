using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Teams;

public enum TeamInboxItemKind
{
    ToolApproval,
    BudgetRequest,
}

public sealed partial class TeamInboxItemViewModel(
    string id,
    TeamInboxItemKind kind,
    string title,
    string subtitle,
    string riskLevel,
    DateTimeOffset createdAt,
    Func<string, bool, Task> resolve) : ObservableObject
{
    public string Id { get; } = id;
    public TeamInboxItemKind Kind { get; } = kind;
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    public string RiskLevel { get; } = riskLevel;
    public DateTimeOffset CreatedAt { get; } = createdAt;
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    [RelayCommand]
    private async Task ApproveAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await resolve(Id, true); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DenyAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await resolve(Id, false); }
        finally { IsBusy = false; }
    }
}

/// <summary>
/// Mobile Team Approval Inbox &amp; Space overview view model (<c>design/team/07</c> §2.2).
/// Aggregates pending colleague Tool Call approvals and budget quota requests for one-tap mobile review.
/// </summary>
public sealed partial class TeamInboxViewModel : ObservableObject, IDisposable
{
    private readonly MobileTeamCoordinator _coordinator;
    private bool _disposed;

    public TeamInboxViewModel(MobileTeamCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _coordinator.Changed += OnCoordinatorChanged;
        Rebuild();
    }

    public ObservableCollection<TeamInboxItemViewModel> PendingItems { get; } = [];
    public ObservableCollection<TeamSharedSessionInfo> SharedSessions { get; } = [];
    public ObservableCollection<TeamPresenceInfo> OnlineMembers { get; } = [];

    [ObservableProperty] public partial bool IsTeamSpace { get; private set; }
    [ObservableProperty] public partial string ActiveTeamName { get; private set; } = "";
    [ObservableProperty] public partial int PendingCount { get; private set; }
    [ObservableProperty] public partial int OnlineCount { get; private set; }
    [ObservableProperty] public partial int TotalHostsCount { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await _coordinator.RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task SelectTeamAsync(string? teamId) => _coordinator.SelectTeamAsync(teamId);

    private void OnCoordinatorChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        IsTeamSpace = _coordinator.IsTeamSpace;
        ActiveTeamName = _coordinator.ActiveTeam?.Name ?? "";
        ErrorText = _coordinator.LastError;
        TotalHostsCount = _coordinator.CloudMachines.Count + _coordinator.SelfHostedHosts.Count;

        PendingItems.Clear();
        foreach (var approval in _coordinator.PendingApprovals)
        {
            PendingItems.Add(new TeamInboxItemViewModel(
                approval.Id,
                TeamInboxItemKind.ToolApproval,
                $"{approval.ToolName}: {approval.Summary}",
                $"Requested by {approval.RequestedByAccountId}",
                approval.RiskLevel,
                approval.CreatedAt,
                (id, ok) => _coordinator.ResolveToolApprovalAsync(id, ok)));
        }

        foreach (var budget in _coordinator.PendingBudgetRequests)
        {
            var usd = budget.RequestedMicros / 1_000_000.0;
            PendingItems.Add(new TeamInboxItemViewModel(
                budget.Id,
                TeamInboxItemKind.BudgetRequest,
                $"+${usd:F2} ({budget.PeriodKind}) budget request",
                budget.Reason,
                "medium",
                budget.CreatedAt,
                (id, ok) => _coordinator.ReviewBudgetRequestAsync(id, ok)));
        }

        SharedSessions.Clear();
        foreach (var s in _coordinator.SharedSessions)
        {
            SharedSessions.Add(s);
        }

        OnlineMembers.Clear();
        foreach (var p in _coordinator.Presence)
        {
            OnlineMembers.Add(p);
        }

        PendingCount = PendingItems.Count;
        OnlineCount = OnlineMembers.Count;
    }

    public void Dispose()
    {
        _disposed = true;
        _coordinator.Changed -= OnCoordinatorChanged;
    }
}
