using Octopus.Acp.Dialects;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentLocalSkillScannerTests
{
    [Fact]
    public void Scanner_reads_project_and_user_skill_frontmatter_deterministically()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-skill-scan-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        var home = Path.Combine(root, "home");
        WriteSkill(project, ".codex/skills/zeta", "zeta-skill", "Project zeta");
        WriteSkill(project, ".agents/skills/alpha", "alpha-skill", "Project alpha");
        WriteSkill(home, ".codex/skills/user", "user-skill", "User skill");
        WriteSkill(home, ".agents/skills/dupe", "alpha-skill", "Duplicate hidden by project");

        try
        {
            var skills = AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, home);

            Assert.Equal(["alpha-skill", "user-skill", "zeta-skill"], skills.Select(s => s.Name).ToArray());
            Assert.Equal("Project alpha", skills[0].Description);
            Assert.EndsWith("SKILL.md", skills[0].Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scanner_ignores_missing_unreadable_oversized_and_malformed_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-skill-scan-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        WriteSkill(project, ".codex/skills/ok", "ok-skill", "Readable");
        var oversized = Path.Combine(project, ".codex/skills/big");
        Directory.CreateDirectory(oversized);
        File.WriteAllText(Path.Combine(oversized, "SKILL.md"), "---\nname: big\ndescription: " + new string('x', 80 * 1024) + "\n---\n");
        var malformed = Path.Combine(project, ".codex/skills/bad");
        Directory.CreateDirectory(malformed);
        File.WriteAllText(Path.Combine(malformed, "SKILL.md"), "not frontmatter");

        try
        {
            var skills = AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, Path.Combine(root, "missing-home"));

            Assert.Equal(["ok-skill"], skills.Select(s => s.Name).ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scanner_requires_closing_frontmatter_and_a_non_empty_name()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-skill-scan-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        WriteRawSkill(project, ".codex/skills/unclosed", "---\nname: unclosed\ndescription: Missing close\n");
        WriteRawSkill(project, ".codex/skills/noname", "---\ndescription: No name\n---\n");
        WriteRawSkill(project, ".codex/skills/ok", "---\nname: ok-skill\ndescription: Valid\n---\n");

        try
        {
            var skills = AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, Path.Combine(root, "missing-home"));
            Assert.Equal(["ok-skill"], skills.Select(s => s.Name).ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(">", "Folded descriptions become one line")]
    [InlineData(">-", "Folded descriptions become one line")]
    [InlineData(">+", "Folded descriptions become one line")]
    [InlineData("|", "Literal descriptions keep one line")]
    [InlineData("|-", "Literal descriptions keep one line")]
    [InlineData("|+", "Literal descriptions keep one line")]
    public void Scanner_reads_yaml_block_scalar_descriptions_as_clean_text(string marker, string firstLine)
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-skill-scan-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        WriteRawSkill(project, ".codex/skills/block", $"---\nname: block-skill\ndescription: {marker}\n  {firstLine}\n\n  continued here\n---\n");

        try
        {
            var skill = Assert.Single(AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, Path.Combine(root, "missing-home")));
            Assert.DoesNotContain("\n", skill.Description);
            Assert.DoesNotMatch("^[>|]-?$", skill.Description);
            Assert.Contains(firstLine, skill.Description);
            Assert.Contains("continued here", skill.Description);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scanner_rejects_symlinked_skill_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-skill-scan-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "SKILL.md");
        File.WriteAllText(target, "---\nname: linked-skill\ndescription: Outside\n---\n");
        var linked = Path.Combine(project, ".codex/skills/linked");
        Directory.CreateDirectory(linked);
        File.CreateSymbolicLink(Path.Combine(linked, "SKILL.md"), target);

        try
        {
            Assert.Empty(AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, Path.Combine(root, "missing-home")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scanner_only_discovers_skills_in_real_catalog_directories()
    {
        var root = Directory.CreateTempSubdirectory("octopus-linked-catalog-").FullName;
        try
        {
            var project = Path.Combine(root, "project");
            var home = Path.Combine(root, "home");
            var separateCatalog = Path.Combine(root, "separate-catalog");
            WriteSkill(project, ".codex/skills/real", "real-skill", "Real");
            WriteSkill(separateCatalog, "skills/linked", "linked-skill", "Linked");
            Directory.CreateDirectory(home);
            Directory.CreateSymbolicLink(Path.Combine(home, ".codex"), separateCatalog);
            Directory.CreateSymbolicLink(Path.Combine(project, ".codex/skills/linked"), Path.Combine(separateCatalog, "skills/linked"));

            var skills = AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, home);
            Assert.Equal("real-skill", Assert.Single(skills).Name);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Scanner_bounds_total_visited_directory_entries_before_reading()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-skill-scan-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "project");
        var skillsRoot = Path.Combine(project, ".codex/skills");
        for (var i = 0; i < 300; i++) Directory.CreateDirectory(Path.Combine(skillsRoot, $" filler-{i:000}"));
        var unvisited = Directory.EnumerateDirectories(skillsRoot).Last();
        File.WriteAllText(Path.Combine(unvisited, "SKILL.md"), "---\nname: unvisited\ndescription: Beyond the visit budget\n---\n");

        try
        {
            Assert.Empty(AgentLocalSkillScanner.Scan(new CodexAdapterDialect().SkillProfile, project, Path.Combine(root, "missing-home")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteSkill(string baseRoot, string relativeRoot, string name, string description)
    {
        WriteRawSkill(baseRoot, relativeRoot, $"---\nname: {name}\ndescription: {description}\n---\n\nBody\n");
    }

    private static void WriteRawSkill(string baseRoot, string relativeRoot, string content)
    {
        var dir = Path.Combine(baseRoot, relativeRoot);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), content);
    }
}
