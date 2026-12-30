using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using AwA.Arc;
using AwAUI.Svg;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Projects;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Common;

/// <summary>
/// Shared state and commands for the Scheme B capsule top bar and Scheme C top-right popover menu across both
/// <c>ConversationPage</c> and <c>TerminalPage</c>: quick access to project files, git changes, branch/worktree viewer,
/// project session switcher, and session actions.
/// </summary>
public sealed partial class SessionWorkspaceViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly List<RemoteSession> _watchedSiblings = [];
    private CancellationTokenSource? _branchesCts;
    private bool _disposed;

    public SessionWorkspaceViewModel(
        RemoteSession session,
        IRemoteWorkspace workspace,
        INavigator navigator,
        SessionActionsViewModel actions,
        ICommand backCommand)
    {
        Session = session;
        _workspace = workspace;
        _navigator = navigator;
        Actions = actions;
        BackCommand = backCommand;

        session.PropertyChanged += OnSessionChanged;
        session.Project.Sessions.CollectionChanged += OnProjectSessionsChanged;
        session.Project.Workspaces.CollectionChanged += OnProjectWorkspacesChanged;
        WatchSiblings();
        SyncFromSession();
    }

    public RemoteSession Session { get; }
    public SessionActionsViewModel Actions { get; }
    public ICommand BackCommand { get; }

    [ObservableProperty] public partial bool IsPopoverOpen { get; set; }
    [ObservableProperty] public partial bool IsBranchesSheetOpen { get; set; }
    [ObservableProperty] public partial bool IsSessionsSheetOpen { get; set; }
    [ObservableProperty] public partial bool IsLoadingBranches { get; private set; }
    [ObservableProperty] public partial string? BranchesError { get; private set; }
    [ObservableProperty] public partial string? BranchesNotice { get; private set; }
    [ObservableProperty] public partial bool IsRemoveWorkspaceConfirmOpen { get; set; }
    [ObservableProperty] public partial bool IsRemovingWorkspace { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveWorkspaceConfirmBody))]
    public partial bool IsForceRemoveWorkspaceRequired { get; private set; }
    private RemoteBranchWorkspace? _pendingRemoveWorkspace;
    private RemoteWorkspaceStatus? _pendingRemoveStatus;
    private string? _pendingRemoveWarning;
    private Task<RemoteWorkspaceStatus?>? _pendingRemovePreflightTask;

    public bool HasBranchesNotice => !string.IsNullOrWhiteSpace(BranchesNotice);
    public string RemoveWorkspaceConfirmBody
    {
        get
        {
            if (_pendingRemoveWorkspace is not { } ws) return "";
            if (!string.IsNullOrWhiteSpace(_pendingRemoveWarning)) return _pendingRemoveWarning!;
            if (HasPreflightRisk(ws, _pendingRemoveStatus)) return Remote.RemoteWorkspace.DescribeBlockedRemoval(ws, _pendingRemoveStatus);
            return MobileLangResources.Format(MobileLangResourceKind.WorkspaceRemoveConfirmBody, ws.DisplayName);
        }
    }

    // Top bar status & context (updated by Session or page-specific state such as ConversationState / Terminal size).
    [ObservableProperty] public partial bool IsWorking { get; private set; }
    [ObservableProperty] public partial bool IsWaiting { get; private set; }
    [ObservableProperty] public partial bool IsError { get; private set; }
    [ObservableProperty] public partial bool ShowSpinner { get; private set; }
    [ObservableProperty] public partial string? StatusOverride { get; private set; }

    // Page-specific popover entries (Reload for ConversationPage, Fit/Release + Font size for TerminalPage).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrimaryAction))]
    public partial string? PrimaryActionLabel { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrimaryAction))]
    public partial ICommand? PrimaryActionCommand { get; set; }
    public bool HasPrimaryAction => !string.IsNullOrEmpty(PrimaryActionLabel) && PrimaryActionCommand is not null;

    [ObservableProperty] public partial bool ShowFontSizeControls { get; set; }
    [ObservableProperty] public partial string FontSizeLabel { get; set; } = "";
    [ObservableProperty] public partial ICommand? SmallerTextCommand { get; set; }
    [ObservableProperty] public partial ICommand? LargerTextCommand { get; set; }
    [ObservableProperty] public partial bool CanSmallerText { get; set; }
    [ObservableProperty] public partial bool CanLargerText { get; set; }

    public string Title => Session.Title;
    public bool IsGui => Session.IsGui;
    public string ProjectName => Session.Project.Name;
    public string WorkspaceHeaderText => $"{Text(MobileLangResourceKind.SessionMenuWorkspaceSection)} · {Session.Project.Name}";

    public string? ActiveBranchName =>
        !string.IsNullOrWhiteSpace(Session.WorkspaceBranch)
            ? Session.WorkspaceBranch
            : Session.Project.DefaultBranch;

    public string? ShortBranchName
    {
        get
        {
            var s = ProjectWorkspace.FormatShortBranchName(ActiveBranchName);
            return string.IsNullOrEmpty(s) ? null : s;
        }
    }
    public bool HasShortBranch => ShortBranchName is not null;

    public RemoteBranchWorkspace? CurrentWorkspace =>
        string.IsNullOrEmpty(Session.WorkspaceId)
            ? null
            : Session.Project.Workspaces.FirstOrDefault(w => w.Id == Session.WorkspaceId);

    public string? OriginText => SessionRowViewModel.OriginOf(Session);
    public bool HasOrigin => !string.IsNullOrWhiteSpace(OriginText);
    public RemoteSession? ParentSession => ResolveParentSession();
    public bool HasParentSession => ParentSession is not null;
    public bool IsOnRemoteWorktree => CurrentWorkspace?.IsOnOtherDevice == true;
    public bool ShowCrossDeviceStrip => HasOrigin || HasParentSession || IsOnRemoteWorktree;
    public bool IsHostCloud => Session.IsExecutedRemotely ? Session.ExecutionHostIsCloud : Session.Project.Host.IsCloud;
    public string EffectiveHostName => Session.IsExecutedRemotely ? Session.ExecutionHostName! : Session.Project.Host.Name;

    public string Subtitle
    {
        get
        {
            // Keep TopBar subtitle clean (2 segments: Host · Project / shortBranch); cloud icon renders as ArcGlyph in SessionTopBar.
            var projectSegment = ShortBranchName is { Length: > 0 } branch
                ? $"{Session.Project.Name} / {branch}"
                : Session.Project.Name;
            return !string.IsNullOrWhiteSpace(StatusOverride)
                ? $"{EffectiveHostName} · {projectSegment} · {StatusOverride}"
                : $"{EffectiveHostName} · {projectSegment}";
        }
    }

    private RemoteSession? ResolveParentSession()
    {
        if (Session.ParentItemId is { Length: > 0 } parentId
            && Session.Project.Sessions.FirstOrDefault(s => string.Equals(s.Id, parentId, StringComparison.Ordinal)) is { } localParent)
        {
            return localParent;
        }
        if (Session.OriginSessionId is { Length: > 0 } originSessionId)
        {
            foreach (var host in _workspace.Hosts)
            {
                if (!string.IsNullOrWhiteSpace(Session.OriginDeviceId)
                    && !string.Equals(host.Id, Session.OriginDeviceId, StringComparison.Ordinal))
                {
                    continue;
                }
                foreach (var project in host.Projects)
                {
                    if (project.Sessions.FirstOrDefault(s => string.Equals(s.Id, originSessionId, StringComparison.Ordinal)) is { } remoteParent)
                    {
                        return remoteParent;
                    }
                }
            }
        }
        return null;
    }

    public int OtherAttentionCount => Session.Project.Sessions.Count(s =>
        !ReferenceEquals(s, Session) && s.Activity is SessionActivity.Waiting or SessionActivity.Error);
    public bool HasOtherAttention => OtherAttentionCount > 0;
    public string OtherAttentionText => OtherAttentionCount > 9 ? "9+" : OtherAttentionCount.ToString();

    public bool CanBrowseFiles => _workspace.SupportsFiles(Session.Project.Host);
    public bool CanViewChanges => _workspace.SupportsGit(Session.Project.Host);
    public bool CanRestart => Actions.CanRestart;

    public string BranchesBadgeText
    {
        get
        {
            var count = Session.Project.Workspaces.Count + (Session.Project.IsGitRepository ? 1 : 0);
            if (count > 1) return MobileLangResources.Format(MobileLangResourceKind.SessionBranchesCount, count);
            return ActiveBranchName ?? "";
        }
    }

    public string SessionsBadgeText => Session.Project.Sessions.Count.ToString();
    public bool IsGitRepository => Session.Project.IsGitRepository;
    public bool ShowNotGitRepo => !Session.Project.IsGitRepository && WorkspaceBranches.Count <= 1;
    public bool HasGitBranches => GitBranches.Count > 0;
    public bool HasBranchesError => !string.IsNullOrWhiteSpace(BranchesError);
    public bool IsGitBranchesEmpty => IsGitRepository && !IsLoadingBranches && !HasBranchesError && GitBranches.Count == 0;

    public ObservableCollection<SessionBranchItemViewModel> WorkspaceBranches { get; } = [];
    public ObservableCollection<SessionGitBranchItemViewModel> GitBranches { get; } = [];
    public ObservableCollection<SessionSwitchItemViewModel> ProjectSessions { get; } = [];

    /// <summary>Updates live status indicator and optional compact subtitle suffix from the hosting session page.</summary>
    public void UpdateLiveStatus(bool isWorking, bool isWaiting, bool isError, bool showSpinner, string? statusOverride = null)
    {
        IsWorking = isWorking;
        IsWaiting = isWaiting;
        IsError = isError;
        ShowSpinner = showSpinner;
        StatusOverride = statusOverride;
        OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>Returns the currently visible popover menu labels in top-to-bottom order (for UI verification & tests).</summary>
    public IReadOnlyList<string> VisibleMenuLabels()
    {
        var labels = new List<string>();
        if (CanBrowseFiles) labels.Add(Text(MobileLangResourceKind.SessionMenuFiles));
        if (CanViewChanges) labels.Add(Text(MobileLangResourceKind.SessionMenuChanges));
        labels.Add(Text(MobileLangResourceKind.SessionMenuBranches));
        labels.Add(Text(MobileLangResourceKind.SessionMenuSessions));
        if (HasPrimaryAction) labels.Add(PrimaryActionLabel!);
        labels.Add(Text(MobileLangResourceKind.SessionRename));
        if (CanRestart) labels.Add(Text(MobileLangResourceKind.SessionRestart));
        labels.Add(Text(MobileLangResourceKind.SessionDuplicate));
        labels.Add(Text(MobileLangResourceKind.SessionDetails));
        labels.Add(Text(MobileLangResourceKind.SessionClose));
        return labels;
    }

    [RelayCommand]
    private void ToggleMenu() => IsPopoverOpen = !IsPopoverOpen;

    [RelayCommand]
    private void OpenMenu() => IsPopoverOpen = true;

    [RelayCommand]
    private void ClosePopover() => IsPopoverOpen = false;

    [RelayCommand]
    private void BrowseFiles()
    {
        IsPopoverOpen = false;
        if (CurrentWorkspace is { IsOnOtherDevice: true } remoteWs)
        {
            if (!TryResolveWorkspaceTarget(remoteWs, out var targetProject, out var targetPath, out var error))
            {
                if (!string.IsNullOrWhiteSpace(error)) Actions.ShowNotice(error);
                return;
            }
            _navigator.ShowFiles(targetProject, targetPath);
            return;
        }
        _navigator.ShowFiles(Session.Project, RemoteFolders.WorkspacePathOf(Session));
    }

    [RelayCommand]
    private void ViewChanges()
    {
        IsPopoverOpen = false;
        if (CurrentWorkspace is { IsOnOtherDevice: true } remoteWs)
        {
            if (!TryResolveWorkspaceTarget(remoteWs, out var targetProject, out var targetPath, out var error))
            {
                if (!string.IsNullOrWhiteSpace(error)) Actions.ShowNotice(error);
                return;
            }
            _navigator.ShowChanges(targetProject, targetPath);
            return;
        }
        _navigator.ShowChanges(Session.Project, RemoteFolders.WorkspacePathOf(Session));
    }

    public bool CanOpenCloudDesktop => Session.Project.Host.IsCloud;

    [RelayCommand]
    private void OpenCloudDesktop()
    {
        IsPopoverOpen = false;
        _navigator.ShowCloudDesktop(Session.Project.Host);
    }

    [RelayCommand]
    private void OpenBranches()
    {
        IsPopoverOpen = false;
        RebuildWorkspaceBranches();
        IsBranchesSheetOpen = true;
        if (Session.Project.IsGitRepository) _ = LoadGitBranchesAsync();
    }

    [RelayCommand]
    private void OpenSessions()
    {
        IsPopoverOpen = false;
        RebuildProjectSessions();
        IsSessionsSheetOpen = true;
    }

    [RelayCommand]
    private void RunPrimaryAction()
    {
        IsPopoverOpen = false;
        if (PrimaryActionCommand?.CanExecute(null) == true) PrimaryActionCommand.Execute(null);
    }

    [RelayCommand]
    private void Rename()
    {
        IsPopoverOpen = false;
        Actions.BeginRenameCommand.Execute(null);
    }

    [RelayCommand]
    private void RequestRestart()
    {
        IsPopoverOpen = false;
        if (CanRestart) Actions.BeginRestartCommand.Execute(null);
    }

    [RelayCommand]
    private void Restart()
    {
        IsPopoverOpen = false;
        if (CanRestart) Actions.RestartCommand.Execute(null);
    }

    [RelayCommand]
    private void RetryBranches()
    {
        if (Session.Project.IsGitRepository) _ = LoadGitBranchesAsync();
    }

    [RelayCommand]
    private void Duplicate()
    {
        IsPopoverOpen = false;
        Actions.DuplicateCommand.Execute(null);
    }

    [RelayCommand]
    private void ShowDetails()
    {
        IsPopoverOpen = false;
        Actions.ShowDetailsCommand.Execute(null);
    }

    [RelayCommand]
    private void CloseSession()
    {
        IsPopoverOpen = false;
        Actions.BeginCloseCommand.Execute(null);
    }

    [RelayCommand]
    private void JumpToParentSession()
    {
        if (ParentSession is { } parent)
        {
            _navigator.ReplaceSession(parent);
        }
    }

    partial void OnIsRemoveWorkspaceConfirmOpenChanged(bool value)
    {
        if (!value) ClearPendingRemoveState();
    }

    private void ClearPendingRemoveState()
    {
        _pendingRemoveWorkspace = null;
        _pendingRemoveStatus = null;
        _pendingRemoveWarning = null;
        _pendingRemovePreflightTask = null;
        IsForceRemoveWorkspaceRequired = false;
    }

    private static bool HasUnfetchedRisk(RemoteBranchWorkspace ws, RemoteWorkspaceStatus? status) =>
        status is { HasAheadCommits: true }
        || (ws.IsOnOtherDevice && ws.ParsedSyncState is WorkspaceSyncState.Unfetched or WorkspaceSyncState.Active);

    private static bool HasPreflightRisk(RemoteBranchWorkspace ws, RemoteWorkspaceStatus? status) =>
        status is { HasSafetyRisks: true }
        || (ws.IsOnOtherDevice && ws.ParsedSyncState is WorkspaceSyncState.Unfetched or WorkspaceSyncState.Active);

    [RelayCommand]
    private void CancelRemoveWorkspace()
    {
        IsRemoveWorkspaceConfirmOpen = false;
        ClearPendingRemoveState();
    }

    [RelayCommand]
    private async Task ConfirmRemoveWorkspaceAsync()
    {
        if (_disposed || IsRemovingWorkspace || _pendingRemoveWorkspace is not { } ws) return;
        IsRemovingWorkspace = true;
        BranchesNotice = null;
        OnPropertyChanged(nameof(HasBranchesNotice));
        try
        {
            if (!IsForceRemoveWorkspaceRequired)
            {
                if (_pendingRemovePreflightTask is { } preflight)
                {
                    await preflight;
                    _pendingRemovePreflightTask = null;
                }
                if (_disposed || !ReferenceEquals(_pendingRemoveWorkspace, ws)) return;

                if (HasUnfetchedRisk(ws, _pendingRemoveStatus))
                {
                    var warning = Remote.RemoteWorkspace.DescribeBlockedRemoval(ws, _pendingRemoveStatus);
                    _pendingRemoveWarning = warning;
                    IsForceRemoveWorkspaceRequired = true;
                    BranchesNotice = warning;
                    OnPropertyChanged(nameof(HasBranchesNotice));
                    OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
                    return;
                }

                await _workspace.RemoveWorkspaceAsync(Session.Project, ws, force: false, deleteBranch: ws.IsDelegated);
            }
            else
            {
                await _workspace.RemoveWorkspaceAsync(Session.Project, ws, force: true, deleteBranch: ws.IsDelegated);
            }
            IsRemoveWorkspaceConfirmOpen = false;
            ClearPendingRemoveState();
            RebuildWorkspaceBranches();
        }
        catch (WorkspaceRemovalBlockedException e)
        {
            _pendingRemoveStatus = e.Status ?? _pendingRemoveStatus;
            var warning = string.IsNullOrWhiteSpace(e.Message)
                ? Remote.RemoteWorkspace.DescribeBlockedRemoval(ws, _pendingRemoveStatus)
                : e.Message;
            _pendingRemoveWarning = warning;
            IsForceRemoveWorkspaceRequired = true;
            BranchesNotice = warning;
            OnPropertyChanged(nameof(HasBranchesNotice));
            IsRemoveWorkspaceConfirmOpen = true;
            OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
        }
        catch (IOException e)
        {
            BranchesNotice = e.Message;
            OnPropertyChanged(nameof(HasBranchesNotice));
            IsRemoveWorkspaceConfirmOpen = false;
            ClearPendingRemoveState();
        }
        finally
        {
            IsRemovingWorkspace = false;
        }
    }

    private void RequestRemoveWorkspace(RemoteBranchWorkspace ws)
    {
        _pendingRemoveWorkspace = ws;
        _pendingRemoveStatus = null;
        _pendingRemoveWarning = null;
        IsForceRemoveWorkspaceRequired = false;
        OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
        IsRemoveWorkspaceConfirmOpen = true;
        _pendingRemovePreflightTask = PreflightRemoveWorkspaceAsync(ws);
    }

    private async Task<RemoteWorkspaceStatus?> PreflightRemoveWorkspaceAsync(RemoteBranchWorkspace ws)
    {
        try
        {
            var status = await _workspace.GetWorkspaceStatusAsync(Session.Project, ws);
            if (!_disposed && ReferenceEquals(_pendingRemoveWorkspace, ws))
            {
                _pendingRemoveStatus = status;
                OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
            }
            return status;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task FetchBackWorkspaceAsync(SessionBranchItemViewModel row, RemoteBranchWorkspace ws)
    {
        if (row.IsFetchingBack) return;
        row.IsFetchingBack = true;
        BranchesNotice = null;
        OnPropertyChanged(nameof(HasBranchesNotice));
        try
        {
            var result = await _workspace.FetchBackWorkspaceAsync(Session.Project, ws, commitDirty: true);
            BranchesNotice = result.Succeeded
                ? $"{MobileLangResources.Get(MobileLangResourceKind.WorkspaceFetchedBadge)}: {result.LocalBranch ?? ws.DisplayName}"
                : !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : $"{MobileLangResources.Get(MobileLangResourceKind.WorkspaceFetchBackAction)}: {MobileLangResources.Get(MobileLangResourceKind.StatusError)}";
            OnPropertyChanged(nameof(HasBranchesNotice));
        }
        finally
        {
            row.IsFetchingBack = false;
        }
    }

    partial void OnIsBranchesSheetOpenChanged(bool value)
    {
        if (!value) CancelBranchLoad();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelBranchLoad();
        Session.PropertyChanged -= OnSessionChanged;
        Session.Project.Sessions.CollectionChanged -= OnProjectSessionsChanged;
        Session.Project.Workspaces.CollectionChanged -= OnProjectWorkspacesChanged;
        UnwatchSiblings();
        ClearProjectSessions();
    }

    private void SyncFromSession()
    {
        IsWorking = Session.Activity == SessionActivity.Working;
        IsWaiting = Session.Activity == SessionActivity.Waiting;
        IsError = Session.Activity == SessionActivity.Error;
        ShowSpinner = IsWorking;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(ActiveBranchName));
        OnPropertyChanged(nameof(BranchesBadgeText));
    }

    private void RebuildWorkspaceBranches()
    {
        WorkspaceBranches.Clear();
        var project = Session.Project;
        var defaultSessions = project.Sessions.Where(s => string.IsNullOrEmpty(s.WorkspaceId)).ToList();
        var defaultTitle = !string.IsNullOrWhiteSpace(project.DefaultBranch)
            ? project.DefaultBranch!
            : Text(MobileLangResourceKind.WorkspaceDefaultTitle);
        var defaultCurrent = string.IsNullOrEmpty(Session.WorkspaceId);
        WorkspaceBranches.Add(new SessionBranchItemViewModel(
            title: defaultTitle,
            subtitle: project.Path,
            isDefault: true,
            isCurrent: defaultCurrent,
            taskKey: null,
            sessionCountText: MobileLangResources.Format(MobileLangResourceKind.ProjectSessionCount, defaultSessions.Count),
            canBrowseFiles: CanBrowseFiles,
            canViewChanges: CanViewChanges && project.IsGitRepository,
            openFiles: () => OpenWorkspaceFiles(project.Path),
            openChanges: () => OpenWorkspaceChanges(project.Path)));

        foreach (var ws in project.Workspaces)
        {
            var wsSessions = project.Sessions.Count(s => s.WorkspaceId == ws.Id);
            var isCurrent = Session.WorkspaceId == ws.Id;
            var subtitle = ws.HasTask && !string.IsNullOrWhiteSpace(ws.TaskTitle)
                ? ws.TaskTitle!
                : ws.Path;
            var captured = ws;
            SessionBranchItemViewModel? item = null;
            item = new SessionBranchItemViewModel(
                title: ws.DisplayName,
                subtitle: subtitle,
                isDefault: false,
                isCurrent: isCurrent,
                taskKey: ws.TaskKey,
                sessionCountText: MobileLangResources.Format(MobileLangResourceKind.ProjectSessionCount, wsSessions),
                canBrowseFiles: CanBrowseFiles || ws.IsOnOtherDevice,
                canViewChanges: CanViewChanges || ws.IsOnOtherDevice,
                openFiles: () => OpenWorkspaceFiles(captured),
                openChanges: () => OpenWorkspaceChanges(captured),
                isDelegated: ws.IsDelegated,
                deviceName: ws.DeviceHostName,
                deviceIsCloud: ws.DeviceIsCloud,
                syncState: ws.ParsedSyncState,
                fetchBack: ws.IsOnOtherDevice ? () => FetchBackWorkspaceAsync(item!, captured) : null,
                remove: () => RequestRemoveWorkspace(captured));
            WorkspaceBranches.Add(item);
        }

        OnPropertyChanged(nameof(ShowNotGitRepo));
        OnPropertyChanged(nameof(BranchesBadgeText));
    }

    private async Task LoadGitBranchesAsync()
    {
        CancelBranchLoad();
        var cts = _branchesCts = new CancellationTokenSource();
        IsLoadingBranches = true;
        BranchesError = null;
        NotifyBranchesState();
        try
        {
            var options = await _workspace.GetWorkspaceOptionsAsync(Session.Project, cts.Token);
            if (cts.IsCancellationRequested || _disposed) return;
            GitBranches.Clear();
            foreach (var branch in options.Branches)
            {
                GitBranches.Add(new SessionGitBranchItemViewModel(branch));
            }
            NotifyBranchesState();
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException e)
        {
            if (!_disposed && !cts.IsCancellationRequested)
            {
                BranchesError = string.IsNullOrWhiteSpace(e.Message)
                    ? MobileLangResources.Get(MobileLangResourceKind.ChangesFailed)
                    : MobileLangResources.Format(MobileLangResourceKind.SessionBranchesFailed, e.Message);
                NotifyBranchesState();
            }
        }
        finally
        {
            if (ReferenceEquals(_branchesCts, cts)) IsLoadingBranches = false;
            NotifyBranchesState();
        }
    }

    private void NotifyBranchesState()
    {
        OnPropertyChanged(nameof(HasGitBranches));
        OnPropertyChanged(nameof(HasBranchesError));
        OnPropertyChanged(nameof(IsGitBranchesEmpty));
    }

    private void CancelBranchLoad()
    {
        if (_branchesCts is not { } cts) return;
        _branchesCts = null;
        cts.Cancel();
        cts.Dispose();
        IsLoadingBranches = false;
    }

    private void OpenWorkspaceFiles(string folder)
    {
        IsBranchesSheetOpen = false;
        _navigator.ShowFiles(Session.Project, folder);
    }

    private void OpenWorkspaceChanges(string workspacePath)
    {
        IsBranchesSheetOpen = false;
        _navigator.ShowChanges(Session.Project, workspacePath);
    }

    private void OpenWorkspaceFiles(RemoteBranchWorkspace ws)
    {
        if (!TryResolveWorkspaceTarget(ws, out var targetProject, out var targetPath, out var error))
        {
            BranchesNotice = error;
            OnPropertyChanged(nameof(HasBranchesNotice));
            return;
        }
        BranchesNotice = null;
        OnPropertyChanged(nameof(HasBranchesNotice));
        IsBranchesSheetOpen = false;
        _navigator.ShowFiles(targetProject, targetPath);
    }

    private void OpenWorkspaceChanges(RemoteBranchWorkspace ws)
    {
        if (!TryResolveWorkspaceTarget(ws, out var targetProject, out var targetPath, out var error))
        {
            BranchesNotice = error;
            OnPropertyChanged(nameof(HasBranchesNotice));
            return;
        }
        BranchesNotice = null;
        OnPropertyChanged(nameof(HasBranchesNotice));
        IsBranchesSheetOpen = false;
        _navigator.ShowChanges(targetProject, targetPath);
    }

    private bool TryResolveWorkspaceTarget(
        RemoteBranchWorkspace ws,
        out RemoteProject targetProject,
        out string targetPath,
        out string? errorMessage)
    {
        targetPath = ws.Path;
        if (!ws.IsOnOtherDevice)
        {
            targetProject = Session.Project;
            errorMessage = null;
            return true;
        }

        var targetHost = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, ws.DeviceHostId, StringComparison.Ordinal));
        var hostLabel = !string.IsNullOrWhiteSpace(ws.DeviceHostName) ? ws.DeviceHostName! : (targetHost?.Name ?? ws.DeviceHostId!);
        if (targetHost is null || !targetHost.IsOnline || !targetHost.IsPaired)
        {
            targetProject = Session.Project;
            errorMessage = targetHost switch
            {
                { IsCloudHibernated: true } => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.CloudHibernatedHint)}",
                { IsCloudTransitioning: true } => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting)}",
                { IsOnline: true, IsPaired: false } => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.Pair)}",
                _ => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.LinkOffline)}",
            };
            return false;
        }

        targetProject = targetHost.Projects.FirstOrDefault(p => p.Workspaces.Any(w =>
                string.Equals(w.Path, ws.Path, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(ws.Branch) && string.Equals(w.Branch, ws.Branch, StringComparison.Ordinal))))
            ?? targetHost.Projects.FirstOrDefault(p => string.Equals(p.Name, Session.Project.Name, StringComparison.OrdinalIgnoreCase))
            ?? new RemoteProject(targetHost, Session.Project.Id, Session.Project.Name, ws.Path)
            {
                IsGitRepository = Session.Project.IsGitRepository,
                DefaultBranch = ws.Branch ?? Session.Project.DefaultBranch,
            };
        errorMessage = null;
        return true;
    }

    private void RebuildProjectSessions()
    {
        ClearProjectSessions();
        foreach (var item in Session.Project.Sessions)
        {
            ProjectSessions.Add(new SessionSwitchItemViewModel(item, RemoteSession.HasSameIdentity(item, Session), SelectSession));
        }
        OnPropertyChanged(nameof(SessionsBadgeText));
    }

    private void ClearProjectSessions()
    {
        foreach (var row in ProjectSessions) row.Dispose();
        ProjectSessions.Clear();
    }

    private void SelectSession(RemoteSession target)
    {
        IsSessionsSheetOpen = false;
        if (RemoteSession.HasSameIdentity(target, Session)) return;
        _navigator.ReplaceSession(target);
    }

    private void WatchSiblings()
    {
        UnwatchSiblings();
        foreach (var sibling in Session.Project.Sessions)
        {
            if (RemoteSession.HasSameIdentity(sibling, Session)) continue;
            sibling.PropertyChanged += OnSiblingChanged;
            _watchedSiblings.Add(sibling);
        }
    }

    private void UnwatchSiblings()
    {
        foreach (var sibling in _watchedSiblings) sibling.PropertyChanged -= OnSiblingChanged;
        _watchedSiblings.Clear();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RemoteSession.Title):
                OnPropertyChanged(nameof(Title));
                break;
            case nameof(RemoteSession.WorkspaceBranch):
            case nameof(RemoteSession.WorkspaceId):
            case nameof(RemoteSession.OriginDevice):
            case nameof(RemoteSession.OriginDeviceId):
            case nameof(RemoteSession.OriginSession):
            case nameof(RemoteSession.OriginSessionId):
            case nameof(RemoteSession.ExecutionHostId):
            case nameof(RemoteSession.ExecutionHostName):
            case nameof(RemoteSession.ExecutionHostIsCloud):
            case nameof(RemoteSession.ParentItemId):
                OnPropertyChanged(nameof(ActiveBranchName));
                OnPropertyChanged(nameof(ShortBranchName));
                OnPropertyChanged(nameof(HasShortBranch));
                OnPropertyChanged(nameof(OriginText));
                OnPropertyChanged(nameof(HasOrigin));
                OnPropertyChanged(nameof(ParentSession));
                OnPropertyChanged(nameof(HasParentSession));
                OnPropertyChanged(nameof(IsOnRemoteWorktree));
                OnPropertyChanged(nameof(ShowCrossDeviceStrip));
                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(BranchesBadgeText));
                if (IsBranchesSheetOpen) RebuildWorkspaceBranches();
                break;
            case nameof(RemoteSession.Activity):
                SyncFromSession();
                break;
        }
    }

    private void OnSiblingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteSession.Activity)) NotifyAttentionChanged();
    }

    private void OnProjectSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        WatchSiblings();
        NotifyAttentionChanged();
        OnPropertyChanged(nameof(SessionsBadgeText));
        if (IsSessionsSheetOpen) RebuildProjectSessions();
        if (IsBranchesSheetOpen) RebuildWorkspaceBranches();
    }

    private void OnProjectWorkspacesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(BranchesBadgeText));
        if (IsBranchesSheetOpen) RebuildWorkspaceBranches();
    }

    private void NotifyAttentionChanged()
    {
        OnPropertyChanged(nameof(OtherAttentionCount));
        OnPropertyChanged(nameof(HasOtherAttention));
        OnPropertyChanged(nameof(OtherAttentionText));
    }

    private static string Text(MobileLangResourceKind kind) => MobileLangResources.Get(kind);
}

