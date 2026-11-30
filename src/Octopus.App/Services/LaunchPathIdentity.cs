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
        return TryResolve(left, childWorkingDirectory, out var resolvedLeft)
            && TryResolve(right, childWorkingDirectory, out var resolvedRight)
            && string.Equals(resolvedLeft, resolvedRight, comparison);
    }

    /// <summary>
    /// Resolves a value, or returns it unchanged when the child's per-drive current directory is unknown. Callers that
    /// need an exact identity use <see cref="Same"/>, which treats such a value as unmatched.
    /// </summary>
    public static string Resolve(string value, string childWorkingDirectory) =>
        TryResolve(value, childWorkingDirectory, out var resolved) ? resolved : value;

    private static bool TryResolve(string value, string childWorkingDirectory, out string resolved)
    {
        resolved = "";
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
        // Win32 resolves a non-fully-qualified value against the *child's* current directory. A drive-relative
        // C:dir uses the child's current directory on that drive; root-relative \dir uses its current drive. When
        // the child's directory is on another drive (or is a UNC path), the inherited per-drive directory is not
        // observable here, so the identity is indeterminate and the explicit selection must be refused.
        string path;
        if (Path.IsPathFullyQualified(value))
        {
            path = value;
        }
        else if (OperatingSystem.IsWindows() && TryDrive(value, out var valueDrive))
        {
            if (!TryDrive(basePath, out var childDrive)
                || !string.Equals(valueDrive, childDrive, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var remainder = value[2..].TrimStart('\\', '/');
            path = remainder.Length == 0 ? basePath : Path.Combine(basePath, remainder);
        }
        else if (OperatingSystem.IsWindows() && Path.IsPathRooted(value))
        {
            if (!TryDrive(basePath, out var childDrive))
            {
                return false;
            }
            // TryDrive returns the drive including its colon ("D:"); append only the separator so the root is D:\.
            path = Path.Combine(childDrive + Path.DirectorySeparatorChar, value.TrimStart('\\', '/'));
        }
        else
        {
            path = Path.Combine(basePath, value);
        }
        var extended = OperatingSystem.IsWindows() && IsExtendedPath(path);
        resolved = ResolveComponents(path, depth: 0);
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
        return true;
    }

    private static bool TryDrive(string path, out string drive)
    {
        if (path.Length >= 2
            && path[1] == ':'
            && char.IsAsciiLetter(path[0]))
        {
            drive = path[..2];
            return true;
        }
        drive = "";
        return false;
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
