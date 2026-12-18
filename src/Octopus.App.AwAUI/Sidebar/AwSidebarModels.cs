using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.Core.Projects;
using Octopus.Core.Settings;

namespace Octopus.App.AwAUI.Sidebar;

public enum AwDeviceKind
{
    Local,
    Remote,
    Cloud,
    Ssh,
}

public enum AwDeviceConnectionStatus
{
    Online,
    Connecting,
    Offline,
    SshReady,
}

public enum AwSessionActivity
{
    Idle,
    Working,
    Waiting,
    Done,
    Error,
}

public enum AwSubagentStatus
{
    Running,
    Done,
    Failed,
    Interrupted,
}

public sealed record AwDeviceEntry(
    string Id,
    string Name,
    string Subtitle,
    AwDeviceKind Kind,
    AwDeviceConnectionStatus Status,
    string BackgroundHex = "#3B82F6",
    string? PixelIconId = null,
    int ProjectCount = 0,
    int WaitingCount = 0,
    bool IsWorking = false)
{
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim()[..1].ToUpperInvariant();

    public PixelIcon? Pixel => string.IsNullOrWhiteSpace(PixelIconId)
        ? null
        : PixelIcons.All.FirstOrDefault(p => string.Equals(p.Id, PixelIconId, StringComparison.OrdinalIgnoreCase));

    public string StatusText => Status switch
    {
        AwDeviceConnectionStatus.Online => "Online",
        AwDeviceConnectionStatus.Connecting => "Connecting",
        AwDeviceConnectionStatus.SshReady => "SSH",
        _ => "Offline",
    };
}

public sealed record AwSubagentItem(
    string Id,
    string Type,
    string Title,
    string Detail,
    AwSubagentStatus Status,
    int ToolCalls = 0,
    string Elapsed = "0s");

public sealed record AwSessionRowItem(
    string Id,
    string ProjectId,
    string Title,
    ProjectItemKind Kind,
    string? AgentId = null,
    string? WorkspaceId = null,
    AwSessionActivity Activity = AwSessionActivity.Idle,
    bool IsPinned = false,
    bool IsDetached = false,
    string? HostBadge = null,
    bool IsCloudHost = false,
    string? BranchLabel = null,
    string? OriginText = null,
    string? SyncStatusText = null,
    string? ModelName = null,
    IReadOnlyList<AwSubagentItem>? Subagents = null,
    IReadOnlyList<AwSessionRowItem>? SpawnedChildren = null);

public sealed record AwWorkspaceGroupItem(
    string Id,
    string DisplayName,
    bool IsDefault,
    bool IsPinned = false,
    string? TaskKey = null,
    string? DeviceName = null,
    bool IsDeviceCloud = false,
    string? OriginBadge = null,
    string? SyncBadge = null,
    string? SandboxBadge = null,
    bool IsExpanded = true,
    IReadOnlyList<AwSessionRowItem>? Items = null,
    int DirtyCount = 0);

public sealed record AwProjectChipItem(
    string Id,
    string Name,
    string Path,
    string DeviceId = "local",
    string BackgroundHex = "#4F46E5",
    string? PixelIconId = null,
    string? GroupId = null,
    bool IsHidden = false,
    AwSessionActivity Activity = AwSessionActivity.Idle,
    int UnreadCount = 0)
{
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim()[..1].ToUpperInvariant();

    public PixelIcon? Pixel => string.IsNullOrWhiteSpace(PixelIconId)
        ? null
        : PixelIcons.All.FirstOrDefault(p => string.Equals(p.Id, PixelIconId, StringComparison.OrdinalIgnoreCase));
}

public sealed record AwProjectGroupItem(
    string Id,
    string Name,
    string TintHex = "#6366F1",
    bool IsExpanded = false,
    bool IsMergedWorkspaces = false);

public sealed record AwTeamSpaceOption(
    string? TeamId,
    string Name,
    string? RoleLabel = null,
    string? SubscriptionLabel = null);

public sealed record AwTeamCloudMachine(
    string Id,
    string Name,
    string StatusSubtitle,
    AwDeviceConnectionStatus Status,
    string AccessLevelBadge = "RW");

