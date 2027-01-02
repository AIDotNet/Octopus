using System.ComponentModel;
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

/// <summary>
/// Default shell-based check runner backed by <see cref="OwnedProcess"/> and <see cref="ProcessCommand.CreateShell"/>
/// with login PATH support, immediate stdin close, process-group kill on timeout, and bounded tail output capture.
/// </summary>
public sealed class ProcessCoordinatorCheckRunner(ILoginEnvironment? loginEnvironment = null) : ICoordinatorCheckRunner
{
    private const int MaxSummaryChars = 500;
    private const int MaxCapturedChars = 8192;
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TerminateGrace = TimeSpan.FromMilliseconds(200);

    public async Task<LaneCheckResult> RunAsync(
        string workingDirectory,
        LaneCheckSpec spec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var timeoutSeconds = Math.Clamp(spec.TimeoutSeconds, 1, 3600);
        var started = Stopwatch.GetTimestamp();

        IReadOnlyDictionary<string, string>? environment = null;
        if (loginEnvironment is not null)
        {
            try
            {
                environment = await loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                environment = null;
            }
        }

        ProcessStartInfo startInfo;
        try
        {
            startInfo = ProcessCommand.CreateShell(spec.Command, workingDirectory, environment);
        }
        catch (ArgumentException ex)
        {
            return new LaneCheckResult(spec.Name, spec.Command, -1, 0, ex.Message, Passed: false);
        }

        OwnedProcess owned;
        try
        {
            owned = OwnedProcess.Start(startInfo, isolateSession: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or ArgumentException)
        {
            return new LaneCheckResult(spec.Name, spec.Command, -1, 0, ex.Message, Passed: false);
        }

        using (owned)
        {
            // Close stdin immediately so commands that probe or wait on stdin EOF never stall.
            owned.CloseStandardInput();

            using var stdoutReader = new StreamReader(
                owned.StandardOutput,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);
            using var stderrReader = new StreamReader(
                owned.StandardError,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);

            var stdoutTask = ReadBoundedTailAsync(stdoutReader);
            var stderrTask = ReadBoundedTailAsync(stderrReader);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var timedOut = false;
            try
            {
                await owned.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await owned.TerminateGroupAsync(TerminateGrace, CancellationToken.None).ConfigureAwait(false);
                _ = await WithGraceAsync(stdoutTask).ConfigureAwait(false);
                _ = await WithGraceAsync(stderrTask).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                timedOut = true;
            }

            var stdout = timedOut ? string.Empty : await WithGraceAsync(stdoutTask).ConfigureAwait(false);
            var stderr = timedOut ? string.Empty : await WithGraceAsync(stderrTask).ConfigureAwait(false);

            var durationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var exitCode = timedOut ? -1 : (owned.ExitCode ?? -1);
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
    }

    private static async Task<string> ReadBoundedTailAsync(StreamReader reader)
    {
        var tail = new BoundedTailBuffer(MaxCapturedChars);
        var chunk = new char[4096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(chunk.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                tail.Append(chunk.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        return tail.ToString();
    }

    private static async Task<string> WithGraceAsync(Task<string> readTask)
    {
        try
        {
            return await readTask.WaitAsync(DrainGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return string.Empty;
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

    private sealed class BoundedTailBuffer(int capacity)
    {
        private readonly char[] _buffer = new char[capacity];
        private int _writeIndex;
        private long _totalWritten;

        public void Append(ReadOnlySpan<char> chars)
        {
            if (chars.IsEmpty)
            {
                return;
            }

            _totalWritten += chars.Length;
            if (chars.Length >= _buffer.Length)
            {
                chars[^_buffer.Length..].CopyTo(_buffer);
                _writeIndex = 0;
                return;
            }

            var firstPart = Math.Min(chars.Length, _buffer.Length - _writeIndex);
            chars[..firstPart].CopyTo(_buffer.AsSpan(_writeIndex, firstPart));
            var remaining = chars.Length - firstPart;
            if (remaining > 0)
            {
                chars[firstPart..].CopyTo(_buffer.AsSpan(0, remaining));
            }

            _writeIndex = (_writeIndex + chars.Length) % _buffer.Length;
        }

        public override string ToString()
        {
            if (_totalWritten == 0)
            {
                return string.Empty;
            }

            if (_totalWritten < _buffer.Length)
            {
                return new string(_buffer, 0, (int)_totalWritten);
            }

            var result = new char[_buffer.Length];
            var tailLen = _buffer.Length - _writeIndex;
            Array.Copy(_buffer, _writeIndex, result, 0, tailLen);
            if (_writeIndex > 0)
            {
                Array.Copy(_buffer, 0, result, tailLen, _writeIndex);
            }

            return new string(result);
        }
    }
}

/// <summary>
/// Lean Coordinator guardrail service persisting runs/lanes in its own dedicated <see cref="CoordinatorLedgerStore"/>
/// (<c>collab/coordinator.json</c>): deterministic scope auditing (<see cref="LaneScopeChecker"/>), automated check
/// execution, and non-destructive temporary-branch integration verification that never modifies the target branch.
/// </summary>
public sealed class CoordinatorService
{
    private readonly IGitService _git;
    private readonly CoordinatorLedgerStore _store;
    private readonly string? _cacheDirectory;
    private readonly TimeProvider _time;
    private readonly ICoordinatorCheckRunner _checkRunner;
    private readonly IEqualityComparer<string>? _pathComparer;
    private readonly Lock _gate = new();
    private readonly KeyedAsyncGate _integrationGates = new();
    private readonly Dictionary<string, CoordinatorRunRecord> _runs = new(StringComparer.Ordinal);

    public CoordinatorService(
        IGitService git,
        IAppPaths? paths = null,
        TimeProvider? timeProvider = null,
        ICoordinatorCheckRunner? checkRunner = null,
        ILoginEnvironment? loginEnvironment = null,
        IEqualityComparer<string>? pathComparer = null)
    {
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _store = new CoordinatorLedgerStore(paths);
        _cacheDirectory = paths is not null && !string.IsNullOrWhiteSpace(paths.CacheDirectory)
            ? paths.CacheDirectory
            : null;
        _time = timeProvider ?? TimeProvider.System;
        _checkRunner = checkRunner ?? new ProcessCoordinatorCheckRunner(loginEnvironment);
        _pathComparer = pathComparer;
        LoadPersistedRuns();
    }

    /// <summary>Raised outside internal locks whenever a run or lane state changes.</summary>
    public event Action? StateChanged;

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

        CoordinatorRunRecord snapshot;
        lock (_gate)
        {
            _runs[record.RunId] = record;
            PersistLocked();
            snapshot = CloneRun(record);
        }

        NotifyStateChanged();
        return snapshot;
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
            Brief = CloneBrief(brief),
            State = CoordinatorLaneState.Planned,
            UpdatedAt = now,
        };

        CoordinatorLaneRecord snapshot;
        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            var existingIndex = run.Lanes.FindIndex(l => string.Equals(l.LaneId, lane.LaneId, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                if (IsLaneActive(run.Lanes[existingIndex].State))
                {
                    throw new InvalidOperationException(
                        $"Lane '{lane.LaneId}' cannot be replaced while in state '{run.Lanes[existingIndex].State}'.");
                }

                run.Lanes[existingIndex] = lane;
            }
            else
            {
                run.Lanes.Add(lane);
            }

            run.UpdatedAt = now;
            PersistLocked();
            snapshot = CloneLane(lane);
        }

        NotifyStateChanged();
        return snapshot;
    }

    public CoordinatorRunRecord? GetRun(string runId)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(runId, out var run) ? CloneRun(run) : null;
        }
    }

    public IReadOnlyList<CoordinatorRunRecord> ListRuns()
    {
        lock (_gate)
        {
            return [.. _runs.Values.OrderByDescending(static r => r.UpdatedAt).Select(CloneRun)];
        }
    }

    /// <summary>Persists an on-demand read-only reviewer verdict on the specified lane.</summary>
    public CoordinatorLaneRecord RecordReviewVerdict(
        string runId,
        string laneId,
        CoordinatorReviewVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);

        CoordinatorLaneRecord snapshot;
        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            var lane = RequireLaneLocked(run, laneId);
            lane.ReviewVerdict = verdict;
            lane.UpdatedAt = _time.GetUtcNow();
            run.UpdatedAt = lane.UpdatedAt;
            PersistLocked();
            snapshot = CloneLane(lane);
        }

        NotifyStateChanged();
        return snapshot;
    }

    /// <summary>Builds a concise, read-only review prompt for a passing lane from its diff summary and bounded excerpt.</summary>
    public static string BuildReviewPrompt(
        CoordinatorRunRecord run,
        CoordinatorLaneRecord lane,
        GitBranchDiffSummary? diffSummary,
        string? diffExcerpt)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(lane);

        const int maxExcerptChars = 6000;
        var sb = new StringBuilder();
        sb.AppendLine("You are a read-only code reviewer. Do NOT modify files or run commands.");
        sb.AppendLine("Review the following verified Coordinator lane diff against its goal and constraints.");
        sb.AppendLine();
        sb.Append("Lane: ").Append(lane.LaneId).Append(" (").Append(lane.Branch).Append(" vs ").Append(run.BaseBranch).AppendLine(")");
        sb.Append("Goal: ").AppendLine(lane.Brief.Goal);
        if (lane.Brief.AllowedPaths.Count > 0)
        {
            sb.Append("Allowed paths: ").AppendLine(string.Join(", ", lane.Brief.AllowedPaths));
        }

        if (lane.Brief.ForbiddenPaths.Count > 0)
        {
            sb.Append("Forbidden paths: ").AppendLine(string.Join(", ", lane.Brief.ForbiddenPaths));
        }

        if (diffSummary is { Files.Count: > 0 })
        {
            sb.Append("Changed files (+").Append(diffSummary.TotalAdded).Append("/-").Append(diffSummary.TotalDeleted).AppendLine("):");
            foreach (var file in diffSummary.Files.Take(40))
            {
                sb.Append("- ").Append(file.Path).Append(" (+").Append(file.AddedLines).Append("/-").Append(file.DeletedLines).AppendLine(")");
            }
        }

        if (!string.IsNullOrWhiteSpace(diffExcerpt))
        {
            var trimmed = diffExcerpt.Trim();
            if (trimmed.Length > maxExcerptChars)
            {
                trimmed = trimmed[..maxExcerptChars] + "\n… (truncated)";
            }

            sb.AppendLine();
            sb.AppendLine("Diff excerpt:");
            sb.AppendLine("```diff");
            sb.AppendLine(trimmed);
            sb.AppendLine("```");
        }

        sb.AppendLine();
        sb.AppendLine("Respond in exactly two lines:");
        sb.AppendLine("VERDICT: APPROVE or VERDICT: CHANGES_REQUESTED");
        sb.AppendLine("SUMMARY: <one concise sentence explaining why>");
        return sb.ToString();
    }

    /// <summary>
    /// Parses a reviewer reply into a structured verdict. Ambiguous or empty replies fail closed
    /// (<see cref="CoordinatorReviewVerdict.Approved"/> = false) so unconfirmed output never appears approved.
    /// </summary>
    public static CoordinatorReviewVerdict TryParseReviewVerdict(
        string reviewerAgentId,
        string? responseText,
        DateTimeOffset reviewedAt,
        string? reviewerItemId = null)
    {
        const int maxSummaryChars = 240;
        var agent = string.IsNullOrWhiteSpace(reviewerAgentId) ? "reviewer" : reviewerAgentId.Trim();
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return new CoordinatorReviewVerdict(agent, "Reviewer returned no response.", Approved: false, reviewedAt, reviewerItemId);
        }

        bool? approved = null;
        string? summary = null;
        var firstContentLine = (string?)null;

        foreach (var rawLine in responseText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim().TrimStart('#', '*', '-', '>').Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            firstContentLine ??= line;
            if (line.StartsWith("VERDICT:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["VERDICT:".Length..].Trim().Trim('*').Trim();
                if (value.StartsWith("APPROVE", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "PASS", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "LGTM", StringComparison.OrdinalIgnoreCase))
                {
                    approved = true;
                }
                else if (value.StartsWith("CHANGES_REQUESTED", StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith("CHANGES REQUESTED", StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith("REJECT", StringComparison.OrdinalIgnoreCase))
                {
                    approved = false;
                }
            }
            else if (line.StartsWith("SUMMARY:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["SUMMARY:".Length..].Trim();
                if (value.Length > 0)
                {
                    summary = value;
                }
            }
        }

        var finalSummary = summary ?? firstContentLine ?? "No summary provided.";
        if (finalSummary.Length > maxSummaryChars)
        {
            finalSummary = finalSummary[..(maxSummaryChars - 1)].TrimEnd() + "…";
        }

        return new CoordinatorReviewVerdict(
            agent,
            finalSummary,
            Approved: approved == true,
            reviewedAt,
            reviewerItemId);
    }

    /// <summary>
    /// Runs scope auditing against <see cref="LaneBrief"/> and, only if scope passes, executes all lane checks.
    /// Records <see cref="CoordinatorLaneRecord.VerifiedHeadCommit"/> so trial integration cannot merge drifted commits.
    /// </summary>
    public async Task<CoordinatorLaneRecord> VerifyLaneAsync(
        string runId,
        string laneId,
        CancellationToken cancellationToken = default)
    {
        CoordinatorRunRecord run;
        CoordinatorLaneRecord lane;
        string repositoryRoot;
        string worktreePath;
        string branch;
        LaneBrief briefSnapshot;

        lock (_gate)
        {
            run = RequireRunLocked(runId);
            lane = RequireLaneLocked(run, laneId);
            if (IsLaneActive(lane.State))
            {
                throw new InvalidOperationException($"Lane '{lane.LaneId}' is already in state '{lane.State}'.");
            }

            lane.State = CoordinatorLaneState.Checking;
            lane.VerifiedHeadCommit = null;
            lane.ScopeAudit = null;
            lane.CheckResults = [];
            lane.ReviewVerdict = null;
            lane.Summary = "Checking scope and acceptance tests…";
            lane.UpdatedAt = _time.GetUtcNow();
            run.UpdatedAt = lane.UpdatedAt;
            PersistLocked();

            repositoryRoot = run.RepositoryRoot;
            worktreePath = lane.WorktreePath;
            branch = lane.Branch;
            briefSnapshot = CloneBrief(lane.Brief);
        }

        NotifyStateChanged();

        var completed = false;
        try
        {
            var beforeCommit = await ResolveLaneCommitAsync(repositoryRoot, worktreePath, branch, cancellationToken)
                .ConfigureAwait(false);
            var diffTarget = !string.IsNullOrWhiteSpace(beforeCommit) ? beforeCommit : branch;

            var scope = await LaneScopeChecker.CheckWorktreeAsync(
                _git,
                repositoryRoot,
                worktreePath,
                diffTarget,
                briefSnapshot,
                cancellationToken,
                _pathComparer).ConfigureAwait(false);

            if (!scope.Passed)
            {
                CoordinatorLaneRecord violatedSnapshot;
                lock (_gate)
                {
                    lane.ScopeAudit = scope;
                    lane.VerifiedHeadCommit = null;
                    lane.State = CoordinatorLaneState.ScopeViolated;
                    lane.Summary = FormatScopeFailure(scope);
                    lane.UpdatedAt = _time.GetUtcNow();
                    run.UpdatedAt = lane.UpdatedAt;
                    PersistLocked();
                    violatedSnapshot = CloneLane(lane);
                }

                completed = true;
                NotifyStateChanged();
                return violatedSnapshot;
            }

            var results = new List<LaneCheckResult>(briefSnapshot.Checks.Count);
            foreach (var check in briefSnapshot.Checks)
            {
                var result = await _checkRunner.RunAsync(worktreePath, check, cancellationToken).ConfigureAwait(false);
                results.Add(result);
                if (!result.Passed)
                {
                    CoordinatorLaneRecord failedSnapshot;
                    lock (_gate)
                    {
                        lane.ScopeAudit = scope;
                        lane.CheckResults = results;
                        lane.VerifiedHeadCommit = null;
                        lane.State = CoordinatorLaneState.CheckFailed;
                        lane.Summary = $"Check '{result.Name}' failed: {result.Summary}";
                        lane.UpdatedAt = _time.GetUtcNow();
                        run.UpdatedAt = lane.UpdatedAt;
                        PersistLocked();
                        failedSnapshot = CloneLane(lane);
                    }

                    completed = true;
                    NotifyStateChanged();
                    return failedSnapshot;
                }
            }

            var afterCommit = await ResolveLaneCommitAsync(repositoryRoot, worktreePath, branch, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(beforeCommit)
                || string.IsNullOrWhiteSpace(afterCommit)
                || !string.Equals(beforeCommit, afterCommit, StringComparison.OrdinalIgnoreCase))
            {
                CoordinatorLaneRecord driftedSnapshot;
                lock (_gate)
                {
                    lane.ScopeAudit = scope;
                    lane.CheckResults = results;
                    lane.VerifiedHeadCommit = null;
                    lane.State = CoordinatorLaneState.ScopeViolated;
                    lane.Summary = string.IsNullOrWhiteSpace(beforeCommit) || string.IsNullOrWhiteSpace(afterCommit)
                        ? $"Failed to resolve commit hash for branch '{branch}'."
                        : $"Branch '{branch}' moved during verification; please re-verify.";
                    lane.UpdatedAt = _time.GetUtcNow();
                    run.UpdatedAt = lane.UpdatedAt;
                    PersistLocked();
                    driftedSnapshot = CloneLane(lane);
                }

                completed = true;
                NotifyStateChanged();
                return driftedSnapshot;
            }

            CoordinatorLaneRecord passedSnapshot;
            lock (_gate)
            {
                lane.ScopeAudit = scope;
                lane.CheckResults = results;
                lane.VerifiedHeadCommit = beforeCommit;
                lane.State = CoordinatorLaneState.Passed;
                lane.Summary = results.Count == 0
                    ? $"Scope passed ({scope.ChangedFiles.Count} file(s))."
                    : $"Scope passed ({scope.ChangedFiles.Count} file(s)); {results.Count}/{results.Count} check(s) passed.";
                lane.UpdatedAt = _time.GetUtcNow();
                run.UpdatedAt = lane.UpdatedAt;
                PersistLocked();
                passedSnapshot = CloneLane(lane);
            }

            completed = true;
            NotifyStateChanged();
            return passedSnapshot;
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                lane.VerifiedHeadCommit = null;
                lane.State = CoordinatorLaneState.Cancelled;
                lane.Summary = "Verification cancelled.";
                lane.UpdatedAt = _time.GetUtcNow();
                run.UpdatedAt = lane.UpdatedAt;
                PersistLocked();
            }

            completed = true;
            NotifyStateChanged();
            throw;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                lane.VerifiedHeadCommit = null;
                lane.State = CoordinatorLaneState.Failed;
                lane.Summary = string.IsNullOrWhiteSpace(ex.Message) ? "Verification failed unexpectedly." : ex.Message;
                lane.UpdatedAt = _time.GetUtcNow();
                run.UpdatedAt = lane.UpdatedAt;
                PersistLocked();
            }

            completed = true;
            NotifyStateChanged();
            throw;
        }
        finally
        {
            if (!completed)
            {
                var recovered = false;
                lock (_gate)
                {
                    if (lane.State == CoordinatorLaneState.Checking)
                    {
                        lane.VerifiedHeadCommit = null;
                        lane.State = CoordinatorLaneState.Failed;
                        lane.Summary = "Verification did not complete.";
                        lane.UpdatedAt = _time.GetUtcNow();
                        run.UpdatedAt = lane.UpdatedAt;
                        PersistLocked();
                        recovered = true;
                    }
                }

                if (recovered)
                {
                    NotifyStateChanged();
                }
            }
        }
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

        var deduplicatedIds = new List<string>(laneIds.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in laneIds)
        {
            if (!string.IsNullOrWhiteSpace(rawId) && seenIds.Add(rawId.Trim()))
            {
                deduplicatedIds.Add(rawId.Trim());
            }
        }

        if (deduplicatedIds.Count == 0)
        {
            throw new ArgumentException("At least one lane id is required for integration verification.", nameof(laneIds));
        }

        using var runGate = await _integrationGates.AcquireAsync(runId, cancellationToken).ConfigureAwait(false);

        CoordinatorRunRecord run;
        List<CoordinatorLaneRecord> selected;
        Dictionary<string, (CoordinatorLaneState State, string? Summary)> previousStates;
        List<(CoordinatorLaneRecord Lane, string Branch, string WorktreePath, string? VerifiedHeadCommit)> laneInputs;
        string repositoryRoot;
        var trimmedTarget = targetBranch.Trim();

        lock (_gate)
        {
            run = RequireRunLocked(runId);
            selected = new List<CoordinatorLaneRecord>(deduplicatedIds.Count);
            foreach (var id in deduplicatedIds)
            {
                var lane = RequireLaneLocked(run, id);
                if (!lane.CanIntegrate)
                {
                    var blocked = new CoordinatorIntegrationResult(
                        RunId: run.RunId,
                        IntegrationBranch: string.Empty,
                        TargetBranch: trimmedTarget,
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

            previousStates = new Dictionary<string, (CoordinatorLaneState State, string? Summary)>(
                selected.Count,
                StringComparer.Ordinal);
            laneInputs = new List<(CoordinatorLaneRecord, string, string, string?)>(selected.Count);
            var now = _time.GetUtcNow();
            foreach (var lane in selected)
            {
                previousStates[lane.LaneId] = (lane.State, lane.Summary);
                laneInputs.Add((lane, lane.Branch, lane.WorktreePath, lane.VerifiedHeadCommit));
                lane.State = CoordinatorLaneState.IntegrationTesting;
                lane.UpdatedAt = now;
            }

            run.UpdatedAt = now;
            PersistLocked();
            repositoryRoot = run.RepositoryRoot;
        }

        NotifyStateChanged();

        var fullNonce = Guid.NewGuid().ToString("N");
        var integrationBranch = $"coordinator/{SanitizeBranchSegment(run.RunId)}/integration-{fullNonce}";
        string? tempParentToDelete = null;
        string tempWorktreePath;
        if (!string.IsNullOrWhiteSpace(_cacheDirectory))
        {
            var trialRoot = Path.Combine(_cacheDirectory, "coordinator-trial");
            Directory.CreateDirectory(trialRoot);
            tempWorktreePath = Path.Combine(trialRoot, $"wt-{fullNonce}");
        }
        else
        {
            tempParentToDelete = Directory.CreateTempSubdirectory("octopus-coord-").FullName;
            tempWorktreePath = Path.Combine(tempParentToDelete, $"wt-{fullNonce}");
        }

        var merged = new List<string>(selected.Count);
        var checkResults = new List<LaneCheckResult>();
        var settled = false;

        try
        {
            // TOCTOU guard: ensure every lane has a recorded VerifiedHeadCommit and its branch has not moved since VerifyLaneAsync.
            foreach (var item in laneInputs)
            {
                if (string.IsNullOrWhiteSpace(item.VerifiedHeadCommit))
                {
                    var error = $"Lane '{item.Lane.LaneId}' has no verified commit snapshot; re-verify before trial merge.";
                    var driftResult = CompleteSingleLaneIntegrationFailure(
                        run,
                        selected,
                        previousStates,
                        item.Lane,
                        CoordinatorLaneState.ScopeViolated,
                        clearVerifiedCommit: true,
                        integrationBranch,
                        trimmedTarget,
                        merged,
                        [],
                        checkResults,
                        error);
                    settled = true;
                    return driftResult;
                }

                var currentCommit = await ResolveLaneCommitAsync(
                    repositoryRoot,
                    item.WorktreePath,
                    item.Branch,
                    cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(currentCommit)
                    || !string.Equals(currentCommit, item.VerifiedHeadCommit, StringComparison.OrdinalIgnoreCase))
                {
                    var expectedShort = ShortHash(item.VerifiedHeadCommit);
                    var actualShort = string.IsNullOrWhiteSpace(currentCommit) ? "unknown" : ShortHash(currentCommit);
                    var error = $"Lane '{item.Lane.LaneId}' branch '{item.Branch}' moved after verification "
                        + $"(expected {expectedShort}, found {actualShort}); re-verify before trial merge.";
                    var driftResult = CompleteSingleLaneIntegrationFailure(
                        run,
                        selected,
                        previousStates,
                        item.Lane,
                        CoordinatorLaneState.ScopeViolated,
                        clearVerifiedCommit: true,
                        integrationBranch,
                        trimmedTarget,
                        merged,
                        [],
                        checkResults,
                        error);
                    settled = true;
                    return driftResult;
                }
            }

            var addResult = await _git.AddWorktreeAsync(
                repositoryRoot,
                tempWorktreePath,
                integrationBranch,
                baseRef: trimmedTarget,
                createBranch: true,
                isRemote: false,
                cancellationToken).ConfigureAwait(false);
            if (!addResult.Succeeded)
            {
                var failed = CompleteIntegrationFailure(
                    run,
                    selected,
                    integrationBranch,
                    trimmedTarget,
                    merged,
                    [],
                    checkResults,
                    CoordinatorLaneState.IntegrationFailed,
                    addResult.Error ?? $"Failed to create temporary integration worktree from '{trimmedTarget}'.");
                settled = true;
                return failed;
            }

            foreach (var item in laneInputs)
            {
                // Merge the exact audited commit SHA so a concurrent branch update cannot smuggle unaudited commits.
                var mergeTarget = item.VerifiedHeadCommit ?? item.Branch;
                var mergeResult = await _git.MergeAsync(tempWorktreePath, mergeTarget, cancellationToken).ConfigureAwait(false);
                if (!mergeResult.Succeeded)
                {
                    var opState = await _git.GetOperationStateAsync(tempWorktreePath, cancellationToken).ConfigureAwait(false);
                    var conflicts = opState.ConflictedPaths;
                    _ = await _git.MergeAbortAsync(tempWorktreePath, CancellationToken.None).ConfigureAwait(false);
                    var error = conflicts.Count > 0
                        ? $"Merge conflict integrating lane '{item.Lane.LaneId}' ({conflicts.Count} file(s))."
                        : (mergeResult.Error ?? $"Failed to merge lane '{item.Lane.LaneId}'.");
                    var failed = CompleteSingleLaneIntegrationFailure(
                        run,
                        selected,
                        previousStates,
                        item.Lane,
                        CoordinatorLaneState.Conflict,
                        clearVerifiedCommit: false,
                        integrationBranch,
                        trimmedTarget,
                        merged,
                        conflicts,
                        checkResults,
                        error);
                    settled = true;
                    return failed;
                }

                merged.Add(item.Lane.LaneId);
            }

            if (integrationChecks is { Count: > 0 })
            {
                foreach (var check in integrationChecks)
                {
                    var result = await _checkRunner.RunAsync(tempWorktreePath, check, cancellationToken).ConfigureAwait(false);
                    checkResults.Add(result);
                    if (!result.Passed)
                    {
                        var failed = CompleteIntegrationFailure(
                            run,
                            selected,
                            integrationBranch,
                            trimmedTarget,
                            merged,
                            [],
                            checkResults,
                            CoordinatorLaneState.IntegrationFailed,
                            $"Integration check '{result.Name}' failed: {result.Summary}");
                        settled = true;
                        return failed;
                    }
                }
            }

            var verifiedAt = _time.GetUtcNow();
            var success = new CoordinatorIntegrationResult(
                RunId: run.RunId,
                IntegrationBranch: integrationBranch,
                TargetBranch: trimmedTarget,
                MergedLaneIds: [.. merged],
                ConflictedPaths: [],
                CheckResults: [.. checkResults],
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

            settled = true;
            NotifyStateChanged();
            return success;
        }
        catch (OperationCanceledException)
        {
            RestoreIntegrationStatesOnCancel(run, selected, previousStates);
            settled = true;
            throw;
        }
        catch (Exception ex)
        {
            var error = string.IsNullOrWhiteSpace(ex.Message) ? "Integration verification failed unexpectedly." : ex.Message;
            _ = CompleteIntegrationFailure(
                run,
                selected,
                integrationBranch,
                trimmedTarget,
                merged,
                [],
                checkResults,
                CoordinatorLaneState.IntegrationFailed,
                error);
            settled = true;
            throw;
        }
        finally
        {
            if (!settled)
            {
                RestoreIntegrationStatesOnCancel(run, selected, previousStates);
            }

            // Always attempt full cleanup even if AddWorktreeAsync failed partway or the operation was cancelled.
            await TryCleanupTrialWorktreeAsync(repositoryRoot, tempWorktreePath, integrationBranch, tempParentToDelete)
                .ConfigureAwait(false);
        }
    }

    private void RestoreIntegrationStatesOnCancel(
        CoordinatorRunRecord run,
        IReadOnlyList<CoordinatorLaneRecord> selected,
        IReadOnlyDictionary<string, (CoordinatorLaneState State, string? Summary)> previousStates)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var lane in selected)
            {
                if (lane.State == CoordinatorLaneState.IntegrationTesting
                    && previousStates.TryGetValue(lane.LaneId, out var prev))
                {
                    lane.State = prev.State;
                    lane.Summary = prev.Summary;
                    lane.UpdatedAt = now;
                }
            }

            run.UpdatedAt = now;
            PersistLocked();
        }

        NotifyStateChanged();
    }

    private CoordinatorIntegrationResult CompleteSingleLaneIntegrationFailure(
        CoordinatorRunRecord run,
        IReadOnlyList<CoordinatorLaneRecord> selected,
        IReadOnlyDictionary<string, (CoordinatorLaneState State, string? Summary)> previousStates,
        CoordinatorLaneRecord failingLane,
        CoordinatorLaneState failureState,
        bool clearVerifiedCommit,
        string integrationBranch,
        string targetBranch,
        IReadOnlyList<string> mergedLaneIds,
        IReadOnlyList<string> conflictedPaths,
        IReadOnlyList<LaneCheckResult> checkResults,
        string error)
    {
        var now = _time.GetUtcNow();
        var failed = new CoordinatorIntegrationResult(
            RunId: run.RunId,
            IntegrationBranch: integrationBranch,
            TargetBranch: targetBranch,
            MergedLaneIds: [.. mergedLaneIds],
            ConflictedPaths: [.. conflictedPaths],
            CheckResults: [.. checkResults],
            Succeeded: false,
            Error: error,
            VerifiedAt: null);

        lock (_gate)
        {
            foreach (var lane in selected)
            {
                if (ReferenceEquals(lane, failingLane))
                {
                    lane.State = failureState;
                    if (clearVerifiedCommit)
                    {
                        lane.VerifiedHeadCommit = null;
                    }

                    lane.Summary = error;
                    lane.UpdatedAt = now;
                }
                else if (previousStates.TryGetValue(lane.LaneId, out var prev))
                {
                    lane.State = prev.State;
                    lane.Summary = prev.Summary;
                    lane.UpdatedAt = now;
                }
            }

            run.LastIntegration = failed;
            run.UpdatedAt = now;
            PersistLocked();
        }

        NotifyStateChanged();
        return failed;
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
            MergedLaneIds: [.. mergedLaneIds],
            ConflictedPaths: [.. conflictedPaths],
            CheckResults: [.. checkResults],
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

        NotifyStateChanged();
        return failed;
    }

    private async Task<string?> ResolveLaneCommitAsync(
        string repositoryRoot,
        string worktreePath,
        string branch,
        CancellationToken cancellationToken)
    {
        var resolved = await _git.ResolveCommitHashAsync(repositoryRoot, branch, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        return await _git.GetHeadHashAsync(worktreePath, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryCleanupTrialWorktreeAsync(
        string repositoryRoot,
        string tempWorktreePath,
        string integrationBranch,
        string? tempParentToDelete)
    {
        try
        {
            _ = await _git.RemoveWorktreeAsync(repositoryRoot, tempWorktreePath, force: true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }

        try
        {
            _ = await _git.PruneWorktreesAsync(repositoryRoot, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }

        try
        {
            _ = await _git.DeleteBranchAsync(repositoryRoot, integrationBranch, force: true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }

        TryDeleteDirectory(tempWorktreePath);
        if (!string.IsNullOrWhiteSpace(tempParentToDelete))
        {
            TryDeleteDirectory(tempParentToDelete);
        }
    }

    private void NotifyStateChanged()
    {
        var handler = StateChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static bool IsLaneActive(CoordinatorLaneState state) =>
        state is CoordinatorLaneState.Checking or CoordinatorLaneState.IntegrationTesting;

    private static string ShortHash(string hash) => hash.Length > 8 ? hash[..8] : hash;

    private CoordinatorRunRecord RequireRunLocked(string runId) =>
        _runs.TryGetValue(runId, out var run)
            ? run
            : throw new KeyNotFoundException($"Coordinator run '{runId}' was not found.");

    private static CoordinatorLaneRecord RequireLaneLocked(CoordinatorRunRecord run, string laneId) =>
        run.Lanes.FirstOrDefault(l => string.Equals(l.LaneId, laneId, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Lane '{laneId}' was not found in run '{run.RunId}'.");

    private void LoadPersistedRuns()
    {
        var load = _store.TryLoad();
        if (load.Status != CoordinatorLedgerLoadStatus.Loaded || load.Document is null || load.Document.Runs.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var reconciled = false;
        lock (_gate)
        {
            foreach (var runDoc in load.Document.Runs)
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
                        lane.VerifiedHeadCommit = null;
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
        var doc = new CoordinatorLedgerDocument
        {
            Version = CoordinatorLedgerDocument.CurrentVersion,
            Runs = _runs.Values.Select(ToDocument).ToList(),
        };
        _ = _store.TrySave(doc);
    }

    private static CoordinatorRunRecord CloneRun(CoordinatorRunRecord run) => new()
    {
        RunId = run.RunId,
        BatchId = run.BatchId,
        Title = run.Title,
        RepositoryRoot = run.RepositoryRoot,
        BaseBranch = run.BaseBranch,
        BaseCommit = run.BaseCommit,
        Lanes = run.Lanes.Select(CloneLane).ToList(),
        LastIntegration = run.LastIntegration is null
            ? null
            : new CoordinatorIntegrationResult(
                run.LastIntegration.RunId,
                run.LastIntegration.IntegrationBranch,
                run.LastIntegration.TargetBranch,
                [.. run.LastIntegration.MergedLaneIds],
                [.. run.LastIntegration.ConflictedPaths],
                [.. run.LastIntegration.CheckResults],
                run.LastIntegration.Succeeded,
                run.LastIntegration.Error,
                run.LastIntegration.VerifiedAt),
        CreatedAt = run.CreatedAt,
        UpdatedAt = run.UpdatedAt,
    };

    private static CoordinatorLaneRecord CloneLane(CoordinatorLaneRecord lane) => new()
    {
        LaneId = lane.LaneId,
        TaskId = lane.TaskId,
        WorktreePath = lane.WorktreePath,
        Branch = lane.Branch,
        Brief = CloneBrief(lane.Brief),
        State = lane.State,
        VerifiedHeadCommit = lane.VerifiedHeadCommit,
        ScopeAudit = lane.ScopeAudit is null
            ? null
            : new LaneScopeAudit(
                [.. lane.ScopeAudit.ChangedFiles],
                [.. lane.ScopeAudit.OutOfScopeFiles],
                [.. lane.ScopeAudit.ForbiddenHits],
                lane.ScopeAudit.Passed,
                lane.ScopeAudit.Error),
        CheckResults = [.. lane.CheckResults],
        ReviewVerdict = lane.ReviewVerdict,
        Summary = lane.Summary,
        UpdatedAt = lane.UpdatedAt,
    };

    private static LaneBrief CloneBrief(LaneBrief brief) => new()
    {
        Goal = brief.Goal,
        BaseCommit = brief.BaseCommit,
        AllowedPaths = [.. brief.AllowedPaths],
        ForbiddenPaths = [.. brief.ForbiddenPaths],
        Checks = [.. brief.Checks],
        RequireCleanWorkingTree = brief.RequireCleanWorkingTree,
    };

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
            VerifiedHeadCommit = l.VerifiedHeadCommit,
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
            ReviewVerdict = l.ReviewVerdict is null
                ? null
                : new CoordinatorReviewVerdictDocument
                {
                    ReviewerAgentId = l.ReviewVerdict.ReviewerAgentId,
                    Summary = l.ReviewVerdict.Summary,
                    Approved = l.ReviewVerdict.Approved,
                    ReviewedAt = l.ReviewVerdict.ReviewedAt,
                    ReviewerItemId = l.ReviewVerdict.ReviewerItemId,
                },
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
            VerifiedHeadCommit = l.VerifiedHeadCommit,
            ScopeAudit = l.ScopeAudit is null
                ? null
                : new LaneScopeAudit(
                    [.. l.ScopeAudit.ChangedFiles],
                    [.. l.ScopeAudit.OutOfScopeFiles],
                    [.. l.ScopeAudit.ForbiddenHits],
                    l.ScopeAudit.Passed,
                    l.ScopeAudit.Error),
            CheckResults = l.CheckResults.Select(static r => new LaneCheckResult(
                r.Name, r.Command, r.ExitCode, r.DurationMs, r.Summary, r.Passed, r.TimedOut)).ToList(),
            ReviewVerdict = l.ReviewVerdict is null
                ? null
                : new CoordinatorReviewVerdict(
                    l.ReviewVerdict.ReviewerAgentId,
                    l.ReviewVerdict.Summary,
                    l.ReviewVerdict.Approved,
                    l.ReviewVerdict.ReviewedAt,
                    l.ReviewVerdict.ReviewerItemId),
            Summary = l.Summary,
            UpdatedAt = l.UpdatedAt,
        }).ToList(),
        LastIntegration = doc.LastIntegration is null
            ? null
            : new CoordinatorIntegrationResult(
                doc.LastIntegration.RunId,
                doc.LastIntegration.IntegrationBranch,
                doc.LastIntegration.TargetBranch,
                [.. doc.LastIntegration.MergedLaneIds],
                [.. doc.LastIntegration.ConflictedPaths],
                doc.LastIntegration.CheckResults.Select(static r => new LaneCheckResult(
                    r.Name, r.Command, r.ExitCode, r.DurationMs, r.Summary, r.Passed, r.TimedOut)).ToList(),
                doc.LastIntegration.Succeeded,
                doc.LastIntegration.Error,
                doc.LastIntegration.VerifiedAt),
        CreatedAt = doc.CreatedAt,
        UpdatedAt = doc.UpdatedAt,
    };

    private sealed class KeyedAsyncGate
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, GateEntry> _entries = new(StringComparer.Ordinal);

        private sealed class GateEntry
        {
            public SemaphoreSlim Semaphore { get; } = new(1, 1);
            public int RefCount;
        }

        private sealed class Releaser(KeyedAsyncGate owner, string key, GateEntry entry) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                owner.Release(key, entry);
            }
        }

        public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
        {
            GateEntry entry;
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out var existing))
                {
                    entry = new GateEntry();
                    _entries[key] = entry;
                }
                else
                {
                    entry = existing;
                }

                entry.RefCount++;
            }

            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new Releaser(this, key, entry);
            }
            catch
            {
                DecrementWithoutRelease(key, entry);
                throw;
            }
        }

        private void Release(string key, GateEntry entry)
        {
            entry.Semaphore.Release();
            DecrementWithoutRelease(key, entry);
        }

        private void DecrementWithoutRelease(string key, GateEntry entry)
        {
            lock (_lock)
            {
                entry.RefCount--;
                if (entry.RefCount == 0 && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                    entry.Semaphore.Dispose();
                }
            }
        }
    }
}
