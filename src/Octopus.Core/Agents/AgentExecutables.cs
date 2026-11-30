using System.Buffers;

namespace Octopus.Core.Agents;

/// <summary>
/// Matches an effective launch executable against the names an agent definition expects. Used before a private MCP
/// route is inferred, so a profile command that replaces the agent with another program gets no attachment.
/// </summary>
public static class AgentExecutables
{
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create("/\\");

    public static bool IsRecognized(AgentDefinition? definition, string? effectiveExecutable)
    {
        if (string.IsNullOrWhiteSpace(effectiveExecutable)
            || definition?.Detect?.Executables is not { Count: > 0 } executables)
        {
            return false;
        }

        var name = FileName(effectiveExecutable.Trim());
        if (name.Length == 0)
        {
            return false;
        }
        var stem = WithoutKnownExtension(name);
        foreach (var expected in executables)
        {
            if (string.IsNullOrWhiteSpace(expected))
            {
                continue;
            }
            var expectedName = FileName(expected.Trim());
            if (expectedName.Length == 0)
            {
                continue;
            }
            if (string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (string.Equals(stem, WithoutKnownExtension(expectedName), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when an explicit profile command names the same file the scanner probed, so that the probe's version is
    /// evidence for the executable this launch will run. A bare name is not enough: PATH may resolve another program
    /// with that name, so a route with a minimum version fails closed rather than borrowing the probed file's version.
    /// </summary>
    public static bool IsSameExecutable(string? scannedPath, string? effectiveExecutable)
    {
        if (string.IsNullOrWhiteSpace(scannedPath) || string.IsNullOrWhiteSpace(effectiveExecutable))
        {
            return false;
        }

        var candidate = effectiveExecutable.Trim();
        if (!candidate.Contains('/') && !candidate.Contains('\\'))
        {
            return false;
        }

        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(CanonicalPath(scannedPath.Trim()), CanonicalPath(candidate), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            return File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return full;
        }
    }

    /// <summary>Last path segment, for either slash spelling. A profile command may name a Windows path on any OS.</summary>
    private static string FileName(string path)
    {
        var slash = path.AsSpan().LastIndexOfAny(PathSeparators);
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    /// <summary>Drops only executable extensions; a renamed wrapper such as <c>claude.sh</c> stays a different program.</summary>
    private static string WithoutKnownExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0)
        {
            return name;
        }
        return name[(dot + 1)..].ToLowerInvariant() switch
        {
            "exe" or "cmd" or "bat" or "com" or "ps1" => name[..dot],
            _ => name,
        };
    }
}
