using Octopus.Acp.Protocol;
using Octopus.App.Activity;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Reports what one desktop session does to <see cref="ISessionTelemetryService"/>, which plugins such as the status bar
/// telemetry read. <see cref="AwAgentTurnBridge"/> calls it on the UI thread, after it dropped late, replayed and subagent events.
/// </summary>
internal sealed class AwSessionTelemetryReporter(
    ISessionTelemetryService telemetry,
    string itemId,
    AwAgentGuiTabState state,
    TimeProvider timeProvider)
{
    private long _turnStarted;
    private long? _lastSpeedUpdate;
    private bool _turnOpen;

    public void Register() => telemetry.RegisterSession(itemId, state.AgentId, state.AgentName, state.Composer.SelectedModelId);

    /// <summary>Forgets the session. Totals of an agent session that was replaced must not leak into the next one.</summary>
    public void Remove()
    {
        _turnOpen = false;
        telemetry.Remove(itemId);
    }

    public void StartTurn()
    {
        _turnOpen = true;
        _lastSpeedUpdate = null;
        _turnStarted = timeProvider.GetTimestamp();
        telemetry.RecordTurnStart(itemId, state.AgentId, state.AgentName, state.Composer.SelectedModelId);
    }

    public SessionTelemetrySnapshot? CompleteTurn(AcpUsage? usage)
    {
        if (!_turnOpen)
        {
            return null;
        }

        _turnOpen = false;
        telemetry.RecordTurnComplete(
            itemId,
            state.AgentId,
            state.AgentName,
            state.Composer.SelectedModelId,
            usage,
            timeProvider.GetElapsedTime(_turnStarted).TotalSeconds);
        return telemetry.Get(itemId);
    }

    /// <summary>Ends a turn that was cancelled, failed or lost its connection.</summary>
    public void StopTurn()
    {
        if (!_turnOpen)
        {
            return;
        }

        _turnOpen = false;
        telemetry.RecordTurnCancelled(itemId);
    }

    public void AddText(string text, bool isThought)
    {
        // The service opens a turn for text it did not expect, and nothing would ever close that one.
        if (_turnOpen)
        {
            telemetry.RecordStreamChunk(itemId, text, isThought);

            // Limit snapshot allocations and footer redraws during fast streams.
            var now = timeProvider.GetTimestamp();
            if (_lastSpeedUpdate is { } last && timeProvider.GetElapsedTime(last, now).TotalMilliseconds < 250) return;
            if (telemetry.Get(itemId) is { CurrentTps: > 0 } snapshot)
            {
                _lastSpeedUpdate = now;
                state.Composer.TelemetrySpeedText = AwComposerState.FormatTelemetrySpeed(snapshot.CurrentTps, snapshot.IsTpsEstimated);
            }
        }
    }

    public void UpdateToolCall(AcpToolCallEvent evt)
    {
        var status = evt.Update.Status;
        if (!_turnOpen || (status is null && (evt.IsToolCallUpdate || evt.IsTerminalOutput)))
        {
            // An update without a status only carries output: it says nothing about whether the tool still runs.
            return;
        }

        telemetry.RecordToolCallState(
            itemId,
            evt.Update.ToolCallId,
            isRunning: status is not ("completed" or "failed" or "cancelled" or "error"));
    }

    public void UpdateContext(AcpContextUsage usage) =>
        telemetry.RecordContextUsage(itemId, usage.Used, usage.Size, usage.CostAmount, usage.CostCurrency);

    public SessionTelemetrySnapshot? UpdateSessionTotals(AcpUsage usage)
    {
        telemetry.RecordCumulativeUsage(itemId, usage);
        return telemetry.Get(itemId);
    }
}
