namespace Octopus.App.Common.Mentions;

/// <summary>
/// Turns text selected in a conversation into a Markdown quote block (<c>&gt; line</c>) and puts it into a draft.
/// </summary>
public static class QuoteText
{
    /// <summary>Longest selection quoted whole; more is cut and ends with <see cref="Ellipsis"/>.</summary>
    public const int MaxChars = 4000;

    public const string Ellipsis = "…";

    /// <summary>
    /// The quote block for <paramref name="selection"/>: every line behind <c>&gt; </c> (empty lines behind a bare
    /// <c>&gt;</c>, so the block stays one quote and code fences and lists inside it keep their shape). Empty for a
    /// blank selection.
    /// </summary>
    public static string Format(string? selection, int maxChars = MaxChars)
    {
        if (string.IsNullOrWhiteSpace(selection)) return "";
        var text = selection.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
        if (text.Length == 0) return "";

        var truncated = text.Length > maxChars;
        if (truncated) text = text[..maxChars].TrimEnd();

        var lines = text.Split('\n');
        var quoted = lines.Select(static line => line.Length == 0 ? ">" : "> " + line.TrimEnd());
        var block = string.Join('\n', quoted);
        return truncated ? block + "\n> " + Ellipsis : block;
    }

    /// <summary>
    /// Inserts <paramref name="quote"/> into <paramref name="draft"/> at <paramref name="caret"/> on lines of its own,
    /// followed by an empty line. The returned caret is on that empty line, under the quote, ready for the follow-up.
    /// </summary>
    public static MentionRepair Insert(string? draft, int caret, string quote)
    {
        draft ??= "";
        if (quote.Length == 0) return new MentionRepair(draft, Math.Clamp(caret, 0, draft.Length));

        caret = Math.Clamp(caret, 0, draft.Length);
        var before = draft[..caret];
        var after = draft[caret..];
        var lead = before.Length == 0 || before.EndsWith('\n') ? "" : "\n";
        // A quote only ends at an empty line; without one the follow-up would read as part of the quote.
        var inserted = lead + quote + "\n\n";
        return new MentionRepair(before + inserted + after, before.Length + inserted.Length);
    }
}
