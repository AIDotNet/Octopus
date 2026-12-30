using Octopus.Acp.Protocol;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

/// <summary>The subagents this conversation started, reported to the devices that show it.</summary>
public sealed partial class HeadlessAcpConversation
{
    /// <summary>Subagents stream text and steps faster than another device can show them, and each report lists them all.</summary>
    private static readonly TimeSpan SubagentReportInterval = TimeSpan.FromMilliseconds(500);

    private const int MaxReportedSubagentTextChars = 16 * 1024;
    private const int MaxReportedSubagentSteps = 100;

    // The tracker and its rows. May be taken while holding _gate (a snapshot does), so nothing under it takes _gate.
    private readonly Lock _subagentGate = new();
    private readonly SubagentOwner _subagentOwner;
    private readonly AwSubagentTracker _subagentTracker;
    private ITimer? _subagentReportTimer;
    private bool _subagentReportPending;
    private bool _subagentsDisposed;

    internal AwSubagentTracker Subagents => _subagentTracker;

    /// <summary>
    /// Marks one subagent as stopped. ACP cannot stop a single subagent, so as in a local tab this settles the row and
    /// leaves the work to the agent.
    /// </summary>
    public void StopSubagent(string subagentId)
    {
        lock (_subagentGate)
        {
            if (_subagentOwner.Items.All(i => !string.Equals(i.Id, subagentId, StringComparison.Ordinal)))
            {
                throw new RemoteException(RemoteMethods.NotFound, "The subagent does not exist on the host.");
            }

            _subagentTracker.Stop(subagentId);
        }
    }

    private void TrackSubagents(AcpRuntimeEvent evt)
    {
        // Replayed history describes subagents that ended long ago.
        if (evt.IsReplay)
        {
            return;
        }

        lock (_subagentGate)
        {
            if (_subagentsDisposed)
            {
                return;
            }

            switch (evt)
            {
                case AcpSubagentUpdatedEvent updated:
                    _subagentTracker.HandleUpdate(updated.Update);
                    break;
                case AcpSessionMessageEvent message:
                    _subagentTracker.TryHandleMessage(message.Message, message.SessionId);
                    break;
                case AcpToolCallEvent tool:
                    _subagentTracker.TryHandleToolCall(tool.Update, tool.SessionId, out _);
                    break;
                case AcpTextDeltaEvent { Text.Length: > 0 } text when _subagentTracker.IsChildSession(text.SessionId):
                    _subagentTracker.HandleText(text.SessionId!, text.Channel, text.Text, text.MessageId);
                    break;
                case AcpConfigOptionsUpdatedEvent options when _subagentTracker.IsChildSession(options.SessionId):
                    _subagentTracker.HandleConfigOptions(options.SessionId!, options.Options);
                    break;
                case AcpTitleUpdatedEvent title when _subagentTracker.IsChildSession(title.SessionId):
                    _subagentTracker.HandleTitle(title.SessionId!, title.Title);
                    break;
                case AcpSessionInfoUpdatedEvent info when _subagentTracker.IsChildSession(info.SessionId):
                    _subagentTracker.HandleTitle(info.SessionId!, info.Info.Title);
                    break;
            }
        }
    }

    private void FollowSubagentsOf(string? sessionId)
    {
        lock (_subagentGate)
        {
            _subagentTracker.ReadsAntigravityTranscripts =
                string.Equals(_definition.Acp?.Dialect, "antigravity", StringComparison.OrdinalIgnoreCase)
                || string.Equals(_definition.Id, "agy", StringComparison.OrdinalIgnoreCase);
            _subagentTracker.Attach(sessionId);
        }
    }

    private void BeginSubagentTurn()
    {
        lock (_subagentGate)
        {
            _subagentTracker.PruneFinished();
        }
    }

    /// <param name="interrupted">A cancelled or failed turn sends no end event for the subagents it was still running.</param>
    private void EndSubagentTurn(bool interrupted)
    {
        lock (_subagentGate)
        {
            if (interrupted)
            {
                _subagentTracker.InterruptRunning();
            }
            else
            {
                _subagentTracker.OnTurnEnded();
            }
        }
    }

