using System.Text;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>
/// Captured editor selection, surrounding ±N lines context, and document snapshot taken when an inline AI request
/// begins so Accept can verify the document was not modified concurrently before applying <c>ExecuteEdits</c>.
/// </summary>
public sealed record InlineAiSnapshot(
    TextRange Range,
    string DocumentText,
    int DocumentRevision,
    string Prefix,
    string SelectedText,
    string Suffix);

/// <summary>
/// Pure helper that slices a normalized LF document into exact selection text plus ±N surrounding context lines.
/// </summary>
public static class InlineAiContextBuilder
{
    public const int DefaultSurroundingLines = 80;

    public static InlineAiSnapshot Capture(
        string? documentText,
        TextSelection? selection,
        int documentRevision,
        int surroundingLines = DefaultSurroundingLines)
    {
        var text = documentText ?? "";
        var lineStarts = ComputeLineStarts(text);
        var lineCount = lineStarts.Count;

        var rawRange = selection?.Range ?? new TextRange(1, 1, 1, 1);
        var startLine = Math.Clamp(rawRange.StartLineNumber, 1, lineCount);
        var endLine = Math.Clamp(rawRange.EndLineNumber, startLine, lineCount);

        var startLineLength = LineLength(text, lineStarts, startLine);
        var endLineLength = LineLength(text, lineStarts, endLine);

        var startCol = Math.Clamp(rawRange.StartColumn, 1, startLineLength + 1);
        var endCol = Math.Clamp(rawRange.EndColumn, 1, endLineLength + 1);
        if (startLine == endLine && endCol < startCol)
        {
            endCol = startCol;
        }

        var clampedRange = new TextRange(startLine, startCol, endLine, endCol);

        var selStartOffset = OffsetOf(lineStarts, startLine, startCol);
        var selEndOffset = OffsetOf(lineStarts, endLine, endCol);

        var contextLines = Math.Max(0, surroundingLines);
        var prefixStartLine = Math.Max(1, startLine - contextLines);
        var prefixStartOffset = lineStarts[prefixStartLine - 1];

        var suffixEndLine = Math.Min(lineCount, endLine + contextLines);
        var suffixEndOffset = LineEndOffset(text, lineStarts, suffixEndLine);

        var prefix = selStartOffset > prefixStartOffset ? text[prefixStartOffset..selStartOffset] : "";
        var selected = selEndOffset > selStartOffset ? text[selStartOffset..selEndOffset] : "";
        var suffix = suffixEndOffset > selEndOffset ? text[selEndOffset..suffixEndOffset] : "";

        return new InlineAiSnapshot(clampedRange, text, documentRevision, prefix, selected, suffix);
    }

    /// <summary>
    /// Slices prefix, selection, and suffix directly from a 1-based inclusive window of lines fetched from the editor
    /// model, avoiding a full-document string allocation on every keystroke.
    /// </summary>
    public static InlineAiSnapshot CaptureFromWindow(
        int lineCount,
        int windowStartLine,
        IReadOnlyList<string> windowLines,
        TextSelection? selection,
        int documentRevision,
        int surroundingLines = DefaultSurroundingLines)
    {
        if (lineCount <= 0 || windowLines.Count == 0)
        {
            return new InlineAiSnapshot(new TextRange(1, 1, 1, 1), "", documentRevision, "", "", "");
        }

        string LineAt(int lineNumber)
        {
            var idx = lineNumber - windowStartLine;
            return (uint)idx < (uint)windowLines.Count ? windowLines[idx] : "";
        }

        var rawRange = selection?.Range ?? new TextRange(1, 1, 1, 1);
        var startLine = Math.Clamp(rawRange.StartLineNumber, 1, lineCount);
        var endLine = Math.Clamp(rawRange.EndLineNumber, startLine, lineCount);

        var startLineText = LineAt(startLine);
        var endLineText = startLine == endLine ? startLineText : LineAt(endLine);

        var startCol = Math.Clamp(rawRange.StartColumn, 1, startLineText.Length + 1);
        var endCol = Math.Clamp(rawRange.EndColumn, 1, endLineText.Length + 1);
        if (startLine == endLine && endCol < startCol)
        {
            endCol = startCol;
        }

        var clampedRange = new TextRange(startLine, startCol, endLine, endCol);

        var contextLines = Math.Max(0, surroundingLines);
        var windowEndLine = windowStartLine + windowLines.Count - 1;
        var prefixStartLine = Math.Clamp(startLine - contextLines, windowStartLine, startLine);
        var suffixEndLine = Math.Clamp(endLine + contextLines, endLine, Math.Min(lineCount, windowEndLine));

        string prefix;
        if (prefixStartLine == startLine)
        {
            prefix = startCol > 1 ? startLineText[..(startCol - 1)] : "";
        }
        else
        {
            var sb = new StringBuilder();
            for (var line = prefixStartLine; line < startLine; line++)
            {
                sb.Append(LineAt(line)).Append('\n');
            }
            if (startCol > 1)
            {
                sb.Append(startLineText.AsSpan(0, startCol - 1));
            }
            prefix = sb.ToString();
        }

        string selected;
        if (startLine == endLine)
        {
            selected = endCol > startCol ? startLineText[(startCol - 1)..(endCol - 1)] : "";
        }
        else
        {
            var sb = new StringBuilder();
            sb.Append(startLineText.AsSpan(startCol - 1)).Append('\n');
            for (var line = startLine + 1; line < endLine; line++)
            {
                sb.Append(LineAt(line)).Append('\n');
            }
            if (endCol > 1)
            {
                sb.Append(endLineText.AsSpan(0, endCol - 1));
            }
            selected = sb.ToString();
        }

        string suffix;
        if (endLine == suffixEndLine)
        {
            suffix = endCol - 1 < endLineText.Length ? endLineText[(endCol - 1)..] : "";
        }
        else
        {
            var sb = new StringBuilder();
            if (endCol - 1 < endLineText.Length)
            {
                sb.Append(endLineText.AsSpan(endCol - 1));
            }
            for (var line = endLine + 1; line <= suffixEndLine; line++)
            {
                sb.Append('\n').Append(LineAt(line));
            }
            suffix = sb.ToString();
        }

        return new InlineAiSnapshot(clampedRange, "", documentRevision, prefix, selected, suffix);
    }

    private static List<int> ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return starts;
    }

    private static int LineEndOffset(string text, List<int> lineStarts, int lineNumber)
    {
        var idx = lineNumber - 1;
        if (idx + 1 < lineStarts.Count)
        {
            // Exclude the '\n' terminating this line.
            return lineStarts[idx + 1] - 1;
        }
        return text.Length;
    }

    private static int LineLength(string text, List<int> lineStarts, int lineNumber) =>
        LineEndOffset(text, lineStarts, lineNumber) - lineStarts[lineNumber - 1];

    private static int OffsetOf(List<int> lineStarts, int lineNumber, int column) =>
        lineStarts[lineNumber - 1] + (column - 1);
}
