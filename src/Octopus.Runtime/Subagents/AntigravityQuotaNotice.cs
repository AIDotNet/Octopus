namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Recognizes the terminal quota-exhaustion notice that Antigravity CLI (<c>agy acp</c>) emits as plain assistant text
/// followed by a normal <c>end_turn</c> without a structured error or subagent completion event.
/// </summary>
internal static class AntigravityQuotaNotice
{
    private const string QuotaReachedPrefix = "Individual quota reached.";
    private const int MaxNoticeLines = 3;
    private const int MaxNoticeChars = 280;

    private static readonly string[] ContinuationPrefixes =
    [
        "Resets in ",
        "Resets at ",
        "Resets on ",
        "Quota resets ",
        "Please upgrade ",
        "Upgrade ",
        "Try again ",
        "To continue",
        "Your quota ",
        "Switch to ",
        "Switch ",
    ];

    public static bool IsMatch(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return false;
        }

        var rawLines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var inCodeFence = ComputeCodeFenceMap(rawLines);

        // Trim trailing blank lines (including empty blockquote markers like ">").
        var lastIdx = rawLines.Length - 1;
        while (lastIdx >= 0 && !inCodeFence[lastIdx] && IsBlankNoticeLine(rawLines[lastIdx]))
        {
            lastIdx--;
        }

        if (lastIdx < 0 || inCodeFence[lastIdx])
        {
            return false;
        }

        // Collect up to MaxNoticeLines trailing non-empty lines outside code fences (allowing at most one blank line between notice lines).
        var candidateIndices = new List<int>(MaxNoticeLines);
        var blankRun = 0;
        for (var i = lastIdx; i >= 0 && candidateIndices.Count < MaxNoticeLines; i--)
        {
            if (inCodeFence[i])
            {
                break;
            }

            if (IsBlankNoticeLine(rawLines[i]))
            {
                blankRun++;
                if (blankRun > 1)
                {
                    break;
                }

                continue;
            }

            blankRun = 0;
            candidateIndices.Add(i);
        }

        for (var c = 0; c < candidateIndices.Count; c++)
        {
            var headerIdx = candidateIndices[c];
            if (!TryParseHeaderLine(rawLines[headerIdx], out var hadWarningIcon, out var hadBlockquote, out var remainder))
            {
                continue;
            }

            var totalChars = 0;
            var allValid = true;
            for (var j = headerIdx; j <= lastIdx; j++)
            {
                if (inCodeFence[j])
                {
                    allValid = false;
                    break;
                }

                var trimmed = rawLines[j].Trim();
                totalChars += trimmed.Length;
                if (totalChars > MaxNoticeChars)
                {
                    allValid = false;
                    break;
                }
            }

            if (!allValid)
            {
                continue;
            }

            var hasContinuation = !string.IsNullOrEmpty(remainder);
            if (hasContinuation && !IsValidContinuationText(remainder))
            {
                continue;
            }

            for (var j = headerIdx + 1; j <= lastIdx; j++)
            {
                if (IsBlankNoticeLine(rawLines[j]))
                {
                    continue;
                }

                hasContinuation = true;
                var lineBody = UnwrapDecoration(rawLines[j], out _, out _);
                if (!IsValidContinuationText(lineBody))
                {
                    allValid = false;
                    break;
                }
            }

            if (!allValid)
            {
                continue;
            }

            // A bare "Individual quota reached." line without a warning icon or reset/upgrade text immediately after a
            // prose line ending with ':' is almost certainly quoting the phrase rather than a live quota stop.
            if (!hasContinuation && !hadWarningIcon && !hadBlockquote && HasColonLeadIn(rawLines, inCodeFence, headerIdx))
            {
                return false;
            }

            return true;
        }

