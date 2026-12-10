using System.Net;
using System.Text;

namespace Octopus.App.Common;

/// <summary>
/// The readable text of a rich clipboard payload: the HTML fragment Octopus generates for a message, selection or code
/// block, with every tag dropped. A rich copy puts this on the plain-text half of the clipboard (#303), so pasting into
/// an editor, a terminal or a browser address bar yields the text the person selected instead of its Markdown source —
/// no <c>**bold**</c>, no <c>`code`</c>, no <c>```</c> fences — while "Copy as Markdown" still writes the source.
/// </summary>
public static class ClipboardPlainText
{
    private static readonly HashSet<string> LineTags = new(StringComparer.Ordinal)
    {
        "div", "section", "article", "blockquote", "pre", "hr", "table", "thead", "tbody", "tr", "dt", "dd", "ul", "ol", "dl",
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

        return Normalize(text.ToString());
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

    /// <summary>Trims the ends, cuts the runs of blank lines to one and never leaves a tab or space at a line end.</summary>
    private static string Normalize(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new StringBuilder(text.Length);
        var blank = 0;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\t', ' ');
            if (line.Length == 0)
            {
                blank++;
                continue;
            }
            if (result.Length > 0)
            {
                result.Append('\n');
                if (blank > 0) result.Append('\n');
            }
            blank = 0;
            result.Append(line);
        }
        return result.ToString();
    }
}
