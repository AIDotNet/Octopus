using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentGuiInlineSkillTests
{
    [AvaloniaFact]
    public async Task Codex_composer_inserts_multiple_dollar_skills_inline_and_keeps_commands_outside_mid_prompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-inline-skills-").FullName;
        WriteSkill(tempDir, ".codex/skills/review-skill", "review-skill", "Review local changes");
        WriteSkill(tempDir, ".codex/skills/test-skill", "test-skill", "Test local changes");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.MutableCommands =
            [
                new AcpAvailableCommand { Name = "compact", Description = "Compact context" },
                new AcpAvailableCommand { Name = "review-skill", Description = "Review advertised", IsSkill = true },
            ];
        };
        Window? window = null;
        AgentGuiTabViewModel? vm = null;
        try
        {
            var project = AppHost.Get<IProjectService>().AddProject(tempDir, "inline-skills");
            var item = AppHost.Get<IItemOpener>().OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 900, Height = 620, Content = view };
            window.Show();
            await Until(() => vm.State == AgentGuiState.Ready);

            Assert.Equal('$', vm.Composer.SkillSigil);
            Assert.Contains(vm.Composer.AllCommands, c => c is { Name: "test-skill", IsSkill: true, TokenPrefix: '$' });

            vm.InputText = "/";
            vm.ComposerCaretIndex = 1;
            await Until(() => vm.IsCommandPopupOpen);
            Assert.Contains(vm.FilteredCommands, c => c.Name == "compact");
            Assert.Contains(vm.FilteredCommands, c => c.Name == "review-skill");

            var session = factory.Created[^1];
            session.MutableCommands =
            [
                new AcpAvailableCommand { Name = "compact", Description = "Compact updated" },
                new AcpAvailableCommand { Name = "review-skill", Description = "Review advertised", IsSkill = true },
            ];
            session.Emit(new AcpCommandsUpdatedEvent(session.AvailableCommands));
            await Until(() => vm.Composer.AllCommands.Any(c => c.Description == "Compact updated"));
            Assert.True(vm.IsCommandPopupOpen);
            Assert.Contains(vm.FilteredCommands, c => c.Description == "Compact updated");

            vm.InputText = "use /review";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => vm.IsCommandPopupOpen);
            Assert.DoesNotContain(vm.FilteredCommands, c => c.Name == "compact");

            vm.InputText = "use $rev";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => vm.IsCommandPopupOpen);
            Assert.All(vm.FilteredCommands, c => Assert.True(c.IsSkill));
            vm.InsertSlashCommandCommand.Execute(vm.FilteredCommands.First(c => c.Name == "review-skill"));
            Assert.Equal("use $review-skill ", vm.InputText);
            Assert.Equal(vm.InputText.Length, vm.ComposerCaretIndex);

            vm.InputText = "use $review-skill then $test-sk";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => vm.IsCommandPopupOpen && vm.FilteredCommands.Any(c => c.Name == "test-skill"));
            vm.InsertSlashCommandCommand.Execute(vm.FilteredCommands.First(c => c.Name == "test-skill"));
            Assert.Equal("use $review-skill then $test-skill ", vm.InputText);
            Assert.Equal(2, vm.MentionTokens.Count(t => t.Kind == Octopus.App.Common.Mentions.MentionText.SkillKind));

            vm.InputText = "open src/foo";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => !vm.IsCommandPopupOpen);
            Assert.False(vm.IsFilePopupOpen);

            vm.InputText = "paste $review-skill here";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => vm.MentionTokens.Any(t => t.Text == "$review-skill"));
        }
        finally
        {
            factory.ConfigureNext = null;
            vm?.Dispose();
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Escape_dismisses_only_the_current_trigger()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-inline-escape-").FullName;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.MutableCommands = [new AcpAvailableCommand { Name = "review-skill", Description = "Review", IsSkill = true }];
        };
        Window? window = null;
        AgentGuiTabViewModel? vm = null;
        try
        {
            var project = AppHost.Get<IProjectService>().AddProject(tempDir, "inline-escape");
            var item = AppHost.Get<IItemOpener>().OpenAgent("opencode", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 900, Height = 620, Content = view };
            window.Show();
            await Until(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "use /rev";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => vm.IsCommandPopupOpen);
            vm.DismissInlinePickers();
            Assert.False(vm.IsCommandPopupOpen);
            vm.ComposerCaretIndex = 4;
            vm.ComposerCaretIndex = vm.InputText.Length;
            Assert.False(vm.IsCommandPopupOpen);

            vm.InputText = "use /rev and /rev";
            vm.ComposerCaretIndex = vm.InputText.Length;
            await Until(() => vm.IsCommandPopupOpen);
        }
        finally
        {
            factory.ConfigureNext = null;
            vm?.Dispose();
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Second_skill_inserted_at_mid_prompt_caret_preserves_both_sides_and_both_pills()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-inline-midprompt-").FullName;
        WriteSkill(tempDir, ".codex/skills/review-skill", "review-skill", "Review local changes");
        WriteSkill(tempDir, ".codex/skills/test-skill", "test-skill", "Test local changes");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.MutableCommands = [new AcpAvailableCommand { Name = "review-skill", Description = "Review", IsSkill = true }];
        };
        Window? window = null;
        AgentGuiTabViewModel? vm = null;
        try
        {
            var project = AppHost.Get<IProjectService>().AddProject(tempDir, "inline-midprompt");
            var item = AppHost.Get<IItemOpener>().OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 900, Height = 620, Content = view };
            window.Show();
            await Until(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "use $review-skill and $test-sk then finish";
            vm.ComposerCaretIndex = vm.InputText.IndexOf(" then", StringComparison.Ordinal);
            await Until(() => vm.IsCommandPopupOpen && vm.FilteredCommands.Any(c => c.Name == "test-skill"));
            vm.InsertSlashCommandCommand.Execute(vm.FilteredCommands.First(c => c.Name == "test-skill"));

            Assert.Equal("use $review-skill and $test-skill then finish", vm.InputText);
            Assert.Equal(2, vm.MentionTokens.Count(t => t.Kind == Octopus.App.Common.Mentions.MentionText.SkillKind));
        }
        finally
        {
            factory.ConfigureNext = null;
            vm?.Dispose();
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    private static void WriteSkill(string projectRoot, string relativeDirectory, string name, string description)
    {
        var directory = Path.Combine(projectRoot, relativeDirectory);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n");
    }

    private static async Task Until(Func<bool> done)
    {
        var end = Environment.TickCount64 + 8000;
        while (!done() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(done());
    }
}
