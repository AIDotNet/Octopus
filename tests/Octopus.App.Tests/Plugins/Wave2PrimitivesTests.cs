using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Tests.Files;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.FileSystem;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class Wave2PrimitivesTests
{
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(5);

    private static string WriteTestPackage(string id, string manifestJson, string mainJs, IReadOnlyDictionary<string, string>? extraFiles = null)
    {
        var dir = AppHost.Get<PluginPaths>().PackageDirectoryOf(id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), manifestJson);
        File.WriteAllText(Path.Combine(dir, "main.js"), mainJs);
        if (extraFiles is not null)
        {
            foreach (var (rel, content) in extraFiles)
            {
                var full = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }
        }
        return dir;
    }

    private static void EnableTestPackage(string id, params PluginPermissionGrant[] grants) =>
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            ScopedGrants = [.. grants],
        });

    [AvaloniaFact]
    public async Task WebviewAssetServer_LazyStarts_EnforcesCspAndContainment_AndBridgesWebSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = AppHost.Get<PluginManager>();
        var server = AppHost.Get<PluginWebviewAssetServer>();
        Assert.False(server.IsStarted);

        var pkgDir = WriteTestPackage(
            "acme.wv",
            """
            {
              "schema": 1,
              "id": "acme.wv",
              "name": "Webview Test",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.6.0" },
              "main": "main.js",
              "permissions": {
                "webview": true,
                "net": { "hosts": ["api.example.com"] }
              },
              "contributes": {
                "views": [
                  { "id": "acme.wv.main", "title": "WV", "renderer": "webview", "entry": "web/index.html" }
                ]
              }
            }
            """,
            """
            import { views } from 'octopus';
            export function activate() {
              views.register('acme.wv.main', {
                open(ctx) {
                  ctx.webview?.onDidReceiveMessage(msg => {
                    ctx.webview.postMessage({ pong: (msg?.ping ?? 0) * 2 });
                  });
                  return { fallbackRender: () => ({ t: 'Text', p: { value: 'fallback' } }) };
                }
              });
            }
            """,
            new Dictionary<string, string>
            {
                ["web/index.html"] = "<!doctype html><html><head><title>WV</title></head><body><h1>Hi</h1></body></html>",
            });

        var outsideSecret = Path.Combine(Path.GetDirectoryName(pkgDir)!, $"secret-{Guid.NewGuid():N}.txt");
        File.WriteAllText(outsideSecret, "TOP_SECRET");
        try
        {
            EnableTestPackage(
                "acme.wv",
                new PluginPermissionGrant("webview", "granted", []),
                new PluginPermissionGrant("net", "granted", ["api.example.com"]));
            await manager.StartAsync();

            var plugin = await manager.EnsureActiveAsync("acme.wv", waitForActivation: true);
            Assert.NotNull(plugin);

            using var session = server.CreateSession(plugin!, "tab:wv-1", "web/index.html");
            Assert.True(server.IsStarted);
            Assert.Equal(64, session.Token.Length);

            var openCtx = new JsonObject
            {
                ["instanceId"] = "tab:wv-1",
                ["visible"] = true,
                ["webview"] = new JsonObject { ["baseUrl"] = session.BaseUri.AbsoluteUri, ["supported"] = true },
            };
            await plugin!.InvokeAsync("view.open", new JsonArray(JsonValue.Create("view"), JsonValue.Create("acme.wv.main"), openCtx));

            using var http = new HttpClient();

            // 1. Entry HTML serves with strict CSP + injected bridge.js
            using var entryResp = await http.GetAsync(session.EntryUri, ct);
            Assert.Equal(HttpStatusCode.OK, entryResp.StatusCode);
            var html = await entryResp.Content.ReadAsStringAsync(ct);
            Assert.Contains($"<script src=\"/wv/{session.Token}/_octopus/bridge.js\"></script>", html, StringComparison.Ordinal);
            Assert.True(entryResp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
            var csp = string.Join(" ", cspValues);
            Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
            Assert.Contains("https://api.example.com", csp, StringComparison.Ordinal);
            Assert.Contains($"ws://127.0.0.1:{server.Port}", csp, StringComparison.Ordinal);

            // 2. Bridge script exposes window.octopus and theme CSS vars
            using var bridgeResp = await http.GetAsync(new Uri(session.BaseUri, "_octopus/bridge.js"), ct);
            Assert.Equal(HttpStatusCode.OK, bridgeResp.StatusCode);
            var bridgeJs = await bridgeResp.Content.ReadAsStringAsync(ct);
            Assert.Contains("window.octopus", bridgeJs, StringComparison.Ordinal);
            Assert.Contains("--octopus-bg", bridgeJs, StringComparison.Ordinal);

            // 3. Invalid token and path traversal are rejected with 403
            using var badTokenResp = await http.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/wv/invalid-token/web/index.html"), ct);
            Assert.Equal(HttpStatusCode.Forbidden, badTokenResp.StatusCode);
            using var traversalResp = await http.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/wv/{session.Token}/%2e%2e/{Path.GetFileName(outsideSecret)}"), ct);
            Assert.Equal(HttpStatusCode.Forbidden, traversalResp.StatusCode);

            // 4. Live RFC 6455 WebSocket bidirectional bridge round-trip with Jaunt plugin
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(session.WebSocketUri, ct);
            var outbound = Encoding.UTF8.GetBytes("""{"type":"message","data":{"ping":21}}""");
            await ws.SendAsync(outbound, WebSocketMessageType.Text, endOfMessage: true, ct);

            var recvBuf = new byte[4096];
            using var recvTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            recvTimeout.CancelAfter(DefaultWait);
            var received = await ws.ReceiveAsync(recvBuf, recvTimeout.Token);
            var replyText = Encoding.UTF8.GetString(recvBuf, 0, received.Count);
            var replyObj = JsonNode.Parse(replyText)!.AsObject();
            Assert.Equal("message", replyObj["type"]!.GetValue<string>());
            Assert.Equal(42, replyObj["data"]!["pong"]!.GetValue<int>());

            // 5. Enforce MaxSessionsPerPlugin (4 active sessions max; session #1 already open)
            using var s2 = server.CreateSession(plugin, "tab:wv-2", "web/index.html");
            using var s3 = server.CreateSession(plugin, "tab:wv-3", "web/index.html");
            using var s4 = server.CreateSession(plugin, "tab:wv-4", "web/index.html");
            Assert.Throws<PluginApiException>(() => server.CreateSession(plugin, "tab:wv-5", "web/index.html"));
        }
        finally
        {
            try { File.Delete(outsideSecret); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void UiCanvas_And_CommonLayoutProps_RenderAllOps_AndDispatchClick()
    {
        string? firedHandler = null;
        JsonArray? firedArgs = null;
        var sink = new RecordingSink((h, args) => { firedHandler = h; firedArgs = args; });
        var renderer = new UiRenderer(sink);

        var tree = JsonNode.Parse("""
            {
              "t": "Canvas",
              "p": {
                "width": 200,
                "height": 100,
                "minWidth": 120,
                "maxWidth": 320,
                "minHeight": 60,
                "maxHeight": 180,
                "opacity": 0.85,
                "cursor": "crosshair",
                "coords": "pixels",
                "onClick": { "$h": "canvas:click" },
                "ops": [
                  { "op": "rect", "x": 4, "y": 4, "width": 192, "height": 92, "radius": 6, "fill": "#1E293B", "stroke": "#334155" },
                  { "op": "circle", "x": 50, "y": 50, "radius": 18, "fill": "accent" },
                  { "op": "line", "x1": 10, "y1": 10, "x2": 190, "y2": 90, "color": "#22C55E", "strokeWidth": 2 },
                  { "op": "path", "d": "M 10 80 L 40 20 L 70 80 Z", "stroke": "#F59E0B" },
                  { "op": "linearGradientRect", "x": 100, "y": 10, "width": 80, "height": 30, "stops": [{"color":"#3B82F6","offset":0},{"color":"#8B5CF6","offset":1}] },
                  { "op": "radialGlow", "x": 140, "y": 60, "radius": 24, "color": "#EF4444", "opacity": 0.4 },
                  { "op": "text", "x": 100, "y": 50, "text": "CPU 42%", "color": "#FFFFFF", "fontSize": 12, "align": "center" },
                  { "op": "arc", "x": 160, "y": 60, "radius": 16, "startAngle": -90, "sweepAngle": 210, "stroke": "#22C55E", "strokeWidth": 3 }
                ]
              }
            }
            """);

        var control = renderer.Render(tree, previous: null);
        var canvas = Assert.IsType<PluginCanvasControl>(control);
        Assert.Equal(8, canvas.CompiledOpCount);
        Assert.Equal(120, canvas.MinWidth);
        Assert.Equal(320, canvas.MaxWidth);
        Assert.Equal(60, canvas.MinHeight);
        Assert.Equal(180, canvas.MaxHeight);
        Assert.Equal(0.85, canvas.Opacity, 3);
        Assert.NotNull(canvas.Cursor);

        var window = new Window { Width = 200, Height = 100, Content = canvas };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var pointer = new Pointer(1, PointerType.Mouse, isPrimary: true);
            var pressed = new PointerPressedEventArgs(
                canvas,
                pointer,
                window,
                new Point(45, 30),
                timestamp: 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None);
            canvas.RaiseEvent(pressed);
            Assert.Equal("canvas:click", firedHandler);
            Assert.NotNull(firedArgs);
            Assert.Equal(45, firedArgs![0]!["x"]!.GetValue<double>(), 1);
            Assert.Equal(30, firedArgs[0]!["y"]!.GetValue<double>(), 1);
            Assert.Equal("left", firedArgs[0]!["button"]!.GetValue<string>());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PluginSlot_ZeroCostWhenEmpty_RendersAndUpdatesLive_AndCleansUpOnStop()
    {
        var manager = AppHost.Get<PluginManager>();
        var slotsService = AppHost.Get<PluginSlotsService>();

        var slot = new PluginSlot { SlotId = "file.header.actions", Orientation = Orientation.Horizontal, FilePath = "/tmp/demo.cs" };
        var window = new Window { Width = 400, Height = 120, Content = slot };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            // Zero-cost check when no plugin contributes to this slot.
            Assert.False(slot.IsVisible);
            Assert.Null(slot.Content);

            WriteTestPackage(
                "acme.slot",
                """
                {
                  "schema": 1,
                  "id": "acme.slot",
                  "name": "Slot Demo",
                  "version": "1.0.0",
                  "engines": { "api": 0, "engine": ">=2.6.0" },
                  "main": "main.js",
                  "activation": ["onSlot:file.header.actions"],
                  "contributes": {
                    "commands": [
                      { "id": "acme.slot.bump", "title": "Bump" }
                    ],
                    "slots": [
                      { "id": "acme.slot.btn", "slot": "file.header.actions", "order": 10 }
                    ]
                  }
                }
                """,
                """
                import { commands, slots, ui } from 'octopus';
                export function activate(ctx) {
                  let count = 0;
                  let latestSlotCtx = null;
                  ctx.subscriptions.push(slots.register('acme.slot.btn', slotCtx => {
                    latestSlotCtx = slotCtx;
                    return {
                      render: () => ui.text(`Slot:${slotCtx.filePath}:${count}`),
                    };
                  }));
                  ctx.subscriptions.push(commands.register('acme.slot.bump', () => {
                    count++;
                    latestSlotCtx?.invalidate();
                  }));
                }
                """);

            EnableTestPackage("acme.slot");
            await manager.StartAsync();
            await manager.EnsureActiveAsync("acme.slot", waitForActivation: true);

            await FileTabHarness.WaitUntil(() => slot.IsVisible && FindFirstText(slot) == "Slot:/tmp/demo.cs:0");
            Assert.True(slotsService.HasAny("file.header.actions"));
            Assert.Equal("Slot:/tmp/demo.cs:0", FindFirstText(slot));

            // Trigger live invalidation -> view.update increments rendered slot text in place.
            await manager.ExecuteCommandAsync("acme.slot.bump", []);
            await FileTabHarness.WaitUntil(() => FindFirstText(slot) == "Slot:/tmp/demo.cs:1");
            Assert.Equal("Slot:/tmp/demo.cs:1", FindFirstText(slot));

            // Stop plugin and verify slot collapses cleanly back to hidden.
            await manager.SetEnabledAsync("acme.slot", false);
            await FileTabHarness.WaitUntil(() => !slot.IsVisible);
            Assert.False(slot.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CustomEditor_MatchesSelector_ScopedDocumentIO_AndEnforcesReadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = AppHost.Get<PluginManager>();
        var customEditors = AppHost.Get<PluginCustomEditorService>();
        var tempDir = Directory.CreateTempSubdirectory("octopus-ed-test-").FullName;
        try
        {
            WriteTestPackage(
                "acme.rwed",
                """
                {
                  "schema": 1,
                  "id": "acme.rwed",
                  "name": "RW Editor",
                  "version": "1.0.0",
                  "engines": { "api": 0, "engine": ">=2.6.0" },
                  "main": "main.js",
                  "contributes": {
                    "editors": [
                      { "id": "acme.rwed.myfmt", "title": "MyFmt", "selector": ["*.myfmt"], "priority": "default", "access": "readwrite" }
                    ]
                  }
                }
                """,
                """
                import { editors, ui } from 'octopus';
                export function activate() {
                  editors.register('acme.rwed.myfmt', {
                    async open(doc, ctx) {
                      const content = await doc.readText();
                      await doc.writeText(content + ':edited');
                      const raw = await doc.readBytes(0, 5);
                      const head = new TextDecoder().decode(raw);
                      return {
                        render: () => ui.text(`RW:${head}`),
                      };
                    }
                  });
                }
                """);

            WriteTestPackage(
                "acme.roed",
                """
                {
                  "schema": 1,
                  "id": "acme.roed",
                  "name": "RO Editor",
                  "version": "1.0.0",
                  "engines": { "api": 0, "engine": ">=2.6.0" },
                  "main": "main.js",
                  "contributes": {
                    "editors": [
                      { "id": "acme.roed.rofmt", "title": "RoFmt", "selector": ["*.rofmt"], "priority": "default", "access": "read" }
                    ]
                  }
                }
                """,
                "export function activate() {}");

            EnableTestPackage("acme.rwed");
            EnableTestPackage("acme.roed");
            await manager.StartAsync();
            var rwPlugin = await manager.EnsureActiveAsync("acme.rwed", waitForActivation: true);
            var roPlugin = await manager.EnsureActiveAsync("acme.roed", waitForActivation: true);
            Assert.NotNull(rwPlugin);
            Assert.NotNull(roPlugin);

            var dataFile = Path.Combine(tempDir, "sample.myfmt");
            File.WriteAllText(dataFile, "hello");
            var item = new ProjectItem { Id = "item-myfmt", Kind = ProjectItemKind.File, FilePath = dataFile, Title = "sample.myfmt" };

            using var tabVm = new FileTabViewModel(item, AppHost.Get<IFileTreeService>(), AppHost.Get<ISettingsStore>(), projectRoot: tempDir, watchFile: false);
            var customModel = Assert.IsType<PluginCustomEditorModel>(tabVm.Viewer);
            var view = new FileTabView { DataContext = tabVm };
            var window = new Window { Width = 500, Height = 300, Content = view };
            window.Show();
            try
            {
                await FileTabHarness.WaitUntil(() => FindFirstText(view) == "RW:hello");
                Assert.Equal("hello:edited", File.ReadAllText(dataFile));

                // Cross-plugin isolation: roPlugin cannot access rwPlugin's document instance.
                await Assert.ThrowsAsync<PluginApiException>(() => customEditors.ReadTextAsync(roPlugin!, customModel.InstanceId, null, ct));

                // Read-only enforcement: roPlugin declared "access": "read".
                var roFile = Path.Combine(tempDir, "locked.rofmt");
                File.WriteAllText(roFile, "readonly-data");
                var roMatch = customEditors.FindDefaultEditor(roFile, tempDir);
                Assert.NotNull(roMatch);
                var roDoc = new PluginOpenDocument(roPlugin!, "ed-ro-1", roMatch!.Value.Editor, roFile);
                customEditors.RegisterDocument(roDoc);
                Assert.Equal("readonly-data", await customEditors.ReadTextAsync(roPlugin!, "ed-ro-1", null, ct));
                var ex = await Assert.ThrowsAsync<PluginApiException>(() => customEditors.WriteTextAsync(roPlugin!, "ed-ro-1", "hack", ct));
                Assert.Equal("PermissionDenied", ex.Code);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task TerminalsApi_EnforcesPermissions_ReadsScreen_SendsText_AndCoalescesLiveData()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = AppHost.Get<PluginManager>();
        var registry = AppHost.Get<TerminalSessionRegistry>();
        var terminalService = AppHost.Get<PluginTerminalService>();

        var fakeConn = new FakeTerminalConnection();
        var factory = new FakeTerminalConnectionFactory(fakeConn);
        var spec = new LaunchSpec("/bin/sh", [], Environment.CurrentDirectory, new Dictionary<string, string>());
        var session = registry.GetOrStart("term-test-1", spec, factory, new TerminalSize(80, 24, 8, 16), TerminalPalettes.Dark, ColorScheme.Dark, 500, out _);

        try
        {
            WriteTestPackage(
                "acme.term",
                """
                {
                  "schema": 1,
                  "id": "acme.term",
                  "name": "Terminal Test",
                  "version": "1.0.0",
                  "engines": { "api": 0, "engine": ">=2.6.0" },
                  "main": "main.js",
                  "permissions": {
                    "terminal": ["read", "write"]
                  },
                  "contributes": {
                    "commands": [
                      { "id": "acme.term.run", "title": "Run" }
                    ]
                  }
                }
                """,
                """
                import { commands, terminals } from 'octopus';
                const chunks = [];
                let sub = null;
                export function activate() {
                  commands.register('acme.term.run', async (action) => {
                    if (action === 'list') return await terminals.list();
                    if (action === 'subscribe') {
                      sub = terminals.onDidWriteData('term-test-1', ev => chunks.push(ev.data));
                      return true;
                    }
                    if (action === 'chunks') return chunks.join('');
                    if (action === 'unsubscribe') { sub?.dispose(); sub = null; return true; }
                    if (action === 'screen') return await terminals.getScreenText('term-test-1', { lines: 10 });
                    if (action === 'send') return await terminals.sendText('term-test-1', 'echo hi', { enter: true });
                    return null;
                  });
                }
                """);

            EnableTestPackage("acme.term");
            await manager.StartAsync();
            var plugin = await manager.EnsureActiveAsync("acme.term", waitForActivation: true);
            Assert.NotNull(plugin);

            // 1. Without terminal.read / terminal.write grants, access must fail with PermissionDenied.
            Assert.Throws<PluginApiException>(() => terminalService.List(plugin!));
            Assert.Throws<PluginApiException>(() => terminalService.SendText(plugin!, "term-test-1", "ls", enter: true));

            // 2. Grant terminal.read + terminal.write and verify full E2E round-trip via Jaunt!
            EnableTestPackage(
                "acme.term",
                new PluginPermissionGrant("terminal.read", "granted", []),
                new PluginPermissionGrant("terminal.write", "granted", []));

            var listNode = await manager.ExecuteCommandAsync("acme.term.run", new JsonArray(JsonValue.Create("list")));
            var listArr = Assert.IsType<JsonArray>(listNode);
            Assert.Contains(listArr, item => item?["id"]?.GetValue<string>() == "term-test-1");

            // 3. Subscribe to coalesced live data stream and push output through FakeTerminalConnection.
            await manager.ExecuteCommandAsync("acme.term.run", new JsonArray(JsonValue.Create("subscribe")));
            fakeConn.PushOutput("BUILD_OK_123\r\n");

            var receivedChunk = false;
            var deadline = DateTime.UtcNow + DefaultWait;
            while (DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                var chunksNode = await manager.ExecuteCommandAsync("acme.term.run", new JsonArray(JsonValue.Create("chunks")));
                var chunkText = chunksNode?.GetValue<string>() ?? "";
                if (chunkText.Contains("BUILD_OK_123", StringComparison.Ordinal))
                {
                    receivedChunk = true;
                    break;
                }
                await Task.Delay(30, ct);
            }
            Assert.True(receivedChunk, "Expected coalesced terminals.onDidWriteData chunk containing BUILD_OK_123.");

            // 4. Read screen text & send input with enter=true.
            var screenNode = await manager.ExecuteCommandAsync("acme.term.run", new JsonArray(JsonValue.Create("screen")));
            Assert.Contains("BUILD_OK_123", screenNode?.GetValue<string>() ?? "", StringComparison.Ordinal);

            var sendNode = await manager.ExecuteCommandAsync("acme.term.run", new JsonArray(JsonValue.Create("send")));
            Assert.True(sendNode?.GetValue<bool>());
            await FileTabHarness.WaitUntil(() => fakeConn.ReceivedInput.Contains("echo hi\r", StringComparison.Ordinal));
            Assert.Contains("echo hi\r", fakeConn.ReceivedInput, StringComparison.Ordinal);

            // 5. Unsubscribe cleanly detaches tap.
            await manager.ExecuteCommandAsync("acme.term.run", new JsonArray(JsonValue.Create("unsubscribe")));
        }
        finally
        {
            await registry.CloseAsync("term-test-1", session);
        }
    }

    private static string? FindFirstText(Control root)
    {
        if (root is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) return tb.Text;
        if (root is ContentControl cc && cc.Content is Control c && FindFirstText(c) is { } found) return found;
        if (root is Decorator dec && dec.Child is Control dc && FindFirstText(dc) is { } dfound) return dfound;
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (FindFirstText(child) is { } pf) return pf;
            }
        }
        return null;
    }

    private sealed class RecordingSink(Action<string, JsonArray> onFire) : IUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) => onFire(handlerId, args);
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    private sealed class FakeTerminalConnectionFactory(ITerminalConnection conn) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => conn;
    }

    private sealed class FakeTerminalConnection : ITerminalConnection
    {
        private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _received = new();
        private readonly Lock _gate = new();

        public int ProcessId => 99999;
        public Task<TerminalExit> Exited => _exit.Task;

        public string ReceivedInput
        {
            get { lock (_gate) return _received.ToString(); }
        }

        public void PushOutput(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
        {
            lock (_gate) _received.Append(Encoding.UTF8.GetString(input.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;

        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;

        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>("sh");

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }
}