public sealed partial class SessionBranchItemViewModel : ObservableObject
{
    private readonly Action _openFiles;
    private readonly Action _openChanges;
    private readonly Func<Task>? _fetchBack;
    private readonly Action? _remove;

    public SessionBranchItemViewModel(
        string title,
        string subtitle,
        bool isDefault,
        bool isCurrent,
        string? taskKey,
        string sessionCountText,
        bool canBrowseFiles,
        bool canViewChanges,
        Action openFiles,
        Action openChanges,
        bool isDelegated = false,
        string? deviceName = null,
        bool deviceIsCloud = false,
        WorkspaceSyncState syncState = WorkspaceSyncState.None,
        Func<Task>? fetchBack = null,
        Action? remove = null)
    {
        Title = title;
        Subtitle = subtitle;
        IsDefault = isDefault;
        IsCurrent = isCurrent;
        TaskKey = taskKey;
        SessionCountText = sessionCountText;
        CanBrowseFiles = canBrowseFiles;
        CanViewChanges = canViewChanges;
        _openFiles = openFiles;
        _openChanges = openChanges;
        IsDelegated = isDelegated;
        DeviceName = deviceName;
        DeviceIsCloud = deviceIsCloud;
        SyncState = syncState;
        _fetchBack = fetchBack;
        _remove = remove;
    }

