using System.Text;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Forking without help from the agent: the new conversation shows the entries it was forked from and hands them to its
/// agent together with the first prompt, as a fork of a local tab does.
/// </summary>
public sealed partial class HeadlessAcpConversation
{
    /// <summary>Only says that there is a handoff; a device words the banner in its own language.</summary>
    private const string PendingHandoffNotice = "The earlier conversation is sent along with the next prompt.";

    private const string HandoffStart = "<session_handoff>";
    private const string HandoffEnd = "</session_handoff>";
    private const int MaxHandoffChars = 12_000;
    private const int MaxHandoffTurnChars = 1_500;
    private const int MaxHandoffToolChars = 180;

    // Guarded by _gate.
    private string? _pendingHandoff;
    private bool _handoffTried;

    /// <summary>True when the agent itself can fork the session it runs now.</summary>
    internal bool CanForkSession
    {
        get
        {
            lock (_gate)
            {
                return _session is { IsConnected: true } session
                    && session.Initialized?.AgentCapabilities?.SessionCapabilities?.SupportsFork == true;
            }
        }
    }

    /// <summary>Copies the settled conversation up to and including <paramref name="upToEntryId"/>, or all of it.</summary>
    internal List<AcpEntryMessage> CopyEntries(string? upToEntryId)
    {
        lock (_gate)
        {
            var count = _entries.Count;
            if (upToEntryId is not null)
            {
                count = _entries.FindIndex(e => string.Equals(e.Id, upToEntryId, StringComparison.Ordinal)) + 1;
                if (count == 0)
                {
                    throw new RemoteException(RemoteMethods.NotFound, "The message to fork from is no longer part of the conversation.");
                }
            }

            // A question that still waits for an answer can only be answered where it was asked.
            return
            [
                .. _entries.Take(count)
                    .Where(static e => e.Permission is not { IsResolved: false } && e.Question is not { IsResolved: false })
                    .Select(CloneEntry),
            ];
        }
    }

    /// <summary>Starts this conversation, which has none of its own yet, from a copy of another one.</summary>
    internal void SeedFrom(IReadOnlyList<AcpEntryMessage> entries, string sourceName)
    {
        lock (_gate)
        {
            if (_entries.Count > 0 || !string.IsNullOrWhiteSpace(_resumeSessionId))
            {
                throw new InvalidOperationException("Only a conversation that has not started can be seeded.");
            }

            string? previousId = null;
            foreach (var entry in entries)
            {
                entry.Id = NextEntryIdLocked();
                entry.AfterId = previousId;
                entry.IsStreaming = false;
                foreach (var block in entry.Blocks ?? [])
                {
                    block.Id = NextBlockIdLocked();
                    block.IsStreaming = false;
                }

                previousId = entry.Id;
                AppendEntryLocked(entry);
            }

            _pendingHandoff = Blank(BuildHandoff(entries, sourceName, _project.Path));
        }
    }

    private static string WithHandoff(string? handoff, string prompt) => handoff is null ? prompt : $"{handoff}\n\n{prompt}";

    /// <summary>A failed prompt may never have reached the agent, so what it carried goes with the next one again.</summary>
    private void RestoreHandoff(string? handoff, AcpEntryMessage userEntry)
    {
        if (handoff is null)
        {
            return;
        }

        lock (_gate)
        {
            // Cleared in the meantime: the new conversation has nothing to do with it.
            if (_disposed || !_entries.Contains(userEntry))
            {
                return;
            }

            _pendingHandoff ??= handoff;
        }

        Broadcast(new AcpUpdateMessage { ItemId = _item.Id, PendingHandoffBanner = PendingHandoffNotice });
    }

    /// <summary>The agent stores the handoff as part of the first prompt; people only see what they wrote.</summary>
    private static string WithoutHandoff(string text)
    {
        if (!text.StartsWith(HandoffStart, StringComparison.Ordinal))
        {
            return text;
        }

        var end = text.IndexOf(HandoffEnd, StringComparison.Ordinal);
        return end < 0 ? text : text[(end + HandoffEnd.Length)..].TrimStart();
    }

