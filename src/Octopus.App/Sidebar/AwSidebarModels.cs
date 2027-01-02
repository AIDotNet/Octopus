using AwA.Arc;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Core.Settings;

namespace Octopus.App.Sidebar;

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

public sealed record AwBotRailAvatar(
    string Id,
    string Name,
    string BackgroundHex = "#6366F1",
    string? IconImagePath = null,
    string? LucideIconName = null)
{
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : char.ConvertFromUtf32(char.ConvertToUtf32(Name.Trim(), 0)).ToUpperInvariant();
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
    bool IsWorking = false,
    string? IconImagePath = null,
    string? LucideIconName = null,
    bool IsDone = false,
    bool HasCustomAppearance = false,
    bool IsThroughRelay = false,
    string? CloudState = null,
    string? CloudWakeStage = null,
    // The last attempt never got as far as the relay, so nothing newer is known about the device itself.
    bool IsRelayUnreachable = false,
    // Null for a device agents cannot be sent to at all (this computer, SSH hosts).
    bool? IsCollabAllowed = null,
    string? BloubIconSpec = null)
{
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : char.ConvertFromUtf32(char.ConvertToUtf32(Name.Trim(), 0)).ToUpperInvariant();

    public string? EffectiveBloubIcon =>
        BotAvatarSpec.IsBloubIcon(BloubIconSpec)
            ? BloubIconSpec
            : BotAvatarSpec.IsBloubIcon(PixelIconId)
                ? PixelIconId
                : BotAvatarSpec.IsBloubIcon(LucideIconName)
                    ? LucideIconName
                    : null;

    public PixelIcon? Pixel => EffectiveBloubIcon is null ? ResolvePixelIcon(PixelIconId) : null;

    public string? EffectiveLucideIconName =>
        EffectiveBloubIcon is not null
            ? null
            : !string.IsNullOrWhiteSpace(LucideIconName)
                ? LucideIconName
                : (!string.IsNullOrWhiteSpace(PixelIconId)
                   && !PixelIconId.StartsWith(PixelIcons.Prefix, StringComparison.Ordinal)
                   && Pixel is null
                    ? PixelIconId
                : null);

    public string StatusText
    {
        get
        {
            if (Kind == AwDeviceKind.Local)
            {
                return AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal);
            }

            if (Status == AwDeviceConnectionStatus.Connecting && IsRelayUnreachable)
            {
                return AppLangResources.Get(AppLangResourceKind.DeviceStatusRelayUnreachable);
            }

            if (Kind == AwDeviceKind.Cloud)
            {
                return ResolveCloudStatusText();
            }

            return Status switch
            {
                AwDeviceConnectionStatus.Online => IsThroughRelay
                    ? AppLangResources.Get(AppLangResourceKind.DeviceStatusRelay)
                    : AppLangResources.Get(AppLangResourceKind.DeviceStatusLan),
                AwDeviceConnectionStatus.Connecting => AppLangResources.Get(AppLangResourceKind.DeviceStatusConnecting),
                AwDeviceConnectionStatus.SshReady => AppLangResources.Get(AppLangResourceKind.DeviceStatusSsh),
                _ => AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline),
            };
        }
    }

    internal static string FormatCloudStage(string? stage) => stage?.Trim().ToLowerInvariant() switch
    {
        "scheduling" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageScheduling),
        "starting_container" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageStartingContainer),
        "waiting_host" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageWaitingHost),
        "stopping_container" => AppLangResources.Get(AppLangResourceKind.AccountCloudStageStoppingContainer),
        _ => AppLangResources.Get(AppLangResourceKind.AccountCloudStateStarting),
    };

    private string ResolveCloudStatusText()
    {
        var normalizedState = CloudState?.Trim().ToLowerInvariant();
        return Status switch
        {
            AwDeviceConnectionStatus.Online => AppLangResources.Get(AppLangResourceKind.AccountCloudStateRunning),
            AwDeviceConnectionStatus.Connecting => !string.IsNullOrWhiteSpace(CloudWakeStage)
                ? FormatCloudStage(CloudWakeStage)
                : normalizedState switch
                {
                    "provisioning" => AppLangResources.Get(AppLangResourceKind.DeviceCloudProvisioning),
                    "stopping" => AppLangResources.Get(AppLangResourceKind.DeviceCloudStopping),
                    "starting" or "hibernated" => AppLangResources.Get(AppLangResourceKind.DeviceCloudStarting),
                    // A machine that is up, or of unknown state, is only being connected to: nothing is waking.
                    _ => AppLangResources.Get(AppLangResourceKind.DeviceStatusConnecting),
                },
            _ => normalizedState switch
            {
                "starting" => AppLangResources.Get(AppLangResourceKind.DeviceCloudStarting),
                "provisioning" => AppLangResources.Get(AppLangResourceKind.DeviceCloudProvisioning),
                "stopping" => AppLangResources.Get(AppLangResourceKind.DeviceCloudStopping),
                "hibernated" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateHibernated),
                "failed" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateFailed),
                "suspended" => AppLangResources.Get(AppLangResourceKind.AccountCloudStateSuspended),
                _ => AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline),
            },
        };
    }

    internal static PixelIcon? ResolvePixelIcon(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        if (PixelIcons.Parse(stored) is { } prefixed)
        {
            return prefixed;
        }

        return PixelIcons.Find(stored)
            ?? PixelIcons.All.FirstOrDefault(p => string.Equals(p.Id, stored, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Shared ordering for device pickers: reachable hosts first, without shuffling peers of equal state.</summary>
public static class AwDeviceOrdering
{
    public static IEnumerable<AwDeviceEntry> OnlineFirst(IEnumerable<AwDeviceEntry> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return devices.OrderBy(static d => StatusRank(d.Status));
    }

    private static int StatusRank(AwDeviceConnectionStatus status) => status switch
    {
        AwDeviceConnectionStatus.Online or AwDeviceConnectionStatus.SshReady => 0,
        AwDeviceConnectionStatus.Connecting => 1,
        _ => 2,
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

public sealed record AwSubagentActivation(AwSessionRowItem Session, AwSubagentItem Subagent);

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
    IReadOnlyList<AwSessionRowItem>? SpawnedChildren = null,
    string? DecorationBadge = null,
    string? DecorationColor = null,
    string? DecorationTooltip = null,
    bool CanReorder = true,
    string? ParentId = null,
    DateTimeOffset? CompletedAt = null,
    string? HostBadgeTip = null,
    string? BranchTip = null,
    string? OriginTip = null,
    bool IsOriginLocal = false,
    AwSyncTone SyncTone = AwSyncTone.Neutral,
    string? IsolationBadge = null,
    int PeerThreadCount = 0,
    bool IsTunnelModel = false,
    string? TipDetails = null);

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
    int DirtyCount = 0,
    bool IsDelegated = false,
    bool IsDeviceMissing = false);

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
    int UnreadCount = 0,
    string? IconImagePath = null,
    int RunConfigCount = 0,
    string? SandboxBadge = null,
    string? LucideIconName = null,
    string? BloubIconSpec = null)
{
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : char.ConvertFromUtf32(char.ConvertToUtf32(Name.Trim(), 0)).ToUpperInvariant();

    public string? EffectiveBloubIcon =>
        BotAvatarSpec.IsBloubIcon(BloubIconSpec)
            ? BloubIconSpec
            : BotAvatarSpec.IsBloubIcon(PixelIconId)
                ? PixelIconId
                : BotAvatarSpec.IsBloubIcon(LucideIconName)
                    ? LucideIconName
                    : null;

    public PixelIcon? Pixel => EffectiveBloubIcon is null ? AwDeviceEntry.ResolvePixelIcon(PixelIconId) : null;

    public string? EffectiveLucideIconName =>
        EffectiveBloubIcon is not null
            ? null
            : !string.IsNullOrWhiteSpace(LucideIconName)
                ? LucideIconName
                : (!string.IsNullOrWhiteSpace(PixelIconId)
                   && !PixelIconId.StartsWith(PixelIcons.Prefix, StringComparison.Ordinal)
                   && Pixel is null
                    ? PixelIconId
                    : null);
}

public sealed record AwProjectGroupItem(
    string Id,
    string Name,
    string TintHex = "#6366F1",
    bool IsExpanded = false,
    bool IsMergedWorkspaces = false,
    string? RemoteHost = null);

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
    private readonly List<AwBotRailAvatar> _botAvatars = [];
    private readonly Dictionary<string, List<AwWorkspaceGroupItem>> _workspacesByProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AwSessionRowItem>> _sessionsByProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _nestedRowsExpanded = new(StringComparer.Ordinal);
    private HashSet<string>? _delegatorIds;
    private readonly HashSet<string> _expandedFinishedSubagentRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedWorkspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _projectFolding = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visitedProjects = new(StringComparer.Ordinal);
    private bool? _isUngroupedOpen;
    private readonly List<AwTeamSpaceOption> _teamSpaces = [];
    private readonly List<AwTeamCloudMachine> _teamMachines = [];
    private int _deferNotificationDepth;
    private bool _deferredNotificationPending;

    // The panel unmounts when another feature takes its place. Restore only within the same project and search.
    internal (string Device, string? Project, string Query, double Offset)? ProjectListPosition { get; set; }

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isBotMode;

    [ObservableProperty]
    private bool _isPluginMarketplaceActive;

    /// <summary>The fleet workbench fills the window.</summary>
    [ObservableProperty]
    private bool _isFleetActive;

    private int _fleetNeedsCount;

    [ObservableProperty]
    private bool _isPluginMarketplacePinned;

    [ObservableProperty]
    private int _pluginMarketplaceUpgradeCount;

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

    // A project that was opened stays open in the inset sidebar, or every switch would move the rows below it.
    partial void OnActiveProjectIdChanged(string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            _visitedProjects.Add(value);
        }

        _isUngroupedOpen = null;
    }

    [ObservableProperty]
    private string? _activeSessionId;

    partial void OnActiveSessionIdChanged(string? value) => NotifyChanged();

    [ObservableProperty]
    private string _filterQuery = string.Empty;

    [ObservableProperty]
    private SessionStatusFilter _statusFilter = SessionStatusFilter.All;

    [ObservableProperty]
    private int _botCount;

    [ObservableProperty]
    private int _botAttentionCount;

    [ObservableProperty]
    private bool _isBotWorking;

    [ObservableProperty]
    private bool _isAccountSignedIn;

    [ObservableProperty]
    private string _accountName = string.Empty;

    [ObservableProperty]
    private string _accountEmail = string.Empty;

    [ObservableProperty]
    private string? _accountInitial;

    [ObservableProperty]
    private string? _accountAvatarPath;

    [ObservableProperty]
    private bool _isAccountSessionEnded;

    [ObservableProperty]
    private bool _isRelayOnline;

    [ObservableProperty]
    private bool _isRelayConnecting;

    /// <summary>Placeholder mode hook for standalone Plugin Marketplace view (kept in sync with <see cref="IsPluginMarketplaceActive"/>).</summary>
    public bool IsPluginMarketplaceMode
    {
        get => IsPluginMarketplaceActive;
        set
        {
            if (IsPluginMarketplaceActive != value)
            {
                IsPluginMarketplaceActive = value;
                NotifyChanged();
            }
        }
    }

    /// <summary>Work on any machine that waits for the user; the number on the workbench button.</summary>
    public int FleetNeedsCount
    {
        get => _fleetNeedsCount;
        set
        {
            if (SetProperty(ref _fleetNeedsCount, value))
            {
                NotifyChanged();
            }
        }
    }

    public IReadOnlyList<AwDeviceEntry> Devices => _devices;

    public IReadOnlyList<AwProjectChipItem> Projects => _projects;

    public IReadOnlyList<AwProjectGroupItem> Groups => _groups;

    public IReadOnlyList<AwBotRailAvatar> BotAvatars => _botAvatars;

    public IReadOnlyList<AwTeamSpaceOption> TeamSpaces => _teamSpaces;

    public IReadOnlyList<AwTeamCloudMachine> TeamMachines => _teamMachines;

    /// <summary>Optional provider returning plugin-contributed context menu items for a project chip.</summary>
    public Func<AwProjectChipItem, IReadOnlyList<ArcMenuItem>>? ResolvePluginProjectMenuItems { get; set; }

    /// <summary>Optional provider returning plugin-contributed context menu items for a sidebar session row.</summary>
    public Func<AwSessionRowItem, IReadOnlyList<ArcMenuItem>>? ResolvePluginItemMenuItems { get; set; }

    public AwDeviceEntry? CurrentDevice =>
        _devices.FirstOrDefault(d => string.Equals(d.Id, ActiveDeviceId, StringComparison.Ordinal))
        ?? _devices.FirstOrDefault();

    public AwProjectChipItem? CurrentProject =>
        _projects.FirstOrDefault(p =>
            string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(ActiveDeviceId)
                || string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal)))
        ?? VisibleProjectsForCurrentDevice().FirstOrDefault();

    public bool ShowPinnedMarketplace => IsPluginMarketplacePinned || IsPluginMarketplaceActive;

    public bool ShowMarketplaceInOverflow => !ShowPinnedMarketplace;

    public bool ShowOverflowDock => HiddenProjectsForCurrentDevice().Count > 0 || ShowMarketplaceInOverflow;

    public event EventHandler? Changed;

    /// <summary>
    /// Ref-counted batching scope that suppresses intermediate <see cref="Changed"/> notifications
    /// and raises <see cref="Changed"/> once when the outermost scope disposes if any mutation occurred.
    /// </summary>
    public IDisposable DeferNotifications()
    {
        _deferNotificationDepth++;
        return new NotificationDeferralScope(this);
    }

    public event EventHandler<AwProjectChipItem>? ProjectSelected;

    public event EventHandler<string?>? GroupExpandedChanged;

    public event EventHandler<AwDeviceEntry>? DeviceSelected;

    public event EventHandler<AwSessionRowItem>? SessionActivated;

    public event EventHandler<AwSessionRowItem>? SessionClosed;

    /// <summary>A subagent card was clicked: open its session and show that subagent.</summary>
    public event EventHandler<AwSubagentActivation>? SubagentActivated;

    public event EventHandler<AwSessionRowItem>? SessionPopoutRequested;

    public event EventHandler? NewProjectRequested;

    public event EventHandler? ImportExternalRequested;

    public event EventHandler? NewWorkspaceRequested;

    public event EventHandler<string?>? NewSessionRequested;

    public event EventHandler? RunConfigsRequested;

    public event EventHandler? FanOutDispatchRequested;

    public event EventHandler? WorktreeConvergenceRequested;

    public event EventHandler<(string ProjectId, string NewName)>? ProjectRenamed;

    public event EventHandler<(string SourceProjectId, string TargetProjectId, bool InsertAfter)>? ProjectReordered;

    public event EventHandler<(string SourceProjectId, string TargetProjectId)>? ProjectGrouped;

    public event EventHandler<(string ProjectId, string GroupId, int? InsertIndex)>? ProjectMovedToGroup;

    public event EventHandler<(string ProjectId, string? BeforeProjectId)>? ProjectUngrouped;

    public event EventHandler<(string ProjectId, string SourceSessionId, string TargetSessionId, bool InsertAfter)>? SessionReordered;

    public event EventHandler? SettingsRequested;

    public event EventHandler? PluginMarketplaceRequested;

    /// <summary>The workbench button was pressed; it opens the page or closes it again.</summary>
    public event EventHandler? FleetRequested;

    public event EventHandler? PluginMarketplacePinnedChanged;

    public event EventHandler? AccountRequested;

    public event EventHandler<AwDeviceEntry>? DeviceCustomizeRequested;

    public event EventHandler<AwDeviceEntry>? DeviceCollabToggleRequested;

    // Context menu events: projects
    public event EventHandler<AwProjectChipItem>? ProjectRenameRequested;

    public event EventHandler<AwProjectChipItem>? ProjectAppearanceRequested;

    public event EventHandler<AwProjectChipItem>? ProjectRelocateRequested;

    public event EventHandler<AwProjectChipItem>? ProjectMoveToGroupRequested;

    public event EventHandler<(string ProjectId, bool MoveUp)>? ProjectMoveRequested;

    public event EventHandler<AwProjectChipItem>? ProjectSandboxRequested;

    public event EventHandler<AwProjectChipItem>? ProjectExportTeamConfigRequested;

    public event EventHandler<AwProjectChipItem>? ProjectRevealRequested;

    public event EventHandler<(string ProjectId, bool Hidden)>? ProjectHiddenToggled;

    public event EventHandler<AwProjectChipItem>? ProjectRemoveRequested;

    // Context menu events: project groups
    public event EventHandler<IReadOnlyList<string>>? GroupCreateRequested;

    public event EventHandler<AwProjectGroupItem>? GroupRenameRequested;

    public event EventHandler<AwProjectGroupItem>? GroupAppearanceRequested;

    public const string UngroupedSlotId = "__ungrouped__";

    public event EventHandler<(string GroupId, bool MoveUp)>? GroupMoveRequested;
    public event EventHandler<(string SourceGroupId, string TargetGroupId, bool InsertAfter)>? GroupReordered;
    public event EventHandler<int?>? UngroupedGroupIndexChanged;

    public event EventHandler<(string GroupId, bool MergeWorkspaces)>? GroupMergeWorkspacesToggled;

    public event EventHandler<AwProjectGroupItem>? GroupRemoveRequested;

    // Context menu events: workspaces / worktrees
    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceRevealRequested;

    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceRunConfigsRequested;

    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceConvergenceRequested;

    public event EventHandler<(string WorkspaceId, bool Pinned)>? WorkspacePinToggled;

    public event EventHandler<AwWorkspaceGroupItem>? WorkspaceRemoveRequested;

    // Context menu events: sessions / items
    public event EventHandler<AwSessionRowItem>? SessionRenameRequested;

    public event EventHandler<AwSessionRowItem>? SessionRestartRequested;

    public event EventHandler<AwSessionRowItem>? SessionRevealDirectoryRequested;

    public event EventHandler<AwSessionRowItem>? SessionCopyDirectoryRequested;

    public event EventHandler<(string SessionId, bool Pinned)>? SessionPinToggled;

    public event EventHandler<(string SessionId, bool ToTop)>? SessionMoveEdgeRequested;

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

        if (ActiveProjectId is null
            || _projects.All(p =>
                !string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(ActiveDeviceId)
                    && !string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal))))
        {
            ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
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

        if (ActiveProjectId is null
            || _projects.All(p =>
                !string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(ActiveDeviceId)
                    && !string.Equals(p.DeviceId, ActiveDeviceId, StringComparison.Ordinal))))
        {
            ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
        }

        NotifyChanged();
    }

    public void SetBotAvatars(IEnumerable<AwBotRailAvatar> avatars)
    {
        ArgumentNullException.ThrowIfNull(avatars);
        _botAvatars.Clear();
        _botAvatars.AddRange(avatars.Take(4));
        if (_botAvatars.Count > BotCount)
        {
            BotCount = _botAvatars.Count;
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

    public void RenameProject(string projectId, string newName)
    {
        var trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (idx < 0 || string.Equals(_projects[idx].Name, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        _projects[idx] = _projects[idx] with { Name = trimmed };
        NotifyChanged();
        ProjectRenamed?.Invoke(this, (projectId, trimmed));
    }

    public AwProjectGroupItem? GetProjectGroup(string? groupId) =>
        string.IsNullOrWhiteSpace(groupId)
            ? null
            : _groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));

    public IReadOnlyList<AwProjectGroupItem> GetGroupsForProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var remoteHost = string.Equals(project.DeviceId, "local", StringComparison.OrdinalIgnoreCase)
            || project.DeviceId.StartsWith(DeviceKeys.SshPrefix, StringComparison.OrdinalIgnoreCase)
            ? null
            : project.DeviceId;
        return _groups
            .Where(g => string.Equals(g.RemoteHost, remoteHost, StringComparison.Ordinal))
            .ToList();
    }

    public void SetProjectWorkspaces(string projectId, IEnumerable<AwWorkspaceGroupItem> workspaces)
    {
        _workspacesByProject[projectId] = workspaces.ToList();
        NotifyChanged();
    }

    public void SetProjectSessions(string projectId, IEnumerable<AwSessionRowItem> sessions)
    {
        _sessionsByProject[projectId] = sessions.Where(static s => s.Kind != ProjectItemKind.File).ToList();
        _delegatorIds = null;
        NotifyChanged();
    }

    /// <summary>
    /// Updates a single session's activity badge and its parent project's rolled-up activity indicator in place
    /// without rebuilding the entire sidebar device/project/workspace tree.
    /// </summary>
    public bool TryUpdateSessionActivity(
        string projectId,
        string sessionId,
        AwSessionActivity sessionActivity,
        AwSessionActivity projectActivity,
        DateTimeOffset? completedAt = null)
    {
        if (!_sessionsByProject.TryGetValue(projectId, out var sessions))
        {
            return false;
        }

        var sessionIdx = sessions.FindIndex(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (sessionIdx < 0)
        {
            return false;
        }

        var projectIdx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (projectIdx < 0)
        {
            return false;
        }

        var changed = false;
        var nextCompletedAt = completedAt ?? sessions[sessionIdx].CompletedAt;
        if (sessions[sessionIdx].Activity != sessionActivity || sessions[sessionIdx].CompletedAt != nextCompletedAt)
        {
            sessions[sessionIdx] = sessions[sessionIdx] with { Activity = sessionActivity, CompletedAt = nextCompletedAt };
            changed = true;
        }

        if (_projects[projectIdx].Activity != projectActivity)
        {
            _projects[projectIdx] = _projects[projectIdx] with { Activity = projectActivity };
            changed = true;
        }

        if (changed)
        {
            NotifyChanged();
        }

        return true;
    }

    /// <summary>
    /// Updates a single session row's title in place and notifies once if the title changed.
    /// </summary>
    public bool TryUpdateSessionTitle(string projectId, string sessionId, string newTitle)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        if (!_sessionsByProject.TryGetValue(projectId, out var sessions))
        {
            return false;
        }

        var sessionIdx = sessions.FindIndex(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (sessionIdx < 0)
        {
            return false;
        }

        var normalized = newTitle ?? string.Empty;
        if (!string.Equals(sessions[sessionIdx].Title, normalized, StringComparison.Ordinal))
        {
            sessions[sessionIdx] = sessions[sessionIdx] with { Title = normalized };
            NotifyChanged();
        }

        return true;
    }

    /// <summary>Replaces the subagents under one session row; false when the row is not in the sidebar.</summary>
    public bool TryUpdateSessionSubagents(string projectId, string sessionId, IReadOnlyList<AwSubagentItem>? subagents)
    {
        if (!_sessionsByProject.TryGetValue(projectId, out var sessions))
        {
            return false;
        }

        var index = sessions.FindIndex(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (index < 0)
        {
            return false;
        }

        sessions[index] = sessions[index] with { Subagents = subagents };
        NotifyChanged();
        return true;
    }

    public void AddSession(AwSessionRowItem session, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Kind == ProjectItemKind.File)
        {
            return;
        }

        using (DeferNotifications())
        {
            if (!_sessionsByProject.TryGetValue(session.ProjectId, out var list))
            {
                list = [];
                _sessionsByProject[session.ProjectId] = list;
            }

            list.Add(session);
            _delegatorIds = null;
            if (activate)
            {
                ActiveSessionId = session.Id;
            }

            NotifyChanged();
        }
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

    public int CountLocalAgentSessions(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return 0;
        var localProjects = _projects
            .Where(static p => string.Equals(p.DeviceId, "local", StringComparison.Ordinal))
            .Select(static p => p.Id)
            .ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var (projectId, sessions) in _sessionsByProject)
        {
            if (localProjects.Count > 0 && !localProjects.Contains(projectId)) continue;
            foreach (var session in sessions)
            {
                if (string.Equals(session.AgentId, agentId, StringComparison.OrdinalIgnoreCase)) count++;
            }
        }
        return count;
    }

    /// <summary>The project's top-level sessions with the sessions they delegated to nested under them.</summary>
    public IReadOnlyList<AwSessionRowItem> GetSessionTree(string projectId)
    {
        var all = GetAllSessions(projectId);
        return all.Count == 0 ? [] : AwSessionTree.Build(all, FindDelegatesInOtherProjects(projectId));
    }

    public AwSessionCounts CountSessions(string projectId) => AwSessionTree.Count(GetSessionTree(projectId));

    /// <summary>
    /// The rows the sidebar lists for the project: whole session trees. The status filter looks at a tree as one, and a
    /// text query that only matches a nested session lists that session on its own. "Working" puts trees that wait for the
    /// user first and "Completed" the latest one, so neither can be reordered by hand.
    /// </summary>
    public IReadOnlyList<AwSessionRowItem> GetFilteredSessions(string projectId)
    {
        var query = FilterQuery.Trim();
        var roots = GetSessionTree(projectId).Where(root => MatchesStatus(root, StatusFilter));
        roots = StatusFilter switch
        {
            SessionStatusFilter.Working => roots.OrderByDescending(AwSessionTree.IsWaiting),
            SessionStatusFilter.Completed => roots.OrderByDescending(AwSessionTree.LastCompletedAt),
            _ => roots,
        };

        var result = new List<AwSessionRowItem>();
        foreach (var root in roots)
        {
            AwSessionTree.AddMatches(root, s => MatchesQuery(s, query), result);
        }

        return StatusFilter == SessionStatusFilter.All ? result : result.ConvertAll(static s => s with { CanReorder = false });
    }

    /// <summary>Delegated sessions that live in other projects, labelled with the computer (or project) they run on.</summary>
    private List<AwSessionRowItem> FindDelegatesInOtherProjects(string projectId)
    {
        var result = new List<AwSessionRowItem>();
        foreach (var (otherId, sessions) in _sessionsByProject)
        {
            if (string.Equals(otherId, projectId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var session in sessions)
            {
                if (session.Kind != ProjectItemKind.Agent || string.IsNullOrEmpty(session.ParentId))
                {
                    continue;
                }

                var project = _projects.FirstOrDefault(p => string.Equals(p.Id, otherId, StringComparison.Ordinal));
                var device = project is null || string.Equals(project.DeviceId, "local", StringComparison.Ordinal)
                    ? null
                    : _devices.FirstOrDefault(d => string.Equals(d.Id, project.DeviceId, StringComparison.Ordinal));
                var host = session.HostBadge ?? device?.Name ?? project?.Name;
                result.Add(session with
                {
                    HostBadge = host,
                    HostBadgeTip = session.HostBadgeTip
                        ?? (host is null ? null : AppLangResources.Format(AppLangResourceKind.SidebarCollabRunsOnHostTip, host)),
                    IsCloudHost = session.IsCloudHost || device?.Kind == AwDeviceKind.Cloud,
                });
            }
        }

        return result;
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

        using (DeferNotifications())
        {
            ActiveDeviceId = found.Id;
            IsDeviceSwitcherOpen = false;
            ActiveProjectId = VisibleProjectsForCurrentDevice().FirstOrDefault()?.Id;
            ActiveSessionId = null;
            FilterQuery = string.Empty;
            StatusFilter = SessionStatusFilter.All;
            NotifyChanged();
        }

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
        IsFleetActive = false;
        SetExpandedGroupCore(found.GroupId);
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

        var nextExpandedId = _groups[idx].IsExpanded ? null : groupId;
        SetExpandedGroupCore(nextExpandedId);
        _isUngroupedOpen = false;
        NotifyChanged();
        GroupExpandedChanged?.Invoke(this, nextExpandedId);
    }

    /// <summary>
    /// Whether the inset sidebar shows the projects without a group. They fold like one more group, so they are open only
    /// while no group is, and until the user folds them that is while the current project is one of them.
    /// </summary>
    public bool IsUngroupedOpen => !_groups.Any(static g => g.IsExpanded)
        && (_isUngroupedOpen ?? GetProjectGroup(CurrentProject?.GroupId) is null);

    public void ToggleUngroupedOpen()
    {
        var isOpen = !IsUngroupedOpen;
        var hasClosedGroup = isOpen && SetExpandedGroupCore(null);
        _isUngroupedOpen = isOpen;
        NotifyChanged();
        if (hasClosedGroup)
        {
            GroupExpandedChanged?.Invoke(this, null);
        }
    }

    private bool SetExpandedGroupCore(string? groupId)
    {
        _isUngroupedOpen = null;
        var normalized = string.IsNullOrWhiteSpace(groupId) ? null : groupId;
        var changed = false;
        for (var i = 0; i < _groups.Count; i++)
        {
            var shouldExpand = normalized is not null
                && string.Equals(_groups[i].Id, normalized, StringComparison.Ordinal);
            if (_groups[i].IsExpanded != shouldExpand)
            {
                _groups[i] = _groups[i] with { IsExpanded = shouldExpand };
                changed = true;
            }
        }

        return changed;
    }

    public bool ReorderProject(string sourceProjectId, string targetProjectId, bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(sourceProjectId)
            || string.IsNullOrWhiteSpace(targetProjectId)
            || string.Equals(sourceProjectId, targetProjectId, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
        var targetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var source = _projects[sourceIndex];
        var target = _projects[targetIndex];
        if (!string.Equals(source.DeviceId, target.DeviceId, StringComparison.Ordinal))
        {
            return false;
        }

        var previousGroupId = source.GroupId;
        var targetGroupId = target.GroupId;
        var updatedSource = source with { GroupId = targetGroupId, IsHidden = false };

        _projects.RemoveAt(sourceIndex);
        var newTargetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        var insertAt = insertAfter ? newTargetIndex + 1 : newTargetIndex;
        _projects.Insert(Math.Clamp(insertAt, 0, _projects.Count), updatedSource);

        RemoveEmptyGroups();
        NotifyChanged();
        ProjectReordered?.Invoke(this, (sourceProjectId, targetProjectId, insertAfter));

        if (!string.IsNullOrEmpty(previousGroupId) && string.IsNullOrEmpty(targetGroupId))
        {
            string? beforeProjectId = null;
            if (!insertAfter)
            {
                beforeProjectId = targetProjectId;
            }
            else
            {
                var ungrouped = _projects
                    .Where(p => !p.IsHidden
                        && string.Equals(p.DeviceId, updatedSource.DeviceId, StringComparison.Ordinal)
                        && string.IsNullOrEmpty(p.GroupId))
                    .ToList();
                var pos = ungrouped.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
                if (pos >= 0 && pos + 1 < ungrouped.Count)
                {
                    beforeProjectId = ungrouped[pos + 1].Id;
                }
            }

            ProjectUngrouped?.Invoke(this, (sourceProjectId, beforeProjectId));
        }
        else if (!string.IsNullOrEmpty(targetGroupId)
                 && !string.Equals(previousGroupId, targetGroupId, StringComparison.Ordinal))
        {
            var groupMembers = _projects
                .Where(p => !p.IsHidden
                    && string.Equals(p.DeviceId, updatedSource.DeviceId, StringComparison.Ordinal)
                    && string.Equals(p.GroupId, targetGroupId, StringComparison.Ordinal))
                .ToList();
            var idxInGroup = groupMembers.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
            ProjectMovedToGroup?.Invoke(this, (sourceProjectId, targetGroupId, idxInGroup >= 0 ? idxInGroup : null));
        }

        return true;
    }

    public bool GroupProjects(string sourceProjectId, string targetProjectId, string? groupName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceProjectId)
            || string.IsNullOrWhiteSpace(targetProjectId)
            || string.Equals(sourceProjectId, targetProjectId, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, sourceProjectId, StringComparison.Ordinal));
        var targetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var source = _projects[sourceIndex];
        var target = _projects[targetIndex];
        if (!string.Equals(source.DeviceId, target.DeviceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(target.GroupId)
            && _groups.Any(g => string.Equals(g.Id, target.GroupId, StringComparison.Ordinal)))
        {
            return MoveProjectToGroup(sourceProjectId, target.GroupId);
        }

        var newGroupId = "group-" + Guid.NewGuid().ToString("N")[..8];
        var resolvedName = string.IsNullOrWhiteSpace(groupName) ? target.Name : groupName.Trim();
        var tint = string.IsNullOrWhiteSpace(target.BackgroundHex) ? "#6366F1" : target.BackgroundHex;
        SetExpandedGroupCore(null);
        _groups.Add(new AwProjectGroupItem(newGroupId, resolvedName, tint, IsExpanded: true));

        _projects[targetIndex] = target with { GroupId = newGroupId, IsHidden = false };
        var updatedSource = source with { GroupId = newGroupId, IsHidden = false };
        _projects.RemoveAt(sourceIndex);
        var updatedTargetIndex = _projects.FindIndex(p => string.Equals(p.Id, targetProjectId, StringComparison.Ordinal));
        _projects.Insert(Math.Clamp(updatedTargetIndex + 1, 0, _projects.Count), updatedSource);

        RemoveEmptyGroups();
        NotifyChanged();
        ProjectGrouped?.Invoke(this, (sourceProjectId, targetProjectId));
        return true;
    }

    public bool MoveProjectToGroup(string projectId, string groupId, int? insertIndex = null)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(groupId))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (sourceIndex < 0 || _groups.All(g => !string.Equals(g.Id, groupId, StringComparison.Ordinal)))
        {
            return false;
        }

        var source = _projects[sourceIndex];
        var updated = source with { GroupId = groupId, IsHidden = false };
        _projects.RemoveAt(sourceIndex);

        var memberIndices = new List<int>();
        for (var i = 0; i < _projects.Count; i++)
        {
            if (string.Equals(_projects[i].DeviceId, updated.DeviceId, StringComparison.Ordinal)
                && string.Equals(_projects[i].GroupId, groupId, StringComparison.Ordinal))
            {
                memberIndices.Add(i);
            }
        }

        if (memberIndices.Count == 0)
        {
            _projects.Add(updated);
        }
        else if (insertIndex is null || insertIndex.Value >= memberIndices.Count)
        {
            _projects.Insert(memberIndices[^1] + 1, updated);
        }
        else
        {
            var clamped = Math.Clamp(insertIndex.Value, 0, memberIndices.Count - 1);
            _projects.Insert(memberIndices[clamped], updated);
        }

        RemoveEmptyGroups();
        NotifyChanged();
        ProjectMovedToGroup?.Invoke(this, (projectId, groupId, insertIndex));
        return true;
    }

    public bool UngroupProject(string projectId, string? beforeProjectId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        var sourceIndex = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (sourceIndex < 0)
        {
            return false;
        }

        var source = _projects[sourceIndex];
        if (string.IsNullOrEmpty(source.GroupId) && string.IsNullOrWhiteSpace(beforeProjectId))
        {
            return false;
        }

        if (string.Equals(projectId, beforeProjectId, StringComparison.Ordinal))
        {
            beforeProjectId = null;
        }

        var updated = source with { GroupId = null, IsHidden = false };
        _projects.RemoveAt(sourceIndex);

        var insertAt = -1;
        if (!string.IsNullOrWhiteSpace(beforeProjectId))
        {
            insertAt = _projects.FindIndex(p => string.Equals(p.Id, beforeProjectId, StringComparison.Ordinal));
        }

        if (insertAt < 0)
        {
            var lastUngrouped = -1;
            for (var i = 0; i < _projects.Count; i++)
            {
                if (!_projects[i].IsHidden
                    && string.Equals(_projects[i].DeviceId, updated.DeviceId, StringComparison.Ordinal)
                    && string.IsNullOrEmpty(_projects[i].GroupId))
                {
                    lastUngrouped = i;
                }
            }

            insertAt = lastUngrouped >= 0 ? lastUngrouped + 1 : 0;
        }

        _projects.Insert(Math.Clamp(insertAt, 0, _projects.Count), updated);
        RemoveEmptyGroups();
        NotifyChanged();
        ProjectUngrouped?.Invoke(this, (projectId, beforeProjectId));
        return true;
    }

    public int? UngroupedGroupIndex { get; private set; }

    public void SetUngroupedGroupIndex(int? index, bool notify = true)
    {
        int? normalized = index is { } raw ? Math.Clamp(raw, 0, _groups.Count) : null;
        if (UngroupedGroupIndex == normalized)
        {
            return;
        }

        UngroupedGroupIndex = normalized;
        if (notify)
        {
            NotifyChanged();
        }
    }

    /// <summary>
    /// Returns the display sequence of group slots, inserting <c>null</c> for the ungrouped projects block at
    /// <see cref="UngroupedGroupIndex"/> (or at the layout's default position when unset) (#624).
    /// </summary>
    public IReadOnlyList<AwProjectGroupItem?> GetOrderedGroupSlots(bool defaultUngroupedAtEnd)
    {
        var result = new List<AwProjectGroupItem?>(_groups.Count + 1);
        foreach (var g in _groups)
        {
            result.Add(g);
        }

        var ungroupedPos = UngroupedGroupIndex is { } idx
            ? Math.Clamp(idx, 0, result.Count)
            : (defaultUngroupedAtEnd ? result.Count : 0);
        result.Insert(ungroupedPos, null);
        return result;
    }

    public bool ReorderGroup(string sourceGroupId, string targetGroupId, bool insertAfter) =>
        ReorderGroupSlot(sourceGroupId, targetGroupId, insertAfter, defaultUngroupedAtEnd: true);

    /// <summary>
    /// Reorders a named project group or the <see cref="UngroupedSlotId"/> card before/after another group slot (#624).
    /// </summary>
    public bool ReorderGroupSlot(string sourceSlotId, string targetSlotId, bool insertAfter, bool defaultUngroupedAtEnd = true)
    {
        if (string.IsNullOrWhiteSpace(sourceSlotId)
            || string.IsNullOrWhiteSpace(targetSlotId)
            || string.Equals(sourceSlotId, targetSlotId, StringComparison.Ordinal))
        {
            return false;
        }

        var isSourceUngrouped = string.Equals(sourceSlotId, UngroupedSlotId, StringComparison.Ordinal);
        var isTargetUngrouped = string.Equals(targetSlotId, UngroupedSlotId, StringComparison.Ordinal);
        var groupById = new Dictionary<string, AwProjectGroupItem>(_groups.Count, StringComparer.Ordinal);
        foreach (var g in _groups)
        {
            groupById[g.Id] = g;
        }

        if ((!isSourceUngrouped && !groupById.ContainsKey(sourceSlotId))
            || (!isTargetUngrouped && !groupById.ContainsKey(targetSlotId)))
        {
            return false;
        }

        // Prevent dragging local groups across remote-mirrored groups or reordering remote groups directly.
        if (!isSourceUngrouped && !string.IsNullOrWhiteSpace(groupById[sourceSlotId].RemoteHost))
        {
            return false;
        }

        var currentUngroupedPos = UngroupedGroupIndex is { } idx
            ? Math.Clamp(idx, 0, _groups.Count)
            : (defaultUngroupedAtEnd ? _groups.Count : 0);
        var slots = new List<string>(_groups.Count + 1);
        foreach (var g in _groups)
        {
            slots.Add(g.Id);
        }

        slots.Insert(currentUngroupedPos, UngroupedSlotId);
        var sourceIndex = slots.IndexOf(sourceSlotId);
        var targetIndex = slots.IndexOf(targetSlotId);
        if (sourceIndex < 0 || targetIndex < 0 || sourceIndex == targetIndex)
        {
            return false;
        }

        slots.RemoveAt(sourceIndex);
        var newTargetIndex = slots.IndexOf(targetSlotId);
        var insertAt = Math.Clamp(insertAfter ? newTargetIndex + 1 : newTargetIndex, 0, slots.Count);
        slots.Insert(insertAt, sourceSlotId);

        var nextUngroupedPos = slots.IndexOf(UngroupedSlotId);
        var nextGroups = new List<AwProjectGroupItem>(_groups.Count);
        foreach (var slotId in slots)
        {
            if (!string.Equals(slotId, UngroupedSlotId, StringComparison.Ordinal))
            {
                nextGroups.Add(groupById[slotId]);
            }
        }

        var groupsOrderChanged = false;
        for (var i = 0; i < _groups.Count; i++)
        {
            if (!string.Equals(_groups[i].Id, nextGroups[i].Id, StringComparison.Ordinal))
            {
                groupsOrderChanged = true;
                break;
            }
        }

        var shouldUpdateUngrouped = isSourceUngrouped || isTargetUngrouped
            || (UngroupedGroupIndex.HasValue && UngroupedGroupIndex.Value != nextUngroupedPos);
        var ungroupedChanged = shouldUpdateUngrouped && UngroupedGroupIndex != nextUngroupedPos;
        if (!groupsOrderChanged && !ungroupedChanged)
        {
            return false;
        }

        (string SourceGroupId, string TargetGroupId, bool InsertAfter)? groupMoveEvent = null;
        if (groupsOrderChanged && !isSourceUngrouped)
        {
            var movedIdx = nextGroups.FindIndex(g => string.Equals(g.Id, sourceSlotId, StringComparison.Ordinal));
            if (movedIdx > 0)
            {
                groupMoveEvent = (sourceSlotId, nextGroups[movedIdx - 1].Id, true);
            }
            else if (nextGroups.Count > 1)
            {
                groupMoveEvent = (sourceSlotId, nextGroups[1].Id, false);
            }
        }

        if (groupsOrderChanged)
        {
            _groups.Clear();
            _groups.AddRange(nextGroups);
        }

        if (ungroupedChanged)
        {
            UngroupedGroupIndex = nextUngroupedPos;
        }

        NotifyChanged();

        if (groupMoveEvent is { } moved)
        {
            GroupReordered?.Invoke(this, moved);
        }

        if (ungroupedChanged)
        {
            UngroupedGroupIndexChanged?.Invoke(this, UngroupedGroupIndex);
        }

        return true;
    }

    public bool ReorderSession(string projectId, string sourceSessionId, string targetSessionId, bool insertAfter)
    {
        if (string.IsNullOrWhiteSpace(projectId)
            || string.IsNullOrWhiteSpace(sourceSessionId)
            || string.IsNullOrWhiteSpace(targetSessionId)
            || string.Equals(sourceSessionId, targetSessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!_sessionsByProject.TryGetValue(projectId, out var list) || list.Count < 2)
        {
            return false;
        }

        var sourceIndex = list.FindIndex(s => string.Equals(s.Id, sourceSessionId, StringComparison.Ordinal));
        var targetIndex = list.FindIndex(s => string.Equals(s.Id, targetSessionId, StringComparison.Ordinal));
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return false;
        }

        var source = list[sourceIndex];
        var target = list[targetIndex];
        if (!source.CanReorder
            || !target.CanReorder
            || !string.Equals(source.WorkspaceId ?? string.Empty, target.WorkspaceId ?? string.Empty, StringComparison.Ordinal)
            || source.IsPinned != target.IsPinned)
        {
            return false;
        }

        list.RemoveAt(sourceIndex);
        var newTargetIndex = list.FindIndex(s => string.Equals(s.Id, targetSessionId, StringComparison.Ordinal));
        var insertAt = insertAfter ? newTargetIndex + 1 : newTargetIndex;
        list.Insert(Math.Clamp(insertAt, 0, list.Count), source);

        NotifyChanged();
        SessionReordered?.Invoke(this, (projectId, sourceSessionId, targetSessionId, insertAfter));
        return true;
    }

    private void RemoveEmptyGroups()
    {
        _groups.RemoveAll(group => !_projects.Any(p => string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)));
    }

    public void EnterBotMode()
    {
        IsBotMode = true;
        IsPluginMarketplaceActive = false;
        IsFleetActive = false;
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
        if (IsPluginMarketplaceActive)
        {
            IsBotMode = false;
            IsFleetActive = false;
        }

        NotifyChanged();
        PluginMarketplaceRequested?.Invoke(this, EventArgs.Empty);
    }

    public void RequestFleet()
    {
        IsFleetActive = !IsFleetActive;
        if (IsFleetActive)
        {
            IsBotMode = false;
            IsPluginMarketplaceActive = false;
        }

        NotifyChanged();
        FleetRequested?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePluginMarketplacePinned()
    {
        IsPluginMarketplacePinned = !IsPluginMarketplacePinned;
        NotifyChanged();
        PluginMarketplacePinnedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Allows or stops @-mentions of and delegation to a device; the switcher stays open to show the result.</summary>
    public void RequestToggleDeviceCollab(AwDeviceEntry device)
    {
        ArgumentNullException.ThrowIfNull(device);
        DeviceCollabToggleRequested?.Invoke(this, device);
    }

    public void RequestCustomizeDevice(AwDeviceEntry device)
    {
        ArgumentNullException.ThrowIfNull(device);
        IsDeviceSwitcherOpen = false;
        NotifyChanged();
        DeviceCustomizeRequested?.Invoke(this, device);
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

    public void SetOverflowOpen(bool open)
    {
        if (IsOverflowOpen == open)
        {
            return;
        }

        IsOverflowOpen = open;
        NotifyChanged();
    }

    public void SetFilterQuery(string? query)
    {
        FilterQuery = query ?? string.Empty;
        NotifyChanged();
    }

    /// <summary>Whether a search or status filter leaves out sessions.</summary>
    public bool IsFiltering => StatusFilter != SessionStatusFilter.All || !string.IsNullOrWhiteSpace(FilterQuery);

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

    /// <summary>What the user opened (true) or folded (false) in the inset sidebar, by project id.</summary>
    public IReadOnlyDictionary<string, bool> ProjectFolding => _projectFolding;

    /// <summary>Raised when the user folds or opens a project in the inset sidebar.</summary>
    public event EventHandler? FoldingChanged;

    /// <summary>Restores the folding of an earlier run.</summary>
    public void LoadFolding(IEnumerable<KeyValuePair<string, bool>> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        _projectFolding.Clear();
        foreach (var (id, isOpen) in projects)
        {
            _projectFolding[id] = isOpen;
        }

        NotifyChanged();
    }

    public bool IsProjectOpen(string projectId) => _projectFolding.TryGetValue(projectId, out var isOpen)
        ? isOpen
        : _visitedProjects.Contains(projectId) || string.Equals(CurrentProject?.Id, projectId, StringComparison.Ordinal);

    public void SetProjectOpen(string projectId, bool isOpen)
    {
        if (IsProjectOpen(projectId) == isOpen && _projectFolding.ContainsKey(projectId))
        {
            return;
        }

        _projectFolding[projectId] = isOpen;
        NotifyChanged();
        FoldingChanged?.Invoke(this, EventArgs.Empty);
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

    /// <summary>
    /// Whether the rows nested under a session (delegated sessions and subagents) are shown. Until the user toggles the
    /// row, a session that delegated work shows them and one that only has subagents keeps them folded.
    /// </summary>
    public bool AreSubagentsExpanded(string sessionId) =>
        _nestedRowsExpanded.TryGetValue(sessionId, out var expanded) ? expanded : HasDelegatedSessions(sessionId);

    private bool HasDelegatedSessions(string sessionId)
    {
        _delegatorIds ??= _sessionsByProject.Values
            .SelectMany(static sessions => sessions)
            .Where(static s => !string.IsNullOrEmpty(s.ParentId))
            .Select(static s => s.ParentId!)
            .ToHashSet(StringComparer.Ordinal);
        return _delegatorIds.Contains(sessionId);
    }

    public void ToggleSubagentsExpanded(string sessionId)
    {
        _nestedRowsExpanded[sessionId] = !AreSubagentsExpanded(sessionId);
        NotifyChanged();
    }

    /// <summary>Folds the lists the user opened back to how they started, once the subagent panel they led to is closed.</summary>
    public void CollapseOpenedSubagents()
    {
        foreach (var sessionId in _nestedRowsExpanded.Where(static e => e.Value).Select(static e => e.Key).ToList())
        {
            _nestedRowsExpanded.Remove(sessionId);
        }

        _expandedFinishedSubagentRows.Clear();
        NotifyChanged();
    }

    public void ActivateSubagent(AwSessionRowItem session, AwSubagentItem subagent) =>
        SubagentActivated?.Invoke(this, new AwSubagentActivation(session, subagent));

    public bool AreFinishedSubagentsExpanded(string sessionId) => _expandedFinishedSubagentRows.Contains(sessionId);

    public void ToggleFinishedSubagentsExpanded(string sessionId)
    {
        if (!_expandedFinishedSubagentRows.Add(sessionId))
        {
            _expandedFinishedSubagentRows.Remove(sessionId);
        }

        NotifyChanged();
    }

    public void SetDetachedSessionIds(IReadOnlyCollection<string> detachedIds)
    {
        ArgumentNullException.ThrowIfNull(detachedIds);
        var detachedSet = detachedIds.Count == 0
            ? null
            : new HashSet<string>(detachedIds, StringComparer.Ordinal);
        var changed = false;

        foreach (var list in _sessionsByProject.Values)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var item = list[i];
                var isDetached = detachedSet is not null && detachedSet.Contains(item.Id);
                if (item.IsDetached != isDetached)
                {
                    list[i] = item with { IsDetached = isDetached };
                    changed = true;
                }
            }
        }

        if (changed)
        {
            NotifyChanged();
        }
    }

    public void ActivateSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (IsSessionMarkedDetached(session))
        {
            SessionActivated?.Invoke(this, session);
            return;
        }

        using (DeferNotifications())
        {
            var projectChanged = !string.Equals(ActiveProjectId, session.ProjectId, StringComparison.Ordinal);
            ActiveProjectId = session.ProjectId;
            ActiveSessionId = session.Id;
            IsBotMode = false;
            IsPluginMarketplaceActive = false;
            IsFleetActive = false;
            if (projectChanged)
            {
                var project = _projects.FirstOrDefault(p => string.Equals(p.Id, session.ProjectId, StringComparison.Ordinal));
                if (project is not null)
                {
                    SetExpandedGroupCore(project.GroupId);
                }
            }

            NotifyChanged();
        }

        SessionActivated?.Invoke(this, session);
    }

    private bool IsSessionMarkedDetached(AwSessionRowItem session)
    {
        if (session.IsDetached)
        {
            return true;
        }

        if (_sessionsByProject.TryGetValue(session.ProjectId, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Id, session.Id, StringComparison.Ordinal))
                {
                    return list[i].IsDetached;
                }
            }
        }

        return false;
    }

    public void CloseSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        using (DeferNotifications())
        {
            if (_sessionsByProject.TryGetValue(session.ProjectId, out var list))
            {
                list.RemoveAll(s => string.Equals(s.Id, session.Id, StringComparison.Ordinal));
                _delegatorIds = null;
            }

            if (string.Equals(ActiveSessionId, session.Id, StringComparison.Ordinal))
            {
                // When a runtime/shell handles SessionClosed, let the dock/project pick the real next active tab
                // instead of flashing the first session in the list.
                ActiveSessionId = SessionClosed is null ? GetAllSessions(session.ProjectId).FirstOrDefault()?.Id : null;
            }

            NotifyChanged();
        }

        SessionClosed?.Invoke(this, session);
    }

    public void RequestPopout(AwSessionRowItem session) => SessionPopoutRequested?.Invoke(this, session);

    public void RequestNewProject() => NewProjectRequested?.Invoke(this, EventArgs.Empty);

    public void RequestImportExternal() => ImportExternalRequested?.Invoke(this, EventArgs.Empty);

    public void RequestNewWorkspace() => NewWorkspaceRequested?.Invoke(this, EventArgs.Empty);

    public void RequestNewSession(string? workspaceId = null) => NewSessionRequested?.Invoke(this, workspaceId);

    public void RequestRunConfigs() => RunConfigsRequested?.Invoke(this, EventArgs.Empty);

    public void RequestFanOutDispatch() => FanOutDispatchRequested?.Invoke(this, EventArgs.Empty);

    public void RequestWorktreeConvergence() => WorktreeConvergenceRequested?.Invoke(this, EventArgs.Empty);

    public void RequestSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    public void RequestRenameProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRenameRequested?.Invoke(this, project);
    }

    public void RequestProjectAppearance(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectAppearanceRequested?.Invoke(this, project);
    }

    public void RequestRelocateProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRelocateRequested?.Invoke(this, project);
    }

    public void RequestMoveProjectToGroup(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectMoveToGroupRequested?.Invoke(this, project);
    }

    public void RequestMoveProject(string projectId, bool moveUp)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            ProjectMoveRequested?.Invoke(this, (projectId, moveUp));
        }
    }

    public void RequestProjectSandbox(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectSandboxRequested?.Invoke(this, project);
    }

    public void RequestExportTeamConfig(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectExportTeamConfigRequested?.Invoke(this, project);
    }

    public void RequestRevealProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRevealRequested?.Invoke(this, project);
    }

    public void RequestSetProjectHidden(string projectId, bool hidden)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            ProjectHiddenToggled?.Invoke(this, (projectId, hidden));
        }
    }

    public void RequestRemoveProject(AwProjectChipItem project)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectRemoveRequested?.Invoke(this, project);
    }

    public void RequestCreateGroup(IReadOnlyList<string> projectIds)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        if (projectIds.Count > 0)
        {
            GroupCreateRequested?.Invoke(this, projectIds);
        }
    }

    public void RequestRenameGroup(AwProjectGroupItem group)
    {
        ArgumentNullException.ThrowIfNull(group);
        GroupRenameRequested?.Invoke(this, group);
    }

    public void RequestGroupAppearance(AwProjectGroupItem group)
    {
        ArgumentNullException.ThrowIfNull(group);
        GroupAppearanceRequested?.Invoke(this, group);
    }

    public void RequestMoveGroup(string groupId, bool moveUp)
    {
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            GroupMoveRequested?.Invoke(this, (groupId, moveUp));
        }
    }

    public void RequestToggleGroupMergeWorkspaces(string groupId, bool mergeWorkspaces)
    {
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            GroupMergeWorkspacesToggled?.Invoke(this, (groupId, mergeWorkspaces));
        }
    }

    public void RequestRemoveGroup(AwProjectGroupItem group)
    {
        ArgumentNullException.ThrowIfNull(group);
        GroupRemoveRequested?.Invoke(this, group);
    }

    public void RequestRevealWorkspace(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceRevealRequested?.Invoke(this, workspace);
    }

    public void RequestWorkspaceRunConfigs(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceRunConfigsRequested?.Invoke(this, workspace);
    }

    public void RequestWorkspaceConvergence(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceConvergenceRequested?.Invoke(this, workspace);
    }

    public void RequestSetWorkspacePinned(string workspaceId, bool pinned)
    {
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            WorkspacePinToggled?.Invoke(this, (workspaceId, pinned));
        }
    }

    public void RequestRemoveWorkspace(AwWorkspaceGroupItem workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspaceRemoveRequested?.Invoke(this, workspace);
    }

    public void RequestRenameSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionRenameRequested?.Invoke(this, session);
    }

    public void RequestRestartSession(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionRestartRequested?.Invoke(this, session);
    }

    public void RequestRevealSessionDirectory(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionRevealDirectoryRequested?.Invoke(this, session);
    }

    public void RequestCopySessionDirectory(AwSessionRowItem session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionCopyDirectoryRequested?.Invoke(this, session);
    }

    public void RequestSetSessionPinned(string sessionId, bool pinned)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            SessionPinToggled?.Invoke(this, (sessionId, pinned));
        }
    }

    public void RequestMoveSessionToEdge(string sessionId, bool toTop)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            SessionMoveEdgeRequested?.Invoke(this, (sessionId, toTop));
        }
    }

    private static bool MatchesStatus(AwSessionRowItem session, SessionStatusFilter filter) => filter switch
    {
        SessionStatusFilter.Working => AwSessionTree.IsWorking(session),
        SessionStatusFilter.Completed => AwSessionTree.IsCompleted(session),
        _ => true,
    };

    private static bool MatchesQuery(AwSessionRowItem session, string query) =>
        string.IsNullOrEmpty(query)
        || session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (session.BranchLabel?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (session.HostBadge?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    private void EndDeferredNotifications()
    {
        if (_deferNotificationDepth <= 0)
        {
            return;
        }

        _deferNotificationDepth--;
        if (_deferNotificationDepth == 0 && _deferredNotificationPending)
        {
            _deferredNotificationPending = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void NotifyChanged()
    {
        if (_deferNotificationDepth > 0)
        {
            _deferredNotificationPending = true;
            return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class NotificationDeferralScope(AwSidebarState owner) : IDisposable
    {
        private AwSidebarState? _owner = owner;

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref _owner, null);
            target?.EndDeferredNotifications();
        }
    }
}
