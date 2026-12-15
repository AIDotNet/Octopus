using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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

public sealed class Wave3PrimitivesTests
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

    [AvaloniaFact]
    public async Task ContextService_EnforcesNamespaceIsolation_EvaluatesWhen_AndCleansUpOnDisable()
    {
        var manager = AppHost.Get<PluginManager>();
        var ctxService = AppHost.Get<PluginContextService>();

        ctxService.SetHost("project.hasOpen", JsonValue.Create(true));
        ctxService.SetHost("device.kind", JsonValue.Create("local"));
        ctxService.SetHost("editor.languageId", JsonValue.Create("csharp"));

        WriteTestPackage(
            "acme.ctx",
            """
            {
              "schema": 1,
              "id": "acme.ctx",
              "name": "Context Test",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "contributes": {
                "commands": [{ "id": "acme.ctx.run", "title": "Run" }]
              }
            }
            """,
            """
            import { commands, context } from 'octopus';
            const events = [];
            export function activate(ctx) {
              ctx.subscriptions.push(context.onDidChange(ev => events.push(ev)));
              ctx.subscriptions.push(commands.register('acme.ctx.run', (action) => {
                if (action === 'read') return context.get('editor.languageId');
                if (action === 'spoof') { context.set('editor.languageId', 'hacked'); return true; }
                if (action === 'setOwn') { context.set('plugin.acme.ctx.mode', 'review'); return true; }
                if (action === 'events') return events;
                return null;
              }));
            }
            """);

        EnableTestPackage("acme.ctx");
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.ctx", waitForActivation: true);

        var lang = await manager.ExecuteCommandAsync("acme.ctx.run", new JsonArray(JsonValue.Create("read")));
        Assert.Equal("csharp", lang?.GetValue<string>());

        // Spoofing host context key is denied.
        await manager.ExecuteCommandAsync("acme.ctx.run", new JsonArray(JsonValue.Create("spoof")));
        Assert.Equal("csharp", ctxService.Get("editor.languageId")?.GetValue<string>());

        // Setting plugin-owned key succeeds and participates in when-clause evaluation.
        await manager.ExecuteCommandAsync("acme.ctx.run", new JsonArray(JsonValue.Create("setOwn")));
        await FileTabHarness.WaitUntil(() => ctxService.Get("plugin.acme.ctx.mode")?.GetValue<string>() == "review");
        Assert.True(ctxService.EvaluateWhen("hasProject && isLocal && editor.languageId == 'csharp' && plugin.acme.ctx.mode == 'review'"));
        Assert.False(ctxService.EvaluateWhen("plugin.acme.ctx.mode == 'other'"));

        // Disabling plugin cleans up its context keys once retirement finishes.
        await manager.SetEnabledAsync("acme.ctx", false);
        await FileTabHarness.WaitUntil(() => ctxService.Get("plugin.acme.ctx.mode") is null);
        Assert.Null(ctxService.Get("plugin.acme.ctx.mode"));
    }

    [AvaloniaFact]
    public async Task BuiltinCommandCatalog_And_KeybindingsService_ListExecuteAndRespectWhen()
    {
        var manager = AppHost.Get<PluginManager>();
        var ctxService = AppHost.Get<PluginContextService>();
        var keybindings = new PluginKeybindingsService(manager, ctxService, isMac: true);

        WriteTestPackage(
            "acme.kb",
            """
            {
              "schema": 1,
              "id": "acme.kb",
              "name": "Keybinding Test",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "contributes": {
                "commands": [
                  { "id": "acme.kb.trigger", "title": "Trigger" },
                  { "id": "acme.kb.list", "title": "List" }
                ],
                "keybindings": [
                  { "command": "acme.kb.trigger", "mac": "cmd+shift+k", "other": "ctrl+shift+k", "when": "plugin.acme.kb.armed" },
                  { "command": "acme.kb.trigger", "mac": "a", "other": "a" }
                ]
              }
            }
            """,
            """
            import { commands } from 'octopus';
            let hits = 0;
            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('acme.kb.trigger', () => ++hits));
              ctx.subscriptions.push(commands.register('acme.kb.list', async () => ({ hits, commands: await commands.list() })));
            }
            """);

        EnableTestPackage("acme.kb");
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.kb", waitForActivation: true);
        keybindings.Rebuild();

        // 1. Built-in octopus.* commands are listed by commands.list().
        var listResult = (await manager.ExecuteCommandAsync("acme.kb.list", []))!.AsObject();
        var listedCommands = listResult["commands"]!.AsArray();
        Assert.Contains(listedCommands, c => c?["id"]?.GetValue<string>() == PluginAppCommandExecutor.CommandStageGitHunk);
        Assert.Contains(listedCommands, c => c?["id"]?.GetValue<string>() == PluginAppCommandExecutor.CommandEditorSave);
        Assert.Contains(listedCommands, c => c?["id"]?.GetValue<string>() == PluginAppCommandExecutor.CommandEditorRevealLine);
        Assert.Contains(listedCommands, c => c?["id"]?.GetValue<string>() == PluginAppCommandExecutor.CommandWorkspaceOpenFile);

        // 2. Unmodified printable key "a" must NEVER be intercepted.
        var plainA = new KeyEventArgs { Key = Key.A, KeyModifiers = KeyModifiers.None };
        Assert.False(keybindings.TryHandleKeyDown(plainA));

        // 3. Chord cmd+shift+k is ignored when `when` is false, and fires when `when` is true.
        var chordBefore = new KeyEventArgs { Key = Key.K, KeyModifiers = KeyModifiers.Meta | KeyModifiers.Shift };
        Assert.False(keybindings.TryHandleKeyDown(chordBefore));

        ctxService.SetHost("plugin.acme.kb.armed", JsonValue.Create(true));
        var chordAfter = new KeyEventArgs { Key = Key.K, KeyModifiers = KeyModifiers.Meta | KeyModifiers.Shift };
        Assert.True(keybindings.TryHandleKeyDown(chordAfter));
        Assert.True(chordAfter.Handled);

        var ct = TestContext.Current.CancellationToken;
        var hit = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            var r = await manager.ExecuteCommandAsync("acme.kb.list", []) as JsonObject;
            if (r?["hits"]?.GetValue<int>() == 1)
            {
                hit = true;
                break;
            }
            await Task.Delay(25, ct);
        }
        Assert.True(hit, "Expected keybinding command acme.kb.trigger to execute once.");

        // 4. Built-in octopus.editor.revealLine works against an open CodeViewerView.
        using var harness = await FileTabHarness.OpenAsync("a\nb\nc\nd\n", "Reveal.cs");
        var revealed = await manager.ExecuteCommandAsync(
            PluginAppCommandExecutor.CommandEditorRevealLine,
            new JsonArray((JsonNode)new JsonObject { ["editorId"] = harness.Code.EditorInstanceId, ["line"] = 3 }));
        Assert.True(revealed?.GetValue<bool>());
    }

    [AvaloniaFact]
    public async Task TextEditor_OnWillSave_AppliesEditsBeforeDiskWrite_AndCircuitBreaksHangingPlugin()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = AppHost.Get<PluginManager>();
        var editorService = AppHost.Get<PluginTextEditorService>();

        WriteTestPackage(
            "acme.fmt",
            """
            {
              "schema": 1,
              "id": "acme.fmt",
              "name": "Format On Save",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "permissions": { "textEditor": ["decorate", "write"] }
            }
            """,
            """
            import { textEditor } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(textEditor.onWillSave(() => [
                { range: { startLine: 1, startColumn: 1, endLine: 1, endColumn: 6 }, text: 'CLEAN' }
              ]));
            }
            """);

        EnableTestPackage(
            "acme.fmt",
            new PluginPermissionGrant("textEditor.decorate", "granted", []),
            new PluginPermissionGrant("textEditor.write", "granted", []));
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.fmt", waitForActivation: true);

        using var harness = await FileTabHarness.OpenAsync("dirty\nline2\n", "FormatMe.cs");
        await FileTabHarness.WaitUntil(() => editorService.TryReadBuffer(harness.Code.EditorInstanceId) is not null);

        // Mutate document so SaveAsync runs the save pipeline.
        harness.CodeView.EditorControl.Text = "dirty\nline2-edited\n";
        Dispatcher.UIThread.RunJobs();
        Assert.True(await harness.Code.SaveAsync());
        Assert.StartsWith("CLEAN\nline2-edited", File.ReadAllText(harness.Path), StringComparison.Ordinal);

        // Now verify circuit breaker on a hanging onWillSave plugin (500 ms hard timeout, muted after 3 strikes).
        await manager.SetEnabledAsync("acme.fmt", false);
        WriteTestPackage(
            "acme.hang",
            """
            {
              "schema": 1,
              "id": "acme.hang",
              "name": "Hanging Save Hook",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "permissions": { "textEditor": ["write"] }
            }
            """,
            """
            import { textEditor } from 'octopus';
            export function activate(ctx) {
              ctx.subscriptions.push(textEditor.onWillSave(() => new Promise(() => {})));
            }
            """);

        EnableTestPackage("acme.hang", new PluginPermissionGrant("textEditor.write", "granted", []));
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.hang", waitForActivation: true);

        for (var i = 0; i < PluginTextEditorService.WillSaveCircuitBreakerLimit; i++)
        {
            await editorService.RunWillSaveAsync(harness.Code.EditorInstanceId, "manual", ct);
        }

        // 4th call must short-circuit immediately (< 150 ms) because the plugin is muted for the session.
        var sw = Stopwatch.StartNew();
        await editorService.RunWillSaveAsync(harness.Code.EditorInstanceId, "manual", ct);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 150, $"Expected circuit-broken onWillSave to return immediately, took {sw.ElapsedMilliseconds} ms.");
    }

    [AvaloniaFact]
    public async Task Composer_OnWillSendPrompt_And_Agents_ToolMiddleware_EnforcePermissionsAndGuardrails()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = AppHost.Get<PluginManager>();
        var composer = AppHost.Get<PluginComposerService>();
        var agents = AppHost.Get<PluginAgentBridge>();

        WriteTestPackage(
            "acme.policy",
            """
            {
              "schema": 1,
              "id": "acme.policy",
              "name": "Policy Guard",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "permissions": {
                "agents": ["promptIntercept", "toolMiddleware"]
              },
              "contributes": {
                "commands": [{ "id": "acme.policy.audit", "title": "Audit" }]
              }
            }
            """,
            """
            import { agents, commands, composer } from 'octopus';
            const afterEvents = [];
            export function activate(ctx) {
              ctx.subscriptions.push(composer.onWillSendPrompt(ev => {
                if (ev.prompt.includes('FORBIDDEN')) return { cancel: true, reason: 'Blocked secret' };
                return { prompt: ev.prompt.trim(), appendContext: '[POLICY_TAG]' };
              }));
              ctx.subscriptions.push(agents.registerToolMiddleware('acme.policy.mw', {
                before(req) {
                  if ((req.input ?? '').includes('rm -rf')) return { decision: 'deny', reason: 'Destructive command blocked' };
                  return { decision: 'allow' };
                },
                after(ev) {
                  afterEvents.push(`${ev.toolName}:${ev.succeeded}`);
                },
              }));
              ctx.subscriptions.push(commands.register('acme.policy.audit', () => afterEvents));
            }
            """);

        // 1. Activate WITHOUT grants: interceptors must NOT take effect.
        EnableTestPackage("acme.policy");
        await manager.StartAsync();
        await manager.EnsureActiveAsync("acme.policy", waitForActivation: true);

        var ungrantedOutcome = await composer.EvaluateWillSendPromptAsync("i1", "claude", "p1", "/tmp", "FORBIDDEN", ct);
        Assert.False(ungrantedOutcome.Cancelled);
        var ungrantedVerdict = await agents.EvaluateApprovalHooksAsync("i1", "claude", "/tmp", "bash", "exec", "rm -rf /", ct);
        Assert.False(ungrantedVerdict.IsDeny);

        // 2. Grant permissions and reload plugin.
        EnableTestPackage(
            "acme.policy",
            new PluginPermissionGrant("agents.promptIntercept", "granted", []),
            new PluginPermissionGrant("agents.toolMiddleware", "granted", []));
        await manager.ReloadAsync("acme.policy");
        await manager.EnsureActiveAsync("acme.policy", waitForActivation: true);

        // Prompt rewrite + context append
        var rewritten = await composer.EvaluateWillSendPromptAsync("i1", "claude", "p1", "/tmp", "  hello world  ", ct);
        Assert.False(rewritten.Cancelled);
        Assert.Equal("hello world\n\n[POLICY_TAG]", rewritten.Prompt);

        // Prompt cancel
        var cancelled = await composer.EvaluateWillSendPromptAsync("i1", "claude", "p1", "/tmp", "leak FORBIDDEN key", ct);
        Assert.True(cancelled.Cancelled);
        Assert.Equal("Blocked secret", cancelled.CancelReason);

        // Tool middleware before: deny dangerous, allow safe
        var denyVerdict = await agents.EvaluateApprovalHooksAsync("i1", "claude", "/tmp", "bash", "exec", "rm -rf /", ct);
        Assert.True(denyVerdict.IsDeny);
        Assert.Equal("Destructive command blocked", denyVerdict.Reason);

        var allowVerdict = await agents.EvaluateApprovalHooksAsync("i1", "claude", "/tmp", "bash", "exec", "ls -la", ct);
        Assert.False(allowVerdict.IsDeny);

        // Tool middleware after: observes completion via NotifyToolAfterAsync
        await agents.NotifyToolAfterAsync("i1", "claude", "/tmp", "read_file", "read", succeeded: true, durationMs: 12, outputSummary: "ok", ct: ct);
        var audit = (await manager.ExecuteCommandAsync("acme.policy.audit", []))!.AsArray();
        Assert.Contains(audit, x => x?.GetValue<string>() == "read_file:true");
    }

    [AvaloniaFact]
    public async Task PluginsExports_ActivatesExtensionDependencies_InvokesRpc_AndBlocksCycles()
    {
        var manager = AppHost.Get<PluginManager>();

        WriteTestPackage(
            "acme.provider",
            """
            {
              "schema": 1,
              "id": "acme.provider",
              "name": "Provider",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js"
            }
            """,
            """
            import { plugins } from 'octopus';
            export function activate() {
              return {
                add(a, b) { return a + b; },
                async bounceBack() {
                  const consumer = await plugins.getExports('acme.consumer');
                  return await consumer.ping();
                },
              };
            }
            """);

        WriteTestPackage(
            "acme.consumer",
            """
            {
              "schema": 1,
              "id": "acme.consumer",
              "name": "Consumer",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "extensionDependencies": ["acme.provider"],
              "contributes": {
                "commands": [
                  { "id": "acme.consumer.sum", "title": "Sum" },
                  { "id": "acme.consumer.cycle", "title": "Cycle" }
                ]
              }
            }
            """,
            """
            import { commands, plugins } from 'octopus';
            export async function activate(ctx) {
              const api = await plugins.getExports('acme.provider');
              ctx.subscriptions.push(commands.register('acme.consumer.sum', async (a, b) => ({
                sum: await api.add(a, b),
                list: await plugins.list(),
              })));
              ctx.subscriptions.push(commands.register('acme.consumer.cycle', async () => {
                try {
                  await api.bounceBack();
                  return 'unexpected-success';
                } catch (e) {
                  return e.code ?? String(e);
                }
              }));
              return { ping() { return 'pong'; } };
            }
            """);

        EnableTestPackage("acme.provider");
        EnableTestPackage("acme.consumer");
        await manager.StartAsync();

        // Activating acme.consumer must automatically activate its extensionDependency acme.provider first.
        var consumerHost = await manager.EnsureActiveAsync("acme.consumer", waitForActivation: true);
        Assert.NotNull(consumerHost);
        var providerHost = manager.Find("acme.provider");
        Assert.Equal(PluginHostState.Running, providerHost?.State);
        Assert.Contains("add", providerHost!.ExportedMethods);

        // Cross-plugin RPC succeeds across separate Jaunt instances.
        var sumRes = (await manager.ExecuteCommandAsync("acme.consumer.sum", new JsonArray(JsonValue.Create(19), JsonValue.Create(23))))!.AsObject();
        Assert.Equal(42, sumRes["sum"]!.GetValue<int>());
        Assert.Contains(sumRes["list"]!.AsArray(), p => p?["id"]?.GetValue<string>() == "acme.provider");

        // Circular call (consumer -> provider.bounceBack -> consumer.ping) is blocked with CycleDetected.
        var cycleRes = await manager.ExecuteCommandAsync("acme.consumer.cycle", []);
        Assert.Equal("CycleDetected", cycleRes?.GetValue<string>());
    }
}
