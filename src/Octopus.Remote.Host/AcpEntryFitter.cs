using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.Remote.Host;

/// <summary>
/// Makes the entries of a GUI conversation fit in one frame. Older entries go first (a device reads them page by page
/// with <c>acp/history</c>); only when the ones that must stay are still too large are their texts shortened.
/// </summary>
internal static class AcpEntryFitter
{
    // Below this many characters everything fits raw: JSON takes at most six bytes for one.
    private const int CertainlyFitsChars = 100_000;
    // Room for the envelope around the payload ("id", "method").
    private const int EnvelopeBytes = 256;
    // The longest text, tool output and diff kept at each step, in characters.
    private static readonly int[] Limits = [2048, 512, 128, 0];

    /// <summary>How many steps <see cref="Trim(List{AcpEntryMessage}, int)"/> knows, each shorter than the one before.</summary>
    public static int TrimLevels => Limits.Length;

    /// <summary>The entries as they are, or the newest of them (shortened if need be) for which <paramref name="fits"/> says yes.</summary>
    public static List<AcpEntryMessage> Fit(List<AcpEntryMessage> entries, Func<List<AcpEntryMessage>, bool> fits)
    {
        if (entries.Count == 0 || entries.Sum(CharsOf) <= CertainlyFitsChars || fits(entries)) return entries;

        // The reply being written stays: its updates follow, and a device without it could not apply them.
        var streaming = entries.FindIndex(static entry => entry.IsStreaming);
        var fewest = streaming >= 0 ? entries.Count - streaming : 1;
        var kept = entries.GetRange(entries.Count - fewest, fewest);
        if (!fits(kept))
        {
            for (var level = 0; level < TrimLevels; level++)
            {
                var shorter = Trim(kept, level);
                if (fits(shorter)) return shorter;
            }
            return Trim(kept, TrimLevels - 1);
        }

        var low = fewest;
        var high = entries.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (fits(entries.GetRange(entries.Count - middle, middle))) low = middle;
            else high = middle - 1;
        }
        return entries.GetRange(entries.Count - low, low);
    }

    public static bool FitsInFrame<T>(RemoteConnection connection, T message, JsonTypeInfo<T> type)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, type);
        if (payload.Length > connection.MaxPayloadBytes - EnvelopeBytes) return false;
        if (payload.Length <= SecureChannel.MaxMessageLength - EnvelopeBytes) return true;
        if (!FrameCodec.TryPackPooled(new FrameHeader(FrameType.Response, FrameFlags.None, 0), payload, connection.Compression,
                FrameCodec.DefaultThreshold, connection.MaxPayloadBytes, out var buffer, out var length))
        {
            return false;
        }
        ArrayPool<byte>.Shared.Return(buffer);
        return length <= SecureChannel.MaxMessageLength - EnvelopeBytes;
    }

    /// <summary>Copies with shorter texts; the entries themselves are shared with other views and stay as they are.</summary>
    public static List<AcpEntryMessage> Trim(List<AcpEntryMessage> entries, int level)
    {
        var limit = Limits[level];
        return [.. entries.Select(entry => Trim(entry, limit))];
    }

    private static AcpEntryMessage Trim(AcpEntryMessage entry, int limit)
    {
        // What was said matters more than what the tools printed.
        var textLimit = Math.Max(limit * 4, 512);
        var copy = entry.WithBlocks(entry.Blocks?.Select(block => new AcpBlockMessage
        {
            Id = block.Id,
            Kind = block.Kind,
            Text = Head(block.Text, textLimit),
            ToolId = block.ToolId,
            IsStreaming = block.IsStreaming,
            Image = block.Image,
            NoticeKind = block.NoticeKind,
        }).ToList());
        copy.Text = Head(entry.Text, textLimit);
        copy.Thought = Head(entry.Thought, textLimit);
        copy.Notes = entry.Notes?.Select(note => new AcpWorkNoteMessage { Text = Head(note.Text, textLimit) ?? "", BeforeToolIndex = note.BeforeToolIndex }).ToList();
        copy.Tools = entry.Tools?.Select(tool => new AcpToolMessage
        {
            Id = tool.Id,
            Title = Head(tool.Title, 256) ?? "",
            Kind = tool.Kind,
            Status = tool.Status,
            Command = Head(tool.Command, Math.Max(limit, 256)),
            Path = tool.Path,
            Added = tool.Added,
            Removed = tool.Removed,
            ExitCode = tool.ExitCode,
            Output = Tail(tool.Output, limit),
            Diff = TrimDiff(tool.Diff, limit),
        }).ToList();
        return copy;
    }

    private static List<string>? TrimDiff(List<string>? diff, int limit)
    {
        if (diff is null || diff.Sum(static line => line.Length) <= limit) return diff;
        if (limit == 0) return null;
        List<string> kept = [];
        var room = limit;
        foreach (var line in diff)
        {
            if (room <= 0) break;
            var shown = Head(line, Math.Min(room, 256)) ?? "";
            kept.Add(shown);
            room -= shown.Length;
        }
        kept.Add(" …");
        return kept;
    }

    private static string? Head(string? text, int limit)
    {
        if (text is null || text.Length <= limit) return text;
        // Never half of a surrogate pair.
        var end = limit > 0 && char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return string.Concat(text.AsSpan(0, end), "…");
    }

    // A tool's output is its last characters already (AcpLimits.ToolOutputChars).
    private static string? Tail(string? text, int limit)
    {
        if (text is null || text.Length <= limit) return text;
        if (limit == 0) return null;
        var start = text.Length - limit;
        if (char.IsLowSurrogate(text[start])) start++;
        return string.Concat("…", text.AsSpan(start));
    }

    private static long CharsOf(AcpEntryMessage entry)
    {
        // The names and numbers around the texts count too: a thousand tool calls add up without any output.
        const int overhead = 100;
        long chars = overhead + (entry.Text?.Length ?? 0) + (entry.Thought?.Length ?? 0) + (entry.Permission?.Detail?.Length ?? 0);
        foreach (var block in entry.Blocks ?? []) chars += overhead + (block.Text?.Length ?? 0);
        foreach (var note in entry.Notes ?? []) chars += overhead + note.Text.Length;
        foreach (var tool in entry.Tools ?? [])
        {
            chars += overhead + tool.Title.Length + (tool.Command?.Length ?? 0) + (tool.Path?.Length ?? 0) + (tool.Output?.Length ?? 0);
            foreach (var line in tool.Diff ?? []) chars += line.Length + 3;
        }
        return chars;
    }
}
