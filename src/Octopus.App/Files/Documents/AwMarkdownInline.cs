using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using AwA.Arc.RichTextEditor;

namespace Octopus.App.Files.Documents;

/// <summary>
/// Inline Markdown to rich text runs and back. Arc's own converter writes every run on its own, so bold text around
/// inline code comes back broken; this writer nests the marks instead. Text that does not survive the round trip is
/// kept as literal source, which looks plainer in the editor but cannot be damaged by an edit.
/// </summary>
internal static class AwMarkdownInline
{
    // Stand-ins for whitespace that the converter would collapse or trim (private use area, one per character).
    private const char NewLineMark = '\uE000';
    private const char SpaceMark = '\uE001';
    private const char TabMark = '\uE002';

    /// <summary>Text with none of these has no inline syntax to parse.</summary>
    private static readonly SearchValues<char> MarkerCharacters = SearchValues.Create("*_~`[<");

    /// <summary>The marks Markdown can express, outermost first when several start at the same place.</summary>
    private static readonly RichTextMarks[] MarkOrder =
    [
        RichTextMarks.Bold,
        RichTextMarks.Italic,
        RichTextMarks.Strikethrough,
        RichTextMarks.Underline,
        RichTextMarks.Highlight,
        RichTextMarks.Superscript,
        RichTextMarks.Subscript,
    ];

    /// <summary>Parses inline Markdown (lines separated by <c>\n</c>) into runs that <see cref="Write"/> turns back into the same text.</summary>
    public static ImmutableArray<RichTextRun> Parse(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        if (!text.AsSpan().ContainsAny(MarkerCharacters))
        {
            return Literal(text);
        }

        if (text.AsSpan().ContainsAny(NewLineMark, SpaceMark, TabMark) || text.Contains('\0') || HasEscapedMarker(text))
        {
            return Literal(text);
        }

        // A one-line quote is the only public way to have the converter parse inline text and nothing else.
        var blocks = RichTextMarkdownConverter.FromMarkdown("> " + ProtectWhitespace(text)).Blocks;
        if (blocks.Length != 1)
        {
            return Literal(text);
        }

        var runs = RichTextRun.Normalize(blocks[0].Runs.Select(static run => run with { Text = RestoreWhitespace(run.Text) }));
        return SameContent(text, Write(runs)) ? runs : Literal(text);
    }

    public static ImmutableArray<RichTextRun> Literal(string text) => text.Length == 0 ? [] : [new RichTextRun(text)];

