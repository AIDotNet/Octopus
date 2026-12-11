using System.Text;

namespace Octopus.App.Plugins;

/// <summary>
/// Keeps a plugin notification's body inside a toast. A toast has no height limit of its own (Arc's stack measures it at
/// infinite height), so a long body used to grow one card past the bottom of the screen; a body above the limit is shown
/// as a short preview and the whole text is offered in a scrollable dialog instead (#322).
/// </summary>
internal static class PluginToastBody
{
    /// <summary>Bodies longer than this many lines (or characters) do not fit a toast.</summary>
    internal const int MaxLines = 6;

    internal const int MaxChars = 320;

    /// <summary>True when the body needs the preview + dialog treatment rather than the whole text in the toast.</summary>
    internal static bool IsLong(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        if (body.Length > MaxChars) return true;
        var lines = 0;
        foreach (var ch in body)
        {
            if (ch == '\n' && ++lines >= MaxLines) return true;
        }
        return false;
    }

    /// <summary>The first <see cref="MaxLines"/> lines / <see cref="MaxChars"/> characters, with an ellipsis when cut.</summary>
    internal static string Preview(string body)
    {
        if (string.IsNullOrEmpty(body)) return "";

        var builder = new StringBuilder(Math.Min(body.Length, MaxChars + 1));
        var lines = 0;
        var cut = false;
        for (var i = 0; i < body.Length; i++)
        {
            var ch = body[i];
            if (ch == '\n' && ++lines >= MaxLines)
            {
                cut = true;
                break;
            }
            if (builder.Length >= MaxChars)
            {
                cut = true;
                break;
            }
            builder.Append(ch);
        }

        var preview = builder.ToString().TrimEnd();
        return cut ? preview + "…" : preview;
    }
}
