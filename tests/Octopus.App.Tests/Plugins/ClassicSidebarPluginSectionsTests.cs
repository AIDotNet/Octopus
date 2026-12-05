using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>
/// Coverage for Issue #239 Classic Sidebar plugin sections:
/// per-plugin 3-section cap, thread-safe UI dispatch, in-place toggle without host teardown,
/// collapsed-start visibility discipline, bounded scroll layout, and host disposal on detach.
/// </summary>
public sealed class ClassicSidebarPluginSectionsTests
{
    private static async Task<PluginHost> InstallSectionPluginAsync(string pluginId, string pluginName, params string[] sectionIds)
    {
        var paths = AppHost.Get<PluginPaths>();
        var directory = paths.PackageDirectoryOf(pluginId);
        Directory.CreateDirectory(directory);

        var sectionsJson = string.Join(",\n", sectionIds.Select((id, idx) =>
            $$"""{ "id": "{{id}}", "title": "Section {{idx + 1}}", "icon": "puzzle" }"""));
        var registerJs = string.Join("\n", sectionIds.Select(id =>
            $$"""
              ctx.subscriptions.push(sidebar.registerSection('{{id}}', {
                open() {
                  return { type: 'text', text: 'Body of {{id}}' };
                }
              }));
            """));

        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{pluginId}}",
              "name": "{{pluginName}}",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "contributes": {
                "sidebarSections": [
                  {{sectionsJson}}
                ]
              }
            }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), $$"""
            import { sidebar } from 'octopus';
            export function activate(ctx) {
            {{registerJs}}
            }
            """);

        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[pluginId] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
        });

        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        Dispatcher.UIThread.RunJobs();
        return manager.Find(pluginId) ?? throw new InvalidOperationException($"Plugin {pluginId} failed to start.");
    }

    [AvaloniaFact]
    public async Task PluginSidebarService_CapsEachPluginToAtMostThreeSections()
    {
        var sidebar = AppHost.Get<PluginSidebarService>();

        await InstallSectionPluginAsync(
            "acme.many",
            "Many Sections",
            "acme.many.s1",
            "acme.many.s2",
            "acme.many.s3",
            "acme.many.s4",
            "acme.many.s5");
        await InstallSectionPluginAsync("acme.two", "Two Sections", "acme.two.t1", "acme.two.t2");
        Dispatcher.UIThread.RunJobs();

        var many = sidebar.Sections.Where(s => s.Host.Id == "acme.many").Select(s => s.Id).ToList();
        var two = sidebar.Sections.Where(s => s.Host.Id == "acme.two").Select(s => s.Id).ToList();

        Assert.Equal(PluginSidebarService.MaxSectionsPerPlugin, many.Count);
        Assert.Equal(["acme.many.s1", "acme.many.s2", "acme.many.s3"], many);
        Assert.Equal(["acme.two.t1", "acme.two.t2"], two);
    }

    [AvaloniaFact]
    public async Task ProjectPanelViewModel_UpdatesSectionsAndTogglesInPlaceWithoutReplacingCollectionItems()
    {
        var panel = AppHost.Get<ProjectPanelViewModel>();
        Assert.False(panel.HasPluginSections);
        Assert.Empty(panel.PluginSections);

        await InstallSectionPluginAsync("acme.classic", "Classic Plugin", "acme.classic.alpha", "acme.classic.beta");
        Dispatcher.UIThread.RunJobs();

        Assert.True(panel.HasPluginSections);
        Assert.Equal(2, panel.PluginSections.Count);

        var alpha = panel.PluginSections[0];
        var beta = panel.PluginSections[1];
        Assert.Equal("acme.classic.alpha", alpha.Id);
        Assert.Equal("acme.classic.beta", beta.Id);
        Assert.True(alpha.IsExpanded);
        Assert.True(beta.IsExpanded);

        var collectionChangedCount = 0;
        panel.PluginSections.CollectionChanged += (_, _) => collectionChangedCount++;

        // Toggling one section updates IsExpanded in place; no collection reset or sibling replacement occurs.
        alpha.ToggleCommand.Execute(null);
        Assert.False(alpha.IsExpanded);
        Assert.True(beta.IsExpanded);
        Assert.Same(alpha, panel.PluginSections[0]);
        Assert.Same(beta, panel.PluginSections[1]);
        Assert.Equal(0, collectionChangedCount);

        alpha.ToggleCommand.Execute(null);
        Assert.True(alpha.IsExpanded);
        Assert.Same(alpha, panel.PluginSections[0]);
        Assert.Equal(0, collectionChangedCount);

        // Hiding one section via layout removes only that section while preserving the surviving VM instance.
        var layout = AppHost.Get<WorkbenchLayoutService>();
        layout.SetSectionVisible("acme.classic.alpha", false);
        Dispatcher.UIThread.RunJobs();

        var remaining = Assert.Single(panel.PluginSections);
        Assert.Same(beta, remaining);
    }

    [AvaloniaFact]
    public async Task ProjectPanelViewModel_OnPluginSectionsChanged_DispatchesSafelyFromBackgroundThread()
    {
        var panel = AppHost.Get<ProjectPanelViewModel>();
        var layout = AppHost.Get<WorkbenchLayoutService>();

        await InstallSectionPluginAsync("acme.bg", "BG Plugin", "acme.bg.one", "acme.bg.two");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, panel.PluginSections.Count);

        // Trigger layout change from a background thread; ProjectPanelViewModel must marshal onto UI thread.
        await Task.Run(() => layout.SetSectionVisible("acme.bg.one", false));
        Dispatcher.UIThread.RunJobs();

        var remaining = Assert.Single(panel.PluginSections);
        Assert.Equal("acme.bg.two", remaining.Id);
    }

    [AvaloniaFact]
    public async Task ProjectPanelView_Lifecycle_PreservesHostsOnToggle_RespectsCollapsedStart_BoundsHeight_AndDisposesOnDetach()
    {
        var projectDir = Directory.CreateTempSubdirectory("octopus-classic-sidebar-").FullName;
        try
        {
            AppHost.Get<IProjectService>().AddProject(projectDir, "Demo");
            await InstallSectionPluginAsync("acme.lifecycle", "Lifecycle Plugin", "acme.lifecycle.one", "acme.lifecycle.two");
            Dispatcher.UIThread.RunJobs();

            var panel = AppHost.Get<ProjectPanelViewModel>();
            Assert.Equal(2, panel.PluginSections.Count);

            // Start with acme.lifecycle.two collapsed BEFORE attaching ProjectPanelView.
            panel.TogglePluginSection("acme.lifecycle.two");
            Assert.True(panel.PluginSections[0].IsExpanded);
            Assert.False(panel.PluginSections[1].IsExpanded);

            var view = new ProjectPanelView { DataContext = panel };
            var window = new Window
            {
                Width = 260,
                Height = 520,
                Content = view,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            List<PluginSidebarSurfaceHost> AttachedHosts() => view.GetVisualDescendants()
                .OfType<ContentControl>()
                .Select(c => c.Content)
                .OfType<PluginSidebarSurfaceHost>()
                .ToList();

            var hosts = AttachedHosts();
            Assert.Equal(2, hosts.Count);
            var hostOne = hosts.Single(h => h.ProviderId == "acme.lifecycle.one");
            var hostTwo = hosts.Single(h => h.ProviderId == "acme.lifecycle.two");

            // acme.lifecycle.one started expanded (visible), while acme.lifecycle.two started collapsed (must NOT be set visible).
            Assert.True(hostOne.IsSurfaceVisible);
            Assert.False(hostTwo.IsSurfaceVisible);

            // Toggle acme.lifecycle.one collapsed: BOTH hosts must remain the exact same instances (no destroy/recreate).
            panel.TogglePluginSection("acme.lifecycle.one");
            Dispatcher.UIThread.RunJobs();

            var hostsAfterCollapse = AttachedHosts();
            Assert.Equal(2, hostsAfterCollapse.Count);
            Assert.Same(hostOne, hostsAfterCollapse.Single(h => h.ProviderId == "acme.lifecycle.one"));
            Assert.Same(hostTwo, hostsAfterCollapse.Single(h => h.ProviderId == "acme.lifecycle.two"));
            Assert.False(hostOne.IsSurfaceVisible);
            Assert.False(hostTwo.IsSurfaceVisible);

            // Toggle acme.lifecycle.two expanded: hostTwo transitions to visible, hostOne stays preserved and hidden.
            panel.TogglePluginSection("acme.lifecycle.two");
            Dispatcher.UIThread.RunJobs();

            var hostsAfterExpand = AttachedHosts();
            Assert.Same(hostOne, hostsAfterExpand.Single(h => h.ProviderId == "acme.lifecycle.one"));
            Assert.Same(hostTwo, hostsAfterExpand.Single(h => h.ProviderId == "acme.lifecycle.two"));
            Assert.False(hostOne.IsSurfaceVisible);
            Assert.True(hostTwo.IsSurfaceVisible);
            Assert.Contains(hostTwo, view.GetVisualDescendants().OfType<PluginSidebarSurfaceHost>());

            // Layout check: plugin sections scroll container is bounded so the project area keeps positive height.
            var pluginScroll = view.FindControl<ScrollViewer>("PluginSectionsScrollViewer");
            var projectRoot = view.FindControl<Grid>("ProjectContentRoot");
            Assert.NotNull(pluginScroll);
            Assert.NotNull(projectRoot);
            Assert.True(!double.IsPositiveInfinity(pluginScroll!.MaxHeight) && pluginScroll.MaxHeight > 0);
            Assert.True(projectRoot!.Bounds.Height > 100, $"Expected main project content to retain height > 100, got {projectRoot.Bounds.Height}.");

            // Detaching the view must dispose and detach all plugin surface hosts.
            var holders = view.GetVisualDescendants()
                .OfType<ContentControl>()
                .Where(c => c.Content is PluginSidebarSurfaceHost)
                .ToList();
            Assert.Equal(2, holders.Count);

            window.Content = null;
            Dispatcher.UIThread.RunJobs();

            Assert.All(holders, holder => Assert.Null(holder.Content));
            Assert.False(hostOne.IsSurfaceVisible);
            Assert.False(hostTwo.IsSurfaceVisible);
            window.Close();
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); } catch (IOException) { }
        }
    }
}
