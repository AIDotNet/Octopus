// Adapted from LocalGate (MIT, copyright 2026 token). See LICENSE in this directory.
using System.Text;

namespace Octopus.Agents.Providers.Takeover.Editing;

/// <summary>
/// Line-based, format-preserving editor for .env files: get/set/remove KEY=value pairs while
/// preserving all other lines, comments, ordering, quoting and line endings. Every mutation is
/// verified by re-reading the result (throws <see cref="EditorException"/> on mismatch).
/// </summary>
internal sealed class DotEnvEditor
{
    private readonly string _text;

    public DotEnvEditor(string text) => _text = text;

    /// <summary>Current document text (after any mutations).</summary>
    public string Text => _text;

    /// <summary>The raw value source text (as written after '='), or null when absent. Used for byte-exact restores.</summary>
    public string? GetRaw(string key)
    {
        string? raw = null;
        foreach (var (line, _) in EnumerateLines(_text))
        {
            if (!TrySplit(line, key, out var valueText)) continue;
            if (raw is not null) throw new EditorException("Ambiguous duplicate .env setting.");
            raw = valueText;
        }
        return raw;
    }

    /// <summary>
    /// Sets the key to the raw value source text <paramref name="rawValueText"/>, spliced verbatim after
    /// the '=' (used for byte-exact restores). The raw text must be what <see cref="GetRaw"/> can parse back.
    /// </summary>
    public DotEnvEditor SetRaw(string key, string rawValueText)
    {
        ValidateKey(key);
        if (rawValueText.Contains('\n') || rawValueText.Contains('\r')) throw new EditorException("Multi-line values are not supported in .env files.");
        var lines = SplitKeepingTerminators(_text);
        for (var i = 0; i < lines.Count; i++)
        {
            if (!TrySplit(lines[i], key, out _)) continue;
            var eq = IndexOfValueStart(lines[i]);
            var term = lines[i].EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : lines[i].EndsWith('\n') ? "\n" : "";
            lines[i] = lines[i][..eq] + rawValueText + term;
            return VerifyRaw(string.Concat(lines), key, rawValueText);
        }
        var nl = TextTool.NewlineOf(_text);
        var prefix = _text.Length == 0 ? "" : _text.EndsWith('\n') ? "" : nl;
        return VerifyRaw(_text + prefix + key + "=" + rawValueText + nl, key, rawValueText);
    }

    /// <summary>Removes the key's line (when the value was the last line, the extra newline goes with it). No-op when absent.</summary>
    public DotEnvEditor Remove(string key)
    {
        ValidateKey(key);
        var lines = SplitKeepingTerminators(_text);
        for (var i = 0; i < lines.Count; i++)
        {
            if (!TrySplit(lines[i], key, out _)) continue;
            lines.RemoveAt(i);
            return VerifyRemoved(string.Concat(lines), key);
        }
        return this;
    }

    // ---------------------------------------------------------------- helpers

    private static IEnumerable<(string Text, int Start)> EnumerateLines(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl + 1;
            yield return (text[start..end], start);
            start = end;
        }
    }

    private static List<string> SplitKeepingTerminators(string text)
    {
        var list = new List<string>();
        foreach (var (line, _) in EnumerateLines(text)) list.Add(line);
        return list;
    }

    private static bool TrySplit(string line, string key, out string valueText)
    {
        valueText = "";
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('#')) return false;
        if (trimmed.StartsWith("export", StringComparison.Ordinal)
            && (trimmed.Length == 6 || char.IsWhiteSpace(trimmed[6])))
        {
            trimmed = trimmed[6..].TrimStart();
        }

        var eq = trimmed.IndexOf('=');
        if (eq <= 0) return false;
        var name = trimmed[..eq].TrimEnd();
        if (!string.Equals(name, key, StringComparison.Ordinal)) return false;
        valueText = trimmed[(eq + 1)..].TrimEnd('\r', '\n').Trim();
        return true;
    }

    private static int IndexOfValueStart(string line)
    {
        var eq = line.IndexOf('=');
        return eq + 1;
    }

    private static void ValidateKey(string key)
    {
        if (key.Length == 0 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '.'))
            throw new EditorException($"Invalid .env key '{key}'.");
    }

    /// <summary>Quotes a value only when needed (safe characters stay unquoted).</summary>
    public static string FormatValue(string value)
    {
        if (value.Length == 0) return "\"\"";
        var safe = true;
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':' or '+' or '@') continue;
            safe = false;
            break;
        }
        if (safe) return value;
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private DotEnvEditor VerifyRaw(string updated, string key, string expectedRaw)
    {
        var editor = new DotEnvEditor(updated);
        if (editor.GetRaw(key) != expectedRaw)
            throw new EditorException($"Self-check failed: {key} differs after set.");
        return new DotEnvEditor(updated);
    }

    private DotEnvEditor VerifyRemoved(string updated, string key)
    {
        if (new DotEnvEditor(updated).GetRaw(key) is not null)
            throw new EditorException($"Self-check failed: {key} still present after remove.");
        return new DotEnvEditor(updated);
    }
}
