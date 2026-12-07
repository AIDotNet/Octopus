using System.Text;
using Octopus.Acp.Dialects;
using Octopus.Plugins.Skills;

namespace Octopus.App.AgentGui;

public sealed record AgentLocalSkill(string Name, string Description, string Path);

/// <summary>Bounded shallow scanner for agent-local SKILL.md files in project and user-home roots.</summary>
public static class AgentLocalSkillScanner
{
    private const int MaxSkills = 128;
    private const int MaxVisitedEntries = 256;
    private const int MaxFileBytes = 64 * 1024;

    public static IReadOnlyList<AgentLocalSkill> Scan(AcpSkillProfile? profile, string? projectRoot, string? userHome = null)
    {
        if (profile is null || profile.LocalSkillRoots.Count == 0) return [];
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        List<AgentLocalSkill> skills = [with(capacity: 16)];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = 0;
        foreach (var baseRoot in new[] { projectRoot, userHome })
        {
            if (string.IsNullOrWhiteSpace(baseRoot)) continue;
            foreach (var relativeRoot in profile.LocalSkillRoots)
            {
                ScanRoot(baseRoot, relativeRoot, skills, seen, ref visited);
                if (skills.Count >= MaxSkills || visited >= MaxVisitedEntries) return Sort(skills);
            }
        }
        return Sort(skills);
    }

    private static List<AgentLocalSkill> Sort(List<AgentLocalSkill> skills) =>
        [.. skills.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Path, StringComparer.Ordinal)];

    private static void ScanRoot(string baseRoot, string relativeRoot, List<AgentLocalSkill> skills, HashSet<string> seen, ref int visited)
    {
        try
        {
            if (!IsSkillDirectory(baseRoot)) return;
            var root = baseRoot;
            foreach (var part in relativeRoot.Split('/', '\\'))
            {
                root = Path.Combine(root, part);
                if (!IsSkillDirectory(root)) return;
            }
            visited++;
            ReadSkillFile(Path.Combine(root, "SKILL.md"), skills, seen);
            var remaining = MaxVisitedEntries - visited;
            foreach (var directory in Directory.EnumerateDirectories(root).Take(remaining).Order(StringComparer.Ordinal))
            {
                if (skills.Count >= MaxSkills) return;
                visited++;
                if (IsSkillDirectory(directory)) ReadSkillFile(Path.Combine(directory, "SKILL.md"), skills, seen);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsSkillDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    private static void ReadSkillFile(string path, List<AgentLocalSkill> skills, HashSet<string> seen)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var content = ReadBounded(path);
            if (content is null || !HasCompleteFrontmatter(content)) return;
            var parsed = SkillMarkdownCodec.Parse(content, fallbackName: "");
            var name = SkillMarkdownCodec.NormalizeSlug(parsed.Name);
            if (name.Length == 0 || !seen.Add(name)) return;
            skills.Add(new AgentLocalSkill(name, CollapseDescription(parsed.Description), path));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 4096, FileOptions.SequentialScan);
        if (stream.Length is 0 or > MaxFileBytes) return null;
        var bytes = new byte[stream.Length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) return null;
            offset += read;
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool HasCompleteFrontmatter(string content)
    {
        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        return normalized.StartsWith("---\n", StringComparison.Ordinal)
            && normalized.IndexOf("\n---", 4, StringComparison.Ordinal) > 0;
    }

    private static string CollapseDescription(string description) =>
        string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
