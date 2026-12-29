using System.Text.RegularExpressions;

namespace Octopus.Core.Bots;

public static partial class BotGroupMentionParser
{
    // A ticket is an assignment identity only at the start of the task. References in reports and future steps don't count.
    [GeneratedRegex(@"^[ \t:：,，*_\u0060]*(?:(?:任务包?|task)[ \t:：]+)?" +
        @"(?<id>[a-z0-9]+(?:-[a-z0-9]+)*-[0-9]+)(?=$|[\s:：,，.。*_\u0060])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskNumberRegex();

    [GeneratedRegex(
        @"^(?:(?:现已?|已)?(?:正式)?(?:下发|派发|指派)(?:给你)?[\s，。,:：]*)?请(?:你)?(?:立即|马上|现在|直接)?(?:开始|执行|实现|接手|处理|编码|开发|完成)" +
        @"|^(?:(?:is )?(?:now |officially )?(?:assigned|issued)(?: to you)?[\s.,:]+)?please (?:start|begin|implement|execute|work on)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskDirectiveRegex();

    private static Match? TaskNumber(string text)
    {
        var match = TaskNumberRegex().Match(text);
        return match.Success && match.Groups["id"].Value.Any(char.IsAsciiLetter) ? match : null;
    }

    public static bool SameAssignment(string? previous, string task)
    {
        if (string.IsNullOrWhiteSpace(previous)) return false;
        if (previous.AsSpan().Trim().SequenceEqual(task.AsSpan().Trim())) return true;
        return TaskNumber(task) is { } current && TaskNumber(previous) is { } prior
            && string.Equals(current.Groups["id"].Value, prior.Groups["id"].Value, StringComparison.OrdinalIgnoreCase);
    }

    private static Match? NumberedInstruction(string header)
    {
        if (TaskNumber(header) is not { } label) return null;
        var directive = header.AsSpan(label.Length).TrimStart(" \t*_\u0060,，:：");
        return TaskDirectiveRegex().IsMatch(directive) ? label : null;
    }

    // Use a short task label in the timeline and review context. The assignee still receives the full instructions.
    public static string AssignmentTitle(string task)
    {
        var lines = task.AsSpan().Trim().EnumerateLines();
        if (!lines.MoveNext()) return "";
        var header = lines.Current.ToString();
        if (NumberedInstruction(header) is not { } label) return header;

        var id = label.Groups["id"].Value;
        while (lines.MoveNext())
        {
            var line = lines.Current.Trim();
            if (line.IsEmpty) continue;
            var colon = line.IndexOfAny(':', '：');
            if (colon < 0) break;
            var key = line[..colon].Trim(" \t*");
            if (!key.SequenceEqual("任务") && !key.Equals("Task", StringComparison.OrdinalIgnoreCase)) break;
            var title = line[(colon + 1)..].Trim(" \t*");
            if (!title.IsEmpty) return string.Concat(id, " ", title);
            break;
        }

        return id;
    }

    // Accept a directly addressed, numbered instruction even when the model used prose instead of /handoff.
    // Match the original line, never a quote/code-masked string whose missing words could reverse the intent.
    private static string? TryReadNumberedAssignment(string reply, ReadOnlySpan<char> prefix, int mentionEnd)
    {
        if (!prefix.IsEmpty && !prefix.SequenceEqual("**")) return null;
        var tail = reply.AsSpan(mentionEnd);
        var end = tail.IndexOfAny('\r', '\n');
        var header = end < 0 ? tail : tail[..end];
        if (header.IsEmpty || NumberedInstruction(header.ToString()) is null) return null;

        // Keep the brief and numbered steps together, stopping before a separate addressee or command.
        while (end >= 0)
        {
            var next = tail[(end + 1)..];
            var body = next.TrimStart(" \t");
            if (body.StartsWith("/handoff ", StringComparison.Ordinal) || body.TrimStart('*') is ['@' or '＠', ..])
            {
                tail = tail[..end];
                break;
            }
            var lineBreak = next.IndexOfAny('\r', '\n');
            if (lineBreak < 0) break;
            end += lineBreak + 1;
        }

        return BotGroupContextBuilder.ExtractHandoffContent(tail.ToString());
    }
}
