using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Platform;

namespace Octopus.App.Collab;

internal sealed class CoordinatorLedgerDocument
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("runs")]
    public List<CoordinatorRunDocument> Runs { get; set; } = [];
}

internal sealed class CoordinatorRunDocument
{
    [JsonPropertyName("run_id")]
    public string RunId { get; set; } = "";

    [JsonPropertyName("batch_id")]
    public string? BatchId { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("repository_root")]
    public string RepositoryRoot { get; set; } = "";

    [JsonPropertyName("base_branch")]
    public string BaseBranch { get; set; } = "";

    [JsonPropertyName("base_commit")]
    public string BaseCommit { get; set; } = "";

    [JsonPropertyName("lanes")]
    public List<CoordinatorLaneDocument> Lanes { get; set; } = [];

    [JsonPropertyName("last_integration")]
    public CoordinatorIntegrationDocument? LastIntegration { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class CoordinatorLaneDocument
{
    [JsonPropertyName("lane_id")]
    public string LaneId { get; set; } = "";

    [JsonPropertyName("task_id")]
    public string? TaskId { get; set; }

    [JsonPropertyName("worktree_path")]
    public string WorktreePath { get; set; } = "";

    [JsonPropertyName("branch")]
    public string Branch { get; set; } = "";

    [JsonPropertyName("brief")]
    public LaneBriefDocument Brief { get; set; } = new();

    [JsonPropertyName("state")]
    public string State { get; set; } = "planned";

    [JsonPropertyName("verified_head_commit")]
    public string? VerifiedHeadCommit { get; set; }

    [JsonPropertyName("scope_audit")]
    public LaneScopeAuditDocument? ScopeAudit { get; set; }

    [JsonPropertyName("check_results")]
    public List<LaneCheckResultDocument> CheckResults { get; set; } = [];

    [JsonPropertyName("review_verdict")]
    public CoordinatorReviewVerdictDocument? ReviewVerdict { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class CoordinatorReviewVerdictDocument
{
    [JsonPropertyName("reviewer_agent_id")]
    public string ReviewerAgentId { get; set; } = "";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("approved")]
    public bool Approved { get; set; }

    [JsonPropertyName("reviewed_at")]
    public DateTimeOffset ReviewedAt { get; set; }

    [JsonPropertyName("reviewer_item_id")]
    public string? ReviewerItemId { get; set; }
}

internal sealed class LaneBriefDocument
{
    [JsonPropertyName("goal")]
    public string Goal { get; set; } = "";

    [JsonPropertyName("base_commit")]
    public string BaseCommit { get; set; } = "";

    [JsonPropertyName("allowed_paths")]
    public List<string> AllowedPaths { get; set; } = [];

    [JsonPropertyName("forbidden_paths")]
    public List<string> ForbiddenPaths { get; set; } = [];

    [JsonPropertyName("checks")]
    public List<LaneCheckSpecDocument> Checks { get; set; } = [];

    [JsonPropertyName("require_clean_working_tree")]
    public bool RequireCleanWorkingTree { get; set; } = true;
}

internal sealed class LaneCheckSpecDocument
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("command")]
    public string Command { get; set; } = "";

    [JsonPropertyName("timeout_seconds")]
    public int TimeoutSeconds { get; set; } = 120;
}

internal sealed class LaneScopeAuditDocument
{
    [JsonPropertyName("changed_files")]
    public List<string> ChangedFiles { get; set; } = [];

    [JsonPropertyName("out_of_scope_files")]
    public List<string> OutOfScopeFiles { get; set; } = [];

    [JsonPropertyName("forbidden_hits")]
    public List<string> ForbiddenHits { get; set; } = [];

    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

internal sealed class LaneCheckResultDocument
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("command")]
    public string Command { get; set; } = "";

    [JsonPropertyName("exit_code")]
    public int ExitCode { get; set; }

    [JsonPropertyName("duration_ms")]
    public long DurationMs { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("timed_out")]
    public bool TimedOut { get; set; }
}

internal sealed class CoordinatorIntegrationDocument
{
    [JsonPropertyName("run_id")]
    public string RunId { get; set; } = "";

    [JsonPropertyName("integration_branch")]
    public string IntegrationBranch { get; set; } = "";

