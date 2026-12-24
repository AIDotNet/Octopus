using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AwA.Arc.RichTextEditor;

namespace Octopus.App.Files.Documents;

/// <summary>
/// A Markdown file as a document for Arc's rich text editor, and back without collateral damage. Every block remembers
/// the source it came from: <see cref="Compose"/> copies untouched blocks verbatim and only writes the edited ones anew,
/// so opening, undoing or changing one paragraph never reformats the rest of the file. Constructs the editor has no
/// block for (front matter, HTML, math) are shown as code blocks holding their source.
/// </summary>
public sealed partial class AwMarkdownRichDocument
{
    /// <summary>The largest file offered to the rich text editor, which lays out every block.</summary>
    public const long MaxEditBytes = 512 * 1024;

    private readonly string _source;
    private readonly string _newLine;
    private readonly List<Segment> _segments;
    private readonly Dictionary<string, int> _indexById;

    /// <summary>The address in the file of every picture shown from another one.</summary>
    private readonly Dictionary<string, string> _imageAddresses;
    private Dictionary<(RichTextBlockKind Kind, string Text), Segment>? _byContent;

    private AwMarkdownRichDocument(string source, List<Segment> segments, Dictionary<string, string> imageAddresses)
    {
        _imageAddresses = imageAddresses;
        _source = source;
        _newLine = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        _segments = segments;
        _indexById = new Dictionary<string, int>(segments.Count, StringComparer.Ordinal);
        for (var i = 0; i < segments.Count; i++)
        {
            _indexById[segments[i].Block.Id] = i;
        }

        Document = new RichTextDocument(segments.Select(static segment => segment.Block));
    }

    /// <summary>What the editor is given to show.</summary>
    public RichTextDocument Document { get; }

    /// <summary>
    /// Reads <paramref name="markdown"/>. <paramref name="resolveImage"/> maps the address of a picture to one the editor
    /// can draw (it only draws <c>data:</c> URIs); the file keeps the original address.
    /// </summary>
    public static AwMarkdownRichDocument Parse(string? markdown, Func<string, string?>? resolveImage = null)
    {
        var source = markdown ?? string.Empty;
        var reader = new Reader(source, resolveImage);
        return new AwMarkdownRichDocument(source, reader.Read(), reader.ImageAddresses);
    }

    /// <summary>Writes an edited version of <see cref="Document"/> as Markdown.</summary>
    public string Compose(RichTextDocument edited)
    {
        ArgumentNullException.ThrowIfNull(edited);

        var output = new StringBuilder(_source.Length + 64);
        var lists = new List<ListLevel>();
        Segment? previous = null;
        RichTextBlock? previousBlock = null;
        var previousIndex = -1;
        var wroteAny = false;

        foreach (var block in edited.Blocks)
        {
            if (block.Kind == RichTextBlockKind.Paragraph && string.IsNullOrWhiteSpace(block.PlainText))
            {
                // Blank paragraphs are how the editor shows room to type; Markdown has no such thing.
                continue;
            }

            var index = _indexById.GetValueOrDefault(block.Id, -1);
            var segment = index >= 0 ? _segments[index] : FindMovedCopy(block);
            var sameKind = segment is not null && segment.Block.Kind == block.Kind;
            if (!wroteAny)
            {
                if (_segments.Count > 0)
                {
                    output.Append(_source, 0, _segments[0].Start);
                }
            }
            else if (sameKind
                && previous is not null
                && index >= 0
                && index == previousIndex + 1
                && previousIndex >= 0
                && previous.Block.Kind == previousBlock!.Kind)
            {
                output.Append(_source, previous.End, segment!.Start - previous.End);
            }
            else
            {
                output.Append(_newLine);
                if (!(block.IsListItem && previousBlock!.IsListItem))
                {
                    output.Append(_newLine);
                }
            }

            if (block.IsListItem)
            {
                WriteListItem(output, lists, block, sameKind ? segment : null);
            }
            else
            {
                if (block.IndentLevel == 0 && string.IsNullOrEmpty(segment?.Indent))
                {
                    lists.Clear();
                }

                if (sameKind && segment!.Block.ContentEquals(block) && !(segment.Style == SegmentStyle.FrontMatter && wroteAny))
                {
                    output.Append(_source, segment.Start, segment.End - segment.Start);
                }
                else
                {
                    AppendGenerated(output, WriteBlock(block, sameKind ? segment : null, lists, isFirst: !wroteAny));
                }
            }

            wroteAny = true;
            previous = segment;
            previousBlock = block;
            previousIndex = index;
        }

        if (!wroteAny)
        {
            return string.Empty;
        }

        if (_segments.Count > 0)
        {
            var end = _segments[^1].End;
            output.Append(_source, end, _source.Length - end);
        }

        return output.ToString();
    }

