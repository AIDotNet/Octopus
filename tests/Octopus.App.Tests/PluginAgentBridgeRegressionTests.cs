using System.Diagnostics;
using System.Text.Json.Nodes;
using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Live;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for Issue #523 (Octopus 2.0 AwAUI plugin host bridge parity):
/// - <c>agents.launch</c> and <c>agents.launchOnSurface</c> handlers
/// - <c>sessions.*</c> lifecycle event broadcasts
/// - Rich <c>sessions.list()</c> and <c>sessions.active</c> payloads
/// - <c>contributes.sidebarSections</c> rendering and dual <c>open(ctx)</c> / <c>getItems</c> protocol support
/// - <c>contributes.contextProviders</c> and <c>contributes.approvalHooks</c> invocation paths
/// - <c>mcp.tool.meta</c> / <c>mcp.tool.remove</c> handling without unsupported warnings
/// </summary>
public sealed class PluginAgentBridgeRegressionTests
{
    [Fact]
    public async Task Agents_launch_rich_sessions_list_lifecycle_events_and_mcp_tool_meta_work_end_to_end()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "demo-project");
        Directory.CreateDirectory(projectDir);

        var pluginsDir = Directory.CreateDirectory(Path.Combine(session.Paths.Root, "test-builtin-plugins")).FullName;
        WriteDemoAutoFixPlugin(pluginsDir);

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
            var projects = AwAppHost.Get<IProjectService>();
            await runtime.InitializeAsync(ct);

            var project = await runtime.AddProjectAsync(projectDir, cancellationToken: ct);
            Assert.NotNull(project);

            var pluginHost = runtime.PluginHost;
            Assert.NotNull(pluginHost);

            await WaitUntilAsync(
                () => pluginHost.Manager.Find("demo.autofix")?.State == PluginHostState.Running,
                TimeSpan.FromSeconds(10),
                ct,
                describe: () =>
                {
                    var h = pluginHost.Manager.Find("demo.autofix");
                    var pkg = pluginHost.Catalog.Find("demo.autofix");
                    var issues = pkg is null ? "null" : string.Join("; ", pkg.Issues.Select(static i => $"{i.Path}: {i.Message}"));
                    var logs = h is null ? "" : string.Join(" | ", h.Log.Select(static l => l.Text));
                    return $"state={h?.State}, err={h?.LastError}, pkgStatus={pkg?.Status}, issues=[{issues}], logs=[{logs}]";
                });

            var host = pluginHost.Manager.Find("demo.autofix");
            Assert.NotNull(host);

            // 1. Verify mcp.tool.meta produced no unsupported warnings in plugin logs.
            var unsupportedWarnings = host.Log
                .Where(static l => l.Text.Contains("mcp.tool.meta", StringComparison.OrdinalIgnoreCase)
                    && l.Text.Contains("not available", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Empty(unsupportedWarnings);

            // 2. agents.launchOnSurface (gui & terminal) and agents.launch.
            var guiIdNode = await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchGui", new JsonArray(), ct);
            var guiItemId = guiIdNode?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(guiItemId));
            Assert.Equal(AgentSurface.Gui, projects.FindItem(guiItemId!)?.Surface);

            var defaultIdNode = await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchDefault", new JsonArray(), ct);
            var defaultItemId = defaultIdNode?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(defaultItemId));
            Assert.NotEqual(guiItemId, defaultItemId);

            var termIdNode = await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchTerminal", new JsonArray(), ct);
            var termItemId = termIdNode?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(termItemId));
            var terminal = projects.FindItem(termItemId!);
            Assert.NotNull(terminal);
            Assert.Equal(AgentSurface.Terminal, terminal.Surface);
            Assert.NotNull(terminal.Launch);
            Assert.Equal("default", terminal.Launch.AccountId);
            Assert.True(terminal.Launch.BackendPinned);
            Assert.Equal("test-model", terminal.Launch.Model);

            // workingDirectory outside project root must be rejected.
            await Assert.ThrowsAsync<PluginInvokeException>(() =>
                pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchOutside", new JsonArray(), ct));

            // Explicit targets must not depend on whichever project is currently selected.
            var otherDir = Directory.CreateDirectory(Path.Combine(session.Paths.Root, "other-project")).FullName;
            var other = await runtime.AddProjectAsync(otherDir, activate: false, cancellationToken: ct);
            var targetArgs = new JsonArray(other.Id, otherDir);
            var targeted = await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchTarget", targetArgs, ct);
            Assert.NotNull(targeted);
            var targetedId = targeted.GetValue<string>();
            var targetItem = Assert.Single(other.Items, i => i.Id == targetedId);
            Assert.Equal(project.Id, projects.Current?.Id);
            Assert.Equal(AgentSurface.Gui, targetItem.Surface);
            Assert.NotNull(targetItem.Launch);
            Assert.Equal("account:default", targetItem.Launch.BackendRef);
            Assert.True(targetItem.Launch.ModelPinned);
            Assert.Null(targetItem.Launch.Model);
            await Assert.ThrowsAsync<PluginInvokeException>(() =>
                pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchTarget", new JsonArray(other.Id, projectDir), ct));
            await Assert.ThrowsAsync<PluginInvokeException>(() =>
                pluginHost.Manager.ExecuteCommandAsync("demo.autofix.launchTarget", new JsonArray("missing", projectDir), ct));

            // 3. sessions.list() returns rich 1.x-compatible fields alongside id.
            var sessionsNode = await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.listSessions", new JsonArray(), ct);
            var sessionsArr = Assert.IsType<JsonArray>(sessionsNode);
            var guiSession = sessionsArr
                .OfType<JsonObject>()
                .FirstOrDefault(o => string.Equals(o["itemId"]?.GetValue<string>(), guiItemId, StringComparison.Ordinal));
            Assert.NotNull(guiSession);
            Assert.Equal(guiItemId, guiSession["id"]?.GetValue<string>());
            Assert.Equal("claude", guiSession["agentId"]?.GetValue<string>());
            Assert.False(string.IsNullOrWhiteSpace(guiSession["workingDirectory"]?.GetValue<string>()));
            Assert.NotNull(guiSession["state"]);
            Assert.NotNull(guiSession["isTurnActive"]);
            Assert.NotNull(guiSession["isActive"]);
            Assert.NotNull(guiSession["lastActiveAt"]);
            Assert.Equal(project.Id, guiSession["projectId"]?.GetValue<string>());
            Assert.NotNull(guiSession["phase"]);
            Assert.True(guiSession.ContainsKey("pendingApproval"));

            // 4. Session lifecycle events broadcast to subscribed plugins.
            pluginHost.Agents.NotifySessionStarted(guiItemId!, "claude", "Claude", "Demo", projectDir);
            pluginHost.Agents.NotifySessionStateChanged(guiItemId!, "claude", "working", phase: "working", isWaitingApproval: false);
            pluginHost.Agents.NotifyTurnStarted(guiItemId!, "claude", "claude-sonnet-4");
            pluginHost.Agents.NotifyToolCalled(guiItemId!, "claude", "bash", "execute", "completed");
            pluginHost.Agents.NotifyTurnFinished(guiItemId!, "claude", "end_turn", cancelled: false, durationSeconds: 1.5, totalTokens: 120, error: null);
            pluginHost.Agents.NotifySessionEnded(guiItemId!, "claude", "closed");

            await WaitUntilAsync(
                async () =>
                {
                    var evNode = await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.getEvents", new JsonArray(), ct);
                    return evNode?["observed"] is JsonArray arr && arr.Count >= 6;
                },
                TimeSpan.FromSeconds(5),
                ct);

            var eventsResult = Assert.IsType<JsonObject>(
                await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.getEvents", new JsonArray(), ct));
            var observedKinds = Assert.IsType<JsonArray>(eventsResult["observed"])
                .OfType<JsonObject>()
                .Select(static o => o["kind"]?.GetValue<string>())
                .ToList();
            Assert.Contains("started", observedKinds);
            Assert.Contains("stateChanged", observedKinds);
            Assert.Contains("turnStarted", observedKinds);
            Assert.Contains("toolCalled", observedKinds);
            Assert.Contains("turnFinished", observedKinds);
            Assert.Contains("ended", observedKinds);

            // 5. contextProviders query & resolve.
            var suggestions = await pluginHost.Agents.QueryContextAsync("task:urgent", projectDir, "claude", ct);
            var suggestion = Assert.Single(suggestions);
            Assert.Equal("demo.autofix.tasks", suggestion.ProviderId);
            Assert.Equal("42", suggestion.ItemId);
            Assert.Contains("urgent", suggestion.Label, StringComparison.Ordinal);

            var resolvedContext = await pluginHost.Agents.ResolveContextAsync("demo.autofix.tasks", "42", projectDir, "claude", ct);
            Assert.NotNull(resolvedContext);
            Assert.Contains("<plugin_context provider=\"demo.autofix.tasks\" title=\"Task 42\">", resolvedContext, StringComparison.Ordinal);
            Assert.Contains("Body for task 42", resolvedContext, StringComparison.Ordinal);

            // 6. approvalHooks evaluate (deny vs allow).
            var denyVerdict = await pluginHost.Agents.EvaluateApprovalHooksAsync(
                guiItemId!,
                "claude",
                projectDir,
                "rm -rf /tmp/demo",
                "execute",
                null,
                ct);
            Assert.True(denyVerdict.IsDeny);
            Assert.Equal("Blocked by demo.guard", denyVerdict.Reason);

            var allowVerdict = await pluginHost.Agents.EvaluateApprovalHooksAsync(
                guiItemId!,
                "claude",
                projectDir,
                "git status",
                "read",
                null,
                ct);
            Assert.False(allowVerdict.IsDeny);
            Assert.False(allowVerdict.IsAsk);

            // 7. sidebarSections dual protocol: declarative open(ctx) + getItems/onActivate.
            var viewSection = await pluginHost.Sidebar.OpenOrLoadSectionAsync("demo.autofix.section.view", ct);
            Assert.NotNull(viewSection.Surface);
            Assert.NotNull(viewSection.Surface!.Tree);
            await viewSection.Surface.DisposeAsync();

            var itemsSection = await pluginHost.Sidebar.OpenOrLoadSectionAsync("demo.autofix.section.items", ct);
            Assert.Null(itemsSection.Surface);
            var sectionItem = Assert.Single(itemsSection.Items);
            Assert.Equal("item-1", sectionItem.Id);
            Assert.Equal("Fix #523", sectionItem.Label);
            Assert.Equal("P0", sectionItem.Badge);

            await pluginHost.Sidebar.ActivateSectionItemAsync("demo.autofix.section.items", "item-1", ct);
            var afterActivate = Assert.IsType<JsonObject>(
                await pluginHost.Manager.ExecuteCommandAsync("demo.autofix.getEvents", new JsonArray(), ct));
            Assert.Equal("item-1", afterActivate["activatedItem"]?.GetValue<string>());
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
        }
    }

    [Fact]
    public async Task Sidebar_sections_view_renders_plugin_contributed_sections_in_awaui()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-sidebar-sec-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var pluginsDir = Directory.CreateDirectory(Path.Combine(tempRoot, "test-sidebar-plugins")).FullName;
            WriteDemoAutoFixPlugin(pluginsDir);

            using var pluginHost = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
            {
                BuiltinPluginRoots = [pluginsDir],
            });
            await pluginHost.StartAsync(ct);

            await WaitUntilAsync(
                () => pluginHost.Manager.Find("demo.autofix")?.State == PluginHostState.Running,
                TimeSpan.FromSeconds(10),
                ct,
                describe: () =>
                {
                    var h = pluginHost.Manager.Find("demo.autofix");
                    var pkg = pluginHost.Catalog.Find("demo.autofix");
                    var issues = pkg is null ? "null" : string.Join("; ", pkg.Issues.Select(static i => $"{i.Path}: {i.Message}"));
                    var logs = h is null ? "" : string.Join(" | ", h.Log.Select(static l => l.Text));
                    return $"state={h?.State}, err={h?.LastError}, pkgStatus={pkg?.Status}, issues=[{issues}], logs=[{logs}]";
                });

            // Create and pump AwTestApp on the same thread after all awaits complete.
            using var session = AwTestApp.Fresh();
            var view = new AwPluginSidebarSectionsView { PluginHost = pluginHost };
            using var mounted = session.MountNode(view, new Size(280, 420));
            session.PumpFrames(5);

            var root = mounted.Root.RootElement;
            Assert.NotNull(FindByAttribute(root, "data-slot", "plugin-sidebar-sections"));
            Assert.NotNull(FindByAttribute(root, "data-section-id", "demo.autofix.section.view"));
            Assert.NotNull(FindByAttribute(root, "data-section-id", "demo.autofix.section.items"));
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Agent_turn_bridge_emits_turn_and_tool_callbacks_for_plugin_events()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = "/tmp",
        };
        using var bridge = new AwAgentTurnBridge(state);

        var startedModels = new List<string?>();
        var finishedTurns = new List<(string? StopReason, bool Cancelled, long TotalTokens, string? Error)>();
        var calledTools = new List<(string Name, string? Kind, string? Status)>();

        bridge.OnTurnStarted = modelId => startedModels.Add(modelId);
        bridge.OnTurnFinished = (stopReason, cancelled, _, totalTokens, error) =>
            finishedTurns.Add((stopReason, cancelled, totalTokens, error));
        bridge.OnToolCalled = (name, kind, status) => calledTools.Add((name, kind, status));

        var epoch = bridge.BeginUserTurn("Run tests");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-1",
            Name = "bash",
            Kind = "execute",
            Status = "completed",
        }));
        bridge.EndUserTurn(epoch, new AcpPromptResult
        {
            StopReason = "end_turn",
            Usage = new AcpUsage { InputTokens = 10, OutputTokens = 20, TotalTokens = 30 },
        });

        Assert.Single(startedModels);
        Assert.Contains(calledTools, static t => t.Name == "bash" && t.Status == "completed");
        var finished = Assert.Single(finishedTurns);
        Assert.Equal("end_turn", finished.StopReason);
        Assert.False(finished.Cancelled);
        Assert.Equal(30, finished.TotalTokens);
        Assert.Null(finished.Error);

        // Verify approval hook denial rejects permission requests inside AwAgentTurnBridge.
        bridge.EvaluateToolMiddlewareBeforeAsync = (_, _) =>
            Task.FromResult(new AwPluginToolVerdict("deny", "Policy denied", "Demo Guard"));
        var permReq = new AcpPermissionRequest
        {
            RequestId = "req-deny-1",
            SessionId = "sess-1",
            ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-deny", Name = "bash", Kind = "execute" },
            Options =
            [
                new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" },
                new AcpPermissionOption { OptionId = "reject", Name = "Reject", Kind = "reject_once" },
            ],
        };
        var selectedOption = await bridge.HandlePermissionRequestAsync(permReq, ct);
        Assert.Equal("reject", selectedOption);
    }

    private static void WriteDemoAutoFixPlugin(string pluginsDir)
    {
        var pluginDir = Directory.CreateDirectory(Path.Combine(pluginsDir, "demo.autofix")).FullName;
        File.WriteAllText(
            Path.Combine(pluginDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "demo.autofix",
              "name": "Demo AutoFix",
              "version": "1.0.0",
              "publisher": "Octopus",
              "engines": { "api": 0 },
              "main": "main.js",
              "builtin": true,
              "activation": ["onStartup"],
              "permissions": {
                "agents": {
                  "launch": true,
                  "sessions": ["read"],
                  "context": true,
                  "approval": true
                },
                "mcp": {
                  "tools": true
                }
              },
              "contributes": {
                "commands": [
                  { "id": "demo.autofix.launchGui", "title": "Launch GUI" },
                  { "id": "demo.autofix.launchTerminal", "title": "Launch Terminal" },
                  { "id": "demo.autofix.launchTarget", "title": "Launch in Project" },
                  { "id": "demo.autofix.launchDefault", "title": "Launch Default" },
                  { "id": "demo.autofix.launchOutside", "title": "Launch Outside" },
                  { "id": "demo.autofix.listSessions", "title": "List Sessions" },
                  { "id": "demo.autofix.activeSession", "title": "Active Session" },
                  { "id": "demo.autofix.getEvents", "title": "Get Events" }
                ],
                "contextProviders": [
                  { "id": "demo.autofix.tasks", "trigger": "task", "title": "Tasks" }
                ],
                "approvalHooks": [
                  { "id": "demo.autofix.guard", "title": "Guard" }
                ],
                "mcpTools": [
                  { "id": "demo.autofix.echo", "name": "echo", "description": "Echo input" }
                ],
                "sidebarSections": [
                  { "id": "demo.autofix.section.view", "title": "Declarative Section" },
                  { "id": "demo.autofix.section.items", "title": "Items Section" }
                ]
              }
            }
            """);
        File.WriteAllText(
            Path.Combine(pluginDir, "main.js"),
            """
            import { agents, commands, mcp, sessions, sidebar, ui } from 'octopus';

            const observed = [];
            let activatedItem = null;

            export function activate(ctx) {
              ctx.subscriptions.push(
                sessions.onDidStartSession(e => observed.push({ kind: 'started', ...e })),
                sessions.onDidChangeState(e => observed.push({ kind: 'stateChanged', ...e })),
                sessions.onDidStartTurn(e => observed.push({ kind: 'turnStarted', ...e })),
                sessions.onDidToolCall(e => observed.push({ kind: 'toolCalled', ...e })),
                sessions.onDidFinishTurn(e => observed.push({ kind: 'turnFinished', ...e })),
                sessions.onDidEndSession(e => observed.push({ kind: 'ended', ...e })),
              );

              ctx.subscriptions.push(
                agents.registerContextProvider('demo.autofix.tasks', {
                  query: (text) => [{ id: '42', label: `Task #42 (${text})`, detail: 'Fix bridge', badge: '@task' }],
                  resolve: (itemId) => ({ title: `Task ${itemId}`, content: `Body for task ${itemId}` }),
                }),
                agents.registerApprovalHook('demo.autofix.guard', (req) => {
                  if (String(req.title || '').includes('rm -rf')) {
                    return { decision: 'deny', reason: 'Blocked by demo.guard' };
                  }
                  return { decision: 'allow' };
                }),
                mcp.registerTool('demo.autofix.echo', {
                  name: 'echo',
                  description: 'Echoes text back',
                  inputSchema: { type: 'object', properties: { text: { type: 'string' } } },
                  execute: (args) => ({ echoed: args?.text ?? '' }),
                }),
                sidebar.registerSection('demo.autofix.section.view', {
                  open: () => ({ render: () => ui.column({}, [ui.text('Declarative Task Board')]) }),
                }),
                sidebar.registerSection('demo.autofix.section.items', {
                  getItems: () => [{ id: 'item-1', label: 'Fix #523', badge: 'P0' }],
                  onActivate: (id) => { activatedItem = id; },
                }),
              );

              commands.register('demo.autofix.launchTarget', (projectId, workingDirectory) =>
                agents.launchOnSurface('claude', { projectId, workingDirectory, surface: 'gui', backendRef: '' }));
              commands.register('demo.autofix.launchDefault', () => agents.launch('claude', { prompt: 'hello' }));
              commands.register('demo.autofix.launchGui', () => agents.launchOnSurface('claude', { surface: 'gui' }));
              commands.register('demo.autofix.launchTerminal', () => agents.launchOnSurface('claude', {
                surface: 'terminal', accountId: 'default', backendPinned: true, model: 'test-model',
              }));
              commands.register('demo.autofix.launchOutside', () => agents.launch('claude', { workingDirectory: '/nonexistent-outside-root' }));
              commands.register('demo.autofix.listSessions', () => sessions.list());
              commands.register('demo.autofix.activeSession', () => sessions.active ?? null);
              commands.register('demo.autofix.getEvents', () => ({ observed, activatedItem }));
            }
            """);
    }

    private static Element? FindByAttribute(Element root, string name, string expected)
    {
        for (var i = 0; i < root.Attributes.Count; i++)
        {
            var kv = root.Attributes[i];
            if (string.Equals(kv.Key, name, StringComparison.Ordinal)
                && string.Equals(kv.Value, expected, StringComparison.Ordinal))
            {
                return root;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expected) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static async Task WaitUntilAsync(
        Func<bool> predicate,
        TimeSpan timeout,
        CancellationToken ct,
        Func<string>? describe = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25, ct);
        }

        var detail = describe is null ? string.Empty : $" ({describe()})";
        Assert.True(predicate(), $"Condition was not satisfied within {timeout}{detail}.");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(25, ct);
        }

        Assert.True(await predicate(), $"Condition was not satisfied within {timeout}.");
    }
}
