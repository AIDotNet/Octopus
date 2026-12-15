using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.Core.Agents;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Xunit;

namespace Octopus.App.Tests;

public class AgentComposerCustomAgentTests
{
    private static AgentComposerCapabilities CreateWithModes()
    {
        var composer = new AgentComposerCapabilities(
            new AgentDefinition { Id = "agent", Name = "Agent" }, GenericAcpDialect.Instance, PermissionModes.Default, null, null, null);
        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: new AcpSessionModeState
            {
                CurrentModeId = "build",
                AvailableModes =
                [
                    new AcpSessionMode { Id = "build", Name = "Build" },
                    new AcpSessionMode { Id = "plan", Name = "Plan" },
                ],
            },
            models: null,
            configOptions: [],
            commands: []);
        return composer;
    }

    private static DiscoveredCustomization Agent(string name, string displayName) => new(
        CustomizationKind.AgentFile, name, displayName, "", $"/agents/{name}.md", "/agents", SkillInstallScope.UserGlobal);

    [Fact]
    public void Local_picker_exposes_first_use_actions_without_modes_or_agent_files()
    {
        var composer = new AgentComposerCapabilities(
            new AgentDefinition { Id = "agent", Name = "Agent" }, GenericAcpDialect.Instance, PermissionModes.Default, null, null, null)
        {
            SupportsCustomAgents = true,
        };
        Assert.True(composer.ShowAgentPicker);
        Assert.False(composer.HasCustomAgents);
        var withModes = CreateWithModes();
        withModes.SupportsCustomAgents = true;
        Assert.False(withModes.ShowFooterModeSelector);
    }

    [Fact]
    public void Custom_agents_join_the_picker_and_take_the_check_mark_from_the_mode()
    {
        var composer = CreateWithModes();
        Assert.True(composer.ShowModeSelector);
        Assert.False(composer.HasCustomAgents);
        Assert.True(composer.ShowFooterModeSelector);

        composer.ApplyCustomAgents([Agent("architect", "架构师"), Agent("reviewer", "C# 代码审查规范")]);
        Assert.True(composer.HasCustomAgents);
        Assert.True(composer.ShowAgentPicker);
        Assert.False(composer.ShowFooterModeSelector);
        Assert.Equal(["架构师", "C# 代码审查规范"], composer.CustomAgentChoices.Select(c => c.Label));

        composer.IsModePickerOpen = true;
        composer.CustomAgentChoices[0].SelectCommand.Execute(null);
        Assert.Equal("architect", composer.SelectedCustomAgentId);
        Assert.Equal("架构师", composer.SelectedModeLabel);
        Assert.False(composer.IsModePickerOpen);
        Assert.True(composer.CustomAgentChoices[0].IsSelected);
        Assert.DoesNotContain(composer.ModeChoices, c => c.IsSelected);
        // The session's own mode is untouched: the custom agent rides on top of it.
        Assert.Equal("build", composer.SelectedModeId);

        composer.ModeChoices.Single(c => c.Id == "plan").SelectCommand.Execute(null);
        Assert.Null(composer.SelectedCustomAgentId);
        Assert.Equal("plan", composer.SelectedModeId);
        Assert.False(composer.CustomAgentChoices[0].IsSelected);
        Assert.True(composer.ModeChoices.Single(c => c.Id == "plan").IsSelected);
    }

    [Fact]
    public void Picking_the_selected_agent_again_or_losing_its_file_deselects_it()
    {
        var composer = CreateWithModes();
        composer.ApplyCustomAgents([Agent("architect", "架构师")]);

        composer.SelectCustomAgent("architect");
        composer.SelectCustomAgent("architect");
        Assert.Null(composer.SelectedCustomAgentId);

        composer.SelectCustomAgent("architect");
        composer.ApplyCustomAgents([Agent("architect", "Architect")]);
        Assert.Equal("architect", composer.SelectedCustomAgentId);
        Assert.Equal("Architect", composer.SelectedModeLabel);
        Assert.True(composer.CustomAgentChoices[0].IsSelected);

        composer.ApplyCustomAgents([]);
        Assert.Null(composer.SelectedCustomAgentId);
        Assert.Null(composer.SelectedCustomAgent);
        Assert.False(composer.HasCustomAgents);
        Assert.True(composer.ShowFooterModeSelector);
        Assert.Equal("Build", composer.SelectedModeLabel);
    }

    [Fact]
    public void Codex_collaboration_mode_takes_the_mode_slot_when_its_modes_are_only_permissions()
    {
        var changes = new List<(string Id, string Value)>();
        var composer = new AgentComposerCapabilities(
            AppHost.Get<IAgentCatalog>().Find("codex")!,
            AppHost.Get<AcpDialectRegistry>().Resolve("codex-acp"),
            PermissionModes.Default,
            null, null, null,
            onConfigSelectChanged: (id, value) =>
            {
                changes.Add((id, value));
                return Task.CompletedTask;
            });
        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: null,
            models: null,
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "mode", Name = "Mode", Category = "mode", CurrentValue = "read-only",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "read-only", Name = "Read only" },
                        new AcpConfigSelectOption { Value = "workspace-write", Name = "Workspace write" },
                        new AcpConfigSelectOption { Value = "agent-full-access", Name = "Full access" },
                    ],
                },
                new AcpSessionConfigOption
                {
                    Id = "collaboration_mode", Name = "Collaboration mode", Category = "collaboration_mode", CurrentValue = "default",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "default", Name = "Default" },
                        new AcpConfigSelectOption { Value = "plan", Name = "Plan", Description = "Plan before making changes" },
                    ],
                },
            ],
            commands: []);

        Assert.True(composer.ShowModeSelector);
        Assert.Equal(["Default", "Plan"], composer.ModeChoices.Select(c => c.Label));
        Assert.Equal("Default", composer.SelectedModeLabel);
        Assert.DoesNotContain(composer.CustomConfigOptions, o => o.Id == "collaboration_mode");
        Assert.False(composer.ShowCustomOptionsButton);

        composer.ModeChoices.Single(c => c.Id == "plan").SelectCommand.Execute(null);
        Assert.Equal([("collaboration_mode", "plan")], changes);
    }

    [Fact]
    public void Edit_and_create_rows_ask_the_host_for_the_agent_file()
    {
        var composer = CreateWithModes();
        composer.ApplyCustomAgents([Agent("architect", "架构师")]);
        var requests = new List<string?>();
        composer.CustomAgentFileRequested += (_, path) => requests.Add(path);

        composer.IsModePickerOpen = true;
        composer.EditCustomAgentCommand.Execute("architect");
        Assert.False(composer.IsModePickerOpen);
        composer.EditCustomAgentCommand.Execute("missing");
        composer.CreateCustomAgentCommand.Execute(null);

        Assert.Equal(["/agents/architect.md", null], requests);
        // Editing is not choosing: the selection stays as it was.
        Assert.Null(composer.SelectedCustomAgentId);
    }
}