    /// <summary>A block that was cut, pasted, duplicated or pushed down by Enter has a new id but still is what it was.</summary>
    private Segment? FindMovedCopy(RichTextBlock block)
    {
        if (block.IsListItem || block.IsEmpty)
        {
            return null;
        }

        if (_byContent is null)
        {
            _byContent = [];
            foreach (var segment in _segments)
            {
                if (!segment.Block.IsListItem && segment.Indent.Length == 0)
                {
                    _byContent.TryAdd(ContentKey(segment.Block), segment);
                }
            }
        }

        return _byContent.TryGetValue(ContentKey(block), out var found) && found.Block.ContentEquals(block) ? found : null;
    }

    private static (RichTextBlockKind Kind, string Text) ContentKey(RichTextBlock block) =>
        (block.Kind, block.Kind == RichTextBlockKind.Image ? block.ImageSrc ?? string.Empty : block.PlainText);

    private void AppendGenerated(StringBuilder output, string text) =>
        output.Append(_newLine == "\n" ? text : text.Replace("\n", _newLine, StringComparison.Ordinal));

    // ---- lists --------------------------------------------------------------------------------------------------

    private void WriteListItem(StringBuilder output, List<ListLevel> lists, RichTextBlock block, Segment? segment)
    {
        var level = block.IndentLevel;
        var moved = segment is not null && segment.Block.IndentLevel != level;
        if (moved)
        {
            segment = null;
        }

        if (lists.Count > level + 1)
        {
            lists.RemoveRange(level + 1, lists.Count - level - 1);
        }

        var sibling = lists.Count > level ? lists[level] : null;
        var parent = level > 0 && lists.Count >= level ? lists[level - 1] : null;
        var isOrdered = block.Kind == RichTextBlockKind.OrderedListItem;

        var original = segment?.Item;
        var orderedSibling = sibling is { IsOrdered: true } && (original is null || original.Delimiter == sibling.Delimiter) ? sibling : null;
        var indent = segment?.Indent
            ?? sibling?.Indent
            ?? (parent is not null ? parent.Indent + Spaces(parent.MarkerWidth) : Spaces(level * 2));
        var spacing = original is { Spacing.Length: > 0 } ? original.Spacing : " ";
        var number = 0;
        var step = 1;
        string marker;
        if (isOrdered)
        {
            var previousNumber = orderedSibling?.Number;
            step = original?.Step ?? orderedSibling?.Step ?? 1;
            number = original?.Number ?? previousNumber + step ?? 1;
            if (original is { Step: 1 })
            {
                // Keep the count going around inserted and removed items, unless a longer number would move the item's
                // text to another column and with it change what is nested inside.
                var expected = previousNumber + 1 ?? original.ListStart;
                if (DigitsOf(expected) == DigitsOf(number))
                {
                    number = expected;
                }
            }

            marker = number.ToString(CultureInfo.InvariantCulture)
                + (original?.Delimiter ?? orderedSibling?.Delimiter ?? '.');
        }
        else
        {
            marker = original?.Marker ?? (sibling is { IsOrdered: false } ? sibling.Marker : "-");
        }

        if (segment is not null
            && segment.Block.ContentEquals(block)
            && (!isOrdered || number == original!.Number))
        {
            output.Append(_source, segment.Start, segment.End - segment.Start);
        }
        else if (segment is not null && segment.Block.ContentEquals(block))
        {
            var skip = segment.Start + indent.Length + original!.Marker.Length;
            output.Append(indent).Append(marker).Append(_source, skip, segment.End - skip);
        }
        else
        {
            var text = AwMarkdownInline.Write(block.Runs);
            if (block.Kind == RichTextBlockKind.TaskListItem)
            {
                text = (block.IsChecked ? "[x] " : "[ ] ") + text;
            }

            var continuation = original?.Continuation ?? indent + Spaces(marker.Length + spacing.Length);
            var lines = text.Split('\n');
            var item = new StringBuilder().Append(indent).Append(marker);
            if (lines[0].Length > 0)
            {
                item.Append(spacing).Append(lines[0]);
            }

            for (var i = 1; i < lines.Length; i++)
            {
                item.Append('\n');
                if (lines[i].Length > 0)
                {
                    item.Append(continuation).Append(lines[i]);
                }
            }

            AppendGenerated(output, item.ToString());
        }

        var state = new ListLevel(indent, marker, marker.Length + spacing.Length, isOrdered, number, step, isOrdered ? marker[^1] : '.');
        if (lists.Count > level)
        {
            lists[level] = state;
        }
        else
        {
            while (lists.Count < level)
            {
                lists.Add(new ListLevel(Spaces(lists.Count * 2), "-", 2, false, 0, 1, '.'));
            }

            lists.Add(state);
        }
    }

