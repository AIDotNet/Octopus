namespace Octopus.Core.Bots;

/// <summary>What automated system event triggered a bot turn on the wire.</summary>
public enum BotSystemTriggerKind
{
    /// <summary>Periodic background look-around patrol (<c>look-around</c>).</summary>
    LookAround,

    /// <summary>Nightly memory maintenance (<c>memory maintenance</c>).</summary>
    MemoryMaintenance,

    /// <summary>A user- or bot-defined scheduled run (<c>schedule ...</c>).</summary>
    ScheduledTask,

    /// <summary>Automatic context compaction triggered before or during a scheduled run.</summary>
    AutoCompact,
}

/// <summary>
/// Parses automated system-triggered prompts injected by <c>BotScheduler</c> (scheduled runs and automatic
/// compaction). Agents see them as plain user-role turns on the wire, while Desktop and Mobile timelines parse them
/// back so they render as quiet system event dividers rather than user chat bubbles.
/// </summary>
public sealed record BotSystemTriggerEnvelope(
    BotSystemTriggerKind Kind,
    string? Title,
    string? ScheduleId,
    string? LinkedWorkItem,
    string? EscalationNotice,
    string Prompt)
{
    public const string ScheduledRunPrefix = "[Octopus scheduled run: ";
    public const string EscalationPrefix = "[Follow-up escalation: ";
    private const string LinkedWorkItemMarker = " | Linked WorkItem ";

    public const string AutoCompactPrompt =
        "/compact Preserve the current patrol objective, recent findings, pending work items, MEMORY.md references, and the latest user or system instructions.";

    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    public bool HasLinkedWorkItem => !string.IsNullOrWhiteSpace(LinkedWorkItem);

    public bool HasEscalation => !string.IsNullOrWhiteSpace(EscalationNotice);

    public bool HasPrompt => !string.IsNullOrWhiteSpace(Prompt);

    /// <summary>True when there is meaningful trigger detail (prompt, escalation, or linked work item) to inspect on demand.</summary>
    public bool CanExpand => Kind != BotSystemTriggerKind.AutoCompact && (HasPrompt || HasEscalation || HasLinkedWorkItem);

    /// <summary>Tries to parse a system-triggered bot prompt; returns null for ordinary user-authored messages.</summary>
    public static BotSystemTriggerEnvelope? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (string.Equals(trimmed, AutoCompactPrompt, StringComparison.Ordinal))
        {
            return new BotSystemTriggerEnvelope(
                Kind: BotSystemTriggerKind.AutoCompact,
                Title: null,
                ScheduleId: null,
                LinkedWorkItem: null,
                EscalationNotice: null,
                Prompt: string.Empty);
        }

        if (!trimmed.StartsWith(ScheduledRunPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var lineEnd = trimmed.IndexOf('\n');
        var headerLine = (lineEnd >= 0 ? trimmed[..lineEnd] : trimmed).TrimEnd('\r');
        if (!headerLine.EndsWith(']'))
        {
            return null;
        }

        var inner = headerLine[ScheduledRunPrefix.Length..^1].Trim();
        if (inner.Length == 0)
        {
            return null;
        }

        string? linkedWorkItem = null;
        var labelPart = inner;
        var wiIdx = inner.IndexOf(LinkedWorkItemMarker, StringComparison.Ordinal);
        if (wiIdx >= 0)
        {
            labelPart = inner[..wiIdx].Trim();
            var wiValue = inner[(wiIdx + LinkedWorkItemMarker.Length)..].Trim();
            if (wiValue.Length > 0)
            {
                linkedWorkItem = wiValue;
            }
        }

        var (kind, scheduleId, title) = ParseLabel(labelPart);

        var body = lineEnd >= 0 && lineEnd + 1 < trimmed.Length ? trimmed[(lineEnd + 1)..] : string.Empty;
        string? escalationNotice = null;
        if (body.StartsWith(EscalationPrefix, StringComparison.Ordinal))
        {
            var escLineEnd = body.IndexOf('\n');
            var escLine = (escLineEnd >= 0 ? body[..escLineEnd] : body).TrimEnd('\r');
            if (escLine.EndsWith(']'))
            {
                var reason = escLine[EscalationPrefix.Length..^1].Trim();
                if (reason.Length > 0)
                {
                    escalationNotice = reason;
                }

                body = escLineEnd >= 0 && escLineEnd + 1 < body.Length ? body[(escLineEnd + 1)..] : string.Empty;
            }
        }

        return new BotSystemTriggerEnvelope(
            Kind: kind,
            Title: title,
            ScheduleId: scheduleId,
            LinkedWorkItem: linkedWorkItem,
            EscalationNotice: escalationNotice,
            Prompt: body.Trim());
    }

    private static (BotSystemTriggerKind Kind, string? ScheduleId, string? Title) ParseLabel(string label)
    {
        if (string.Equals(label, "look-around", StringComparison.OrdinalIgnoreCase))
        {
            return (BotSystemTriggerKind.LookAround, null, null);
        }

        if (string.Equals(label, "memory maintenance", StringComparison.OrdinalIgnoreCase))
        {
            return (BotSystemTriggerKind.MemoryMaintenance, null, null);
        }

        if (label.StartsWith("schedule ", StringComparison.OrdinalIgnoreCase))
        {
            var rest = label["schedule ".Length..].Trim();
            if (rest.Length == 0)
            {
                return (BotSystemTriggerKind.ScheduledTask, null, null);
            }

            // Canonical format: `schedule <id> “<title>”` (or straight quotes `"<title>"`).
            var openQuote = rest.IndexOf('“');
            var closeQuote = openQuote >= 0 ? rest.LastIndexOf('”') : -1;
            if (openQuote < 0)
            {
                openQuote = rest.IndexOf('"');
                closeQuote = openQuote >= 0 ? rest.LastIndexOf('"') : -1;
            }

            if (openQuote >= 0 && closeQuote > openQuote)
            {
                var scheduleId = rest[..openQuote].Trim();
                var title = rest[(openQuote + 1)..closeQuote].Trim();
                return (
                    BotSystemTriggerKind.ScheduledTask,
                    scheduleId.Length > 0 ? scheduleId : null,
                    title.Length > 0 ? title : null);
            }

            return (BotSystemTriggerKind.ScheduledTask, rest, null);
        }

        return (BotSystemTriggerKind.ScheduledTask, null, label);
    }
}
