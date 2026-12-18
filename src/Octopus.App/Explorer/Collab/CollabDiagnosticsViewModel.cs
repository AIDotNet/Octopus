using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Common;
using Octopus.App.Common.Abstractions;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Storage;
using TKCode.Arc;

namespace Octopus.App.Explorer.Collab;

/// <summary>One task row inside the Collab Runtime Diagnostics panel.</summary>
public sealed partial class CollabDiagnosticTaskRowViewModel : ObservableObject
{
    private readonly Func<string, Task> _cancel;
    private readonly Action<string> _focus;
    private readonly bool _canCancel;

    public CollabDiagnosticTaskRowViewModel(
        CollabTaskDiagnostic diagnostic,
        Func<string, Task> cancel,
        Action<string> focus,
        bool canCancel = true)
    {
        Diagnostic = diagnostic;
        _cancel = cancel;
        _focus = focus;
        _canCancel = canCancel;
    }

    public CollabTaskDiagnostic Diagnostic { get; }
    public string TaskId => Diagnostic.TaskId;
    public string TargetItemId => Diagnostic.TargetItemId;
    public string Title => Diagnostic.Title;
    public string AgentId => Diagnostic.TargetAgentId;
    public string StatusLabel => CollabMetricFormat.TaskStatusLabel(Diagnostic.Status);
    public BadgeTone StatusTone => CollabMetricFormat.TaskStatusTone(Diagnostic.Status);
    public bool HasOutcome => !string.IsNullOrWhiteSpace(Diagnostic.Outcome);
    public string OutcomeText => Diagnostic.Outcome ?? "";
    public bool HasWorktreeBranch => !string.IsNullOrWhiteSpace(Diagnostic.WorktreeBranch);
    public string WorktreeBranch => Diagnostic.WorktreeBranch ?? "";
    public bool HasSummary => !string.IsNullOrWhiteSpace(Diagnostic.Summary);
    public string SummaryPreview
    {
        get
        {
            var raw = Diagnostic.Summary?.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (string.IsNullOrWhiteSpace(raw)) return "";
            const int max = 100;
            return raw.Length <= max ? raw : raw[..(max - 1)].TrimEnd() + "…";
        }
    }

    public string MetricsText => CollabMetricFormat.FormatSummaryLine(
        Diagnostic.Telemetry?.TotalTokens ?? 0,
        Diagnostic.Telemetry?.CostAmount,
        Diagnostic.Telemetry?.CostCurrency,
        Diagnostic.ElapsedDuration);
    public bool HasMetrics => !string.IsNullOrWhiteSpace(MetricsText);
    public bool CanCancel => _canCancel && !Diagnostic.IsFinished;
    public bool CanFocus => !string.IsNullOrWhiteSpace(Diagnostic.TargetItemId);

    [RelayCommand]
    private Task CancelAsync() => _cancel(TaskId);

    [RelayCommand]
    private void Focus() => _focus(TargetItemId);
}

/// <summary>One batch card with nested member tasks inside the Collab Runtime Diagnostics panel.</summary>
public sealed partial class CollabDiagnosticBatchRowViewModel : ObservableObject
{
    private readonly Func<string, Task> _resume;
    private readonly Func<string, Task> _cancelBatch;

    public CollabDiagnosticBatchRowViewModel(
        CollabBatchDiagnostic diagnostic,
        IReadOnlyList<CollabDiagnosticTaskRowViewModel> members,
        Func<string, Task> resume,
        Func<string, Task> cancelBatch)
    {
        Diagnostic = diagnostic;
        Members = members;
        _resume = resume;
        _cancelBatch = cancelBatch;
    }

    public CollabBatchDiagnostic Diagnostic { get; }
    public IReadOnlyList<CollabDiagnosticTaskRowViewModel> Members { get; }
    public string BatchId => Diagnostic.BatchId;
    public string Title => Diagnostic.Title;
    public bool IsHumanOwned => Diagnostic.IsHumanOwned;
    public string JoinPolicyText => Diagnostic.JoinPolicy.ToKey();

