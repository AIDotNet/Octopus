using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Octopus.Core.Bots;

/// <summary>
/// Builds incremental quoted room history for a Bot Group member turn, following Orca's <c>botGroupContext</c>
/// and <c>fitBotGroupContext</c> budget strategy (24 KB cap, oldest dropped first, mandatory tail preserved).
/// </summary>
public static class BotGroupContextBuilder
{
    public const int MaxContextChars = 24_000;
    public const int MaxSavedReplyChars = 16_000;
    public const int HandoffExcerptBefore = 1_000;
    public const int HandoffExcerptAfter = 3_000;

    public sealed record ContextEntry(string AuthorKind, string? AuthorId, string AuthorName, string Text);

    /// <summary>Compact snapshot of an active or recently completed assignment injected into group prompts (#426).</summary>
    public sealed record AssignmentEntry(
        string BotId,
        string BotName,
        BotGroupTurnStatus Status,
        BotGroupTurnVerificationState VerificationState,
        string? WorkItemId,
        DateTimeOffset? LastActivityAt,
        string? Summary);

    /// <summary>
    /// Formats a compact <c>&lt;active_assignments&gt;</c> block summarizing in-progress turns and recent deliveries
    /// so the orchestrator avoids redundant re-dispatch (#426).
    /// </summary>
    public static string BuildActiveAssignmentsBlock(IReadOnlyList<AssignmentEntry> assignments)
    {
        if (assignments.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(assignments.Count * 96 + 64);
        sb.AppendLine("<active_assignments>");
        foreach (var entry in assignments)
        {
            sb.Append("- ").Append(BotGroupMentionParser.FormatMention(entry.BotName)).Append(": ").Append(entry.Status);
            if (entry.VerificationState != BotGroupTurnVerificationState.None)
            {
                sb.Append(" (").Append(entry.VerificationState).Append(')');
            }
            if (!string.IsNullOrWhiteSpace(entry.WorkItemId))
            {
                sb.Append(" [work_item=").Append(entry.WorkItemId).Append(']');
            }
            if (entry.LastActivityAt is { } at)
            {
                sb.Append(" last=").Append(at.ToUniversalTime().ToString("HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(entry.Summary))
            {
                sb.Append(" — ").Append(entry.Summary);
            }
            sb.AppendLine();
        }
        sb.Append("</active_assignments>");
        return sb.ToString();
    }

    /// <summary>Clips a completed assistant reply to the maximum length persisted for room history.</summary>
    public static string? ClipReplyForHistory(string? fullReply)
    {
        if (string.IsNullOrWhiteSpace(fullReply)) return null;
        var trimmed = fullReply.Trim();
        return trimmed.Length <= MaxSavedReplyChars
            ? trimmed
            : trimmed[^MaxSavedReplyChars..];
    }

    /// <summary>
    /// Extracts the requester bot's reply content around <paramref name="mentionStartIndex"/> for display
    /// when inspecting a bot-to-bot @mention handoff pill.
    /// </summary>
    public static string? ExtractHandoffContent(string? fullReply, int mentionStartIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(fullReply)) return null;
        var trimmed = fullReply.Trim();
        const int maxFullLength = HandoffExcerptBefore + HandoffExcerptAfter;
        if (trimmed.Length <= maxFullLength) return trimmed;
        var leadingTrimmed = fullReply.Length - fullReply.TrimStart().Length;
        var adjustedAt = Math.Clamp(mentionStartIndex - leadingTrimmed, 0, trimmed.Length);
        return Excerpt(trimmed, adjustedAt, HandoffExcerptBefore, HandoffExcerptAfter);
    }

    /// <summary>
    /// Collects room posts and other members' completed replies since <paramref name="member"/> last ran
    /// a non-error turn in this room (or all recent history if the member has not spoken yet).
    /// </summary>
    public static string BuildIncrementalContextJson(
        IReadOnlyList<BotGroupMessage> roomMessages,
        BotGroupMember member)
    {
        var seenIndex = -1;
        for (var i = roomMessages.Count - 1; i >= 0; i--)
        {
            var turns = roomMessages[i].Turns;
            for (var t = 0; t < turns.Count; t++)
            {
                var turn = turns[t];
                if (string.Equals(turn.ChatId, member.ChatId, StringComparison.Ordinal)
                    && string.IsNullOrEmpty(turn.Error)
                    && turn.Status != BotGroupTurnStatus.Failed)
                {
                    seenIndex = i;
                    break;
                }
            }
            if (seenIndex != -1) break;
        }

        var entries = new List<ContextEntry>();
        var startIndex = Math.Max(seenIndex, 0);
        for (var i = startIndex; i < roomMessages.Count; i++)
        {
            var message = roomMessages[i];
            if (!(seenIndex != -1 && i == startIndex))
            {
                if (!string.IsNullOrWhiteSpace(message.Text))
                {
                    entries.Add(new ContextEntry(
                        message.IsOwner ? "owner" : "bot",
                        message.AuthorBotId,
                        message.IsOwner ? "Owner" : (message.AuthorBotName ?? "Bot"),
                        message.Text));
                }
            }

            foreach (var turn in message.Turns)
            {
                if (string.Equals(turn.BotId, member.BotId, StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(turn.Reply)) continue;
                entries.Add(new ContextEntry("bot", turn.BotId, turn.BotName, turn.Reply!));
            }
        }

        return FitEntriesJson(entries, keptTailCount: 0);
    }

    /// <summary>
    /// Ensures the handoff speaker's reply excerpt around <paramref name="mentionStartIndex"/> is included
    /// and never dropped by the 24 KB context budget.
    /// </summary>
    public static string WithNamingReply(
        string baseContextJson,
        BotGroupTurn speaker,
        string fullReply,
        int mentionStartIndex)
    {
        var entries = ParseEntriesJson(baseContextJson);
        var before = HandoffExcerptBefore;
        var after = HandoffExcerptAfter;
        var text = Excerpt(fullReply, mentionStartIndex, before, after);
        var probeBuffer = new ArrayBufferWriter<byte>(4096);
        while (MeasureSingleEntryArrayChars(probeBuffer, "bot", speaker.BotId, speaker.BotName, text) > MaxContextChars
            && (before > 64 || after > 64))
        {
            before /= 2;
            after /= 2;
            text = Excerpt(fullReply, mentionStartIndex, before, after);
        }

        var existingIdx = entries.FindIndex(e =>
            e.AuthorKind == "bot"
            && string.Equals(e.AuthorId, speaker.BotId, StringComparison.Ordinal)
            && string.Equals(e.Text, text, StringComparison.Ordinal));
        if (existingIdx >= 0)
        {
            return FitEntriesJson(entries, keptTailCount: entries.Count - existingIdx);
        }

        entries.Add(new ContextEntry("bot", speaker.BotId, speaker.BotName, text));
        return FitEntriesJson(entries, keptTailCount: 1);
    }

    // Give every result space in the review. Dropping older entries can hide a completed task and invite a repeat.
    public static string BuildReviewContextJson(IReadOnlyList<BotGroupMessage> results)
    {
        if (results.Count == 0) return "[]";
        var budget = MaxContextChars / results.Count;
        var buffer = new ArrayBufferWriter<byte>();
        var entries = new List<ContextEntry>(results.Count);
        foreach (var message in results)
        {
            if (message.Turns.LastOrDefault() is not { Status: BotGroupTurnStatus.Completed } turn) continue;
            var text = message.IsExplicitAssignment && message.HandoffContent is { Length: > 0 } task
                ? $"Assignment: {BotGroupMentionParser.AssignmentTitle(task)}\nResult: {turn.Reply}"
                : turn.Reply ?? "";

            // JSON escaping can expand non-ASCII reports. Preserve both the task ID and the final verdict.
            while (text.Length > 3 && MeasureSingleEntryArrayChars(buffer, "bot", turn.BotId, turn.BotName, text) > budget)
            {
                var keep = text.Length / 4;
                var head = char.IsHighSurrogate(text[keep - 1]) ? keep - 1 : keep;
                var tail = char.IsLowSurrogate(text[^keep]) ? keep - 1 : keep;
                text = string.Concat(text.AsSpan(..head), "…", text.AsSpan(^tail..));
            }
            entries.Add(new ContextEntry("bot", turn.BotId, turn.BotName, text));
        }

        return FitEntriesJson(entries);
    }

    /// <summary>Builds the full prompt envelope delivered into a member bot's ACP session.</summary>
    public static string BuildTurnPromptEnvelope(
        string groupName,
        string selfBotName,
        IReadOnlyList<string> memberNames,
        string incrementalContextJson,
        BotGroupMessage message,
        BotGroupMessage? originalOwnerMessage = null,
        string? activeAssignmentsBlock = null,
        BotGroupCollabMode collabMode = BotGroupCollabMode.OrchestratorLed,
        bool autoHandoffOnMention = false)
    {
        var sb = new StringBuilder(incrementalContextJson.Length + 512 + (activeAssignmentsBlock?.Length ?? 0));
        sb.Append("[Octopus Bot Group: ").Append(groupName)
            .Append(" | You are ").Append(BotGroupMentionParser.FormatMention(selfBotName))
            .Append(" | Mode: ").Append(collabMode)
            .Append(" | Members: ");
        for (var i = 0; i < memberNames.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(BotGroupMentionParser.FormatMention(memberNames[i]));
        }
        sb.AppendLine("]");
        sb.AppendLine("Rules: Answer concisely as your role. Check <active_assignments> first. Never dispatch to yourself or @everyone.");
        if (collabMode == BotGroupCollabMode.IndependentReview)
        {
            sb.AppendLine("Review independently. Answer the owner directly. Delegation is disabled for this group.");
        }
        else
        {
            var owner = message.IsOwner ? message : originalOwnerMessage;
            if (collabMode == BotGroupCollabMode.OrchestratorLed && !message.IsCoordinatorSummary
                && owner?.Turns.Count(t => t.RetryOfOperationId is null) == 1)
            {
                sb.AppendLine("The coordinator receives each batch of successful results for review. Report your own result directly.");
            }
            sb.AppendLine("To assign work, put /handoff @MemberName task description on its own line. One task per member per reply.");
            sb.AppendLine("Use the plan's task ID first when available. Never repeat an assigned task or merely announce that you dispatched it.");
            sb.AppendLine(autoHandoffOnMention && !message.IsCoordinatorSummary
                ? "Ordinary @mentions also invite members who have not participated in this request."
                : "Ordinary @mentions do not dispatch work. Do not delegate greetings or work already assigned.");
        }

        if (!string.IsNullOrWhiteSpace(activeAssignmentsBlock))
        {
            sb.AppendLine();
            sb.AppendLine(activeAssignmentsBlock.TrimEnd());
        }

        if (!string.IsNullOrWhiteSpace(incrementalContextJson) && incrementalContextJson != "[]")
        {
            sb.AppendLine();
            sb.AppendLine("<quoted_room_history>");
            sb.AppendLine(incrementalContextJson);
            sb.AppendLine("</quoted_room_history>");
        }

        sb.AppendLine();
        if (message.IsCoordinatorSummary)
        {
            sb.AppendLine("[Coordinator review]");
            sb.Append("Original owner request: ").AppendLine(originalOwnerMessage?.Text);
            sb.AppendLine("Review the results against the owner's plan. If finished or blocked, summarize and stop. Do not invent extra work.");
            if (collabMode == BotGroupCollabMode.OrchestratorLed)
            {
                sb.AppendLine("If a required step remains and is ready, use /handoff now. You may assign the same member a different task.");
            }
        }
        else if (message.IsMentionHandoff && !string.IsNullOrWhiteSpace(message.RequesterBotName))
        {
            sb.Append("[Handoff from ").Append(BotGroupMentionParser.FormatMention(message.RequesterBotName)).AppendLine("]");
            if (originalOwnerMessage is not null && !string.IsNullOrWhiteSpace(originalOwnerMessage.Text))
            {
                sb.Append("Original owner request: ").AppendLine(originalOwnerMessage.Text);
            }
            if (!string.IsNullOrWhiteSpace(message.HandoffContent))
            {
                sb.Append("Assignment: ").AppendLine(message.HandoffContent);
            }
            sb.AppendLine("Use the quoted room history for context and respond directly.");
        }
        else
        {
            sb.AppendLine("[Message from Owner]");
            sb.AppendLine(message.Text);
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Selects the longest contiguous suffix of <paramref name="entries"/> whose JSON representation fits within
    /// <see cref="MaxContextChars"/> (always preserving at least <paramref name="keptTailCount"/> trailing entries).
    /// Walks backwards once in O(K) where K is only the entries that fit inside the budget.
    /// </summary>
    public static string FitEntriesJson(IReadOnlyList<ContextEntry> entries, int keptTailCount = 0)
    {
        if (entries.Count == 0) return "[]";
        var kept = Math.Clamp(keptTailCount, 0, entries.Count);
        var mandatoryStart = entries.Count - kept;

        // Serialize entries backwards from the newest entry, stopping as soon as adding an older entry exceeds the budget.
        var scratch = new ArrayBufferWriter<byte>(Math.Min(entries.Count * 256, MaxContextChars + 4096));
        List<(int Offset, int Length)> spans = [with(capacity: Math.Min(entries.Count, 32))];
        var totalChars = 2; // '[' and ']'
        var includedCount = 0;

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var offset = scratch.WrittenCount;
            WriteEntryUtf8(scratch, entries[i]);
            var byteLen = scratch.WrittenCount - offset;
            var entryChars = Encoding.UTF8.GetCharCount(scratch.WrittenSpan.Slice(offset, byteLen));
            var addedChars = (includedCount > 0 ? 1 : 0) + entryChars;

            if (i < mandatoryStart && totalChars + addedChars > MaxContextChars)
            {
                break;
            }

            spans.Add((offset, byteLen));
            totalChars += addedChars;
            includedCount++;
        }

        if (spans.Count == 0) return "[]";

        var totalBytes = 2 + (spans.Count - 1);
        for (var i = 0; i < spans.Count; i++)
        {
            totalBytes += spans[i].Length;
        }

        var output = new ArrayBufferWriter<byte>(totalBytes);
        var dst = output.GetSpan(totalBytes);
        var pos = 0;
        dst[pos++] = (byte)'[';
        var src = scratch.WrittenSpan;
        for (var i = spans.Count - 1; i >= 0; i--)
        {
            if (i < spans.Count - 1)
            {
                dst[pos++] = (byte)',';
            }
            var (offset, length) = spans[i];
            src.Slice(offset, length).CopyTo(dst.Slice(pos, length));
            pos += length;
        }
        dst[pos++] = (byte)']';
        output.Advance(pos);

        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static int MeasureSingleEntryArrayChars(
        ArrayBufferWriter<byte> buffer,
        string authorKind,
        string? authorId,
        string authorName,
        string text)
    {
        buffer.Clear();
        WriteEntryUtf8(buffer, new ContextEntry(authorKind, authorId, authorName, text));
        return 2 + Encoding.UTF8.GetCharCount(buffer.WrittenSpan);
    }

    private static void WriteEntryUtf8(ArrayBufferWriter<byte> buffer, ContextEntry e)
    {
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("authorKind", e.AuthorKind);
        if (!string.IsNullOrWhiteSpace(e.AuthorId)) writer.WriteString("authorId", e.AuthorId);
        writer.WriteString("authorName", e.AuthorName);
        writer.WriteString("text", e.Text);
        writer.WriteEndObject();
    }

    private static string Excerpt(string source, int at, int before, int after)
    {
        if (string.IsNullOrEmpty(source)) return "";
        var safeAt = Math.Clamp(at, 0, source.Length);
        var from = Math.Max(0, safeAt - before);
        var to = Math.Min(source.Length, safeAt + after);
        var prefix = from > 0 ? "…" : "";
        var suffix = to < source.Length ? "…" : "";
        return $"{prefix}{source[from..to]}{suffix}";
    }

    private static List<ContextEntry> ParseEntriesJson(string json)
    {
        var result = new List<ContextEntry>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var kind = el.TryGetProperty("authorKind", out var k) ? k.GetString() ?? "bot" : "bot";
                var id = el.TryGetProperty("authorId", out var i) ? i.GetString() : null;
                var name = el.TryGetProperty("authorName", out var n) ? n.GetString() ?? "Bot" : "Bot";
                var text = el.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                result.Add(new ContextEntry(kind, id, name, text));
            }
        }
        catch (JsonException)
        {
        }
        return result;
    }
}
