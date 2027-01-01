using System.Numerics;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

public sealed record FleetHiveCell(Vector2 Center, FleetTask? Task = null, FleetSession? Session = null, int More = 0)
{
    public string? AgentId => Task?.AgentId ?? Session?.AgentId;

    public string Key => Task is { } task ? $"task:{task.Id}" : Session is { } session ? $"session:{session.Id}" : More > 0 ? "more" : "empty";
}

/// <summary>A projection of the live work. Tasks (including work waiting for a decision) take precedence over idle sessions.</summary>
public sealed record FleetHive(IReadOnlyList<FleetHiveCell> Cells, FleetTaskState? Status, int Count)
{
    public static FleetHive For(FleetWorkbenchState state, FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(device);
        var tasks = state.TasksOn(device.Key);
        var sessions = device.IsLocal ? state.Snapshot.Sessions : [];
        var total = tasks.Count + sessions.Count;
        var cells = new List<FleetHiveCell>();
        foreach (var center in FleetHiveLayout.Centers(total))
        {
            var index = cells.Count;
            if (total > FleetHiveLayout.Capacity && index == FleetHiveLayout.Capacity - 1)
            {
                cells.Add(new(center, More: total - index));
            }
            else if (index < tasks.Count)
            {
                cells.Add(new(center, Task: tasks[index]));
            }
            else
            {
                cells.Add(new(center, Session: sessions.ElementAtOrDefault(index - tasks.Count)));
            }
        }

        var running = tasks.Count(static t => t.State is FleetTaskState.Running or FleetTaskState.Fetching);
        if (state.CommandOn(device.Key) is { Result: null }) running++;
        if (running > 0) return new(cells, FleetTaskState.Running, running);
        var status = tasks.FirstOrDefault(static t => t.NeedsUser)?.State;
        return new(cells, status, tasks.Count(t => t.State == status));
    }
}