    private static int DigitsOf(int number) => number.ToString(CultureInfo.InvariantCulture).Length;

    private static string Spaces(int count) => count <= 0 ? string.Empty : new string(' ', count);

    // ---- other blocks -------------------------------------------------------------------------------------------

    private string WriteBlock(RichTextBlock block, Segment? segment, List<ListLevel> lists, bool isFirst)
    {
        switch (block.Kind)
        {
            case RichTextBlockKind.Heading1:
            case RichTextBlockKind.Heading2:
            case RichTextBlockKind.Heading3:
                var level = segment?.HeadingLevel ?? block.Kind switch
                {
                    RichTextBlockKind.Heading1 => 1,
                    RichTextBlockKind.Heading2 => 2,
                    _ => 3,
                };
                var title = AwMarkdownInline.Write(block.Runs).Replace('\n', ' ').Trim();
                return segment?.Indent + new string('#', level) + (title.Length > 0 ? " " + title : string.Empty);

            case RichTextBlockKind.BlockQuote:
                return IndentLines(
                    string.Join('\n', AwMarkdownInline.Write(block.Runs).Split('\n').Select(static line => line.Length == 0 ? ">" : "> " + line)),
                    segment?.Indent);

            case RichTextBlockKind.CodeBlock:
                return WriteCode(block, segment, isFirst);

            case RichTextBlockKind.HorizontalRule:
                return "---";

            case RichTextBlockKind.Image:
                var alt = (block.ImageAlt ?? string.Empty).Replace("]", "\\]", StringComparison.Ordinal);
                var address = block.ImageSrc is { } shown && _imageAddresses.TryGetValue(shown, out var written) ? written : block.ImageSrc;
                return $"![{alt}]({address})";

            case RichTextBlockKind.Table:
                return WriteTable(block, segment);

            default:
                var indent = segment is not null && segment.Block.IndentLevel == block.IndentLevel
                    ? segment.Indent
                    : block.IndentLevel > 0 && lists.Count >= block.IndentLevel
                        ? lists[block.IndentLevel - 1].Indent + Spaces(lists[block.IndentLevel - 1].MarkerWidth)
                        : string.Empty;
                return IndentLines(AwMarkdownInline.Write(block.Runs), indent);
        }
    }

    private static string IndentLines(string text, string? indent) =>
        string.IsNullOrEmpty(indent)
            ? text
            : string.Join('\n', text.Split('\n').Select(line => line.Length == 0 ? line : indent + line));

    private static string WriteCode(RichTextBlock block, Segment? segment, bool isFirst)
    {
        var code = block.PlainText;
        var sameLanguage = segment is not null && string.Equals(segment.Block.Language, block.Language, StringComparison.Ordinal);
        switch (segment?.Style)
        {
            case SegmentStyle.Raw when sameLanguage:
                return code;

            case SegmentStyle.IndentedCode when sameLanguage:
                return IndentLines(code, segment.Indent);

            case SegmentStyle.FrontMatter when sameLanguage && isFirst:
            case SegmentStyle.Math when sameLanguage:
                return IndentLines($"{segment.Open}\n{code}\n{segment.Close}", segment.Indent);

            default:
                var open = segment is { Style: SegmentStyle.Fence } ? segment.Open! : string.Empty;
                var fenceChar = open.StartsWith('~') ? '~' : '`';
                var fenceLength = Math.Max(3, open.Length - open.TrimStart(fenceChar).Length);
                fenceLength = Math.Max(fenceLength, AwMarkdownInline.LongestRun(code, fenceChar) + 1);
                var fence = new string(fenceChar, fenceLength);
                var info = sameLanguage && open.Length > 0 ? open.TrimStart(fenceChar) : block.Language;
                var text = code.Length > 0 ? $"{fence}{info}\n{code}\n{fence}" : $"{fence}{info}\n{fence}";
                return IndentLines(text, segment is { Style: SegmentStyle.Fence } ? segment.Indent : null);
        }
    }