    public string Title { get; }
    public string Subtitle { get; }
    public bool IsDefault { get; }
    public bool IsWorktree => !IsDefault;
    public bool IsCurrent { get; }
    public bool IsDelegated { get; }
    public string? DeviceName { get; }
    public bool HasDevice => !string.IsNullOrWhiteSpace(DeviceName);
    public bool DeviceIsCloud { get; }
    public SvgDocument DeviceIcon => DeviceIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public WorkspaceSyncState SyncState { get; }
    public string? SyncBadgeText => SyncState switch
    {
        WorkspaceSyncState.Fetched => MobileLangResources.Get(MobileLangResourceKind.WorkspaceFetchedBadge),
        WorkspaceSyncState.Merged => MobileLangResources.Get(MobileLangResourceKind.WorkspaceMergedBadge),
        WorkspaceSyncState.Unfetched or WorkspaceSyncState.Active when HasDevice => MobileLangResources.Get(MobileLangResourceKind.WorkspacePendingFetchBadge),
        _ => null,
    };
    public bool HasSyncBadge => !string.IsNullOrWhiteSpace(SyncBadgeText);
    public bool IsSyncSuccess => SyncState is WorkspaceSyncState.Fetched or WorkspaceSyncState.Merged;
    public string? TaskKey { get; }
    public bool HasTaskKey => !string.IsNullOrWhiteSpace(TaskKey);
    public string SessionCountText { get; }
    public bool CanBrowseFiles { get; }
    public bool CanViewChanges { get; }
    public bool CanFetchBack => _fetchBack is not null;
    public bool CanRemove => _remove is not null;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FetchBackLabel))]
    public partial bool IsFetchingBack { get; set; }
    public string FetchBackLabel => MobileLangResources.Get(
        IsFetchingBack ? MobileLangResourceKind.WorkspaceFetchingBack : MobileLangResourceKind.WorkspaceFetchBackAction);

    [RelayCommand]
    private void BrowseFiles() => _openFiles();

    [RelayCommand]
    private void ViewChanges() => _openChanges();

    [RelayCommand]
    private Task FetchBackAsync() => _fetchBack is not null ? _fetchBack() : Task.CompletedTask;

    [RelayCommand]
    private void Remove() => _remove?.Invoke();
}