    public string StateLabel =>
        Diagnostic.Paused || Diagnostic.State == CollabBatchState.Paused
            ? AppLangResources.Get(AppLangResourceKind.CollabDiagBatchPaused)
            : Diagnostic.State switch
            {
                CollabBatchState.Open => AppLangResources.Get(AppLangResourceKind.CollabDiagBatchOpen),
                CollabBatchState.Sealed => AppLangResources.Get(AppLangResourceKind.CollabDiagBatchSealed),
                CollabBatchState.Settled => AppLangResources.Get(AppLangResourceKind.CollabDiagBatchSettled),
                CollabBatchState.Cancelled => AppLangResources.Get(AppLangResourceKind.CollabDiagBatchCancelled),
                _ => Diagnostic.State.ToKey(),
            };

    public BadgeTone StateTone =>
        Diagnostic.Paused || Diagnostic.State == CollabBatchState.Paused
            ? BadgeTone.Warning
            : Diagnostic.State switch
            {
                CollabBatchState.Settled => BadgeTone.Success,
                CollabBatchState.Cancelled => BadgeTone.Neutral,
                CollabBatchState.Sealed => BadgeTone.Info,
                _ => BadgeTone.Neutral,
            };

    public string ProgressText => AppLangResources.Format(
        AppLangResourceKind.CollabDiagBatchProgressFormat,
        Diagnostic.Evaluation.Settled,
        Math.Max(Diagnostic.Evaluation.Expected, Diagnostic.Members.Count));

    public string MetricsText => CollabMetricFormat.FormatSummaryLine(
        Diagnostic.TotalTokens,
        Diagnostic.TotalCostUsd,
        "USD",
        duration: null);
    public bool HasMetrics => !string.IsNullOrWhiteSpace(MetricsText);
    public bool CanResume => Diagnostic.CanResume;
    public bool CanCancel => Diagnostic.CanCancel;

    [RelayCommand]
    private Task ResumeAsync() => _resume(BatchId);

    [RelayCommand]
    private Task CancelBatchAsync() => _cancelBatch(BatchId);
}

