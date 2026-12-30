using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Platform;

namespace Octopus.App.Collab;

internal sealed class CollabLedgerDocument
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("event_seq")]
    public long EventSeq { get; set; }

    [JsonPropertyName("batches")]
    public List<CollabBatchDocument> Batches { get; set; } = [];

    [JsonPropertyName("tasks")]
    public List<CollabTaskDocument> Tasks { get; set; } = [];

    [JsonPropertyName("idempotency")]
    public List<CollabIdempotencyDocument> Idempotency { get; set; } = [];

    [JsonPropertyName("events")]
    public List<CollabInboxEventDocument> Events { get; set; } = [];

    [JsonPropertyName("coordinator_runs")]
    public List<CoordinatorRunDocument> CoordinatorRuns { get; set; } = [];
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

    [JsonPropertyName("scope_audit")]
    public LaneScopeAuditDocument? ScopeAudit { get; set; }

    [JsonPropertyName("check_results")]
    public List<LaneCheckResultDocument> CheckResults { get; set; } = [];

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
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

internal sealed class CollabBatchDocument
{
    [JsonPropertyName("batch_id")]
    public string BatchId { get; set; } = "";

    [JsonPropertyName("caller")]
    public string Caller { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("join_policy")]
    public string JoinPolicy { get; set; } = "all";

    [JsonPropertyName("wake_policy")]
    public string WakePolicy { get; set; } = "idle_only";

    [JsonPropertyName("state")]
    public string State { get; set; } = "open";

    [JsonPropertyName("paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("expected_member_count")]
    public int ExpectedMemberCount { get; set; }

    [JsonPropertyName("members")]
    public List<CollabBatchMemberDocument> Members { get; set; } = [];

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("sealed_at")]
    public DateTimeOffset? SealedAt { get; set; }

    [JsonPropertyName("settled_at")]
    public DateTimeOffset? SettledAt { get; set; }

    [JsonPropertyName("triggered")]
    public bool Triggered { get; set; }

    [JsonPropertyName("triggered_reason")]
    public string? TriggeredReason { get; set; }

    [JsonPropertyName("wake_delivery_id")]
    public string? WakeDeliveryId { get; set; }

    [JsonPropertyName("wake_delivery_state")]
    public string? WakeDeliveryState { get; set; }

    [JsonPropertyName("wake_envelope")]
    public string? WakeEnvelope { get; set; }

    [JsonPropertyName("open_key")]
    public string? OpenKey { get; set; }

    [JsonPropertyName("seal_key")]
    public string? SealKey { get; set; }

    [JsonPropertyName("updated_seq")]
    public long UpdatedSeq { get; set; }
}

internal sealed class CollabBatchMemberDocument
{
    [JsonPropertyName("task_id")]
    public string TaskId { get; set; } = "";

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("thread_id")]
    public string? ThreadId { get; set; }

    [JsonPropertyName("stage")]
    public string? Stage { get; set; }

    [JsonPropertyName("reported")]
    public bool Reported { get; set; }

    [JsonPropertyName("tentative_reported")]
    public bool TentativeReported { get; set; }

    [JsonPropertyName("report_status")]
    public string? ReportStatus { get; set; }

    [JsonPropertyName("report_text")]
    public string? ReportText { get; set; }

    [JsonPropertyName("reported_at")]
    public DateTimeOffset? ReportedAt { get; set; }
}

internal sealed class CollabTaskDocument
{
    [JsonPropertyName("task_id")]
    public string TaskId { get; set; } = "";

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; set; } = "";

    [JsonPropertyName("target_item_id")]
    public string TargetItemId { get; set; } = "";

    [JsonPropertyName("caller_item_id")]
    public string CallerItemId { get; set; } = "";

    [JsonPropertyName("target_agent_id")]
    public string TargetAgentId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "running";

    [JsonPropertyName("outcome")]
    public string? Outcome { get; set; }

    [JsonPropertyName("reported_summary")]
    public string? ReportedSummary { get; set; }

    [JsonPropertyName("batch_id")]
    public string? BatchId { get; set; }

    [JsonPropertyName("stage")]
    public string? Stage { get; set; }

    [JsonPropertyName("delivery_id")]
    public string? DeliveryId { get; set; }

    [JsonPropertyName("active_delivery_id")]
    public string? ActiveDeliveryId { get; set; }

    [JsonPropertyName("result_delivery_id")]
    public string? ResultDeliveryId { get; set; }

    [JsonPropertyName("workspace_id")]
    public string? WorkspaceId { get; set; }

    [JsonPropertyName("worktree_branch")]
    public string? WorktreeBranch { get; set; }

    [JsonPropertyName("working_directory")]
    public string? WorkingDirectory { get; set; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("isolation")]
    public string Isolation { get; set; } = "shared";

    [JsonPropertyName("permission")]
    public string Permission { get; set; } = "default";

    [JsonPropertyName("surface")]
    public string Surface { get; set; } = "gui";

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("effort")]
    public string? Effort { get; set; }

    [JsonPropertyName("source_snapshot_id")]
    public string? SourceSnapshotId { get; set; }

    [JsonPropertyName("source_snapshot_fingerprint")]
    public string? SourceSnapshotFingerprint { get; set; }

    [JsonPropertyName("source_snapshot_head")]
    public string? SourceSnapshotHead { get; set; }

    [JsonPropertyName("dedup_key")]
    public string? DedupKey { get; set; }

    [JsonPropertyName("independent_judge_requested")]
    public bool IndependentJudgeRequested { get; set; }

    [JsonPropertyName("independent_judge_confirmed")]
    public bool IndependentJudgeConfirmed { get; set; }

    [JsonPropertyName("independent_judge_confirmation_event_id")]
    public string? IndependentJudgeConfirmationEventId { get; set; }

    [JsonPropertyName("receipt_json")]
    public string? ReceiptJson { get; set; }

    [JsonPropertyName("updated_seq")]
    public long UpdatedSeq { get; set; }
}

