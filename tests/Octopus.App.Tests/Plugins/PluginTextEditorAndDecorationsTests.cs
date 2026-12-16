using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Files.Code;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.App.Tests.Files;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginTextEditorAndDecorationsTests
{
    [Fact]
    public void GitGutter_builtin_plugin_manifest_is_valid_and_lazy_activates_onEditor()
    {
        var builtinDir = Path.Combine(AppContext.BaseDirectory, "BuiltinPlugins", "octopus.git-gutter");
        Assert.True(Directory.Exists(builtinDir), $"Builtin plugin directory missing: {builtinDir}");

        var parsed = PluginManifestReader.ReadPackage(builtinDir, PluginSource.Builtin, requireDirectoryName: true);
        Assert.True(parsed.IsValid, string.Join("\n", parsed.Issues));
        Assert.Empty(parsed.Issues);

        var manifest = parsed.Manifest!;
        Assert.Equal("octopus.git-gutter", manifest.Id);
        Assert.True(manifest.Builtin);
        Assert.Contains("onEditor", manifest.Activation);
        Assert.Equal(">=2.8.0", manifest.Engines.Engine);
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "git");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "textEditor.decorate");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "textEditor.write");
    }

    [AvaloniaFact]
    public async Task CodeViewerView_registers_with_PluginTextEditorService_renders_gutter_and_applies_versioned_edits()
    {
        var editorService = AppHost.Get<PluginTextEditorService>();
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();

        var plugin = manager.Find("octopus.git-gutter");
        Assert.NotNull(plugin);

        using var harness = await FileTabHarness.OpenAsync("line1\nline2\nline3\nline4\n", "Sample.cs");
        var editorId = harness.Code.EditorInstanceId;

        await FileTabHarness.WaitUntil(() => editorService.TryReadBuffer(editorId) is not null);
        var buffer = editorService.TryReadBuffer(editorId);
        Assert.NotNull(buffer);
        Assert.Contains("line2", buffer!.Text);

        // Create bar & boundary-pill decoration types and apply them.
        editorService.CreateDecorationType(plugin!, "mod-bar", JsonNode.Parse("""
            {
              "gutter": { "position": "afterLineNumbers", "order": 10, "shape": "bar", "color": "#3B82F6", "width": 3, "clickable": true },
              "overviewRuler": { "color": "#3B82F6", "lane": "left" }
            }
            """)!.AsObject());
        editorService.CreateDecorationType(plugin!, "del-pill", JsonNode.Parse("""
            {
              "gutter": { "position": "afterLineNumbers", "order": 10, "shape": "pill", "placement": "afterLine", "color": "danger", "width": 3, "clickable": true }
            }
            """)!.AsObject());

        editorService.SetDecorations(plugin!, editorId, "mod-bar", JsonNode.Parse("""
            [{ "id": "h1", "startLine": 2, "endLine": 3, "hoverText": "Modified 2 lines" }]
            """)!.AsArray());
        editorService.SetDecorations(plugin!, editorId, "del-pill", JsonNode.Parse("""
            [{ "id": "h2", "startLine": 4, "endLine": 4, "hoverText": "Deleted 1 line" }]
            """)!.AsArray());

        await FileTabHarness.WaitUntil(() => harness.CodeView.PluginOverlayControl.Snapshot.AfterGutter.Length == 2);
        var overlay = harness.CodeView.PluginOverlayControl;
        Assert.True(overlay.Snapshot.HasAfterGutter);
        Assert.True(overlay.Snapshot.HasClickableAfter);
        Assert.Single(overlay.Snapshot.OverviewMarks);

        // Hit-testing matches both multi-line bar and afterLine deletion pill.
        Assert.True(overlay.TryFindGutterEntry(isBeforeColumn: false, modelLine: 2, out var hitBar));
        Assert.Equal("h1", hitBar.EntryId);
        Assert.True(overlay.TryFindGutterEntry(isBeforeColumn: false, modelLine: 4, out var hitPill));
        Assert.Equal("h2", hitPill.EntryId);

        // Version-guarded edits reject stale expectedVersion and apply matching version cleanly.
        var stale = await editorService.ApplyEditsAsync(
            plugin!,
            editorId,
            JsonNode.Parse("""[{ "range": { "startLine": 2, "startColumn": 1, "endLine": 2, "endColumn": 999 }, "text": "replaced" }]""")!.AsArray(),
            expectedVersion: buffer.Version + 99,
            pushUndoStop: true);
        Assert.False(stale["applied"]!.GetValue<bool>());
        Assert.Equal("versionMismatch", stale["reason"]!.GetValue<string>());

        var applied = await editorService.ApplyEditsAsync(
            plugin!,
            editorId,
            JsonNode.Parse("""[{ "range": { "startLine": 2, "startColumn": 1, "endLine": 2, "endColumn": 999 }, "text": "replaced" }]""")!.AsArray(),
            expectedVersion: buffer.Version,
            pushUndoStop: true);
        Assert.True(applied["applied"]!.GetValue<bool>());
        Assert.Contains("replaced", harness.CodeEditor.Text);

        // Undo reverts plugin edit cleanly.
        harness.CodeEditor.Undo();
        Assert.Contains("line2", harness.CodeEditor.Text);

        // Mount and remove a declarative ViewZone inside the editor.
        editorService.SetViewZone(
            plugin!,
            editorId,
            "preview-zone",
            "vz:test-1",
            afterLine: 2,
            heightInLines: 3,
            JsonNode.Parse("""{ "t": "Text", "p": { "value": "Previous hunk" } }"""));
        Dispatcher.UIThread.RunJobs();
        editorService.RemoveViewZone(plugin!, editorId, "preview-zone");
        Dispatcher.UIThread.RunJobs();

        // Removing plugin clears all its decorations cleanly.
        editorService.RemoveAll(plugin!);
        await FileTabHarness.WaitUntil(() => harness.CodeView.PluginOverlayControl.Snapshot.IsEmpty);
    }

    [AvaloniaFact]
    public async Task PluginDecorationsService_updates_items_project_badges_and_file_nodes()
    {
        var decorations = AppHost.Get<PluginDecorationsService>();
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var plugin = manager.Find("octopus.git-gutter")!;

        string? notifiedItem = null;
        string? notifiedProject = null;
        decorations.ItemDecorationChanged += id => notifiedItem = id;
        decorations.ProjectBadgeChanged += id => notifiedProject = id;

        decorations.SetItemDecoration(plugin, "item-42", JsonNode.Parse("""
            { "badge": "PR#7", "color": "accent", "tooltip": "Open pull request" }
            """)!.AsObject());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("item-42", notifiedItem);

        var itemDec = decorations.GetItemDecoration("item-42");
        Assert.NotNull(itemDec);
        Assert.Equal("PR#7", itemDec!.Badge);

        var row = new ItemRowViewModel(
            new ProjectItem { Id = "item-42", Kind = ProjectItemKind.Agent, Title = "Demo" },
            null,
            false,
            _ => { },
            (_, _) => { },
            _ => Task.CompletedTask,
            _ => { },
            _ => Task.CompletedTask);
        row.ApplyPluginDecoration(itemDec);
        Assert.True(row.HasPluginBadge);
        Assert.Equal("PR#7", row.PluginBadge);

        decorations.SetProjectBadge(plugin, "proj-9", 120);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("proj-9", notifiedProject);
        Assert.Equal(120, decorations.GetProjectBadgeCount("proj-9"));

        var chip = new ProjectChipViewModel(
            new Project { Id = "proj-9", Name = "Demo", Path = "/tmp" },
            isCurrent: false,
            _ => { },
            _ => { },
            _ => { },
            _ => Task.CompletedTask)
        {
            PluginBadgeCount = decorations.GetProjectBadgeCount("proj-9"),
        };
        Assert.True(chip.HasPluginBadge);
        Assert.Equal("99+", chip.PluginBadgeText);

        var node = new FileNodeViewModel(new FileEntry("Program.cs", "/tmp/Program.cs", IsDirectory: false, IsHidden: false), "Program.cs");
        node.ApplyPluginDecoration(new PluginFileDecoration("!", PluginTextEditorService.TryResolveOptionalBrush("warning"), "2 warnings", false));
        Assert.True(node.HasPluginBadge);
        Assert.Equal("!", node.PluginBadge);

        decorations.RemoveAll(plugin);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(decorations.GetItemDecoration("item-42"));
        Assert.Equal(0, decorations.GetProjectBadgeCount("proj-9"));
    }

    [AvaloniaFact]
    public async Task GitGutter_builtin_plugin_activates_in_Jaunt_and_populates_real_git_hunks()
    {
        var locator = new Octopus.Platform.Unix.UnixExecutableLocator();
        var gitExe = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        if (gitExe is null) return;

        var runner = new ProcessRunner();
        void RunGit(string dir, params string[] args)
        {
            var r = runner.RunAsync(gitExe, ["-C", dir, "-c", "commit.gpgsign=false", .. args]).GetAwaiter().GetResult();
            Assert.True(r.Succeeded, r.StandardError);
        }

        var manager = AppHost.Get<PluginManager>();
        manager.AppCommands = AppHost.Get<PluginAppCommandExecutor>();
        await manager.StartAsync();

        // Plugin starts inactive (lazy activation on onEditor).
        var gutterPlugin = manager.Find("octopus.git-gutter");
        Assert.NotNull(gutterPlugin);
        Assert.Equal(PluginHostState.Inactive, gutterPlugin!.State);

        var modifiedBytes = System.Text.Encoding.UTF8.GetBytes("line1\nline3\nline4-modified\nline5\nline6\nline7-added\n");
        using var harness = await FileTabHarness.OpenAsync(
            modifiedBytes,
            "Demo.cs",
            beforeOpen: dir =>
            {
                var filePath = Path.Combine(dir, "Demo.cs");
                RunGit(dir, "init", "-q");
                RunGit(dir, "config", "user.name", "Tester");
                RunGit(dir, "config", "user.email", "t@example.com");
                File.WriteAllText(filePath, "line1\nline2\nline3\nline4\nline5\nline6\n");
                RunGit(dir, "add", ".");
                RunGit(dir, "commit", "-q", "-m", "initial");
                // Delete line2 (pill after line 1), modify line4 (bar on line 3), add line7 at bottom (bar on line 6).
                File.WriteAllBytes(filePath, modifiedBytes);
                AppHost.Get<IProjectService>().AddProject(dir, activate: true);
            });

        // Wait for lazy onEditor activation in Jaunt + git.diffHunks + textEditor.setDecorations.
        await FileTabHarness.WaitUntil(
            () => gutterPlugin.State == PluginHostState.Running
                && harness.CodeView.PluginOverlayControl.Snapshot.AfterGutter.Length == 3,
            milliseconds: 8000);

        var entries = harness.CodeView.PluginOverlayControl.Snapshot.AfterGutter;
        Assert.Equal(3, entries.Length);

        // 1. Deleted line2 -> arrow anchored afterLine on line 1.
        Assert.Equal(PluginGutterShape.Arrow, entries[0].Type.Gutter!.Shape);
        Assert.Equal(PluginGutterPlacement.AfterLine, entries[0].Type.Gutter!.Placement);
        Assert.Equal(1, entries[0].StartLine);

        // 2. Modified line4 -> bar on line 3.
        Assert.Equal(PluginGutterShape.Bar, entries[1].Type.Gutter!.Shape);
        Assert.Equal(3, entries[1].StartLine);

        // 3. Added line7 -> bar on line 6.
        Assert.Equal(PluginGutterShape.Bar, entries[2].Type.Gutter!.Shape);
        Assert.Equal(6, entries[2].StartLine);

        // 4. Built-in octopus.git.stageHunk stages ONLY the modified hunk at line 3.
        var stageResult = await manager.AppCommands!.ExecuteAsync(
            PluginAppCommandExecutor.CommandStageGitHunk,
            new JsonArray((JsonNode)new JsonObject
            {
                ["path"] = harness.Path,
                ["startLine"] = 3,
                ["endLine"] = 3,
                ["editorId"] = harness.Code.EditorInstanceId,
            }),
            TestContext.Current.CancellationToken);
        Assert.NotNull(stageResult);
        Assert.True(stageResult!["staged"]!.GetValue<bool>());
    }
}
