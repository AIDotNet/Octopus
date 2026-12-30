using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.App.Collab.Snapshots;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure-.NET, zero-UI <see cref="ICollabToolHandler"/> backing <see cref="CollabMcpServer"/> on headless hosts
/// (<c>Octopus.Host</c> and CLI daemon) as well as desktop runtime collaboration. Supports multi-agent peer discovery,
/// session inspection, messaging, task delegation, cancellation, thread replies, and event polling/waiting.
/// </summary>
public sealed partial class HeadlessCollabHandler : ICollabToolHandler, IDisposable
{
    private const double MaxAwaitTimeoutSeconds = 300d;
    private const int MaxRetainedEvents = 1000;

    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly Func<IRuntimeSessionHost?> _sessions;
    private readonly TimeProvider _timeProvider;
    private readonly IUsageBudgetGuard? _budgetGuard;
    private readonly IAgentBackendResolver? _backendResolver;
    private readonly string _hostMode;
    private readonly object _gate = new();
    private readonly Dictionary<string, TrackedTask> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackedThread> _threads = new(StringComparer.Ordinal);
    private readonly List<CollabEvent> _events = [];
    private readonly List<EventWaiter> _waiters = [];
    private readonly HashSet<string> _changedParticipants = new(StringComparer.Ordinal);
    private long _nextSeq;

    private sealed record TrackedTask(
        string TaskId, string ThreadId, string TargetItemId, string CallerItemId, string? WorkspaceId = null, string? DeviceId = null)
    {
        public string TargetAgentId { get; set; } = "";
        public string Title { get; set; } = "";
        public CollabTaskStatus Status { get; set; } = CollabTaskStatus.Running;
        public string? Outcome { get; set; }
        public string? ReportedSummary { get; set; }
        public string? BatchId { get; set; }
        public string? Stage { get; set; }
        public string? DeliveryId { get; set; }
        public string? ActiveDeliveryId { get; set; }
        public string? ResultDeliveryId { get; set; }
        public string? WorktreeBranch { get; set; }
        public string? WorkingDirectory { get; set; }
        public string Isolation { get; set; } = "shared";
        public string Permission { get; set; } = PermissionModes.Default;
        public string Surface { get; set; } = "gui";
        public string? Model { get; set; }
        public string? Effort { get; set; }
        public string? SourceSnapshotId { get; set; }
        public string? SourceSnapshotFingerprint { get; set; }
        public string? SourceSnapshotHead { get; set; }
        public string? DedupKey { get; set; }
        public bool IndependentJudgeRequested { get; set; }
        public bool IndependentJudgeConfirmed { get; set; }
        public string? IndependentJudgeConfirmationEventId { get; set; }
        public string? ReceiptJson { get; set; }
        public string? ArtifactWorkspacePath { get; set; }
        public ProjectWorkspace? ArtifactWorkspace { get; set; }
        public string? ArtifactWorkspaceId { get; set; }
        public string? ArtifactWorkspaceBranch { get; set; }
        public Octopus.FileSystem.FileSystemObjectIdentity? ArtifactWorkspaceIdentity { get; set; }
        public long UpdatedSeq { get; set; }
    }

    private sealed class TrackedThread
    {
        public required string InitiatorItemId { get; init; }
        public string? TaskId { get; set; }
        public HashSet<string> Participants { get; } = new(StringComparer.Ordinal);
        public HashSet<string> EventParticipants { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> ReservedParticipantCounts { get; } = new(StringComparer.Ordinal);
        public string Status { get; set; } = CollabResults.Continue;
        public bool HasEvents { get; set; }
        public int ActiveReservations { get; set; }
        public bool ParticipantsDirty { get; set; }
    }

    private sealed record ThreadReservation(
        string ThreadId,
        string? TaskId,
        bool CreatedTask,
        bool SetTaskId,
        List<string> ReservedParticipants);

    private sealed record CollabEvent(
        long Seq,
        string Kind,
        string ThreadId,
        string? TaskId,
        string FromItemId,
        string? TargetItemId,
        string? Outcome,
        string? Summary,
        DateTimeOffset Timestamp,
        HashSet<string> VisibleToItemIds,
        string? EventId = null,
        string? DeliveryId = null,
        string? PayloadJson = null);

    private sealed class EventWaiter
    {
        public required string CallerItemId { get; init; }
        public required long AfterSeq { get; init; }
        public string? ThreadId { get; init; }
        public string? TaskId { get; init; }
        public HashSet<string>? FilterIds { get; init; }
        public TaskCompletionSource<bool> Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public HeadlessCollabHandler(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        Func<IRuntimeSessionHost?> sessions,
        TimeProvider? timeProvider = null,
        IUsageBudgetGuard? budgetGuard = null,
        IGitService? git = null,
        IAppPaths? paths = null,
        ICollabDevices? devices = null,
        IDeviceWorkspaces? deviceWorkspaces = null,
        IDeviceDispatchGate? dispatchGate = null,
        string hostMode = "headless",
        IModelProviderService? modelProviders = null,
        IAgentBackendResolver? backendResolver = null)
    {
        _dispatchGate = dispatchGate;
        _git = git;
        _paths = paths;
        _devices = devices;
        _deviceWorkspaces = deviceWorkspaces;
        _projects = projects;
        _budgetGuard = budgetGuard;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _sessions = sessions;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hostMode = string.IsNullOrWhiteSpace(hostMode) ? "headless" : hostMode.Trim();
        _modelProviders = modelProviders;
        _backendResolver = backendResolver;
        _snapshots = git is not null ? new CollabSourceSnapshotService(git) : null;
        _ledgerStore = new CollabLedgerStore(paths);
        LoadPersistedLedger();
    }

    /// <summary>Number of <c>await_events</c> calls currently blocked waiting for an update.</summary>
    internal int PendingAwaitCount
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    public JsonArray? ListTools() => BuildToolSchemas();

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return Error("Multi-agent collaboration is disabled in settings.");
        }

        var result = toolName switch
        {
            "list_peers" => HandleListPeers(callerItemId),
            "read_session" => await HandleReadSessionAsync(arguments, cancellationToken).ConfigureAwait(false),
            "read_delegated_artifact" => HandleReadDelegatedArtifact(callerItemId, arguments, cancellationToken),
            "send_message" => await HandleSendMessageAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "delegate_task" => await HandleDelegateTaskAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "prepare_source_snapshot" => await HandlePrepareSourceSnapshotAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "release_source_snapshot" => HandleReleaseSourceSnapshot(callerItemId, arguments),
            "cancel_task" => await HandleCancelTaskAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "reply_thread" => await HandleReplyThreadAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "await_events" => await HandleAwaitEventsAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "batch_open" => await HandleBatchOpenAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "batch_seal" => await HandleBatchSealAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "batch_resume" => await HandleBatchResumeAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "workspace_status" => await HandleWorkspaceStatusAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "fetch_workspace" => await HandleFetchWorkspaceAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "remove_workspace" => await HandleRemoveWorkspaceAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "orchestrator_capabilities" => HandleCapabilities(),
            "check_fleet_asset" => await HandleCheckFleetAssetAsync(arguments, cancellationToken).ConfigureAwait(false),
            _ => Error($"Unknown collaboration tool '{toolName}'."),
        };
        NotifyThreadParticipants();
        return result;
    }

    /// <summary>
    /// Sessions that joined a conversation, once per tool call and outside the lock. Raised on the calling thread.
    /// </summary>
    internal event Action<IReadOnlyCollection<string>>? ThreadParticipantsChanged;

    /// <summary>The participants of each conversation the session is in, leaving out those that carry a delegated task.</summary>
    internal IReadOnlyList<IReadOnlyCollection<string>> GetPeerThreads(string itemId)
    {
        lock (_gate)
        {
            return [.. _threads.Values
                .Where(t => string.IsNullOrWhiteSpace(t.TaskId) && t.Participants.Contains(itemId))
                .Select(static t => (IReadOnlyCollection<string>)[.. t.Participants])];
        }
    }

    private void NotifyThreadParticipants()
    {
        string[] changed;
        lock (_gate)
        {
            if (_changedParticipants.Count == 0)
            {
                return;
            }

            changed = [.. _changedParticipants];
            _changedParticipants.Clear();
        }

        ThreadParticipantsChanged?.Invoke(changed);
    }