internal sealed class CollabIdempotencyDocument
{
    [JsonPropertyName("caller")]
    public string Caller { get; set; } = "";

    [JsonPropertyName("tool")]
    public string Tool { get; set; } = "";

    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("payload_json")]
    public string PayloadJson { get; set; } = "";

    [JsonPropertyName("fingerprint")]
    public string? Fingerprint { get; set; }

    [JsonPropertyName("recorded_seq")]
    public long RecordedSeq { get; set; }
}

internal sealed class CollabInboxEventDocument
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("event_id")]
    public string EventId { get; set; } = "";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; set; } = "";

    [JsonPropertyName("task_id")]
    public string? TaskId { get; set; }

    [JsonPropertyName("delivery_id")]
    public string? DeliveryId { get; set; }

    [JsonPropertyName("from_item_id")]
    public string FromItemId { get; set; } = "";

    [JsonPropertyName("target_item_id")]
    public string? TargetItemId { get; set; }

    [JsonPropertyName("outcome")]
    public string? Outcome { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("payload_json")]
    public string? PayloadJson { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("visible_to")]
    public List<string> VisibleTo { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CollabLedgerDocument))]
internal sealed partial class CollabLedgerJsonContext : JsonSerializerContext;

/// <summary>
/// Durable atomic JSON file store for collaboration batches, tasks, idempotency keys, and durable events.
/// NativeAOT safe (uses <see cref="CollabLedgerJsonContext"/>).
/// </summary>
internal sealed class CollabLedgerStore
{
    private readonly string? _filePath;
    private readonly Lock _ioGate = new();

    public CollabLedgerStore(IAppPaths? paths)
    {
        _filePath = paths is not null && !string.IsNullOrWhiteSpace(paths.DataDirectory)
            ? Path.Combine(paths.DataDirectory, "collab", "state.json")
            : null;
    }

    internal Func<CollabLedgerDocument, bool>? SaveOverride { get; set; }

    public CollabLedgerDocument? TryLoad()
    {
        if (string.IsNullOrWhiteSpace(_filePath)) return null;
        lock (_ioGate)
        {
            if (!File.Exists(_filePath)) return null;
            try
            {
                var json = File.ReadAllText(_filePath);
                if (string.IsNullOrWhiteSpace(json)) return null;
                var doc = JsonSerializer.Deserialize(json, CollabLedgerJsonContext.Default.CollabLedgerDocument);
                if (doc is null || doc.Version > CollabLedgerDocument.CurrentVersion) return null;
                return doc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>Loads the existing ledger document (or creates an empty one), applies <paramref name="mutate"/>, and saves atomically.</summary>
    public bool TryUpdate(Action<CollabLedgerDocument> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (_ioGate)
        {
            var doc = TryLoadUnlocked() ?? new CollabLedgerDocument();
            mutate(doc);
            return TrySaveUnlocked(doc);
        }
    }

    private CollabLedgerDocument? TryLoadUnlocked()
    {
        if (string.IsNullOrWhiteSpace(_filePath) || !File.Exists(_filePath)) return null;
        try
        {
            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json)) return null;
            var doc = JsonSerializer.Deserialize(json, CollabLedgerJsonContext.Default.CollabLedgerDocument);
            if (doc is null || doc.Version > CollabLedgerDocument.CurrentVersion) return null;
            return doc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private bool TrySaveUnlocked(CollabLedgerDocument document)
    {
        if (SaveOverride is { } hook)
        {
            return hook(document);
        }

        if (string.IsNullOrWhiteSpace(_filePath))
        {
            return true;
        }

        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = _filePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            var json = JsonSerializer.Serialize(document, CollabLedgerJsonContext.Default.CollabLedgerDocument);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public bool TrySave(CollabLedgerDocument document)
    {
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
            return TrySaveUnlocked(document);
        }
    }
}