    [JsonPropertyName("target_branch")]
    public string TargetBranch { get; set; } = "";

    [JsonPropertyName("merged_lane_ids")]
    public List<string> MergedLaneIds { get; set; } = [];

    [JsonPropertyName("conflicted_paths")]
    public List<string> ConflictedPaths { get; set; } = [];

    [JsonPropertyName("check_results")]
    public List<LaneCheckResultDocument> CheckResults { get; set; } = [];

    [JsonPropertyName("succeeded")]
    public bool Succeeded { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("verified_at")]
    public DateTimeOffset? VerifiedAt { get; set; }
}

internal enum CoordinatorLedgerLoadStatus
{
    NotFound,
    Loaded,
    Failed,
}

internal readonly record struct CoordinatorLedgerLoadResult(
    CoordinatorLedgerLoadStatus Status,
    CoordinatorLedgerDocument? Document);

[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CoordinatorLedgerDocument))]
internal sealed partial class CoordinatorLedgerJsonContext : JsonSerializerContext;

/// <summary>
/// Dedicated atomic JSON store for Coordinator runs at <c>{DataDirectory}/collab/coordinator.json</c>.
/// Isolated from <see cref="CollabLedgerStore"/> (<c>collab/state.json</c>) so collaboration ledger saves
/// never contend with or overwrite Coordinator guardrails state. NativeAOT safe.
/// </summary>
internal sealed class CoordinatorLedgerStore
{
    private readonly string? _filePath;
    private readonly Lock _ioGate = new();
    private bool _preserveExistingOnLoadFailure;

    public CoordinatorLedgerStore(IAppPaths? paths)
    {
        _filePath = paths is not null && !string.IsNullOrWhiteSpace(paths.DataDirectory)
            ? Path.Combine(paths.DataDirectory, "collab", "coordinator.json")
            : null;
    }

    internal string? FilePath => _filePath;

    internal Func<CoordinatorLedgerDocument, bool>? SaveOverride { get; set; }

    public CoordinatorLedgerLoadResult TryLoad()
    {
        if (string.IsNullOrWhiteSpace(_filePath))
        {
            return new CoordinatorLedgerLoadResult(CoordinatorLedgerLoadStatus.NotFound, null);
        }

        lock (_ioGate)
        {
            if (!File.Exists(_filePath))
            {
                _preserveExistingOnLoadFailure = false;
                return new CoordinatorLedgerLoadResult(CoordinatorLedgerLoadStatus.NotFound, null);
            }

            try
            {
                var json = File.ReadAllText(_filePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    _preserveExistingOnLoadFailure = true;
                    return new CoordinatorLedgerLoadResult(CoordinatorLedgerLoadStatus.Failed, null);
                }

                var doc = JsonSerializer.Deserialize(json, CoordinatorLedgerJsonContext.Default.CoordinatorLedgerDocument);
                if (doc is null || doc.Version > CoordinatorLedgerDocument.CurrentVersion)
                {
                    _preserveExistingOnLoadFailure = true;
                    return new CoordinatorLedgerLoadResult(CoordinatorLedgerLoadStatus.Failed, null);
                }

                _preserveExistingOnLoadFailure = false;
                return new CoordinatorLedgerLoadResult(CoordinatorLedgerLoadStatus.Loaded, doc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Preserve the existing file on disk instead of silently overwriting a locked or corrupted ledger.
                _preserveExistingOnLoadFailure = true;
                return new CoordinatorLedgerLoadResult(CoordinatorLedgerLoadStatus.Failed, null);
            }
        }
    }

    public bool TrySave(CoordinatorLedgerDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (SaveOverride is { } hook)
        {
            return hook(document);
        }

        if (string.IsNullOrWhiteSpace(_filePath))
        {
            return true;
        }

        lock (_ioGate)
        {
            if (_preserveExistingOnLoadFailure && File.Exists(_filePath))
            {
                return false;
            }

            string? tempPath = null;
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                tempPath = _filePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                var json = JsonSerializer.Serialize(document, CoordinatorLedgerJsonContext.Default.CoordinatorLedgerDocument);
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
                _preserveExistingOnLoadFailure = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                if (!string.IsNullOrWhiteSpace(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException) { }
                }

                return false;
            }
        }
    }
}
