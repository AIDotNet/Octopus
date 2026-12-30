using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Acp.Protocol;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Tracks agent-launched background shells in <see cref="AwActivityTrayState.BackgroundShells"/> and converges
/// their lifecycle across <c>TaskStop</c>/<c>KillShell</c> tool calls, <c>TaskOutput</c>/<c>BashOutput</c>
/// polls, tailed output-file termination markers (e.g. <c>[killed]</c>, <c>[exited …]</c>, <c>[terminated]</c>),
/// tracked PID liveness checks, turn completion, and session disconnect (#522).
/// </summary>
internal sealed partial class AwBackgroundShellTracker : IDisposable
{
    internal enum TerminationKind
    {
        None,
        Stopped,
        Completed,
        Failed,
    }

    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultActiveOutputWindow = TimeSpan.FromSeconds(15);
    internal const int MaxLogLines = 300;
    private const int MaxReadBytesPerPoll = 32 * 1024;
    private const int MaxTrailingLineChars = 512;

    private sealed class TrackedShell
    {
        public required string Id { get; init; }

        public string? ToolCallId { get; set; }

        public string? TaskId { get; set; }

        public required string Command { get; set; }

        public string Status { get; set; } = "running";

        public int? ExitCode { get; set; }

        public int? Port { get; set; }

        public int? Pid { get; set; }

        public string? OutputFilePath { get; set; }

        public bool OutputFileObserved { get; set; }

        public long OutputFileOffset { get; set; }

        public string TrailingPartialLine { get; set; } = string.Empty;

        public DateTimeOffset LastOutputActivityUtc { get; set; }

        public List<AwBackgroundShellLogLine> Logs { get; } = [];

        public int UnreadCount { get; set; }

        public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);

        public bool IsFailed => string.Equals(Status, "failed", StringComparison.Ordinal);

        public bool IsStatusUnknown => string.Equals(Status, "ended", StringComparison.Ordinal);

