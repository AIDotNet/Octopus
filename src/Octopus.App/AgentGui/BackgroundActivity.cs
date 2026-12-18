using System.Collections.ObjectModel;
using Octopus.Acp.Protocol;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

public sealed record BackgroundActivity(string Id, string? Name, string? Description, string? State, string? Summary)
{
    public bool IsCompleted => State is "completed";

    public bool IsFailed => State is "failed";

    public bool IsStopped => State is "stopped";

    public bool IsSettled => IsCompleted || IsFailed || IsStopped;

    public bool IsRunning => !IsSettled;

    public bool IsMuted => IsCompleted || IsStopped;

    public bool HasTitleAndDetail => !string.IsNullOrWhiteSpace(Name)
        && !string.Equals(Name, Detail, StringComparison.Ordinal);

    public string Label => AppLangResources.Get(State switch
    {
        "completed" => AppLangResourceKind.AgentGuiToolDone,
        "failed" => AppLangResourceKind.AgentGuiToolFailed,
        "stopped" => AppLangResourceKind.AgentGuiClaudeAsyncStopped,
        _ => AppLangResourceKind.AgentGuiToolRunning,
    });

    public string Detail => Summary ?? Description ?? Name ?? AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeAsyncTask);

    internal static void Apply(ObservableCollection<BackgroundActivity> items, AcpAsyncTaskEvent update)
    {
        var old = items.FirstOrDefault(item => item.Id == update.Id);
        if (old is null && update.Name is null && update.Description is null) return;
        var next = new BackgroundActivity(update.Id, update.Name ?? old?.Name, update.Description ?? old?.Description,
            update.State ?? old?.State, update.Summary ?? old?.Summary);
        if (old is not null) items.Remove(old);
        items.Insert(0, next);
        // Keep the last result until the next task, without accumulating a second transcript.
        for (var i = items.Count - 1; i > 0; i--)
        {
            if (items[i].State is "completed" or "failed" or "stopped") items.RemoveAt(i);
        }
    }
}
