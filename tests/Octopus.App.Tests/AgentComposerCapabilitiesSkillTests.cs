using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public class AgentComposerCapabilitiesSkillTests
{
    private static AgentComposerCapabilities Create(IAcpDialect dialect) => new(
        new AgentDefinition { Id = "agent", Name = "Agent" }, dialect, PermissionModes.Default, null, null, null);

    [Fact]
    public void Session_slash_command_and_local_dollar_skill_with_same_name_stay_distinct()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-composer-" + Guid.NewGuid().ToString("N"));
        var skillDir = Path.Combine(root, ".codex/skills/compact");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: compact\ndescription: Local compact\n---\n");
        var composer = Create(new CodexAdapterDialect());
        try
        {
            composer.RefreshLocalSkills(root);
            composer.UpdateFromSession(null, null, null, [], [new AcpAvailableCommand { Name = "compact", Description = "Session compact" }]);
            Assert.Contains(composer.AllCommands, c => c.Name == "compact" && c.TokenPrefix == '/' && !c.IsSkill);
            Assert.Contains(composer.AllCommands, c => c.Name == "compact" && c.TokenPrefix == '$' && c.IsSkill);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Local_slash_skills_cannot_reintroduce_withheld_commands()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-composer-" + Guid.NewGuid().ToString("N"));
        var dialect = new AntigravityAcpDialect();
        var relative = dialect.SkillProfile!.LocalSkillRoots[0];
        var skillDir = Path.Combine(root, relative, "logout");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: logout\ndescription: forbidden\n---\n");
        var composer = Create(dialect);
        try
        {
            composer.RefreshLocalSkills(root);
            Assert.DoesNotContain(composer.AllCommands, c => c.Name == "logout");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
