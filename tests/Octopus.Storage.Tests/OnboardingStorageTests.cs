using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

public class OnboardingStorageTests
{
    private sealed class TestPaths(string dataDir) : IAppPaths
    {
        public string DataDirectory => dataDir;
        public string CacheDirectory => Path.Combine(dataDir, "cache");
    }

    [Fact]
    public void OnlyNewProfilesStartWithSplitNavigationAndTheTwoWidthsAndOrderRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-navigation-");
        try
        {
            var paths = new TestPaths(dir.FullName);
            using (var store = new JsonSettingsStore(paths))
            {
                store.Load();
                var layout = store.Current.Layout;
                Assert.Equal(WorkbenchLayoutPresets.Split, layout.Preset);
                Assert.Equal(SidebarLayoutModes.Split, layout.SidebarMode);
                Assert.True(layout.ShowActivityBar);
                Assert.True(layout.ShowPrimarySidebar);
                Assert.True(layout.IsInset);
                store.Update(s =>
                {
                    s.Layout.Preset = WorkbenchLayoutPresets.Inset;
                    s.Layout.SidebarMode = SidebarLayoutModes.Inset;
                    s.Layout.ShowActivityBar = false;
                    s.Layout.NavigationItems = ["bots", "  ", "projects", "calendar", "bots", "fleet", "marketplace"];
                    s.Sidebar.Width = 325;
                    s.Sidebar.SplitWidth = 253;
                });
            }

            using var reloaded = new JsonSettingsStore(paths);
            reloaded.Load();
            Assert.Equal(WorkbenchLayoutPresets.Inset, reloaded.Current.Layout.Preset);
            Assert.False(reloaded.Current.Layout.ShowActivityBar);
            Assert.Equal(["bots", "projects", "calendar", "fleet", "marketplace"], reloaded.Current.Layout.NavigationItems);
            Assert.Equal(325, reloaded.Current.Sidebar.Width);
            Assert.Equal(253, reloaded.Current.Sidebar.SplitWidth);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void OnboardingProgressRoundTripsAsReadableStrings()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-onboarding-storage-");
        try
        {
            var paths = new TestPaths(dir.FullName);
            using (var store = new JsonSettingsStore(paths))
            {
                store.Update(s =>
                {
                    s.Onboarding.Status = OnboardingStatus.InProgress;
                    s.Onboarding.Step = OnboardingStep.Backend;
                    s.Onboarding.LayoutPreset = WorkbenchLayoutPresets.Codex;
                    s.Onboarding.ProjectId = "p1";
                    s.Onboarding.AgentId = "claude";
                    s.Onboarding.BackendRef = "provider:abc";
                    s.Onboarding.Surface = AgentSurface.Gui;
                });
                store.Flush();
            }

            var json = File.ReadAllText(Path.Combine(dir.FullName, "settings.json"));
            Assert.Contains("\"status\": \"inProgress\"", json);
            Assert.Contains("\"step\": \"backend\"", json);
            Assert.Contains("\"layoutPreset\": \"codex\"", json);

            using var reloaded = new JsonSettingsStore(paths);
            reloaded.Load();
            var o = reloaded.Current.Onboarding;
            Assert.Equal(OnboardingStatus.InProgress, o.Status);
            Assert.Equal(OnboardingStep.Backend, o.Step);
            Assert.Equal(WorkbenchLayoutPresets.Codex, o.LayoutPreset);
            Assert.Equal("p1", o.ProjectId);
            Assert.Equal("claude", o.AgentId);
            Assert.Equal("provider:abc", o.BackendRef);
            Assert.Equal(AgentSurface.Gui, o.Surface);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void WelcomeAndLayoutStepsRoundTripAndLegacyProjectStepRemainsReadable()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-onboarding-storage-");
        try
        {
            var paths = new TestPaths(dir.FullName);
            using (var store = new JsonSettingsStore(paths))
            {
                store.Update(s =>
                {
                    s.Onboarding.Status = OnboardingStatus.InProgress;
                    s.Onboarding.Step = OnboardingStep.Layout;
                    s.Onboarding.LayoutPreset = "  classic  ";
                });
                store.Flush();
            }

            var json = File.ReadAllText(Path.Combine(dir.FullName, "settings.json"));
            Assert.Contains("\"step\": \"layout\"", json);
            Assert.Contains("\"layoutPreset\": \"classic\"", json);

            using (var reloaded = new JsonSettingsStore(paths))
            {
                reloaded.Load();
                Assert.Equal(OnboardingStep.Layout, reloaded.Current.Onboarding.Step);
                Assert.Equal(WorkbenchLayoutPresets.Classic, reloaded.Current.Onboarding.LayoutPreset);
            }

            // Existing settings saved before Welcome/Layout existed deserialize cleanly by camelCase enum name.
            File.WriteAllText(
                Path.Combine(dir.FullName, "settings.json"),
                "{ \"version\": 1, \"onboarding\": { \"status\": \"inProgress\", \"step\": \"project\", \"projectId\": \"legacy\" } }");
            using var legacy = new JsonSettingsStore(paths);
            legacy.Load();
            Assert.Equal(OnboardingStep.Project, legacy.Current.Onboarding.Step);
            Assert.Equal("legacy", legacy.Current.Onboarding.ProjectId);
            Assert.Null(legacy.Current.Onboarding.LayoutPreset);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void MissingOnboardingBlockLoadsAsNotStartedAtWelcomeStep()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-onboarding-storage-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "settings.json"), "{ \"version\": 1, \"onboarding\": null }");
            using var store = new JsonSettingsStore(new TestPaths(dir.FullName));
            store.Load();
            Assert.NotNull(store.Current.Onboarding);
            Assert.Equal(OnboardingStatus.NotStarted, store.Current.Onboarding.Status);
            Assert.Equal(OnboardingStep.Welcome, store.Current.Onboarding.Step);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("classic", "classic", "inset", "inset", false)]
    [InlineData("codex", "codex", "codex", "codex", true)]
    [InlineData("custom", "classic", "custom", "classic", true)]
    public void OnlyTheFormerDefaultLayoutMovesToTheNewOne(string preset, string mode, string expectedPreset, string expectedMode, bool activityBar)
    {
        var dir = Directory.CreateTempSubdirectory("octopus-layout-migration-");
        try
        {
            File.WriteAllText(
                Path.Combine(dir.FullName, "settings.json"),
                $$"""{ "layout": { "preset": "{{preset}}", "sidebarMode": "{{mode}}", "showActivityBar": true } }""");
            using var store = new JsonSettingsStore(new TestPaths(dir.FullName));
            store.Load();

            Assert.Equal(expectedPreset, store.Current.Layout.Preset);
            Assert.Equal(expectedMode, store.Current.Layout.SidebarMode);
            Assert.Equal(activityBar, store.Current.Layout.ShowActivityBar);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClassicLayoutPickedAfterTheMoveIsKept(bool hadSettings)
    {
        var dir = Directory.CreateTempSubdirectory("octopus-layout-keep-");
        try
        {
            if (hadSettings)
            {
                File.WriteAllText(Path.Combine(dir.FullName, "settings.json"), """{ "layout": { "preset": "classic", "sidebarMode": "classic" } }""");
            }

            var paths = new TestPaths(dir.FullName);
            using (var store = new JsonSettingsStore(paths))
            {
                store.Load();
                Assert.True(store.Current.Layout.IsInset);
                store.Update(static s =>
                {
                    s.Layout.Preset = WorkbenchLayoutPresets.Classic;
                    s.Layout.SidebarMode = SidebarLayoutModes.Classic;
                    s.Sidebar.ProjectFolding["p1"] = false;
                });
                store.Flush();
            }

            using var reloaded = new JsonSettingsStore(paths);
            reloaded.Load();
            Assert.Equal(WorkbenchLayoutPresets.Classic, reloaded.Current.Layout.Preset);
            Assert.False(reloaded.Current.Layout.IsInset);
            Assert.False(reloaded.Current.Sidebar.ProjectFolding["p1"]);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
