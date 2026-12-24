using System.Collections.ObjectModel;
using AwA.Arc;
using AwAUI.Svg;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Teams;

/// <summary>A space to choose: the personal one, or a team.</summary>
public sealed class TeamSpaceRowViewModel(MobileTeamSpace? team, bool isActive)
{
    public string? TeamId => team?.Id;
    public string Name => team?.Name ?? MobileLangResources.Get(MobileLangResourceKind.TeamsPersonalSpaceTitle);
    public SvgDocument Icon => team is null ? ArcIcons.User : ArcIcons.Users;
    public bool IsActive => isActive;
    public string Subtitle
    {
        get
        {
            if (team is null) return MobileLangResources.Get(MobileLangResourceKind.TeamsPersonalSpaceHint);
            var summary = MobileLangResources.Format(MobileLangResourceKind.TeamsSpaceSummaryFormat, TeamTexts.Role(team.Role), team.MemberCount, team.MachineCount);
            return string.IsNullOrWhiteSpace(team.Plan) ? summary : summary + " · " + team.Plan;
        }
    }
}

/// <summary>A computer of the chosen team.</summary>
public sealed class TeamMachineRowViewModel(MobileTeamMachine machine)
{
    public MobileTeamMachine Machine => machine;
    public string Name => machine.Name;
    public bool IsOnline => machine.IsOnline;
    public SvgDocument Icon => machine.Kind == MobileTeamMachineKind.Cloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string StatusText => MobileLangResources.Get(machine.IsOnline ? MobileLangResourceKind.HostsOnline : MobileLangResourceKind.LinkOffline);
    public string Subtitle => string.Join(" · ", new[]
    {
        MobileLangResources.Get(machine.Kind == MobileTeamMachineKind.Cloud
            ? MobileLangResourceKind.TeamsMachineKindCloud
            : MobileLangResourceKind.TeamsMachineKindSelfHosted),
        machine.RegionOrOs,
        string.IsNullOrWhiteSpace(machine.AccessLevel)
            ? null
            : MobileLangResources.Format(MobileLangResourceKind.TeamsMachineAccessFormat, TeamTexts.Access(machine.AccessLevel)),
    }.Where(part => !string.IsNullOrWhiteSpace(part)));
}

/// <summary>A session someone of the chosen team shares.</summary>
public sealed class TeamSessionRowViewModel(MobileTeamSession session)
{
    public MobileTeamSession Session => session;
    public string Title => session.Title;
    public bool HasPending => session.PendingApprovalCount > 0;
    public string PendingText => MobileLangResources.Format(MobileLangResourceKind.TeamsSessionPendingFormat, session.PendingApprovalCount);
    public string Subtitle => string.Join(" · ",
        string.IsNullOrWhiteSpace(session.ProjectName) ? MobileLangResources.Get(MobileLangResourceKind.TeamsSessionWorkspaceFallback) : session.ProjectName,
        string.IsNullOrWhiteSpace(session.AgentId) ? MobileLangResources.Get(MobileLangResourceKind.TeamsSessionAgentFallback) : session.AgentId,
        TeamTexts.SessionStatus(session.Status));
}