    private static string BuildHandoff(IReadOnlyList<AcpEntryMessage> entries, string sourceName, string workingDirectory)
    {
        var blocks = new List<string>(entries.Count * 2);
        var changedFiles = new SortedSet<string>(StringComparer.Ordinal);
        string? goal = null;
        foreach (var entry in entries)
        {
            switch (entry.Kind)
            {
                case AcpEntryKinds.User:
                    var said = Blank(entry.Text?.Trim())
                        ?? (entry.Attachments is { Count: > 0 } files ? $"[Attachments: {string.Join(", ", files)}]" : null);
                    if (said is not null)
                    {
                        goal ??= said;
                        blocks.Add($"**User:**\n{ShortenForHandoff(said, MaxHandoffTurnChars)}");
                    }

                    break;
                case AcpEntryKinds.Assistant:
                    // Thoughts are left out: one model's private reasoning only misleads the next.
                    foreach (var tool in entry.Tools ?? [])
                    {
                        if (tool.Diff is { Count: > 0 } && Blank(tool.Path) is { } path)
                        {
                            changedFiles.Add(path);
                        }

                        var target = (Blank(tool.Command) ?? Blank(tool.Path))?.ReplaceLineEndings(" ");
                        var exit = tool.ExitCode is { } code && code != 0 ? $" [exit {code}]" : string.Empty;
                        blocks.Add(ShortenForHandoff(target is null ? $"- {tool.Title}" : $"- {tool.Title}: {target}", MaxHandoffToolChars) + exit);
                    }

                    if (ReplyOf(entry) is { } reply)
                    {
                        blocks.Add($"**{Blank(entry.AgentName) ?? "Assistant"}:**\n{ShortenForHandoff(reply, MaxHandoffTurnChars)}");
                    }

                    break;
            }
        }

        if (blocks.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder()
            .AppendLine(HandoffStart)
            .AppendLine($"Forked conversation handoff from {sourceName} in `{workingDirectory}`. Continue from the context below.");
        if (goal is not null)
        {
            text.AppendLine().AppendLine("### Goal").AppendLine(ShortenForHandoff(goal, MaxHandoffTurnChars));
        }

        if (changedFiles.Count > 0)
        {
            text.AppendLine().AppendLine("### Changed Files");
            foreach (var file in changedFiles.Take(40))
            {
                text.AppendLine($"- `{file}`");
            }
        }

        // The latest turns matter most, so the oldest are what a long conversation loses.
        var room = MaxHandoffChars - text.Length - HandoffEnd.Length - 64;
        var first = blocks.Count;
        while (first > 0 && room - blocks[first - 1].Length - 2 >= 0)
        {
            room -= blocks[--first].Length + 2;
        }

        text.AppendLine().AppendLine("### Conversation");
        if (first > 0)
        {
            text.AppendLine($"({first} earlier items omitted)");
        }

        foreach (var block in blocks.Skip(first))
        {
            text.AppendLine().AppendLine(block);
        }

        return text.Append(HandoffEnd).ToString();
    }

    private static string? ReplyOf(AcpEntryMessage entry)
    {
        var markdown = entry.Blocks?
            .Where(static b => string.Equals(b.Kind, AcpBlockKinds.Markdown, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(b.Text))
            .Select(static b => b.Text!.Trim())
            .ToList();
        return markdown is { Count: > 0 } ? string.Join("\n\n", markdown) : Blank(entry.Text?.Trim());
    }

    // The text may quote the markers itself, which would end the handoff early.
    private static string ShortenForHandoff(string text, int maxChars)
    {
        var safe = text.Replace(HandoffStart, string.Empty, StringComparison.Ordinal).Replace(HandoffEnd, string.Empty, StringComparison.Ordinal);
        return safe.Length <= maxChars ? safe : safe[..maxChars] + "…";
    }
}
