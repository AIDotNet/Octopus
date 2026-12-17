using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Composition;
using Octopus.App.Settings.Skills;
using Octopus.Core.Settings;
using Octopus.Plugins.Customizations;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The "Locations" tab of Skills &amp; Memory: VS Code-style skill and agent file locations, synced into agents.</summary>
public sealed class AgentCustomizationsSettingsTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("octopus-customizations-home-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    [AvaloniaFact]
    public async Task SkillsPage_OffersTheLocationsTab_WithVsCodeDefaults()
    {
        var page = ActivatorUtilities.CreateInstance<SkillsSettingsViewModel>(AppHost.Services);

        Assert.NotNull(page.Customizations);
        page.ActiveTabKey = "locations";
        Assert.True(page.IsLocationsTab);
        await page.Customizations.RefreshAsync();
        Assert.Equal(AgentCustomizationSettings.DefaultSkillLocations, page.Customizations.SkillLocations.Select(r => r.Path));
        Assert.Equal(AgentCustomizationSettings.DefaultAgentFileLocations, page.Customizations.AgentFileLocations.Select(r => r.Path));
        Assert.Empty(AppHost.Get<ISettingsStore>().Current.Agents.Customizations.SyncTargets);
    }

    [AvaloniaFact]
    public async Task AddingALocation_AndCheckingAnAgent_CopiesItsSkills_AndDisablingItRemovesThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var skillDir = Directory.CreateDirectory(Path.Combine(_home, "dev", "skills", "alpha")).FullName;
        await File.WriteAllTextAsync(Path.Combine(skillDir, "SKILL.md"), "---\nname: alpha\ndescription: Alpha skill\n---\n\nBody.\n", ct);
        var settings = AppHost.Get<ISettingsStore>();
        var tab = new AgentCustomizationsViewModel(settings, new AgentCustomizationService(_home), () => null, pathPicker: null);
        var copied = Path.Combine(_home, ".claude", "skills", "alpha", "SKILL.md");

        tab.NewSkillLocationInput = "~/dev/skills";
        await tab.AddSkillLocationCommand.ExecuteAsync(null);
        Assert.Contains(settings.Current.Agents.Customizations.SkillLocations, l => l.Path == "~/dev/skills" && l.Enabled);
        Assert.Contains(tab.DiscoveredItems, i => i.Name == "alpha" && i.Description == "Alpha skill");
        Assert.StartsWith("1 ", tab.SkillLocations.Single(r => r.Path == "~/dev/skills").StatusText, StringComparison.Ordinal);
        // No agent is checked yet: discovery only, nothing written.
        Assert.False(File.Exists(copied));

        tab.Targets.Single(t => t.Id == "claude").IsSelected = true;
        await UntilAsync(() => File.Exists(copied) && !tab.IsSyncing, "the skill is copied into ~/.claude/skills");
        Assert.Equal(["claude"], settings.Current.Agents.Customizations.SyncTargets);

        tab.SkillLocations.Single(r => r.Path == "~/dev/skills").IsEnabled = false;
        await UntilAsync(() => !File.Exists(copied) && !tab.IsSyncing, "the copy is removed");
        Assert.False(settings.Current.Agents.Customizations.SkillLocations.Single(l => l.Path == "~/dev/skills").Enabled);
        Assert.DoesNotContain(tab.DiscoveredItems, i => i.Name == "alpha");

        tab.NewSkillLocationInput = "~/dev/skills";
        await tab.AddSkillLocationCommand.ExecuteAsync(null);
        Assert.True(tab.HasLocationError);

        await tab.ResetSkillLocationsCommand.ExecuteAsync(null);
        Assert.Equal(
            AgentCustomizationSettings.DefaultSkillLocations,
            settings.Current.Agents.Customizations.SkillLocations.Select(l => l.Path));
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var end = Environment.TickCount64 + 8000;
        while (!done() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(done(), $"Timed out waiting until {what}.");
    }
}