/// <summary>
/// Unified observable state for the AwAUI sidebar ecosystem (Project Rail, Project Panel, Workspace Groups,
/// Item Rows, Subagents, Codex Sidebar, Device Switcher, and Team Space Bar).
/// </summary>
public sealed partial class AwSidebarState : ObservableObject
{
    private readonly List<AwDeviceEntry> _devices = [];
    private readonly List<AwProjectChipItem> _projects = [];
    private readonly List<AwProjectGroupItem> _groups = [];
    private readonly Dictionary<string, List<AwWorkspaceGroupItem>> _workspacesByProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AwSessionRowItem>> _sessionsByProject = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedSubagentRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedFinishedSubagentRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedWorkspaces = new(StringComparer.Ordinal);
    private readonly List<AwTeamSpaceOption> _teamSpaces = [];
    private readonly List<AwTeamCloudMachine> _teamMachines = [];

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isBotMode;

    [ObservableProperty]
    private bool _isPluginMarketplaceActive;

    [ObservableProperty]
    private bool _isDeviceSwitcherOpen;

    [ObservableProperty]
    private bool _isOverflowOpen;

    [ObservableProperty]
    private bool _isTeamSpaceBarVisible;

    [ObservableProperty]
    private bool _isTeamMachinesExpanded = true;

    [ObservableProperty]
    private string? _selectedTeamId;

    [ObservableProperty]
    private string _activeDeviceId = "local";

    [ObservableProperty]
    private string? _activeProjectId;

    [ObservableProperty]
    private string? _activeSessionId;

    [ObservableProperty]
    private string _filterQuery = string.Empty;

    [ObservableProperty]
    private SessionStatusFilter _statusFilter = SessionStatusFilter.All;

    [ObservableProperty]
    private int _botCount;

    public IReadOnlyList<AwDeviceEntry> Devices => _devices;

    public IReadOnlyList<AwProjectChipItem> Projects => _projects;

    public IReadOnlyList<AwProjectGroupItem> Groups => _groups;

    public IReadOnlyList<AwTeamSpaceOption> TeamSpaces => _teamSpaces;

    public IReadOnlyList<AwTeamCloudMachine> TeamMachines => _teamMachines;

    public AwDeviceEntry? CurrentDevice =>
        _devices.FirstOrDefault(d => string.Equals(d.Id, ActiveDeviceId, StringComparison.Ordinal))
        ?? _devices.FirstOrDefault();

