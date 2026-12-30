using System.Diagnostics;
using System.Text;
using Octopus.Git;
using Octopus.Platform;

namespace Octopus.App.Collab;

/// <summary>Executes one acceptance check command inside a lane or temporary integration worktree.</summary>
public interface ICoordinatorCheckRunner
{
    Task<LaneCheckResult> RunAsync(string workingDirectory, LaneCheckSpec spec, CancellationToken cancellationToken = default);
}

/// <summary>Default shell-based check runner with timeout enforcement, process-tree kill, and capped output tail.</summary>
public sealed class ProcessCoordinatorCheckRunner : ICoordinatorCheckRunner
{
    private const int MaxSummaryChars = 500;

    public async Task<LaneCheckResult> RunAsync(string workingDirectory, LaneCheckSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var timeoutSeconds = Math.Clamp(spec.TimeoutSeconds, 1, 3600);
        var started = Stopwatch.GetTimestamp();

        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /s /c \"{spec.Command}\"",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
            : new ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

        if (!OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(spec.Command);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new LaneCheckResult(spec.Name, spec.Command, -1, 0, "Failed to start check process.", Passed: false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new LaneCheckResult(spec.Name, spec.Command, -1, 0, ex.Message, Passed: false);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            TryKillTree(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        string stdout;
        string stderr;
        try
        {
            stdout = await stdoutTask.ConfigureAwait(false);
            stderr = await stderrTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            stdout = string.Empty;
            stderr = string.Empty;
        }

        var durationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var exitCode = timedOut ? -1 : process.ExitCode;
        var summary = timedOut
            ? $"Timed out after {timeoutSeconds}s."
            : FormatOutputSummary(stdout, stderr, exitCode);

        return new LaneCheckResult(
            Name: spec.Name,
            Command: spec.Command,
            ExitCode: exitCode,
            DurationMs: durationMs,
            Summary: summary,
            Passed: !timedOut && exitCode == 0,
            TimedOut: timedOut);
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static string FormatOutputSummary(string stdout, string stderr, int exitCode)
    {
        var preferred = exitCode == 0
            ? (string.IsNullOrWhiteSpace(stdout) ? stderr : stdout)
            : (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        var trimmed = preferred.Trim();
        if (trimmed.Length == 0)
        {
            return exitCode == 0 ? "Passed." : $"Exited with code {exitCode}.";
        }

        if (trimmed.Length <= MaxSummaryChars)
        {
            return trimmed;
        }

        var tail = trimmed[^MaxSummaryChars..];
        var newline = tail.IndexOf('\n');
        return newline >= 0 && newline + 1 < tail.Length
            ? "…" + tail[(newline + 1)..]
            : "…" + tail;
    }
}

/// <summary>
/// Lean Coordinator guardrail service persisting runs/lanes inside <see cref="CollabLedgerStore"/>:
/// deterministic scope auditing (<see cref="LaneScopeChecker"/>), automated check execution, and
/// non-destructive temporary-branch integration verification that never modifies the target branch.
/// </summary>
public sealed class CoordinatorService
{
    private readonly IGitService _git;
    private readonly CollabLedgerStore _store;
    private readonly TimeProvider _time;
    private readonly ICoordinatorCheckRunner _checkRunner;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CoordinatorRunRecord> _runs = new(StringComparer.Ordinal);

    public CoordinatorService(
        IGitService git,
        IAppPaths? paths = null,
        TimeProvider? timeProvider = null,
        ICoordinatorCheckRunner? checkRunner = null)
    {
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _store = new CollabLedgerStore(paths);
        _time = timeProvider ?? TimeProvider.System;
        _checkRunner = checkRunner ?? new ProcessCoordinatorCheckRunner();
        LoadPersistedRuns();
    }

    public CoordinatorRunRecord RegisterRun(
        string repositoryRoot,
        string baseBranch,
        string baseCommit,
        string title,
        string? batchId = null,
        string? runId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseCommit);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var now = _time.GetUtcNow();
        var record = new CoordinatorRunRecord
        {
            RunId = string.IsNullOrWhiteSpace(runId) ? "run-" + Guid.NewGuid().ToString("N")[..8] : runId.Trim(),
            BatchId = string.IsNullOrWhiteSpace(batchId) ? null : batchId.Trim(),
            Title = title.Trim(),
            RepositoryRoot = Path.GetFullPath(repositoryRoot),
            BaseBranch = baseBranch.Trim(),
            BaseCommit = baseCommit.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        lock (_gate)
        {
            _runs[record.RunId] = record;
            PersistLocked();
        }

        return record;
    }

    public CoordinatorLaneRecord RegisterLane(
        string runId,
        string laneId,
        string worktreePath,
        string branch,
        LaneBrief brief,
        string? taskId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(laneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentNullException.ThrowIfNull(brief);

        var now = _time.GetUtcNow();
        var lane = new CoordinatorLaneRecord
        {
            LaneId = laneId.Trim(),
            TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim(),
            WorktreePath = Path.GetFullPath(worktreePath),
            Branch = branch.Trim(),
            Brief = brief,
            State = CoordinatorLaneState.Planned,
            UpdatedAt = now,
        };

        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            var existingIndex = run.Lanes.FindIndex(l => string.Equals(l.LaneId, lane.LaneId, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                run.Lanes[existingIndex] = lane;
            }
            else
            {
                run.Lanes.Add(lane);
            }

            run.UpdatedAt = now;
            PersistLocked();
        }

        return lane;
    }

    public CoordinatorRunRecord? GetRun(string runId)
    {
        lock (_gate)
        {
            return _runs.GetValueOrDefault(runId);
        }
    }

    public IReadOnlyList<CoordinatorRunRecord> ListRuns()
    {
        lock (_gate)
        {
            return [.. _runs.Values.OrderByDescending(static r => r.UpdatedAt)];
        }
    }

    /// <summary>
    /// Runs scope auditing against <see cref="LaneBrief"/> and, only if scope passes, executes all lane checks.
    /// </summary>
    public async Task<CoordinatorLaneRecord> VerifyLaneAsync(
        string runId,
        string laneId,
        CancellationToken cancellationToken = default)
    {
        CoordinatorRunRecord run;
        CoordinatorLaneRecord lane;
        lock (_gate)
        {
            run = RequireRunLocked(runId);
            lane = RequireLaneLocked(run, laneId);
            lane.State = CoordinatorLaneState.Checking;
            lane.ScopeAudit = null;
            lane.CheckResults = [];
            lane.Summary = "Checking scope and acceptance tests…";
            lane.UpdatedAt = _time.GetUtcNow();
            run.UpdatedAt = lane.UpdatedAt;
            PersistLocked();
        }

        var scope = await LaneScopeChecker.CheckWorktreeAsync(
            _git,
            run.RepositoryRoot,
            lane.WorktreePath,
            lane.Branch,
            lane.Brief,
            cancellationToken).ConfigureAwait(false);

        if (!scope.Passed)
        {
            lock (_gate)
            {
                lane.ScopeAudit = scope;
                lane.State = CoordinatorLaneState.ScopeViolated;
                lane.Summary = FormatScopeFailure(scope);
                lane.UpdatedAt = _time.GetUtcNow();
                run.UpdatedAt = lane.UpdatedAt;
                PersistLocked();
            }

            return lane;
        }

        var results = new List<LaneCheckResult>(lane.Brief.Checks.Count);
        foreach (var check in lane.Brief.Checks)
        {
            var result = await _checkRunner.RunAsync(lane.WorktreePath, check, cancellationToken).ConfigureAwait(false);
            results.Add(result);
            if (!result.Passed)
            {
                lock (_gate)
                {
                    lane.ScopeAudit = scope;
                    lane.CheckResults = results;
                    lane.State = CoordinatorLaneState.CheckFailed;
                    lane.Summary = $"Check '{result.Name}' failed: {result.Summary}";
                    lane.UpdatedAt = _time.GetUtcNow();
                    run.UpdatedAt = lane.UpdatedAt;
                    PersistLocked();
                }

                return lane;
            }
        }

        lock (_gate)
        {
            lane.ScopeAudit = scope;
            lane.CheckResults = results;
            lane.State = CoordinatorLaneState.Passed;
            lane.Summary = results.Count == 0
                ? $"Scope passed ({scope.ChangedFiles.Count} file(s))."
                : $"Scope passed ({scope.ChangedFiles.Count} file(s)); {results.Count}/{results.Count} check(s) passed.";
            lane.UpdatedAt = _time.GetUtcNow();
            run.UpdatedAt = lane.UpdatedAt;
            PersistLocked();
        }

        return lane;
    }

    /// <summary>
    /// Trial-merges the specified passing lanes into a disposable branch/worktree derived from <paramref name="targetBranch"/>,
    /// runs <paramref name="integrationChecks"/> on the merged tree, and cleans up the temporary worktree/branch afterwards.
    /// <paramref name="targetBranch"/> and the user's primary checkout are never modified.
    /// </summary>
    public async Task<CoordinatorIntegrationResult> VerifyIntegrationAsync(
        string runId,
        IReadOnlyList<string> laneIds,
        string targetBranch,
        IReadOnlyList<LaneCheckSpec>? integrationChecks = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(laneIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetBranch);

        CoordinatorRunRecord run;
        List<CoordinatorLaneRecord> selected;
        lock (_gate)
        {
            run = RequireRunLocked(runId);
            if (laneIds.Count == 0)
            {
                throw new ArgumentException("At least one lane id is required for integration verification.", nameof(laneIds));
            }

            selected = new List<CoordinatorLaneRecord>(laneIds.Count);
            foreach (var id in laneIds)
            {
                var lane = RequireLaneLocked(run, id);
                if (!lane.CanIntegrate)
                {
                    var blocked = new CoordinatorIntegrationResult(
                        RunId: run.RunId,
                        IntegrationBranch: string.Empty,
                        TargetBranch: targetBranch.Trim(),
                        MergedLaneIds: [],
                        ConflictedPaths: [],
                        CheckResults: [],
                        Succeeded: false,
                        Error: $"Lane '{lane.LaneId}' cannot be integrated from state '{lane.State}'.");
                    run.LastIntegration = blocked;
                    run.UpdatedAt = _time.GetUtcNow();
                    PersistLocked();
                    return blocked;
                }

                selected.Add(lane);
            }

            var now = _time.GetUtcNow();
            foreach (var lane in selected)
            {
                lane.State = CoordinatorLaneState.IntegrationTesting;
                lane.UpdatedAt = now;
            }

            run.UpdatedAt = now;
            PersistLocked();
        }

        var trimmedTarget = targetBranch.Trim();
        var nonce = Guid.NewGuid().ToString("N")[..6];
        var integrationBranch = $"coordinator/{SanitizeBranchSegment(run.RunId)}/integration-{nonce}";
        var tempWorktreePath = Path.Combine(Path.GetTempPath(), $"octopus-coord-{nonce}");
        var merged = new List<string>(selected.Count);
        var checkResults = new List<LaneCheckResult>();
        var createdWorktree = false;

        try
        {
            var addResult = await _git.AddWorktreeAsync(
                run.RepositoryRoot,
                tempWorktreePath,
                integrationBranch,
                baseRef: trimmedTarget,
                createBranch: true,
                isRemote: false,
                cancellationToken).ConfigureAwait(false);
            if (!addResult.Succeeded)
            {
                return CompleteIntegrationFailure(
                    run,
                    selected,
                    integrationBranch,
                    trimmedTarget,
                    merged,
                    [],
                    checkResults,
                    CoordinatorLaneState.IntegrationFailed,
                    addResult.Error ?? $"Failed to create temporary integration worktree from '{trimmedTarget}'.");
            }

            createdWorktree = true;

            foreach (var lane in selected)
            {
                var mergeResult = await _git.MergeAsync(tempWorktreePath, lane.Branch, cancellationToken).ConfigureAwait(false);
                if (!mergeResult.Succeeded)
                {
                    var opState = await _git.GetOperationStateAsync(tempWorktreePath, cancellationToken).ConfigureAwait(false);
                    var conflicts = opState.ConflictedPaths;
                    _ = await _git.MergeAbortAsync(tempWorktreePath, CancellationToken.None).ConfigureAwait(false);
                    var error = conflicts.Count > 0
                        ? $"Merge conflict integrating lane '{lane.LaneId}' ({conflicts.Count} file(s))."
                        : (mergeResult.Error ?? $"Failed to merge lane '{lane.LaneId}'.");
                    return CompleteIntegrationFailure(
                        run,
                        selected,
                        integrationBranch,
                        trimmedTarget,
                        merged,
                        conflicts,
                        checkResults,
                        CoordinatorLaneState.Conflict,
                        error);
                }

                merged.Add(lane.LaneId);
            }

            if (integrationChecks is { Count: > 0 })
            {
                foreach (var check in integrationChecks)
                {
                    var result = await _checkRunner.RunAsync(tempWorktreePath, check, cancellationToken).ConfigureAwait(false);
                    checkResults.Add(result);
                    if (!result.Passed)
                    {
                        return CompleteIntegrationFailure(
                            run,
                            selected,
                            integrationBranch,
                            trimmedTarget,
                            merged,
                            [],
                            checkResults,
                            CoordinatorLaneState.IntegrationFailed,
                            $"Integration check '{result.Name}' failed: {result.Summary}");
                    }
                }
            }

            var verifiedAt = _time.GetUtcNow();
            var success = new CoordinatorIntegrationResult(
                RunId: run.RunId,
                IntegrationBranch: integrationBranch,
                TargetBranch: trimmedTarget,
                MergedLaneIds: merged,
                ConflictedPaths: [],
                CheckResults: checkResults,
                Succeeded: true,
                Error: null,
                VerifiedAt: verifiedAt);

            lock (_gate)
            {
                foreach (var lane in selected)
                {
                    lane.State = CoordinatorLaneState.Verified;
                    lane.Summary = integrationChecks is { Count: > 0 }
                        ? $"Verified on trial integration ({integrationChecks.Count}/{integrationChecks.Count} checks passed)."
                        : "Verified on trial integration (clean merge).";
                    lane.UpdatedAt = verifiedAt;
                }

                run.LastIntegration = success;
                run.UpdatedAt = verifiedAt;
                PersistLocked();
            }

            return success;
        }
        finally
        {
            if (createdWorktree)
            {
                _ = await _git.RemoveWorktreeAsync(run.RepositoryRoot, tempWorktreePath, force: true, CancellationToken.None).ConfigureAwait(false);
                _ = await _git.DeleteBranchAsync(run.RepositoryRoot, integrationBranch, force: true, CancellationToken.None).ConfigureAwait(false);
            }

            TryDeleteDirectory(tempWorktreePath);
        }
    }

    private CoordinatorIntegrationResult CompleteIntegrationFailure(
        CoordinatorRunRecord run,
        IReadOnlyList<CoordinatorLaneRecord> selected,
        string integrationBranch,
        string targetBranch,
        IReadOnlyList<string> mergedLaneIds,
        IReadOnlyList<string> conflictedPaths,
        IReadOnlyList<LaneCheckResult> checkResults,
        CoordinatorLaneState failureState,
        string error)
    {
        var now = _time.GetUtcNow();
        var failed = new CoordinatorIntegrationResult(
            RunId: run.RunId,
            IntegrationBranch: integrationBranch,
            TargetBranch: targetBranch,
            MergedLaneIds: mergedLaneIds,
            ConflictedPaths: conflictedPaths,
            CheckResults: checkResults,
            Succeeded: false,
            Error: error,
            VerifiedAt: null);

        lock (_gate)
        {
            foreach (var lane in selected)
            {
                lane.State = failureState;
                lane.Summary = error;
                lane.UpdatedAt = now;
            }

            run.LastIntegration = failed;
            run.UpdatedAt = now;
            PersistLocked();
        }

        return failed;
    }

    private CoordinatorRunRecord RequireRunLocked(string runId) =>
        _runs.TryGetValue(runId, out var run)
            ? run
            : throw new KeyNotFoundException($"Coordinator run '{runId}' was not found.");

    private static CoordinatorLaneRecord RequireLaneLocked(CoordinatorRunRecord run, string laneId) =>
        run.Lanes.FirstOrDefault(l => string.Equals(l.LaneId, laneId, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Lane '{laneId}' was not found in run '{run.RunId}'.");

    private void LoadPersistedRuns()
    {
        var doc = _store.TryLoad();
        if (doc is null || doc.CoordinatorRuns.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var reconciled = false;
        lock (_gate)
        {
            foreach (var runDoc in doc.CoordinatorRuns)
            {
                if (string.IsNullOrWhiteSpace(runDoc.RunId))
                {
                    continue;
                }

                var run = FromDocument(runDoc);
                foreach (var lane in run.Lanes)
                {
                    if (lane.State is CoordinatorLaneState.Running or CoordinatorLaneState.Checking or CoordinatorLaneState.IntegrationTesting)
                    {
                        lane.State = CoordinatorLaneState.Failed;
                        lane.Summary = "Interrupted before verification completed.";
                        lane.UpdatedAt = now;
                        run.UpdatedAt = now;
                        reconciled = true;
                    }
                }

                _runs[run.RunId] = run;
            }

            if (reconciled)
            {
                PersistLocked();
            }
        }
    }

    private void PersistLocked()
    {
        var snapshot = _runs.Values.Select(ToDocument).ToList();
        _ = _store.TryUpdate(doc => doc.CoordinatorRuns = snapshot);
    }

    private static string FormatScopeFailure(LaneScopeAudit scope)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(scope.Error))
        {
            sb.Append(scope.Error);
        }

        if (scope.ForbiddenHits.Count > 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append("Forbidden: ").Append(string.Join(", ", scope.ForbiddenHits));
        }

        if (scope.OutOfScopeFiles.Count > 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append("Out of scope: ").Append(string.Join(", ", scope.OutOfScopeFiles));
        }

        return sb.Length > 0 ? sb.ToString() : "Scope check failed.";
    }

    private static string SanitizeBranchSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? char.ToLowerInvariant(ch) : '-');
        }

        return sb.Length > 0 ? sb.ToString() : "run";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static CoordinatorRunDocument ToDocument(CoordinatorRunRecord run) => new()
    {
        RunId = run.RunId,
        BatchId = run.BatchId,
        Title = run.Title,
        RepositoryRoot = run.RepositoryRoot,
        BaseBranch = run.BaseBranch,
        BaseCommit = run.BaseCommit,
        Lanes = run.Lanes.Select(static l => new CoordinatorLaneDocument
        {
            LaneId = l.LaneId,
            TaskId = l.TaskId,
            WorktreePath = l.WorktreePath,
            Branch = l.Branch,
            Brief = new LaneBriefDocument
            {
                Goal = l.Brief.Goal,
                BaseCommit = l.Brief.BaseCommit,
                AllowedPaths = [.. l.Brief.AllowedPaths],
                ForbiddenPaths = [.. l.Brief.ForbiddenPaths],
                Checks = l.Brief.Checks.Select(static c => new LaneCheckSpecDocument
                {
                    Name = c.Name,
                    Command = c.Command,
                    TimeoutSeconds = c.TimeoutSeconds,
                }).ToList(),
                RequireCleanWorkingTree = l.Brief.RequireCleanWorkingTree,
            },
            State = l.State.ToKey(),
            ScopeAudit = l.ScopeAudit is null
                ? null
                : new LaneScopeAuditDocument
                {
                    ChangedFiles = [.. l.ScopeAudit.ChangedFiles],
                    OutOfScopeFiles = [.. l.ScopeAudit.OutOfScopeFiles],
                    ForbiddenHits = [.. l.ScopeAudit.ForbiddenHits],
                    Passed = l.ScopeAudit.Passed,
                    Error = l.ScopeAudit.Error,
                },
            CheckResults = l.CheckResults.Select(static r => new LaneCheckResultDocument
            {
                Name = r.Name,
                Command = r.Command,
                ExitCode = r.ExitCode,
                DurationMs = r.DurationMs,
                Summary = r.Summary,
                Passed = r.Passed,
                TimedOut = r.TimedOut,
            }).ToList(),
            Summary = l.Summary,
            UpdatedAt = l.UpdatedAt,
        }).ToList(),
        LastIntegration = run.LastIntegration is null
            ? null
            : new CoordinatorIntegrationDocument
            {
                RunId = run.LastIntegration.RunId,
                IntegrationBranch = run.LastIntegration.IntegrationBranch,
                TargetBranch = run.LastIntegration.TargetBranch,
                MergedLaneIds = [.. run.LastIntegration.MergedLaneIds],
                ConflictedPaths = [.. run.LastIntegration.ConflictedPaths],
                CheckResults = run.LastIntegration.CheckResults.Select(static r => new LaneCheckResultDocument
                {
                    Name = r.Name,
                    Command = r.Command,
                    ExitCode = r.ExitCode,
                    DurationMs = r.DurationMs,
                    Summary = r.Summary,
                    Passed = r.Passed,
                    TimedOut = r.TimedOut,
                }).ToList(),
                Succeeded = run.LastIntegration.Succeeded,
                Error = run.LastIntegration.Error,
                VerifiedAt = run.LastIntegration.VerifiedAt,
            },
        CreatedAt = run.CreatedAt,
        UpdatedAt = run.UpdatedAt,
    };

    private static CoordinatorRunRecord FromDocument(CoordinatorRunDocument doc) => new()
    {
        RunId = doc.RunId,
        BatchId = doc.BatchId,
        Title = doc.Title,
        RepositoryRoot = doc.RepositoryRoot,
        BaseBranch = doc.BaseBranch,
        BaseCommit = doc.BaseCommit,
        Lanes = doc.Lanes.Select(static l => new CoordinatorLaneRecord
        {
            LaneId = l.LaneId,
            TaskId = l.TaskId,
            WorktreePath = l.WorktreePath,
            Branch = l.Branch,
            Brief = new LaneBrief
            {
                Goal = l.Brief.Goal,
                BaseCommit = l.Brief.BaseCommit,
                AllowedPaths = [.. l.Brief.AllowedPaths],
                ForbiddenPaths = [.. l.Brief.ForbiddenPaths],
                Checks = l.Brief.Checks.Select(static c => new LaneCheckSpec(c.Name, c.Command, c.TimeoutSeconds)).ToList(),
                RequireCleanWorkingTree = l.Brief.RequireCleanWorkingTree,
            },
            State = CoordinatorLaneStateKeys.Parse(l.State),
            ScopeAudit = l.ScopeAudit is null
                ? null
                : new LaneScopeAudit(
                    l.ScopeAudit.ChangedFiles,
                    l.ScopeAudit.OutOfScopeFiles,
                    l.ScopeAudit.ForbiddenHits,
                    l.ScopeAudit.Passed,
                    l.ScopeAudit.Error),
            CheckResults = l.CheckResults.Select(static r => new LaneCheckResult(
                r.Name, r.Command, r.ExitCode, r.DurationMs, r.Summary, r.Passed, r.TimedOut)).ToList(),
            Summary = l.Summary,
            UpdatedAt = l.UpdatedAt,
        }).ToList(),
        LastIntegration = doc.LastIntegration is null
            ? null
            : new CoordinatorIntegrationResult(
                doc.LastIntegration.RunId,
                doc.LastIntegration.IntegrationBranch,
                doc.LastIntegration.TargetBranch,
                doc.LastIntegration.MergedLaneIds,
                doc.LastIntegration.ConflictedPaths,
                doc.LastIntegration.CheckResults.Select(static r => new LaneCheckResult(
                    r.Name, r.Command, r.ExitCode, r.DurationMs, r.Summary, r.Passed, r.TimedOut)).ToList(),
                doc.LastIntegration.Succeeded,
                doc.LastIntegration.Error,
                doc.LastIntegration.VerifiedAt),
        CreatedAt = doc.CreatedAt,
        UpdatedAt = doc.UpdatedAt,
    };
}