/// <summary>The team spaces of the account: which one is chosen, its computers, and the sessions shared in it.</summary>
public sealed partial class TeamsViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly CancellationTokenSource _life = new();
    private int _load;
    private bool _disposed;

    public TeamsViewModel(IRemoteWorkspace workspace, IAccountSession account, INavigator navigator)
    {
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        if (IsSignedIn) LoadAsync().SafeFireAndForget("TEAMS");
    }

    public ObservableCollection<TeamSpaceRowViewModel> Spaces { get; } = [];
    public ObservableCollection<TeamMachineRowViewModel> Machines { get; } = [];
    public ObservableCollection<TeamSessionRowViewModel> Sessions { get; } = [];

    public bool IsSignedIn => _account.IsSignedIn;
    public bool IsSignedOut => !IsSignedIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoadingPlaceholder), nameof(HasNoMachines))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    /// <summary>The computer that is being opened.</summary>
    [ObservableProperty]
    public partial string? OpeningMachineId { get; private set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool ShowLoadingPlaceholder => IsLoading && Spaces.Count == 0;
    public bool HasSpaces => Spaces.Count > 0;
    public bool IsTeamChosen => _workspace.ActiveTeamId is not null;
    public bool HasMachines => Machines.Count > 0;
    public bool HasNoMachines => IsTeamChosen && !IsLoading && !HasError && Machines.Count == 0;
    public bool HasSessions => Sessions.Count > 0;
    public string MachinesHeader => MobileLangResources.Format(
        MobileLangResourceKind.TeamsMachinesSectionFormat,
        _workspace.Teams.FirstOrDefault(team => team.Id == _workspace.ActiveTeamId)?.Name ?? MobileLangResources.Get(MobileLangResourceKind.TeamsDefaultTeamName),
        Machines.Count);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _life.Cancel();
        _life.Dispose();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void SignIn() => _navigator.ShowSignIn();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private async Task ChooseSpaceAsync(TeamSpaceRowViewModel space)
    {
        if (space.IsActive) return;
        _workspace.SetActiveTeam(space.TeamId);
        Machines.Clear();
        Sessions.Clear();
        ShowSpaces();
        await LoadAsync(listTeams: false);
    }

    [RelayCommand]
    private Task OpenMachineAsync(TeamMachineRowViewModel row) => OpenAsync(row.Machine);

    [RelayCommand]
    private async Task OpenSessionAsync(TeamSessionRowViewModel row)
    {
        var session = row.Session;
        if (Machines.FirstOrDefault(m => m.Machine.Id == session.HostId || m.Machine.DeviceId == session.HostDeviceId) is not { } machine)
        {
            _navigator.ShowDashboard(HostsViewModel.TabActivity);
            return;
        }
        await OpenAsync(machine.Machine, session.SessionId);
    }

    // To the session itself when the computer lists it, else to the computer. One this phone is not on yet asks first.
    private async Task OpenAsync(MobileTeamMachine machine, string? sessionId = null)
    {
        if (OpeningMachineId is not null) return;
        OpeningMachineId = machine.Id;
        ErrorText = null;
        try
        {
            var host = await _workspace.OpenTeamMachineAsync(machine, _life.Token);
            if (host is null || _disposed) return;
            if (!host.IsPaired)
            {
                if (host.AcceptsPassword) _navigator.ShowAccessPassword(host);
                else if (machine.IsOnline) _navigator.ShowPairing(host);
                else ErrorText = MobileLangResources.Format(MobileLangResourceKind.NotificationHostOffline, host.Name);
                return;
            }
            var session = sessionId is null ? null : host.Projects.SelectMany(project => project.Sessions).FirstOrDefault(s => s.Id == sessionId);
            if (session is not null) _navigator.ShowSession(session);
            else _navigator.ShowHost(host);
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or Octopus.Remote.Security.HandshakeException)
        {
            ErrorText = e.Message;
        }
        finally
        {
            OpeningMachineId = null;
        }
    }

    private async Task LoadAsync(bool listTeams = true)
    {
        var load = ++_load;
        IsLoading = true;
        ErrorText = null;
        try
        {
            if (listTeams) await _workspace.ListTeamsAsync(_life.Token);
            if (load != _load || _disposed) return;
            // Someone who opens this page is after a team: the first one is shown until another is chosen.
            if (listTeams && Spaces.Count == 0 && _workspace.ActiveTeamId is null && _workspace.Teams.Count > 0) _workspace.SetActiveTeam(_workspace.Teams[0].Id);
            ShowSpaces();
            if (_workspace.ActiveTeamId is not { } teamId) return;
            var machinesTask = _workspace.ListTeamMachinesAsync(teamId, _life.Token);
            var sessionsTask = _workspace.ListTeamSessionsAsync(teamId, _life.Token);
            await Task.WhenAll(machinesTask, sessionsTask);
            if (load != _load || _disposed) return;
            Replace(Machines, (await machinesTask).Select(machine => new TeamMachineRowViewModel(machine)));
            Replace(Sessions, (await sessionsTask).Select(session => new TeamSessionRowViewModel(session)));
            ShowSpaces();
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            if (load == _load) ErrorText = e.Message;
        }
        finally
        {
            if (load == _load) IsLoading = false;
        }
    }

    private void ShowSpaces()
    {
        var active = _workspace.ActiveTeamId;
        Replace(Spaces,
        [
            new TeamSpaceRowViewModel(null, active is null),
            .. _workspace.Teams.Select(team => new TeamSpaceRowViewModel(team, team.Id == active)),
        ]);
        OnPropertyChanged(string.Empty);
    }

    private static void Replace<T>(ObservableCollection<T> rows, IEnumerable<T> next)
    {
        rows.Clear();
        foreach (var row in next) rows.Add(row);
    }
}

/// <summary>How the service's words for roles, access and states read in the app; an unknown one is shown as it is.</summary>
public static class TeamTexts
{
    public static string Role(string? role) => Known(role, role?.Trim().ToLowerInvariant() switch
    {
        null or "" or "member" => MobileLangResourceKind.TeamsRoleMember,
        "owner" => MobileLangResourceKind.TeamsRoleOwner,
        "admin" => MobileLangResourceKind.TeamsRoleAdmin,
        "lead" => MobileLangResourceKind.TeamsRoleLead,
        "viewer" => MobileLangResourceKind.TeamsRoleViewer,
        "billing_admin" or "billing-admin" or "billingadmin" => MobileLangResourceKind.TeamsRoleBillingAdmin,
        _ => null,
    });

    public static string Access(string? level) => Known(level, level?.Trim().ToLowerInvariant() switch
    {
        null or "" or "none" => MobileLangResourceKind.TeamsAccessNone,
        "maintainer" or "full" or "admin" or "owner" => MobileLangResourceKind.TeamsAccessMaintainer,
        "operator" or "write" or "use" => MobileLangResourceKind.TeamsAccessOperator,
        "viewer" or "read" or "readonly" or "read_only" or "read-only" => MobileLangResourceKind.TeamsAccessViewer,
        "deny" or "denied" => MobileLangResourceKind.TeamsAccessDenied,
        _ => null,
    });

    public static string SessionStatus(string? status) => Known(status, status?.Trim().ToLowerInvariant() switch
    {
        null or "" or "active" => MobileLangResourceKind.TeamsSessionStatusActive,
        "running" or "working" => MobileLangResourceKind.TeamsSessionStatusRunning,
        "idle" => MobileLangResourceKind.TeamsSessionStatusIdle,
        "waiting" or "pending" => MobileLangResourceKind.TeamsSessionStatusWaiting,
        "closed" or "ended" or "stopped" => MobileLangResourceKind.TeamsSessionStatusClosed,
        "error" or "failed" => MobileLangResourceKind.TeamsSessionStatusError,
        _ => null,
    });

    private static string Known(string? raw, MobileLangResourceKind? text) => text is { } kind ? MobileLangResources.Get(kind) : raw!.Trim();
}