    public AwProjectChipItem? CurrentProject =>
        _projects.FirstOrDefault(p => string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal))
        ?? VisibleProjectsForCurrentDevice().FirstOrDefault();

    public event EventHandler? Changed;

    public event EventHandler<AwProjectChipItem>? ProjectSelected;

    public event EventHandler<AwDeviceEntry>? DeviceSelected;

    public event EventHandler<AwSessionRowItem>? SessionActivated;

    public event EventHandler<AwSessionRowItem>? SessionClosed;

    public event EventHandler<AwSessionRowItem>? SessionPopoutRequested;

    public event EventHandler? NewProjectRequested;

    public event EventHandler? NewWorkspaceRequested;

    public event EventHandler<string?>? NewSessionRequested;

    public event EventHandler? SettingsRequested;

    public event EventHandler? PluginMarketplaceRequested;

    public event EventHandler? AccountRequested;

    public void SetDevices(IEnumerable<AwDeviceEntry> devices, string? activeDeviceId = null)
    {
        _devices.Clear();
        _devices.AddRange(devices);
        if (!string.IsNullOrWhiteSpace(activeDeviceId))
        {
            ActiveDeviceId = activeDeviceId;
        }
        else if (_devices.Count > 0 && _devices.All(d => !string.Equals(d.Id, ActiveDeviceId, StringComparison.Ordinal)))
        {
            ActiveDeviceId = _devices[0].Id;
        }

        NotifyChanged();
    }

    public void SetProjects(IEnumerable<AwProjectChipItem> projects, IEnumerable<AwProjectGroupItem>? groups = null)
    {
        _projects.Clear();
        _projects.AddRange(projects);
        _groups.Clear();
        if (groups is not null)
        {
            _groups.AddRange(groups);
        }

        if (ActiveProjectId is null || _projects.All(p => !string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal)))
        {
            ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
        }

        NotifyChanged();
    }

    public void AddProject(AwProjectChipItem project, bool select = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        _projects.Add(project);
        if (select)
        {
            ActiveProjectId = project.Id;
            IsBotMode = false;
        }

        NotifyChanged();
    }

    public void SetProjectWorkspaces(string projectId, IEnumerable<AwWorkspaceGroupItem> workspaces)
    {
        _workspacesByProject[projectId] = workspaces.ToList();
        NotifyChanged();
    }

    public void SetProjectSessions(string projectId, IEnumerable<AwSessionRowItem> sessions)
    {
        _sessionsByProject[projectId] = sessions.ToList();
        NotifyChanged();
    }

    public void AddSession(AwSessionRowItem session, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!_sessionsByProject.TryGetValue(session.ProjectId, out var list))
        {
            list = [];
            _sessionsByProject[session.ProjectId] = list;
        }

        list.Add(session);
        if (activate)
        {
            ActiveSessionId = session.Id;
        }

        NotifyChanged();
    }

    public void SetTeamSpaces(IEnumerable<AwTeamSpaceOption> options, IEnumerable<AwTeamCloudMachine>? machines = null, string? selectedTeamId = null)
    {
        _teamSpaces.Clear();
        _teamSpaces.AddRange(options);
        _teamMachines.Clear();
        if (machines is not null)
        {
            _teamMachines.AddRange(machines);
        }

        SelectedTeamId = selectedTeamId;
        IsTeamSpaceBarVisible = _teamSpaces.Count > 0;
        NotifyChanged();
    }

    public IReadOnlyList<AwProjectChipItem> VisibleProjectsForCurrentDevice() =>
        _projects.Where(p => !p.IsHidden && string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal)).ToList();

    public IReadOnlyList<AwProjectChipItem> HiddenProjectsForCurrentDevice() =>
        _projects.Where(p => p.IsHidden && string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal)).ToList();

    public IReadOnlyList<AwWorkspaceGroupItem> GetWorkspaces(string projectId) =>
        _workspacesByProject.TryGetValue(projectId, out var list) ? list : [];

    public IReadOnlyList<AwSessionRowItem> GetAllSessions(string projectId) =>
        _sessionsByProject.TryGetValue(projectId, out var list) ? list : [];

    public IReadOnlyList<AwSessionRowItem> GetFilteredSessions(string projectId)
    {
        var all = GetAllSessions(projectId);
        if (all.Count == 0)
        {
            return [];
        }

        var query = FilterQuery.Trim();
        return all.Where(s => MatchesStatus(s, StatusFilter) && MatchesQuery(s, query)).ToList();
    }

    public void ToggleSidebarCollapsed()
    {
        IsSidebarCollapsed = !IsSidebarCollapsed;
        NotifyChanged();
    }

    public void SelectDevice(string deviceId)
    {
        var found = _devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal));
        if (found is null)
        {
            return;
        }

        ActiveDeviceId = found.Id;
        IsDeviceSwitcherOpen = false;
        ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
        NotifyChanged();
        DeviceSelected?.Invoke(this, found);
    }

    public void SelectProject(string projectId)
    {
        var found = _projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (found is null)
        {
            return;
        }

        ActiveProjectId = found.Id;
        IsBotMode = false;
        IsPluginMarketplaceActive = false;
        NotifyChanged();
        ProjectSelected?.Invoke(this, found);
    }

    public void ToggleGroupExpanded(string groupId)
    {
        var idx = _groups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        _groups[idx] = _groups[idx] with { IsExpanded = !_groups[idx].IsExpanded };
        NotifyChanged();
    }

    public void EnterBotMode()
    {
        IsBotMode = true;
        IsPluginMarketplaceActive = false;
        NotifyChanged();
    }

    public void ExitBotMode()
    {
        if (!IsBotMode)
        {
            return;
        }

        IsBotMode = false;
        NotifyChanged();
    }

    public void RequestPluginMarketplace()
    {
        IsPluginMarketplaceActive = !IsPluginMarketplaceActive;
        NotifyChanged();
        PluginMarketplaceRequested?.Invoke(this, EventArgs.Empty);
    }

    public void RequestAccount()
    {
        ToggleDeviceSwitcher();
        AccountRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleDeviceSwitcher()
    {
        IsDeviceSwitcherOpen = !IsDeviceSwitcherOpen;
        NotifyChanged();
    }

    public void CloseDeviceSwitcher()
    {
        if (!IsDeviceSwitcherOpen)
        {
            return;
        }

        IsDeviceSwitcherOpen = false;
        NotifyChanged();
    }

    public void ToggleOverflow()
    {
        IsOverflowOpen = !IsOverflowOpen;
        NotifyChanged();
    }

    public void SetFilterQuery(string? query)
    {
        FilterQuery = query ?? string.Empty;
        NotifyChanged();
    }

    public void SetStatusFilter(SessionStatusFilter filter)
    {
        StatusFilter = filter;
        NotifyChanged();
    }

    public void SelectTeamSpace(string? teamId)
    {
        SelectedTeamId = teamId;
        NotifyChanged();
    }

    public void ToggleTeamMachinesExpanded()
    {
        IsTeamMachinesExpanded = !IsTeamMachinesExpanded;
        NotifyChanged();
    }

    public bool IsWorkspaceExpanded(string workspaceId) => !_collapsedWorkspaces.Contains(workspaceId);

    public void ToggleWorkspaceExpanded(string workspaceId)
    {
        if (!_collapsedWorkspaces.Add(workspaceId))
        {
            _collapsedWorkspaces.Remove(workspaceId);
        }

        NotifyChanged();
    }

    public bool AreSubagentsExpanded(string sessionId) => _expandedSubagentRows.Contains(sessionId);

    public void ToggleSubagentsExpanded(string sessionId)
    {
        if (!_expandedSubagentRows.Add(sessionId))
        {
            _expandedSubagentRows.Remove(sessionId);
        }

        NotifyChanged();
    }

    public bool AreFinishedSubagentsExpanded(string sessionId) => _expandedFinishedSubagentRows.Contains(sessionId);

    public void ToggleFinishedSubagentsExpanded(string sessionId)
    {
        if (!_expandedFinishedSubagentRows.Add(sessionId))
        {
            _expandedFinishedSubagentRows.Remove(sessionId);
        }

        NotifyChanged();
    }

    public void ActivateSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ActiveProjectId = session.ProjectId;
        ActiveSessionId = session.Id;
        IsBotMode = false;
        NotifyChanged();
        SessionActivated?.Invoke(this, session);
    }

    public void CloseSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_sessionsByProject.TryGetValue(session.ProjectId, out var list))
        {
            list.RemoveAll(s => string.Equals(s.Id, session.Id, StringComparison.Ordinal));
        }

        if (string.Equals(ActiveSessionId, session.Id, StringComparison.Ordinal))
        {
            ActiveSessionId = GetAllSessions(session.ProjectId).FirstOrDefault()?.Id;
        }

        NotifyChanged();
        SessionClosed?.Invoke(this, session);
    }

    public void RequestPopout(AwSessionRowItem session) => SessionPopoutRequested?.Invoke(this, session);

    public void RequestNewProject() => NewProjectRequested?.Invoke(this, EventArgs.Empty);

    public void RequestNewWorkspace() => NewWorkspaceRequested?.Invoke(this, EventArgs.Empty);

    public void RequestNewSession(string? workspaceId = null) => NewSessionRequested?.Invoke(this, workspaceId);

    public void RequestSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private static bool MatchesStatus(AwSessionRowItem session, SessionStatusFilter filter) => filter switch
    {
        SessionStatusFilter.Working => session.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting,
        SessionStatusFilter.Completed => session.Activity is AwSessionActivity.Done or AwSessionActivity.Error,
        _ => true,
    };

    private static bool MatchesQuery(AwSessionRowItem session, string query) =>
        string.IsNullOrEmpty(query)
        || session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (session.BranchLabel?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (session.HostBadge?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    private void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
