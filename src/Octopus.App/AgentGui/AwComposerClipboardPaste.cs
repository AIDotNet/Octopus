using AwAUI.Platform;

namespace Octopus.App.AgentGui;

internal readonly record struct ComposerTextInsertion(string InsertedText, int CaretIndex);

/// <summary>
/// Pure helpers for combining clipboard images/files with accompanying plain text in <see cref="AwAgentComposerView"/>.
/// </summary>
internal static class AwComposerClipboardPaste
{
    private const char ObjectReplacementChar = '\uFFFC';

    internal static bool IsImageTokenWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Prefers storage files over a single clipboard bitmap when the clipboard holds multiple files or any non-image file
    /// (for example macOS Finder copying a document with a TIFF icon or multiple selected images).
    /// </summary>
    internal static bool ShouldPreferFiles(IReadOnlyList<StorageFile>? files, Func<string?, bool> isImageFilePath)
    {
        if (files is not { Count: > 0 })
        {
            return false;
        }

        if (files.Count > 1)
        {
            return true;
        }

        return !isImageFilePath(files[0]?.Path);
    }

    /// <summary>
    /// Returns true when <paramref name="text"/> is only the file names, full paths, or <c>file://</c> URIs of
    /// <paramref name="files"/> (such as what macOS Finder puts on the plain-text pasteboard alongside copied files).
    /// </summary>
    internal static bool IsRedundantFileText(string? text, IReadOnlyList<StorageFile>? files)
    {
        if (files is not { Count: > 0 } || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(file.Name))
            {
                candidates.Add(file.Name.Trim());
            }

            if (!string.IsNullOrWhiteSpace(file.Path))
            {
                var trimmedPath = Path.TrimEndingDirectorySeparator(file.Path.Trim());
                candidates.Add(file.Path.Trim());
                candidates.Add(trimmedPath);
                var fileName = Path.GetFileName(trimmedPath);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    candidates.Add(fileName);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        var matchedLines = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var unquoted = StripMatchingQuotes(line);
            if (!MatchesAnyFile(unquoted, candidates))
            {
                return false;
            }

            matchedLines++;
        }

        return matchedLines > 0;
    }

    /// <summary>
    /// Normalizes clipboard plain text for pasting alongside an image or file list, returning null when the text is empty
    /// or only duplicates the names/paths of the clipboard files.
    /// </summary>
    internal static string? FilterPastedText(string? rawText, IReadOnlyList<StorageFile>? files)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return null;
        }

        var limited = Clipboard.LimitLength(rawText);
        var normalized = limited.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (IsRedundantFileText(normalized, files))
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    /// Removes inline object replacement characters (<c>\uFFFC</c>) when pasting text alongside storage file attachments.
    /// </summary>
    internal static string? StripObjectReplacementForFilesPaste(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!text.Contains(ObjectReplacementChar))
        {
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        var cleaned = text.Replace("\uFFFC", string.Empty, StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    /// <summary>
    /// Builds the replacement text and resulting caret index for inserting an image token (<paramref name="token"/>)
    /// optionally combined with accompanying clipboard text (<paramref name="pastedText"/>).
    /// </summary>
    internal static ComposerTextInsertion BuildImageInsertion(
        string currentText,
        int selStart,
        int selEnd,
        string token,
        string? pastedText)
    {
        var safeText = currentText ?? string.Empty;
        var start = Math.Clamp(selStart, 0, safeText.Length);
        var end = Math.Clamp(selEnd, start, safeText.Length);

        var hasObjChar = !string.IsNullOrEmpty(pastedText) && pastedText.Contains(ObjectReplacementChar);
        var withoutObj = hasObjChar
            ? pastedText!.Replace("\uFFFC", string.Empty, StringComparison.Ordinal)
            : pastedText;

        if (string.IsNullOrWhiteSpace(withoutObj))
        {
            var lead = start > 0 && IsImageTokenWordChar(safeText[start - 1]) ? " " : string.Empty;
            var trail = end < safeText.Length && char.IsWhiteSpace(safeText[end]) ? string.Empty : " ";
            var insert = string.Concat(lead, token, trail);
            var nextLength = safeText.Length - (end - start) + insert.Length;
            var caret = Math.Clamp(start + lead.Length + token.Length + 1, 0, nextLength);
            return new ComposerTextInsertion(insert, caret);
        }

        if (hasObjChar)
        {
            var objIndex = pastedText!.IndexOf(ObjectReplacementChar);
            var before = pastedText[..objIndex];
            var after = pastedText[(objIndex + 1)..].Replace("\uFFFC", string.Empty, StringComparison.Ordinal);

            var hasPrev = before.Length > 0 || start > 0;
            var prevChar = before.Length > 0 ? before[^1] : (start > 0 ? safeText[start - 1] : '\0');
            var lead = hasPrev && IsImageTokenWordChar(prevChar) ? " " : string.Empty;

            var hasNext = after.Length > 0 || end < safeText.Length;
            var nextChar = after.Length > 0 ? after[0] : (end < safeText.Length ? safeText[end] : '\0');
            var trail = !hasNext || !char.IsWhiteSpace(nextChar) ? " " : string.Empty;

            var insert = string.Concat(before, lead, token, trail, after);
            return new ComposerTextInsertion(insert, start + insert.Length);
        }

        var prefix = start > 0 && IsImageTokenWordChar(safeText[start - 1]) ? " " : string.Empty;
        var separator = char.IsWhiteSpace(pastedText![0]) ? string.Empty : " ";
        var combined = string.Concat(prefix, token, separator, pastedText);
        return new ComposerTextInsertion(combined, start + combined.Length);
    }

    private static string StripMatchingQuotes(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }

        return value;
    }

    private static bool MatchesAnyFile(string candidate, HashSet<string> candidates)
    {
        if (candidates.Contains(candidate))
        {
            return true;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(candidate);
        if (candidates.Contains(trimmed))
        {
            return true;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            var localPath = uri.LocalPath;
            if (candidates.Contains(localPath) || candidates.Contains(Path.TrimEndingDirectorySeparator(localPath)))
            {
                return true;
            }
        }

        return false;
    }
}