        public bool NeedsPolling => IsRunning && (!string.IsNullOrWhiteSpace(OutputFilePath) || Pid is > 0);
    }

    private readonly record struct PollTarget(
        string Id,
        string? OutputFilePath,
        long OutputFileOffset,
        int? Pid,
        DateTimeOffset LastOutputActivityUtc);

    private readonly record struct PollOutcome(
        string Id,
        string? NewChunk,
        long NewOffset,
        bool FileMissing,
        DateTimeOffset? LastWriteUtc,
        bool? PidAlive,
        bool OutputHadBytes);

    private readonly AwActivityTrayState _tray;
    private readonly TimeProvider _timeProvider;
    private readonly Action<Action>? _dispatchUi;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly Func<bool> _isTurnActive;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _activeOutputWindow;
    private readonly Lock _gate = new();
    private readonly List<TrackedShell> _shells = [];

    private ITimer? _pollTimer;
    private int _pollInFlight;
    private volatile bool _disposed;

    public AwBackgroundShellTracker(
        AwActivityTrayState tray,
        TimeProvider? timeProvider = null,
        Action<Action>? dispatchUi = null,
        Func<int, bool>? isProcessAlive = null,
        Func<bool>? isTurnActive = null,
        TimeSpan? pollInterval = null,
        TimeSpan? activeOutputWindow = null)
    {
        _tray = tray ?? throw new ArgumentNullException(nameof(tray));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dispatchUi = dispatchUi;
        _isProcessAlive = isProcessAlive ?? IsOsProcessAlive;
        _isTurnActive = isTurnActive ?? (static () => false);
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _activeOutputWindow = activeOutputWindow ?? DefaultActiveOutputWindow;
    }

    internal bool IsPollerRunning
    {
        get
        {
            lock (_gate)
            {
                return _pollTimer is not null;
            }
        }
    }

    /// <summary>
    /// True when <paramref name="update"/> targets a tracked background shell (e.g. <c>TaskStop</c>,
    /// <c>KillShell</c>, <c>TaskOutput</c>, or a follow-up update for a tracked shell) so late convergence
    /// frames are never dropped by the orphan-turn guard.
    /// </summary>
    public bool Concerns(AcpToolCallUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_disposed || update.IsSubagentLaunch)
        {
            return false;
        }

        if (update.WorkflowAction is "background_stop" or "background_output")
        {
            return true;
        }

        lock (_gate)
        {
            if (_shells.Count == 0)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(update.ToolCallId)
                && _shells.Any(s => string.Equals(s.ToolCallId, update.ToolCallId, StringComparison.Ordinal)
                    || string.Equals(s.Id, update.ToolCallId, StringComparison.Ordinal)))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(update.BackgroundTaskId)
                && FindByTaskIdLocked(update.BackgroundTaskId) is not null)
            {
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Updates tracked background shells from a live (non-replay) ACP tool call update.
    /// Must be called on the UI thread.
    /// </summary>
    public bool TryHandleToolCall(AcpToolCallUpdate update, bool isTurnActive)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_disposed || update.IsSubagentLaunch)
        {
            return false;
        }

        if (string.Equals(update.WorkflowAction, "background_stop", StringComparison.Ordinal))
        {
            HandleBackgroundStopOnUi(update);
            return true;
        }

        if (string.Equals(update.WorkflowAction, "background_output", StringComparison.Ordinal))
        {
            HandleBackgroundOutputOnUi(update, isTurnActive);
            return true;
        }

        var existingByToolCall = FindByToolCallId(update.ToolCallId);
        var isBackgroundShellLaunch = update.IsBackground
            && (string.Equals(update.Kind, "execute", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(update.Command));
        if (isBackgroundShellLaunch || existingByToolCall is not null)
        {
            HandleBackgroundLaunchOrUpdateOnUi(update, existingByToolCall);
            return true;
        }

        // If the agent reads a tracked shell's output file via Read/View, inspect its contents for termination markers.
        TryConvergeFromReadOfOutputFileOnUi(update);
        return false;
    }

    /// <summary>
    /// Converges still-running background shells when a turn completes, cancels, or fails (#522).
    /// Shells with a verified alive PID or actively-writing output file remain running (and polled);
    /// shells with a dead PID, deleted output file, or termination marker converge immediately to stopped/exited;
    /// unverified shells without PID or active output settle honestly to "ended" (status unknown) so the spinner stops.
    /// Must be called on the UI thread.
    /// </summary>
    public void ConvergeBackgroundShellsOnTurnEnd()
    {
        if (_disposed)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        List<PollTarget>? targets;
        lock (_gate)
        {
            if (_shells.Count == 0)
            {
                StopPollerTimerLocked();
                return;
            }

            targets = SnapshotRunningTargetsLocked();
        }

        var outcomes = targets is { Count: > 0 } ? ExecutePoll(targets) : null;
        var changed = false;

        if (outcomes is not null)
        {
            changed |= ApplyPollOutcomesOnUi(outcomes, isTurnActive: false, now);
        }

        List<TrackedShell> changedShells = [];
        lock (_gate)
        {
            foreach (var shell in _shells)
            {
                if (!shell.IsRunning)
                {
                    continue;
                }

                // 1. Tracked PID takes precedence: alive PID stays running; dead PID converges to stopped.
                if (shell.Pid is { } pid and > 0)
                {
                    if (!_isProcessAlive(pid))
                    {
                        MarkStoppedLocked(shell);
                        changedShells.Add(shell);
                        changed = true;
                    }

                    continue;
                }

                // 2. Output file without PID: keep running only while an observed file is actively writing; otherwise settle honestly.
                if (!string.IsNullOrWhiteSpace(shell.OutputFilePath))
                {
                    var age = now - shell.LastOutputActivityUtc;
                    if (!shell.OutputFileObserved || age > _activeOutputWindow)
                    {
                        MarkTurnEndedLocked(shell);
                        changedShells.Add(shell);
                        changed = true;
                    }

                    continue;
                }

                // 3. Unverified shell with neither PID nor output file: settle honestly to turn-ended unknown state.
                MarkTurnEndedLocked(shell);
                changedShells.Add(shell);
                changed = true;
            }

            UpdatePollerTimerLocked();
        }

        if (changed)
        {
            foreach (var shell in changedShells)
            {
                SyncShellToTrayOnUi(shell);
            }

            _tray.NotifyDerivedChanged();
        }
    }

    /// <summary>
    /// Marks all running or turn-ended shells as session-ended when the ACP session closes or resets.
    /// Must be called on the UI thread.
    /// </summary>
    public void SettleForSessionEnd()
    {
        List<TrackedShell> updated = [];
        lock (_gate)
        {
            StopPollerTimerLocked();
            foreach (var shell in _shells)
            {
                if (shell.IsRunning || shell.IsStatusUnknown)
                {
                    shell.Status = "session_ended";
                    shell.Port = null;
                    updated.Add(shell);
                }
            }
        }

        foreach (var shell in updated)
        {
            SyncShellToTrayOnUi(shell);
        }

        if (updated.Count > 0)
        {
            _tray.NotifyDerivedChanged();
        }
    }

    /// <summary>Removes a background shell from tracking and the activity tray. Must be called on the UI thread.</summary>
    public bool Dismiss(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_gate)
        {
            var idx = _shells.FindIndex(s =>
                string.Equals(s.Id, id, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(s.TaskId) && string.Equals(s.TaskId, id, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(s.ToolCallId) && string.Equals(s.ToolCallId, id, StringComparison.Ordinal)));
            if (idx >= 0)
            {
                _shells.RemoveAt(idx);
            }

            UpdatePollerTimerLocked();
        }

        return _tray.DismissBackgroundShell(id);
    }

    /// <summary>Synchronously polls running shells (output files and PIDs) and applies updates on the UI thread.</summary>
    internal void PollRunningShellsNowOnUi()
    {
        if (_disposed)
        {
            return;
        }

        List<PollTarget>? targets;
        lock (_gate)
        {
            targets = SnapshotRunningTargetsLocked();
        }

        if (targets is not { Count: > 0 })
        {
            lock (_gate)
            {
                UpdatePollerTimerLocked();
            }

            return;
        }

        var outcomes = ExecutePoll(targets);
        if (ApplyPollOutcomesOnUi(outcomes, _isTurnActive(), _timeProvider.GetUtcNow()))
        {
            _tray.NotifyDerivedChanged();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopPollerTimerLocked();
            _shells.Clear();
        }
    }

    private void HandleBackgroundStopOnUi(AcpToolCallUpdate update)
    {
        var outputText = ExtractCombinedOutputText(update);
        var target = FindShellForFollowUp(update.BackgroundTaskId, update.ToolCallId, update.OutputFilePath, outputText);
        var failed = string.Equals(update.Status, "failed", StringComparison.OrdinalIgnoreCase);
        var hasTerminationOrGone = TryDetectTerminationMarker(outputText, out var markerKind, out var markerExitCode)
            || ContainsAlreadyStoppedHint(outputText)
            || ContainsAlreadyStoppedHint(update.Stderr);

        // Also converge any matching running BackgroundActivity row if the agent tracked the task via AcpAsyncTaskEvent.
        var stoppedActivity = TryStopMatchingBackgroundActivityOnUi(update.BackgroundTaskId);

        if (target is null)
        {
            if (stoppedActivity)
            {
                _tray.NotifyDerivedChanged();
            }

            return;
        }

        var changed = false;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(update.BackgroundTaskId) && string.IsNullOrWhiteSpace(target.TaskId))
            {
                target.TaskId = update.BackgroundTaskId;
            }

            AppendOutputLocked(target, outputText, update.Stderr, markUnread: false);

            if (!failed || hasTerminationOrGone)
            {
                if (hasTerminationOrGone && markerKind == TerminationKind.Completed)
                {
                    MarkCompletedLocked(target, markerExitCode ?? update.ExitCode ?? 0);
                }
                else
                {
                    MarkStoppedLocked(target);
                }

                changed = true;
            }

            UpdatePollerTimerLocked();
        }

        if (changed)
        {
            SyncShellToTrayOnUi(target);
            _tray.NotifyDerivedChanged();
        }
        else if (stoppedActivity)
        {
            _tray.NotifyDerivedChanged();
        }
    }

    private void HandleBackgroundOutputOnUi(AcpToolCallUpdate update, bool isTurnActive)
    {
        var outputText = ExtractCombinedOutputText(update);
        var target = FindShellForFollowUp(update.BackgroundTaskId, update.ToolCallId, update.OutputFilePath, outputText);
        if (target is null)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var structured = TryDetectStructuredTermination(update.RawOutput, out var structKind, out var structExitCode);
        var marker = TryDetectTerminationMarker(outputText, out var markerKind, out var markerExitCode);
        var isFailed = string.Equals(update.Status, "failed", StringComparison.OrdinalIgnoreCase);

        lock (_gate)
        {
            MergeMetadataLocked(target, update);
            if (!string.IsNullOrEmpty(outputText) || !string.IsNullOrEmpty(update.Stderr))
            {
                AppendOutputLocked(target, outputText, update.Stderr, markUnread: true);
                target.LastOutputActivityUtc = now;
            }

            if (structured)
            {
                ApplyTerminationLocked(target, structKind, structExitCode ?? update.ExitCode);
            }
            else if (marker)
            {
                ApplyTerminationLocked(target, markerKind, markerExitCode ?? update.ExitCode);
            }
            else if (update.ExitCode is { } exitCode)
            {
                if (exitCode != 0 || isFailed)
                {
                    MarkFailedLocked(target, exitCode);
                }
                else
                {
                    MarkCompletedLocked(target, 0);
                }
            }
            else if (isFailed)
            {
                if (ContainsAlreadyStoppedHint(outputText) || ContainsAlreadyStoppedHint(update.Stderr))
                {
                    MarkStoppedLocked(target);
                }
                else
                {
                    MarkFailedLocked(target, null);
                }
            }
            else if (target.IsStatusUnknown && isTurnActive)
            {
                target.Status = "running";
                target.LastOutputActivityUtc = now;
            }

            UpdatePollerTimerLocked();
        }

        SyncShellToTrayOnUi(target);
        _tray.NotifyDerivedChanged();

        // If the shell is still marked running and we have an output file or PID, check immediately in case it already exited.
        if (target.NeedsPolling)
        {
            PollRunningShellsNowOnUi();
        }
    }

    private void HandleBackgroundLaunchOrUpdateOnUi(AcpToolCallUpdate update, TrackedShell? existingByToolCall)
    {
        var now = _timeProvider.GetUtcNow();
        var outputText = ExtractCombinedOutputText(update);
        var structured = TryDetectStructuredTermination(update.RawOutput, out var structKind, out var structExitCode);
        var marker = TryDetectTerminationMarker(outputText, out var markerKind, out var markerExitCode);
        var isFailed = string.Equals(update.Status, "failed", StringComparison.OrdinalIgnoreCase);

        TrackedShell shell;
        lock (_gate)
        {
            shell = existingByToolCall
                ?? FindByTaskIdLocked(update.BackgroundTaskId)
                ?? CreateTrackedShellLocked(update, now);

            MergeMetadataLocked(shell, update);
            if (!string.IsNullOrEmpty(outputText) || !string.IsNullOrEmpty(update.Stderr))
            {
                AppendOutputLocked(shell, outputText, update.Stderr, markUnread: true);
                shell.LastOutputActivityUtc = now;
            }

            if (structured)
            {
                ApplyTerminationLocked(shell, structKind, structExitCode ?? update.ExitCode);
            }
            else if (marker)
            {
                ApplyTerminationLocked(shell, markerKind, markerExitCode ?? update.ExitCode);
            }
            else if (isFailed || (update.ExitCode is { } nonZero && nonZero != 0))
            {
                MarkFailedLocked(shell, update.ExitCode);
            }
            else if (string.Equals(update.Status, "completed", StringComparison.OrdinalIgnoreCase)
                && IsSynchronousCompletionWithoutBackgroundLaunch(update, shell, outputText))
            {
                MarkCompletedLocked(shell, update.ExitCode ?? 0);
            }

            UpdatePollerTimerLocked();
        }

        SyncShellToTrayOnUi(shell);
        _tray.NotifyDerivedChanged();

        if (shell.NeedsPolling)
        {
            PollRunningShellsNowOnUi();
        }
    }

    private void TryConvergeFromReadOfOutputFileOnUi(AcpToolCallUpdate update)
    {
        var candidatePaths = ExtractReadFilePaths(update);
        if (candidatePaths.Count == 0)
        {
            return;
        }

        var outputText = ExtractCombinedOutputText(update);
        if (string.IsNullOrWhiteSpace(outputText))
        {
            return;
        }

        if (!TryDetectTerminationMarker(outputText, out var markerKind, out var markerExitCode))
        {
            return;
        }

        TrackedShell? matched = null;
        lock (_gate)
        {
            foreach (var shell in _shells)
            {
                if (!shell.IsRunning || string.IsNullOrWhiteSpace(shell.OutputFilePath))
                {
                    continue;
                }

                foreach (var path in candidatePaths)
                {
                    if (PathsMatch(shell.OutputFilePath, path))
                    {
                        matched = shell;
                        break;
                    }
                }

                if (matched is not null)
                {
                    break;
                }
            }

            if (matched is not null)
            {
                AppendOutputLocked(matched, outputText, update.Stderr, markUnread: false);
                ApplyTerminationLocked(matched, markerKind, markerExitCode);
                UpdatePollerTimerLocked();
            }
        }

        if (matched is not null)
        {
            SyncShellToTrayOnUi(matched);
            _tray.NotifyDerivedChanged();
        }
    }

    private TrackedShell CreateTrackedShellLocked(AcpToolCallUpdate update, DateTimeOffset now)
    {
        var id = !string.IsNullOrWhiteSpace(update.ToolCallId)
            ? update.ToolCallId
            : (!string.IsNullOrWhiteSpace(update.BackgroundTaskId)
                ? update.BackgroundTaskId
                : $"shell-{_shells.Count + 1}");
        var shell = new TrackedShell
        {
            Id = id,
            ToolCallId = string.IsNullOrWhiteSpace(update.ToolCallId) ? null : update.ToolCallId,
            TaskId = string.IsNullOrWhiteSpace(update.BackgroundTaskId) ? null : update.BackgroundTaskId,
            Command = update.Command ?? update.Title ?? "Background Shell",
            OutputFilePath = string.IsNullOrWhiteSpace(update.OutputFilePath) ? null : update.OutputFilePath,
            Pid = update.BackgroundPid is > 0 ? update.BackgroundPid : null,
            LastOutputActivityUtc = now,
        };
        _shells.Insert(0, shell);
        return shell;
    }

    private static void MergeMetadataLocked(TrackedShell shell, AcpToolCallUpdate update)
    {
        if (!string.IsNullOrWhiteSpace(update.ToolCallId) && string.IsNullOrWhiteSpace(shell.ToolCallId))
        {
            shell.ToolCallId = update.ToolCallId;
        }

        if (!string.IsNullOrWhiteSpace(update.BackgroundTaskId))
        {
            shell.TaskId = update.BackgroundTaskId;
        }

        if (!string.IsNullOrWhiteSpace(update.Command))
        {
            shell.Command = update.Command;
        }
        else if (string.Equals(shell.Command, "Background Shell", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(update.Title))
        {
            shell.Command = update.Title;
        }

        if (!string.IsNullOrWhiteSpace(update.OutputFilePath)
            && !string.Equals(shell.OutputFilePath, update.OutputFilePath, StringComparison.Ordinal))
        {
            shell.OutputFilePath = update.OutputFilePath;
            shell.OutputFileObserved = false;
            shell.OutputFileOffset = 0;
            shell.TrailingPartialLine = string.Empty;
        }

        if (update.BackgroundPid is { } pid and > 0)
        {
            shell.Pid = pid;
        }
    }

    private bool TryStopMatchingBackgroundActivityOnUi(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        var changed = false;
        for (var i = 0; i < _tray.BackgroundActivities.Count; i++)
        {
            var item = _tray.BackgroundActivities[i];
            if (item.IsRunning && string.Equals(item.Id, taskId, StringComparison.OrdinalIgnoreCase))
            {
                _tray.BackgroundActivities[i] = item with { State = "stopped" };
                changed = true;
            }
        }

        return changed;
    }

    private TrackedShell? FindByToolCallId(string? toolCallId)
    {
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return null;
        }

        lock (_gate)
        {
            return _shells.FirstOrDefault(s =>
                string.Equals(s.ToolCallId, toolCallId, StringComparison.Ordinal)
                || string.Equals(s.Id, toolCallId, StringComparison.Ordinal));
        }
    }

    private TrackedShell? FindByTaskIdLocked(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        return _shells.FirstOrDefault(s =>
            (!string.IsNullOrWhiteSpace(s.TaskId) && string.Equals(s.TaskId, taskId, StringComparison.Ordinal))
            || string.Equals(s.Id, taskId, StringComparison.Ordinal))
            ?? _shells.FirstOrDefault(s =>
                (!string.IsNullOrWhiteSpace(s.TaskId) && string.Equals(s.TaskId, taskId, StringComparison.OrdinalIgnoreCase))
                || string.Equals(s.Id, taskId, StringComparison.OrdinalIgnoreCase));
    }

    private TrackedShell? FindShellForFollowUp(
        string? taskId,
        string? toolCallId,
        string? outputFilePath,
        string? outputText)
    {
        lock (_gate)
        {
            if (_shells.Count == 0)
            {
                return null;
            }

            if (FindByTaskIdLocked(taskId) is { } byTask)
            {
                return byTask;
            }

            if (!string.IsNullOrWhiteSpace(toolCallId))
            {
                var byTool = _shells.FirstOrDefault(s =>
                    string.Equals(s.ToolCallId, toolCallId, StringComparison.Ordinal)
                    || string.Equals(s.Id, toolCallId, StringComparison.Ordinal));
                if (byTool is not null)
                {
                    return byTool;
                }
            }

            if (!string.IsNullOrWhiteSpace(outputFilePath))
            {
                var byPath = _shells.FirstOrDefault(s =>
                    !string.IsNullOrWhiteSpace(s.OutputFilePath)
                    && PathsMatch(s.OutputFilePath, outputFilePath));
                if (byPath is not null)
                {
                    return byPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(outputText))
            {
                var byMention = _shells.FirstOrDefault(s =>
                    (!string.IsNullOrWhiteSpace(s.TaskId) && outputText.Contains(s.TaskId, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(s.OutputFilePath) && outputText.Contains(s.OutputFilePath, StringComparison.OrdinalIgnoreCase)));
                if (byMention is not null)
                {
                    return byMention;
                }
            }

            var active = _shells.Where(static s => s.IsRunning || s.IsStatusUnknown).ToList();
            if (string.IsNullOrWhiteSpace(taskId))
            {
                return active.FirstOrDefault(static s => s.IsRunning)
                    ?? active.FirstOrDefault()
                    ?? _shells.FirstOrDefault();
            }

            // When the launch call never reported a TaskId (only ToolCallId), an unambiguous single active shell
            // without a TaskId is the one targeted by follow-up TaskStop/TaskOutput.
            if (active.Count == 1 && string.IsNullOrWhiteSpace(active[0].TaskId))
            {
                return active[0];
            }

            return null;
        }
    }

    private List<PollTarget> SnapshotRunningTargetsLocked()
    {
        List<PollTarget> targets = [];
        foreach (var shell in _shells)
        {
            if (shell.NeedsPolling)
            {
                targets.Add(new PollTarget(
                    shell.Id,
                    shell.OutputFilePath,
                    shell.OutputFileOffset,
                    shell.Pid,
                    shell.LastOutputActivityUtc));
            }
        }

        return targets;
    }

    private void OnPollTimerTick(object? state)
    {
        if (_disposed || Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            List<PollTarget> targets;
            lock (_gate)
            {
                if (_disposed)
                {
                    StopPollerTimerLocked();
                    return;
                }

                targets = SnapshotRunningTargetsLocked();
                if (targets.Count == 0)
                {
                    StopPollerTimerLocked();
                    return;
                }
            }

            var outcomes = ExecutePoll(targets);
            var now = _timeProvider.GetUtcNow();
            var isTurnActive = _isTurnActive();

            void ApplyOnUi()
            {
                if (_disposed)
                {
                    return;
                }

                if (ApplyPollOutcomesOnUi(outcomes, isTurnActive, now))
                {
                    _tray.NotifyDerivedChanged();
                }
            }

            if (_dispatchUi is not null)
            {
                _dispatchUi(ApplyOnUi);
            }
            else
            {
                ApplyOnUi();
            }
        }
        finally
        {
            Volatile.Write(ref _pollInFlight, 0);
        }
    }

    private List<PollOutcome> ExecutePoll(List<PollTarget> targets)
    {
        var outcomes = new List<PollOutcome>(targets.Count);
        foreach (var target in targets)
        {
            string? chunk = null;
            var newOffset = target.OutputFileOffset;
            var fileMissing = false;
            DateTimeOffset? lastWriteUtc = null;
            var outputHadBytes = false;

            if (!string.IsNullOrWhiteSpace(target.OutputFilePath))
            {
                (chunk, newOffset, fileMissing, lastWriteUtc, outputHadBytes) = ReadOutputFileTail(
                    target.OutputFilePath,
                    target.OutputFileOffset);
            }

            bool? pidAlive = target.Pid is { } pid and > 0 ? _isProcessAlive(pid) : null;
            outcomes.Add(new PollOutcome(
                target.Id,
                chunk,
                newOffset,
                fileMissing,
                lastWriteUtc,
                pidAlive,
                outputHadBytes));
        }

        return outcomes;
    }

    private bool ApplyPollOutcomesOnUi(List<PollOutcome> outcomes, bool isTurnActive, DateTimeOffset now)
    {
        List<TrackedShell> changedShells = [];
        lock (_gate)
        {
            foreach (var outcome in outcomes)
            {
                var shell = _shells.FirstOrDefault(s => string.Equals(s.Id, outcome.Id, StringComparison.Ordinal));
                if (shell is null || !shell.IsRunning)
                {
                    continue;
                }

                var shellChanged = false;
                if (!outcome.FileMissing && !string.IsNullOrWhiteSpace(shell.OutputFilePath))
                {
                    shell.OutputFileObserved = true;
                }

                if (outcome.OutputHadBytes && outcome.NewChunk is not null)
                {
                    shell.OutputFileOffset = outcome.NewOffset;
                    var combinedForMarker = string.IsNullOrEmpty(shell.TrailingPartialLine)
                        ? outcome.NewChunk
                        : shell.TrailingPartialLine + outcome.NewChunk;
                    shell.TrailingPartialLine = ExtractTrailingPartialLine(combinedForMarker);
                    shell.LastOutputActivityUtc = now;
                    AppendOutputLocked(shell, outcome.NewChunk, stderr: null, markUnread: true);
                    shellChanged = true;

                    if (TryDetectTerminationMarker(combinedForMarker, out var markerKind, out var markerExitCode))
                    {
                        ApplyTerminationLocked(shell, markerKind, markerExitCode);
                        changedShells.Add(shell);
                        continue;
                    }
                }

                if (outcome.PidAlive == false)
                {
                    MarkStoppedLocked(shell);
                    changedShells.Add(shell);
                    continue;
                }

                if (outcome.FileMissing && shell.OutputFileObserved && outcome.PidAlive != true)
                {
                    MarkStoppedLocked(shell);
                    changedShells.Add(shell);
                    continue;
                }

                if (!isTurnActive
                    && shell.Pid is null
                    && !string.IsNullOrWhiteSpace(shell.OutputFilePath)
                    && now - shell.LastOutputActivityUtc > _activeOutputWindow)
                {
                    MarkTurnEndedLocked(shell);
                    changedShells.Add(shell);
                    continue;
                }

                if (shellChanged)
                {
                    changedShells.Add(shell);
                }
            }

            UpdatePollerTimerLocked();
        }

        foreach (var shell in changedShells)
        {
            SyncShellToTrayOnUi(shell);
        }

        return changedShells.Count > 0;
    }

    private void UpdatePollerTimerLocked()
    {
        if (_disposed)
        {
            StopPollerTimerLocked();
            return;
        }

        var needsPolling = _shells.Any(static s => s.NeedsPolling);
        if (needsPolling)
        {
            _pollTimer ??= _timeProvider.CreateTimer(OnPollTimerTick, state: null, _pollInterval, _pollInterval);
        }
        else
        {
            StopPollerTimerLocked();
        }
    }

    private void StopPollerTimerLocked()
    {
        var timer = _pollTimer;
        _pollTimer = null;
        timer?.Dispose();
    }

    private void SyncShellToTrayOnUi(TrackedShell shell)
    {
        AwBackgroundShellItem item;
        lock (_gate)
        {
            item = BuildShellItemLocked(shell);
        }

        var existingIndex = -1;
        for (var i = 0; i < _tray.BackgroundShells.Count; i++)
        {
            if (string.Equals(_tray.BackgroundShells[i].Id, item.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            _tray.BackgroundShells[existingIndex] = item;
        }
        else
        {
            _tray.BackgroundShells.Insert(0, item);
        }
    }

    private static AwBackgroundShellItem BuildShellItemLocked(TrackedShell shell) => new(
        Id: shell.Id,
        Command: shell.Command,
        StatusText: FormatStatusText(shell.Status, shell.ExitCode),
        IsRunning: shell.IsRunning,
        IsFailed: shell.IsFailed,
        Logs: shell.Logs.Count > 0 ? shell.Logs.ToArray() : null,
        Port: shell.IsRunning ? shell.Port : null,
        UnreadCount: shell.UnreadCount,
        ToolCallId: shell.ToolCallId,
        TaskId: shell.TaskId,
        OutputFilePath: shell.OutputFilePath,
        Pid: shell.Pid,
        Status: shell.Status,
        ExitCode: shell.ExitCode);

    private static string FormatStatusText(string status, int? exitCode) => status switch
    {
        "running" => AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashRunning),
        "failed" => AppLangResources.Format(AppLangResourceKind.AgentGuiBgBashFailed, exitCode ?? 1),
        "stopped" => AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashStopped),
        "ended" => AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashTurnEnded),
        "session_ended" => AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashSessionEnded),
        _ => AppLangResources.Format(AppLangResourceKind.AgentGuiBgBashExited, exitCode ?? 0),
    };

    private static void ApplyTerminationLocked(TrackedShell shell, TerminationKind kind, int? exitCode)
    {
        switch (kind)
        {
            case TerminationKind.Stopped:
                MarkStoppedLocked(shell);
                break;
            case TerminationKind.Failed:
                MarkFailedLocked(shell, exitCode);
                break;
            case TerminationKind.Completed:
                if (exitCode is { } nonZero && nonZero != 0)
                {
                    MarkFailedLocked(shell, nonZero);
                }
                else
                {
                    MarkCompletedLocked(shell, exitCode ?? 0);
                }

                break;
        }
    }

    private static void MarkStoppedLocked(TrackedShell shell)
    {
        shell.Status = "stopped";
        shell.Port = null;
    }

    private static void MarkTurnEndedLocked(TrackedShell shell)
    {
        if (!shell.IsRunning)
        {
            return;
        }

        shell.Status = "ended";
    }

    private static void MarkCompletedLocked(TrackedShell shell, int exitCode)
    {
        shell.Status = "completed";
        shell.ExitCode = exitCode;
        shell.Port = null;
    }

    private static void MarkFailedLocked(TrackedShell shell, int? exitCode)
    {
        shell.Status = "failed";
        shell.ExitCode = exitCode;
        shell.Port = null;
    }

    private static void AppendOutputLocked(TrackedShell shell, string? stdout, string? stderr, bool markUnread)
    {
        var added = 0;
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            added += AppendLogChunkLocked(shell, stdout, isError: false);
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            added += AppendLogChunkLocked(shell, stderr, isError: true);
        }

        if (markUnread && added > 0)
        {
            shell.UnreadCount += added;
        }
    }

    private static int AppendLogChunkLocked(TrackedShell shell, string text, bool isError)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var added = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (shell.Port is null && TryExtractPort(line) is { } detectedPort)
            {
                shell.Port = detectedPort;
            }

            shell.Logs.Add(new AwBackgroundShellLogLine(line, Timestamp: null, Severity: isError ? "error" : "normal"));
            added++;
        }

        if (shell.Logs.Count > MaxLogLines)
        {
            shell.Logs.RemoveRange(0, shell.Logs.Count - MaxLogLines);
        }

        return added;
    }

    private static (string? Chunk, long NewOffset, bool FileMissing, DateTimeOffset? LastWriteUtc, bool HadBytes) ReadOutputFileTail(
        string path,
        long currentOffset)
    {
        try
        {
            if (!File.Exists(path))
            {
                return (null, currentOffset, FileMissing: true, LastWriteUtc: null, HadBytes: false);
            }

            var lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var readOffset = currentOffset;
            if (length < readOffset)
            {
                readOffset = 0;
            }

            if (readOffset == 0 && length > MaxReadBytesPerPoll)
            {
                readOffset = length - MaxReadBytesPerPoll;
            }

            if (length <= readOffset)
            {
                return (null, readOffset, FileMissing: false, lastWriteUtc, HadBytes: false);
            }

            stream.Seek(readOffset, SeekOrigin.Begin);
            var toRead = (int)Math.Min(MaxReadBytesPerPoll, length - readOffset);
            var buffer = new byte[toRead];
            var totalRead = 0;
            while (totalRead < toRead)
            {
                var read = stream.Read(buffer, totalRead, toRead - totalRead);
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead == 0)
            {
                return (null, readOffset, FileMissing: false, lastWriteUtc, HadBytes: false);
            }

            var text = Encoding.UTF8.GetString(buffer, 0, totalRead);
            return (text, readOffset + totalRead, FileMissing: false, lastWriteUtc, HadBytes: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, currentOffset, FileMissing: true, LastWriteUtc: null, HadBytes: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, currentOffset, FileMissing: false, LastWriteUtc: null, HadBytes: false);
        }
    }

    private static string ExtractTrailingPartialLine(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var lastNewline = text.LastIndexOf('\n');
        var tail = lastNewline >= 0 ? text[(lastNewline + 1)..] : text;
        return tail.Length > MaxTrailingLineChars ? tail[^MaxTrailingLineChars..] : tail;
    }

    private static bool IsSynchronousCompletionWithoutBackgroundLaunch(
        AcpToolCallUpdate update,
        TrackedShell shell,
        string? outputText)
    {
        if (!string.IsNullOrWhiteSpace(shell.TaskId)
            || !string.IsNullOrWhiteSpace(shell.OutputFilePath)
            || shell.Pid is > 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(outputText)
            && (outputText.Contains("running in background", StringComparison.OrdinalIgnoreCase)
                || outputText.Contains("started in background", StringComparison.OrdinalIgnoreCase)
                || outputText.Contains("background process", StringComparison.OrdinalIgnoreCase)
                || outputText.Contains("background task", StringComparison.OrdinalIgnoreCase)
                || outputText.Contains("output is being written to", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return update.ExitCode == 0;
    }

    internal static bool TryDetectTerminationMarker(string? text, out TerminationKind kind, out int? exitCode)
    {
        kind = TerminationKind.None;
        exitCode = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // Check XML-style status tags from TaskOutput (e.g. <status>killed</status>, <exit_code>0</exit_code>).
        var xmlStatusMatch = XmlStatusTagRegex().Match(text);
        if (xmlStatusMatch.Success)
        {
            var rawStatus = xmlStatusMatch.Groups[1].Value.Trim();
            int? xmlExitCode = null;
            var xmlExitMatch = XmlExitCodeTagRegex().Match(text);
            if (xmlExitMatch.Success
                && int.TryParse(xmlExitMatch.Groups[1].Value.Trim(), CultureInfo.InvariantCulture, out var parsedXmlCode))
            {
                xmlExitCode = parsedXmlCode;
            }

            if (TryMapTerminalStatusString(rawStatus, xmlExitCode, out kind, out exitCode))
            {
                return true;
            }
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var trimmedEnd = normalized.TrimEnd();

        // Check the trailing suffix in case the runner appended "[killed]" or "[exited ...]" without a preceding newline.
        if (TryMatchBracketedMarkerAtEnd(trimmedEnd, out kind, out exitCode))
        {
            return true;
        }

        // Scan lines from the bottom up for standalone termination lines.
        var lines = trimmedEnd.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (TryMatchStandaloneLineMarker(line, out kind, out exitCode))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchBracketedMarkerAtEnd(string trimmedEnd, out TerminationKind kind, out int? exitCode)
    {
        kind = TerminationKind.None;
        exitCode = null;
        if (!trimmedEnd.EndsWith(']'))
        {
            return false;
        }

        var openBracket = trimmedEnd.LastIndexOf('[');
        if (openBracket < 0)
        {
            return false;
        }

        var token = trimmedEnd[openBracket..];
        return TryMatchBracketedToken(token, out kind, out exitCode);
    }

    private static bool TryMatchStandaloneLineMarker(string line, out TerminationKind kind, out int? exitCode)
    {
        kind = TerminationKind.None;
        exitCode = null;

        if (line.StartsWith('[') && line.EndsWith(']') && TryMatchBracketedToken(line, out kind, out exitCode))
        {
            return true;
        }

        var exitedLine = PlainExitedLineRegex().Match(line);
        if (exitedLine.Success)
        {
            if (int.TryParse(exitedLine.Groups[1].Value, CultureInfo.InvariantCulture, out var code))
            {
                exitCode = code;
                kind = code == 0 ? TerminationKind.Completed : TerminationKind.Failed;
                return true;
            }
        }

        var statusLine = KeyValueStatusLineRegex().Match(line);
        if (statusLine.Success && TryMapTerminalStatusString(statusLine.Groups[1].Value.Trim(), parsedExitCode: null, out kind, out exitCode))
        {
            return true;
        }

        return false;
    }

    private static bool TryMatchBracketedToken(string token, out TerminationKind kind, out int? exitCode)
    {
        kind = TerminationKind.None;
        exitCode = null;

        if (BracketedStoppedRegex().IsMatch(token))
        {
            kind = TerminationKind.Stopped;
            return true;
        }

        var exitedMatch = BracketedExitedRegex().Match(token);
        if (exitedMatch.Success)
        {
            if (exitedMatch.Groups[1].Success
                && int.TryParse(exitedMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var code))
            {
                exitCode = code;
                kind = code == 0 ? TerminationKind.Completed : TerminationKind.Failed;
            }
            else
            {
                kind = TerminationKind.Completed;
            }

            return true;
        }

        return false;
    }

    private static bool TryDetectStructuredTermination(JsonElement? rawOutput, out TerminationKind kind, out int? exitCode)
    {
        kind = TerminationKind.None;
        exitCode = null;
        if (rawOutput is not { ValueKind: JsonValueKind.Object } obj)
        {
            return false;
        }

        var parsedExitCode = TryGetInt(obj, "exitCode") ?? TryGetInt(obj, "exit_code");
        var status = TryGetString(obj, "status") ?? TryGetString(obj, "state");
        if (!string.IsNullOrWhiteSpace(status) && TryMapTerminalStatusString(status, parsedExitCode, out kind, out exitCode))
        {
            return true;
        }

        var runningFlag = TryGetBool(obj, "isRunning")
            ?? TryGetBool(obj, "running")
            ?? TryGetBool(obj, "is_running")
            ?? TryGetBool(obj, "alive");
        if (runningFlag == false)
        {
            exitCode = parsedExitCode;
            kind = parsedExitCode is { } ec
                ? (ec == 0 ? TerminationKind.Completed : TerminationKind.Failed)
                : TerminationKind.Stopped;
            return true;
        }

        return false;
    }

    private static bool TryMapTerminalStatusString(
        string status,
        int? parsedExitCode,
        out TerminationKind kind,
        out int? exitCode)
    {
        exitCode = parsedExitCode;
        switch (status.ToLowerInvariant())
        {
            case "killed":
            case "stopped":
            case "terminated":
            case "cancelled":
            case "canceled":
            case "aborted":
                kind = TerminationKind.Stopped;
                return true;
            case "completed":
            case "exited":
            case "done":
            case "finished":
                kind = parsedExitCode is { } nonZero && nonZero != 0
                    ? TerminationKind.Failed
                    : TerminationKind.Completed;
                return true;
            case "failed":
            case "error":
                kind = TerminationKind.Failed;
                return true;
            default:
                kind = TerminationKind.None;
                return false;
        }
    }

    private static bool ContainsAlreadyStoppedHint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no such", StringComparison.OrdinalIgnoreCase)
            || text.Contains("already exited", StringComparison.OrdinalIgnoreCase)
            || text.Contains("already stopped", StringComparison.OrdinalIgnoreCase)
            || text.Contains("already terminated", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not running", StringComparison.OrdinalIgnoreCase)
            || text.Contains("has exited", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractCombinedOutputText(AcpToolCallUpdate update)
    {
        if (!string.IsNullOrEmpty(update.StdoutDelta))
        {
            return update.StdoutDelta;
        }

        if (!string.IsNullOrEmpty(update.Stdout))
        {
            return update.Stdout;
        }

        if (update.TextOutputs.Count > 0)
        {
            return string.Join("\n", update.TextOutputs);
        }

        if (update.RawOutput is { ValueKind: JsonValueKind.String } rs)
        {
            return rs.GetString();
        }

        if (update.RawOutput is { ValueKind: JsonValueKind.Object } obj)
        {
            return TryGetString(obj, "output")
                ?? TryGetString(obj, "stdout")
                ?? TryGetString(obj, "text")
                ?? TryGetString(obj, "message");
        }

        return null;
    }

    private static List<string> ExtractReadFilePaths(AcpToolCallUpdate update)
    {
        List<string> paths = [];
        foreach (var loc in update.Locations)
        {
            if (!string.IsNullOrWhiteSpace(loc.Path))
            {
                paths.Add(loc.Path);
            }
        }

        if (update.RawInput is { ValueKind: JsonValueKind.Object } rawIn)
        {
            var p = TryGetString(rawIn, "file_path")
                ?? TryGetString(rawIn, "filePath")
                ?? TryGetString(rawIn, "path")
                ?? TryGetString(rawIn, "Path");
            if (!string.IsNullOrWhiteSpace(p))
            {
                paths.Add(p);
            }
        }

        return paths;
    }

    private static bool PathsMatch(string left, string right)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(left, right, comparison))
        {
            return true;
        }

        var normLeft = left.Replace('\\', '/').TrimEnd('/');
        var normRight = right.Replace('\\', '/').TrimEnd('/');
        return string.Equals(normLeft, normRight, comparison);
    }

    private static int? TryExtractPort(string line)
    {
        var match = ListeningPortRegex().Match(line);
        if (!match.Success)
        {
            return null;
        }

        var raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return int.TryParse(raw, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port
            : null;
    }

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? TryGetInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var num)
            ? num
            : null;

    private static bool? TryGetBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    internal static bool IsOsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // Access denied when querying an elevated/other-user process; conservatively treat as alive.
            return true;
        }
    }

    [GeneratedRegex(@"^\[(?i)(?:killed|terminated|stopped|aborted|cancell?ed)(?:\s+[^\]\r\n]+|\s*:\s*[^\]\r\n]+)?\]$", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedStoppedRegex();

    // Matches [exited], [exited 0], [exited: 1], [exited with code 137], [exit code 1], [process exited with code 0], [process exited (1)].
    [GeneratedRegex(@"^\[(?i)(?:(?:(?:process|command)\s+)?exited(?:\s+with\s+(?:exit\s+)?code|\s*[:=])?|exit\s+code\s*[:=]?)(?:\s*\(?\s*(-?\d+)\s*\)?)?\]$", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedExitedRegex();

    [GeneratedRegex(@"^(?i)(?:process|command|shell|task)\s+exited(?:\s+with\s+(?:exit\s+)?code|\s*[:=])\s*(-?\d+)\.?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainExitedLineRegex();

    [GeneratedRegex(@"^(?i)status\s*[:=]\s*(killed|stopped|terminated|completed|exited|failed|cancelled|canceled)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueStatusLineRegex();

    [GeneratedRegex(@"(?i)<status>\s*([^<\r\n]+?)\s*</status>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlStatusTagRegex();

    [GeneratedRegex(@"(?i)<exit_code>\s*(-?\d+)\s*</exit_code>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlExitCodeTagRegex();

    [GeneratedRegex(@"(?i)(?:https?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1\]):(\d{2,5})\b|\b(?:listening\s+on|port)\s*[:=]?\s*(\d{2,5})\b)", RegexOptions.CultureInvariant)]
    private static partial Regex ListeningPortRegex();
}
