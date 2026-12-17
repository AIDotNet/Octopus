using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Files.Lsp;
using Octopus.App.Plugins;
using Octopus.App.Tests.Files;
using Octopus.Core.Plugins;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Editor.Lsp;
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

    [AvaloniaFact]
    public async Task Lsp_definition_and_findReferences_return_locations_with_preview_and_require_permission()
    {
        var manager = AppHost.Get<PluginManager>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Experiments.CodeEditor = true;
            s.Experiments.LanguageServer = true;
        });

        WriteTestPackage(
            "acme.lspdenied",
            """
            {
              "schema": 1,
              "id": "acme.lspdenied",
              "name": "Lsp Denied",
              "version": "1.0.0",
              "main": "main.js",
              "engines": { "api": 0, "engine": ">=2.8.0" },
              "permissions": { "textEditor": ["read"] },
              "contributes": { "commands": [{ "id": "acme.lspdenied.tryDenied", "title": "Try" }] }
            }
            """,
            """
            import { commands, lsp } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('acme.lspdenied.tryDenied', async () => {
                try {
                  await lsp.definition();
                  return 'allowed';
                } catch (err) {
                  return err.code;
                }
              }));
            }
            """);

        WriteTestPackage(
            "acme.lspnav",
            """
            {
              "schema": 1,
              "id": "acme.lspnav",
              "name": "Lsp Nav",
              "version": "1.0.0",
              "main": "main.js",
              "engines": { "api": 0, "engine": ">=2.8.0" },
              "permissions": { "textEditor": ["read"], "lsp": true },
              "contributes": { "commands": [{ "id": "acme.lspnav.query", "title": "Query" }] }
            }
            """,
            """
            import { commands, lsp, textEditor } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('acme.lspnav.query', async (mode, edId, line, col) => {
                if (mode === 'definition') return await lsp.definition(edId, { line, column: col });
                if (mode === 'references') return await lsp.findReferences(edId, { line, column: col });
                if (mode === 'action') return await textEditor.runAction(edId, 'editor.action.revealDefinition');
                if (mode === 'badAction') {
                  try { await textEditor.runAction(edId, 'unknown.action'); return 'ok'; }
                  catch (e) { return e.code; }
                }
                return null;
              }));
            }
            """);

        EnableTestPackage("acme.lspdenied", new PluginPermissionGrant("textEditor.read", "granted", []));
        EnableTestPackage(
            "acme.lspnav",
            new PluginPermissionGrant("textEditor.read", "granted", []),
            new PluginPermissionGrant("lsp", "granted", []));
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.lspdenied", waitForActivation: true);
        await manager.EnsureActiveAsync("acme.lspnav", waitForActivation: true);

        await using var lspHarness = new InMemoryLspHarness();
        AppHost.Get<FakeLanguageServerManager>().CustomAttach = (editor, filePath, languageId, workspaceRoot, ct) =>
            lspHarness.AttachAsync(editor, filePath, languageId, workspaceRoot, ct);

        using var h = await FileTabHarness.OpenAsync("class Foo {\n  void Bar() {}\n  void Baz() { Bar(); }\n}\n", "Foo.cs");
        var editorId = h.Code.EditorInstanceId;
        var fullFilePath = Path.GetFullPath(h.Code.Path);

        // Without "lsp" permission, querying LSP is rejected with PermissionDenied.
        var deniedCode = await manager.ExecuteCommandAsync("acme.lspdenied.tryDenied", []);
        Assert.Equal("PermissionDenied", deniedCode?.GetValue<string>());

        // Definition returns normalized { path, line, column, length, preview } via SourceGen NativeAOT JSON.
        var defs = Assert.IsType<JsonArray>(await manager.ExecuteCommandAsync(
            "acme.lspnav.query",
            new JsonArray(JsonValue.Create("definition"), JsonValue.Create(editorId), JsonValue.Create(3), JsonValue.Create(17))));
        var def = Assert.IsType<JsonObject>(Assert.Single(defs));
        Assert.Equal(fullFilePath, def["path"]!.GetValue<string>());
        Assert.Equal(2, def["line"]!.GetValue<int>());
        Assert.Equal(8, def["column"]!.GetValue<int>());
        Assert.Equal(3, def["length"]!.GetValue<int>());
        Assert.Equal("void Bar() {}", def["preview"]!.GetValue<string>());

        // References returns all matched locations with previews.
        var refs = Assert.IsType<JsonArray>(await manager.ExecuteCommandAsync(
            "acme.lspnav.query",
            new JsonArray(JsonValue.Create("references"), JsonValue.Create(editorId), JsonValue.Create(2), JsonValue.Create(8))));
        Assert.Equal(2, refs.Count);
        Assert.Equal(3, refs[1]!["line"]!.GetValue<int>());
        Assert.Equal("void Baz() { Bar(); }", refs[1]!["preview"]!.GetValue<string>());

        // Supported read/navigation actions run cleanly; unsupported actions return InvalidArgument.
        Assert.True((await manager.ExecuteCommandAsync(
            "acme.lspnav.query",
            new JsonArray(JsonValue.Create("action"), JsonValue.Create(editorId), JsonValue.Create(3), JsonValue.Create(17))))!.GetValue<bool>());
        Assert.Equal("InvalidArgument", (await manager.ExecuteCommandAsync(
            "acme.lspnav.query",
            new JsonArray(JsonValue.Create("badAction"), JsonValue.Create(editorId), JsonValue.Create(3), JsonValue.Create(17))))!.GetValue<string>());
    }

    private sealed class InMemoryLspHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<IAsyncDisposable> _cleanups = [];

        public async Task<IDisposable?> AttachAsync(
            CodeEditor editor,
            string filePath,
            string languageId,
            string? workspaceRoot,
            CancellationToken cancellationToken)
        {
            var fullPath = Path.GetFullPath(filePath);
            var docUri = new Uri(fullPath);
            var rootDir = string.IsNullOrWhiteSpace(workspaceRoot) ? Path.GetDirectoryName(fullPath)! : Path.GetFullPath(workspaceRoot);
            var rootUri = new Uri(rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar);

            var clientOutServerIn = new ChannelPipeStream();
            var serverOutClientIn = new ChannelPipeStream();

            var serverTask = RunServerLoopAsync(clientOutServerIn, serverOutClientIn, docUri.AbsoluteUri, _cts.Token);
            var client = new LanguageClient(new LanguageClientOptions
            {
                Name = "test-lsp",
                ClientName = "OctopusTests",
                RootUri = rootUri,
                ShutdownTimeout = TimeSpan.FromMilliseconds(200),
            });
            await Dispatcher.UIThread.InvokeAsync(() => client.StartAsync(serverOutClientIn, clientOutServerIn, cancellationToken));
            var inner = await Dispatcher.UIThread.InvokeAsync(() => editor.AttachLanguageClient(client, docUri, languageId));
            var handle = new LanguageServerManager.AttachmentHandle(
                inner,
                () =>
                {
                    clientOutServerIn.Complete();
                    serverOutClientIn.Complete();
                    client.Dispose();
                },
                client,
                docUri);
            _cleanups.Add(new AsyncCleanup(serverTask, handle, client, clientOutServerIn, serverOutClientIn));
            return handle;
        }

        private static async Task RunServerLoopAsync(Stream input, Stream output, string docUri, CancellationToken ct)
        {
            var writeLock = new SemaphoreSlim(1, 1);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(input, ct).ConfigureAwait(false);
                    if (body is null) break;
                    if (JsonNode.Parse(body) is not JsonObject msg) continue;
                    var id = msg["id"];
                    var method = msg["method"]?.GetValue<string>();
                    if (id is null || method is null) continue;

                    JsonNode? result = method switch
                    {
                        "initialize" => new JsonObject
                        {
                            ["capabilities"] = new JsonObject
                            {
                                ["definitionProvider"] = true,
                                ["referencesProvider"] = true,
                            },
                        },
                        "textDocument/definition" => new JsonArray(
                            new JsonObject
                            {
                                ["uri"] = docUri,
                                ["range"] = Range(1, 7, 1, 10),
                            }),
                        "textDocument/references" => new JsonArray(
                            new JsonObject
                            {
                                ["uri"] = docUri,
                                ["range"] = Range(1, 7, 1, 10),
                            },
                            new JsonObject
                            {
                                ["uri"] = docUri,
                                ["range"] = Range(2, 15, 2, 18),
                            }),
                        "shutdown" => null,
                        _ => new JsonArray(),
                    };

                    var response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["result"] = result,
                    };
                    var payload = Encoding.UTF8.GetBytes(response.ToJsonString());
                    var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
                    await writeLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await output.WriteAsync(header, ct).ConfigureAwait(false);
                        await output.WriteAsync(payload, ct).ConfigureAwait(false);
                        await output.FlushAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static JsonObject Range(int startLine, int startChar, int endLine, int endChar) => new()
        {
            ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startChar },
            ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endChar },
        };

        private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(64);
            var one = new byte[1];
            while (true)
            {
                var n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (n == 0) return null;
                headerBytes.Add(one[0]);
                var c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                {
                    break;
                }
            }
            var headers = Encoding.ASCII.GetString([.. headerBytes]);
            var contentLength = 0;
            foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
                {
                    contentLength = len;
                }
            }
            if (contentLength <= 0) return null;
            var buffer = new byte[contentLength];
            var read = 0;
            while (read < contentLength)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
                if (n == 0) return null;
                read += n;
            }
            return Encoding.UTF8.GetString(buffer);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            foreach (var c in _cleanups)
            {
                await c.DisposeAsync();
            }
            _cts.Dispose();
        }

        private sealed class AsyncCleanup(
            Task serverTask,
            IDisposable handle,
            LanguageClient client,
            ChannelPipeStream s1,
            ChannelPipeStream s2) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                s1.Complete();
                s2.Complete();
                handle.Dispose();
                await client.DisposeAsync();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
        }

        private sealed class ChannelPipeStream : Stream
        {
            private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();
            private byte[]? _current;
            private int _offset;

            public void Complete() => _channel.Writer.TryComplete();

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return;
                _channel.Writer.TryWrite(buffer.AsSpan(offset, count).ToArray());
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!buffer.IsEmpty)
                {
                    _channel.Writer.TryWrite(buffer.ToArray());
                }
                return ValueTask.CompletedTask;
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                while (_current is null || _offset >= _current.Length)
                {
                    if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return 0;
                    }
                    if (_channel.Reader.TryRead(out var next) && next.Length > 0)
                    {
                        _current = next;
                        _offset = 0;
                    }
                }
                var copy = Math.Min(buffer.Length, _current.Length - _offset);
                _current.AsSpan(_offset, copy).CopyTo(buffer.Span);
                _offset += copy;
                return copy;
            }
        }
    }

    [AvaloniaFact]
    public async Task Editor_context_menu_location_appears_in_editor_context_menu_and_forwards_cursor_context()
    {
        var manager = AppHost.Get<PluginManager>();
        var editorService = AppHost.Get<PluginTextEditorService>();

        WriteTestPackage(
            "acme.editormenu",
            """
            {
              "schema": 1,
              "id": "acme.editormenu",
              "name": "Editor Context",
              "version": "1.0.0",
              "main": "main.js",
              "engines": { "api": 0, "engine": ">=2.8.0" },
              "permissions": { "textEditor": ["read"] },
              "contributes": {
                "commands": [{ "id": "acme.editormenu.inspectSymbol", "title": "Inspect Symbol" }],
                "menus": { "editor/context": [{ "command": "acme.editormenu.inspectSymbol", "icon": "search" }] }
              }
            }
            """,
            """
            import { commands } from 'octopus';
            let lastCtx = null;
            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('acme.editormenu.inspectSymbol', context => {
                if (context?.probe) return lastCtx;
                lastCtx = context;
                return true;
              }));
            }
            """);

        EnableTestPackage("acme.editormenu", new PluginPermissionGrant("textEditor.read", "granted", []));
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.editormenu", waitForActivation: true);

        using var h = await FileTabHarness.OpenAsync("helloSymbol world\nsecond line\n", "Demo.cs");
        await editorService.SetSelectionsAsync(
            manager.Hosts.Single(p => p.Id == "acme.editormenu"),
            h.Code.EditorInstanceId,
            new JsonArray(new JsonObject
            {
                ["startLine"] = 1,
                ["startColumn"] = 1,
                ["endLine"] = 1,
                ["endColumn"] = 12,
            }));

        await FileTabHarness.WaitUntil(() =>
            TKCode.Arc.ContextMenu.GetMenu(h.CodeView.EditorControl) is MenuSurface s
            && s.Items.OfType<MenuEntry>().Any(i => string.Equals(i.Header?.ToString(), "Inspect Symbol", StringComparison.Ordinal)));

        var menu = Assert.IsType<MenuSurface>(TKCode.Arc.ContextMenu.GetMenu(h.CodeView.EditorControl));
        var entry = Assert.Single(menu.Items.OfType<MenuEntry>(), i => string.Equals(i.Header?.ToString(), "Inspect Symbol", StringComparison.Ordinal));
        Assert.NotNull(entry.Command);
        entry.Command!.Execute(entry.CommandParameter);

        await FileTabHarness.WaitUntil(() =>
        {
            var probe = manager.ExecuteCommandAsync("acme.editormenu.inspectSymbol", new JsonArray(new JsonObject { ["probe"] = true }))
                .GetAwaiter().GetResult();
            return probe is JsonObject;
        });

        var captured = Assert.IsType<JsonObject>(
            await manager.ExecuteCommandAsync("acme.editormenu.inspectSymbol", new JsonArray(new JsonObject { ["probe"] = true })));
        Assert.Equal(h.Code.EditorInstanceId, captured["editorId"]!.GetValue<string>());
        Assert.Equal(h.Code.Path, captured["path"]!.GetValue<string>());
        Assert.Equal("helloSymbol", captured["selectedText"]!.GetValue<string>());
        Assert.Equal(1, captured["line"]!.GetValue<int>());
        Assert.False(captured["isRemote"]!.GetValue<bool>());
    }
}
