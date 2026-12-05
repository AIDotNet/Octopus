using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Plugins;
using StreamMark.Mermaid;

namespace Octopus.App.AgentGui;

/// <summary>
/// Links to local files in an agent's Markdown replies. Arc's default policy only allows http, https and mailto, so
/// <c>[plan.html](file:///Users/me/plan.html)</c> showed as plain text. Here <c>file:</c> links on this machine (and
/// Windows drive paths) are allowed and, like absolute and relative paths, open in an Octopus tab: never with the
/// system's default application, so a link can't run a script or an app bundle.
/// </summary>
public static class AgentMarkdownLinks
{
    /// <summary>Shared Mermaid plugin instance so every desktop Markdown surface hits the same diagram cache.</summary>
    internal static MermaidPlugin SharedMermaidPlugin { get; } = new();

    /// <summary>Arc's default Markdown plugins plus <see cref="SharedMermaidPlugin"/> for <c>```mermaid</c> diagrams.</summary>
    internal static IReadOnlyList<IMarkdownPlugin> DefaultPlugins { get; } =
        [.. TKCode.Arc.Markdown.DefaultServices.Plugins, SharedMermaidPlugin];

    /// <summary>Arc's Markdown defaults plus Mermaid diagrams, keeping the safe default link policy (no local <c>file:</c> links).</summary>
    public static MarkdownServices DefaultServices { get; } = new()
    {
        Plugins = DefaultPlugins,
        CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
    };

    /// <summary>Arc's Markdown defaults with Mermaid diagrams and local file links made clickable.</summary>
    public static MarkdownServices Services { get; } = new()
    {
        Plugins = DefaultPlugins,
        CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
        Links = LinkPolicy.Default with
        {
            // A link to a local file opens in Octopus; its text ("plan.html", "README.md") never needs to match a host.
            Override = static (url, decision) =>
            {
                var trimmed = url.Trim();
                return IsLocalFileUrl(trimmed) || IsDrivePath(trimmed) || IsLeadingSlashDrivePath(trimmed)
                    ? LinkDecision.Allow
                    : decision;
            },
        },
    };

    /// <summary>
    /// The local path a clicked link points at: a <c>file:</c> URL on this machine, an absolute path (including
    /// Windows drive paths such as <c>/C:/...</c>, <c>C:/...</c>, and <c>C:\...</c>), or a path relative
    /// to <paramref name="workingDirectory"/>. Percent-encoding is decoded. Null for web links and anything else.
    /// </summary>
    public static string? ResolvePath(string url, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (url.Length == 0 || url[0] == '#') return null;
        if (IsLocalFileUrl(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            return NormalizeLocalPath(uri.LocalPath);
        }
        if (!IsDrivePath(url) && !IsLeadingSlashDrivePath(url) && HasScheme(url)) return null;

        var path = Unescape(StripQueryAndFragment(url));
        if (path.Length == 0) return null;

        if (TryNormalizeWindowsDrivePath(path, out var winPath))
        {
            return winPath;
        }

        if (Path.IsPathRooted(path))
        {
            return TryGetFullPath(path);
        }

        if (string.IsNullOrEmpty(workingDirectory))
        {
            return null;
        }

        if (!OperatingSystem.IsWindows() && TryNormalizeWindowsDrivePath(workingDirectory, out var winBase))
        {
            return TryNormalizeWindowsDrivePath(winBase + "\\" + path, out var combinedWin) ? combinedWin : null;
        }

        return TryGetFullPath(Path.Combine(workingDirectory, path));
    }

    /// <summary>
    /// Normalizes a local filesystem path, handling Windows drive paths with a leading slash (<c>/C:/...</c>)
    /// as well as forward/backslash forms (<c>C:/...</c>, <c>C:\...</c>) without producing duplicate drive roots.
    /// </summary>
    internal static string? NormalizeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (TryNormalizeWindowsDrivePath(trimmed, out var winPath))
        {
            return winPath;
        }
        return TryGetFullPath(trimmed);
    }

    internal static bool IsDrivePath(string url) =>
        url.Length > 2 && char.IsAsciiLetter(url[0]) && url[1] == ':' && url[2] is '\\' or '/';

    internal static bool IsLeadingSlashDrivePath(string url) =>
        url.Length > 3 && url[0] is '/' or '\\' && char.IsAsciiLetter(url[1]) && url[2] == ':' && url[3] is '\\' or '/';

    private static bool TryNormalizeWindowsDrivePath(string path, out string normalized)
    {
        normalized = "";
        string? drivePath = null;
        if (IsLeadingSlashDrivePath(path))
        {
            drivePath = path[1..];
        }
        else if (IsDrivePath(path))
        {
            drivePath = path;
        }
        if (drivePath is null) return false;

        if (OperatingSystem.IsWindows())
        {
            var resolved = TryGetFullPath(drivePath);
            if (resolved is null) return false;
            normalized = resolved;
            return true;
        }

        // Cross-platform deterministic Windows drive path normalization (used on non-Windows hosts / tests / remote Windows paths).
        var drive = drivePath[0];
        var remainder = drivePath[2..].Replace('/', '\\');
        var segments = new List<string>();
        foreach (var rawSegment in remainder.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSegment == ".") continue;
            if (rawSegment == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(rawSegment);
        }
        normalized = segments.Count == 0
            ? $"{drive}:\\"
            : $"{drive}:\\{string.Join('\\', segments)}";
        return true;
    }

    private static string? TryGetFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsLocalFileUrl(string url) =>
        url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile
        && (uri.Host.Length == 0 || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    // Same rule as Arc's LinkPolicy: a colon before any '/', '?' or '#' starts a scheme.
    private static bool HasScheme(string url)
    {
        var colon = url.IndexOf(':');
        var slash = url.IndexOfAny(['/', '?', '#']);
        return colon >= 0 && (slash < 0 || colon < slash);
    }

    private static string StripQueryAndFragment(string url)
    {
        var end = url.IndexOfAny(['?', '#']);
        return end >= 0 ? url[..end] : url;
    }

    private static string Unescape(string path)
    {
        try { return Uri.UnescapeDataString(path); }
        catch (UriFormatException) { return path; }
    }
}
