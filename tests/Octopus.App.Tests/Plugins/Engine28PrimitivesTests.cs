using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Tests.Files;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class Engine28PrimitivesTests
{
    private static void WriteTestPackage(string id, string manifestJson, string mainJs)
    {
        var dir = AppHost.Get<PluginPaths>().PackageDirectoryOf(id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), manifestJson);
        File.WriteAllText(Path.Combine(dir, "main.js"), mainJs);
    }

    private static void EnableTestPackage(string id, params PluginPermissionGrant[] grants) =>
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            ScopedGrants = [.. grants],
        });

    [Fact]
    public void EngineVersion_IsAtLeast280()
    {
        Assert.True(PluginApi.CurrentEngineVersion >= new SemanticVersion(2, 8, 0));
    }

    [AvaloniaFact]
    public async Task PluginPanels_ReactivelyEvaluatesPluginContextKeysInWhenClause()
    {
        var manager = AppHost.Get<PluginManager>();
        var panels = AppHost.Get<PluginPanels>();
        var ctxService = AppHost.Get<PluginContextService>();

        var changedCount = 0;
        panels.Changed += (_, _) => changedCount++;

        WriteTestPackage(
            "acme.conditional",
            """
            {
              "schema": 1,
              "id": "acme.conditional",
              "name": "Conditional Panel",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.8.0" },
              "main": "main.js",
              "contributes": {
                "panels": [
                  {
                    "id": "acme.conditional.panel",
                    "title": "Conditional",
                    "icon": "lucide:boxes",
                    "scope": "project",
                    "when": "hasProject && acme.conditional.visible"
                  }
                ],
                "commands": [{ "id": "acme.conditional.toggle", "title": "Toggle" }]
              }
            }
            """,
            """
            import { commands, context } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('acme.conditional.toggle', (val) => {
                context.set('acme.conditional.visible', !!val);
                return true;
              }));
            }
            """);

        EnableTestPackage("acme.conditional");
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.conditional", waitForActivation: true);

        await FileTabHarness.WaitUntil(() => panels.Find("acme.conditional.panel") is not null);
        var panel = panels.Find("acme.conditional.panel")!;

        // Initially hidden until plugin sets its context key to true.
        Assert.False(PluginPanels.MatchesContext(panel.Contribution, hasProject: true, isGitRepo: false, "local", ctxService));

        // Drain any pending startup panel updates before testing context-key filtering.
        Dispatcher.UIThread.RunJobs();
        var beforeCount = changedCount;
        // Unrelated host context keys must not wake ExplorerPanel sync when no panel watches them.
        ctxService.SetHost("editor.isDirty", JsonValue.Create(true));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(beforeCount, changedCount);

        await manager.ExecuteCommandAsync("acme.conditional.toggle", new JsonArray(JsonValue.Create(true)));
        await FileTabHarness.WaitUntil(() =>
            PluginPanels.MatchesContext(panel.Contribution, hasProject: true, isGitRepo: false, "local", ctxService)
            && changedCount > beforeCount);

        // Turning it off hides the panel again.
        await manager.ExecuteCommandAsync("acme.conditional.toggle", new JsonArray(JsonValue.Create(false)));
        await FileTabHarness.WaitUntil(() =>
            !PluginPanels.MatchesContext(panel.Contribution, hasProject: true, isGitRepo: false, "local", ctxService));
    }

    [AvaloniaFact]
    public async Task TextEditor_ReservedClickableGutter_DispatchesEmptyLineClickAndArrowShape()
    {
        var manager = AppHost.Get<PluginManager>();
        var editorService = AppHost.Get<PluginTextEditorService>();

        WriteTestPackage(
            "acme.gutter",
            """
            {
              "schema": 1,
              "id": "acme.gutter",
              "name": "Reserved Gutter",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.8.0" },
              "main": "main.js",
              "permissions": {
                "textEditor": ["decorate", "read"]
              },
              "contributes": {
                "commands": [{ "id": "acme.gutter.clicks", "title": "Clicks" }]
              }
            }
            """,
            """
            import { commands, textEditor } from 'octopus';
            const clicks = [];
            export function activate(ctx) {
              const bp = textEditor.createDecorationType({
                gutter: {
                  position: 'beforeLineNumbers',
                  order: 1,
                  shape: 'dot',
                  color: '#E51400',
                  clickable: true,
                  reserveColumn: true
                }
              });
              const arrow = textEditor.createDecorationType({
                gutter: {
                  position: 'beforeLineNumbers',
                  order: 10,
                  shape: 'arrow',
                  color: '#EAB308'
                }
              });
              ctx.subscriptions.push(bp, arrow);
              ctx.subscriptions.push(textEditor.onDidClickGutter(ev => clicks.push(ev)));
              ctx.subscriptions.push(commands.register('acme.gutter.clicks', (action, edId) => {
                if (action === 'overlap') {
                  textEditor.setDecorations(edId, bp, [{ id: 'bp:2', startLine: 2 }]);
                  textEditor.setDecorations(edId, arrow, [{ id: 'paused:2', startLine: 2 }]);
                  return true;
                }
                return clicks;
              }));
            }
            """);

        EnableTestPackage(
            "acme.gutter",
            new PluginPermissionGrant("textEditor.decorate", "granted", []),
            new PluginPermissionGrant("textEditor.read", "granted", []));
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.gutter", waitForActivation: true);

        using var h = await FileTabHarness.OpenAsync("line1\nline2\nline3\n", "Program.cs");
        var editorId = h.Code.EditorInstanceId;

        // Reserved before-line-numbers column is active even with 0 decoration entries.
        await FileTabHarness.WaitUntil(() =>
        {
            var snap = editorService.BuildRenderSnapshot(editorId);
            return snap.HasReservedBefore && snap.HasReservedClickableBefore && !snap.HasBeforeGutter;
        });

        // Empty-gutter click notifies the owning plugin with entryId = null and clicked line.
        editorService.NotifyEmptyGutterClicked(editorId, isBeforeColumn: true, line: 2, isRightButton: false);
        await FileTabHarness.WaitUntil(() =>
        {
            var res = manager.ExecuteCommandAsync("acme.gutter.clicks", []).GetAwaiter().GetResult();
            return res is JsonArray arr && arr.Count == 1;
        });

        var result = await manager.ExecuteCommandAsync("acme.gutter.clicks", []);
        var click = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(result)[0]);
        Assert.Equal(2, click["line"]!.GetValue<int>());
        Assert.Null(click["entryId"]);
        Assert.Equal("left", click["button"]!.GetValue<string>());

        // Clickable marker (order 1) underneath a non-clickable arrow (order 10) on the same line is still hit-testable.
        await manager.ExecuteCommandAsync("acme.gutter.clicks", new JsonArray(JsonValue.Create("overlap"), JsonValue.Create(editorId)));
        await FileTabHarness.WaitUntil(() => h.CodeView.PluginOverlayControl.Snapshot.BeforeGutter.Length == 2);

        Assert.True(h.CodeView.PluginOverlayControl.TryFindGutterEntry(isBeforeColumn: true, modelLine: 2, out var clickableHit, clickableOnly: true));
        Assert.Equal("bp:2", clickableHit.EntryId);
        Assert.True(h.CodeView.PluginOverlayControl.TryFindGutterEntry(isBeforeColumn: true, modelLine: 2, out var topmostHit, clickableOnly: false));
        Assert.Equal("paused:2", topmostHit.EntryId);
    }
}
