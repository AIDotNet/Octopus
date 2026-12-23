using Octopus.Core.Common;

namespace Octopus.App.AgentGui;

/// <summary>
/// Resolves a previewable local image file from an <see cref="AwToolCallStep"/> (for example a <c>Read</c> tool step
/// targeting a PNG/JPEG screenshot) while respecting <c>LocalPathActionsEnabled</c> and avoiding disk I/O for non-image
/// tool calls.
/// </summary>
public static class AwToolImageResolver
{
    private static readonly HashSet<string> PreviewableImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".apng",
        ".jpg",
        ".jpeg",
        ".jpe",
        ".jfif",
        ".gif",
        ".webp",
        ".bmp",
        ".ico",
        ".tif",
        ".tiff",
        ".avif",
        ".heic",
        ".heif",
    };

    public static bool IsPreviewableImageExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var ext = Path.GetExtension(path.Trim());
            return !string.IsNullOrEmpty(ext) && PreviewableImageExtensions.Contains(ext);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static AwAttachmentChip? TryResolvePreviewChip(
        AwToolCallStep? tool,
        string? workingDirectory,
        bool localPathActionsEnabled,
        Func<string, bool>? pathExistsCheck = null)
    {
        if (tool is null)
        {
            return null;
        }

        var fullPath = TryResolvePreviewImagePath(tool, workingDirectory, localPathActionsEnabled, pathExistsCheck);
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        var fileName = Path.GetFileName(fullPath);
        var label = string.IsNullOrWhiteSpace(fileName) ? fullPath : fileName;
        return new AwAttachmentChip(
            Id: $"tool-img-{tool.Id}",
            Label: label,
            FullPath: fullPath,
            IsImage: true,
            ThumbnailTooltip: fullPath,
            CanRemove: false);
    }

    public static string? TryResolvePreviewImagePath(
        AwToolCallStep? tool,
        string? workingDirectory,
        bool localPathActionsEnabled,
        Func<string, bool>? pathExistsCheck = null)
    {
        if (tool is null)
        {
            return null;
        }

        var exists = pathExistsCheck ?? File.Exists;

        if (!string.IsNullOrWhiteSpace(tool.ImagePath)
            && (localPathActionsEnabled || tool.HasInlineImage)
            && TryNormalizeExistingImagePath(tool.ImagePath, workingDirectory, exists) is { } inlinePath)
        {
            return inlinePath;
        }

        if (!localPathActionsEnabled)
        {
            return null;
        }

        var kind = tool.Kind?.Trim() ?? string.Empty;
        if (string.Equals(kind, "search", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "delete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "execute", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "think", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (TryNormalizeExistingImagePath(tool.PrimaryPath, workingDirectory, exists) is { } primary)
        {
            return primary;
        }

        if (TryNormalizeExistingImagePath(tool.DiffFilePath, workingDirectory, exists) is { } diffPath)
        {
            return diffPath;
        }

        if (TryNormalizeExistingImagePath(tool.Target, workingDirectory, exists) is { } targetPath)
        {
            return targetPath;
        }

        if (!tool.HasCommand
            && (string.IsNullOrEmpty(kind)
                || string.Equals(kind, "read", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "other", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(tool.Title))
        {
            return TryResolveFromTitle(tool.Title, workingDirectory, exists);
        }

        return null;
    }

    private static string? TryResolveFromTitle(string title, string? workingDirectory, Func<string, bool> exists)
    {
        var trimmed = title.Trim();
        if (TryNormalizeExistingImagePath(trimmed, workingDirectory, exists) is { } direct)
        {
            return direct;
        }

        // Strip a single leading tool verb/name (e.g. "Read /path/with spaces/shot 1.png" or "read_file: shots/T1.png").
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (char.IsWhiteSpace(ch))
            {
                var remainder = trimmed[(i + 1)..].TrimStart();
                if (TryNormalizeExistingImagePath(remainder, workingDirectory, exists) is { } afterVerb)
                {
                    return afterVerb;
                }

                break;
            }

            if (ch == ':' && i > 1 && i + 1 < trimmed.Length && char.IsWhiteSpace(trimmed[i + 1]))
            {
                var remainder = trimmed[(i + 1)..].TrimStart();
                if (TryNormalizeExistingImagePath(remainder, workingDirectory, exists) is { } afterColon)
                {
                    return afterColon;
                }

                break;
            }
        }

        var detected = FilePathDetector.FindFirst(
            trimmed,
            workingDirectory,
            candidate => IsPreviewableImageExtension(candidate) && exists(candidate));
        return detected?.Path;
    }

    private static string? TryNormalizeExistingImagePath(
        string? raw,
        string? workingDirectory,
        Func<string, bool> exists)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim();
        if (candidate.Length >= 2
            && ((candidate[0] == '"' && candidate[^1] == '"')
                || (candidate[0] == '\'' && candidate[^1] == '\'')
                || (candidate[0] == '`' && candidate[^1] == '`')))
        {
            candidate = candidate[1..^1].Trim();
        }

        if (candidate.Length == 0)
        {
            return null;
        }

        if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || !uri.IsFile || string.IsNullOrWhiteSpace(uri.LocalPath))
            {
                return null;
            }

            candidate = uri.LocalPath;
        }
        else if (candidate.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }
        else
        {
            var hash = candidate.IndexOf('#');
            if (hash > 0)
            {
                candidate = candidate[..hash];
            }

            var colon = candidate.LastIndexOf(':');
            if (colon > 1 && colon + 1 < candidate.Length && candidate[(colon + 1)..].All(char.IsAsciiDigit))
            {
                candidate = candidate[..colon];
            }
        }

        if (!IsPreviewableImageExtension(candidate))
        {
            return null;
        }

        if (candidate.StartsWith("~/", StringComparison.Ordinal) || candidate.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                return null;
            }

            candidate = Path.Combine(home, candidate[2..]);
        }

        try
        {
            string fullPath;
            if (Path.IsPathRooted(candidate))
            {
                fullPath = Path.GetFullPath(candidate);
            }
            else if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                fullPath = Path.GetFullPath(Path.Combine(workingDirectory, candidate));
            }
            else
            {
                return null;
            }

            return exists(fullPath) ? fullPath : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
