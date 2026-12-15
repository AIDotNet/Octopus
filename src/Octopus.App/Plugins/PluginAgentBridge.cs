using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Skills;
using Octopus.Runtime.Activity;

namespace Octopus.App.Plugins;

/// <summary>One <c>@mention</c> suggestion returned by a plugin context provider (<c>contributes.contextProviders</c>).</summary>
public sealed record PluginContextSuggestion(
    string ProviderId,
    string Trigger,
    string ItemId,
    string Label,
    string? Detail,
    string? Badge,
    string PluginName);

/// <summary>Result of evaluating all enabled plugins' tool approval hooks (<c>contributes.approvalHooks</c>).</summary>
public sealed record PluginApprovalVerdict(
    string? Decision,
    string? Reason,
    string? PluginName)
{
    public static readonly PluginApprovalVerdict None = new(null, null, null);
    public bool IsDeny => string.Equals(Decision, "deny", StringComparison.OrdinalIgnoreCase);
    public bool IsAsk => string.Equals(Decision, "ask", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Bridges agent sessions, <c>@mention</c> context providers, tool-approval guardrails, and plugin-bundled skills
/// between the Octopus host and enabled plugins.
/// </summary>
public sealed class PluginAgentBridge
{
    private static readonly TimeSpan ContextQueryTimeout = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ContextResolveTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ApprovalHookTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ToolMiddlewareTimeout = TimeSpan.FromMilliseconds(300);
    public const int MaxToolMiddlewaresPerPlugin = 4;
    public const int ToolMiddlewareCircuitBreakerLimit = 3;
    private const int MaxTrackedRemoteSessions = 512;

    private sealed class RemoteSessionTracker
    {
        public string? ProjectId;
        public string AgentId = "";
        public bool StartedNotified;
        public bool EndedNotified;
        public bool IsTurnActive;
        public string? ActiveTurnId;
        public DateTimeOffset? TurnStartedAt;
        public DateTimeOffset? LastCompletedAt;
        public bool ExpectingItemCompletedSync;
        public string? LastState;
        public string? LastStatusDetail;
        public bool LastIsWaitingApproval;
        public string? LastModelId;
    }

    private readonly PluginManager _manager;
    private readonly IProjectService? _projects;
    private readonly ITabContentRegistry? _tabs;
    private readonly TimeProvider _time;
    private readonly Lock _remoteGate = new();
    private readonly Dictionary<string, RemoteSessionTracker> _remoteSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string PluginId, string MiddlewareId), ToolMiddlewareEntry> _toolMiddlewares = new();

    public PluginAgentBridge(
        PluginManager manager,
        IProjectService? projects = null,
        ITabContentRegistry? tabs = null,
        RemoteProjects? remoteProjects = null,
        IItemActivityService? activity = null,
        TimeProvider? time = null)
    {
        _manager = manager;
        _projects = projects;
        _tabs = tabs;
        _time = time ?? TimeProvider.System;
        if (projects is not null)
        {
            SeedExistingRemoteItems(projects, activity);
        }
        if (remoteProjects is not null)
        {
            remoteProjects.RemoteItemObserved += ReportRemoteItemState;
            remoteProjects.RemoteItemEnded += ReportRemoteSessionEnded;
        }
    }

    /// <summary>Optional lifecycle event coordinator wired at startup for privacy-minimal remote transitions.</summary>
    public IAgentLifecycleEventService? LifecycleEvents { get; set; }

    /// <summary>Raised when an ACP agent session connects/starts.</summary>
    public event EventHandler<JsonObject>? SessionStarted;
    /// <summary>Raised when an ACP agent session closes/disposes.</summary>
    public event EventHandler<JsonObject>? SessionEnded;
    /// <summary>Raised when an ACP agent session changes state, workflow phase, or pending approval status.</summary>
    public event EventHandler<JsonObject>? SessionStateChanged;
    /// <summary>Raised when a prompt turn starts in an agent session.</summary>
    public event EventHandler<JsonObject>? TurnStarted;
    /// <summary>Raised when a prompt turn completes or is cancelled.</summary>
    public event EventHandler<JsonObject>? TurnFinished;
    /// <summary>Raised when a tool call is observed in an agent session.</summary>
    public event EventHandler<JsonObject>? ToolCalled;

    // ---------------------------------------------------------------- session lifecycle notifications

    public void NotifySessionStarted(string itemId, string agentId, string agentName, string? title, string? workingDirectory) =>
        SessionStarted?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["agentName"] = agentName,
            ["title"] = title,
            ["workingDirectory"] = workingDirectory,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifySessionEnded(string itemId, string agentId, string? reason = null) =>
        SessionEnded?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["reason"] = reason,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifySessionStateChanged(
        string itemId,
        string agentId,
        string state,
        string? phase = null,
        string? statusDetail = null,
        string? activeTool = null,
        bool isWaitingApproval = false) =>
        SessionStateChanged?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["state"] = state,
            ["phase"] = phase,
            ["statusDetail"] = statusDetail,
            ["activeTool"] = activeTool,
            ["isWaitingApproval"] = isWaitingApproval,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifyTurnStarted(string itemId, string agentId, string? modelId) =>
        TurnStarted?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["modelId"] = modelId,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifyTurnFinished(string itemId, string agentId, string? stopReason, bool cancelled, double durationSeconds, long totalTokens, string? error = null) =>
        TurnFinished?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["stopReason"] = stopReason,
            ["cancelled"] = cancelled,
            ["durationSeconds"] = Math.Round(durationSeconds, 2),
            ["totalTokens"] = totalTokens,
            ["error"] = error,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    public void NotifyToolCalled(string itemId, string agentId, string toolName, string? toolKind, string? status)
    {
        ToolCalled?.Invoke(this, new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["toolName"] = toolName,
            ["toolKind"] = toolKind,
            ["status"] = status,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
        });

        if (!_toolMiddlewares.IsEmpty && status is not null
            && (status.Equals("completed", StringComparison.OrdinalIgnoreCase)
                || status.Equals("done", StringComparison.OrdinalIgnoreCase)
                || status.Equals("failed", StringComparison.OrdinalIgnoreCase)
                || status.Equals("error", StringComparison.OrdinalIgnoreCase)))
        {
            var succeeded = !status.Equals("failed", StringComparison.OrdinalIgnoreCase) && !status.Equals("error", StringComparison.OrdinalIgnoreCase);
            var projectPath = _projects?.FindProjectOf(itemId)?.Path;
            _ = NotifyToolAfterAsync(itemId, agentId, projectPath, toolName, toolKind, succeeded);
        }
    }

    // ---------------------------------------------------------------- remote session lifecycle tracking

    private void SeedExistingRemoteItems(IProjectService projects, IItemActivityService? activity)
    {
        var now = _time.GetUtcNow();
        lock (_remoteGate)
        {
            foreach (var project in projects.Projects)
            {
                foreach (var item in project.Items)
                {
                    if (item.Kind != ProjectItemKind.Agent || string.IsNullOrWhiteSpace(item.AgentId)) continue;
                    if (!ExecutionTargets.For(project, item).IsRemote) continue;
                    var currentActivity = activity?.Of(item.Id) ?? ItemActivity.Idle;
                    var isTurnActive = currentActivity is ItemActivity.Working or ItemActivity.Waiting;
                    _remoteSessions[item.Id] = new RemoteSessionTracker
                    {
                        ProjectId = project.Id,
                        AgentId = item.AgentId,
                        StartedNotified = true,
                        IsTurnActive = isTurnActive,
                        ActiveTurnId = isTurnActive ? Guid.NewGuid().ToString("N") : null,
                        TurnStartedAt = isTurnActive ? now : null,
                        LastCompletedAt = item.LastCompletedAt,
                        LastState = MapRemoteActivityToState(currentActivity),
                        LastIsWaitingApproval = currentActivity == ItemActivity.Waiting,
                        LastModelId = item.Launch?.Model,
                    };
                }
            }
        }
    }

    /// <summary>
    /// Updates remote session lifecycle state from a host-level mirrored item sync or <c>item/changed</c> push.
    /// Works even when no local <see cref="RemoteAgentGuiTabViewModel"/> is open, and deduplicates with live GUI updates.
    /// </summary>
    public void ReportRemoteItemState(RemoteItemObservedEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.ItemId) || string.IsNullOrWhiteSpace(e.AgentId)) return;

        var lifecycle = LifecycleEvents;
        var resolvedProjectId = lifecycle is not null ? ResolveProjectId(e.ItemId) : null;
        List<Action>? notifications = null;
        var now = _time.GetUtcNow();
        var nextState = MapRemoteActivityToState(e.Activity);
        var nextIsTurnActive = e.Activity is ItemActivity.Working or ItemActivity.Waiting;
        var nextIsWaiting = e.Activity == ItemActivity.Waiting;

        lock (_remoteGate)
        {
            var isFirstObservation = !_remoteSessions.TryGetValue(e.ItemId, out var tracker);
            if (isFirstObservation)
            {
                PruneEndedRemoteSessionsLocked();
                tracker = new RemoteSessionTracker();
                _remoteSessions[e.ItemId] = tracker;
            }
            if (tracker!.EndedNotified)
            {
                tracker.EndedNotified = false;
            }
            if (!string.IsNullOrEmpty(resolvedProjectId))
            {
                tracker.ProjectId = resolvedProjectId;
            }
            tracker.AgentId = e.AgentId;
            if (!string.IsNullOrWhiteSpace(e.ModelId))
            {
                tracker.LastModelId = e.ModelId;
            }
            var projectId = tracker.ProjectId;
            var agentId = tracker.AgentId;
            var wasTurnActive = tracker.IsTurnActive;
            var wasWaiting = tracker.LastIsWaitingApproval;

            // Initial non-live sync of an idle item establishes its baseline without replaying historical turns.
            if (isFirstObservation && !e.IsLiveUpdate && !nextIsTurnActive)
            {
                tracker.LastState = nextState;
                tracker.LastIsWaitingApproval = nextIsWaiting;
                tracker.LastCompletedAt = e.LastCompletedAt;
                if (e.IsNewMirror && !tracker.StartedNotified)
                {
                    tracker.StartedNotified = true;
                    var agentName = string.IsNullOrWhiteSpace(e.Title) ? agentId : e.Title!;
                    (notifications ??= []).Add(() => NotifySessionStarted(e.ItemId, agentId, agentName, e.Title, e.WorkingDirectory));
                }
            }
            else
            {
                if (!tracker.StartedNotified)
                {
                    tracker.StartedNotified = true;
                    var agentName = string.IsNullOrWhiteSpace(e.Title) ? agentId : e.Title!;
                    (notifications ??= []).Add(() => NotifySessionStarted(e.ItemId, agentId, agentName, e.Title, e.WorkingDirectory));
                }

                if (!string.Equals(tracker.LastState, nextState, StringComparison.Ordinal) || tracker.LastIsWaitingApproval != nextIsWaiting)
                {
                    tracker.LastState = nextState;
                    tracker.LastIsWaitingApproval = nextIsWaiting;
                    var statusDetail = tracker.LastStatusDetail;
                    (notifications ??= []).Add(() => NotifySessionStateChanged(
                        e.ItemId,
                        agentId,
                        nextState,
                        phase: null,
                        statusDetail: statusDetail,
                        activeTool: null,
                        isWaitingApproval: nextIsWaiting));
                }

                if (!wasTurnActive && nextIsTurnActive)
                {
                    tracker.IsTurnActive = true;
                    var turnId = Guid.NewGuid().ToString("N");
                    tracker.ActiveTurnId = turnId;
                    tracker.TurnStartedAt = now;
                    tracker.ExpectingItemCompletedSync = false;
                    var modelId = tracker.LastModelId;
                    (notifications ??= []).Add(() => NotifyTurnStarted(e.ItemId, agentId, modelId));
                    if (lifecycle is not null)
                    {
                        (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                            lifecycle,
                            projectId,
                            e.ItemId,
                            agentId,
                            AgentLifecycleEventKind.TurnStarted,
                            turnId: turnId,
                            occurredAt: now));
                        if (nextIsWaiting)
                        {
                            (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                                lifecycle,
                                projectId,
                                e.ItemId,
                                agentId,
                                AgentLifecycleEventKind.TurnWaiting,
                                turnId: turnId,
                                waitReason: AgentWaitReason.Unspecified,
                                occurredAt: now));
                        }
                    }
                }
                else if (wasTurnActive && nextIsTurnActive)
                {
                    tracker.ActiveTurnId ??= Guid.NewGuid().ToString("N");
                    var turnId = tracker.ActiveTurnId;
                    if (lifecycle is not null && !wasWaiting && nextIsWaiting)
                    {
                        (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                            lifecycle,
                            projectId,
                            e.ItemId,
                            agentId,
                            AgentLifecycleEventKind.TurnWaiting,
                            turnId: turnId,
                            waitReason: AgentWaitReason.Unspecified,
                            occurredAt: now));
                    }
                    else if (lifecycle is not null && wasWaiting && !nextIsWaiting)
                    {
                        (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                            lifecycle,
                            projectId,
                            e.ItemId,
                            agentId,
                            AgentLifecycleEventKind.TurnResumed,
                            turnId: turnId,
                            occurredAt: now));
                    }
                }
                else if (wasTurnActive && !nextIsTurnActive)
                {
                    tracker.IsTurnActive = false;
                    tracker.ExpectingItemCompletedSync = false;
                    var finishedTurnId = tracker.ActiveTurnId;
                    tracker.ActiveTurnId = null;
                    var duration = tracker.TurnStartedAt is { } started ? Math.Max(0, (now - started).TotalSeconds) : 0;
                    tracker.TurnStartedAt = null;
                    if (e.LastCompletedAt is { } completedAt)
                    {
                        tracker.LastCompletedAt = completedAt;
                    }
                    var (stopReason, cancelled) = ResolveRemoteStopReason(e.LastOutcome, e.Activity);
                    (notifications ??= []).Add(() => NotifyTurnFinished(e.ItemId, agentId, stopReason, cancelled, duration, totalTokens: 0, error: null));
                    if (lifecycle is not null)
                    {
                        (notifications ??= []).Add(() => RecordRemoteTurnFinishedLifecycleEvent(
                            lifecycle,
                            projectId,
                            e.ItemId,
                            agentId,
                            finishedTurnId,
                            stopReason,
                            cancelled,
                            now));
                    }
                }
                else if (!wasTurnActive
                    && !nextIsTurnActive
                    && e.LastCompletedAt is { } completedAt
                    && (tracker.LastCompletedAt is null || completedAt > tracker.LastCompletedAt.Value))
                {
                    tracker.LastCompletedAt = completedAt;
                    if (tracker.ExpectingItemCompletedSync)
                    {
                        tracker.ExpectingItemCompletedSync = false;
                    }
                    else
                    {
                        var (stopReason, cancelled) = ResolveRemoteStopReason(e.LastOutcome, e.Activity);
                        (notifications ??= []).Add(() => NotifyTurnFinished(e.ItemId, agentId, stopReason, cancelled, durationSeconds: 0, totalTokens: 0, error: null));
                        if (lifecycle is not null)
                        {
                            (notifications ??= []).Add(() => RecordRemoteTurnFinishedLifecycleEvent(
                                lifecycle,
                                projectId,
                                e.ItemId,
                                agentId,
                                turnId: null,
                                stopReason,
                                cancelled,
                                now));
                        }
                    }
                }
            }
        }

        EmitNotifications(notifications);
    }

    /// <summary>
    /// Updates remote session lifecycle state from an attached <see cref="RemoteAgentGuiTabViewModel"/>.
    /// Deduplicates with <see cref="ReportRemoteItemState"/> so plugins receive each turn transition once.
    /// </summary>
    public void ReportRemoteGuiState(
        string itemId,
        string agentId,
        string agentName,
        string? title,
        string? workingDirectory,
        AgentGuiState state,
        string? statusDetail,
        string? errorText,
        string? modelId,
        bool cancelRequested = false)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        var lifecycle = LifecycleEvents;
        var resolvedProjectId = lifecycle is not null ? ResolveProjectId(itemId) : null;
        List<Action>? notifications = null;
        var now = _time.GetUtcNow();
        var nextState = state.ToString().ToLowerInvariant();
        var nextIsTurnActive = state is AgentGuiState.Working or AgentGuiState.Waiting;
        var nextIsWaiting = state == AgentGuiState.Waiting;

        lock (_remoteGate)
        {
            if (!_remoteSessions.TryGetValue(itemId, out var tracker))
            {
                PruneEndedRemoteSessionsLocked();
                tracker = new RemoteSessionTracker();
                _remoteSessions[itemId] = tracker;
            }
            if (tracker.EndedNotified)
            {
                tracker.EndedNotified = false;
            }
            if (!string.IsNullOrEmpty(resolvedProjectId))
            {
                tracker.ProjectId = resolvedProjectId;
            }
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                tracker.AgentId = agentId;
            }
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                tracker.LastModelId = modelId;
            }
            var projectId = tracker.ProjectId;
            var effectiveAgentId = tracker.AgentId;
            var wasTurnActive = tracker.IsTurnActive;
            var wasWaiting = tracker.LastIsWaitingApproval;

            if (!tracker.StartedNotified && state != AgentGuiState.Connecting)
            {
                tracker.StartedNotified = true;
                var effectiveName = string.IsNullOrWhiteSpace(agentName) ? effectiveAgentId : agentName;
                (notifications ??= []).Add(() => NotifySessionStarted(itemId, effectiveAgentId, effectiveName, title, workingDirectory));
            }

            if (!string.Equals(tracker.LastState, nextState, StringComparison.Ordinal)
                || !string.Equals(tracker.LastStatusDetail, statusDetail, StringComparison.Ordinal)
                || tracker.LastIsWaitingApproval != nextIsWaiting)
            {
                tracker.LastState = nextState;
                tracker.LastStatusDetail = statusDetail;
                tracker.LastIsWaitingApproval = nextIsWaiting;
                (notifications ??= []).Add(() => NotifySessionStateChanged(
                    itemId,
                    effectiveAgentId,
                    nextState,
                    phase: null,
                    statusDetail: statusDetail,
                    activeTool: null,
                    isWaitingApproval: nextIsWaiting));
            }

            if (!wasTurnActive && nextIsTurnActive)
            {
                tracker.IsTurnActive = true;
                var turnId = Guid.NewGuid().ToString("N");
                tracker.ActiveTurnId = turnId;
                tracker.TurnStartedAt = now;
                tracker.ExpectingItemCompletedSync = false;
                var activeModelId = tracker.LastModelId;
                (notifications ??= []).Add(() => NotifyTurnStarted(itemId, effectiveAgentId, activeModelId));
                if (lifecycle is not null)
                {
                    (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                        lifecycle,
                        projectId,
                        itemId,
                        effectiveAgentId,
                        AgentLifecycleEventKind.TurnStarted,
                        turnId: turnId,
                        occurredAt: now));
                    if (nextIsWaiting)
                    {
                        (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                            lifecycle,
                            projectId,
                            itemId,
                            effectiveAgentId,
                            AgentLifecycleEventKind.TurnWaiting,
                            turnId: turnId,
                            waitReason: AgentWaitReason.Unspecified,
                            occurredAt: now));
                    }
                }
            }
            else if (wasTurnActive && nextIsTurnActive)
            {
                tracker.ActiveTurnId ??= Guid.NewGuid().ToString("N");
                var turnId = tracker.ActiveTurnId;
                if (lifecycle is not null && !wasWaiting && nextIsWaiting)
                {
                    (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                        lifecycle,
                        projectId,
                        itemId,
                        effectiveAgentId,
                        AgentLifecycleEventKind.TurnWaiting,
                        turnId: turnId,
                        waitReason: AgentWaitReason.Unspecified,
                        occurredAt: now));
                }
                else if (lifecycle is not null && wasWaiting && !nextIsWaiting)
                {
                    (notifications ??= []).Add(() => RecordRemoteLifecycleEvent(
                        lifecycle,
                        projectId,
                        itemId,
                        effectiveAgentId,
                        AgentLifecycleEventKind.TurnResumed,
                        turnId: turnId,
                        occurredAt: now));
                }
            }
            else if (wasTurnActive && state is AgentGuiState.Ready or AgentGuiState.Error)
            {
                tracker.IsTurnActive = false;
                tracker.ExpectingItemCompletedSync = true;
                var finishedTurnId = tracker.ActiveTurnId;
                tracker.ActiveTurnId = null;
                var duration = tracker.TurnStartedAt is { } started ? Math.Max(0, (now - started).TotalSeconds) : 0;
                tracker.TurnStartedAt = null;
                var (stopReason, cancelled, error) = state == AgentGuiState.Error
                    ? ("error", false, errorText)
                    : cancelRequested
                        ? ("cancelled", true, null)
                        : ("end_turn", false, null);
                (notifications ??= []).Add(() => NotifyTurnFinished(itemId, effectiveAgentId, stopReason, cancelled, duration, totalTokens: 0, error: error));
                if (lifecycle is not null)
                {
                    (notifications ??= []).Add(() => RecordRemoteTurnFinishedLifecycleEvent(
                        lifecycle,
                        projectId,
                        itemId,
                        effectiveAgentId,
                        finishedTurnId,
                        stopReason,
                        cancelled,
                        now));
                }
            }
        }

        EmitNotifications(notifications);
    }

    /// <summary>Reports that a mirrored remote agent session has ended; emits <see cref="SessionEnded"/> at most once per item.</summary>
    public void ReportRemoteSessionEnded(string itemId, string agentId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        var lifecycle = LifecycleEvents;
        var resolvedProjectId = lifecycle is not null ? ResolveProjectId(itemId) : null;
        var now = _time.GetUtcNow();
        string? effectiveAgentId = null;
        string? projectId = null;
        lock (_remoteGate)
        {
            if (!_remoteSessions.TryGetValue(itemId, out var tracker))
            {
                PruneEndedRemoteSessionsLocked();
                tracker = new RemoteSessionTracker { AgentId = agentId };
                _remoteSessions[itemId] = tracker;
            }
            if (tracker.EndedNotified) return;
            tracker.EndedNotified = true;
            tracker.IsTurnActive = false;
            tracker.ActiveTurnId = null;
            tracker.TurnStartedAt = null;
            tracker.ExpectingItemCompletedSync = false;
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                tracker.AgentId = agentId;
            }
            if (!string.IsNullOrEmpty(resolvedProjectId))
            {
                tracker.ProjectId = resolvedProjectId;
            }
            effectiveAgentId = tracker.AgentId;
            projectId = tracker.ProjectId;
        }

        var finalAgentId = effectiveAgentId ?? agentId;
        NotifySessionEnded(itemId, finalAgentId, reason);
        RecordRemoteLifecycleEvent(
            lifecycle,
            projectId,
            itemId,
            finalAgentId,
            AgentLifecycleEventKind.SessionEnded,
            occurredAt: now);
    }

    private string? ResolveProjectId(string itemId)
    {
        var projects = _projects;
        if (projects is null)
        {
            try
            {
                projects = Composition.AppHost.Services.GetService(typeof(IProjectService)) as IProjectService;
            }
            catch (Exception)
            {
                return null;
            }
        }
        return projects?.FindProjectOf(itemId)?.Id;
    }

    private static void RecordRemoteLifecycleEvent(
        IAgentLifecycleEventService? lifecycle,
        string? projectId,
        string sessionId,
        string agentId,
        string kind,
        string? turnId = null,
        string? waitReason = null,
        string? failureKind = null,
        DateTimeOffset? occurredAt = null)
    {
        if (lifecycle is null || string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(sessionId)) return;
        lifecycle.Record(new AgentLifecycleEventInput(
            ProjectId: projectId,
            SessionId: sessionId,
            AgentId: string.IsNullOrWhiteSpace(agentId) ? "unknown" : agentId,
            Surface: AgentLifecycleSurface.Remote,
            Kind: kind,
            TurnId: turnId,
            WaitReason: waitReason,
            FailureKind: failureKind,
            OccurredAt: occurredAt));
    }

    private static void RecordRemoteTurnFinishedLifecycleEvent(
        IAgentLifecycleEventService? lifecycle,
        string? projectId,
        string sessionId,
        string agentId,
        string? turnId,
        string stopReason,
        bool cancelled,
        DateTimeOffset occurredAt)
    {
        if (string.Equals(stopReason, "error", StringComparison.OrdinalIgnoreCase))
        {
            RecordRemoteLifecycleEvent(
                lifecycle,
                projectId,
                sessionId,
                agentId,
                AgentLifecycleEventKind.TurnFailed,
                turnId: turnId,
                failureKind: AgentLifecycleFailureKind.AgentError,
                occurredAt: occurredAt);
        }
        else if (cancelled)
        {
            RecordRemoteLifecycleEvent(
                lifecycle,
                projectId,
                sessionId,
                agentId,
                AgentLifecycleEventKind.TurnCancelled,
                turnId: turnId,
                occurredAt: occurredAt);
        }
        else
        {
            RecordRemoteLifecycleEvent(
                lifecycle,
                projectId,
                sessionId,
                agentId,
                AgentLifecycleEventKind.TurnCompleted,
                turnId: turnId,
                occurredAt: occurredAt);
        }
    }

    private void PruneEndedRemoteSessionsLocked()
    {
        if (_remoteSessions.Count < MaxTrackedRemoteSessions) return;
        foreach (var staleId in _remoteSessions.Where(static kv => kv.Value.EndedNotified).Select(static kv => kv.Key).ToList())
        {
            _remoteSessions.Remove(staleId);
        }
    }

    private static string MapRemoteActivityToState(ItemActivity activity) => activity switch
    {
        ItemActivity.Working => "working",
        ItemActivity.Waiting => "waiting",
        ItemActivity.Error => "error",
        _ => "ready",
    };

    private static (string StopReason, bool Cancelled) ResolveRemoteStopReason(SessionOutcome? outcome, ItemActivity activity) => outcome switch
    {
        SessionOutcome.Cancelled => ("cancelled", true),
        SessionOutcome.Error => ("error", false),
        _ when activity == ItemActivity.Error => ("error", false),
        _ => ("end_turn", false),
    };

    private static void EmitNotifications(List<Action>? notifications)
    {
        if (notifications is null) return;
        foreach (var notify in notifications) notify();
    }

    // ---------------------------------------------------------------- session listing & control

    public JsonArray ListSessionsJson()
    {
        var arr = new JsonArray();
        if (_tabs is null) return arr;

        var activeItemId = _projects?.Current?.ActiveItemId;
        foreach (var vm in _tabs.GetOpenAgentGuis())
        {
            var itemId = ((ICollabSessionBridge)vm).ItemId;
            JsonNode node;
            try
            {
                node = SessionJson(vm, string.Equals(itemId, activeItemId, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                // One broken session must not blank the whole dashboard: show it with whatever is safe to read.
                node = new JsonObject
                {
                    ["itemId"] = itemId,
                    ["agentId"] = vm.AgentId,
                    ["agentName"] = vm.AgentName,
                    ["title"] = vm.AgentName,
                    ["state"] = "error",
                    ["statusDetail"] = ex.Message,
                };
            }
            arr.Add(node);
        }
        return arr;
    }

    public JsonObject? ActiveSessionJson()
    {
        if (_tabs is null || _projects?.Current?.ActiveItemId is not { Length: > 0 } activeId) return null;
        var vm = _tabs.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, activeId, StringComparison.Ordinal));
        return vm is null ? null : SessionJson(vm, isActive: true);
    }

    public async Task<bool> SendPromptAsync(string itemId, string prompt, CancellationToken ct = default)
    {
        if (_tabs is null || string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(prompt)) return false;
        var vm = _tabs.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, itemId, StringComparison.Ordinal));
        if (vm is not ICollabSessionBridge bridge) return false;
        var effectivePrompt = prompt;
        if (PluginComposerService.Current is { } composer)
        {
            var project = _projects?.FindProjectOf(itemId);
            var outcome = await composer.EvaluateWillSendPromptAsync(itemId, vm.AgentId, project?.Id, project?.Path, prompt, ct).ConfigureAwait(false);
            if (outcome.Cancelled) return false;
            effectivePrompt = outcome.Prompt;
        }
        return await bridge.DeliverCollabPromptAsync(effectivePrompt, cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<bool> CancelSessionAsync(string itemId)
    {
        if (_tabs is null || string.IsNullOrWhiteSpace(itemId)) return false;
        var vm = _tabs.GetOpenAgentGuis().FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, itemId, StringComparison.Ordinal));
        if (vm is not ICollabSessionBridge bridge) return false;
        await bridge.CancelActiveTurnAsync().ConfigureAwait(false);
        return true;
    }

    public JsonObject AppendDraft(
        string? itemId,
        string targetPolicy,
        string? text,
        IReadOnlyList<AcpPromptAttachment> attachments,
        bool focus)
    {
        if (_tabs is null)
        {
            throw new PluginApiException("Unavailable", "Agent tabs are not available.");
        }

        var openGuis = _tabs.GetOpenAgentGuis();
        var needsImages = attachments.Any(static a => a.Kind == "image");
        AgentGuiTabViewModel? target = null;

        if (!string.IsNullOrWhiteSpace(itemId))
        {
            target = openGuis.FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, itemId, StringComparison.Ordinal))
                ?? throw new PluginApiException("NotFound", $"Agent session \"{itemId}\" is not an open local GUI session.");
        }
        else if (string.Equals(targetPolicy, "mostRecent", StringComparison.Ordinal))
        {
            var localGuis = openGuis.Where(static v => v.SupportsPluginDraft).ToList();
            if (localGuis.Count == 0)
            {
                throw new PluginApiException("NotFound", "No open local GUI agent session is available to receive the draft.");
            }

            var activeId = _projects?.Current?.ActiveItemId;
            var eligible = needsImages
                ? localGuis.Where(static v => v.Composer.SupportsImageAttachments).ToList()
                : localGuis;
            if (eligible.Count == 0)
            {
                throw new PluginApiException("Unsupported", "No open local GUI agent session supports image attachments.");
            }

            target = (!string.IsNullOrEmpty(activeId)
                    ? eligible.FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, activeId, StringComparison.Ordinal))
                    : null)
                ?? eligible.OrderByDescending(static v => v.LastInteractionAt).First();
        }
        else
        {
            var activeId = _projects?.Current?.ActiveItemId;
            if (!string.IsNullOrEmpty(activeId))
            {
                target = openGuis.FirstOrDefault(v => string.Equals(((ICollabSessionBridge)v).ItemId, activeId, StringComparison.Ordinal));
            }
            if (target is null)
            {
                throw new PluginApiException("NotFound", "The active tab is not an open local GUI agent session.");
            }
        }

        var (ok, errorCode, errorMessage, attachmentIds) = target.TryAppendPluginDraft(text, attachments);
        if (!ok)
        {
            throw new PluginApiException(errorCode ?? "InvalidArgument", errorMessage ?? "Could not append to the target draft.");
        }

        var targetItemId = ((ICollabSessionBridge)target).ItemId;
        if (focus)
        {
            _projects?.ActivateItem(targetItemId);
        }

        var idArray = new JsonArray();
        foreach (var id in attachmentIds) idArray.Add((JsonNode)JsonValue.Create(id));
        return new JsonObject
        {
            ["itemId"] = targetItemId,
            ["attachmentIds"] = idArray,
            ["preservedExistingDraft"] = true,
        };
    }

    private static JsonObject SessionJson(AgentGuiTabViewModel vm, bool isActive)
    {
        var bridge = (ICollabSessionBridge)vm;
        var workflowTotal = vm.WorkflowTasks.Count;
        var workflowDone = workflowTotal == 0 ? 0 : vm.WorkflowTasks.Count(static t => t.IsCompleted);
        var subagentCount = vm.Subagents.Count;
        var runningSubagents = subagentCount == 0 ? 0 : vm.Subagents.Count(static s => s.IsRunning);
        var shellCount = vm.BackgroundShells.Count;
        var runningShells = shellCount == 0 ? 0 : vm.BackgroundShells.Count(static s => s.IsRunning);
        return new JsonObject
        {
            ["itemId"] = bridge.ItemId,
            ["agentId"] = vm.AgentId,
            ["agentName"] = vm.AgentName,
            ["title"] = bridge.DisplayTitle,
            ["state"] = vm.State.ToString().ToLowerInvariant(),
            ["workingDirectory"] = vm.WorkingDirectory,
            ["isActive"] = isActive,
            ["isTurnActive"] = vm.IsTurnActive,
            ["supportsImageAttachments"] = vm.Composer.SupportsImageAttachments,
            ["supportsDraft"] = vm.SupportsPluginDraft,
            ["lastActiveAt"] = vm.LastInteractionAt.ToUnixTimeMilliseconds(),
            ["projectId"] = vm.DashboardProjectId,
            ["projectName"] = vm.DashboardProjectName,
            ["branch"] = vm.DashboardBranch,
            ["modelId"] = vm.DashboardModelId,
            ["phase"] = vm.CurrentPhase.ToString().ToLowerInvariant(),
            ["phaseLabel"] = vm.CurrentPhaseLabel,
            ["statusDetail"] = vm.StatusDetail,
            ["turnStartedAt"] = vm.DashboardTurnStartedAt?.ToUnixTimeMilliseconds(),
            ["turnCount"] = vm.SessionTurnCount,
            ["durationMs"] = vm.SessionDurationMs,
            ["activeTool"] = vm.DashboardActiveTool,
            ["toolCalls"] = vm.SessionToolCalls,
            ["failedToolCalls"] = vm.SessionFailedToolCalls,
            ["workflowDone"] = workflowDone,
            ["workflowTotal"] = workflowTotal,
            ["activeWorkflowTask"] = vm.ActiveWorkflowTaskTitle,
            ["subagentCount"] = subagentCount,
            ["runningSubagentCount"] = runningSubagents,
            ["backgroundShellCount"] = shellCount,
            ["runningBackgroundShellCount"] = runningShells,
            ["collabTaskId"] = vm.DashboardCollabTaskId,
            ["collabThreadId"] = vm.DashboardCollabThreadId,
            ["hasCollabTopology"] = vm.HasCollabTopology,
            ["bubbledApprovalCount"] = vm.BubbledApprovals.Count,
            ["pendingApproval"] = vm.DashboardPendingApprovalJson(),
            ["totalTokens"] = vm.SessionTotalTokens,
            ["estimatedCostUsd"] = vm.SessionCostUsd,
            ["contextUsed"] = vm.ContextUsed,
            ["contextSize"] = vm.ContextSize,
        };
    }

    // ---------------------------------------------------------------- @mention context providers

    public IReadOnlyList<(PluginHost Host, ContextProviderContribution Provider)> GetContextProviders()
    {
        var list = new List<(PluginHost, ContextProviderContribution)>();
        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("agents.context")) continue;
            foreach (var p in host.Manifest.Contributes.ContextProviders)
            {
                list.Add((host, p));
            }
        }
        return list;
    }

    public async Task<IReadOnlyList<PluginContextSuggestion>> QueryContextAsync(
        string query,
        string? projectPath,
        string? agentId,
        CancellationToken ct = default)
    {
        var results = new List<PluginContextSuggestion>();
        var trimmed = query.Trim();

        foreach (var (host, provider) in GetContextProviders())
        {
            // Match either empty query (show top items), trigger prefix ("jira" / "jira:123" / "jira bug"), or partial trigger.
            string subQuery;
            if (string.IsNullOrEmpty(trimmed))
            {
                subQuery = "";
            }
            else if (trimmed.StartsWith(provider.Trigger + ":", StringComparison.OrdinalIgnoreCase))
            {
                subQuery = trimmed[(provider.Trigger.Length + 1)..].Trim();
            }
            else if (trimmed.StartsWith(provider.Trigger + " ", StringComparison.OrdinalIgnoreCase))
            {
                subQuery = trimmed[(provider.Trigger.Length + 1)..].Trim();
            }
            else if (provider.Trigger.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                subQuery = "";
            }
            else
            {
                continue;
            }

            var active = await _manager.EnsureActiveAsync(host.Id, ct).ConfigureAwait(false);
            if (active is null || !active.Providers.Contains(("contextProvider", provider.Id))) continue;

            try
            {
                var ctx = new JsonObject { ["projectPath"] = projectPath, ["agentId"] = agentId };
                var json = await active.InvokeAsync(
                    $"agent.context.query:{provider.Id}",
                    new JsonArray(JsonValue.Create(subQuery), ctx),
                    ContextQueryTimeout,
                    ct).ConfigureAwait(false);
                if (JsonNode.Parse(json) is not JsonArray arr) continue;

                var pluginName = PluginWorkbench.NameOf(active);
                foreach (var node in arr)
                {
                    if (node is not JsonObject item) continue;
                    var itemId = item["id"]?.GetValue<string>();
                    var label = item["label"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(label)) continue;
                    results.Add(new PluginContextSuggestion(
                        provider.Id,
                        provider.Trigger,
                        itemId,
                        label,
                        item["detail"]?.GetValue<string>(),
                        item["badge"]?.GetValue<string>() ?? $"@{provider.Trigger}",
                        pluginName));
                    if (results.Count >= 12) return results;
                }
            }
            catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
            {
                active.Write(PluginLogLevel.Warn, $"contextProvider.query {provider.Id}: {ex.Message}");
            }
        }
        return results;
    }

    public async Task<string?> ResolveContextAsync(
        string providerId,
        string itemId,
        string? projectPath,
        string? agentId,
        CancellationToken ct = default)
    {
        var match = GetContextProviders().FirstOrDefault(p => string.Equals(p.Provider.Id, providerId, StringComparison.Ordinal));
        if (match.Host is null) return null;

        var active = await _manager.EnsureActiveAsync(match.Host.Id, ct).ConfigureAwait(false);
        if (active is null || !active.Providers.Contains(("contextProvider", providerId))) return null;

        try
        {
            var ctx = new JsonObject { ["projectPath"] = projectPath, ["agentId"] = agentId };
            var json = await active.InvokeAsync(
                $"agent.context.resolve:{providerId}",
                new JsonArray(JsonValue.Create(itemId), ctx),
                ContextResolveTimeout,
                ct).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            if (node is JsonValue v && v.TryGetValue<string>(out var rawText) && !string.IsNullOrWhiteSpace(rawText))
            {
                return $"\n\n<plugin_context provider=\"{providerId}\" item=\"{itemId}\">\n{rawText}\n</plugin_context>";
            }
            if (node is JsonObject obj && obj["content"]?.GetValue<string>() is { Length: > 0 } content)
            {
                var title = obj["title"]?.GetValue<string>() ?? itemId;
                return $"\n\n<plugin_context provider=\"{providerId}\" title=\"{title}\">\n{content}\n</plugin_context>";
            }
        }
        catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
        {
            active.Write(PluginLogLevel.Warn, $"contextProvider.resolve {providerId}: {ex.Message}");
        }
        return null;
    }

    // ---------------------------------------------------------------- tool middleware (before/after, 300 ms circuit breaker)

    public void RegisterToolMiddleware(PluginHost plugin, string middlewareId, string? beforeKey, string? afterKey)
    {
        if (!plugin.Grants.Has("agents.toolMiddleware"))
        {
            plugin.Write(PluginLogLevel.Warn, $"agents.registerToolMiddleware(\"{middlewareId}\"): requires \"agents.toolMiddleware\" permission.");
            return;
        }
        var count = _toolMiddlewares.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxToolMiddlewaresPerPlugin && !_toolMiddlewares.ContainsKey((plugin.Id, middlewareId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"agents.registerToolMiddleware(\"{middlewareId}\"): limit of {MaxToolMiddlewaresPerPlugin} middlewares exceeded.");
            return;
        }
        _toolMiddlewares[(plugin.Id, middlewareId)] = new ToolMiddlewareEntry(plugin, middlewareId, beforeKey, afterKey);
    }

    public void UnregisterToolMiddleware(PluginHost plugin, string middlewareId) =>
        _toolMiddlewares.TryRemove((plugin.Id, middlewareId), out _);

    public void RemoveAll(PluginHost plugin)
    {
        foreach (var key in _toolMiddlewares.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _toolMiddlewares.TryRemove(key, out _);
        }
    }

    public async Task<PluginApprovalVerdict> EvaluateToolBeforeAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string? toolName,
        string? toolKind,
        string? rawInputJson,
        CancellationToken ct = default)
    {
        if (_toolMiddlewares.IsEmpty) return PluginApprovalVerdict.None;

        PluginApprovalVerdict? askVerdict = null;
        var req = new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["projectPath"] = projectPath,
            ["toolName"] = toolName ?? "",
            ["toolKind"] = toolKind,
            ["input"] = rawInputJson,
        };

        foreach (var mw in _toolMiddlewares.Values)
        {
            if (ct.IsCancellationRequested) break;
            if (mw.BeforeKey is null || mw.Plugin.State != PluginHostState.Running || !mw.Plugin.Grants.Has("agents.toolMiddleware")) continue;
            if (mw.ConsecutiveTimeouts >= ToolMiddlewareCircuitBreakerLimit) continue;

            try
            {
                var json = await mw.Plugin.InvokeAsync(mw.BeforeKey, new JsonArray(req.DeepClone()), ToolMiddlewareTimeout, ct).ConfigureAwait(false);
                mw.ResetTimeouts();
                if (string.IsNullOrWhiteSpace(json) || json == "null") continue;
                if (JsonNode.Parse(json) is not JsonObject obj) continue;
                var decision = obj["decision"]?.GetValue<string>()?.Trim().ToLowerInvariant();
                var reason = obj["reason"]?.GetValue<string>();
                if (decision == "deny")
                {
                    return new PluginApprovalVerdict("deny", reason, PluginWorkbench.NameOf(mw.Plugin));
                }
                if (decision == "ask" && askVerdict is null)
                {
                    askVerdict = new PluginApprovalVerdict("ask", reason, PluginWorkbench.NameOf(mw.Plugin));
                }
            }
            catch (TimeoutException)
            {
                var strikes = mw.RecordTimeout();
                mw.Plugin.Write(PluginLogLevel.Warn, strikes >= ToolMiddlewareCircuitBreakerLimit
                    ? $"toolMiddleware.before \"{mw.MiddlewareId}\" timed out {strikes} times; muted for this session."
                    : $"toolMiddleware.before \"{mw.MiddlewareId}\" timed out after {ToolMiddlewareTimeout.TotalMilliseconds:F0} ms; skipped.");
            }
            catch (Exception ex) when (ex is PluginInvokeException or OperationCanceledException or JsonException)
            {
                mw.Plugin.Write(PluginLogLevel.Warn, $"toolMiddleware.before \"{mw.MiddlewareId}\": {ex.Message}");
            }
        }
        return askVerdict ?? PluginApprovalVerdict.None;
    }

    public async Task NotifyToolAfterAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string toolName,
        string? toolKind,
        bool succeeded,
        double? durationMs = null,
        string? outputSummary = null,
        CancellationToken ct = default)
    {
        if (_toolMiddlewares.IsEmpty) return;

        var ev = new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["projectPath"] = projectPath,
            ["toolName"] = toolName,
            ["toolKind"] = toolKind,
            ["succeeded"] = succeeded,
            ["outputSummary"] = outputSummary,
        };
        if (durationMs is { } ms) ev["durationMs"] = ms;

        foreach (var mw in _toolMiddlewares.Values)
        {
            if (ct.IsCancellationRequested) break;
            if (mw.AfterKey is null || mw.Plugin.State != PluginHostState.Running || !mw.Plugin.Grants.Has("agents.toolMiddleware")) continue;
            if (mw.ConsecutiveTimeouts >= ToolMiddlewareCircuitBreakerLimit) continue;

            try
            {
                await mw.Plugin.InvokeAsync(mw.AfterKey, new JsonArray(ev.DeepClone()), ToolMiddlewareTimeout, ct).ConfigureAwait(false);
                mw.ResetTimeouts();
            }
            catch (TimeoutException)
            {
                mw.RecordTimeout();
                mw.Plugin.Write(PluginLogLevel.Warn, $"toolMiddleware.after \"{mw.MiddlewareId}\" timed out after {ToolMiddlewareTimeout.TotalMilliseconds:F0} ms.");
            }
            catch (Exception ex) when (ex is PluginInvokeException or OperationCanceledException)
            {
                mw.Plugin.Write(PluginLogLevel.Warn, $"toolMiddleware.after \"{mw.MiddlewareId}\": {ex.Message}");
            }
        }
    }

    private sealed class ToolMiddlewareEntry(PluginHost plugin, string middlewareId, string? beforeKey, string? afterKey)
    {
        private int _consecutiveTimeouts;

        public PluginHost Plugin { get; } = plugin;
        public string MiddlewareId { get; } = middlewareId;
        public string? BeforeKey { get; } = beforeKey;
        public string? AfterKey { get; } = afterKey;
        public int ConsecutiveTimeouts => Volatile.Read(ref _consecutiveTimeouts);

        public int RecordTimeout() => Interlocked.Increment(ref _consecutiveTimeouts);
        public void ResetTimeouts() => Volatile.Write(ref _consecutiveTimeouts, 0);
    }

    // ---------------------------------------------------------------- tool approval hooks (guardrails / audit)

    public async Task<PluginApprovalVerdict> EvaluateApprovalHooksAsync(
        string itemId,
        string agentId,
        string? projectPath,
        string? toolTitle,
        string? toolKind,
        string? rawInputJson,
        CancellationToken ct = default)
    {
        PluginApprovalVerdict? askVerdict = null;
        if (!_toolMiddlewares.IsEmpty)
        {
            var mwVerdict = await EvaluateToolBeforeAsync(itemId, agentId, projectPath, toolTitle, toolKind, rawInputJson, ct).ConfigureAwait(false);
            if (mwVerdict.IsDeny) return mwVerdict;
            if (mwVerdict.IsAsk) askVerdict = mwVerdict;
        }
        var req = new JsonObject
        {
            ["itemId"] = itemId,
            ["agentId"] = agentId,
            ["projectPath"] = projectPath,
            ["title"] = toolTitle,
            ["kind"] = toolKind,
            ["input"] = rawInputJson,
        };

        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("agents.approval")) continue;
            if (host.Manifest.Contributes.ApprovalHooks.Count == 0) continue;

            var active = await _manager.EnsureActiveAsync(host.Id, ct).ConfigureAwait(false);
            if (active is null) continue;

            foreach (var hook in host.Manifest.Contributes.ApprovalHooks)
            {
                if (!active.Providers.Contains(("approvalHook", hook.Id))) continue;
                try
                {
                    var json = await active.InvokeAsync($"agent.approval:{hook.Id}", new JsonArray(req.DeepClone()), ApprovalHookTimeout, ct).ConfigureAwait(false);
                    if (JsonNode.Parse(json) is not JsonObject obj) continue;
                    var decision = obj["decision"]?.GetValue<string>()?.Trim().ToLowerInvariant();
                    var reason = obj["reason"]?.GetValue<string>();
                    if (decision == "deny")
                    {
                        return new PluginApprovalVerdict("deny", reason, PluginWorkbench.NameOf(active));
                    }
                    if (decision == "ask" && askVerdict is null)
                    {
                        askVerdict = new PluginApprovalVerdict("ask", reason, PluginWorkbench.NameOf(active));
                    }
                }
                catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
                {
                    active.Write(PluginLogLevel.Warn, $"approvalHook {hook.Id}: {ex.Message}");
                }
            }
        }
        return askVerdict ?? PluginApprovalVerdict.None;
    }

    // ---------------------------------------------------------------- bundled skills (contributes.skills)

    public IReadOnlyList<SkillLibraryEntry> ListBundledSkills()
    {
        var list = new List<SkillLibraryEntry>();
        foreach (var host in ActiveHosts())
        {
            foreach (var skill in host.Manifest.Contributes.Skills)
            {
                var fullPath = Path.GetFullPath(Path.Combine(host.Package.Directory, skill.Path));
                var skillDir = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
                var skillFile = File.Exists(fullPath) ? fullPath : (skillDir is not null ? Path.Combine(skillDir, "SKILL.md") : null);
                if (skillDir is null || skillFile is null || !File.Exists(skillFile)) continue;

                try
                {
                    var body = File.ReadAllText(skillFile);
                    var slug = SkillMarkdownCodec.NormalizeSlug(skill.Name);
                    if (string.IsNullOrEmpty(slug)) slug = SkillMarkdownCodec.NormalizeSlug(skill.Id);
                    list.Add(new SkillLibraryEntry(
                        slug,
                        skill.Localized.Pick(PluginText.Language, "name") ?? skill.Name,
                        skill.Localized.Pick(PluginText.Language, "description") ?? skill.Description ?? "",
                        host.Manifest.Version.ToString(),
                        $"plugin:{host.Id}",
                        SkillInstallScope.UserGlobal,
                        skillDir,
                        body,
                        [],
                        File.GetLastWriteTimeUtc(skillFile),
                        IsThirdParty: !host.Manifest.Builtin));
                }
                catch (IOException)
                {
                    // Ignore unreadable skill file
                }
            }
        }
        return list;
    }

    private IEnumerable<PluginHost> ActiveHosts() =>
        _manager.Hosts.Where(h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped));
}
