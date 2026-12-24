using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Conversations;

/// <summary>What holding a finger on a part of a conversation offers to copy or quote.</summary>
internal static class ConversationCopyText
{
    /// <summary>The key a row carries for <paramref name="part"/> of <paramref name="entry"/> (null: the whole entry).</summary>
    public static string KeyOf(ConversationEntry entry, int? part = null) =>
        part is { } index ? FormattableString.Invariant($"{index}:{entry.Id}") : ":" + entry.Id;

    /// <summary>The key of one step of the work of <paramref name="turn"/>.</summary>
    public static string KeyOf(ConversationAssistantEntry turn, ConversationWorkStep step)
    {
        for (var i = 0; i < turn.WorkSteps.Count; i++)
        {
            if (ReferenceEquals(turn.WorkSteps[i], step)) return FormattableString.Invariant($"s{i}:{turn.Id}");
        }
        return KeyOf(turn);
    }

    /// <summary>The text behind a row's key; a part without text of its own stands for its whole entry.</summary>
    public static string? Find(IEnumerable<ConversationEntry> entries, string key)
    {
        var split = key.IndexOf(':', StringComparison.Ordinal);
        if (split < 0) return null;
        var id = key[(split + 1)..];
        var entry = entries.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.Ordinal));
        if (entry is null) return null;
        if (entry is ConversationAssistantEntry worked && split > 1 && key[0] == 's')
        {
            return int.TryParse(key.AsSpan(1, split - 1), System.Globalization.CultureInfo.InvariantCulture, out var step)
                && step >= 0 && step < worked.WorkSteps.Count
                ? Of(worked.WorkSteps[step])
                : null;
        }
        if (entry is ConversationAssistantEntry turn
            && int.TryParse(key.AsSpan(0, split), System.Globalization.CultureInfo.InvariantCulture, out var index)
            && index >= 0 && index < turn.Segments.Count
            && Of(turn.Segments[index]) is { Length: > 0 } text)
        {
            return text;
        }
        return Of(entry);
    }

    public static string? Of(object? part) => part switch
    {
        ConversationMarkdownSegment segment when !string.IsNullOrWhiteSpace(segment.Text) => segment.Text,
        ConversationNoticeSegment notice when !string.IsNullOrWhiteSpace(notice.Text) => notice.Text,
        ConversationWorkStep step => OfStep(step),
        ConversationPermissionEntry permission => OfPermission(permission),
        ConversationQuestionEntry question => OfQuestion(question),
        ConversationAgentSwitchEntry agentSwitch => agentSwitch.CopyableText,
        ConversationUserEntry user when !string.IsNullOrWhiteSpace(user.DisplayText) => user.DisplayText,
        ConversationAssistantEntry assistant => OfAssistant(assistant),
        _ => null,
    };

    private static string? OfAssistant(ConversationAssistantEntry assistant)
    {
        if (assistant.UsesInterleavedSegments)
        {
            var parts = assistant.Segments
                .OfType<ConversationMarkdownSegment>()
                .Select(segment => segment.Text)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToList();
            if (parts.Count > 0) return string.Join("\n\n", parts);
        }
        if (!string.IsNullOrWhiteSpace(assistant.Text)) return assistant.Text;
        return string.IsNullOrWhiteSpace(assistant.ErrorText) ? null : assistant.ErrorText;
    }

    private static string? OfStep(ConversationWorkStep step)
    {
        switch (step.StepKind)
        {
            case ConversationWorkStepKind.Thought:
                return string.IsNullOrWhiteSpace(step.ThoughtText) ? null : step.ThoughtText;
            case ConversationWorkStepKind.Text:
                return string.IsNullOrWhiteSpace(step.NoteText) ? null : step.NoteText;
            case ConversationWorkStepKind.Plan:
            {
                var lines = step.PlanItems
                    .Select(static item => item.Content)
                    .Where(static content => !string.IsNullOrWhiteSpace(content))
                    .ToList();
                return lines.Count > 0 ? string.Join("\n", lines) : null;
            }
            case ConversationWorkStepKind.Tool when step.Tool is { } tool:
            {
                List<string> parts = [];
                var diffText = tool.HasDiff ? string.Join("\n", tool.Diff.Select(static line => line.Text)) : null;
                var hasDiff = !string.IsNullOrWhiteSpace(diffText);
                var hasOutput = !string.IsNullOrWhiteSpace(tool.Output);
                if (tool.Command is { } command && !string.IsNullOrWhiteSpace(command))
                {
                    parts.Add(hasDiff || hasOutput ? $"$ {command}" : command);
                }
                if (hasDiff) parts.Add(diffText ?? "");
                if (hasOutput) parts.Add(tool.Output ?? "");
                if (parts.Count > 0) return string.Join("\n", parts);
                if (!string.IsNullOrWhiteSpace(tool.Path)) return tool.Path;
                return string.IsNullOrWhiteSpace(tool.Title) ? null : tool.Title;
            }
            default:
                return null;
        }
    }

    private static string? OfPermission(ConversationPermissionEntry permission)
    {
        List<string> parts = [];
        Add(parts, permission.Title);
        Add(parts, permission.Detail);
        Add(parts, permission.Warning);
        if (permission.IsResolved) Add(parts, permission.ResolvedSummary);
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static string? OfQuestion(ConversationQuestionEntry question)
    {
        List<string> parts = [];
        Add(parts, question.Title);
        foreach (var field in question.Fields)
        {
            Add(parts, field.Prompt);
            foreach (var choice in field.Choices)
            {
                if (string.IsNullOrWhiteSpace(choice.Label)) continue;
                parts.Add(string.IsNullOrWhiteSpace(choice.Detail) ? choice.Label : $"{choice.Label}: {choice.Detail}");
            }
            if (field.AllowFreeText) Add(parts, field.FreeText?.Trim());
        }
        if (question.IsResolved) Add(parts, question.ResolvedSummary);
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static void Add(List<string> parts, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
    }
}
