using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Groups;

public sealed record BotGroupTraceStep(int Index, string Title, string Body, bool IsRunning, bool IsFailed);

public sealed record BotGroupTurnTrace(string? Reply, IReadOnlyList<BotGroupTraceStep> Steps)
{
    internal static BotGroupTurnTrace FromEntry(AcpEntryMessage entry)
    {
        var steps = new List<BotGroupTraceStep>();
        foreach (var tool in entry.Tools ?? [])
        {
            var failed = tool.Status == "failed" || tool.ExitCode is not null and not 0;
            var title = string.IsNullOrWhiteSpace(tool.Title) ? tool.Kind : tool.Title;
            var input = string.IsNullOrWhiteSpace(tool.Command) ? tool.Path : tool.Command;
            var body = string.IsNullOrWhiteSpace(input) ? tool.Output ?? ""
                : string.IsNullOrWhiteSpace(tool.Output) || tool.Output == input ? input
                : $"{input}\n{tool.Output}";
            if (body.Length > 1200) body = string.Concat(body.AsSpan(0, char.IsHighSurrogate(body[1199]) ? 1199 : 1200), "…");
            steps.Add(new BotGroupTraceStep(steps.Count, title, body, tool.Status is "pending" or "in_progress", failed));
        }

        return new BotGroupTurnTrace(entry.Text, steps);
    }
}
