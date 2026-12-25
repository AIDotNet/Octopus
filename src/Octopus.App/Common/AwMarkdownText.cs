using System.Text;

namespace Octopus.App.Common;

/// <summary>Prepares text that was typed as plain text for a Markdown view.</summary>
public static class AwMarkdownText
{
    /// <summary>
    /// Turns single line breaks into hard breaks. Markdown joins such lines into one paragraph, but the writer of a
    /// message meant them as separate lines. Fenced code is left alone.
    /// </summary>
    public static string KeepLineBreaks(string text)
    {
        if (!text.Contains('\n', StringComparison.Ordinal))
        {
            return text;
        }

        var lines = text.Split('\n');
        var result = new StringBuilder(text.Length + (lines.Length * 2));
        var fence = default(char);
        var fenceLength = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var wasInFence = fenceLength > 0;
            var trimmed = line.AsSpan().Trim();
            var run = FenceRun(trimmed);
            if (wasInFence)
            {
                if (run >= fenceLength && trimmed[0] == fence && run == trimmed.Length)
                {
                    fenceLength = 0;
                }
            }
            else if (run > 0)
            {
                fence = trimmed[0];
                fenceLength = run;
            }

            result.Append(line);
            if (i == lines.Length - 1)
            {
                break;
            }

            if (!wasInFence && run == 0 && trimmed.Length > 0 && !string.IsNullOrWhiteSpace(lines[i + 1]))
            {
                result.Append("  ");
            }

            result.Append('\n');
        }

        return result.ToString();
    }

    private static int FenceRun(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty || line[0] is not ('`' or '~'))
        {
            return 0;
        }

        var end = line.IndexOfAnyExcept(line[0]);
        var run = end < 0 ? line.Length : end;
        // An info string with a backtick means inline code, not a fence.
        return run < 3 || (line[0] == '`' && line[run..].Contains('`')) ? 0 : run;
    }
}
