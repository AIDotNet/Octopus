using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Services;
using Octopus.App.Tests.Files;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;
using ArcButton = TKCode.Arc.Button;

namespace Octopus.App.Tests.Explorer;

public sealed class PluginPanelOverflowTests
{
    [Fact]
    public void Policy_sort_and_move_preserve_custom_order_and_hidden_panels()
    {
        var items = new[] { "alpha", "beta", "gamma", "delta" };

        // Unconfigured panels keep original order; configured ids move to front in saved order.
        var sorted = PluginPanelOverflowPolicy.Sort(items, static x => x, ["gamma", "alpha"]);
        Assert.Equal(["gamma", "alpha", "beta", "delta"], sorted);

        // Moving visible panel preserves hidden/out-of-context panel ids from savedOrder.
        var updated = PluginPanelOverflowPolicy.MoveVisiblePanel(
            ["alpha", "beta", "delta"],
            ["hidden-ssh", "alpha", "beta", "delta"],
            "delta",
            targetVisibleIndex: 0);
        Assert.Equal(["delta", "alpha", "beta", "hidden-ssh"], updated);
    }

    [Fact]
    public void Policy_compute_inline_plugin_count_overflows_trailing_plugins_when_width_exceeded()
    {
        // Built-in collapsed = 90, built-in max expand gain = 40, chrome = 8 -> all 3 plugins (3*36=108, gain=60) need 8+90+108+60=266.
        var allFit = PluginPanelOverflowPolicy.ComputeInlinePluginCount(
            availableWidth: 280,
            outerChrome: 8,
            builtInCollapsedSum: 90,
            builtInMaxGain: 40,
            pluginCollapsedWidths: [36, 36, 36],
            pluginExpandedGains: [60, 60, 60],
            overflowButtonReserve: 32);
        Assert.Equal(3, allFit);

        // At width 250, all 3 don't fit (266 > 250); with overflow reserve 32 budget is 218 -> 8 + 90 + 36 + 60 = 194 <= 218 (1 inline), 8 + 90 + 72 + 60 = 230 > 218.
        var partial = PluginPanelOverflowPolicy.ComputeInlinePluginCount(
            availableWidth: 250,
            outerChrome: 8,
            builtInCollapsedSum: 90,
            builtInMaxGain: 40,
            pluginCollapsedWidths: [36, 36, 36],
            pluginExpandedGains: [60, 60, 60],
            overflowButtonReserve: 32);
        Assert.Equal(1, partial);

        // Extremely narrow width degrades cleanly to 0 inline plugins (all inside overflow menu).
        var zero = PluginPanelOverflowPolicy.ComputeInlinePluginCount(
            availableWidth: 150,
            outerChrome: 8,
            builtInCollapsedSum: 90,
            builtInMaxGain: 40,
            pluginCollapsedWidths: [36, 36, 36],
            pluginExpandedGains: [60, 60, 60],
            overflowButtonReserve: 32);
        Assert.Equal(0, zero);
    }

    [AvaloniaFact]
    public async Task ExplorerPanelView_overflows_excess_plugin_tabs_and_reorders_via_viewmodel()
    {
        var pluginPaths = AppHost.Get<PluginPaths>();
        var manager = AppHost.Get<PluginManager>();
        var stateStore = AppHost.Get<IPluginStateStore>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        using var fixture = new ExplorerFixture();

        WritePanelPlugin(pluginPaths, stateStore, "acme.p1", "acme.p1.panel", "Panel One");
        WritePanelPlugin(pluginPaths, stateStore, "acme.p2", "acme.p2.panel", "Panel Two");
        WritePanelPlugin(pluginPaths, stateStore, "acme.p3", "acme.p3.panel", "Panel Three");
        WritePanelPlugin(pluginPaths, stateStore, "acme.p4", "acme.p4.panel", "Panel Four");

        settings.Update(s => s.RightPanel.PluginPanelOrder = ["acme.p4.panel", "acme.p2.panel"]);

        await manager.StartAsync();
        var project = projects.AddProject(fixture.Root, "overflow-test");
        var view = new ExplorerPanelView();
        var window = new Window { Width = 220, Height = 500, Content = view };
        window.Show();
        try
        {
            view.SetProject(project.Path, project.Name, sshHost: null);
            await FileTabHarness.WaitUntil(() => view.Model.VisiblePluginPanels.Count >= 4);

            // Saved order places p4 then p2 ahead of p1 and p3.
            var visibleIds = view.Model.VisiblePluginPanels.Select(static p => p.Id).ToList();
            Assert.True(visibleIds.IndexOf("acme.p4.panel") < visibleIds.IndexOf("acme.p2.panel"));
            Assert.True(visibleIds.IndexOf("acme.p2.panel") < visibleIds.IndexOf("acme.p1.panel"));
            Assert.True(visibleIds.IndexOf("acme.p1.panel") < visibleIds.IndexOf("acme.p3.panel"));

            var overflowBtn = view.FindControl<ArcButton>("PluginOverflowButton");
            var tabs = view.FindControl<ExplorerTabGroup>("Tabs");
            Assert.NotNull(overflowBtn);
            Assert.NotNull(tabs);

            // At 220px width, excess plugin tabs overflow into the trailing button.
            await FileTabHarness.WaitUntil(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return overflowBtn!.IsVisible;
            });
            Assert.True(overflowBtn!.IsVisible);

            // Selecting an overflowed plugin highlights the overflow button and switches the active panel.
            view.Model.ShowPluginPanel("acme.p3.panel");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("panel:acme.p3.panel", view.Model.TabKey);
            Assert.Contains("active", overflowBtn.Classes);

            // Moving p3 to front updates order in settings and un-highlights overflow button once inline.
            view.Model.MovePluginPanelToFront("acme.p3.panel");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("acme.p3.panel", view.Model.VisiblePluginPanels[0].Id);
            Assert.Equal("acme.p3.panel", settings.Current.RightPanel.PluginPanelOrder[0]);

            // Widening the panel hides the overflow button once all tabs fit.
            window.Width = 900;
            await FileTabHarness.WaitUntil(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return !overflowBtn.IsVisible;
            });
            Assert.False(overflowBtn.IsVisible);

            view.Model.ResetPluginPanelOrder();
            Assert.Empty(settings.Current.RightPanel.PluginPanelOrder);
        }
        finally
        {
            window.Close();
        }
    }

    private static void WritePanelPlugin(
        PluginPaths pluginPaths,
        IPluginStateStore stateStore,
        string pluginId,
        string panelId,
        string title)
    {
        var dir = pluginPaths.PackageDirectoryOf(pluginId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "plugin.json"),
            $$"""
            {
              "schema": 1,
              "id": "{{pluginId}}",
              "name": "{{title}}",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.0.0" },
              "main": "main.js",
              "contributes": {
                "panels": [
                  {
                    "id": "{{panelId}}",
                    "title": "{{title}}",
                    "icon": "lucide:puzzle",
                    "scope": "project"
                  }
                ]
              }
            }
            """);
        File.WriteAllText(Path.Combine(dir, "main.js"), "export function activate() {}\n");
        stateStore.Update(d => d.Plugins[pluginId] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
        });
    }
}