    private static string WriteTable(RichTextBlock block, Segment? segment)
    {
        var rows = block.TableRows;
        if (rows.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        var columns = rows[0].Cells.Length;
        var originalRows = segment is not null ? segment.Block.TableRows : [];
        var sameColumns = !originalRows.IsDefaultOrEmpty && originalRows[0].Cells.Length == columns;
        var lines = new List<string>(rows.Length + 1);
        for (var r = 0; r < rows.Length; r++)
        {
            // Rows that were not touched keep their own padding.
            var originalIndex = -1;
            if (sameColumns)
            {
                originalIndex = r < originalRows.Length && originalRows[r].ContentEquals(rows[r]) ? r : originalRows.IndexOf(rows[r]);
            }

            lines.Add(originalIndex >= 0 && (originalIndex == 0) == (r == 0)
                ? segment!.TableLines![originalIndex == 0 ? 0 : originalIndex + 1]
                : segment?.Indent + WriteRow(rows[r], columns));
            if (r == 0)
            {
                lines.Add(sameColumns && WriteDelimiter(rows[0]) == WriteDelimiter(originalRows[0]) ? segment!.TableLines![1] : segment?.Indent + WriteDelimiter(rows[0]));
            }
        }

        return string.Join('\n', lines);
    }

    private static string WriteRow(RichTextTableRow row, int columns)
    {
        var line = new StringBuilder("|");
        for (var c = 0; c < columns; c++)
        {
            var cell = c < row.Cells.Length ? AwMarkdownInline.Write(row.Cells[c].Runs) : string.Empty;
            line.Append(' ')
                .Append(cell.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal))
                .Append(" |");
        }

        return line.ToString();
    }

    private static string WriteDelimiter(RichTextTableRow header) =>
        "|" + string.Concat(header.Cells.Select(static cell => cell.Alignment switch
        {
            RichTextAlignment.Center => " :---: |",
            RichTextAlignment.End => " ---: |",
            _ => " --- |",
        }));

    private enum SegmentStyle
    {
        /// <summary>A block the editor knows as such.</summary>
        Plain,
        Fence,
        IndentedCode,
        FrontMatter,
        Math,
        /// <summary>Shown as code, and written back exactly as typed.</summary>
        Raw,
    }

    /// <summary>One block and the span of source (without its final line break) it was read from.</summary>
    private sealed record Segment(RichTextBlock Block, int Start, int End, string Indent)
    {
        public SegmentStyle Style { get; init; }

        public int? HeadingLevel { get; init; }

        /// <summary>The opening and closing line of a fenced block, without indentation.</summary>
        public string? Open { get; init; }

        public string? Close { get; init; }

        public ListItemStyle? Item { get; init; }

        /// <summary>Header, delimiter and body lines of a table, as written.</summary>
        public string[]? TableLines { get; init; }
    }

    /// <summary>How a list item is spelled. <c>Step</c> is 0 for lists numbered 1. 1. 1., otherwise 1.</summary>
    private sealed record ListItemStyle(
        string Marker,
        string Spacing,
        string? Continuation,
        int Number,
        int Step,
        int ListStart,
        char Delimiter);

    /// <summary>The last item written at a list level: what the next one there, or below it, lines up with.</summary>
    private sealed record ListLevel(
        string Indent,
        string Marker,
        int MarkerWidth,
        bool IsOrdered,
        int Number,
        int Step,
        char Delimiter);

    [GeneratedRegex(@"^(`{3,}(?=[^`]*$)|~{3,})\s*([^\s`{]*)")]
    private static partial Regex FenceOpen();

    [GeneratedRegex(@"^(#{1,6})(?:[ \t]+(.*?))??(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^([-*_])(?:[ \t]*\1){2,}[ \t]*$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^(=+|-+)[ \t]*$")]
    private static partial Regex SetextUnderline();

