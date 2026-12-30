using System.Globalization;

namespace Octopus.Git;

public enum GitDiffLineKind
{
    /// <summary>A <c>@@ -a,b +c,d @@</c> header.</summary>
    Hunk,
    Context,
    Added,
    Removed,
    /// <summary>A remark of git such as "\ No newline at end of file".</summary>
    Note
}

/// <param name="OldNumber">Line number in the old file; null for added lines, hunk headers and notes.</param>
/// <param name="NewNumber">Line number in the new file; null for removed lines, hunk headers and notes.</param>
/// <param name="Text">The line without its leading +, - or space (the whole header for a hunk).</param>
public sealed record GitDiffLine(GitDiffLineKind Kind, int? OldNumber, int? NewNumber, string Text);

public enum GitFileDiffKind
{
    /// <summary>Text with lines to show (possibly cut: <see cref="GitFileDiff.IsTruncated"/>).</summary>
    Text,
    /// <summary>The file is binary: nothing to show but the fact.</summary>
    Binary,
    /// <summary>The file or its diff is too big to be shown.</summary>
    TooLarge,
    /// <summary>No difference (the change is gone, or only a mode or an empty file).</summary>
    Empty
}

/// <summary>The diff of one file, ready to show.</summary>
/// <param name="Lines">Shown lines; at most <see cref="GitDiffParser.MaxLines"/>.</param>
/// <param name="TotalLines">Lines of the whole diff (more than <paramref name="Lines"/> when cut).</param>
/// <param name="Added">Added lines in the whole diff.</param>
/// <param name="Removed">Removed lines in the whole diff.</param>
public sealed record GitFileDiff(
    GitFileDiffKind Kind,
    IReadOnlyList<GitDiffLine> Lines,
    int TotalLines = 0,
    int Added = 0,
    int Removed = 0)
{
    public bool IsTruncated => Lines.Count < TotalLines;

    public static GitFileDiff Of(GitFileDiffKind kind) => new(kind, []);
}

/// <summary>The full original and modified text of one file diff for an interactive side-by-side or inline diff editor.</summary>
public sealed record GitFileDiffPair(string OriginalText, string ModifiedText, bool CanEditModified = false);

/// <summary>Reads the output of <c>git diff</c> (one file) into lines with numbers.</summary>
public static class GitDiffParser
{
    /// <summary>More lines than this are counted but not kept: the view would crawl.</summary>
    public const int MaxLines = 5000;

    /// <summary>A longer line is cut (minified files): one line may not freeze the layout.</summary>
    public const int MaxLineLength = 1000;

    /// <summary>Builds a unified preview from snapshots with two lines of context around each change.</summary>
    public static GitFileDiff FromTexts(string original, string modified)
    {
        const int context = 2;
        var before = GitLineDiff.SplitLines(original);
        var after = GitLineDiff.SplitLines(modified);
        var hunks = GitLineDiff.ComputeHunks(before, after);
        if (hunks.Count == 0) return GitFileDiff.Of(GitFileDiffKind.Empty);

        var lines = new List<GitDiffLine>();
        var total = 0;
        var added = 0;
        var removed = 0;
        var oldIndex = 0;
        var newIndex = 0;

        foreach (var hunk in hunks)
        {
            // An insertion or deletion is anchored to the preceding line on the side with no changed lines.
            var oldStart = hunk.Kind == GitLineHunkKind.Added ? hunk.OldStartLine : hunk.OldStartLine - 1;
            var newStart = hunk.Kind == GitLineHunkKind.Deleted ? hunk.StartLine : hunk.StartLine - 1;
            if (total > 0) AddContext(Math.Min(oldStart, oldIndex + context));
            if (oldStart - oldIndex > context)
            {
                oldIndex = oldStart - context;
                newIndex = newStart - context;
                if (total > 0) Append(GitDiffLineKind.Hunk, null, null, "…");
            }

            AddContext(oldStart);
            removed += hunk.OldEndLine - oldIndex;
            added += hunk.EndLine - newIndex;
            while (oldIndex < hunk.OldEndLine)
            {
                Append(GitDiffLineKind.Removed, oldIndex + 1, null, before[oldIndex]);
                oldIndex++;
            }
            while (newIndex < hunk.EndLine)
            {
                Append(GitDiffLineKind.Added, null, newIndex + 1, after[newIndex]);
                newIndex++;
            }
        }

        AddContext(Math.Min(before.Length, oldIndex + context));
        return new GitFileDiff(GitFileDiffKind.Text, lines, total, added, removed);

        void AddContext(int end)
        {
            while (oldIndex < end)
            {
                Append(GitDiffLineKind.Context, oldIndex + 1, newIndex + 1, before[oldIndex]);
                oldIndex++;
                newIndex++;
            }
        }

        void Append(GitDiffLineKind kind, int? oldNumber, int? newNumber, string text)
        {
            if (lines.Count < MaxLines) lines.Add(new GitDiffLine(kind, oldNumber, newNumber, Cut(text)));
            total++;
        }
    }

    public static GitFileDiff Parse(string output) => Parse(output, fragment: false);

