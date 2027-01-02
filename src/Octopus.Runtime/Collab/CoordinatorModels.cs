namespace Octopus.App.Collab;

/// <summary>Lifecycle state of a lean Coordinator lane across scope audit, checks, and trial integration.</summary>
public enum CoordinatorLaneState
{
    Planned,
    Running,
    Checking,
    ScopeViolated,
    CheckFailed,
    Passed,
    IntegrationTesting,
    Conflict,
    IntegrationFailed,
    Verified,
    Merged,
    Rejected,
    Failed,
    Cancelled,
}

/// <summary>Visual severity bucket for verification badges in UI lists.</summary>
public static class CoordinatorBadgeKinds
{
    public const string Ok = "ok";
    public const string Pending = "pending";
    public const string Error = "error";
}

/// <summary>Stable wire and persistence keys for <see cref="CoordinatorLaneState"/>.</summary>
public static class CoordinatorLaneStateKeys
{
    public static string ToKey(this CoordinatorLaneState state) => state switch
    {
        CoordinatorLaneState.Running => "running",
        CoordinatorLaneState.Checking => "checking",
        CoordinatorLaneState.ScopeViolated => "scope_violated",
        CoordinatorLaneState.CheckFailed => "check_failed",
        CoordinatorLaneState.Passed => "passed",
        CoordinatorLaneState.IntegrationTesting => "integration_testing",
        CoordinatorLaneState.Conflict => "conflict",
        CoordinatorLaneState.IntegrationFailed => "integration_failed",
        CoordinatorLaneState.Verified => "verified",
        CoordinatorLaneState.Merged => "merged",
        CoordinatorLaneState.Rejected => "rejected",
        CoordinatorLaneState.Failed => "failed",
        CoordinatorLaneState.Cancelled => "cancelled",
        _ => "planned",
    };

    public static CoordinatorLaneState Parse(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "running" => CoordinatorLaneState.Running,
        "checking" => CoordinatorLaneState.Checking,
        "scope_violated" => CoordinatorLaneState.ScopeViolated,
        "check_failed" => CoordinatorLaneState.CheckFailed,
        "passed" => CoordinatorLaneState.Passed,
        "integration_testing" => CoordinatorLaneState.IntegrationTesting,
        "conflict" => CoordinatorLaneState.Conflict,
        "integration_failed" => CoordinatorLaneState.IntegrationFailed,
        "verified" => CoordinatorLaneState.Verified,
        "merged" => CoordinatorLaneState.Merged,
        "rejected" => CoordinatorLaneState.Rejected,
        "failed" => CoordinatorLaneState.Failed,
        "cancelled" => CoordinatorLaneState.Cancelled,
        _ => CoordinatorLaneState.Planned,
    };

    public static string ToBadgeKind(this CoordinatorLaneState state) => state switch
    {
        CoordinatorLaneState.Passed or CoordinatorLaneState.Verified or CoordinatorLaneState.Merged => CoordinatorBadgeKinds.Ok,
        CoordinatorLaneState.ScopeViolated
            or CoordinatorLaneState.CheckFailed
            or CoordinatorLaneState.Conflict
            or CoordinatorLaneState.IntegrationFailed
            or CoordinatorLaneState.Rejected
            or CoordinatorLaneState.Failed => CoordinatorBadgeKinds.Error,
        _ => CoordinatorBadgeKinds.Pending,
    };
}

/// <summary>One automated acceptance command run inside a lane or temporary integration worktree.</summary>
public sealed record LaneCheckSpec(
    string Name,
    string Command,
    int TimeoutSeconds = 120);

/// <summary>Structured contract constraining what a worker lane may modify and how it is verified.</summary>
public sealed class LaneBrief
{
    public required string Goal { get; init; }
    public required string BaseCommit { get; init; }
    public List<string> AllowedPaths { get; init; } = [];
    public List<string> ForbiddenPaths { get; init; } = [];
    public List<LaneCheckSpec> Checks { get; init; } = [];
    public bool RequireCleanWorkingTree { get; init; } = true;
}

/// <summary>Result of checking a lane's changed files against its <see cref="LaneBrief"/> path boundaries.</summary>
public sealed record LaneScopeAudit(
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> OutOfScopeFiles,
    IReadOnlyList<string> ForbiddenHits,
    bool Passed,
    string? Error = null);

/// <summary>Outcome of executing a single <see cref="LaneCheckSpec"/>.</summary>
public sealed record LaneCheckResult(
    string Name,
    string Command,
    int ExitCode,
    long DurationMs,
    string Summary,
    bool Passed,
    bool TimedOut = false);

/// <summary>Outcome of trial-merging one or more passing lanes into a temporary integration branch.</summary>
public sealed record CoordinatorIntegrationResult(
    string RunId,
    string IntegrationBranch,
    string TargetBranch,
    IReadOnlyList<string> MergedLaneIds,
    IReadOnlyList<string> ConflictedPaths,
    IReadOnlyList<LaneCheckResult> CheckResults,
    bool Succeeded,
    string? Error = null,
    DateTimeOffset? VerifiedAt = null);

/// <summary>Structured verdict returned by an on-demand read-only reviewer for a passing lane.</summary>
public sealed record CoordinatorReviewVerdict(
    string ReviewerAgentId,
    string Summary,
    bool Approved,
    DateTimeOffset ReviewedAt,
    string? ReviewerItemId = null);

/// <summary>One isolated worktree lane tracked under a <see cref="CoordinatorRunRecord"/>.</summary>
public sealed class CoordinatorLaneRecord
{
    public required string LaneId { get; init; }
    public string? TaskId { get; init; }
    public required string WorktreePath { get; init; }
    public required string Branch { get; init; }
    public required LaneBrief Brief { get; init; }
    public CoordinatorLaneState State { get; set; } = CoordinatorLaneState.Planned;
    public string? VerifiedHeadCommit { get; set; }
    public LaneScopeAudit? ScopeAudit { get; set; }
    public List<LaneCheckResult> CheckResults { get; set; } = [];
    public CoordinatorReviewVerdict? ReviewVerdict { get; set; }
    public string? Summary { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public bool CanIntegrate => State is CoordinatorLaneState.Passed or CoordinatorLaneState.Verified;
}

/// <summary>Top-level persisted record for a lean Coordinator verification run.</summary>
public sealed class CoordinatorRunRecord
{
    public required string RunId { get; init; }
    public string? BatchId { get; init; }
    public required string Title { get; init; }
    public required string RepositoryRoot { get; init; }
    public required string BaseBranch { get; init; }
    public required string BaseCommit { get; init; }
    public List<CoordinatorLaneRecord> Lanes { get; init; } = [];
    public CoordinatorIntegrationResult? LastIntegration { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