public sealed class SessionGitBranchItemViewModel(RemoteBranchOption branch)
{
    public string Name { get; } = branch.Name;
    public bool IsRemote { get; } = branch.IsRemote;
    public bool IsCurrent { get; } = branch.IsCurrent;
    public string? OccupiedBy { get; } = branch.OccupiedBy;
    public bool HasOccupiedBy => !string.IsNullOrWhiteSpace(OccupiedBy);
    public string KindLabel => MobileLangResources.Get(IsRemote
        ? MobileLangResourceKind.SessionBranchesRemote
        : MobileLangResourceKind.SessionBranchesLocal);
}

public sealed partial class SessionSwitchItemViewModel : ObservableObject, IDisposable
{
    private readonly Action<RemoteSession> _select;

    public SessionSwitchItemViewModel(RemoteSession session, bool isCurrent, Action<RemoteSession> select)
    {
        Session = session;
        IsCurrent = isCurrent;
        _select = select;
        var agent = session.AgentId is null ? null : session.Project.Host.Agents.FirstOrDefault(a => a.Id == session.AgentId);
        IsAgent = session.Kind == SessionKind.Agent;
        Initial = agent?.Initial ?? (IsAgent ? "A" : "");
        Tint = agent is not null ? UiBrush.TryParse(agent.Color) : null;
        session.PropertyChanged += OnSessionChanged;
    }