    private JsonObject HandleListPeers(string callerItemId)
    {
        var project = _projects.FindProjectOf(callerItemId);
        var sessions = new JsonArray();
        if (project is not null)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || item.Id == callerItemId || item.TabClosed) continue;
                var target = _sessions()?.FindCollabBridge(item.Id);
                var itemDef = item.AgentId is not null ? _catalog.Find(item.AgentId) : null;
                var vendor = ResolveVendorEvidence(itemDef, item.Launch?.BackendRef, target?.LaunchedEvidence);
                var session = new JsonObject
                {
                    ["item_id"] = item.Id,
                    ["session_id"] = item.Id,
                    ["agent_id"] = item.AgentId,
                    ["title"] = item.DisplayTitle,
                    ["surface"] = item.Surface == AgentSurface.Gui ? "gui" : "terminal",
                    ["working_directory"] = target?.WorkingDirectory ?? item.WorkingDirectory ?? project.Path,
                    ["busy"] = target?.IsBusy ?? IsFollowed(item.Id),
                    ["connected"] = target?.IsConnected ?? false,
                    ["model_vendor"] = vendor.Vendor,
                    ["model_vendor_source"] = vendor.Source,
                    ["backend_ref_kind"] = vendor.BackendKind,
                };
                DescribePlace(session, project, item);
                sessions.Add((JsonNode)session);
            }
        }

        var agents = new JsonArray();
        var effectiveProject = project ?? _projects.Current;
        foreach (var def in _catalog.Definitions)
        {
            var profile = _settings.Current.Agents.ProfileOf(def.Id);
            if (!profile.Enabled) continue;
            if (_scanner.Find(def.Id) is null) continue;
            var preferredBackend = ResolvePreferredBackendRef(def, profile, effectiveProject);
            var vendor = ResolveVendorEvidence(def, preferredBackend);
            agents.Add((JsonNode)new JsonObject
            {
                ["id"] = def.Id,
                ["name"] = def.Name,
                ["supports_acp"] = def.SupportsAcp,
                ["default_surface"] = def.SupportsAcp ? "gui" : "terminal",
                ["model_vendor"] = vendor.Vendor,
                ["model_vendor_source"] = vendor.Source,
                ["backend_ref_kind"] = vendor.BackendKind,
            });
        }

        return Ok(new JsonObject
        {
            ["sessions"] = sessions,
            ["available_agents"] = agents,
            ["devices"] = DescribeDevices(),
        });
    }

    private async Task<JsonObject> HandleReadSessionAsync(JsonObject? args, CancellationToken ct)
    {
        var itemId = Str(args, "item_id") ?? Str(args, "target_item_id");
        if (string.IsNullOrWhiteSpace(itemId)) return Error("item_id is required.");
        var maxTurns = 5;
        var maxChars = 1200;
        if (args?["max_turns"] is { } turns && (turns is not JsonValue t || !t.TryGetValue(out maxTurns) || maxTurns is < 1 or > 20))
        {
            return Error("max_turns must be an integer from 1 to 20.");
        }
        if (args?["max_chars"] is { } chars && (chars is not JsonValue c || !c.TryGetValue(out maxChars) || maxChars is < 32 or > 16384))
        {
            return Error("max_chars must be an integer from 32 to 16384.");
        }
        if (DeviceOf(itemId) is { } deviceId)
        {
            // Device snapshots already return the full text unless a limit was requested.
            return await ReadDeviceSessionAsync(deviceId, itemId, maxTurns, args?["max_chars"] is null ? null : maxChars, ct).ConfigureAwait(false);
        }
        var target = _sessions()?.FindCollabBridge(itemId);
        if (target is null) return Error($"No live session found for '{itemId}'.");
        return Ok(new JsonObject
        {
            ["item_id"] = itemId,
            ["busy"] = target.IsBusy,
            ["connected"] = target.IsConnected,
            ["summary"] = target.ReadSession(maxTurns, maxChars),
        });
    }

    private async Task<JsonObject> HandleSendMessageAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var targetId = Str(args, "item_id") ?? Str(args, "target_item_id") ?? Str(args, "target_session_id");
        var message = Str(args, "message") ?? Str(args, "prompt");
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return Error("item_id and message are required.");
        }

        var project = _projects.FindProjectOf(targetId);
        var item = _projects.FindItem(targetId);
        if (project is null || item is null) return Error($"Target session '{targetId}' was not found.");

        var threadId = Str(args, "thread_id") ?? NewId("thr");
        var expectReply = Flag(args, "expect_reply") ?? true;
        if (DeviceOf(targetId) is { } deviceId)
        {
            return await SendDeviceMessageAsync(callerItemId, deviceId, targetId, threadId, message, ct).ConfigureAwait(false);
        }

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        if (bridge is null) return Error($"Target session '{targetId}' cannot receive collaboration messages.");

        string? followUpDeliveryId = null;
        TrackedTask? followUpTask = null;
        string? followUpTaskId = null;
        var priorTaskStatus = CollabTaskStatus.Running;
        lock (_gate)
        {
            if (_threads.TryGetValue(threadId, out var existingThread)
                && !string.IsNullOrWhiteSpace(existingThread.TaskId)
                && _tasks.TryGetValue(existingThread.TaskId, out var task)
                && string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal)
                && string.Equals(task.TargetItemId, targetId, StringComparison.Ordinal)
                && task.Status is not (CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled))
            {
                followUpTaskId = task.TaskId;
            }
        }

        using var taskFollowUpGate = followUpTaskId is null
            ? null
            : await _operationGates.AcquireAsync($"task:{followUpTaskId}", ct).ConfigureAwait(false);

        string? priorActiveDeliveryId = null;
        if (followUpTaskId is not null)
        {
            lock (_gate)
            {
                if (_tasks.TryGetValue(followUpTaskId, out var task)
                    && task.Status is not (CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled))
                {
                    followUpTask = task;
                    priorActiveDeliveryId = task.ActiveDeliveryId;
                    priorTaskStatus = task.Status;
                    // Only rotate/open a delivery when the message expects a reply or no delivery is currently open;
                    // fire-and-forget notices must not invalidate an already active follow-up delivery.
                    if (expectReply || string.IsNullOrWhiteSpace(task.ActiveDeliveryId))
                    {
                        followUpDeliveryId = NewId("dlv");
                        task.ActiveDeliveryId = followUpDeliveryId;
                    }

                    if (task.Status == CollabTaskStatus.WaitingApproval)
                    {
                        task.Status = CollabTaskStatus.Running;
                    }
                }
            }
        }

        var promptBody = followUpDeliveryId is not null
            ? $"{message}\n\n[Delivery #{followUpDeliveryId}]"
            : message;
        var envelope = CollabEnvelope.PeerMessage(callerItemId, _projects.FindItem(callerItemId)?.DisplayTitle, threadId, promptBody);
        // Reserve the thread before delivering so a reply_thread called during the peer's turn
        // knows both participants and marks the initiator as a recipient.
        var reservation = ReserveThread(threadId, taskId: followUpTask?.TaskId, callerItemId, targetId);
        var queued = bridge.IsBusy || bridge.IsAwaitingIdle;
        var delivered = false;
        try
        {
            var deliveryRequest = new CollabDeliveryRequest(
                PromptText: envelope,
                ThreadId: threadId,
                TaskId: followUpTask?.TaskId,
                DeliveryId: followUpDeliveryId,
                ExpectReply: expectReply);
            delivered = await bridge.DeliverCollabPromptAsync(deliveryRequest, cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            if (!delivered)
            {
                ReleaseReservation(reservation, rollback: true);
                if (followUpTask is not null)
                {
                    lock (_gate)
                    {
                        // Only roll back if this exact follow-up reservation is still current.
                        if (string.Equals(followUpTask.ActiveDeliveryId, followUpDeliveryId, StringComparison.Ordinal))
                        {
                            followUpTask.ActiveDeliveryId = priorActiveDeliveryId;
                            if (followUpTask.Status == CollabTaskStatus.Running)
                            {
                                followUpTask.Status = priorTaskStatus;
                            }
                        }
                    }
                }
            }
        }

        if (!delivered)
        {
            return Error("Target session rejected the message.");
        }

        long seq;
        lock (_gate)
        {
            ReleaseReservationLocked(reservation, rollback: false);
            seq = RecordEventLocked(
                kind: "send_message",
                threadId: threadId,
                taskId: followUpTask?.TaskId,
                fromItemId: callerItemId,
                targetItemId: targetId,
                outcome: null,
                summary: message,
                includeSenderAsRecipient: false,
                deliveryId: followUpDeliveryId);
        }

        var followUpPersisted = true;
        if (followUpTask is not null)
        {
            followUpPersisted = PersistLedger();
        }

        var response = new JsonObject
        {
            ["delivered"] = true,
            ["thread_id"] = threadId,
            ["item_id"] = targetId,
            ["expect_reply"] = expectReply,
            ["seq"] = seq,
        };
        if (!followUpPersisted)
        {
            response["persisted"] = false;
        }
        if (followUpDeliveryId is not null)
        {
            response["delivery_id"] = followUpDeliveryId;
        }
        if (queued)
        {
            response["queued"] = true;
            response["note"] = "The session was busy. The message runs once after its current turn; do not send it again.";
        }

        return Ok(response);
    }

    private async Task<JsonObject> HandleDelegateTaskAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var prompt = Str(args, "prompt") ?? Str(args, "task") ?? Str(args, "goal");
        if (string.IsNullOrWhiteSpace(prompt)) return Error("prompt is required.");

        var project = _projects.FindProjectOf(callerItemId) ?? _projects.Current;
        if (project is null) return Error("No active project for delegation.");
        if (!TryParseIsolation(Str(args, "isolation"), out var requestedIsolation))
        {
            return Error("Unknown isolation. Use shared, worktree or read_only.");
        }

        var strictIsolation = Flag(args, "strict_isolation") ?? false;
        if (args is not null && args.TryGetPropertyValue("strict_isolation", out var strictNode) && strictNode is not null
            && Flag(args, "strict_isolation") is null)
        {
            return Error("strict_isolation must be a boolean (true or false).");
        }

        var rawSurface = Str(args, "surface");
        if (rawSurface is not null && !string.Equals(rawSurface, "gui", StringComparison.OrdinalIgnoreCase))
        {
            return Error("Only 'gui' surface is supported for ACP delegation.");
        }

        var requestedPermission = ValidateOptionalPermission(Str(args, "permission") ?? Str(args, "permission_mode"), out var permissionError);
        if (permissionError is not null)
        {
            return Error(permissionError);
        }

        var batchId = Str(args, "batch_id");
        var stage = Str(args, "stage");
        var dedupKey = Str(args, "idempotency_key") ?? Str(args, "dedup_key");
        var requestedAgent = Str(args, "agent_id") ?? Str(args, "target");
        var sourceSnapshotId = Str(args, "source_snapshot_id");
        var expectIndependentJudge = Flag(args, "expect_independent_judge") ?? false;
        if (args is not null && args.TryGetPropertyValue("expect_independent_judge", out var judgeNode) && judgeNode is not null
            && Flag(args, "expect_independent_judge") is null)
        {
            return Error("expect_independent_judge must be a boolean (true or false).");
        }

        // Strict isolation guard runs before target resolution, worktree creation, or session creation and never degrades.
        if (strictIsolation && !_hostCanSubstantiateStrictIsolation)
        {
            return Error("""{"error":"isolation_unavailable","message":"Strict isolation was requested, but this host cannot guarantee that a delegate stays inside its workspace. Worktree, read_only and shared isolation are best-effort. Retry with strict_isolation omitted or false if best-effort isolation is acceptable."}""");
        }

        if ((Str(args, "device") ?? Str(args, "device_id")) is { } device)
        {
            if (batchId is not null)
            {
                return Error("batch_id is not supported for delegations to other computers; delegate locally within the batch.");
            }

            if (sourceSnapshotId is not null)
            {
                return Error(SnapshotError("source_snapshot_unavailable", "source_snapshot_id is local-only and cannot be used with device delegation."));
            }

            if (expectIndependentJudge)
            {
                return Error(IndependentJudgeError("expect_independent_judge is valid only for a newly spawned local GUI read_only delegate with source_snapshot_id."));
            }

            return await DelegateToDeviceAsync(callerItemId, project, device, requestedAgent, requestedIsolation, prompt, args, ct).ConfigureAwait(false);
        }

        if (requestedAgent is not null && _projects.FindItem(requestedAgent) is not null)
        {
            return Error($"'{requestedAgent}' is a session, not an agent. Use send_message to give it work.");
        }

        var agentId = requestedAgent ?? _settings.Current.Agents.DefaultAgentId ?? "claude";
        var requestedModel = Str(args, "model");
        var requestedEffort = Str(args, "effort");
        var requestedTitle = Str(args, "title");
        var requestedThreadId = Str(args, "thread_id");
        var delegateFingerprint = BuildRequestFingerprint(
            agentId,
            prompt,
            batchId,
            stage,
            requestedIsolation?.ToString(),
            requestedPermission,
            requestedModel,
            requestedEffort,
            requestedTitle,
            requestedThreadId,
            sourceSnapshotId,
            expectIndependentJudge ? "1" : "0",
            strictIsolation ? "1" : "0");

        using var dedupGate = dedupKey is null
            ? null
            : await _operationGates.AcquireAsync($"idem:{callerItemId}:delegate_task:{dedupKey}", ct).ConfigureAwait(false);

        if (dedupKey is not null)
        {
            JsonObject? replayReceipt = null;
            var needsRetryPersist = false;
            lock (_gate)
            {
                if (_idempotency.TryGetValue((callerItemId, "delegate_task", dedupKey), out var priorEntry))
                {
                    if (priorEntry.Fingerprint is not null
                        && !string.Equals(priorEntry.Fingerprint, delegateFingerprint, StringComparison.Ordinal))
                    {
                        return Error($"idempotency_key '{dedupKey}' was already used for a different delegate_task request.");
                    }

                    if (JsonNode.Parse(priorEntry.PayloadJson) is JsonObject priorReceipt)
                    {
                        replayReceipt = priorReceipt;
                        needsRetryPersist = priorReceipt["persisted"]?.GetValue<bool>() == false;
                    }
                }
            }

            if (replayReceipt is not null)
            {
                if (needsRetryPersist && PersistLedger())
                {
                    replayReceipt.Remove("persisted");
                    lock (_gate)
                    {
                        RecordIdempotencyLocked(callerItemId, "delegate_task", dedupKey, replayReceipt.ToJsonString(), delegateFingerprint);
                    }
                }

                replayReceipt["deduplicated"] = true;
                return Ok(replayReceipt);
            }
        }

        var batchGate = batchId is null
            ? null
            : await _operationGates.AcquireAsync($"batch:{callerItemId}:{batchId}", ct).ConfigureAwait(false);
        try
        {
            if (batchId is not null)
            {
                lock (_gate)
                {
                    if (!_batches.TryGetValue(batchId, out var batch)
                        || !string.Equals(batch.CallerItemId, callerItemId, StringComparison.Ordinal))
                    {
                        return Error($"Batch '{batchId}' was not found or is not owned by this session.");
                    }

                    if (!batch.AcceptsMembers)
                    {
                        return Error($"Batch '{batchId}' is {batch.State.ToKey()} and no longer accepts new members.");
                    }
                }
            }

            var def = _catalog.Find(agentId);
            if (def is null || !def.SupportsAcp) return Error($"Agent '{agentId}' is not available for ACP delegation.");

            // Checked before the session is added, so a blocked delegation leaves no empty session behind.
            if (_budgetGuard?.CheckLaunch(def.Id, project.Path, isBackground: true) is { Allowed: false } blocked)
            {
                return Error($"Usage budget limit reached: {blocked.BlockedReason}");
            }

            var caller = _projects.FindItem(callerItemId);
            var isolation = requestedIsolation ?? _settings.Current.Agents.Collab.DefaultIsolation;
            if (strictIsolation && isolation == CollabIsolationMode.Shared)
            {
                return Error("""{"error":"isolation_unavailable","message":"strict_isolation=true cannot be used with shared isolation."}""");
            }

            if (isolation == CollabIsolationMode.ReadOnly
                && requestedPermission is not null
                && !string.Equals(requestedPermission, PermissionModes.Plan, StringComparison.OrdinalIgnoreCase))
            {
                return Error("isolation=\"read_only\" requires permission=\"plan\" (or omitting permission).");
            }

            var effectivePermission = requestedPermission
                ?? (isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : PermissionModes.Default);
            var agentSupportsEnforcedPlan = def.Acp?.PermissionModes is { Count: > 0 } permModes
                && (permModes.ContainsKey(PermissionModes.Plan)
                    || (permModes.TryGetValue(PermissionModes.Default, out var defaultAcpMode)
                        && defaultAcpMode.Contains("read-only", StringComparison.OrdinalIgnoreCase)));

            CollabSourceSnapshotState? sourceSnapshot = null;
            if (sourceSnapshotId is not null)
            {
                if (isolation == CollabIsolationMode.Shared)
                {
                    return Error(SnapshotError("source_snapshot_unavailable", "source_snapshot_id requires worktree or read_only isolation; shared isolation is refused."));
                }

                if (_snapshots is null)
                {
                    return Error(SnapshotError("source_snapshot_unavailable", "Source snapshots are not available on this host."));
                }

                sourceSnapshot = _snapshots.Find(sourceSnapshotId);
                if (sourceSnapshot is null || !string.Equals(sourceSnapshot.OwnerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return Error(SnapshotError("source_snapshot_unavailable", "The source snapshot id is unknown, retired, released, or owned by another session."));
                }
            }

            var taskId = NewId("task");
            var threadId = Str(args, "thread_id") ?? NewId("thr");
            var deliveryId = NewId("dlv");

            JsonObject? independentJudgeReceipt = null;
            IndependentJudgePlan? judgePlan = null;
            string? pinnedJudgeBackendRef = null;
            if (expectIndependentJudge)
            {
                if (sourceSnapshot is null
                    || isolation != CollabIsolationMode.ReadOnly
                    || !string.Equals(effectivePermission, PermissionModes.Plan, StringComparison.OrdinalIgnoreCase)
                    || !agentSupportsEnforcedPlan)
                {
                    return Error(IndependentJudgeError("expect_independent_judge requires a newly spawned local GUI read_only delegate with source_snapshot_id, permission=\"plan\", and an agent that enforces ACP plan or read-only mode."));
                }

                var callerBridge = _sessions()?.FindCollabBridge(callerItemId);
                var callerDef = caller?.AgentId is not null ? _catalog.Find(caller.AgentId) : null;
                var callerFallbackBackend = callerDef is not null
                    ? ResolvePreferredBackendRef(callerDef, _settings.Current.Agents.ProfileOf(callerDef.Id), project)
                    : null;
                var parentEvidence = callerBridge?.LaunchedEvidence is { } liveEvidence
                    ? ResolveVendorEvidence(callerDef, liveEvidence.BackendRef, liveEvidence)
                    : ResolveVendorEvidence(callerDef, caller?.Launch?.BackendRef ?? callerFallbackBackend);
                var judgeProfile = _settings.Current.Agents.ProfileOf(def.Id);
                pinnedJudgeBackendRef = ResolvePreferredBackendRef(def, judgeProfile, project);
                var judgeEvidence = ResolveVendorEvidence(def, pinnedJudgeBackendRef);

                independentJudgeReceipt = new JsonObject
                {
                    ["requested"] = true,
                    ["parent_vendor"] = parentEvidence.Vendor,
                    ["parent_vendor_source"] = parentEvidence.Source,
                    ["parent_backend_ref_kind"] = parentEvidence.BackendKind,
                    ["judge_vendor"] = judgeEvidence.Vendor,
                    ["judge_vendor_source"] = judgeEvidence.Source,
                    ["judge_backend_ref_kind"] = judgeEvidence.BackendKind,
                };

                if (parentEvidence.Vendor is null)
                {
                    independentJudgeReceipt["status"] = "refused";
                    independentJudgeReceipt["reason"] = "parent_vendor_unknown";
                    return Error(IndependentJudgeError("The caller has no verified model vendor. Start the caller with a backend whose vendor is known before requesting an independent judge.", independentJudgeReceipt));
                }

                if (judgeEvidence.Vendor is null)
                {
                    independentJudgeReceipt["status"] = "refused";
                    independentJudgeReceipt["reason"] = "judge_vendor_unknown";
                    return Error(IndependentJudgeError("The selected judge backend has no explicit verified vendor metadata, so it cannot be proven independent of this known-vendor parent.", independentJudgeReceipt));
                }

                if (string.Equals(parentEvidence.Vendor, judgeEvidence.Vendor, StringComparison.Ordinal))
                {
                    independentJudgeReceipt["status"] = "refused";
                    independentJudgeReceipt["reason"] = "same_vendor";
                    return Error(IndependentJudgeError($"The selected judge resolves to vendor '{judgeEvidence.Vendor}', the same vendor as the parent. Choose a different-vendor judge.", independentJudgeReceipt));
                }

                independentJudgeReceipt["status"] = "planned";
                independentJudgeReceipt["confirmation"] = "pending_first_prompt";
                judgePlan = new IndependentJudgePlan(
                    TaskId: taskId,
                    ThreadId: threadId,
                    DeliveryId: deliveryId,
                    TargetItemId: "",
                    CallerItemId: callerItemId,
                    ParentEvidence: parentEvidence,
                    JudgeEvidence: judgeEvidence);
            }

            ProjectWorkspace? worktree = null;
            string? note = null;
            var needsWorktree = isolation == CollabIsolationMode.Worktree || sourceSnapshot is not null;
            if (needsWorktree)
            {
                var baseRef = sourceSnapshot?.Info.Head;
                (worktree, var worktreeError) = await CreateLocalWorktreeAsync(project, caller, BranchFor(def.Id), ct, baseRefOverride: baseRef).ConfigureAwait(false);
                if (worktree is null)
                {
                    if (strictIsolation)
                    {
                        return Error(new JsonObject
                        {
                            ["error"] = "isolation_unavailable",
                            ["message"] = $"Strict isolation could not create an isolated worktree: {worktreeError}",
                        }.ToJsonString(CollabMcpServer.WireJsonOptions));
                    }

                    if (sourceSnapshot is not null)
                    {
                        return Error(SnapshotError("source_snapshot_unavailable", $"Could not create isolated worktree for source snapshot: {worktreeError}"));
                    }

                    // Asked for by name, a worktree is a promise; as the user's default it only applies where git allows it.
                    if (requestedIsolation is not null) return Error($"Could not create a git worktree: {worktreeError}");
                    isolation = CollabIsolationMode.Shared;
                    note = $"No git worktree could be made ({worktreeError}); the delegate shares your working directory.";
                }
                else if (sourceSnapshot is not null)
                {
                    CollabSourceSnapshotMaterializeResult materialized;
                    try
                    {
                        materialized = await _snapshots!.MaterializeAsync(sourceSnapshot.Info.SnapshotId, worktree.Path, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        await DiscardUnusedWorktreeAsync(project, new ProjectItem { Id = "discard-" + taskId, Kind = ProjectItemKind.Agent }, worktree, force: true).ConfigureAwait(false);
                        throw;
                    }

                    if (!materialized.Succeeded)
                    {
                        var removed = await DiscardUnusedWorktreeAsync(project, new ProjectItem { Id = "discard-" + taskId, Kind = ProjectItemKind.Agent }, worktree, force: true).ConfigureAwait(false);
                        var retainedNote = removed ? "" : $" Retained workspace at '{worktree.Path}'.";
                        return Error(SnapshotError(
                            materialized.ErrorKind ?? "source_snapshot_mismatch",
                            (materialized.Error ?? "Could not materialize source snapshot into the delegate worktree.") + retainedNote));
                    }
                }
            }

            var effectiveWorkingDir = worktree?.Path ?? caller?.WorkingDirectory ?? project.Path;
            var title = Str(args, "title") ?? $"[Collab] {def.Name}";

            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = def.Id,
                Title = title,
                Surface = AgentSurface.Gui,
                ParentItemId = callerItemId,
                CollabIsolation = IsolationKey(isolation),
                WorkspaceId = worktree?.Id ?? caller?.WorkspaceId,
                WorkingDirectory = effectiveWorkingDir,
                Launch = new AgentLaunchOptions
                {
                    Model = requestedModel,
                    Effort = requestedEffort,
                    Permission = effectivePermission,
                    BackendRef = pinnedJudgeBackendRef,
                },
            };
            // The user stays in the session that delegated; the new one shows up nested under it.
            ICollabSessionBridge? bridge;
            try
            {
                await HostDispatcher.InvokeAsync(() => _projects.AddItem(project, item, activate: false), CancellationToken.None).ConfigureAwait(false);
                bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
            }
            catch
            {
                if (worktree is not null)
                {
                    await DiscardUnusedWorktreeAsync(project, item, worktree, force: sourceSnapshot is not null).ConfigureAwait(false);
                }
                else
                {
                    await HostDispatcher.InvokeAsync(() => _projects.RemoveItem(item.Id), CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }

            var accepted = false;
            ThreadReservation? reservation = null;
            var enrolledBatchMember = false;
            if (bridge is not null)
            {
                var envelope = CollabEnvelope.PeerTask(
                    taskId,
                    callerItemId,
                    caller?.DisplayTitle,
                    threadId,
                    $"{prompt}{DescribeIsolation(isolation, worktree)}\n\n[Delivery #{deliveryId}]");
                reservation = ReserveThread(threadId, taskId, callerItemId, item.Id, registerTask: true, workspaceId: worktree?.Id);
                lock (_gate)
                {
                    if (_tasks.TryGetValue(taskId, out var reservedTask))
                    {
                        reservedTask.TargetAgentId = def.Id;
                        reservedTask.Title = title;
                        reservedTask.Status = CollabTaskStatus.Running;
                        reservedTask.BatchId = batchId;
                        reservedTask.Stage = stage;
                        reservedTask.DeliveryId = deliveryId;
                        reservedTask.ActiveDeliveryId = deliveryId;
                        reservedTask.WorktreeBranch = worktree?.Branch;
                        reservedTask.WorkingDirectory = effectiveWorkingDir;
                        reservedTask.Isolation = IsolationKey(isolation);
                        reservedTask.Permission = effectivePermission;
                        reservedTask.Surface = "gui";
                        reservedTask.Model = requestedModel;
                        reservedTask.Effort = requestedEffort;
                        reservedTask.SourceSnapshotId = sourceSnapshot?.Info.SnapshotId;
                        reservedTask.SourceSnapshotFingerprint = sourceSnapshot?.Info.Fingerprint;
                        reservedTask.SourceSnapshotHead = sourceSnapshot?.Info.Head;
                        reservedTask.DedupKey = dedupKey;
                        reservedTask.IndependentJudgeRequested = expectIndependentJudge;
                        if (worktree is not null)
                        {
                            reservedTask.ArtifactWorkspace = worktree;
                            reservedTask.ArtifactWorkspaceId = worktree.Id;
                            reservedTask.ArtifactWorkspaceBranch = worktree.Branch;
                            if (TryCaptureWorkspaceIdentity(worktree.Path, out var canonicalPath, out var identity))
                            {
                                reservedTask.ArtifactWorkspacePath = canonicalPath;
                                reservedTask.ArtifactWorkspaceIdentity = identity;
                            }
                        }
                    }

                    if (judgePlan is not null)
                    {
                        _judgePlansByTask[taskId] = judgePlan with { TargetItemId = item.Id };
                    }

                    if (batchId is not null && _batches.TryGetValue(batchId, out var batch) && batch.AcceptsMembers)
                    {
                        batch.Members.Add(new CollabBatchMember
                        {
                            TaskId = taskId,
                            SessionId = item.Id,
                            ThreadId = threadId,
                            Stage = stage,
                        });
                        _batchByTask[taskId] = batchId;
                        batch.UpdatedSeq = ++_nextSeq;
                        enrolledBatchMember = true;
                    }
                }

                // Release the batch gate once membership is enrolled so cancel_task and batch_seal do not deadlock
                // waiting on a synchronous desktop turn in DeliverCollabPromptAsync.
                batchGate?.Dispose();
                batchGate = null;

                try
                {
                    var request = new CollabDeliveryRequest(
                        PromptText: envelope,
                        ThreadId: threadId,
                        TaskId: taskId,
                        DeliveryId: deliveryId,
                        ExpectReply: true);
                    accepted = await bridge.DeliverCollabPromptAsync(request, cancellationToken: ct).ConfigureAwait(false);
                }
                catch
                {
                    var workerAlreadyReported = await RollbackOrPreserveFailedDelegationAsync(
                        reservation, threadId, taskId, batchId, enrolledBatchMember).ConfigureAwait(false);
                    if (!workerAlreadyReported)
                    {
                        if (worktree is not null)
                        {
                            // Never force-delete after prompt dispatch so worker-written files are never discarded.
                            await DiscardUnusedWorktreeAsync(project, item, worktree, force: false).ConfigureAwait(false);
                        }
                        else
                        {
                            await HostDispatcher.InvokeAsync(() => _projects.RemoveItem(item.Id), CancellationToken.None).ConfigureAwait(false);
                        }
                    }

                    throw;
                }

                if (!accepted)
                {
                    var workerAlreadyReported = await RollbackOrPreserveFailedDelegationAsync(
                        reservation, threadId, taskId, batchId, enrolledBatchMember).ConfigureAwait(false);
                    if (workerAlreadyReported)
                    {
                        // Worker already submitted a structured report before the turn returned false/cancelled; preserve it.
                        accepted = true;
                    }
                }
            }

            if (!accepted)
            {
                var cleanupWarning = "";
                if (worktree is not null)
                {
                    // Pre-dispatch (bridge is null) may force-remove the host-materialized snapshot copy; post-dispatch
                    // uses force=false so worker output is never lost.
                    var removed = await DiscardUnusedWorktreeAsync(project, item, worktree, force: bridge is null && sourceSnapshot is not null).ConfigureAwait(false);
                    if (!removed)
                    {
                        cleanupWarning = $" Retained workspace at '{worktree.Path}'.";
                    }
                }
                else
                {
                    await HostDispatcher.InvokeAsync(() => _projects.RemoveItem(item.Id), CancellationToken.None).ConfigureAwait(false);
                }

                return Error((bridge is null ? $"Could not start agent session for '{def.Id}'." : "Delegated agent session did not accept the task.") + cleanupWarning);
            }

            var response = new JsonObject
            {
                ["task_id"] = taskId,
                ["thread_id"] = threadId,
                ["item_id"] = item.Id,
                ["session_id"] = item.Id,
                ["delivery_id"] = deliveryId,
                ["agent_id"] = def.Id,
                ["target"] = def.Id,
                ["title"] = title,
                ["surface"] = "gui",
                ["status"] = "queued",
                ["permission"] = effectivePermission,
                ["permission_mode"] = effectivePermission,
                ["isolation"] = IsolationKey(isolation),
                ["strict_isolation"] = strictIsolation,
                ["isolation_enforced"] = strictIsolation && _hostCanSubstantiateStrictIsolation,
                ["working_directory"] = effectiveWorkingDir,
                ["deduplicated"] = false,
            };
            if (requestedModel is not null) response["model"] = requestedModel;
            if (requestedEffort is not null) response["effort"] = requestedEffort;
            if (batchId is not null) response["batch_id"] = batchId;
            if (worktree is not null)
            {
                response["workspace_id"] = worktree.Id;
                response["worktree_branch"] = worktree.Branch;
                response["working_directory"] = worktree.Path;
                response["base_commit"] = worktree.InitialHead;
                if (sourceSnapshot is null)
                {
                    note = "The worktree starts from your last commit; uncommitted changes are not in it. Nothing is merged automatically.";
                }
            }

            if (sourceSnapshot is not null)
            {
                var snapObj = new JsonObject
                {
                    ["snapshot_id"] = sourceSnapshot.Info.SnapshotId,
                    ["fingerprint"] = sourceSnapshot.Info.Fingerprint,
                    ["head"] = sourceSnapshot.Info.Head,
                    ["staged_patch_sha256"] = sourceSnapshot.Info.StagedPatchSha256,
                    ["unstaged_patch_sha256"] = sourceSnapshot.Info.UnstagedPatchSha256,
                    ["untracked_file_count"] = sourceSnapshot.Info.UntrackedFileCount,
                    ["include_uncommitted"] = sourceSnapshot.Info.IncludeUncommitted,
                    ["materialized"] = true,
                };
                if (isolation == CollabIsolationMode.ReadOnly
                    && string.Equals(effectivePermission, PermissionModes.Plan, StringComparison.OrdinalIgnoreCase)
                    && agentSupportsEnforcedPlan)
                {
                    snapObj["read_only_enforcement"] = "worktree_copy_with_agent_plan_mode";
                }

                response["source_snapshot"] = snapObj;
                response["source_snapshot_id"] = sourceSnapshot.Info.SnapshotId;
                response["source_snapshot_fingerprint"] = sourceSnapshot.Info.Fingerprint;
                response["source_snapshot_head"] = sourceSnapshot.Info.Head;
            }

            if (independentJudgeReceipt is not null)
            {
                response["independent_judge"] = independentJudgeReceipt;
            }

            if (note is not null) response["note"] = note;

            long seq;
            lock (_gate)
            {
                if (reservation is not null)
                {
                    ReleaseReservationLocked(reservation, rollback: false);
                }

                seq = RecordEventLocked(
                    kind: "delegate_task",
                    threadId: threadId,
                    taskId: taskId,
                    fromItemId: callerItemId,
                    targetItemId: item.Id,
                    outcome: null,
                    summary: prompt,
                    includeSenderAsRecipient: false,
                    deliveryId: deliveryId);

                response["seq"] = seq;
                var receiptJson = response.ToJsonString();
                if (_tasks.TryGetValue(taskId, out var storedTask))
                {
                    storedTask.ReceiptJson = receiptJson;
                }

                if (dedupKey is not null)
                {
                    RecordIdempotencyLocked(callerItemId, "delegate_task", dedupKey, receiptJson, delegateFingerprint);
                }
            }

            var persisted = PersistLedger();
            if (!persisted)
            {
                response["persisted"] = false;
                var updatedReceiptJson = response.ToJsonString();
                lock (_gate)
                {
                    if (_tasks.TryGetValue(taskId, out var storedTask))
                    {
                        storedTask.ReceiptJson = updatedReceiptJson;
                    }

                    if (dedupKey is not null)
                    {
                        RecordIdempotencyLocked(callerItemId, "delegate_task", dedupKey, updatedReceiptJson, delegateFingerprint);
                    }
                }
            }

            return Ok(response);
        }
        finally
        {
            batchGate?.Dispose();
        }
    }

    private async Task<bool> RollbackOrPreserveFailedDelegationAsync(
        ThreadReservation? reservation,
        string threadId,
        string taskId,
        string? batchId,
        bool enrolledBatchMember)
    {
        var mutatedSealedBatch = false;
        var settleSealedBatch = false;
        string? settleReason = null;

        lock (_gate)
        {
            var existingTask = _tasks.GetValueOrDefault(taskId);
            var existingMember = batchId is not null && _batches.TryGetValue(batchId, out var bCheck)
                ? bCheck.Members.FirstOrDefault(m => string.Equals(m.TaskId, taskId, StringComparison.Ordinal))
                : null;
            var alreadyReported = HasEventForTaskLocked(threadId, taskId)
                || existingTask?.Outcome is not null
                || existingMember?.Reported == true;

            if (alreadyReported)
            {
                if (reservation is not null)
                {
                    ReleaseReservationLocked(reservation, rollback: false);
                }

                return true;
            }

            _judgePlansByTask.Remove(taskId);

            if (enrolledBatchMember && batchId is not null && _batches.TryGetValue(batchId, out var batch))
            {
                if (!batch.AcceptsMembers)
                {
                    // Batch was already sealed while delivery was in flight; settle this member as failed instead of removing it.
                    if (existingTask is not null)
                    {
                        existingTask.Status = CollabTaskStatus.Failed;
                        existingTask.Outcome = "failed";
                        existingTask.ActiveDeliveryId = null;
                    }

                    if (existingMember is not null)
                    {
                        existingMember.Reported = true;
                        existingMember.TentativeReported = false;
                        existingMember.ReportStatus = "failed";
                        existingMember.ReportText = "Delegated prompt delivery failed after batch seal.";
                        existingMember.ReportedAt = _timeProvider.GetUtcNow();
                    }

                    if (reservation is not null)
                    {
                        ReleaseReservationLocked(reservation, rollback: false);
                    }

                    mutatedSealedBatch = true;
                    var eval = EvaluateBatchLocked(batch);
                    if (eval.ShouldTrigger)
                    {
                        settleSealedBatch = true;
                        settleReason = eval.Reason ?? "member_failed";
                    }
                }
                else
                {
                    _batchByTask.Remove(taskId);
                    batch.Members.RemoveAll(m => string.Equals(m.TaskId, taskId, StringComparison.Ordinal));
                    if (reservation is not null)
                    {
                        ReleaseReservationLocked(reservation, rollback: true);
                    }
                }
            }
            else if (reservation is not null)
            {
                ReleaseReservationLocked(reservation, rollback: true);
            }
        }

        if (mutatedSealedBatch)
        {
            PersistLedger();
        }

        if (settleSealedBatch && batchId is not null)
        {
            await TrySettleBatchAsync(batchId, settleReason ?? "member_failed", note: null, CancellationToken.None).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<JsonObject> HandleCancelTaskAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var taskId = Str(args, "task_id");
        if (string.IsNullOrWhiteSpace(taskId)) return Error("task_id is required.");

        string? batchIdForGate = null;
        lock (_gate)
        {
            if (_tasks.TryGetValue(taskId, out var peek))
            {
                if (!string.Equals(peek.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return Error($"Task '{taskId}' was not delegated by this session.");
                }

                batchIdForGate = peek.BatchId;
            }
        }

        using var batchGate = batchIdForGate is null
            ? null
            : await _operationGates.AcquireAsync($"batch:{callerItemId}:{batchIdForGate}", ct).ConfigureAwait(false);

        TrackedTask? tracked = null;
        string? owningBatchId = null;
        var priorStatus = CollabTaskStatus.Running;
        lock (_gate)
        {
            if (_tasks.TryGetValue(taskId, out var existing))
            {
                if (!string.Equals(existing.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return Error($"Task '{taskId}' was not delegated by this session.");
                }

                if (existing.Status == CollabTaskStatus.Cancelled)
                {
                    return Error($"Task '{taskId}' is already cancelled.");
                }

                tracked = existing;
                priorStatus = existing.Status;
                existing.Status = CollabTaskStatus.Cancelled;
                existing.Outcome = CollabExitReasons.CancelledByUser;
                existing.ActiveDeliveryId = null;
                owningBatchId = existing.BatchId;
                if (owningBatchId is null)
                {
                    _tasks.Remove(taskId);
                }
            }
        }

        if (tracked is null)
        {
            return Error($"Unknown task_id '{taskId}'.");
        }

        if (tracked.DeviceId is { } deviceId)
        {
            if (await CancelDeviceTurnAsync(deviceId, tracked.TargetItemId).ConfigureAwait(false) is { } cancelError)
            {
                lock (_gate)
                {
                    tracked.Status = priorStatus;
                    _tasks[taskId] = tracked;
                }

                return Error(cancelError);
            }
        }
        else if (_sessions()?.FindCollabBridge(tracked.TargetItemId) is { } target)
        {
            var turnRef = new CollabTurnRef(tracked.ThreadId, tracked.TaskId);
            target.CancelQueuedCollabPrompts(turnRef);
            await target.CancelActiveTurnAsync(turnRef).ConfigureAwait(false);
        }

        var seq = RecordEvent(
            kind: "cancel_task",
            threadId: tracked.ThreadId,
            taskId: tracked.TaskId,
            fromItemId: callerItemId,
            targetItemId: tracked.TargetItemId,
            outcome: "cancelled",
            summary: $"Task '{tracked.TaskId}' was cancelled.",
            includeSenderAsRecipient: true,
            additionalVisibleItemId: tracked.CallerItemId);

        if (owningBatchId is not null)
        {
            PersistLedger();
            await TrySettleBatchAsync(owningBatchId, "member_cancelled", note: null, ct).ConfigureAwait(false);
        }

        return Ok(new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = tracked.ThreadId,
            ["cancelled"] = true,
            ["seq"] = seq,
        });
    }

    private async Task<JsonObject> HandleReplyThreadAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var threadId = Str(args, "thread_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return Error("thread_id is required.");
        }

        var rawOutcome = Str(args, "outcome") ?? Str(args, "status");
        var outcome = rawOutcome is null
            ? CollabResults.Agreed
            : CollabResults.NormalizeOutcome(rawOutcome);
        if (outcome is null)
        {
            return Error($"Unknown outcome '{rawOutcome}'. Use agreed, blocked, continue, or needs_input.");
        }

        var summary = Str(args, "summary") ?? Str(args, "message") ?? "";
        var explicitTaskId = Str(args, "task_id");
        var explicitDeliveryId = Str(args, "delivery_id");
        var idempotencyKey = Str(args, "idempotency_key");
        var replyFingerprint = BuildRequestFingerprint(threadId, outcome, summary, explicitTaskId, explicitDeliveryId);

        using var replyGate = idempotencyKey is null
            ? null
            : await _operationGates.AcquireAsync($"idem:{callerItemId}:reply_thread:{idempotencyKey}", ct).ConfigureAwait(false);

        if (idempotencyKey is not null)
        {
            JsonObject? replayPayload = null;
            var needsRetryPersist = false;
            lock (_gate)
            {
                if (_idempotency.TryGetValue((callerItemId, "reply_thread", idempotencyKey), out var priorEntry))
                {
                    if (priorEntry.Fingerprint is not null
                        && !string.Equals(priorEntry.Fingerprint, replyFingerprint, StringComparison.Ordinal))
                    {
                        return Error($"idempotency_key '{idempotencyKey}' was already used for a different reply_thread payload.");
                    }

                    if (JsonNode.Parse(priorEntry.PayloadJson) is JsonObject priorPayload)
                    {
                        replayPayload = priorPayload;
                        needsRetryPersist = priorPayload["persisted"]?.GetValue<bool>() == false;
                    }
                }
            }

            if (replayPayload is not null)
            {
                if (needsRetryPersist && PersistLedger())
                {
                    replayPayload.Remove("persisted");
                    lock (_gate)
                    {
                        RecordIdempotencyLocked(callerItemId, "reply_thread", idempotencyKey, replayPayload.ToJsonString(), replyFingerprint);
                    }
                }

                replayPayload["deduplicated"] = true;
                return Ok(replayPayload);
            }
        }

        long seq;
        string? resolvedTaskId;
        string? resolvedDeliveryId;
        string threadStatus;
        string? owningBatchId = null;
        var batchSealed = false;
        var shouldSettleBatch = false;
        string? settleReason = null;

        lock (_gate)
        {
            string? targetItemId = null;
            if (_threads.TryGetValue(threadId, out var existing))
            {
                if (!string.Equals(existing.InitiatorItemId, callerItemId, StringComparison.Ordinal))
                {
                    targetItemId = existing.InitiatorItemId;
                }
                else
                {
                    foreach (var participant in existing.Participants)
                    {
                        if (!string.Equals(participant, callerItemId, StringComparison.Ordinal))
                        {
                            targetItemId = participant;
                            break;
                        }
                    }
                }

                resolvedTaskId = explicitTaskId ?? existing.TaskId;
            }
            else
            {
                resolvedTaskId = explicitTaskId;
            }

            var task = !string.IsNullOrWhiteSpace(resolvedTaskId)
                ? _tasks.GetValueOrDefault(resolvedTaskId)
                : null;

            if (task is not null)
            {
                // Only the assigned worker on the task's exact thread may mutate task, delivery, or batch state.
                if (!string.Equals(task.TargetItemId, callerItemId, StringComparison.Ordinal)
                    || !string.Equals(task.ThreadId, threadId, StringComparison.Ordinal))
                {
                    return Error($"Session '{callerItemId}' is not authorized to report outcome for task '{task.TaskId}' on thread '{threadId}'.");
                }
            }

            if (task is not null)
            {
                if (task.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
                {
                    return Error($"Task '{task.TaskId}' is already {TaskStatusKey(task.Status)} and cannot accept further replies.");
                }

                if (string.IsNullOrWhiteSpace(task.ActiveDeliveryId))
                {
                    var label = string.IsNullOrWhiteSpace(explicitDeliveryId) ? "current delivery" : $"delivery_id '{explicitDeliveryId}'";
                    return Error($"{label} is no longer open for thread '{threadId}'.");
                }

                if (!string.IsNullOrWhiteSpace(explicitDeliveryId)
                    && !string.Equals(task.ActiveDeliveryId, explicitDeliveryId, StringComparison.Ordinal))
                {
                    return Error($"delivery_id '{explicitDeliveryId}' does not match active delivery '{task.ActiveDeliveryId}'.");
                }
            }

            resolvedDeliveryId = explicitDeliveryId ?? task?.ActiveDeliveryId;

            if (task is not null)
            {
                owningBatchId = task.BatchId;
                var isTerminal = outcome is CollabResults.Agreed or CollabResults.Blocked;
                task.Outcome = outcome;
                task.ReportedSummary = summary;
                task.ResultDeliveryId = resolvedDeliveryId;

                if (isTerminal)
                {
                    task.Status = CollabTaskStatus.Completed;
                    task.ActiveDeliveryId = null;
                }
                else if (outcome == CollabResults.NeedsInput)
                {
                    task.Status = CollabTaskStatus.WaitingApproval;
                    // Creation/current delivery is closed upon needs_input; final report must use the new delivery opened by coordinator follow-up.
                    task.ActiveDeliveryId = null;
                }
                else
                {
                    task.Status = CollabTaskStatus.Running;
                }

                if (owningBatchId is not null && _batches.TryGetValue(owningBatchId, out var batch))
                {
                    batchSealed = !batch.AcceptsMembers;
                    var member = batch.Members.FirstOrDefault(m => string.Equals(m.TaskId, task.TaskId, StringComparison.Ordinal));
                    if (member is not null)
                    {
                        if (isTerminal)
                        {
                            member.Reported = true;
                            member.TentativeReported = false;
                            member.ReportStatus = outcome;
                            member.ReportText = summary;
                            member.ReportedAt = _timeProvider.GetUtcNow();
                        }
                        else if (outcome == CollabResults.NeedsInput)
                        {
                            member.ReportStatus = CollabResults.NeedsInput;
                            member.ReportText = summary;
                        }
                    }

                    var eval = EvaluateBatchLocked(batch);
                    if (isTerminal && eval.ShouldTrigger)
                    {
                        shouldSettleBatch = true;
                        settleReason = eval.Reason ?? "member_reported";
                    }
                }
            }

            seq = RecordEventLocked(
                kind: "reply_thread",
                threadId: threadId,
                taskId: resolvedTaskId,
                fromItemId: callerItemId,
                targetItemId: targetItemId,
                outcome: outcome,
                summary: summary,
                includeSenderAsRecipient: false,
                deliveryId: resolvedDeliveryId);
            threadStatus = _threads[threadId].Status;
        }

        var deliveryState = owningBatchId is null
            ? "recorded"
            : batchSealed ? "batched_waiting" : "batched_pending_seal";
        bool? settlementSaved = null;

        if (shouldSettleBatch && owningBatchId is not null)
        {
            var settlement = await TrySettleBatchAsync(owningBatchId, settleReason ?? "member_reported", note: null, ct).ConfigureAwait(false);
            deliveryState = settlement.WakeDeliveryState ?? (settlement.WakeDelivered ? "delivered" : "failed");
            settlementSaved = settlement.SettlementSaved;
        }
        else if (owningBatchId is not null || idempotencyKey is not null)
        {
            settlementSaved = PersistLedger();
        }

        var payload = new JsonObject
        {
            ["recorded"] = true,
            ["caller_item_id"] = callerItemId,
            ["thread_id"] = threadId,
            ["outcome"] = outcome,
            ["status"] = threadStatus,
            ["summary"] = summary,
            ["delivery"] = deliveryState,
            ["deduplicated"] = false,
            ["seq"] = seq,
        };
        if (settlementSaved is { } saved)
        {
            payload["settlement_saved"] = saved;
        }

        if (!string.IsNullOrWhiteSpace(resolvedTaskId))
        {
            payload["task_id"] = resolvedTaskId;
        }

        if (!string.IsNullOrWhiteSpace(resolvedDeliveryId))
        {
            payload["delivery_id"] = resolvedDeliveryId;
        }

        if (idempotencyKey is not null)
        {
            lock (_gate)
            {
                RecordIdempotencyLocked(callerItemId, "reply_thread", idempotencyKey, payload.ToJsonString(), replyFingerprint);
            }

            if (!PersistLedger())
            {
                payload["persisted"] = false;
                lock (_gate)
                {
                    RecordIdempotencyLocked(callerItemId, "reply_thread", idempotencyKey, payload.ToJsonString(), replyFingerprint);
                }
            }
        }

        return Ok(payload);
    }

    private async Task<JsonObject> HandleAwaitEventsAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var timeoutSeconds = Math.Clamp(Num(args, "timeout_seconds") ?? 0d, 0d, MaxAwaitTimeoutSeconds);
        var afterSeq = Math.Max(0L, Long(args, "after_seq") ?? Long(args, "cursor") ?? 0L);
        var threadId = Str(args, "thread_id");
        var taskId = Str(args, "task_id");
        var filterIds = StrList(args, "ids");

        if (timeoutSeconds <= 0d)
        {
            List<CollabEvent> immediate;
            lock (_gate)
            {
                immediate = CollectMatchingEventsLocked(callerItemId, afterSeq, threadId, taskId, filterIds);
            }

            return Ok(BuildAwaitResponse(immediate, afterSeq, timedOut: false));
        }

        var deadline = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            EventWaiter? waiter = null;
            List<CollabEvent> matched;
            var remaining = TimeSpan.Zero;
            lock (_gate)
            {
                matched = CollectMatchingEventsLocked(callerItemId, afterSeq, threadId, taskId, filterIds);
                if (matched.Count == 0)
                {
                    remaining = deadline - _timeProvider.GetUtcNow();
                    if (remaining > TimeSpan.Zero)
                    {
                        waiter = new EventWaiter
                        {
                            CallerItemId = callerItemId,
                            AfterSeq = afterSeq,
                            ThreadId = threadId,
                            TaskId = taskId,
                            FilterIds = filterIds,
                        };
                        _waiters.Add(waiter);
                    }
                }
            }

            if (matched.Count > 0)
            {
                return Ok(BuildAwaitResponse(matched, afterSeq, timedOut: false));
            }

            if (waiter is null)
            {
                return Ok(BuildAwaitResponse(matched, afterSeq, timedOut: true));
            }

            try
            {
                await waiter.Signal.Task.WaitAsync(remaining, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Fall through so the next loop iteration takes a final snapshot past the deadline.
            }
            finally
            {
                lock (_gate)
                {
                    _waiters.Remove(waiter);
                }
            }
        }
    }

    private ThreadReservation ReserveThread(
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        bool registerTask = false,
        string? workspaceId = null,
        string? deviceId = null)
    {
        lock (_gate)
        {
            var createdTask = false;
            if (registerTask && !string.IsNullOrWhiteSpace(taskId) && !string.IsNullOrWhiteSpace(targetItemId) && !_tasks.ContainsKey(taskId))
            {
                _tasks[taskId] = new TrackedTask(taskId, threadId, targetItemId, fromItemId, workspaceId, deviceId)
                {
                    UpdatedSeq = ++_nextSeq,
                };
                createdTask = true;
            }

            if (!_threads.TryGetValue(threadId, out var thread))
            {
                thread = new TrackedThread
                {
                    InitiatorItemId = fromItemId,
                    TaskId = taskId,
                };
                _threads[threadId] = thread;
            }

            var setTaskId = false;
            if (!string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(thread.TaskId))
            {
                thread.TaskId = taskId;
                setTaskId = true;
            }

            var reservedParticipants = new List<string>(2);
            ReserveParticipant(thread, fromItemId, reservedParticipants);
            if (!string.IsNullOrWhiteSpace(targetItemId))
            {
                ReserveParticipant(thread, targetItemId, reservedParticipants);
            }

            thread.ActiveReservations++;
            return new ThreadReservation(threadId, taskId, createdTask, setTaskId, reservedParticipants);
        }

        static void ReserveParticipant(TrackedThread thread, string itemId, List<string> reserved)
        {
            if (thread.Participants.Add(itemId))
            {
                thread.ParticipantsDirty = true;
            }

            reserved.Add(itemId);
            thread.ReservedParticipantCounts.TryGetValue(itemId, out var count);
            thread.ReservedParticipantCounts[itemId] = count + 1;
        }
    }

    private void ReleaseReservation(ThreadReservation reservation, bool rollback)
    {
        lock (_gate)
        {
            ReleaseReservationLocked(reservation, rollback);
        }
    }

    private void ReleaseReservationLocked(ThreadReservation reservation, bool rollback)
    {
        if (!_threads.TryGetValue(reservation.ThreadId, out var thread))
        {
            if (rollback && reservation.CreatedTask && !string.IsNullOrWhiteSpace(reservation.TaskId))
            {
                _tasks.Remove(reservation.TaskId);
            }

            return;
        }

        if (thread.ActiveReservations > 0)
        {
            thread.ActiveReservations--;
        }

        foreach (var itemId in reservation.ReservedParticipants)
        {
            if (thread.ReservedParticipantCounts.TryGetValue(itemId, out var count))
            {
                if (count <= 1)
                {
                    thread.ReservedParticipantCounts.Remove(itemId);
                    if (rollback && !thread.EventParticipants.Contains(itemId))
                    {
                        thread.Participants.Remove(itemId);
                    }
                }
                else
                {
                    thread.ReservedParticipantCounts[itemId] = count - 1;
                }
            }
        }

        if (!rollback)
        {
            return;
        }

        if (reservation.CreatedTask
            && !string.IsNullOrWhiteSpace(reservation.TaskId)
            && !HasEventForTaskLocked(reservation.ThreadId, reservation.TaskId))
        {
            _tasks.Remove(reservation.TaskId);
        }

        if (reservation.SetTaskId
            && !string.IsNullOrWhiteSpace(reservation.TaskId)
            && string.Equals(thread.TaskId, reservation.TaskId, StringComparison.Ordinal)
            && !HasEventForTaskLocked(reservation.ThreadId, reservation.TaskId))
        {
            thread.TaskId = null;
        }

        if (!thread.HasEvents && thread.ActiveReservations == 0)
        {
            _threads.Remove(reservation.ThreadId);
        }
        else if (thread.Participants.Count == thread.EventParticipants.Count)
        {
            thread.ParticipantsDirty = false;
        }
    }

    private bool HasEventForTaskLocked(string threadId, string taskId)
    {
        for (var i = 0; i < _events.Count; i++)
        {
            var evt = _events[i];
            if (string.Equals(evt.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private long RecordEvent(
        string kind,
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        string? outcome,
        string? summary,
        bool includeSenderAsRecipient,
        string? additionalVisibleItemId = null,
        string? deliveryId = null,
        string? payloadJson = null)
    {
        lock (_gate)
        {
            return RecordEventLocked(
                kind,
                threadId,
                taskId,
                fromItemId,
                targetItemId,
                outcome,
                summary,
                includeSenderAsRecipient,
                additionalVisibleItemId,
                deliveryId,
                payloadJson);
        }
    }

    private long RecordEventLocked(
        string kind,
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        string? outcome,
        string? summary,
        bool includeSenderAsRecipient,
        string? additionalVisibleItemId = null,
        string? deliveryId = null,
        string? payloadJson = null,
        string? eventId = null)
    {
        var now = _timeProvider.GetUtcNow();
        var seq = ++_nextSeq;

        if (!_threads.TryGetValue(threadId, out var thread))
        {
            thread = new TrackedThread
            {
                InitiatorItemId = fromItemId,
                TaskId = taskId,
            };
            _threads[threadId] = thread;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(thread.TaskId))
        {
            thread.TaskId = taskId;
        }

        var knownParticipants = thread.Participants.Count;
        thread.Participants.Add(fromItemId);
        thread.EventParticipants.Add(fromItemId);
        if (!string.IsNullOrWhiteSpace(targetItemId))
        {
            thread.Participants.Add(targetItemId);
            thread.EventParticipants.Add(targetItemId);
        }

        if (!string.IsNullOrWhiteSpace(additionalVisibleItemId))
        {
            thread.Participants.Add(additionalVisibleItemId);
            thread.EventParticipants.Add(additionalVisibleItemId);
        }

        thread.HasEvents = true;
        if (thread.ParticipantsDirty || thread.Participants.Count != knownParticipants)
        {
            _changedParticipants.UnionWith(thread.Participants);
            thread.ParticipantsDirty = false;
        }

        if (string.Equals(kind, "reply_thread", StringComparison.Ordinal))
        {
            thread.Status = CollabResults.StatusFromOutcome(outcome);
        }
        else if (string.Equals(kind, "cancel_task", StringComparison.Ordinal))
        {
            thread.Status = "cancelled";
        }

        var visibleTo = new HashSet<string>(thread.Participants, StringComparer.Ordinal);
        if (!includeSenderAsRecipient)
        {
            visibleTo.Remove(fromItemId);
        }

        var evt = new CollabEvent(
            Seq: seq,
            Kind: kind,
            ThreadId: threadId,
            TaskId: taskId ?? thread.TaskId,
            FromItemId: fromItemId,
            TargetItemId: targetItemId,
            Outcome: outcome,
            Summary: summary,
            Timestamp: now,
            VisibleToItemIds: visibleTo,
            EventId: eventId ?? $"evt_{seq}",
            DeliveryId: deliveryId,
            PayloadJson: payloadJson);

        _events.Add(evt);
        if (_events.Count > MaxRetainedEvents)
        {
            _events.RemoveRange(0, _events.Count - MaxRetainedEvents);
        }

        SignalWaitersLocked(evt);
        return seq;
    }

    private List<CollabEvent> CollectMatchingEventsLocked(
        string callerItemId,
        long afterSeq,
        string? threadId,
        string? taskId,
        HashSet<string>? filterIds)
    {
        var results = new List<CollabEvent>();
        for (var i = 0; i < _events.Count; i++)
        {
            var evt = _events[i];
            if (MatchesEvent(evt, callerItemId, afterSeq, threadId, taskId, filterIds))
            {
                results.Add(evt);
            }
        }

        return results;
    }

    private void SignalWaitersLocked(CollabEvent evt)
    {
        for (var i = 0; i < _waiters.Count; i++)
        {
            var waiter = _waiters[i];
            if (MatchesEvent(evt, waiter.CallerItemId, waiter.AfterSeq, waiter.ThreadId, waiter.TaskId, waiter.FilterIds))
            {
                waiter.Signal.TrySetResult(true);
            }
        }
    }

    private static bool MatchesEvent(
        CollabEvent evt,
        string callerItemId,
        long afterSeq,
        string? threadId,
        string? taskId,
        HashSet<string>? filterIds)
    {
        if (evt.Seq <= afterSeq) return false;
        if (!evt.VisibleToItemIds.Contains(callerItemId)) return false;
        if (!string.IsNullOrWhiteSpace(threadId) && !string.Equals(evt.ThreadId, threadId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && !string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
        {
            return false;
        }

        if (filterIds is { Count: > 0 })
        {
            var matchesThread = filterIds.Contains(evt.ThreadId);
            var matchesTask = !string.IsNullOrWhiteSpace(evt.TaskId) && filterIds.Contains(evt.TaskId);
            if (!matchesThread && !matchesTask) return false;
        }

        return true;
    }

    private static JsonObject BuildAwaitResponse(List<CollabEvent> events, long afterSeq, bool timedOut)
    {
        var eventsArray = new JsonArray();
        var cursor = afterSeq;
        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            var item = new JsonObject
            {
                ["seq"] = evt.Seq,
                ["kind"] = evt.Kind,
                ["thread_id"] = evt.ThreadId,
                ["from_item_id"] = evt.FromItemId,
                ["caller_item_id"] = evt.FromItemId,
                ["timestamp"] = evt.Timestamp.ToString("O", CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrWhiteSpace(evt.TaskId))
            {
                item["task_id"] = evt.TaskId;
            }

            if (!string.IsNullOrWhiteSpace(evt.TargetItemId))
            {
                item["target_item_id"] = evt.TargetItemId;
            }

            if (!string.IsNullOrWhiteSpace(evt.Outcome))
            {
                item["outcome"] = evt.Outcome;
            }

            if (!string.IsNullOrWhiteSpace(evt.EventId))
            {
                item["event_id"] = evt.EventId;
            }

            if (!string.IsNullOrWhiteSpace(evt.DeliveryId))
            {
                item["delivery_id"] = evt.DeliveryId;
            }

            if (evt.Summary is not null)
            {
                item["summary"] = evt.Summary;
            }

            if (!string.IsNullOrWhiteSpace(evt.PayloadJson))
            {
                try
                {
                    if (JsonNode.Parse(evt.PayloadJson) is { } parsedPayload)
                    {
                        item["payload"] = parsedPayload;
                    }
                }
                catch
                {
                    item["payload_json"] = evt.PayloadJson;
                }
            }

            eventsArray.Add((JsonNode)item);
            if (evt.Seq > cursor)
            {
                cursor = evt.Seq;
            }
        }

        return new JsonObject
        {
            ["events"] = eventsArray,
            ["next_seq"] = cursor,
            ["cursor"] = cursor,
            ["timed_out"] = timedOut,
        };
    }

    private JsonObject HandleCapabilities() => Ok(BuildCapabilitiesPayload());

    private static bool TryCaptureWorkspaceIdentity(
        string path,
        out string canonicalPath,
        out Octopus.FileSystem.FileSystemObjectIdentity identity)
    {
        canonicalPath = "";
        identity = default;
        if (string.IsNullOrWhiteSpace(path) || !Octopus.FileSystem.OwnedDirectoryReader.IsSupported)
        {
            return false;
        }

        try
        {
            var resolved = Octopus.App.Common.RealPath.Resolve(Path.GetFullPath(path)).TrimEnd(Path.DirectorySeparatorChar);
            if (!Octopus.FileSystem.OwnedDirectoryReader.TryOpen(resolved, out var reader, out _) || reader is null)
            {
                return false;
            }

            using (reader)
            {
                canonicalPath = resolved;
                identity = reader.Identity;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string? Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static double? Num(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
        if (v.TryGetValue<float>(out var f) && float.IsFinite(f)) return f;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return parsed;
        }

        return null;
    }

    private static long? Long(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
        if (v.TryGetValue<string>(out var s)
            && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static HashSet<string>? StrList(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonArray arr || arr.Count == 0) return null;
        HashSet<string>? set = null;
        foreach (var node in arr)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add(s.Trim());
            }
        }

        return set;
    }

    private static JsonObject Ok(JsonObject payload)
    {
        var content = new JsonArray();
        content.Add((JsonNode)new JsonObject
        {
            ["type"] = "text",
            ["text"] = payload.ToJsonString(CollabMcpServer.WireJsonOptions),
        });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = false,
        };
    }

    private static JsonObject Error(string message)
    {
        var content = new JsonArray();
        content.Add((JsonNode)new JsonObject
        {
            ["type"] = "text",
            ["text"] = message,
        });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = true,
        };
    }

    private static readonly HashSet<string> ReadOnlyToolNames = new(StringComparer.Ordinal)
    {
        "list_peers",
        "read_session",
        "read_delegated_artifact",
        "workspace_status",
        "await_events",
        "orchestrator_capabilities",
        "check_fleet_asset",
    };

    private static readonly HashSet<string> DestructiveToolNames = new(StringComparer.Ordinal)
    {
        "remove_workspace",
    };

    private static JsonArray BuildToolSchemas()
    {
        static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
        {
            var req = new JsonArray();
            for (var i = 0; i < required.Length; i++) req.Add((JsonNode)required[i]);
            var isReadOnly = ReadOnlyToolNames.Contains(name);
            var isDestructive = !isReadOnly && DestructiveToolNames.Contains(name);
            var annotations = new JsonObject
            {
                ["readOnlyHint"] = isReadOnly,
                ["destructiveHint"] = isDestructive,
                ["openWorldHint"] = false,
            };
            if (isReadOnly)
            {
                annotations["idempotentHint"] = true;
            }

            return new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = req,
                },
                // Declare MCP 2025-03-26 tool annotations so clients with strict approval policies (such as Codex
                // under approval_policy=never) know local read-only IPC tools like list_peers are safe (#475).
                ["annotations"] = annotations,
            };
        }

        static JsonObject StrProp(string desc) => new() { ["type"] = "string", ["description"] = desc };
        static JsonObject BoolProp(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
        static JsonObject NumProp(string desc) => new() { ["type"] = "number", ["description"] = desc };
        static JsonObject IntProp(string desc) => new() { ["type"] = "integer", ["description"] = desc };
        static JsonObject StrArrayProp(string desc) => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = desc,
        };

        static JsonObject WorkspaceProps(params (string Name, JsonObject Schema)[] more)
        {
            var props = new JsonObject
            {
                ["task_id"] = StrProp("Task id returned by delegate_task."),
                ["workspace_id"] = StrProp("Workspace id returned by delegate_task; alternative to task_id."),
            };
            foreach (var (name, schema) in more) props[name] = schema;
            return props;
        }

        var array = new JsonArray();
        array.Add((JsonNode)Tool(
            "list_peers",
            "List peer agent sessions in this project, installed agents available for delegation, and other computers you may delegate to.",
            new JsonObject()));
        array.Add((JsonNode)Tool(
            "read_session",
            "Read recent peer messages. For '… [truncated]', increase max_chars up to 16384.",
            new JsonObject
            {
                ["item_id"] = StrProp("Peer session item id."),
                ["max_turns"] = IntProp("Recent turns to inspect (1–20, default 5). Counts up to two user or assistant messages per turn."),
                ["max_chars"] = IntProp("Limit per message (32–16384 UTF-16 units). Defaults to 1200 locally and full text on other devices."),
            },
            "item_id"));
        array.Add((JsonNode)BuildReadDelegatedArtifactSchema());
        array.Add((JsonNode)BuildPrepareSourceSnapshotSchema());
        array.Add((JsonNode)BuildReleaseSourceSnapshotSchema());
        array.Add((JsonNode)Tool(
            "send_message",
            "Send a collaboration message to an existing peer session.",
            new JsonObject
            {
                ["item_id"] = StrProp("Peer session item id."),
                ["target_session_id"] = StrProp("Alias for item_id."),
                ["message"] = StrProp("Message text."),
                ["thread_id"] = StrProp("Optional thread id."),
                ["expect_reply"] = BoolProp("Whether a reply is expected (default true). Use false for one-shot input notices."),
            },
            "item_id",
            "message"));
        array.Add((JsonNode)Tool(
            "delegate_task",
            "Spawn a new ACP agent session and delegate a task to it, here or on another computer listed by list_peers.",
            new JsonObject
            {
                ["prompt"] = StrProp("Task instructions."),
                ["goal"] = StrProp("Alias for prompt."),
                ["agent_id"] = StrProp("Target agent id."),
                ["target"] = StrProp("Alias for agent_id."),
                ["title"] = StrProp("Optional session title."),
                ["batch_id"] = StrProp("Optional open batch_id owned by this session."),
                ["stage"] = StrProp("Optional batch stage label."),
                ["surface"] = StrProp("Optional UI surface (gui only). Default gui."),
                ["permission"] = StrProp("Permission mode (default | acceptEdits | plan | auto | dontAsk | full)."),
                ["permission_mode"] = StrProp("Alias for permission."),
                ["model"] = StrProp("Optional model override; omit unless the user asked for one."),
                ["effort"] = StrProp("Optional reasoning effort override; omit unless the user asked for one."),
                ["isolation"] = StrProp("shared (your working directory) | worktree (new git branch and folder from your last commit) | read_only (plan mode). Default: the user's setting."),
                ["strict_isolation"] = BoolProp("Opt in to host-enforced isolation. Fails closed with isolation_unavailable when unsupported."),
                ["source_snapshot_id"] = StrProp("Optional snapshot id returned by prepare_source_snapshot for verified isolated delegation."),
                ["expect_independent_judge"] = BoolProp("Require cross-vendor independent judge enforcement and durable prompt-write confirmation."),
                ["idempotency_key"] = StrProp("Optional caller-scoped idempotency key for deduplicated retries."),
                ["dedup_key"] = StrProp("Alias for idempotency_key."),
                ["device"] = StrProp("Id or name of another computer from list_peers. The task runs there in a new git worktree of this project, from your last commit."),
                ["auto_fetch"] = BoolProp("With device only: fetch the finished work into a local octopus/device/... branch. Default: the user's setting."),
            },
            "prompt"));
        array.Add((JsonNode)BuildBatchOpenSchema());
        array.Add((JsonNode)BuildBatchSealSchema());
        array.Add((JsonNode)BuildBatchResumeSchema());
        array.Add((JsonNode)Tool(
            "workspace_status",
            "Inspect the git worktree of a task you delegated: head commit, uncommitted files, running sessions, whether its commits are on this computer.",
            WorkspaceProps()));
        array.Add((JsonNode)Tool(
            "fetch_workspace",
            "Bring the commits of a worktree on another computer into a local octopus/device/... branch. Nothing is merged.",
            WorkspaceProps(("commit_dirty", BoolProp("Commit uncommitted files there first so they are included. Default false.")))));
        array.Add((JsonNode)Tool(
            "remove_workspace",
            "Remove the git worktree of a task you delegated. It is kept when sessions still run or work would be lost, unless force is true.",
            WorkspaceProps(
                ("force", BoolProp("Discard uncommitted and unfetched work. Default false.")),
                ("delete_branch", BoolProp("Also delete the worktree's branch. Default false.")))));
        array.Add((JsonNode)Tool(
            "cancel_task",
            "Cancel a delegated collaboration task.",
            new JsonObject { ["task_id"] = StrProp("Task id returned by delegate_task.") },
            "task_id"));
        array.Add((JsonNode)Tool(
            "reply_thread",
            "Report a structured collaboration outcome for a thread.",
            new JsonObject
            {
                ["thread_id"] = StrProp("Thread id."),
                ["outcome"] = StrProp("agreed | continue | blocked | needs_input"),
                ["status"] = StrProp("Legacy alias for outcome (agreed | continue | blocked)."),
                ["summary"] = StrProp("Concise result summary."),
                ["message"] = StrProp("Optional alias for summary."),
                ["task_id"] = StrProp("Optional task id."),
                ["delivery_id"] = StrProp("Optional active delivery id being settled."),
                ["idempotency_key"] = StrProp("Optional caller-scoped idempotency key for deduplicated retries."),
            },
            "thread_id"));
        array.Add((JsonNode)Tool(
            "await_events",
            "Poll (timeout_seconds=0) or wait for collaboration updates (thread replies, task updates, cancellations) visible to this session.",
            new JsonObject
            {
                ["timeout_seconds"] = NumProp("Seconds to wait for new matching events (0-300, default 0 for immediate poll)."),
                ["after_seq"] = IntProp("Optional sequence cursor; returns only events with seq greater than this value."),
                ["cursor"] = IntProp("Alias for after_seq."),
                ["thread_id"] = StrProp("Optional thread_id filter."),
                ["task_id"] = StrProp("Optional task_id filter."),
                ["ids"] = StrArrayProp("Optional list of thread_id and/or task_id values to filter."),
            }));
        array.Add((JsonNode)Tool(
            "orchestrator_capabilities",
            "Inspect the collaboration capabilities supported by this Octopus host.",
            new JsonObject()));
        array.Add((JsonNode)Tool(
            "check_fleet_asset",
            "Check a device look or room made with the octopus-fleet-assets skill. Returns the errors, or the path of a PNG preview.",
            new JsonObject { ["path"] = StrProp("Absolute path of the asset.json file.") },
            "path"));
        return array;
    }
}
