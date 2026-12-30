namespace Octopus.App.Collab;

/// <summary>When a sealed batch is considered settled: every member, the first explicit report, or only via <c>batch_resume</c>.</summary>
public enum CollabBatchJoinPolicy
{
    All,
    Any,
    Manual,
}

/// <summary>How the batch owner learns that the batch settled.</summary>
public enum CollabBatchWakePolicy
{
    IdleOnly,
    Immediate,
}

public enum CollabBatchState
{
    Open,
    Sealed,
    Paused,
    Settled,
    Cancelled,
}

public static class CollabBatchKeys
{
    public static string ToKey(this CollabBatchJoinPolicy policy) => policy switch
    {
        CollabBatchJoinPolicy.Any => "any",
        CollabBatchJoinPolicy.Manual => "manual",
        _ => "all",
    };

    public static CollabBatchJoinPolicy? ParseJoinPolicy(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return CollabBatchJoinPolicy.All;
        return key.Trim().ToLowerInvariant() switch
        {
            "all" => CollabBatchJoinPolicy.All,
            "any" => CollabBatchJoinPolicy.Any,
            "manual" => CollabBatchJoinPolicy.Manual,
            _ => null,
        };
    }

    public static string ToKey(this CollabBatchWakePolicy policy) => policy switch
    {
        CollabBatchWakePolicy.Immediate => "immediate",
        _ => "idle_only",
    };

    public static CollabBatchWakePolicy? ParseWakePolicy(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return CollabBatchWakePolicy.IdleOnly;
        return key.Trim().ToLowerInvariant() switch
        {
            "idle_only" => CollabBatchWakePolicy.IdleOnly,
            "immediate" => CollabBatchWakePolicy.Immediate,
            _ => null,
        };
    }

    public static string ToKey(this CollabBatchState state) => state switch
    {
        CollabBatchState.Sealed => "sealed",
        CollabBatchState.Paused => "paused",
        CollabBatchState.Settled => "settled",
        CollabBatchState.Cancelled => "cancelled",
        _ => "open",
    };

    public static CollabBatchState ParseState(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "sealed" => CollabBatchState.Sealed,
        "paused" => CollabBatchState.Paused,
        "settled" => CollabBatchState.Settled,
        "cancelled" => CollabBatchState.Cancelled,
        _ => CollabBatchState.Open,
    };
}

public sealed class CollabBatchMember
{
    public required string TaskId { get; init; }
    public required string SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? Stage { get; init; }

    /// <summary>An explicit terminal <c>reply_thread</c> (<c>agreed</c> or <c>blocked</c>) arrived.</summary>
    public bool Reported { get; set; }

    /// <summary>The member's turn ended without an explicit terminal <c>reply_thread</c>; non-terminal in an <c>all</c> batch.</summary>
    public bool TentativeReported { get; set; }

    public string? ReportStatus { get; set; }
    public string? ReportText { get; set; }
    public DateTimeOffset? ReportedAt { get; set; }
}

public sealed class CollabBatchRecord
{
    public required string BatchId { get; init; }
    public required string CallerItemId { get; init; }
    public required string Title { get; init; }
    public CollabBatchJoinPolicy JoinPolicy { get; init; } = CollabBatchJoinPolicy.All;
    public CollabBatchWakePolicy WakePolicy { get; init; } = CollabBatchWakePolicy.IdleOnly;
    public CollabBatchState State { get; set; } = CollabBatchState.Open;
    public bool Paused { get; set; }
    public List<CollabBatchMember> Members { get; init; } = [];
    public int ExpectedMemberCount { get; set; }
    public bool AcceptsMembers => State == CollabBatchState.Open && SealedAt is null;
    public bool IsFinished => State is CollabBatchState.Settled or CollabBatchState.Cancelled;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SealedAt { get; set; }
    public DateTimeOffset? SettledAt { get; set; }
    public bool Triggered { get; set; }
    public string? TriggeredReason { get; set; }
    public string? WakeDeliveryId { get; set; }
    public string? WakeDeliveryState { get; set; }
    /// <summary>Persisted aggregate wake text while <see cref="WakeDeliveryState"/> is <c>queued_for_idle</c>, so restarts still deliver it.</summary>
    public string? WakeEnvelope { get; set; }
    public string? OpenKey { get; init; }
    public string? SealKey { get; set; }
    public long UpdatedSeq { get; set; }
}

public sealed record BatchEvaluation(
    bool ShouldTrigger,
    string? Reason,
    int Expected,
    int Settled,
    int Failed,
    int Running,
    int Queued,
    int Reported,
    int Tentative)
{
    public bool AllTerminal => Expected > 0 && Settled + Failed >= Expected;
}