    /// <summary>Writes runs as inline Markdown with properly nested marks.</summary>
    public static string Write(ImmutableArray<RichTextRun> runs)
    {
        if (runs.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        var output = new StringBuilder();
        var open = new List<Span>();
        for (var i = 0; i < runs.Length; i++)
        {
            var run = runs[i];
            var isCode = run.Marks.HasFlag(RichTextMarks.InlineCode);
            var wanted = SpansOf(run);
            if (!isCode && string.IsNullOrWhiteSpace(run.Text))
            {
                // Marks on bare whitespace mean nothing, and "** **" is not even valid Markdown.
                wanted.RemoveAll(span => !open.Contains(span));
            }

            var keep = 0;
            while (keep < open.Count && wanted.Contains(open[keep]))
            {
                keep++;
            }

            CloseTo(output, open, keep);

            var text = run.Text;
            var toOpen = wanted.Where(span => !open.Contains(span)).ToList();
            if (toOpen.Count > 0)
            {
                if (!isCode)
                {
                    // A mark cannot start with whitespace: "** a**" is not bold.
                    var lead = text.Length - text.AsSpan().TrimStart().Length;
                    output.Append(text, 0, lead);
                    text = text[lead..];
                }

                // The mark that lasts longest goes outermost, so the shorter ones close inside it.
                foreach (var span in toOpen.OrderByDescending(span => ReachOf(runs, i, span)))
                {
                    output.Append(span.Opener);
                    open.Add(span);
                }
            }

            output.Append(isCode ? CodeSpan(text) : text);
        }

        CloseTo(output, open, 0);
        return output.ToString();
    }

    private static void CloseTo(StringBuilder output, List<Span> open, int keep)
    {
        if (open.Count <= keep)
        {
            return;
        }

        // Nor can it end with whitespace: that moves behind the closing mark.
        var end = output.Length;
        while (end > 0 && char.IsWhiteSpace(output[end - 1]))
        {
            end--;
        }

        var tail = output.ToString(end, output.Length - end);
        output.Length = end;
        for (var i = open.Count - 1; i >= keep; i--)
        {
            output.Append(open[i].Closer);
        }

        output.Append(tail);
        open.RemoveRange(keep, open.Count - keep);
    }

    private static int ReachOf(ImmutableArray<RichTextRun> runs, int start, Span span)
    {
        var end = start;
        while (end < runs.Length && SpansOf(runs[end]).Contains(span))
        {
            end++;
        }

        return end - start;
    }

    private static List<Span> SpansOf(RichTextRun run)
    {
        var spans = new List<Span>(2);
        if (!string.IsNullOrWhiteSpace(run.LinkUrl))
        {
            spans.Add(new Span("[", $"]({run.LinkUrl})"));
        }

        foreach (var mark in MarkOrder)
        {
            if (!run.Marks.HasFlag(mark))
            {
                continue;
            }

            spans.Add(mark switch
            {
                RichTextMarks.Bold => new Span("**", "**"),
                RichTextMarks.Italic => new Span("*", "*"),
                RichTextMarks.Strikethrough => new Span("~~", "~~"),
                RichTextMarks.Underline => new Span("<u>", "</u>"),
                RichTextMarks.Highlight => new Span("<mark>", "</mark>"),
                RichTextMarks.Superscript => new Span("<sup>", "</sup>"),
                _ => new Span("<sub>", "</sub>"),
            });
        }

        return spans;
    }

    private static string CodeSpan(string text)
    {
        if (!text.Contains('`'))
        {
            return $"`{text}`";
        }

        var fence = new string('`', LongestRun(text, '`') + 1);
        var pad = text.StartsWith('`') || text.EndsWith('`') ? " " : string.Empty;
        return $"{fence}{pad}{text}{pad}{fence}";
    }

    internal static int LongestRun(string text, char wanted)
    {
        var longest = 0;
        var current = 0;
        foreach (var c in text)
        {
            current = c == wanted ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    /// <summary>
    /// True when the rewrite says the same thing: identical, or only with <c>_x_</c> spelled <c>*x*</c> or marks nested the
    /// other way round. In the latter case the rewrite must not have lost or added a single character.
    /// </summary>
    private static bool SameContent(string source, string written)
    {
        if (string.Equals(source, written, StringComparison.Ordinal))
        {
            return true;
        }

        return source.Length == written.Length
            && string.Equals(WithoutEmphasis(source), WithoutEmphasis(written), StringComparison.Ordinal);
    }

    private static string WithoutEmphasis(string text) =>
        text.Replace("*", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);

    private static bool HasEscapedMarker(string text)
    {
        for (var i = text.IndexOf('\\'); i >= 0 && i + 1 < text.Length; i = text.IndexOf('\\', i + 1))
        {
            if ("\\*_~`[]<".Contains(text[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static string ProtectWhitespace(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = text[i] switch
            {
                '\n' => NewLineMark,
                '\t' => TabMark,
                ' ' when i == 0 || i == text.Length - 1 || char.IsWhiteSpace(text[i - 1]) || char.IsWhiteSpace(text[i + 1]) => SpaceMark,
                var c => c,
            };
        }

        return new string(chars);
    }

    private static string RestoreWhitespace(string text) =>
        text.Replace(NewLineMark, '\n').Replace(SpaceMark, ' ').Replace(TabMark, '\t');

    private readonly record struct Span(string Opener, string Closer);
}
