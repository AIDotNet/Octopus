using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for Issue #508:
/// - Opening a plugin's own view via <c>workspace.openView</c> does not require <c>workspace</c> permission.
/// - Opening another plugin's view still requires <c>workspace</c> permission (verified by resolved owner, not ID prefix).
/// - Opening a plugin view or right panel exits covering full-screen pages (Plugin Marketplace / Settings).
/// - Re-opening an already-open background plugin view activates its dock tab to the foreground.
/// </summary>
public sealed class PluginViewOpenRegressionTests
{
    [Fact]
    public async Task Plugin_can_open_own_view_from_marketplace_reactivate_background_tab_open_panel_and_is_blocked_from_other_plugin_views()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "demo-project");
        Directory.CreateDirectory(projectDir);

        // Install two plugins in the isolated test builtin root:
        // 1. demo.monitor (NO workspace permission): owns view "demo.monitor.dashboard" and panel "demo.monitor.panel".
        // 2. demo.monitor.extra: owns view "demo.monitor.extra.dashboard" (shares the "demo.monitor." string prefix!).
        var pluginsDir = Directory.CreateDirectory(Path.Combine(session.Paths.Root, "test-builtin-plugins")).FullName;
        var monitorDir = Directory.CreateDirectory(Path.Combine(pluginsDir, "demo.monitor")).FullName;
        File.WriteAllText(
            Path.Combine(monitorDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "demo.monitor",
              "name": "Demo Monitor",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "contributes": {
                "views": [
                  { "id": "demo.monitor.dashboard", "title": "Full Dashboard", "singleton": "app" }
                ],
                "panels": [
                  { "id": "demo.monitor.panel", "title": "Server Monitor" }
                ],
                "commands": [
                  { "id": "demo.monitor.openOwnView", "title": "Open Own View" },
                  { "id": "demo.monitor.openOtherView", "title": "Open Other View" },
                  { "id": "demo.monitor.openPanel", "title": "Open Panel" }
                ]
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(monitorDir, "main.js"),
            """
            import { commands, panels, ui, views, workspace } from 'octopus';
            export function activate() {
              views.register('demo.monitor.dashboard', {
                open: () => ({ render: () => ui.column({}, [ui.text('Full Dashboard')]) })
              });
              panels.register('demo.monitor.panel', {
                open: () => ({ render: () => ui.column({}, [ui.text('Monitor Panel')]) })
              });
              commands.register('demo.monitor.openOwnView', async () => workspace.openView('demo.monitor.dashboard'));
              commands.register('demo.monitor.openOtherView', async () => workspace.openView('demo.monitor.extra.dashboard'));
              commands.register('demo.monitor.openPanel', async () => panels.open('demo.monitor.panel'));
            }
            """);

        var otherDir = Directory.CreateDirectory(Path.Combine(pluginsDir, "demo.monitor.extra")).FullName;
        File.WriteAllText(
            Path.Combine(otherDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "demo.monitor.extra",
              "name": "Demo Monitor Extra",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "contributes": {
                "views": [
                  { "id": "demo.monitor.extra.dashboard", "title": "Extra Dashboard", "singleton": "app" }
                ]
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(otherDir, "main.js"),
            """
            import { ui, views } from 'octopus';
            export function activate() {
              views.register('demo.monitor.extra.dashboard', {
                open: () => ({ render: () => ui.column({}, [ui.text('Other Plugin View')]) })
              });
            }
            """);

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new PluginCatalogOptions { BuiltinRoots = [pluginsDir] }));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var project = await runtime.AddProjectAsync(projectDir, cancellationToken: ct);
            Assert.NotNull(project);

            var filePath = Path.Combine(projectDir, "README.md");
            await File.WriteAllTextAsync(filePath, "# Demo\n", ct);
            var readmePane = runtime.OpenFileTab(filePath);
            Assert.NotNull(readmePane);

            var pluginHost = runtime.PluginHost;
            Assert.NotNull(pluginHost);

            await WaitUntilAsync(
                () => pluginHost!.Views.Find("demo.monitor.dashboard") is not null
                    && pluginHost.Views.Find("demo.monitor.extra.dashboard") is not null
                    && pluginHost.Panels.Find("demo.monitor.panel") is not null,
                timeoutMs: 5000,
                ct);

            // 1. From Plugin Marketplace, calling workspace.openView on the plugin's OWN view (without workspace permission)
            //    must succeed, exit Plugin Marketplace, and activate the new plugin view dock tab.
            runtime.OpenPluginMarketplace();
            Assert.True(runtime.IsPluginMarketplaceMode);
            Assert.True(runtime.SidebarState.IsPluginMarketplaceActive);

            var instanceId = await pluginHost!.ExecuteCommandAsync("demo.monitor.openOwnView", null, ct);
            Assert.NotNull(instanceId);

            await WaitUntilAsync(
                () => !runtime.IsPluginMarketplaceMode
                    && runtime.ActiveProjectDock?.ActivePane is { } pane
                    && project!.Items.Any(i => i.Id == pane.Id && i.Kind == ProjectItemKind.Plugin && i.ViewId == "demo.monitor.dashboard"),
                timeoutMs: 5000,
                ct);

            Assert.False(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.SidebarState.IsPluginMarketplaceActive);

            var dashboardItem = Assert.Single(project!.Items, static i => i.Kind == ProjectItemKind.Plugin && i.ViewId == "demo.monitor.dashboard");
            Assert.Equal(dashboardItem.Id, runtime.ActiveProjectDock?.ActivePane?.Id);

            // 2. Move the plugin view tab to the background by activating README.md, open Settings,
            //    then re-open the same plugin view -> must exit Settings and reactivate the existing dock tab.
            var switchedBack = runtime.OpenFileTab(filePath);
            Assert.Equal(readmePane!.Id, switchedBack?.Id);
            Assert.Equal(readmePane.Id, runtime.ActiveProjectDock?.ActivePane?.Id);

            runtime.OpenSettings("plugins");
            Assert.True(runtime.IsSettingsOpen);

            _ = await pluginHost.ExecuteCommandAsync("demo.monitor.openOwnView", null, ct);

            await WaitUntilAsync(
                () => !runtime.IsSettingsOpen
                    && string.Equals(runtime.ActiveProjectDock?.ActivePane?.Id, dashboardItem.Id, StringComparison.Ordinal),
                timeoutMs: 5000,
                ct);

            Assert.False(runtime.IsSettingsOpen);
            Assert.Equal(dashboardItem.Id, runtime.ActiveProjectDock?.ActivePane?.Id);
            Assert.Single(project.Items, static i => i.Kind == ProjectItemKind.Plugin && i.ViewId == "demo.monitor.dashboard");

            // Also verify direct OpenPluginViewTab brings a background tab to the foreground.
            _ = runtime.OpenFileTab(filePath);
            Assert.Equal(readmePane.Id, runtime.ActiveProjectDock?.ActivePane?.Id);
            var reactivatedPane = runtime.OpenPluginViewTab("demo.monitor.dashboard");
            Assert.Equal(dashboardItem.Id, reactivatedPane?.Id);
            Assert.Equal(dashboardItem.Id, runtime.ActiveProjectDock?.ActivePane?.Id);

            // 3. Opening a plugin right panel from Plugin Marketplace must exit the marketplace,
            //    open the secondary sidebar, and select the requested plugin panel.
            if (runtime.LayoutState.ShowSecondarySidebar)
            {
                runtime.LayoutState.ToggleSecondarySidebar();
            }

            runtime.OpenPluginMarketplace();
            Assert.True(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.LayoutState.ShowSecondarySidebar);

            _ = await pluginHost.ExecuteCommandAsync("demo.monitor.openPanel", null, ct);

            await WaitUntilAsync(
                () => !runtime.IsPluginMarketplaceMode
                    && runtime.LayoutState.ShowSecondarySidebar
                    && string.Equals(runtime.ExplorerState.ActivePluginPanelId, "demo.monitor.panel", StringComparison.Ordinal),
                timeoutMs: 5000,
                ct);

            Assert.False(runtime.IsPluginMarketplaceMode);
            Assert.False(runtime.SidebarState.IsPluginMarketplaceActive);
            Assert.True(runtime.LayoutState.ShowSecondarySidebar);
            Assert.Equal("demo.monitor.panel", runtime.ExplorerState.ActivePluginPanelId);

            // 4. Attempting to open ANOTHER plugin's view without workspace permission must be rejected
            //    even when the target view ID starts with the caller's plugin ID prefix.
            var ex = await Assert.ThrowsAsync<PluginInvokeException>(
                () => pluginHost.ExecuteCommandAsync("demo.monitor.openOtherView", null, ct));
            Assert.Contains("workspace", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(project.Items, static i => i.ViewId == "demo.monitor.extra.dashboard");
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                throw new TimeoutException($"Condition was not satisfied within {timeoutMs} ms.");
            }

            await Task.Delay(20, ct);
        }
    }
}
