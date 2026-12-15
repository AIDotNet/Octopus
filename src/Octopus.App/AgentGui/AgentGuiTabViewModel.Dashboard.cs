using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.Core.Agents;
using Octopus.Runtime.Activity;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    private DateTimeOffset? _dashboardTurnStartedAt;
    private string? _dashboardActiveToolCallId;
    private string? _dashboardActiveTool;
    private int _lifecycleSessionActive;
    private string? _activeLifecycleTurnId;

    internal string DashboardProjectId => _project.Id;
    internal string DashboardProjectName => _project.Name;

    internal string? DashboardBranch
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_item.WorkspaceId)) return null;
            return _project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, _item.WorkspaceId, StringComparison.Ordinal))?.Branch;
        }
    }

    internal string? DashboardModelId => Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId ?? _statsModel;
    internal DateTimeOffset? DashboardTurnStartedAt => _dashboardTurnStartedAt;
    internal string? DashboardActiveTool => _dashboardActiveTool;
    internal string? DashboardCollabTaskId => (_activeCollabTurn ?? _draftCollabTurn)?.TaskId;
    internal string? DashboardCollabThreadId => (_activeCollabTurn ?? _draftCollabTurn)?.ThreadId;

    internal JsonObject? DashboardPendingApprovalJson()
    {
        var pending = PendingApprovals.FirstOrDefault();
        if (pending is not null)
        {
            return new JsonObject
            {
                ["title"] = pending.Title,
                ["detail"] = pending.Detail,
                ["warning"] = pending.WarningMessage,
            };
        }
        if (State == AgentGuiState.Waiting)
        {
            return new JsonObject
            {
                ["title"] = CurrentPhase == WorkflowPhase.PlanGate ? "Plan approval" : "Waiting for response",
                ["detail"] = StatusDetail,
                ["warning"] = null,
            };
        }
        return null;
    }

    private void OnDashboardTurnStarted()
    {
        _dashboardTurnStartedAt = DateTimeOffset.UtcNow;
        _dashboardActiveToolCallId = null;
        _dashboardActiveTool = null;
        NotifyPluginSessionStateChanged();
    }

    private void OnDashboardTurnStopped()
    {
        _dashboardTurnStartedAt = null;
        _dashboardActiveToolCallId = null;
        _dashboardActiveTool = null;
        NotifyPluginSessionStateChanged();
    }

    private void OnDashboardToolCallUpdate(AcpToolCallUpdate update)
    {
        if (update.WorkflowAction is "background_output" or "background_stop") return;
        var label = !string.IsNullOrWhiteSpace(update.Title)
            ? update.Title
            : !string.IsNullOrWhiteSpace(update.Name)
                ? update.Name
                : update.Kind;
        var status = update.Status?.Trim();
        var isRunning = string.Equals(status, "in_progress", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "running", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(status);
        var isDone = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

        if (isRunning && !string.IsNullOrWhiteSpace(label))
        {
            _dashboardActiveToolCallId = update.ToolCallId;
            _dashboardActiveTool = label;
        }
        else if (isDone && (string.IsNullOrEmpty(_dashboardActiveToolCallId)
            || string.Equals(_dashboardActiveToolCallId, update.ToolCallId, StringComparison.Ordinal)))
        {
            _dashboardActiveToolCallId = null;
            _dashboardActiveTool = null;
        }
    }

    private void NotifyPluginSessionStateChanged()
    {
        _pluginAgents?.NotifySessionStateChanged(
            _item.Id,
            AgentId,
            State.ToString().ToLowerInvariant(),
            CurrentPhase.ToString().ToLowerInvariant(),
            StatusDetail,
            _dashboardActiveTool,
            PendingApprovals.Count > 0 || State == AgentGuiState.Waiting);
    }

    private IAgentLifecycleEventService? ResolveLifecycleEvents()
    {
        if (_pluginAgents?.LifecycleEvents is { } fromBridge) return fromBridge;
        try
        {
            return Composition.AppHost.Services.GetService(typeof(IAgentLifecycleEventService)) as IAgentLifecycleEventService;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RecordLifecycleEvent(
        string kind,
        string? turnId = null,
        string? waitReason = null,
        string? failureKind = null)
    {
        var service = ResolveLifecycleEvents();
        if (service is null || string.IsNullOrWhiteSpace(_project.Id) || string.IsNullOrWhiteSpace(_item.Id)) return;
        service.Record(new AgentLifecycleEventInput(
            ProjectId: _project.Id,
            SessionId: _item.Id,
            AgentId: string.IsNullOrWhiteSpace(AgentId) ? "unknown" : AgentId,
            Surface: AgentLifecycleSurface.Gui,
            Kind: kind,
            TurnId: turnId,
            WaitReason: waitReason,
            FailureKind: failureKind));
    }

    private void RecordLifecycleSessionStarted()
    {
        Volatile.Write(ref _lifecycleSessionActive, 1);
        RecordLifecycleEvent(AgentLifecycleEventKind.SessionStarted);
    }

    private void RecordLifecycleSessionEnded()
    {
        if (Interlocked.Exchange(ref _lifecycleSessionActive, 0) != 1) return;
        Volatile.Write(ref _activeLifecycleTurnId, null);
        RecordLifecycleEvent(AgentLifecycleEventKind.SessionEnded);
    }

    private string BeginLifecycleTurn(string? operationId)
    {
        var turnId = !string.IsNullOrWhiteSpace(operationId) ? operationId : Guid.NewGuid().ToString("N");
        Volatile.Write(ref _activeLifecycleTurnId, turnId);
        RecordLifecycleEvent(AgentLifecycleEventKind.TurnStarted, turnId: turnId);
        return turnId;
    }

    private void CompleteLifecycleTurn(string turnId, string kind, string? failureKind = null)
    {
        Interlocked.CompareExchange(ref _activeLifecycleTurnId, null, turnId);
        RecordLifecycleEvent(kind, turnId: turnId, failureKind: failureKind);
    }
}
