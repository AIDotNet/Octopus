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