        return false;
    }

    private static bool[] ComputeCodeFenceMap(string[] lines)
    {
        var map = new bool[lines.Length];
        var fenceChar = '\0';
        var fenceLen = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var span = StripLeadingBlockquotes(lines[i].AsSpan());
            if (fenceChar == '\0')
            {
                if (TryParseFenceOpen(span, out var openChar, out var openLen))
                {
                    fenceChar = openChar;
                    fenceLen = openLen;
                    map[i] = true;
                }
            }
            else
            {
                map[i] = true;
                if (IsFenceClose(span, fenceChar, fenceLen))
                {
                    fenceChar = '\0';
                    fenceLen = 0;
                }
            }
        }

        return map;
    }

    private static ReadOnlySpan<char> StripLeadingBlockquotes(ReadOnlySpan<char> span)
    {
        span = span.TrimStart();
        while (span.Length > 0 && span[0] == '>')
        {
            span = span[1..].TrimStart();
        }

        return span;
    }

    private static bool TryParseFenceOpen(ReadOnlySpan<char> span, out char fenceChar, out int fenceLen)
    {
        fenceChar = '\0';
        fenceLen = 0;
        if (span.Length < 3 || (span[0] != '`' && span[0] != '~'))
        {
            return false;
        }

        var ch = span[0];
        var count = 0;
        while (count < span.Length && span[count] == ch)
        {
            count++;
        }

        if (count < 3)
        {
            return false;
        }

        // CommonMark: backtick fence info strings cannot contain backticks (that's inline code).
        if (ch == '`' && span[count..].IndexOf('`') >= 0)
        {
            return false;
        }

        fenceChar = ch;
        fenceLen = count;
        return true;
    }

    private static bool IsFenceClose(ReadOnlySpan<char> span, char fenceChar, int fenceLen)
    {
        var count = 0;
        while (count < span.Length && span[count] == fenceChar)
        {
            count++;
        }

        return count >= fenceLen && span[count..].Trim().IsEmpty;
    }

    private static bool IsBlankNoticeLine(string line)
    {
        var span = line.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return true;
        }

        if (span[0] == '>')
        {
            return span[1..].Trim().IsEmpty;
        }

        return false;
    }

    private static bool HasColonLeadIn(string[] lines, bool[] inCodeFence, int headerIdx)
    {
        for (var i = headerIdx - 1; i >= 0; i--)
        {
            if (inCodeFence[i])
            {
                return false;
            }

            var trimmed = lines[i].AsSpan().Trim();
            if (trimmed.IsEmpty)
            {
                continue;
            }

            return trimmed[^1] is ':' or '：';
        }

        return false;
    }

    private static bool TryParseHeaderLine(string line, out bool hadWarningIcon, out bool hadBlockquote, out string remainder)
    {
        remainder = string.Empty;
        var unwrapped = UnwrapDecoration(line, out hadWarningIcon, out hadBlockquote);
        if (!unwrapped.StartsWith(QuotaReachedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = unwrapped.AsSpan(QuotaReachedPrefix.Length);
        // Strip closing emphasis right after the bolded prefix (e.g. "**⚠ Individual quota reached.** Resets in 4h.").
        rest = StripClosingEmphasisMarkers(rest).Trim();
        remainder = rest.ToString();
        return true;
    }

    private static string UnwrapDecoration(string line, out bool hadWarningIcon, out bool hadBlockquote)
    {
        hadWarningIcon = false;
        hadBlockquote = false;
        var span = line.AsSpan().Trim();

        // Allow at most one blockquote prefix ("> ..."); nested quotes ("> > ...") are treated as quoted prose.
        if (span.Length > 0 && span[0] == '>')
        {
            hadBlockquote = true;
            span = span[1..].TrimStart();
        }

        // Unwrap leading Markdown emphasis (** / __ / * / _ — never bullet "* ") and optional warning sign (⚠ / ⚠️).
        var changed = true;
        while (changed && !span.IsEmpty)
        {
            changed = false;

            if (span[0] == '\u26A0')
            {
                hadWarningIcon = true;
                span = span[1..];
                if (!span.IsEmpty && span[0] == '\uFE0F')
                {
                    span = span[1..];
                }

                span = span.TrimStart();
                changed = true;
                continue;
            }

            if (span.StartsWith("**", StringComparison.Ordinal) || span.StartsWith("__", StringComparison.Ordinal))
            {
                var marker = span[..2];
                span = span[2..];
                if (span.EndsWith(marker, StringComparison.Ordinal))
                {
                    span = span[..^2];
                }

                span = span.Trim();
                changed = true;
                continue;
            }

            if ((span[0] == '*' || span[0] == '_') && span.Length > 1 && !char.IsWhiteSpace(span[1]))
            {
                var marker = span[0];
                span = span[1..];
                if (!span.IsEmpty && span[^1] == marker)
                {
                    span = span[..^1];
                }

                span = span.Trim();
                changed = true;
            }
        }

        // Also strip trailing emphasis from multi-line bold/italic blocks (e.g. "Resets in 4h.**").
        while (span.EndsWith("**", StringComparison.Ordinal) || span.EndsWith("__", StringComparison.Ordinal))
        {
            span = span[..^2].TrimEnd();
        }

        if (span.Length > 1 && (span[^1] == '*' || span[^1] == '_') && !char.IsWhiteSpace(span[^2]))
        {
            span = span[..^1].TrimEnd();
        }

        return span.ToString();
    }

    private static ReadOnlySpan<char> StripClosingEmphasisMarkers(ReadOnlySpan<char> span)
    {
        while (true)
        {
            if (span.StartsWith("**", StringComparison.Ordinal) || span.StartsWith("__", StringComparison.Ordinal))
            {
                span = span[2..];
                continue;
            }

            if (!span.IsEmpty && (span[0] == '*' || span[0] == '_'))
            {
                span = span[1..];
                continue;
            }

            return span;
        }
    }

    private static bool IsValidContinuationText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        var start = 0;
        var sawSentence = false;
        while (start < span.Length)
        {
            while (start < span.Length && char.IsWhiteSpace(span[start]))
            {
                start++;
            }

            if (start >= span.Length)
            {
                break;
            }

            var end = FindSentenceEnd(span, start);
            var sentence = span[start..end].Trim();
            if (sentence.IsEmpty)
            {
                start = end;
                continue;
            }

            sawSentence = true;
            if (!MatchesContinuationPrefix(sentence))
            {
                return false;
            }

            start = end;
        }

        return sawSentence;
    }

    private static int FindSentenceEnd(ReadOnlySpan<char> span, int start)
    {
        for (var i = start; i < span.Length; i++)
        {
            if ((span[i] == '.' || span[i] == '!') && (i + 1 == span.Length || char.IsWhiteSpace(span[i + 1])))
            {
                return i + 1;
            }
        }

        return span.Length;
    }

    private static bool MatchesContinuationPrefix(ReadOnlySpan<char> sentence)
    {
        foreach (var prefix in ContinuationPrefixes)
        {
            if (sentence.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