    public RemoteSession Session { get; }
    public bool IsCurrent { get; }
    public bool IsAgent { get; }
    public bool IsTerminal => !IsAgent;
    public string Initial { get; }
    public UiBrush? Tint { get; }
    public string Title => Session.Title;
    public bool IsGui => Session.IsGui;
    public string? BranchText
    {
        get
        {
            var raw = Session.WorkspaceBranch ?? Session.Project.DefaultBranch;
            var s = ProjectWorkspace.FormatShortBranchName(raw);
            return string.IsNullOrEmpty(s) ? raw : s;
        }
    }
    public bool HasBranch => !string.IsNullOrWhiteSpace(BranchText);
    public string? ExecutionDeviceName => Session.IsExecutedRemotely ? Session.ExecutionHostName : null;
    public bool HasExecutionDevice => !string.IsNullOrWhiteSpace(ExecutionDeviceName);
    public SvgDocument ExecutionDeviceIcon => Session.ExecutionHostIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string? OriginText => SessionRowViewModel.OriginOf(Session);
    public bool HasOrigin => !string.IsNullOrWhiteSpace(OriginText);
    public string? Preview => Session.Preview ?? Session.Detail;
    public bool HasPreview => !string.IsNullOrWhiteSpace(Preview);
    public bool IsWaiting => Session.Activity == SessionActivity.Waiting;
    public bool IsWorking => Session.Activity == SessionActivity.Working;
    public bool IsError => Session.Activity == SessionActivity.Error;
    public bool HasStatus => Session.Activity != SessionActivity.Idle;
    public string StatusText => SessionRowViewModel.StatusOf(Session.Activity);

    [RelayCommand]
    private void Select() => _select(Session);

    public void Dispose() => Session.PropertyChanged -= OnSessionChanged;

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => OnPropertyChanged(string.Empty);
}
