using Octopus.App.Platform;

namespace Octopus.App.AgentGui.Live;

/// <summary>Keeps the subagent rows in the activity tray of a tab, on the UI thread.</summary>
internal sealed class AwUiSubagentTrackerOwner(AwAgentGuiTabState state, AwUiDispatcher? dispatcher) : IAwSubagentTrackerOwner
{
    public IList<AwSubagentActivityItem> Items => state.ActivityTray.Subagents;

    public string AgentId => state.AgentId;

    // Without a dispatcher (unit tests) a timer would change UI state from a pool thread.
    public bool CanSchedule => dispatcher is not null;

    public void NotifyChanged() => state.ActivityTray.NotifyDerivedChanged();

    public void NotifyElapsedChanged() => state.ActivityTray.NotifyElapsedChanged();

    public void Post(Action action)
    {
        if (dispatcher is { IsShutDown: false })
        {
            dispatcher.Post(action);
        }
    }

    public Task InvokeAsync(Action action)
    {
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        // Nothing drains the queue after shutdown, so waiting on it would never end.
        return dispatcher.IsShutDown ? Task.CompletedTask : dispatcher.InvokeAsync(action);
    }
}