    [GeneratedRegex(@"^([-*+]|(\d{1,9})([.)]))(?:([ \t]+)(.*))?$")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^\[([ xX])\][ \t]+")]
    private static partial Regex TaskBox();

    [GeneratedRegex(@"^!\[([^\]]*)\]\(\s*(<[^>]+>|[^)\s]+)(?:\s+(?:""[^""]*""|'[^']*'))?\s*\)[ \t]*$")]
    private static partial Regex ImageLine();

    [GeneratedRegex(@"^<(?:!--|\?|![A-Za-z]|/?[A-Za-z][A-Za-z0-9-]*(?:[\s/>]|$))")]
    private static partial Regex HtmlStart();

    [GeneratedRegex(@"^<(script|pre|style|textarea)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlVerbatimStart();

    [GeneratedRegex(@"^:?-+:?$")]
    private static partial Regex TableDelimiterCell();

    /// <summary>Cuts the source into blocks, following CommonMark where the editor's block model allows it.</summary>
    private sealed class Reader(string source, Func<string, string?>? resolveImage)
    {
        private readonly List<Line> _lines = SplitLines(source);
        private readonly List<Segment> _segments = [];

        /// <summary>The columns where the text of the enclosing list items starts, outermost first.</summary>
        private readonly List<int> _listColumns = [];

        /// <summary>The last item per list level, to see how a list is numbered.</summary>
        private readonly List<ListItemStyle?> _siblings = [];

        public Dictionary<string, string> ImageAddresses { get; } = new(StringComparer.Ordinal);

        public List<Segment> Read()
        {
            var i = ReadFrontMatter();
            var afterBlank = true;
            while (i < _lines.Count)
            {
                if (IsBlank(i))
                {
                    afterBlank = true;
                    i++;
                    continue;
                }

                i = ReadBlock(i, afterBlank);
                afterBlank = false;
            }

            return _segments;
        }

        private int ReadFrontMatter()
        {
            if (_lines.Count < 2 || TextOf(0).TrimEnd() is not ("---" or "+++") || IsBlank(1))
            {
                return 0;
            }

            var open = TextOf(0).TrimEnd();
            for (var i = 1; i < _lines.Count; i++)
            {
                var line = TextOf(i).TrimEnd();
                if (line != open && !(open == "---" && line == "..."))
                {
                    continue;
                }

                var block = RichTextBlock.CreateCodeBlock(open == "---" ? "yaml" : "toml", Join(1, i));
                Add(block, 0, i, string.Empty, segment => segment with { Style = SegmentStyle.FrontMatter, Open = open, Close = line });
                return i + 1;
            }

            return 0;
        }

        private int ReadBlock(int i, bool afterBlank)
        {
            var column = ColumnOf(i);
            var text = TrimmedOf(i);
            var isRule = Rule().IsMatch(text);
            var item = isRule ? null : ListItem().Match(text);
            var isItem = item is { Success: true };

            while (_listColumns.Count > 0 && column < _listColumns[^1])
            {
                _listColumns.RemoveAt(_listColumns.Count - 1);
            }

            var baseColumn = _listColumns.Count > 0 ? _listColumns[^1] : 0;
            if (column - baseColumn >= 4 && afterBlank && (!isItem || _listColumns.Count == 0))
            {
                return ReadIndentedCode(i, baseColumn + 4);
            }

            if (isItem)
            {
                return ReadListItem(i, column, item!);
            }

            var indent = IndentOf(i);
            if (indent.Length == 0)
            {
                _siblings.Clear();
            }

            if (FenceOpen().Match(text) is { Success: true } fence)
            {
                return ReadFence(i, indent, text, fence);
            }

            if (isRule)
            {
                Add(RichTextBlock.CreateHorizontalRule(), i, i, indent);
                return i + 1;
            }

            if (Heading().Match(text) is { Success: true } heading)
            {
                AddHeading(heading.Groups[1].Length, heading.Groups[2].Value, i, i, indent);
                return i + 1;
            }

            if (text.StartsWith('>'))
            {
                return ReadQuote(i, indent);
            }

            if (text.StartsWith("$$", StringComparison.Ordinal))
            {
                return ReadMath(i, indent, text);
            }

            if (HtmlStart().IsMatch(text))
            {
                return ReadHtml(i, indent, text);
            }

            return TryReadTable(i, indent) ?? ReadParagraph(i, indent);
        }

        private int ReadListItem(int i, int column, Match match)
        {
            var level = Math.Min(_listColumns.Count, RichTextBlock.MaxIndentLevel);
            var marker = match.Groups[1].Value;
            var spacing = match.Groups[4].Value;
            var content = match.Groups[5].Value;
            var isOrdered = match.Groups[2].Success;
            _listColumns.Add(column + marker.Length + (spacing.Length is >= 1 and <= 4 ? spacing.Length : 1));

            var indent = IndentOf(i);
            var last = i;
            if (FenceOpen().Match(content) is { Success: true } fence)
            {
                // Code right behind the marker: there is no block for that, so the whole item is shown as source.
                last = FindFenceEnd(i + 1, fence.Groups[1].Value) ?? _lines.Count - 1;
                if (indent.Length == 0)
                {
                    _siblings.Clear();
                }

                Add(RichTextBlock.CreateCodeBlock("markdown", Join(i, last + 1)), i, last, indent, segment => segment with { Style = SegmentStyle.Raw });
                return last + 1;
            }

            var lines = new List<string> { content };
            string? continuation = null;
            if (content.Trim().Length > 0)
            {
                while (last + 1 < _lines.Count && !IsBlank(last + 1) && !StartsBlock(last + 1))
                {
                    last++;
                    continuation ??= IndentOf(last);
                    lines.Add(TrimmedOf(last));
                }
            }

            var kind = isOrdered ? RichTextBlockKind.OrderedListItem : RichTextBlockKind.BulletListItem;
            var isChecked = false;
            if (!isOrdered && TaskBox().Match(content) is { Success: true } box)
            {
                kind = RichTextBlockKind.TaskListItem;
                isChecked = box.Groups[1].Value != " ";
                lines[0] = content[box.Length..];
            }

            while (_siblings.Count <= level)
            {
                _siblings.Add(null);
            }

            _siblings.RemoveRange(level + 1, _siblings.Count - level - 1);
            var number = isOrdered ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var delimiter = isOrdered ? match.Groups[3].Value[0] : '.';
            var sibling = _siblings[level] is { } before && isOrdered && before.Delimiter == delimiter ? before : null;
            var style = new ListItemStyle(
                marker,
                spacing,
                continuation,
                number,
                sibling is null ? NextNumberIsSame(last + 1, column, number) ? 0 : 1 : number == sibling.Number + 1 ? 1 : 0,
                sibling?.ListStart ?? number,
                delimiter);
            _siblings[level] = isOrdered ? style : null;

            Add(
                new RichTextBlock(kind, AwMarkdownInline.Parse(string.Join('\n', lines)), isChecked: isChecked, indentLevel: level),
                i,
                last,
                indent,
                segment => segment with { Item = style });
            return last + 1;
        }

        /// <summary>Whether the list goes on with the same number (1. 1. 1.), looking past what is nested in the item.</summary>
        private bool NextNumberIsSame(int i, int column, int number)
        {
            for (; i < _lines.Count; i++)
            {
                if (IsBlank(i) || ColumnOf(i) > column)
                {
                    continue;
                }

                return ListItem().Match(TrimmedOf(i)) is { Success: true } next
                    && next.Groups[2].Success
                    && int.Parse(next.Groups[2].Value, CultureInfo.InvariantCulture) == number;
            }

            return false;
        }

        private int ReadIndentedCode(int i, int codeColumn)
        {
            var last = i;
            for (var j = i + 1; j < _lines.Count && (IsBlank(j) || ColumnOf(j) >= codeColumn); j++)
            {
                if (!IsBlank(j))
                {
                    last = j;
                }
            }

            var code = string.Join('\n', Enumerable.Range(i, last - i + 1).Select(line => WithoutColumns(TextOf(line), codeColumn)));
            Add(RichTextBlock.CreateCodeBlock(null, code), i, last, Spaces(codeColumn), segment => segment with { Style = SegmentStyle.IndentedCode });
            return last + 1;
        }

        private int ReadFence(int i, string indent, string open, Match match)
        {
            var end = FindFenceEnd(i + 1, match.Groups[1].Value);
            var bodyEnd = end ?? _lines.Count;
            var column = ColumnOf(i);
            var code = string.Join('\n', Enumerable.Range(i + 1, bodyEnd - i - 1).Select(line => WithoutColumns(TextOf(line), column)));
            var language = match.Groups[2].Value;
            Add(
                RichTextBlock.CreateCodeBlock(language.Length > 0 ? language : null, code),
                i,
                end ?? _lines.Count - 1,
                indent,
                segment => segment with { Style = SegmentStyle.Fence, Open = open.TrimEnd() });
            return bodyEnd + 1;
        }

        private int? FindFenceEnd(int from, string fence)
        {
            for (var i = from; i < _lines.Count; i++)
            {
                var line = TrimmedOf(i).TrimEnd();
                if (line.Length >= fence.Length && line.AsSpan().TrimStart(fence[0]).IsEmpty)
                {
                    return i;
                }
            }

            return null;
        }

        private int ReadQuote(int i, string indent)
        {
            var last = i;
            while (last + 1 < _lines.Count
                && !IsBlank(last + 1)
                && (TrimmedOf(last + 1).StartsWith('>') || !StartsBlock(last + 1)))
            {
                last++;
            }

            var text = string.Join('\n', Enumerable.Range(i, last - i + 1).Select(line =>
            {
                var content = TrimmedOf(line);
                return !content.StartsWith('>') ? content : content.Length > 1 && content[1] == ' ' ? content[2..] : content[1..];
            }));

            // Backticks of quoted code would be taken for inline code.
            var runs = text.Contains("```", StringComparison.Ordinal) ? AwMarkdownInline.Literal(text) : AwMarkdownInline.Parse(text);
            Add(new RichTextBlock(RichTextBlockKind.BlockQuote, runs), i, last, indent);
            return last + 1;
        }

        private int ReadMath(int i, string indent, string text)
        {
            if (text.TrimEnd() == "$$")
            {
                for (var end = i + 1; end < _lines.Count; end++)
                {
                    if (TrimmedOf(end).TrimEnd() != "$$")
                    {
                        continue;
                    }

                    var column = ColumnOf(i);
                    var code = string.Join('\n', Enumerable.Range(i + 1, end - i - 1).Select(line => WithoutColumns(TextOf(line), column)));
                    Add(
                        RichTextBlock.CreateCodeBlock("latex", code),
                        i,
                        end,
                        indent,
                        segment => segment with { Style = SegmentStyle.Math, Open = "$$", Close = "$$" });
                    return end + 1;
                }
            }

            return ReadParagraph(i, indent);
        }

        private int ReadHtml(int i, string indent, string text)
        {
            var closer = text.StartsWith("<!--", StringComparison.Ordinal)
                ? "-->"
                : HtmlVerbatimStart().Match(text) is { Success: true } verbatim ? $"</{verbatim.Groups[1].Value}>" : null;
            var last = i;
            if (closer is not null)
            {
                while (last < _lines.Count - 1 && !TextOf(last).Contains(closer, StringComparison.OrdinalIgnoreCase))
                {
                    last++;
                }
            }
            else
            {
                while (last + 1 < _lines.Count && !IsBlank(last + 1))
                {
                    last++;
                }
            }

            Add(RichTextBlock.CreateCodeBlock("html", Join(i, last + 1)), i, last, indent, segment => segment with { Style = SegmentStyle.Raw });
            return last + 1;
        }

        private int? TryReadTable(int i, string indent)
        {
            if (!IsTableStart(i))
            {
                return null;
            }

            var header = SplitCells(TrimmedOf(i));
            var alignments = SplitCells(TrimmedOf(i + 1)).Select(static cell => (cell.StartsWith(':'), cell.EndsWith(':')) switch
            {
                (true, true) => RichTextAlignment.Center,
                (false, true) => RichTextAlignment.End,
                _ => RichTextAlignment.Start,
            }).ToArray();

            var last = i + 1;
            while (last + 1 < _lines.Count && !IsBlank(last + 1) && TrimmedOf(last + 1).Contains('|') && !StartsBlock(last + 1))
            {
                last++;
            }

            var rows = new List<RichTextTableRow> { ReadRow(header, alignments, isHeader: true) };
            for (var line = i + 2; line <= last; line++)
            {
                rows.Add(ReadRow(SplitCells(TrimmedOf(line)), alignments, isHeader: false));
            }

            Add(
                new RichTextBlock(RichTextBlockKind.Table, tableRows: rows),
                i,
                last,
                indent,
                segment => segment with { TableLines = [.. Enumerable.Range(i, last - i + 1).Select(TextOf)] });
            return last + 1;
        }

        private static RichTextTableRow ReadRow(List<string> cells, RichTextAlignment[] alignments, bool isHeader)
        {
            var row = ImmutableArray.CreateBuilder<RichTextTableCell>(alignments.Length);
            for (var c = 0; c < alignments.Length; c++)
            {
                row.Add(new RichTextTableCell(AwMarkdownInline.Parse(c < cells.Count ? cells[c] : string.Empty), isHeader, alignments[c]));
            }

            return new RichTextTableRow(row.MoveToImmutable(), isHeader);
        }

        private int ReadParagraph(int i, string indent)
        {
            if (ImageLine().Match(TrimmedOf(i)) is { Success: true } image && (i + 1 >= _lines.Count || IsBlank(i + 1) || StartsBlock(i + 1)))
            {
                var address = image.Groups[2].Value.Trim('<', '>');
                var shown = resolveImage?.Invoke(address) ?? address;
                if (shown != address)
                {
                    ImageAddresses.TryAdd(shown, address);
                }

                Add(RichTextBlock.CreateImage(shown, image.Groups[1].Value), i, i, indent);
                return i + 1;
            }

            var last = i;
            var lines = new List<string> { TrimmedOf(i) };
            while (last + 1 < _lines.Count && !IsBlank(last + 1))
            {
                if (SetextUnderline().Match(TrimmedOf(last + 1)) is { Success: true } underline && ColumnOf(last + 1) < 4)
                {
                    AddHeading(underline.Value[0] == '=' ? 1 : 2, string.Join(' ', lines.Select(static line => line.Trim())), i, last + 1, indent);
                    return last + 2;
                }

                if (StartsBlock(last + 1))
                {
                    break;
                }

                last++;
                lines.Add(TrimmedOf(last));
            }

            Add(
                new RichTextBlock(RichTextBlockKind.Paragraph, AwMarkdownInline.Parse(string.Join('\n', lines)), indentLevel: _listColumns.Count),
                i,
                last,
                indent);
            return last + 1;
        }

        private void AddHeading(int level, string text, int first, int last, string indent)
        {
            var kind = level switch
            {
                1 => RichTextBlockKind.Heading1,
                2 => RichTextBlockKind.Heading2,
                _ => RichTextBlockKind.Heading3,
            };
            Add(new RichTextBlock(kind, AwMarkdownInline.Parse(text.Trim())), first, last, indent, segment => segment with { HeadingLevel = level });
        }

        /// <summary>Whether a line ends the paragraph above it.</summary>
        private bool StartsBlock(int i)
        {
            var baseColumn = _listColumns.Count > 0 ? _listColumns[^1] : 0;
            var text = TrimmedOf(i);
            if (ListItem().Match(text) is { Success: true } item && item.Groups[5].Value.Length > 0)
            {
                // Outside a list only a list that starts at 1 interrupts a paragraph ("in\n1984. That was ...").
                if (_listColumns.Count > 0 || !item.Groups[2].Success || item.Groups[2].Value == "1")
                {
                    return true;
                }
            }

            if (ColumnOf(i) - baseColumn >= 4)
            {
                return false;
            }

            return text.StartsWith('>')
                || text.TrimEnd() == "$$"
                || FenceOpen().IsMatch(text)
                || Rule().IsMatch(text)
                || Heading().IsMatch(text)
                || HtmlVerbatimStart().IsMatch(text)
                || text.StartsWith("<!--", StringComparison.Ordinal)
                || IsTableStart(i);
        }

        private bool IsTableStart(int i)
        {
            if (i + 1 >= _lines.Count || !TrimmedOf(i).Contains('|'))
            {
                return false;
            }

            var delimiter = TrimmedOf(i + 1);
            if (!delimiter.Contains('-') || delimiter.AsSpan().ContainsAnyExcept("|:- \t"))
            {
                return false;
            }

            var cells = SplitCells(delimiter);
            return cells.TrueForAll(static cell => TableDelimiterCell().IsMatch(cell)) && cells.Count == SplitCells(TrimmedOf(i)).Count;
        }

        private static List<string> SplitCells(string line)
        {
            var text = line.Trim();
            var cells = new List<string>();
            var cell = new StringBuilder();
            var start = text.StartsWith('|') ? 1 : 0;
            var closed = false;
            for (var i = start; i < text.Length; i++)
            {
                closed = false;
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '|')
                {
                    cell.Append('|');
                    i++;
                }
                else if (text[i] == '|')
                {
                    cells.Add(cell.ToString().Trim());
                    cell.Clear();
                    closed = true;
                }
                else
                {
                    cell.Append(text[i]);
                }
            }

            if (!closed)
            {
                cells.Add(cell.ToString().Trim());
            }

            return cells;
        }

        // ---- lines ----------------------------------------------------------------------------------------------

        private void Add(RichTextBlock block, int first, int last, string indent, Func<Segment, Segment>? style = null)
        {
            var segment = new Segment(block, _lines[first].Start, _lines[last].End, indent);
            _segments.Add(style is null ? segment : style(segment));
        }

        private bool IsBlank(int i) => source.AsSpan(_lines[i].Start, _lines[i].End - _lines[i].Start).IsWhiteSpace();

        private string TextOf(int i) => source[_lines[i].Start.._lines[i].End];

        private string TrimmedOf(int i) => TextOf(i).TrimStart(' ', '\t');

        private string IndentOf(int i)
        {
            var text = TextOf(i);
            return text[..(text.Length - text.TrimStart(' ', '\t').Length)];
        }

        private int ColumnOf(int i)
        {
            var column = 0;
            foreach (var c in IndentOf(i))
            {
                column += c == '\t' ? 4 - (column % 4) : 1;
            }

            return column;
        }

        private string Join(int first, int end) => string.Join('\n', Enumerable.Range(first, end - first).Select(TextOf));

        private static string WithoutColumns(string text, int columns)
        {
            var column = 0;
            var i = 0;
            while (i < text.Length && column < columns && text[i] is ' ' or '\t')
            {
                column += text[i] == '\t' ? 4 - (column % 4) : 1;
                i++;
            }

            return Spaces(column - columns) + text[i..];
        }

        private static List<Line> SplitLines(string source)
        {
            var lines = new List<Line>();
            var start = 0;
            while (start < source.Length)
            {
                var end = source.IndexOf('\n', start);
                if (end < 0)
                {
                    lines.Add(new Line(start, source.Length));
                    break;
                }

                lines.Add(new Line(start, end > start && source[end - 1] == '\r' ? end - 1 : end));
                start = end + 1;
            }

            return lines;
        }

        private readonly record struct Line(int Start, int End);
    }
}
