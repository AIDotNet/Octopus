using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.App.Collab.Snapshots;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessCollabHandler
{
    private readonly ICollabSourceSnapshotService? _snapshots;
    private readonly IModelProviderService? _modelProviders;
    private readonly Dictionary<string, IndependentJudgePlan> _judgePlansByTask = new(StringComparer.Ordinal);

    private sealed record CollabVendorEvidence(string? Vendor, string Source, string BackendKind);

    private sealed record IndependentJudgePlan(
        string TaskId,
        string ThreadId,
        string DeliveryId,
        string TargetItemId,
        string CallerItemId,
        CollabVendorEvidence ParentEvidence,
        CollabVendorEvidence JudgeEvidence);

    private async Task<JsonObject> HandlePrepareSourceSnapshotAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        if (args is not null && args.TryGetPropertyValue("include_uncommitted", out var incNode) && incNode is not null
            && Flag(args, "include_uncommitted") is null)
        {
            return Error(SnapshotError("source_snapshot_unavailable", "'include_uncommitted' must be a boolean (true or false)."));
        }

        var includeUncommitted = Flag(args, "include_uncommitted") ?? true;
        if (_snapshots is null)
        {
            return Error(SnapshotError("source_snapshot_unavailable", "Source snapshots require git support, which is not available on this host."));
        }

        var project = _projects.FindProjectOf(callerItemId) ?? _projects.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return Error(SnapshotError("source_snapshot_unavailable", "Source snapshots are only available for local projects on this computer."));
        }

        var caller = _projects.FindItem(callerItemId);
        var sourceDir = BaseDirectoryOf(project, caller);
        var prepared = await _snapshots.PrepareAsync(callerItemId, sourceDir, project.Path, includeUncommitted, ct).ConfigureAwait(false);
        if (!prepared.Succeeded || prepared.Snapshot is null)
        {
            return Error(SnapshotError(
                prepared.ErrorKind ?? "source_snapshot_unavailable",
                prepared.Error ?? "Could not prepare source snapshot."));
        }

        var info = prepared.Snapshot;
        return Ok(new JsonObject
        {
            ["snapshot_id"] = info.SnapshotId,
            ["fingerprint"] = info.Fingerprint,
            ["head"] = info.Head,
            ["staged_patch_sha256"] = info.StagedPatchSha256,
            ["unstaged_patch_sha256"] = info.UnstagedPatchSha256,
            ["untracked_file_count"] = info.UntrackedFileCount,
            ["untracked_bytes"] = info.UntrackedBytes,
            ["include_uncommitted"] = info.IncludeUncommitted,
        });
    }

    private JsonObject HandleReleaseSourceSnapshot(string callerItemId, JsonObject? args)
    {
        var snapshotId = Str(args, "snapshot_id");
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            return Error(SnapshotError("source_snapshot_unavailable", "'snapshot_id' is required."));
        }

        if (_snapshots is null)
        {
            return Error(SnapshotError("source_snapshot_unavailable", "Source snapshots are not available on this host."));
        }

        var state = _snapshots.Find(snapshotId);
        if (state is null || !string.Equals(state.OwnerItemId, callerItemId, StringComparison.Ordinal))
        {
            return Error(SnapshotError("source_snapshot_unavailable", "The source snapshot id is unknown, already released, or owned by another session."));
        }

        _snapshots.Retire(snapshotId);
        return Ok(new JsonObject
        {
            ["snapshot_id"] = snapshotId,
            ["released"] = true,
        });
    }

    private JsonObject HandleReadDelegatedArtifact(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        const int defaultLimit = 64 * 1024;
        const int maximumLimit = 256 * 1024;
        var taskId = Str(args, "task_id");
        var path = Str(args, "path");
        var rawMax = Long(args, "max_bytes");
        var limit = (int)Math.Clamp(rawMax ?? defaultLimit, 1L, maximumLimit);

        static JsonObject Refuse(string message) =>
            Error(new JsonObject { ["error"] = "artifact_unavailable", ["message"] = message }.ToJsonString(CollabMcpServer.WireJsonOptions));

        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(path))
        {
            return Refuse("task_id and path are required.");
        }

        if (path.Contains('\0') || Path.IsPathRooted(path) || path.Contains('\\'))
        {
            return Refuse("path must be a relative artifact path inside the delegate workspace.");
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(static part => part is "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            return Refuse("path must be a normal relative artifact path outside repository metadata.");
        }

        if (!OwnedDirectoryReader.IsSupported)
        {
            return Refuse("Verified delegated artifact reads are available on macOS arm64/x64 and Linux x64.");
        }

        string? childItemId;
        string? targetAgentId;
        string? approvedRoot;
        string? workspaceId;
        string? workspaceBranch;
        ProjectWorkspace? workspace;
        FileSystemObjectIdentity? expectedIdentity;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(taskId, out var task)
                || !string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal))
            {
                return Refuse("task_id is unknown or was not delegated by this caller.");
            }

            childItemId = task.TargetItemId;
            targetAgentId = task.TargetAgentId;
            approvedRoot = task.ArtifactWorkspacePath;
            workspace = task.ArtifactWorkspace;
            workspaceId = task.ArtifactWorkspaceId;
            workspaceBranch = task.ArtifactWorkspaceBranch;
            expectedIdentity = task.ArtifactWorkspaceIdentity;
        }

        if (string.IsNullOrWhiteSpace(approvedRoot)
            || !Path.IsPathFullyQualified(approvedRoot)
            || workspace is null
            || string.IsNullOrWhiteSpace(workspaceId)
            || string.IsNullOrWhiteSpace(workspaceBranch)
            || expectedIdentity is null)
        {
            return Refuse("this task has no verified local isolated workspace captured at delegation.");
        }

        var project = (childItemId is null ? null : _projects.FindProjectOf(childItemId))
            ?? _projects.FindProjectOf(callerItemId);
        var currentWorkspace = project?.Workspaces.FirstOrDefault(candidate => ReferenceEquals(candidate, workspace));
        if (currentWorkspace is null
            || !string.Equals(currentWorkspace.Id, workspaceId, StringComparison.Ordinal)
            || !string.Equals(currentWorkspace.Branch, workspaceBranch, StringComparison.Ordinal)
            || !currentWorkspace.IsDelegated
            || !string.Equals(ResolveDirectoryIdentity(currentWorkspace.Path), approvedRoot, StringComparison.Ordinal))
        {
            return Refuse("the delegate workspace is missing, stale, or no longer the object captured for this task.");
        }

        ct.ThrowIfCancellationRequested();
        var fullRoot = approvedRoot;
        var currentRootIdentity = ResolveDirectoryIdentity(fullRoot);
        if (currentRootIdentity is null || !string.Equals(currentRootIdentity, fullRoot, StringComparison.Ordinal))
        {
            return Refuse("the delegate workspace no longer matches the identity captured at delegation.");
        }

        var fullPath = Path.GetFullPath(Path.Combine([fullRoot, .. parts]));
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            return Refuse("path escapes the delegate workspace.");
        }

        try
        {
            if (!OwnedDirectoryReader.TryOpen(fullRoot, out var openedRoot, out var openError)
                || openedRoot is null)
            {
                return Refuse($"the delegate workspace filesystem identity is unverifiable: {openError}");
            }

            using (openedRoot)
            {
                if (openedRoot.Identity != expectedIdentity.Value)
                {
                    return Refuse("the delegate workspace filesystem object is not the one captured at delegation.");
                }

                ct.ThrowIfCancellationRequested();
                if (!openedRoot.TryReadExactFile(parts, limit, out var bytes, out var readError))
                {
                    return Refuse(readError);
                }

                if (!OwnedDirectoryReader.TryOpen(fullRoot, out var verificationRoot, out _)
                    || verificationRoot is null
                    || verificationRoot.Identity != expectedIdentity.Value)
                {
                    verificationRoot?.Dispose();
                    return Refuse("the delegate workspace changed while the artifact was read; the unverified read was discarded.");
                }

                verificationRoot.Dispose();
                ct.ThrowIfCancellationRequested();

                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var result = new JsonObject
                {
                    ["task_id"] = taskId,
                    ["session_id"] = childItemId,
                    ["target_agent_id"] = targetAgentId,
                    ["artifact_workspace"] = fullRoot,
                    ["path"] = string.Join('/', parts),
                    ["sha256"] = sha,
                    ["byte_count"] = bytes.Length,
                    ["truncated"] = false,
                };
                try
                {
                    var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
                    if (text.Contains('\0')) throw new DecoderFallbackException();
                    result["encoding"] = "utf-8";
                    result["content"] = text;
                }
                catch (DecoderFallbackException)
                {
                    result["encoding"] = "base64";
                    result["content_base64"] = Convert.ToBase64String(bytes);
                }

                return Ok(result);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileAccessException)
        {
            return Refuse(ex.Message);
        }
    }

    /// <summary>
    /// Durably persists a unique <c>independent_judge_confirmed</c> event once the judge's initial ACP
    /// <c>session/prompt</c> has actually been written to the transport. Returns <see langword="false"/> if the
    /// event could not be durably saved (in which case no positive evidence is published).
    /// </summary>
    public bool ConfirmIndependentJudgePromptWritten(
        string itemId,
        string? taskId,
        string? threadId,
        string? deliveryId,
        long? sessionGeneration)
    {
        if (string.IsNullOrWhiteSpace(itemId)
            || string.IsNullOrWhiteSpace(taskId)
            || string.IsNullOrWhiteSpace(threadId)
            || string.IsNullOrWhiteSpace(deliveryId)
            || sessionGeneration is null or <= 0)
        {
            return false;
        }

        // Hold _persistGate -> _gate across sequence allocation, durable save, and event publication so no
        // reader can advance past the confirmation sequence before publication and no save can overwrite it.
        lock (_persistGate)
        {
            lock (_gate)
            {
                if (_tasks.TryGetValue(taskId, out var existingTask)
                    && string.Equals(existingTask.TargetItemId, itemId, StringComparison.Ordinal)
                    && string.Equals(existingTask.ThreadId, threadId, StringComparison.Ordinal)
                    && string.Equals(existingTask.DeliveryId, deliveryId, StringComparison.Ordinal)
                    && existingTask.IndependentJudgeConfirmed
                    && !string.IsNullOrWhiteSpace(existingTask.IndependentJudgeConfirmationEventId))
                {
                    return true;
                }

                if (!_judgePlansByTask.TryGetValue(taskId, out var plan)
                    || !_tasks.TryGetValue(taskId, out var task))
                {
                    return false;
                }

                if (!string.Equals(plan.TargetItemId, itemId, StringComparison.Ordinal)
                    || !string.Equals(plan.ThreadId, threadId, StringComparison.Ordinal)
                    || !string.Equals(plan.DeliveryId, deliveryId, StringComparison.Ordinal)
                    || !string.Equals(task.TargetItemId, itemId, StringComparison.Ordinal)
                    || task.Status is CollabTaskStatus.Cancelled or CollabTaskStatus.Failed)
                {
                    return false;
                }

                // Require verified live bridge generation and live vendor evidence when a live bridge exists so
                // a reconnected, unverified, or provider-overridden judge cannot falsely attest independence.
                var confirmedJudgeEvidence = plan.JudgeEvidence;
                var judgeBridge = _sessions()?.FindCollabBridge(itemId);
                if (judgeBridge is not null)
                {
                    if (judgeBridge.CurrentSessionGeneration is not { } liveGen || liveGen != sessionGeneration.Value)
                    {
                        return false;
                    }

                    if (judgeBridge.LaunchedEvidence is not { } liveEvidence)
                    {
                        return false;
                    }

                    var liveDef = !string.IsNullOrWhiteSpace(task.TargetAgentId) ? _catalog.Find(task.TargetAgentId) : null;
                    confirmedJudgeEvidence = ResolveVendorEvidence(liveDef, liveEvidence.BackendRef, liveEvidence);
                    if (confirmedJudgeEvidence.Vendor is null
                        || string.Equals(confirmedJudgeEvidence.Vendor, plan.ParentEvidence.Vendor, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                var payload = new JsonObject
                {
                    ["confirmation"] = "initial_prompt_submitted",
                    ["transport_milestone"] = "acp_jsonrpc_session_prompt_write_completed",
                    ["persistence"] = "durable_before_publication",
                    ["parent_vendor"] = plan.ParentEvidence.Vendor,
                    ["parent_vendor_source"] = plan.ParentEvidence.Source,
                    ["parent_backend_ref_kind"] = plan.ParentEvidence.BackendKind,
                    ["judge_vendor"] = confirmedJudgeEvidence.Vendor,
                    ["judge_vendor_source"] = confirmedJudgeEvidence.Source,
                    ["judge_backend_ref_kind"] = confirmedJudgeEvidence.BackendKind,
                    ["session_generation"] = sessionGeneration.Value,
                };
                var eventId = NewId("evt");
                var seq = _nextSeq + 1;
                var visibleTo = new HashSet<string>(StringComparer.Ordinal) { plan.CallerItemId };
                var stagedEvent = new CollabEvent(
                    Seq: seq,
                    Kind: "independent_judge_confirmed",
                    ThreadId: plan.ThreadId,
                    TaskId: plan.TaskId,
                    FromItemId: plan.TargetItemId,
                    TargetItemId: plan.CallerItemId,
                    Outcome: "confirmed",
                    Summary: "Independent judge initial prompt write completed.",
                    Timestamp: _timeProvider.GetUtcNow(),
                    VisibleToItemIds: visibleTo,
                    EventId: eventId,
                    DeliveryId: plan.DeliveryId,
                    PayloadJson: payload.ToJsonString(CollabMcpServer.WireJsonOptions));

                task.IndependentJudgeConfirmed = true;
                task.IndependentJudgeConfirmationEventId = eventId;
                var previousSeq = _nextSeq;
                _nextSeq = seq;

                var snapshot = BuildLedgerDocumentLocked();
                snapshot.Events.Add(new CollabInboxEventDocument
                {
                    Seq = stagedEvent.Seq,
                    EventId = stagedEvent.EventId ?? "",
                    Kind = stagedEvent.Kind,
                    ThreadId = stagedEvent.ThreadId,
                    TaskId = stagedEvent.TaskId,
                    DeliveryId = stagedEvent.DeliveryId,
                    FromItemId = stagedEvent.FromItemId,
                    TargetItemId = stagedEvent.TargetItemId,
                    Outcome = stagedEvent.Outcome,
                    Summary = stagedEvent.Summary,
                    PayloadJson = stagedEvent.PayloadJson,
                    Timestamp = stagedEvent.Timestamp,
                    VisibleTo = [.. stagedEvent.VisibleToItemIds],
                });

                if (!_ledgerStore.TrySave(snapshot))
                {
                    task.IndependentJudgeConfirmed = false;
                    task.IndependentJudgeConfirmationEventId = null;
                    _nextSeq = previousSeq;
                    return false;
                }

                _events.Add(stagedEvent);
                if (_events.Count > MaxRetainedEvents)
                {
                    _events.RemoveRange(0, _events.Count - MaxRetainedEvents);
                }

                _judgePlansByTask.Remove(plan.TaskId);
                SignalWaitersLocked(stagedEvent);
                return true;
            }
        }
    }

    private string? ResolvePreferredBackendRef(AgentDefinition definition, AgentProfile profile, Project? project)
    {
        if (_backendResolver is not null)
        {
            return _backendResolver.ResolvePreferredBackendRef(definition, profile, project);
        }

        if (project is not null && project.AgentBackends.TryGetValue(definition.Id, out var projectBackend)
            && !string.IsNullOrWhiteSpace(projectBackend))
        {
            return projectBackend;
        }

        return profile.DefaultBackend;
    }

    private CollabVendorEvidence ResolveVendorEvidence(AgentDefinition? definition, string? backendRef, CollabLaunchEvidence? launchEvidence = null)
    {
        var effectiveBackendRef = launchEvidence?.BackendRef ?? backendRef;
        var isProvider = AgentBackendRefs.TryParseProvider(effectiveBackendRef, out var providerId);
        var isTunnel = AgentBackendRefs.TryParseTunnel(effectiveBackendRef, out _);
        var isManagedOrTunnel = isProvider
            || isTunnel
            || (!string.IsNullOrWhiteSpace(effectiveBackendRef)
                && !effectiveBackendRef.StartsWith("account:", StringComparison.OrdinalIgnoreCase));
        var kind = isManagedOrTunnel
            ? "provider"
            : !string.IsNullOrWhiteSpace(effectiveBackendRef) && effectiveBackendRef.StartsWith("account:", StringComparison.OrdinalIgnoreCase)
                ? "native_account"
                : definition is not null ? "native_account" : "unknown";

        if (launchEvidence is not null)
        {
            if (!string.IsNullOrWhiteSpace(launchEvidence.ModelVendor))
            {
                return new CollabVendorEvidence(
                    NormalizeModelVendor(launchEvidence.ModelVendor),
                    string.IsNullOrWhiteSpace(launchEvidence.ModelVendorSource) ? "launch_evidence" : launchEvidence.ModelVendorSource,
                    kind);
            }

            // When a live desktop bridge reports a managed provider ref without duplicating provider metadata,
            // resolve the explicit provider record's vendor before declaring unknown.
            if (isProvider && !string.IsNullOrWhiteSpace(providerId))
            {
                var liveProvider = _modelProviders?.Find(providerId);
                var liveProviderVendor = NormalizeModelVendor(liveProvider?.ModelVendor);
                return new CollabVendorEvidence(
                    liveProviderVendor,
                    liveProviderVendor is null ? "unknown" : "managed_provider_metadata",
                    "provider");
            }

            // Live launch evidence explicitly reported unknown vendor (e.g. tunnel or managed provider without vendor metadata).
            if (isManagedOrTunnel || string.Equals(launchEvidence.ModelVendorSource, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                return new CollabVendorEvidence(null, "unknown", kind);
            }
        }

        if (isProvider && !string.IsNullOrWhiteSpace(providerId))
        {
            var provider = _modelProviders?.Find(providerId);
            var vendor = NormalizeModelVendor(provider?.ModelVendor);
            return new CollabVendorEvidence(vendor, vendor is null ? "unknown" : "managed_provider_metadata", "provider");
        }

        if (isManagedOrTunnel)
        {
            return new CollabVendorEvidence(null, "unknown", "provider");
        }

        if (definition is not null)
        {
            var vendor = NormalizeModelVendor(definition.ModelVendor);
            return new CollabVendorEvidence(vendor, vendor is null ? "unknown" : "agent_catalog", kind);
        }

        return new CollabVendorEvidence(null, "unknown", "unknown");
    }

    private static string? NormalizeModelVendor(string? raw)
    {
        var trimmed = raw?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string SnapshotError(string errorKind, string message) =>
        new JsonObject
        {
            ["error"] = errorKind,
            ["message"] = message,
        }.ToJsonString(CollabMcpServer.WireJsonOptions);

    private static string IndependentJudgeError(string message, JsonObject? receipt = null)
    {
        var obj = new JsonObject
        {
            ["error"] = "independent_judge_unavailable",
            ["message"] = message,
        };
        if (receipt is not null)
        {
            obj["independent_judge"] = receipt;
        }

        return obj.ToJsonString(CollabMcpServer.WireJsonOptions);
    }

    private static string? ResolveDirectoryIdentity(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return RealPath.Resolve(Path.GetFullPath(path)).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static JsonObject BuildPrepareSourceSnapshotSchema() => new()
    {
        ["name"] = "prepare_source_snapshot",
        ["description"] = "Pin the caller's current local git source state (HEAD, staged/unstaged patches, and unignored untracked files) for verified isolated delegation.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["include_uncommitted"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "Include tracked dirty bytes and unignored untracked regular files in addition to HEAD. Default true.",
                },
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

    private static JsonObject BuildReleaseSourceSnapshotSchema()
    {
        var req = new JsonArray();
        req.Add((JsonNode)"snapshot_id");
        return new JsonObject
        {
            ["name"] = "release_source_snapshot",
            ["description"] = "Retire a source snapshot owned by this caller when no further delegates need it.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["snapshot_id"] = new JsonObject { ["type"] = "string", ["description"] = "Snapshot id returned by prepare_source_snapshot." },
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

    private static JsonObject BuildReadDelegatedArtifactSchema()
    {
        var req = new JsonArray();
        req.Add((JsonNode)"task_id");
        req.Add((JsonNode)"path");
        return new JsonObject
        {
            ["name"] = "read_delegated_artifact",
            ["description"] = "Read verified bounded exact bytes of an artifact produced inside a delegated task's isolated workspace, with sha256 proof.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["task_id"] = new JsonObject { ["type"] = "string", ["description"] = "Task id delegated by this caller." },
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative path inside the delegate workspace (no '..', '.git', symlinks, or absolute paths)." },
                    ["max_bytes"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional byte limit (default 65536, max 262144)." },
                },
                ["required"] = req,
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = true,
                ["idempotentHint"] = true,
                ["destructiveHint"] = false,
                ["openWorldHint"] = false,
            },
        };
    }
}