    // Some tools send the body of a hunk without the file header or line coordinates.
    public static GitFileDiff ParsePatch(string patch)
    {
        var diff = Parse(patch);
        return diff.Kind == GitFileDiffKind.Empty && !patch.StartsWith("diff --git", StringComparison.Ordinal)
            && !patch.StartsWith("--- ", StringComparison.Ordinal)
            ? Parse(patch, fragment: true)
            : diff;
    }

    private static GitFileDiff Parse(string output, bool fragment)
    {
        var lines = new List<GitDiffLine>();
        var total = 0;
        var added = 0;
        var removed = 0;
        int? oldNumber = null;
        int? newNumber = null;
        var inHunk = fragment;

        var start = 0;
        while (start < output.Length)
        {
            var end = output.IndexOf('\n', start);
            if (end < 0) end = output.Length;
            var text = output.AsSpan(start, end - start);
            if (text.Length > 0 && text[^1] == '\r') text = text[..^1];
            start = end + 1;

            if (text.StartsWith("@@"))
            {
                inHunk = true;
                if (lines.Count < MaxLines)
                {
                    ParseHunkHeader(text, out var oldStart, out var newStart);
                    oldNumber = oldStart;
                    newNumber = newStart;
                    lines.Add(new GitDiffLine(GitDiffLineKind.Hunk, null, null, Cut(text)));
                }
                total++;
                continue;
            }
            if (!inHunk)
            {
                // diff --git, index, ---, +++, mode and rename lines: the tab shows the file name already.
                if (text.StartsWith("Binary files") || text.StartsWith("GIT binary patch")) return GitFileDiff.Of(GitFileDiffKind.Binary);
                continue;
            }
            if (text.StartsWith("diff --git")) { inHunk = false; continue; }
            if (text.Length == 0)
            {
                // A context line that is empty has its single space; a bare empty line only ends the output.
                if (start >= output.Length) break;
                if (lines.Count < MaxLines) lines.Add(new GitDiffLine(GitDiffLineKind.Context, oldNumber++, newNumber++, ""));
                total++;
                continue;
            }
            switch (text[0])
            {
                case '+':
                    added++;
                    if (lines.Count < MaxLines) lines.Add(new GitDiffLine(GitDiffLineKind.Added, null, newNumber++, Cut(text[1..])));
                    total++;
                    break;
                case '-':
                    removed++;
                    if (lines.Count < MaxLines) lines.Add(new GitDiffLine(GitDiffLineKind.Removed, oldNumber++, null, Cut(text[1..])));
                    total++;
                    break;
                case '\\':
                    if (lines.Count < MaxLines) lines.Add(new GitDiffLine(GitDiffLineKind.Note, null, null, Cut(text)));
                    total++;
                    break;
                default:
                    if (lines.Count < MaxLines)
                    {
                        lines.Add(new GitDiffLine(GitDiffLineKind.Context, oldNumber++, newNumber++, Cut(text[0] == ' ' ? text[1..] : text)));
                    }
                    total++;
                    break;
            }
        }
        return total == 0 ? GitFileDiff.Of(GitFileDiffKind.Empty) : new GitFileDiff(GitFileDiffKind.Text, lines, total, added, removed);
    }

    /// <summary>The diff of a file that is new to git: every line added.</summary>
    public static GitFileDiff AllAdded(string content)
    {
        if (content.Length == 0) return GitFileDiff.Of(GitFileDiffKind.Empty);
        var count = 0;
        for (var pos = 0; pos < content.Length;)
        {
            count++;
            var nl = content.IndexOf('\n', pos);
            if (nl < 0) break;
            pos = nl + 1;
        }
        var lines = new List<GitDiffLine>(Math.Min(count, MaxLines) + 1)
        {
            new(GitDiffLineKind.Hunk, null, null, $"@@ -0,0 +1,{count.ToString(CultureInfo.InvariantCulture)} @@"),
        };
        var start = 0;
        for (var i = 0; i < count && lines.Count < MaxLines; i++)
        {
            var end = content.IndexOf('\n', start);
            if (end < 0) end = content.Length;
            var span = content.AsSpan(start, end - start);
            if (span.Length > 0 && span[^1] == '\r') span = span[..^1];
            lines.Add(new GitDiffLine(GitDiffLineKind.Added, null, i + 1, Cut(span)));
            start = end + 1;
        }
        return new GitFileDiff(GitFileDiffKind.Text, lines, count + 1, count, 0);
    }

    private static string Cut(ReadOnlySpan<char> text) =>
        text.Length <= MaxLineLength ? text.ToString() : string.Concat(text[..MaxLineLength], "…");

    private static void ParseHunkHeader(ReadOnlySpan<char> header, out int oldStart, out int newStart)
    {
        oldStart = 1;
        newStart = 1;
        // @@ -12,5 +14,7 @@ section
        var minus = header.IndexOf('-');
        var plus = header.IndexOf('+');
        if (minus < 0 || plus < 0) return;
        oldStart = ReadNumber(header[(minus + 1)..]);
        newStart = ReadNumber(header[(plus + 1)..]);
    }

    private static int ReadNumber(ReadOnlySpan<char> text)
    {
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        return int.TryParse(text[..length], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;
    }
}
