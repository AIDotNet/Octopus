namespace Octopus.App.Services;

/// <summary>
/// Resolves a configured directory the way a child process sees it. Environment values are literal (a leading
/// <c>~</c> is not expanded), relative values use the child's working directory, and existing symbolic links are
/// followed before <c>..</c> is applied. Paths that do not exist keep their remaining components.
/// </summary>
public static class LaunchPathIdentity
{
    public static bool Same(string left, string right, string childWorkingDirectory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Resolve(left, childWorkingDirectory), Resolve(right, childWorkingDirectory), comparison);
    }

    public static string Resolve(string value, string childWorkingDirectory)
    {
        var basePath = string.IsNullOrWhiteSpace(childWorkingDirectory)
            ? Environment.CurrentDirectory
            : childWorkingDirectory;
        if (!Path.IsPathRooted(basePath))
        {
            try
            {
                basePath = Path.GetFullPath(basePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Keep the given base; the comparison remains conservative.
            }
        }
        var path = Path.IsPathRooted(value) ? value : Path.Combine(basePath, value);
        return ResolveComponents(path, depth: 0);
    }

    private static string ResolveComponents(string path, int depth)
    {
        if (depth > 40)
        {
            return TrimTrailingSeparators(path);
        }
        var root = Path.GetPathRoot(path) ?? "";
        var current = root;
        var rest = path[root.Length..];
        var parts = rest.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                current = Parent(current) ?? root;
                continue;
            }
            var next = Path.Combine(current, part);
            current = TryResolveLink(next, depth) ?? next;
        }
        return TrimTrailingSeparators(current);
    }

    private static string? TryResolveLink(string path, int depth)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is null)
            {
                return null;
            }
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target is null ? null : ResolveComponents(target.FullName, depth + 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? Parent(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        if (path.Length <= root.Length)
        {
            return root;
        }
        var trimmed = TrimTrailingSeparators(path);
        if (trimmed.Length <= root.Length)
        {
            return root;
        }
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) ? root : parent;
    }

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        while (path.Length > root.Length
            && (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)))
        {
            path = path[..^1];
        }
        return path;
    }
}
