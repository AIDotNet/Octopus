using System.Net;
using System.Text;

namespace Octopus.App.Common;

/// <summary>
/// The readable text of a rich clipboard payload: the HTML fragment Octopus generates for a message, selection or code
/// block, with every tag dropped. A rich copy puts this on the plain-text half of the clipboard (#303), so pasting into
/// an editor, a terminal or a browser address bar yields the text the person selected instead of its Markdown source —
/// no <c>**bold**</c>, no <c>`code`</c>, no <c>```</c> fences — while "Copy as Markdown" still writes the source.
/// <para>
/// Code blocks keep their lines exactly as they are, including runs of blank lines and blank lines at either end: the
/// blank-line tidying below never reaches inside a <c>&lt;pre&gt;</c>.
/// </para>
/// </summary>
public static class ClipboardPlainText
{
    private static readonly HashSet<string> LineTags = new(StringComparer.Ordinal)
    {
        "div", "section", "article", "blockquote", "hr", "table", "thead", "tbody", "tr", "dt", "dd", "ul", "ol", "dl",
    };

    private static readonly HashSet<string> ParagraphTags = new(StringComparer.Ordinal)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6",
    };

    /// <summary>
    /// The text of <paramref name="htmlFragment"/> without markup, or <paramref name="fallback"/> when there is no HTML to
    /// read (a plain-text payload). Links keep their text, code blocks keep their lines, table cells keep a tab between
    /// them, and list items keep a leading <c>- </c> so the structure survives as text.
    /// </summary>
    public static string FromHtml(string? htmlFragment, string fallback)
    {
        if (string.IsNullOrWhiteSpace(htmlFragment)) return fallback;

        var text = new StringBuilder(htmlFragment.Length);
        var verbatim = new List<(int Start, int End)>();
        var preDepth = 0;
        var preStart = 0;
        var position = 0;
        while (position < htmlFragment.Length)
        {
            if (htmlFragment[position] != '<')
            {
                var next = htmlFragment.IndexOf('<', position);
                if (next < 0) next = htmlFragment.Length;
                text.Append(WebUtility.HtmlDecode(htmlFragment[position..next]));
                position = next;
                continue;
            }

            var close = htmlFragment.IndexOf('>', position);
            if (close < 0) break;
            var closing = htmlFragment[position + 1] == '/';
            var name = TagName(htmlFragment, position + 1, close);
            position = close + 1;

            if (name == "pre")
            {
                if (!closing)
                {
                    if (preDepth++ == 0)
                    {
                        EnsureBreak(text, 2);
                        preStart = text.Length;
                    }
                }
                else if (preDepth > 0 && --preDepth == 0)
                {
                    verbatim.Add((preStart, text.Length));
                    EnsureBreak(text, 2);
                }
                continue;
            }
            if (preDepth > 0)
            {
                // Inside a code block only the text matters: no layout tags, no blank-line tidying.
                if (name == "br") text.Append('\n');
                continue;
            }

            switch (name)
            {
                case "br":
                    EnsureBreak(text, 1);
                    break;
                case "li":
                    EnsureBreak(text, 1);
                    if (!closing) text.Append("- ");
                    break;
                case "td" or "th":
                    if (!closing && text.Length > 0 && text[^1] is not ('\n' or '\t'))
                    {
                        text.Append('\t');
                    }
                    break;
                default:
                    // Opening and closing a paragraph both ask for a blank line; EnsureBreak never adds more than asked,
                    // so "<p>a</p><p>b</p>" reads as two paragraphs while "<p>a<br>b</p>" keeps a single line break.
                    if (ParagraphTags.Contains(name)) EnsureBreak(text, 2);
                    else if (LineTags.Contains(name)) EnsureBreak(text, 1);
                    break;
            }
        }

        // An unclosed <pre> (truncated HTML) keeps its content verbatim to the end.
        if (preDepth > 0 && preStart < text.Length) verbatim.Add((preStart, text.Length));

        return Normalize(text.ToString(), verbatim);
    }

    private static string TagName(string html, int start, int end)
    {
        // "</p>" closes p; "<p class=..." opens p; the name is the same for both.
        var nameStart = start;
        if (nameStart < end && html[nameStart] == '/') nameStart++;
        var nameEnd = nameStart;
        while (nameEnd < end && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] is '-' or ':')) nameEnd++;
        return html[nameStart..nameEnd].ToLowerInvariant();
    }

    /// <summary>Makes the text end with at least <paramref name="count"/> line breaks; nothing is added at the start.</summary>
    private static void EnsureBreak(StringBuilder text, int count)
    {
        if (text.Length == 0) return;
        var trailing = 0;
        for (var i = text.Length - 1; i >= 0 && trailing < count && text[i] == '\n'; i--) trailing++;
        for (; trailing < count; trailing++) text.Append('\n');
    }

    /// <summary>
    /// Trims the ends, cuts the runs of blank lines to one and never leaves a tab or space at a line end — except inside
    /// the <paramref name="verbatim"/> ranges (code blocks), which are copied character for character.
    /// </summary>
    private static string Normalize(string text, List<(int Start, int End)> verbatim)
    {
        var lineStarts = new List<int>(text.Length / 24 + 1) { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') lineStarts.Add(i + 1);
        }

        var result = new StringBuilder(text.Length);
        var pendingBlank = 0;
        var wroteAny = false;
        for (var i = 0; i < lineStarts.Count; i++)
        {
            var start = lineStarts[i];
            var end = i + 1 < lineStarts.Count ? lineStarts[i + 1] - 1 : text.Length;
            var line = text[start..end];
            if (IsVerbatim(verbatim, start))
            {
                if (wroteAny)
                {
                    result.Append('\n');
                    if (pendingBlank > 0) result.Append('\n');
                }
                pendingBlank = 0;
                wroteAny = true;
                result.Append(line);
                continue;
            }

            var trimmed = line.TrimEnd('\t', ' ');
            if (trimmed.Length == 0)
            {
                if (!wroteAny) continue;
                pendingBlank++;
                continue;
            }
            if (wroteAny)
            {
                result.Append('\n');
                if (pendingBlank > 0) result.Append('\n');
            }
            pendingBlank = 0;
            wroteAny = true;
            result.Append(trimmed);
        }
        return result.ToString();
    }

    private static bool IsVerbatim(List<(int Start, int End)> ranges, int offset)
    {
        foreach (var (start, end) in ranges)
        {
            if (offset >= start && offset < end) return true;
        }
        return false;
    }
}
