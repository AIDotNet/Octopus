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
        if (!Path.IsPathFullyQualified(basePath))
        {
            try
            {
                basePath = Path.GetFullPath(basePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                // Keep the given base; the comparison remains conservative.
            }
        }
        // A rooted-but-not-fully-qualified Windows path (a drive-relative <c>C:dir</c> or root-relative <c>\dir</c>)
        // is resolved by the child against the current directory or current drive, exactly as Path.GetFullPath does.
        // IsPathRooted would treat it as absolute and compare it against a different directory.
        string path;
        if (Path.IsPathFullyQualified(value))
        {
            path = value;
        }
        else if (OperatingSystem.IsWindows() && Path.IsPathRooted(value))
        {
            try
            {
                path = Path.GetFullPath(value);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                path = Path.Combine(basePath, value);
            }
        }
        else
        {
            path = Path.Combine(basePath, value);
        }
        var extended = OperatingSystem.IsWindows() && IsExtendedPath(path);
        var resolved = ResolveComponents(path, depth: 0);
        // Win32 file identity ignores trailing ASCII spaces and dots in each segment. Normalizing the resolved
        // path with Path.GetFullPath makes a trailing space select the same directory the child process sees.
        // Extended-length (\\?\) paths opt out of Win32 normalization, so their segments stay literal.
        if (OperatingSystem.IsWindows() && !extended)
        {
            try
            {
                resolved = TrimWindowsSegmentSuffixes(Path.GetFullPath(resolved));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
            }
        }
        return resolved;
    }

    private static bool IsExtendedPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    /// <summary>
    /// Win32 trims trailing ASCII spaces and dots from every normal path segment before the filesystem sees it.
    /// Extended-length paths opt out and keep their segments literal.
    /// </summary>
    private static string TrimWindowsSegmentSuffixes(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        if (path.Length <= root.Length)
        {
            return path;
        }
        var parts = path[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var builder = new System.Text.StringBuilder(root);
        foreach (var part in parts)
        {
            var trimmed = part.TrimEnd(' ', '.');
            if (trimmed.Length == 0)
            {
                // Keep a segment that consists only of dots instead of collapsing the path; such names are rejected
                // by Win32 in practice, so the comparison stays conservative.
                trimmed = part;
            }
            if (builder.Length > 0
                && builder[^1] != Path.DirectorySeparatorChar
                && builder[^1] != Path.AltDirectorySeparatorChar)
            {
                builder.Append(Path.DirectorySeparatorChar);
            }
            builder.Append(trimmed);
        }
        return builder.ToString();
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