/// <summary>Read-only runtime diagnostics panel with safe Cancel Task / Resume Batch / Bubbled Approval controls.</summary>
public sealed partial class CollabDiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly ICollabCoordinator? _collab;
    private readonly IProjectService? _projects;
    private readonly ICollabFanOutLauncher? _fanOut;
    private readonly IWorkspaceConvergenceService? _convergence;
    private readonly IDialogService? _dialogs;
    private readonly IGitService? _git;
    private readonly IItemOpener? _opener;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly ISessionStatsStore? _sessionStats;
    private readonly IItemActivityService? _activity;
    private string? _projectId;
    private bool _isActive;
    private bool _dirty;
    private bool _refreshQueued;
    private bool _disposed;

    public CollabDiagnosticsViewModel(
        ICollabCoordinator? collab = null,
        IProjectService? projects = null,
        ICollabFanOutLauncher? fanOut = null,
        IWorkspaceConvergenceService? convergence = null,
        IDialogService? dialogs = null,
        IGitService? git = null,
        IItemOpener? opener = null,
        ISessionTelemetryService? telemetry = null,
        ISessionStatsStore? sessionStats = null,
        IItemActivityService? activity = null)
    {
        _collab = collab;
        _projects = projects;
        _fanOut = fanOut;
        _convergence = convergence;
        _dialogs = dialogs;
        _git = git;
        _opener = opener;
        _telemetry = telemetry;
        _sessionStats = sessionStats;
        _activity = activity;

        _collab?.Changed += OnCollabChanged;
        _activity?.Changed += OnActivityChanged;
        if (_projects is not null)
        {
            _projects.Changed += OnProjectsChanged;
            _projectId = _projects.Current?.Id;
        }
        RefreshCountsOnly();
    }

    public ObservableCollection<CollabBubbledApprovalViewModel> PendingApprovals { get; } = [];
    public ObservableCollection<CollabDiagnosticBatchRowViewModel> Batches { get; } = [];
    public ObservableCollection<CollabDiagnosticTaskRowViewModel> StandaloneTasks { get; } = [];

    [ObservableProperty] public partial int ActiveTaskCount { get; private set; }
    [ObservableProperty] public partial int PendingExpectationCount { get; private set; }
    [ObservableProperty] public partial int ActiveWakeupCount { get; private set; }
    [ObservableProperty] public partial int PendingApprovalCount { get; private set; }
    [ObservableProperty] public partial int AttentionCount { get; private set; }
    [ObservableProperty] public partial string? ActionFeedback { get; private set; }

    public bool HasAttentionCount => AttentionCount > 0;
    public string AttentionCountText => AttentionCount.ToString(CultureInfo.CurrentCulture);
    public bool HasApprovals => PendingApprovals.Count > 0;
    public bool HasBatches => Batches.Count > 0;
    public bool HasStandaloneTasks => StandaloneTasks.Count > 0;
    public bool ShowEmpty => !HasApprovals && !HasBatches && !HasStandaloneTasks;
    public bool HasActionFeedback => !string.IsNullOrWhiteSpace(ActionFeedback);
    public bool CanOpenFanOut => ResolveProject() is { } p && ProjectLocation.IsOnThisComputer(p) && _fanOut is not null;
    public bool CanOpenConvergence => ResolveProject() is { } p && ProjectLocation.IsOnThisComputer(p) && p.Workspaces.Count > 0 && _convergence is not null && _dialogs is not null && _git is not null;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value)
            {
                _dirty = false;
                Refresh();
            }
        }
    }

    public void SetProject(string? projectId)
    {
        if (string.Equals(_projectId, projectId, StringComparison.Ordinal)) return;
        _projectId = projectId;
        ActionFeedback = null;
        if (_isActive)
        {
            Refresh();
        }
        else
        {
            _dirty = true;
            RefreshCountsOnly();
        }
        OnPropertyChanged(nameof(CanOpenFanOut));
        OnPropertyChanged(nameof(CanOpenConvergence));
    }

    [RelayCommand]
    public void Refresh()
    {
        if (_disposed) return;
        _dirty = false;

        var projectId = _projectId ?? _projects?.Current?.Id;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            ClearCollections();
            ApplySummaryCounts(0, 0, 0, 0, 0);
            NotifyCollectionFlags();
            return;
        }

        var snapshot = BuildSnapshot(projectId, out var remoteMirroredTaskIds);
        if (snapshot is null)
        {
            ClearCollections();
            ApplySummaryCounts(0, 0, 0, 0, 0);
            NotifyCollectionFlags();
            return;
        }
        ApplySnapshot(snapshot, remoteMirroredTaskIds);
    }

    [RelayCommand]
    private async Task OpenFanOutAsync()
    {
        if (_fanOut is null || ResolveProject() is not { } project) return;
        var res = await _fanOut.PromptAndDispatchAsync(project);
        if (res is { Succeeded: true })
        {
            Refresh();
        }
    }

    [RelayCommand]
    private async Task OpenConvergenceAsync()
    {
        if (_convergence is null || _dialogs is null || _git is null || ResolveProject() is not { } project) return;
        await _dialogs.ShowWorktreeConvergenceAsync(
            project,
            _convergence,
            _git,
            _opener,
            openDiff: null,
            switchToWorkspace: wsId =>
            {
                var target = project.Items.FirstOrDefault(i => string.Equals(i.WorkspaceId, wsId, StringComparison.Ordinal));
                if (target is not null) FocusSession(target.Id);
            },
            collab: _collab,
            telemetry: _telemetry,
            sessionStats: _sessionStats);
        Refresh();
    }

    public async Task<bool> CancelTaskAsync(string taskId)
    {
        if (_collab is null || string.IsNullOrWhiteSpace(taskId)) return false;
        var cancelled = await _collab.CancelTaskAsync(taskId, "Cancelled by user from Collab Diagnostics.");
        Refresh();
        return cancelled;
    }

    public async Task<bool> ResumeBatchAsync(string batchId)
    {
        if (_collab is null || string.IsNullOrWhiteSpace(batchId)) return false;
        var resumed = await _collab.ResumeBatchAsHumanAsync(batchId, "Resumed by user from Collab Diagnostics.");
        Refresh();
        return resumed;
    }

    public async Task<bool> CancelBatchAsync(string batchId)
    {
        if (_collab is null || string.IsNullOrWhiteSpace(batchId)) return false;
        var cancelled = await _collab.CancelBatchAsHumanAsync(batchId, "Cancelled by user from Collab Diagnostics.");
        Refresh();
        return cancelled;
    }

    private void FocusSession(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        if (Composition.AppHost.Services.GetService(typeof(Windows.IDetachedWindowService)) is Windows.IDetachedWindowService detached
            && detached.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(itemId)))
        {
            return;
        }
        _projects?.ActivateItem(itemId);
    }

    private Project? ResolveProject()
    {
        if (_projects is null) return null;
        if (!string.IsNullOrWhiteSpace(_projectId))
        {
            return _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, _projectId, StringComparison.Ordinal))
                ?? _projects.Current;
        }
        return _projects.Current;
    }

    private CollabProjectDiagnosticsSnapshot? BuildSnapshot(string projectId, out HashSet<string>? remoteMirroredTaskIds)
    {
        remoteMirroredTaskIds = null;
        var baseSnap = _collab?.GetProjectDiagnosticsSnapshot(projectId);
        var project = ResolveProject();
        if (project is null || !ProjectLocation.IsOnRemoteHost(project))
        {
            return baseSnap;
        }

        var existingTargetIds = new HashSet<string>(StringComparer.Ordinal);
        if (baseSnap is not null)
        {
            foreach (var t in baseSnap.Tasks)
            {
                if (!string.IsNullOrWhiteSpace(t.TargetItemId)) existingTargetIds.Add(t.TargetItemId);
            }
            foreach (var b in baseSnap.Batches)
            {
                foreach (var m in b.Members)
                {
                    if (!string.IsNullOrWhiteSpace(m.TargetItemId)) existingTargetIds.Add(m.TargetItemId);
                }
            }
        }

        var mirroredTasks = new List<CollabTaskDiagnostic>();
        foreach (var item in project.Items)
        {
            if (item.Kind != ProjectItemKind.Agent) continue;
            if (existingTargetIds.Contains(item.Id)) continue;
            var isChildOrDelegated = !string.IsNullOrWhiteSpace(item.ParentItemId)
                || !string.IsNullOrWhiteSpace(item.CollabOriginDevice);
            if (!isChildOrDelegated) continue;

            var ws = item.WorkspaceId is { Length: > 0 } wid
                ? project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, wid, StringComparison.Ordinal))
                : null;
            var status = MapRemoteItemStatus(item);
            var outcome = item.LastOutcome switch
            {
                SessionOutcome.Completed => "completed",
                SessionOutcome.Error => "failed",
                SessionOutcome.Cancelled => "cancelled",
                _ => null,
            };
            var taskId = "remote-item:" + item.Id;
            (remoteMirroredTaskIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(taskId);
            mirroredTasks.Add(new CollabTaskDiagnostic(
                TaskId: taskId,
                CallerItemId: item.ParentItemId ?? item.CollabOriginSessionId ?? "",
                TargetItemId: item.Id,
                TargetAgentId: item.AgentId ?? "agent",
                Title: item.DisplayTitle,
                Goal: "",
                Isolation: ws is not null ? CollabIsolationMode.Worktree : CollabIsolationMode.Shared,
                Status: status,
                Outcome: outcome,
                ExitReason: null,
                LatestActivity: null,
                Summary: ws is not null ? ws.DisplayName : item.CollabOriginDevice,
                BatchId: null,
                Stage: null,
                WorkspaceId: item.WorkspaceId,
                WorktreeBranch: ws?.DisplayName,
                WorktreePath: ws?.Path,
                ThreadId: null,
                AccountId: null,
                SourceSnapshotId: null,
                CreatedAt: item.CreatedAt,
                CompletedAt: item.LastCompletedAt,
                IsHumanOwned: false,
                PendingExpectationCount: 0,
                ActiveWakeupCount: 0,
                Telemetry: null));
        }

        if (mirroredTasks.Count == 0)
        {
            return baseSnap;
        }

        var mergedTasks = baseSnap is null
            ? mirroredTasks
            : [.. baseSnap.Tasks, .. mirroredTasks];
        mergedTasks = [.. mergedTasks
            .OrderBy(t => t.IsFinished)
            .ThenByDescending(t => t.CreatedAt)];
        return new CollabProjectDiagnosticsSnapshot(
            projectId,
            DateTimeOffset.UtcNow,
            baseSnap?.Batches ?? [],
            mergedTasks,
            baseSnap?.PendingApprovals ?? [],
            baseSnap?.PendingExpectationCount ?? 0,
            baseSnap?.ActiveWakeupCount ?? 0);
    }

    private CollabTaskStatus MapRemoteItemStatus(ProjectItem item)
    {
        var act = _activity?.Of(item.Id) ?? ItemActivity.Idle;
        if (act == ItemActivity.Working) return CollabTaskStatus.Running;
        if (act == ItemActivity.Waiting) return CollabTaskStatus.WaitingApproval;
        if (act == ItemActivity.Error) return CollabTaskStatus.Failed;
        if (act == ItemActivity.Done) return CollabTaskStatus.Completed;
        return item.LastOutcome switch
        {
            SessionOutcome.Completed => CollabTaskStatus.Completed,
            SessionOutcome.Error => CollabTaskStatus.Failed,
            SessionOutcome.Cancelled => CollabTaskStatus.Cancelled,
            _ => CollabTaskStatus.Queued,
        };
    }

    private void ApplySnapshot(CollabProjectDiagnosticsSnapshot snapshot, HashSet<string>? remoteMirroredTaskIds = null)
    {
        PendingApprovals.Clear();
        foreach (var approval in snapshot.PendingApprovals)
        {
            PendingApprovals.Add(new CollabBubbledApprovalViewModel(approval, FocusSession));
        }

        var batchTaskIds = new HashSet<string>(StringComparer.Ordinal);
        Batches.Clear();
        foreach (var batch in snapshot.Batches)
        {
            var memberRows = new List<CollabDiagnosticTaskRowViewModel>(batch.Members.Count);
            foreach (var member in batch.Members)
            {
                batchTaskIds.Add(member.TaskId);
                var canCancel = remoteMirroredTaskIds is null || !remoteMirroredTaskIds.Contains(member.TaskId);
                memberRows.Add(new CollabDiagnosticTaskRowViewModel(member, CancelTaskAsync, FocusSession, canCancel));
            }
            Batches.Add(new CollabDiagnosticBatchRowViewModel(batch, memberRows, ResumeBatchAsync, CancelBatchAsync));
        }

        StandaloneTasks.Clear();
        foreach (var task in snapshot.Tasks)
        {
            if (batchTaskIds.Contains(task.TaskId)) continue;
            var canCancel = remoteMirroredTaskIds is null || !remoteMirroredTaskIds.Contains(task.TaskId);
            StandaloneTasks.Add(new CollabDiagnosticTaskRowViewModel(task, CancelTaskAsync, FocusSession, canCancel));
        }

        ApplySummaryCounts(
            snapshot.ActiveTaskCount,
            snapshot.PendingExpectationCount,
            snapshot.ActiveWakeupCount,
            snapshot.PendingApprovalCount,
            snapshot.AttentionCount);
        NotifyCollectionFlags();
    }

    private void RefreshCountsOnly()
    {
        var projectId = _projectId ?? _projects?.Current?.Id;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            ApplySummaryCounts(0, 0, 0, 0, 0);
            return;
        }
        var snapshot = BuildSnapshot(projectId, out _);
        if (snapshot is null)
        {
            ApplySummaryCounts(0, 0, 0, 0, 0);
            return;
        }
        ApplySummaryCounts(
            snapshot.ActiveTaskCount,
            snapshot.PendingExpectationCount,
            snapshot.ActiveWakeupCount,
            snapshot.PendingApprovalCount,
            snapshot.AttentionCount);
    }

    private void ApplySummaryCounts(int activeTasks, int pending, int wakeups, int approvals, int attention)
    {
        ActiveTaskCount = activeTasks;
        PendingExpectationCount = pending;
        ActiveWakeupCount = wakeups;
        PendingApprovalCount = approvals;
        if (AttentionCount != attention)
        {
            AttentionCount = attention;
            OnPropertyChanged(nameof(HasAttentionCount));
            OnPropertyChanged(nameof(AttentionCountText));
        }
    }

    private void ClearCollections()
    {
        PendingApprovals.Clear();
        Batches.Clear();
        StandaloneTasks.Clear();
    }

    private void NotifyCollectionFlags()
    {
        OnPropertyChanged(nameof(HasApprovals));
        OnPropertyChanged(nameof(HasBatches));
        OnPropertyChanged(nameof(HasStandaloneTasks));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasActionFeedback));
        OnPropertyChanged(nameof(CanOpenFanOut));
        OnPropertyChanged(nameof(CanOpenConvergence));
    }

    private void OnCollabChanged(string? _)
    {
        if (_disposed) return;
        UiContext.Run(() =>
        {
            if (_disposed || _refreshQueued) return;
            _refreshQueued = true;
            UiContext.PostToUi(() =>
            {
                _refreshQueued = false;
                if (_disposed) return;
                if (_isActive)
                {
                    Refresh();
                }
                else
                {
                    _dirty = true;
                    RefreshCountsOnly();
                }
            }, UiDispatchPriority.Background);
        });
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_disposed) return;
        var project = ResolveProject();
        if (project is null || !ProjectLocation.IsOnRemoteHost(project)) return;
        if (project.Items.All(i => !string.Equals(i.Id, itemId, StringComparison.Ordinal))) return;
        OnCollabChanged(itemId);
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.Kind is ProjectChangeKind.CurrentProject or ProjectChangeKind.Projects or ProjectChangeKind.Workspaces or ProjectChangeKind.Items or ProjectChangeKind.ItemTitle)
        {
            UiContext.Run(() =>
            {
                if (_disposed) return;
                if (e.Kind == ProjectChangeKind.CurrentProject)
                {
                    SetProject(_projects?.Current?.Id);
                }
                else if (e.Kind is ProjectChangeKind.Items or ProjectChangeKind.ItemTitle)
                {
                    var current = ResolveProject();
                    if (current is not null && ProjectLocation.IsOnRemoteHost(current))
                    {
                        if (_isActive)
                        {
                            Refresh();
                        }
                        else
                        {
                            _dirty = true;
                            RefreshCountsOnly();
                        }
                    }
                }
                else
                {
                    OnPropertyChanged(nameof(CanOpenFanOut));
                    OnPropertyChanged(nameof(CanOpenConvergence));
                    if (_isActive && _dirty) Refresh();
                }
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _collab?.Changed -= OnCollabChanged;
        _activity?.Changed -= OnActivityChanged;
        _projects?.Changed -= OnProjectsChanged;
    }
}