    private void SettleSubagentTurn(string? stopReason, bool hasError, string? finalAssistantText)
    {
        lock (_subagentGate)
        {
            _subagentTracker.SettleTurn(stopReason, hasError, finalAssistantText);
        }
    }

    private void ForgetSubagents()
    {
        lock (_subagentGate)
        {
            _subagentTracker.Reset();
            if (_subagentOwner.Items.Count > 0)
            {
                _subagentOwner.Items.Clear();
                _subagentOwner.NotifyChanged();
            }
        }
    }

    private void DisposeSubagents()
    {
        lock (_subagentGate)
        {
            _subagentsDisposed = true;
            _subagentTracker.Dispose();
            _subagentReportTimer?.Dispose();
            _subagentReportTimer = null;
        }
    }

    private List<AcpSubagentMessage> BuildSubagents()
    {
        lock (_subagentGate)
        {
            return [.. _subagentOwner.Items.Select(ToSubagentMessage)];
        }
    }

    private static AcpSubagentMessage ToSubagentMessage(AwSubagentActivityItem item) => new()
    {
        Id = item.Id,
        AgentType = item.AgentType,
        Description = Blank(item.Description),
        Prompt = item.Prompt is { } prompt ? TruncateText(prompt, MaxReportedSubagentTextChars) : null,
        Model = item.Model,
        WorktreeIsolation = item.WorktreeIsolation,
        IsBackground = item.IsBackground,
        Status = item.State switch
        {
            SubagentState.Done => "done",
            SubagentState.Failed => "failed",
            SubagentState.Interrupted => "interrupted",
            _ => "running",
        },
        StartedAt = item.StartedAt,
        EndedAt = item.EndedAt,
        LastAction = Blank(item.LastAction),
        // The end of a long answer says more than its start.
        Summary = item.Summary is { Length: > MaxReportedSubagentTextChars } summary
            ? "…" + summary[^MaxReportedSubagentTextChars..]
            : item.Summary,
        Steps =
        [
            .. item.Steps.Skip(Math.Max(0, item.Steps.Count - MaxReportedSubagentSteps)).Select(static s => new AcpSubagentStepMessage
            {
                Id = s.Id,
                ToolName = s.ToolName,
                Kind = s.Kind,
                Target = Blank(s.Target),
                Status = s.Status,
            }),
        ],
    };

    private void ReportSubagents()
    {
        lock (_subagentGate)
        {
            _subagentReportPending = false;
            if (_subagentsDisposed)
            {
                return;
            }
        }

        Broadcast(new AcpUpdateMessage { ItemId = _item.Id, Subagents = BuildSubagents() });
    }

    /// <summary>The rows live under <see cref="_subagentGate"/>; every call from the tracker already holds it.</summary>
    private sealed class SubagentOwner(HeadlessAcpConversation conversation) : IAwSubagentTrackerOwner
    {
        public IList<AwSubagentActivityItem> Items { get; } = [];

        public string AgentId => conversation._definition.Id;

        public bool CanSchedule => true;

        public void NotifyChanged()
        {
            if (conversation._subagentReportPending || conversation._subagentsDisposed)
            {
                return;
            }

            conversation._subagentReportPending = true;
            conversation._subagentReportTimer ??= TimeProvider.System.CreateTimer(
                static state => ((HeadlessAcpConversation)state!).ReportSubagents(),
                conversation,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            conversation._subagentReportTimer.Change(SubagentReportInterval, Timeout.InfiniteTimeSpan);
        }

        public void NotifyElapsedChanged()
        {
            // The devices that show the rows count the time themselves.
        }

        public void Post(Action action)
        {
            lock (conversation._subagentGate)
            {
                action();
            }
        }

        public Task InvokeAsync(Action action)
        {
            Post(action);
            return Task.CompletedTask;
        }
    }
}
