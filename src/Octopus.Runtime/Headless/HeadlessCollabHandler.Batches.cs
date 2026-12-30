using System.Text.Json.Nodes;
using Octopus.App.Collab;
using Octopus.Core.Agents;
using Octopus.FileSystem;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessCollabHandler
{
    private readonly CollabLedgerStore _ledgerStore;
    private readonly Lock _persistGate = new();
    private readonly KeyedAsyncGate _operationGates = new();
    private readonly Dictionary<string, CollabBatchRecord> _batches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _batchByTask = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Caller, string Tool, string Key), IdempotencyEntry> _idempotency = new();
    private readonly Dictionary<string, DeferredBatchWake> _deferredBatchWakes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _batchWakeAttemptsInFlight = new(StringComparer.Ordinal);
    private bool _hostCanSubstantiateStrictIsolation;

    private sealed record IdempotencyEntry(string PayloadJson, string? Fingerprint, long RecordedSeq);

    private void RecordIdempotencyLocked(string caller, string tool, string key, string payloadJson, string? fingerprint) =>
        _idempotency[(caller, tool, key)] = new IdempotencyEntry(payloadJson, fingerprint, ++_nextSeq);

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
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                owner.Release(key, entry);
            }
        }

        public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
        {
            GateEntry entry;
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out entry!))
                {
                    entry = new GateEntry();
                    _entries[key] = entry;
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

    private sealed record DeferredBatchWake(
        string BatchId,
        string TargetItemId,
        string Envelope,
        string WakeDeliveryId);

    private sealed record BatchSettlementResult(
        bool Triggered,
        bool WakeDelivered,
        bool Deferred,
        bool SettlementSaved,
        string? WakeDeliveryId,
        string? WakeDeliveryState,
        BatchEvaluation Evaluation);

    internal bool HostCanSubstantiateStrictIsolation
    {
        get => _hostCanSubstantiateStrictIsolation;
        set => _hostCanSubstantiateStrictIsolation = value;
    }

    internal Func<CollabLedgerDocument, bool>? LedgerSaveOverrideForTests
    {
        get => _ledgerStore.SaveOverride;
        set => _ledgerStore.SaveOverride = value;
    }

    private void LoadPersistedLedger()
    {
        var doc = _ledgerStore.TryLoad();
        if (doc is null) return;

        lock (_gate)
        {
            if (doc.EventSeq > _nextSeq)
            {
                _nextSeq = doc.EventSeq;
            }

            foreach (var taskDoc in doc.Tasks)
            {
                if (string.IsNullOrWhiteSpace(taskDoc.TaskId)) continue;
                var tracked = new TrackedTask(
                    taskDoc.TaskId,
                    taskDoc.ThreadId,
                    taskDoc.TargetItemId,
                    taskDoc.CallerItemId,
                    taskDoc.WorkspaceId,
                    taskDoc.DeviceId)
                {
                    TargetAgentId = taskDoc.TargetAgentId,
                    Title = taskDoc.Title,
                    Status = ParseTaskStatus(taskDoc.Status),
                    Outcome = taskDoc.Outcome,
                    ReportedSummary = taskDoc.ReportedSummary,
                    BatchId = taskDoc.BatchId,
                    Stage = taskDoc.Stage,
                    DeliveryId = taskDoc.DeliveryId,
                    ActiveDeliveryId = taskDoc.ActiveDeliveryId,
                    ResultDeliveryId = taskDoc.ResultDeliveryId,
                    WorktreeBranch = taskDoc.WorktreeBranch,
                    WorkingDirectory = taskDoc.WorkingDirectory,
                    Isolation = taskDoc.Isolation,
                    Permission = taskDoc.Permission,
                    Surface = taskDoc.Surface,
                    Model = taskDoc.Model,
                    Effort = taskDoc.Effort,
                    SourceSnapshotId = taskDoc.SourceSnapshotId,
                    SourceSnapshotFingerprint = taskDoc.SourceSnapshotFingerprint,
                    SourceSnapshotHead = taskDoc.SourceSnapshotHead,
                    DedupKey = taskDoc.DedupKey,
                    IndependentJudgeRequested = taskDoc.IndependentJudgeRequested,
                    IndependentJudgeConfirmed = taskDoc.IndependentJudgeConfirmed,
                    IndependentJudgeConfirmationEventId = taskDoc.IndependentJudgeConfirmationEventId,
                    ReceiptJson = taskDoc.ReceiptJson,
                    UpdatedSeq = taskDoc.UpdatedSeq,
                };
                _tasks[tracked.TaskId] = tracked;

                if (!string.IsNullOrWhiteSpace(tracked.ThreadId) && !_threads.ContainsKey(tracked.ThreadId))
                {
                    var thread = new TrackedThread
                    {
                        InitiatorItemId = tracked.CallerItemId,
                        TaskId = tracked.TaskId,
                        HasEvents = true,
                    };
                    thread.Participants.Add(tracked.CallerItemId);
                    thread.EventParticipants.Add(tracked.CallerItemId);
                    if (!string.IsNullOrWhiteSpace(tracked.TargetItemId))
                    {
                        thread.Participants.Add(tracked.TargetItemId);
                        thread.EventParticipants.Add(tracked.TargetItemId);
                    }

                    _threads[tracked.ThreadId] = thread;
                }
            }

            foreach (var batchDoc in doc.Batches)
            {
                if (string.IsNullOrWhiteSpace(batchDoc.BatchId)) continue;
                var batch = new CollabBatchRecord
                {
                    BatchId = batchDoc.BatchId,
                    CallerItemId = batchDoc.Caller,
                    Title = string.IsNullOrWhiteSpace(batchDoc.Title) ? "Batch" : batchDoc.Title,
                    JoinPolicy = CollabBatchKeys.ParseJoinPolicy(batchDoc.JoinPolicy) ?? CollabBatchJoinPolicy.All,
                    WakePolicy = CollabBatchKeys.ParseWakePolicy(batchDoc.WakePolicy) ?? CollabBatchWakePolicy.IdleOnly,
                    State = CollabBatchKeys.ParseState(batchDoc.State),
                    Paused = batchDoc.Paused,
                    ExpectedMemberCount = batchDoc.ExpectedMemberCount,
                    CreatedAt = batchDoc.CreatedAt ?? _timeProvider.GetUtcNow(),
                    SealedAt = batchDoc.SealedAt,
                    SettledAt = batchDoc.SettledAt,
                    Triggered = batchDoc.Triggered,
                    TriggeredReason = batchDoc.TriggeredReason,
                    WakeDeliveryId = batchDoc.WakeDeliveryId,
                    WakeDeliveryState = batchDoc.WakeDeliveryState,
                    WakeEnvelope = batchDoc.WakeEnvelope,
                    OpenKey = batchDoc.OpenKey,
                    SealKey = batchDoc.SealKey,
                    UpdatedSeq = batchDoc.UpdatedSeq,
                };
                foreach (var memberDoc in batchDoc.Members)
                {
                    if (string.IsNullOrWhiteSpace(memberDoc.TaskId)) continue;
                    batch.Members.Add(new CollabBatchMember
                    {
                        TaskId = memberDoc.TaskId,
                        SessionId = memberDoc.SessionId,
                        ThreadId = memberDoc.ThreadId,
                        Stage = memberDoc.Stage,
                        Reported = memberDoc.Reported,
                        TentativeReported = memberDoc.TentativeReported,
                        ReportStatus = memberDoc.ReportStatus,
                        ReportText = memberDoc.ReportText,
                        ReportedAt = memberDoc.ReportedAt,
                    });
                    _batchByTask[memberDoc.TaskId] = batch.BatchId;
                }

                _batches[batch.BatchId] = batch;
                if (batch.Triggered
                    && string.Equals(batch.WakeDeliveryState, "queued_for_idle", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(batch.WakeDeliveryId)
                    && !string.IsNullOrWhiteSpace(batch.WakeEnvelope))
                {
                    _deferredBatchWakes[batch.BatchId] = new DeferredBatchWake(
                        batch.BatchId,
                        batch.CallerItemId,
                        batch.WakeEnvelope,
                        batch.WakeDeliveryId);
                }
            }

            foreach (var idem in doc.Idempotency)
            {
                if (string.IsNullOrWhiteSpace(idem.Caller)
                    || string.IsNullOrWhiteSpace(idem.Tool)
                    || string.IsNullOrWhiteSpace(idem.Key))
                {
                    continue;
                }

                _idempotency[(idem.Caller, idem.Tool, idem.Key)] = new IdempotencyEntry(idem.PayloadJson, idem.Fingerprint, idem.RecordedSeq);
            }

            foreach (var evtDoc in doc.Events)
            {
                var visible = new HashSet<string>(evtDoc.VisibleTo, StringComparer.Ordinal);
                _events.Add(new CollabEvent(
                    Seq: evtDoc.Seq,
                    Kind: evtDoc.Kind,
                    ThreadId: evtDoc.ThreadId,
                    TaskId: evtDoc.TaskId,
                    FromItemId: evtDoc.FromItemId,
                    TargetItemId: evtDoc.TargetItemId,
                    Outcome: evtDoc.Outcome,
                    Summary: evtDoc.Summary,
                    Timestamp: evtDoc.Timestamp,
                    VisibleToItemIds: visible,
                    EventId: evtDoc.EventId,
                    DeliveryId: evtDoc.DeliveryId,
                    PayloadJson: evtDoc.PayloadJson));
            }
        }
    }

    private CollabLedgerDocument BuildLedgerDocumentLocked()
    {
        var doc = new CollabLedgerDocument
        {
            EventSeq = _nextSeq,
        };

        foreach (var task in _tasks.Values)
        {
            doc.Tasks.Add(new CollabTaskDocument
            {
                TaskId = task.TaskId,
                ThreadId = task.ThreadId,
                TargetItemId = task.TargetItemId,
                CallerItemId = task.CallerItemId,
                TargetAgentId = task.TargetAgentId,
                Title = task.Title,
                Status = TaskStatusKey(task.Status),
                Outcome = task.Outcome,
                ReportedSummary = task.ReportedSummary,
                BatchId = task.BatchId,
                Stage = task.Stage,
                DeliveryId = task.DeliveryId,
                ActiveDeliveryId = task.ActiveDeliveryId,
                ResultDeliveryId = task.ResultDeliveryId,
                WorkspaceId = task.WorkspaceId,
                WorktreeBranch = task.WorktreeBranch,
                WorkingDirectory = task.WorkingDirectory,
                DeviceId = task.DeviceId,
                Isolation = task.Isolation,
                Permission = task.Permission,
                Surface = task.Surface,
                Model = task.Model,
                Effort = task.Effort,
                SourceSnapshotId = task.SourceSnapshotId,
                SourceSnapshotFingerprint = task.SourceSnapshotFingerprint,
                SourceSnapshotHead = task.SourceSnapshotHead,
                DedupKey = task.DedupKey,
                IndependentJudgeRequested = task.IndependentJudgeRequested,
                IndependentJudgeConfirmed = task.IndependentJudgeConfirmed,
                IndependentJudgeConfirmationEventId = task.IndependentJudgeConfirmationEventId,
                ReceiptJson = task.ReceiptJson,
                UpdatedSeq = task.UpdatedSeq,
            });
        }

        foreach (var batch in _batches.Values)
        {
            var batchDoc = new CollabBatchDocument
            {
                BatchId = batch.BatchId,
                Caller = batch.CallerItemId,
                Title = batch.Title,
                JoinPolicy = batch.JoinPolicy.ToKey(),
                WakePolicy = batch.WakePolicy.ToKey(),
                State = batch.State.ToKey(),
                Paused = batch.Paused,
                ExpectedMemberCount = batch.ExpectedMemberCount,
                CreatedAt = batch.CreatedAt,
                SealedAt = batch.SealedAt,
                SettledAt = batch.SettledAt,
                Triggered = batch.Triggered,
                TriggeredReason = batch.TriggeredReason,
                WakeDeliveryId = batch.WakeDeliveryId,
                WakeDeliveryState = batch.WakeDeliveryState,
                WakeEnvelope = batch.WakeEnvelope,
                OpenKey = batch.OpenKey,
                SealKey = batch.SealKey,
                UpdatedSeq = batch.UpdatedSeq,
            };
            foreach (var member in batch.Members)
            {
                batchDoc.Members.Add(new CollabBatchMemberDocument
                {
                    TaskId = member.TaskId,
                    SessionId = member.SessionId,
                    ThreadId = member.ThreadId,
                    Stage = member.Stage,
                    Reported = member.Reported,
                    TentativeReported = member.TentativeReported,
                    ReportStatus = member.ReportStatus,
                    ReportText = member.ReportText,
                    ReportedAt = member.ReportedAt,
                });
            }

            doc.Batches.Add(batchDoc);
        }

        foreach (var ((caller, tool, key), entry) in _idempotency)
        {
            doc.Idempotency.Add(new CollabIdempotencyDocument
            {
                Caller = caller,
                Tool = tool,
                Key = key,
                PayloadJson = entry.PayloadJson,
                Fingerprint = entry.Fingerprint,
                RecordedSeq = entry.RecordedSeq,
            });
        }

        foreach (var evt in _events)
        {
            doc.Events.Add(new CollabInboxEventDocument
            {
                Seq = evt.Seq,
                EventId = evt.EventId ?? "",
                Kind = evt.Kind,
                ThreadId = evt.ThreadId,
                TaskId = evt.TaskId,
                DeliveryId = evt.DeliveryId,
                FromItemId = evt.FromItemId,
                TargetItemId = evt.TargetItemId,
                Outcome = evt.Outcome,
                Summary = evt.Summary,
                PayloadJson = evt.PayloadJson,
                Timestamp = evt.Timestamp,
                VisibleTo = [.. evt.VisibleToItemIds],
            });
        }

        return doc;
    }

    private static string BuildRequestFingerprint(params string?[] parts)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var part in parts)
        {
            if (part is null)
            {
                sb.Append("null;");
            }
            else
            {
                sb.Append(part.Length).Append(':').Append(part).Append(';');
            }
        }

        return sb.ToString();
    }

    private const int MaxRetainedTerminalTasks = 200;
    private const int MaxRetainedTerminalBatches = 100;
    private const int MaxRetainedIdempotencyEntries = 500;

    private bool PersistLedger()
    {
        // Serialize snapshot capture and atomic write together so an older snapshot can never overwrite a newer state.
        lock (_persistGate)
        {
            CollabLedgerDocument snapshot;
            lock (_gate)
            {
                PruneTerminalLedgerStateLocked();
                snapshot = BuildLedgerDocumentLocked();
            }

            return _ledgerStore.TrySave(snapshot);
        }
    }

    private void PruneTerminalLedgerStateLocked()
    {
        if (_batches.Count > MaxRetainedTerminalBatches)
        {
            var terminalBatches = _batches.Values
                .Where(b => b.State == CollabBatchState.Settled
                    && !_deferredBatchWakes.ContainsKey(b.BatchId)
                    && !_batchWakeAttemptsInFlight.Contains(b.BatchId)
                    && !string.Equals(b.WakeDeliveryState, "queued_for_idle", StringComparison.Ordinal))
                .OrderBy(b => b.UpdatedSeq)
                .ToList();
            var excess = terminalBatches.Count - MaxRetainedTerminalBatches;
            for (var i = 0; i < excess; i++)
            {
                var victim = terminalBatches[i];
                _batches.Remove(victim.BatchId);
                foreach (var member in victim.Members)
                {
                    _batchByTask.Remove(member.TaskId);
                }
            }
        }

        if (_tasks.Count > MaxRetainedTerminalTasks)
        {
            var activeBatchTasks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in _batches.Values)
            {
                foreach (var m in b.Members)
                {
                    activeBatchTasks.Add(m.TaskId);
                }
            }

            var terminalTasks = _tasks.Values
                .Where(t => t.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled
                    && !activeBatchTasks.Contains(t.TaskId))
                .OrderBy(t => t.UpdatedSeq)
                .ToList();
            var excess = terminalTasks.Count - MaxRetainedTerminalTasks;
            for (var i = 0; i < excess; i++)
            {
                var victimTask = terminalTasks[i];
                _tasks.Remove(victimTask.TaskId);
                if (!string.IsNullOrWhiteSpace(victimTask.ThreadId)
                    && _threads.TryGetValue(victimTask.ThreadId, out var thread)
                    && string.Equals(thread.TaskId, victimTask.TaskId, StringComparison.Ordinal))
                {
                    _threads.Remove(victimTask.ThreadId);
                }
            }
        }

        if (_idempotency.Count > MaxRetainedIdempotencyEntries)
        {
            var toRemove = _idempotency.Count - MaxRetainedIdempotencyEntries;
            var victims = _idempotency
                .OrderBy(kv => kv.Value.RecordedSeq)
                .Take(toRemove)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in victims)
            {
                _idempotency.Remove(key);
            }
        }
    }

    private async Task<JsonObject> HandleBatchOpenAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var rawJoin = Str(args, "join_policy");
        var joinPolicy = CollabBatchKeys.ParseJoinPolicy(rawJoin);
        if (joinPolicy is null)
        {
            return Error("join_policy must be \"all\", \"any\", or \"manual\".");
        }

        var rawWake = Str(args, "wake_policy");
        var wakePolicy = CollabBatchKeys.ParseWakePolicy(rawWake);
        if (wakePolicy is null)
        {
            return Error("wake_policy must be \"idle_only\" or \"immediate\".");
        }

        var title = Str(args, "title") ?? "Batch";
        var key = Str(args, "idempotency_key");
        var requestFingerprint = BuildRequestFingerprint(title, joinPolicy.Value.ToKey(), wakePolicy.Value.ToKey());

        using var openGate = key is null
            ? null
            : await _operationGates.AcquireAsync($"idem:{callerItemId}:batch_open:{key}", ct).ConfigureAwait(false);

        CollabBatchRecord batch;
        lock (_gate)
        {
            if (key is not null)
            {
                var existing = FindBatchByOpenKeyLocked(callerItemId, key);
                if (existing is not null)
                {
                    var existingFp = BuildRequestFingerprint(existing.Title, existing.JoinPolicy.ToKey(), existing.WakePolicy.ToKey());
                    if (!string.Equals(existingFp, requestFingerprint, StringComparison.Ordinal))
                    {
                        return Error($"idempotency_key '{key}' was already used with different batch_open parameters.");
                    }

                    return Ok(new JsonObject
                    {
                        ["batch_id"] = existing.BatchId,
                        ["title"] = existing.Title,
                        ["state"] = existing.State.ToKey(),
                        ["join_policy"] = existing.JoinPolicy.ToKey(),
                        ["wake_policy"] = existing.WakePolicy.ToKey(),
                        ["deduplicated"] = true,
                    });
                }
            }

            batch = new CollabBatchRecord
            {
                BatchId = NewId("batch"),
                CallerItemId = callerItemId,
                Title = title,
                JoinPolicy = joinPolicy.Value,
                WakePolicy = wakePolicy.Value,
                State = CollabBatchState.Open,
                CreatedAt = _timeProvider.GetUtcNow(),
                OpenKey = key,
                UpdatedSeq = ++_nextSeq,
            };
            _batches[batch.BatchId] = batch;
        }

        if (!PersistLedger())
        {
            lock (_gate)
            {
                _batches.Remove(batch.BatchId);
            }

            return Error("Failed to persist opened batch to collaboration ledger.");
        }

        return Ok(new JsonObject
        {
            ["batch_id"] = batch.BatchId,
            ["title"] = batch.Title,
            ["state"] = batch.State.ToKey(),
            ["join_policy"] = batch.JoinPolicy.ToKey(),
            ["wake_policy"] = batch.WakePolicy.ToKey(),
            ["deduplicated"] = false,
        });
    }

    private async Task<JsonObject> HandleBatchSealAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var batchId = Str(args, "batch_id");
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return Error("batch_id is required.");
        }

        int? expectedCount = null;
        if (args is not null && args.TryGetPropertyValue("expected_count", out var countNode) && countNode is not null)
        {
            var parsed = Long(args, "expected_count");
            if (parsed is null || parsed.Value < 0 || parsed.Value > int.MaxValue)
            {
                return Error("expected_count must be a non-negative integer.");
            }

            expectedCount = (int)parsed.Value;
        }

        var key = Str(args, "idempotency_key");

        using var batchGate = await _operationGates.AcquireAsync($"batch:{callerItemId}:{batchId}", ct).ConfigureAwait(false);
        using var sealKeyGate = key is null
            ? null
            : await _operationGates.AcquireAsync($"idem:{callerItemId}:batch_seal:{key}", ct).ConfigureAwait(false);

        CollabBatchRecord? batch;
        BatchEvaluation evaluation;
        var shouldAttemptSettlement = false;
        var freshlySealed = false;

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out batch)
                || !string.Equals(batch.CallerItemId, callerItemId, StringComparison.Ordinal))
            {
                return Error($"Batch '{batchId}' was not found or is not owned by this session.");
            }

            if (key is not null)
            {
                var priorForKey = FindBatchBySealKeyLocked(callerItemId, key);
                if (priorForKey is not null && !string.Equals(priorForKey.BatchId, batchId, StringComparison.Ordinal))
                {
                    return Error($"idempotency_key '{key}' was already used to seal a different batch '{priorForKey.BatchId}'.");
                }
            }

            if (!batch.AcceptsMembers)
            {
                evaluation = EvaluateBatchLocked(batch);
                if (key is not null && string.Equals(batch.SealKey, key, StringComparison.Ordinal))
                {
                    if (expectedCount is { } requestedExpected && requestedExpected != batch.ExpectedMemberCount)
                    {
                        return Error($"idempotency_key '{key}' sealed batch '{batchId}' with expected_count={batch.ExpectedMemberCount}, not {requestedExpected}.");
                    }

                    // If settlement previously failed to persist, allow the same-key retry to attempt settlement again
                    // rather than falsely reporting settlement_saved=true.
                    if (batch.State == CollabBatchState.Sealed && !batch.Triggered && evaluation.ShouldTrigger)
                    {
                        shouldAttemptSettlement = true;
                    }
                    else
                    {
                        var wakeDelivered = string.Equals(batch.WakeDeliveryState, "delivered", StringComparison.Ordinal);
                        return Ok(BuildBatchSealPayload(
                            batch,
                            evaluation,
                            wakeDelivered: wakeDelivered,
                            settlementSaved: batch.Triggered || batch.State == CollabBatchState.Sealed,
                            deduplicated: true));
                    }
                }
                else if (key is null && batch.State == CollabBatchState.Sealed && !batch.Triggered && evaluation.ShouldTrigger)
                {
                    // Keyless retry on an already-sealed batch whose settlement was not yet triggered can evaluate settlement.
                    shouldAttemptSettlement = true;
                }
                else
                {
                    return Error($"Batch '{batchId}' is already {batch.State.ToKey()} and cannot be sealed again.");
                }
            }
            else
            {
                if (batch.Members.Count == 0)
                {
                    return Error("Cannot seal an empty batch; delegate at least one accepted member first.");
                }

                if (expectedCount is { } expected && expected != batch.Members.Count)
                {
                    return Error($"Batch '{batchId}' has {batch.Members.Count} accepted member(s), which does not match expected_count={expected}.");
                }

                batch.ExpectedMemberCount = batch.Members.Count;
                batch.State = CollabBatchState.Sealed;
                batch.SealedAt = _timeProvider.GetUtcNow();
                batch.SealKey = key;
                batch.UpdatedSeq = ++_nextSeq;
                evaluation = EvaluateBatchLocked(batch);
                shouldAttemptSettlement = evaluation.ShouldTrigger;
                freshlySealed = true;
            }
        }

        if (freshlySealed && !PersistLedger())
        {
            // Roll back fresh seal if persistence failed so caller can retry cleanly.
            lock (_gate)
            {
                if (batch is not null && !batch.Triggered && batch.State == CollabBatchState.Sealed)
                {
                    batch.State = CollabBatchState.Open;
                    batch.SealedAt = null;
                    batch.ExpectedMemberCount = 0;
                    batch.SealKey = null;
                }
            }

            return Ok(BuildBatchSealPayload(
                batch!,
                evaluation,
                wakeDelivered: false,
                settlementSaved: false,
                deduplicated: false,
                note: "Failed to persist batch seal to storage; batch remains open."));
        }

        if (shouldAttemptSettlement)
        {
            var settlement = await TrySettleBatchAsync(batch!.BatchId, evaluation.Reason ?? "seal", note: null, ct).ConfigureAwait(false);
            return Ok(BuildBatchSealPayload(
                batch,
                settlement.Evaluation,
                wakeDelivered: settlement.WakeDelivered,
                settlementSaved: settlement.SettlementSaved,
                deduplicated: false));
        }

        return Ok(BuildBatchSealPayload(
            batch!,
            evaluation,
            wakeDelivered: false,
            settlementSaved: true,
            deduplicated: false));
    }

    private async Task<JsonObject> HandleBatchResumeAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var batchId = Str(args, "batch_id");
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return Error("batch_id is required.");
        }

        var note = Str(args, "note");
        using var batchGate = await _operationGates.AcquireAsync($"batch:{callerItemId}:{batchId}", ct).ConfigureAwait(false);
        CollabBatchRecord? batch;
        BatchEvaluation evaluation;
        var shouldSettleNow = false;

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out batch)
                || !string.Equals(batch.CallerItemId, callerItemId, StringComparison.Ordinal))
            {
                return Error($"Batch '{batchId}' was not found or is not owned by this session.");
            }

            if (batch.Triggered || batch.State == CollabBatchState.Settled)
            {
                evaluation = EvaluateBatchLocked(batch);
                var delivered = string.Equals(batch.WakeDeliveryState, "delivered", StringComparison.Ordinal);
                return Ok(BuildBatchSealPayload(
                    batch,
                    evaluation,
                    wakeDelivered: delivered,
                    settlementSaved: true,
                    deduplicated: true));
            }

            var isManualOrPaused = batch.JoinPolicy == CollabBatchJoinPolicy.Manual
                || batch.Paused
                || batch.State == CollabBatchState.Paused;
            if (!isManualOrPaused)
            {
                return Error($"batch_resume is only valid for manual or paused batches (batch '{batchId}' is {batch.JoinPolicy.ToKey()}/{batch.State.ToKey()}).");
            }

            if (batch.Members.Count == 0)
            {
                return Error("Cannot resume an empty batch.");
            }

            batch.Paused = false;
            if (batch.State is CollabBatchState.Open or CollabBatchState.Paused)
            {
                if (batch.ExpectedMemberCount == 0)
                {
                    batch.ExpectedMemberCount = batch.Members.Count;
                }

                batch.SealedAt ??= _timeProvider.GetUtcNow();
                batch.State = CollabBatchState.Sealed;
            }

            batch.UpdatedSeq = ++_nextSeq;
            evaluation = EvaluateBatchLocked(batch);
            shouldSettleNow = batch.JoinPolicy == CollabBatchJoinPolicy.Manual || evaluation.ShouldTrigger;
        }

        if (!PersistLedger())
        {
            return Ok(BuildBatchSealPayload(
                batch!,
                evaluation,
                wakeDelivered: false,
                settlementSaved: false,
                deduplicated: false,
                note: "Failed to persist batch resume state."));
        }

        if (shouldSettleNow)
        {
            var settlement = await TrySettleBatchAsync(batch!.BatchId, "manual_resume", note, ct).ConfigureAwait(false);
            return Ok(BuildBatchSealPayload(
                batch,
                settlement.Evaluation,
                wakeDelivered: settlement.WakeDelivered,
                settlementSaved: settlement.SettlementSaved,
                deduplicated: false));
        }

        return Ok(BuildBatchSealPayload(
            batch!,
            evaluation,
            wakeDelivered: false,
            settlementSaved: true,
            deduplicated: false));
    }

    private async Task<BatchSettlementResult> TrySettleBatchAsync(
        string batchId,
        string reason,
        string? note,
        CancellationToken ct)
    {
        CollabBatchRecord? batch;
        BatchEvaluation evaluation;
        CollabBatchState previousState;
        string? wakeDeliveryId = null;
        string envelope;
        string callerItemId;
        CollabBatchWakePolicy wakePolicy;

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out batch))
            {
                return new BatchSettlementResult(
                    Triggered: false,
                    WakeDelivered: false,
                    Deferred: false,
                    SettlementSaved: true,
                    WakeDeliveryId: null,
                    WakeDeliveryState: null,
                    Evaluation: new BatchEvaluation(false, null, 0, 0, 0, 0, 0, 0, 0));
            }

            evaluation = EvaluateBatchLocked(batch);
            if (batch.Triggered)
            {
                return new BatchSettlementResult(
                    Triggered: true,
                    WakeDelivered: string.Equals(batch.WakeDeliveryState, "delivered", StringComparison.Ordinal),
                    Deferred: string.Equals(batch.WakeDeliveryState, "queued_for_idle", StringComparison.Ordinal),
                    SettlementSaved: true,
                    WakeDeliveryId: batch.WakeDeliveryId,
                    WakeDeliveryState: batch.WakeDeliveryState,
                    Evaluation: evaluation);
            }

            var manualOverride = string.Equals(reason, "manual_resume", StringComparison.Ordinal);
            if (!manualOverride && !evaluation.ShouldTrigger)
            {
                return new BatchSettlementResult(
                    Triggered: false,
                    WakeDelivered: false,
                    Deferred: false,
                    SettlementSaved: true,
                    WakeDeliveryId: null,
                    WakeDeliveryState: batch.WakeDeliveryState,
                    Evaluation: evaluation);
            }

            previousState = batch.State;
            wakeDeliveryId = NewId("bwake");
            batch.Triggered = true;
            batch.TriggeredReason = reason;
            batch.State = CollabBatchState.Settled;
            batch.SettledAt = _timeProvider.GetUtcNow();
            batch.WakeDeliveryId = wakeDeliveryId;
            batch.WakeDeliveryState = "pending";
            batch.UpdatedSeq = ++_nextSeq;
            callerItemId = batch.CallerItemId;
            wakePolicy = batch.WakePolicy;
            _batchWakeAttemptsInFlight.Add(batch.BatchId);
            envelope = BuildBatchWakeEnvelopeLocked(batch, evaluation, note);
        }

        if (!PersistLedger())
        {
            lock (_gate)
            {
                batch.Triggered = false;
                batch.TriggeredReason = null;
                batch.State = previousState;
                batch.SettledAt = null;
                batch.WakeDeliveryId = null;
                batch.WakeDeliveryState = "skipped";
                _batchWakeAttemptsInFlight.Remove(batch.BatchId);
            }

            return new BatchSettlementResult(
                Triggered: false,
                WakeDelivered: false,
                Deferred: false,
                SettlementSaved: false,
                WakeDeliveryId: null,
                WakeDeliveryState: "skipped",
                Evaluation: evaluation);
        }

        var delivered = false;
        var deferred = false;
        var wakeState = "failed";

        try
        {
            var bridge = _sessions()?.FindCollabBridge(callerItemId)
                ?? (_projects.FindProjectOf(callerItemId) is { } callerProject && _projects.FindItem(callerItemId) is { } callerItem
                    ? _sessions()?.GetOrCreateCollabBridge(callerProject, callerItem)
                    : null);
            if (bridge is null)
            {
                wakeState = "failed";
            }
            else if (wakePolicy == CollabBatchWakePolicy.IdleOnly && (bridge.IsBusy || bridge.IsAwaitingIdle))
            {
                deferred = true;
                wakeState = "queued_for_idle";
            }
            else
            {
                var request = new CollabDeliveryRequest(
                    PromptText: envelope,
                    ThreadId: null,
                    TaskId: batchId,
                    DeliveryId: wakeDeliveryId,
                    ExpectReply: false,
                    RequireIdle: wakePolicy == CollabBatchWakePolicy.IdleOnly,
                    IsInternalWakeup: true);
                var accepted = await bridge.DeliverCollabPromptAsync(request, ct).ConfigureAwait(false);
                if (accepted)
                {
                    delivered = true;
                    wakeState = "delivered";
                }
                else if (wakePolicy == CollabBatchWakePolicy.IdleOnly && (bridge.IsBusy || bridge.IsAwaitingIdle))
                {
                    deferred = true;
                    wakeState = "queued_for_idle";
                }
                else
                {
                    wakeState = "failed";
                }
            }
        }
        catch (Exception)
        {
            wakeState = "ambiguous";
        }
        finally
        {
            lock (_gate)
            {
                batch.WakeDeliveryState = wakeState;
                batch.WakeEnvelope = deferred ? envelope : null;
                if (deferred)
                {
                    // Expose the deferred wake atomically with queued_for_idle and WakeEnvelope so an idle
                    // flush cannot deliver and clear it before this finally block finishes writing state.
                    _deferredBatchWakes[batchId] = new DeferredBatchWake(batchId, callerItemId, envelope, wakeDeliveryId);
                }

                batch.UpdatedSeq = ++_nextSeq;
                _batchWakeAttemptsInFlight.Remove(batch.BatchId);
                RecordEventLocked(
                    kind: "batch_settled",
                    threadId: batch.BatchId,
                    taskId: batch.BatchId,
                    fromItemId: callerItemId,
                    targetItemId: callerItemId,
                    outcome: wakeState,
                    summary: $"{evaluation.Settled}/{evaluation.Expected} tasks settled ({wakeState})",
                    includeSenderAsRecipient: true,
                    deliveryId: wakeDeliveryId);
            }

            PersistLedger();
        }

        // Re-check for a concurrent idle transition that occurred between the busy check and queue insertion.
        if (deferred)
        {
            var bridgeAfterQueue = _sessions()?.FindCollabBridge(callerItemId);
            if (bridgeAfterQueue is { IsBusy: false, IsAwaitingIdle: false })
            {
                await NotifySessionIdleAsync(callerItemId, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    wakeState = batch.WakeDeliveryState ?? wakeState;
                    delivered = string.Equals(wakeState, "delivered", StringComparison.Ordinal);
                    deferred = string.Equals(wakeState, "queued_for_idle", StringComparison.Ordinal);
                }
            }
        }

        return new BatchSettlementResult(
            Triggered: true,
            WakeDelivered: delivered,
            Deferred: deferred,
            SettlementSaved: true,
            WakeDeliveryId: wakeDeliveryId,
            WakeDeliveryState: wakeState,
            Evaluation: evaluation);
    }

    /// <summary>
    /// Flushes any queued <c>idle_only</c> aggregate batch wakes waiting for <paramref name="itemId"/> to become idle.
    /// </summary>
    public async Task NotifySessionIdleAsync(string itemId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        var bridge = _sessions()?.FindCollabBridge(itemId);
        if (bridge is null || bridge.IsBusy || bridge.IsAwaitingIdle) return;

        List<DeferredBatchWake> pending = [];
        lock (_gate)
        {
            foreach (var wake in _deferredBatchWakes.Values)
            {
                if (string.Equals(wake.TargetItemId, itemId, StringComparison.Ordinal))
                {
                    pending.Add(wake);
                }
            }

            foreach (var wake in pending)
            {
                _deferredBatchWakes.Remove(wake.BatchId);
            }
        }

        foreach (var wake in pending)
        {
            var finalState = "failed";
            var requeue = false;
            try
            {
                var request = new CollabDeliveryRequest(
                    PromptText: wake.Envelope,
                    ThreadId: null,
                    TaskId: wake.BatchId,
                    DeliveryId: wake.WakeDeliveryId,
                    ExpectReply: false,
                    RequireIdle: true,
                    IsInternalWakeup: true);
                var accepted = await bridge.DeliverCollabPromptAsync(request, cancellationToken).ConfigureAwait(false);
                if (accepted)
                {
                    finalState = "delivered";
                }
                else if (bridge.IsBusy || bridge.IsAwaitingIdle)
                {
                    requeue = true;
                    finalState = "queued_for_idle";
                }
            }
            catch (Exception)
            {
                finalState = "ambiguous";
            }

            lock (_gate)
            {
                if (requeue)
                {
                    _deferredBatchWakes[wake.BatchId] = wake;
                }

                if (_batches.TryGetValue(wake.BatchId, out var batch))
                {
                    batch.WakeDeliveryState = finalState;
                    batch.WakeEnvelope = requeue ? wake.Envelope : null;
                    batch.UpdatedSeq = ++_nextSeq;
                }
            }

            PersistLedger();
        }
    }

    /// <summary>
    /// Records the end of a delegated member's turn. In an <c>all</c> batch, a plain end-of-turn summary without an
    /// explicit terminal <c>reply_thread</c> is marked tentative and does NOT settle the member; for a standalone local
    /// delegation (<c>batch is null</c>), concluding a turn with a final response automatically records a
    /// <c>reply_thread</c> event so <c>await_events</c> receives the full answer without requiring an explicit
    /// <c>reply_thread</c> call (#567). An error or failed turn marks the member terminal
    /// (<see cref="CollabTaskStatus.Failed"/>) and re-evaluates the owning batch.
    /// </summary>
    public async Task NotifyTurnEndedAsync(
        string itemId,
        string? threadId,
        string? taskId,
        string? finalText,
        bool succeeded,
        string? error = null,
        CancellationToken cancellationToken = default,
        string? deliveryId = null)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        string? batchToEvaluate = null;
        var changed = false;
        var notifyParticipants = false;

        lock (_gate)
        {
            var task = FindTaskForMemberLocked(itemId, taskId, threadId);
            if (task is null || task.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(deliveryId)
                && !string.IsNullOrWhiteSpace(task.ActiveDeliveryId)
                && !string.Equals(task.ActiveDeliveryId, deliveryId, StringComparison.Ordinal))
            {
                return;
            }

            var batch = FindBatchForTaskLocked(task.TaskId);
            var member = batch?.Members.FirstOrDefault(m => string.Equals(m.TaskId, task.TaskId, StringComparison.Ordinal));

            if (succeeded)
            {
                if (member is not null && !member.Reported)
                {
                    member.TentativeReported = true;
                    if (!string.IsNullOrWhiteSpace(finalText) && string.IsNullOrWhiteSpace(member.ReportText))
                    {
                        member.ReportText = finalText.Trim();
                    }

                    changed = true;
                }
                else if (batch is null
                    && task.Status == CollabTaskStatus.Running
                    && !string.IsNullOrWhiteSpace(task.ActiveDeliveryId)
                    && !string.Equals(task.ResultDeliveryId, task.ActiveDeliveryId, StringComparison.Ordinal))
                {
                    var trimmed = finalText?.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        var activeDeliveryId = task.ActiveDeliveryId;
                        task.Status = CollabTaskStatus.Completed;
                        task.Outcome = CollabResults.Agreed;
                        task.ReportedSummary = trimmed;
                        task.ResultDeliveryId = activeDeliveryId;
                        task.ActiveDeliveryId = null;

                        var seq = RecordEventLocked(
                            kind: "reply_thread",
                            threadId: task.ThreadId,
                            taskId: task.TaskId,
                            fromItemId: itemId,
                            targetItemId: task.CallerItemId,
                            outcome: CollabResults.Agreed,
                            summary: trimmed,
                            includeSenderAsRecipient: false,
                            additionalVisibleItemId: task.CallerItemId,
                            deliveryId: activeDeliveryId);
                        task.UpdatedSeq = seq;
                        notifyParticipants = true;
                        changed = true;
                    }
                }
            }
            else
            {
                task.Status = CollabTaskStatus.Failed;
                task.Outcome = CollabExitReasons.ProcessExited;
                task.ActiveDeliveryId = null;
                task.ReportedSummary = string.IsNullOrWhiteSpace(error) ? "Turn failed." : error.Trim();
                if (member is not null && !member.Reported)
                {
                    member.ReportStatus = "failed";
                    member.ReportText = task.ReportedSummary;
                }

                var seq = RecordEventLocked(
                    kind: "task_failed",
                    threadId: task.ThreadId,
                    taskId: task.TaskId,
                    fromItemId: itemId,
                    targetItemId: task.CallerItemId,
                    outcome: "failed",
                    summary: task.ReportedSummary,
                    includeSenderAsRecipient: false,
                    additionalVisibleItemId: task.CallerItemId);
                task.UpdatedSeq = seq;
                batchToEvaluate = batch?.BatchId;
                notifyParticipants = true;
                changed = true;
            }
        }

        if (notifyParticipants)
        {
            NotifyThreadParticipants();
        }

        if (changed)
        {
            PersistLedger();
        }

        if (batchToEvaluate is not null)
        {
            await TrySettleBatchAsync(batchToEvaluate, "member_failed", note: null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Marks unfinished tasks hosted by an exited session as failed, retires owned snapshots, and re-evaluates owning batches.</summary>
    public async Task NotifySessionExitedAsync(string itemId, string? reason = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        _snapshots?.RetireOwner(itemId);

        List<string> batchesToEvaluate = [];
        var changed = false;
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (!string.Equals(task.TargetItemId, itemId, StringComparison.Ordinal)) continue;
                if (task.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled) continue;

                task.Status = CollabTaskStatus.Failed;
                task.Outcome = CollabExitReasons.ProcessExited;
                task.ActiveDeliveryId = null;
                task.UpdatedSeq = ++_nextSeq;
                task.ReportedSummary = string.IsNullOrWhiteSpace(reason) ? "Session exited before reporting." : reason.Trim();
                changed = true;

                if (_batchByTask.TryGetValue(task.TaskId, out var batchId) && _batches.TryGetValue(batchId, out var batch))
                {
                    var member = batch.Members.FirstOrDefault(m => string.Equals(m.TaskId, task.TaskId, StringComparison.Ordinal));
                    if (member is not null && !member.Reported)
                    {
                        member.ReportStatus = "failed";
                        member.ReportText = task.ReportedSummary;
                    }

                    if (!batchesToEvaluate.Contains(batchId, StringComparer.Ordinal))
                    {
                        batchesToEvaluate.Add(batchId);
                    }
                }

                RecordEventLocked(
                    kind: "task_failed",
                    threadId: task.ThreadId,
                    taskId: task.TaskId,
                    fromItemId: itemId,
                    targetItemId: task.CallerItemId,
                    outcome: CollabExitReasons.ProcessExited,
                    summary: task.ReportedSummary,
                    includeSenderAsRecipient: false,
                    additionalVisibleItemId: task.CallerItemId);
            }
        }

        if (changed)
        {
            PersistLedger();
        }

        if (batchesToEvaluate.Count > 0)
        {
            foreach (var batchId in batchesToEvaluate)
            {
                await TrySettleBatchAsync(batchId, "member_exited", note: null, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private BatchEvaluation EvaluateBatchLocked(CollabBatchRecord batch)
    {
        var expected = batch.ExpectedMemberCount > 0 ? batch.ExpectedMemberCount : batch.Members.Count;
        var settled = 0;
        var failed = 0;
        var running = 0;
        var queued = 0;
        var reported = 0;
        var tentative = 0;

        foreach (var member in batch.Members)
        {
            if (member.Reported) reported++;
            if (member.TentativeReported && !member.Reported) tentative++;

            if (!_tasks.TryGetValue(member.TaskId, out var task))
            {
                if (member.Reported) settled++;
                else failed++;
                continue;
            }

            switch (task.Status)
            {
                case CollabTaskStatus.Completed:
                    settled++;
                    break;
                case CollabTaskStatus.Failed:
                case CollabTaskStatus.Cancelled:
                    failed++;
                    break;
                case CollabTaskStatus.Queued:
                    queued++;
                    break;
                default:
                    running++;
                    break;
            }
        }

        var shouldTrigger = false;
        string? reason = null;
        if (batch.State == CollabBatchState.Sealed && !batch.Paused && !batch.Triggered && expected > 0)
        {
            switch (batch.JoinPolicy)
            {
                case CollabBatchJoinPolicy.All:
                    if (settled + failed >= expected)
                    {
                        shouldTrigger = true;
                        reason = "all_terminal";
                    }

                    break;
                case CollabBatchJoinPolicy.Any:
                    if (reported >= 1)
                    {
                        shouldTrigger = true;
                        reason = "first_report";
                    }
                    else if (settled + failed >= expected)
                    {
                        shouldTrigger = true;
                        reason = "all_terminal";
                    }

                    break;
                case CollabBatchJoinPolicy.Manual:
                    break;
            }
        }

        return new BatchEvaluation(shouldTrigger, reason, expected, settled, failed, running, queued, reported, tentative);
    }

    private string BuildBatchWakeEnvelopeLocked(CollabBatchRecord batch, BatchEvaluation evaluation, string? note)
    {
        var memberLines = new List<CollabEnvelope.BatchSettlementMember>(batch.Members.Count);
        foreach (var member in batch.Members)
        {
            _tasks.TryGetValue(member.TaskId, out var task);
            var label = _projects.FindItem(member.SessionId)?.DisplayTitle ?? task?.Title ?? member.SessionId;
            var status = member.Reported
                ? (member.ReportStatus ?? task?.Outcome ?? "agreed")
                : task?.Status switch
                {
                    CollabTaskStatus.Cancelled => "cancelled",
                    CollabTaskStatus.Failed => "failed",
                    CollabTaskStatus.Completed => task.Outcome ?? "agreed",
                    _ => "running",
                };
            var resultText = task?.ReportedSummary ?? member.ReportText;
            memberLines.Add(new CollabEnvelope.BatchSettlementMember(
                Label: label,
                SessionId: member.SessionId,
                Status: status,
                Tentative: member.TentativeReported && !member.Reported,
                Result: resultText));
        }

        return CollabEnvelope.BatchSettlement(
            batchId: batch.BatchId,
            title: batch.Title,
            joinPolicy: batch.JoinPolicy.ToKey(),
            expected: evaluation.Expected,
            settled: evaluation.Settled,
            failed: evaluation.Failed,
            members: memberLines,
            note: note);
    }

    private static JsonObject BuildBatchSealPayload(
        CollabBatchRecord batch,
        BatchEvaluation evaluation,
        bool wakeDelivered,
        bool settlementSaved,
        bool deduplicated,
        string? note = null)
    {
        var wakeState = batch.WakeDeliveryState;
        var payload = new JsonObject
        {
            ["batch_id"] = batch.BatchId,
            ["state"] = batch.Triggered ? "settled" : batch.State.ToKey(),
            ["expected_count"] = evaluation.Expected,
            ["settled_count"] = evaluation.Settled,
            ["failed_count"] = evaluation.Failed,
            ["running_count"] = evaluation.Running,
            ["queued_count"] = evaluation.Queued,
            ["triggered"] = batch.Triggered,
            ["wake_delivered"] = wakeDelivered,
            ["delivery"] = wakeState ?? (batch.Triggered ? "failed" : "pending"),
            ["wake_delivery"] = batch.WakeDeliveryId,
            ["wake_delivery_state"] = wakeState,
            ["settlement_saved"] = settlementSaved,
            ["deduplicated"] = deduplicated,
        };
        if (!string.IsNullOrWhiteSpace(note))
        {
            payload["note"] = note;
        }
        else if (deduplicated)
        {
            payload["note"] = "This idempotency_key already sealed the batch; counts reflect current state and no second wake was sent.";
        }

        return payload;
    }

    private CollabBatchRecord? FindBatchByOpenKeyLocked(string callerItemId, string key) =>
        _batches.Values.FirstOrDefault(b =>
            string.Equals(b.CallerItemId, callerItemId, StringComparison.Ordinal)
            && string.Equals(b.OpenKey, key, StringComparison.Ordinal));

    private CollabBatchRecord? FindBatchBySealKeyLocked(string callerItemId, string key) =>
        _batches.Values.FirstOrDefault(b =>
            string.Equals(b.CallerItemId, callerItemId, StringComparison.Ordinal)
            && string.Equals(b.SealKey, key, StringComparison.Ordinal));

    private CollabBatchRecord? FindBatchForTaskLocked(string? taskId) =>
        !string.IsNullOrWhiteSpace(taskId) && _batchByTask.TryGetValue(taskId, out var batchId)
            ? _batches.GetValueOrDefault(batchId)
            : null;

    private TrackedTask? FindTaskForMemberLocked(string itemId, string? taskId, string? threadId)
    {
        if (!string.IsNullOrWhiteSpace(taskId) && _tasks.TryGetValue(taskId, out var byId))
        {
            return byId;
        }

        foreach (var task in _tasks.Values)
        {
            if (!string.Equals(task.TargetItemId, itemId, StringComparison.Ordinal)) continue;
            if (!string.IsNullOrWhiteSpace(threadId) && string.Equals(task.ThreadId, threadId, StringComparison.Ordinal))
            {
                return task;
            }
        }

        return _tasks.Values.LastOrDefault(t =>
            string.Equals(t.TargetItemId, itemId, StringComparison.Ordinal)
            && t.Status is CollabTaskStatus.Running or CollabTaskStatus.Queued or CollabTaskStatus.WaitingApproval);
    }

    private static string? ValidateOptionalPermission(string? raw, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var matched = PermissionModes.All.FirstOrDefault(m => string.Equals(m, raw.Trim(), StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            error = $"Unknown permission '{raw}'. Use one of: {string.Join(", ", PermissionModes.All)}.";
            return null;
        }

        return matched;
    }

    private static string TaskStatusKey(CollabTaskStatus status) => status switch
    {
        CollabTaskStatus.Queued => "queued",
        CollabTaskStatus.WaitingApproval => "waiting_approval",
        CollabTaskStatus.Completed => "completed",
        CollabTaskStatus.Failed => "failed",
        CollabTaskStatus.Cancelled => "cancelled",
        _ => "running",
    };

    private static CollabTaskStatus ParseTaskStatus(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "queued" => CollabTaskStatus.Queued,
        "waiting_approval" => CollabTaskStatus.WaitingApproval,
        "completed" => CollabTaskStatus.Completed,
        "failed" => CollabTaskStatus.Failed,
        "cancelled" => CollabTaskStatus.Cancelled,
        _ => CollabTaskStatus.Running,
    };

    private JsonObject BuildCapabilitiesPayload()
    {
        var isolations = new JsonArray();
        isolations.Add((JsonNode)"shared");
        isolations.Add((JsonNode)"worktree");
        isolations.Add((JsonNode)"read_only");

        var joinPolicies = new JsonArray();
        joinPolicies.Add((JsonNode)"all");
        joinPolicies.Add((JsonNode)"any");
        joinPolicies.Add((JsonNode)"manual");

        var wakePolicies = new JsonArray();
        wakePolicies.Add((JsonNode)"idle_only");
        wakePolicies.Add((JsonNode)"immediate");

        return new JsonObject
        {
            ["mode"] = _hostMode,
            ["supports_delegation"] = true,
            ["supports_cancel"] = true,
            ["supports_await_events"] = true,
            ["supports_remote_hosts"] = _devices is not null,
            ["supports_batches"] = true,
            ["batch_join_policies"] = joinPolicies,
            ["batch_wake_policies"] = wakePolicies,
            ["supports_source_snapshots"] = _git is not null,
            ["supports_delegated_artifacts"] = OwnedDirectoryReader.IsSupported,
            ["supports_independent_judge"] = true,
            ["isolation_modes"] = isolations,
            ["strict_isolation"] = _hostCanSubstantiateStrictIsolation,
        };
    }

    private static JsonObject BuildBatchOpenSchema()
    {
        var joinEnum = new JsonArray();
        joinEnum.Add((JsonNode)"all");
        joinEnum.Add((JsonNode)"any");
        joinEnum.Add((JsonNode)"manual");

        var wakeEnum = new JsonArray();
        wakeEnum.Add((JsonNode)"idle_only");
        wakeEnum.Add((JsonNode)"immediate");

        return new JsonObject
        {
            ["name"] = "batch_open",
            ["description"] = "Open an opt-in collaboration batch owned by the calling session. Delegated tasks join via delegate_task(batch_id=...) and batch_seal freezes membership.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Human-readable batch title shown in the settlement wake." },
                    ["join_policy"] = new JsonObject { ["type"] = "string", ["enum"] = joinEnum, ["description"] = "all | any | manual (default: all)." },
                    ["wake_policy"] = new JsonObject { ["type"] = "string", ["enum"] = wakeEnum, ["description"] = "idle_only | immediate (default: idle_only)." },
                    ["idempotency_key"] = new JsonObject { ["type"] = "string", ["description"] = "Optional stable idempotency key scoped to the caller." },
                },
                ["required"] = new JsonArray(),
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = false,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false,
            },
        };
    }

    private static JsonObject BuildBatchSealSchema()
    {
        var req = new JsonArray();
        req.Add((JsonNode)"batch_id");

        return new JsonObject
        {
            ["name"] = "batch_seal",
            ["description"] = "Freeze an open batch owned by this session and settle it when its join policy is satisfied. Rejects empty batches; same idempotency_key returns latest counts without sending a second wake.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["batch_id"] = new JsonObject { ["type"] = "string", ["description"] = "Batch id returned by batch_open." },
                    ["expected_count"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional guard: seal only when member count equals expected_count." },
                    ["idempotency_key"] = new JsonObject { ["type"] = "string", ["description"] = "Optional stable idempotency key for deduplicated retries." },
                },
                ["required"] = req,
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = false,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false,
            },
        };
    }

    private static JsonObject BuildBatchResumeSchema()
    {
        var req = new JsonArray();
        req.Add((JsonNode)"batch_id");

        return new JsonObject
        {
            ["name"] = "batch_resume",
            ["description"] = "Resume and settle a manual or paused batch owned by this session.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["batch_id"] = new JsonObject { ["type"] = "string", ["description"] = "Batch id returned by batch_open." },
                    ["note"] = new JsonObject { ["type"] = "string", ["description"] = "Optional operator note included in the settlement wake." },
                },
                ["required"] = req,
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = false,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false,
            },
        };
    }
}
