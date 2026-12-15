using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Runtime.Activity;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>
/// End-to-end coverage for the Issue #367 privacy-minimal, cursor-resumable agent lifecycle events API
/// (<c>sessions.readLifecycleEvents</c>, <c>sessions.lifecycleSnapshot</c>, and <c>sessions.onDidEmitLifecycleEvent</c>).
/// </summary>
public sealed class LifecycleEventsBridgeTests
{
    private static readonly HashSet<string> AllowedEventKeys = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "sequence",
        "cursor",
        "eventId",
        "occurredAt",
        "projectId",
        "sessionId",
        "agentId",
        "surface",
        "kind",
        "turnId",
        "waitReason",
        "failureKind",
    };

    private static readonly HashSet<string> AllowedSnapshotKeys = new(StringComparer.Ordinal)
    {
        "projectId",
        "sessionId",
        "agentId",
        "surface",
        "state",
        "turnId",
        "waitReason",
        "updatedAt",
    };

    private static readonly string[] ForbiddenKeys =
    [
        "title",
        "prompt",
        "workingDirectory",
        "error",
        "statusDetail",
        "activeTool",
    ];

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class LifecycleHarness : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-lifecycle-bridge-" + Guid.NewGuid().ToString("N"));

        public LifecycleHarness(int retentionDays = 7, int maxEvents = 10_000, DateTimeOffset? startUtc = null)
        {
            Clock = new ManualTimeProvider(startUtc ?? new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
            Projects = AppHost.Get<IProjectService>();
            Activity = AppHost.Get<IItemActivityService>();
            Store = new LifecycleEventStore(new FixedAppPaths(Path.Combine(_root, "data")), retentionDays, maxEvents, Clock);
            Service = new AgentLifecycleEventService(
                Store,
                Projects,
                Activity,
                AppHost.Services.GetService(typeof(ISignalHub)) as ISignalHub,
                Clock);
            Workbench = AppHost.Get<WorkbenchModule>();
            Workbench.LifecycleEvents = Service;
        }

        public ManualTimeProvider Clock { get; }
        public IProjectService Projects { get; }
        public IItemActivityService Activity { get; }
        public LifecycleEventStore Store { get; }
        public AgentLifecycleEventService Service { get; }
        public WorkbenchModule Workbench { get; }

        public Project AddTempProject(string name)
        {
            var dir = Path.Combine(_root, "projects", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return Projects.AddProject(dir, name);
        }

        public void Dispose()
        {
            Service.Dispose();
            Store.Dispose();
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static void InstallLifecyclePlugin(string pluginId, bool grantLifecycle = true, bool autoSubscribe = false)
    {
        var paths = AppHost.Get<PluginPaths>();
        var dir = paths.PackageDirectoryOf(pluginId);
        Directory.CreateDirectory(dir);

        var permissionsBlock = grantLifecycle
            ? "\"agents\": { \"sessions\": [\"lifecycle\"] }"
            : "\"projects\": \"read\"";

        File.WriteAllText(Path.Combine(dir, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{pluginId}}",
              "name": "Lifecycle Events Probe",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "permissions": {
                {{permissionsBlock}}
              },
              "contributes": {
                "commands": [
                  { "id": "{{pluginId}}.read", "title": "Read" },
                  { "id": "{{pluginId}}.snapshot", "title": "Snapshot" },
                  { "id": "{{pluginId}}.live", "title": "Live" },
                  { "id": "{{pluginId}}.unsubscribe", "title": "Unsubscribe" },
                  { "id": "{{pluginId}}.tryRead", "title": "TryRead" }
                ]
              }
            }
            """);

        var subscribeLiteral = autoSubscribe ? "true" : "false";
        File.WriteAllText(Path.Combine(dir, "main.js"), $$"""
            import { commands, sessions } from 'octopus';

            const live = [];
            let liveSub = null;

            export async function activate(ctx) {
              if ({{subscribeLiteral}}) {
                liveSub = sessions.onDidEmitLifecycleEvent(ev => live.push(ev));
                ctx.subscriptions.push(liveSub);
              }
              ctx.subscriptions.push(
                commands.register('{{pluginId}}.read', opts => sessions.readLifecycleEvents(opts ?? {})),
                commands.register('{{pluginId}}.snapshot', opts => sessions.lifecycleSnapshot(opts ?? {})),
                commands.register('{{pluginId}}.live', () => live),
                commands.register('{{pluginId}}.unsubscribe', () => {
                  if (liveSub) {
                    liveSub.dispose();
                    liveSub = null;
                    return true;
                  }
                  return false;
                }),
                commands.register('{{pluginId}}.tryRead', async () => {
                  try {
                    const page = await sessions.readLifecycleEvents({});
                    return { allowed: true, page };
                  } catch (e) {
                    return { allowed: false, code: e.code ?? null, permission: e.permission ?? null };
                  }
                }),
              );
            }
            """);

        var grants = new Dictionary<string, string>();
        if (grantLifecycle)
        {
            grants["agents.sessions.lifecycle"] = "granted";
        }
        else
        {
            grants["projects"] = "granted";
        }

        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[pluginId] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = grants,
        });
    }

    private static JsonArray SingleArg(JsonObject arg)
    {
        var args = new JsonArray();
        args.Add((JsonNode)arg);
        return args;
    }

    private static void AssertPrivacyMinimalEvent(JsonObject ev)
    {
        foreach (var (key, _) in ev)
        {
            Assert.Contains(key, AllowedEventKeys);
        }
        foreach (var forbidden in ForbiddenKeys)
        {
            Assert.False(ev.ContainsKey(forbidden), $"Lifecycle event must not expose '{forbidden}'.");
        }
    }

    private static void AssertPrivacyMinimalSnapshot(JsonObject snap)
    {
        foreach (var (key, _) in snap)
        {
            Assert.Contains(key, AllowedSnapshotKeys);
        }
        foreach (var forbidden in ForbiddenKeys)
        {
            Assert.False(snap.ContainsKey(forbidden), $"Lifecycle snapshot must not expose '{forbidden}'.");
        }
    }

    [AvaloniaFact]
    public async Task Default_opt_in_is_off_and_records_zero_events_until_enabled()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LifecycleHarness();
        var project = harness.AddTempProject("Default Off Repo");
        var terminalItem = new ProjectItem
        {
            Id = "term-off-1",
            Kind = ProjectItemKind.Agent,
            Title = "Claude Code",
            AgentId = "claude",
            Surface = AgentSurface.Terminal,
        };
        harness.Projects.AddItem(project, terminalItem);

        Assert.False(project.LifecycleEventsEnabled);
        Assert.False(harness.Service.IsProjectEnabled(project.Id));

        // Direct recording and terminal activity transitions are both dropped while opt-in is off.
        Assert.Null(harness.Service.Record(new AgentLifecycleEventInput(
            project.Id, "gui-off-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "turn-1")));
        harness.Activity.ReportStatus(terminalItem.Id, ItemActivity.Working);
        harness.Activity.ReportStatus(terminalItem.Id, ItemActivity.Idle);

        const string pluginId = "test.lifecycle.defaultoff";
        InstallLifecyclePlugin(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync(), ct);

        var page = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["fromStart"] = true }), ct))!.AsObject();
        Assert.Empty(page["events"]!.AsArray());
        Assert.False(page["hasMore"]!.GetValue<bool>());
        Assert.False(page["cursorExpired"]!.GetValue<bool>());

        var snap = (await manager.ExecuteCommandAsync($"{pluginId}.snapshot", null, ct))!.AsObject();
        Assert.Empty(snap["sessions"]!.AsArray());
    }

    [AvaloniaFact]
    public async Task Opt_in_on_emits_structured_privacy_minimal_events_for_all_kinds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LifecycleHarness();
        var project = harness.AddTempProject("Opted In Repo");
        harness.Service.SetProjectEnabled(project.Id, true);
        Assert.True(harness.Service.IsProjectEnabled(project.Id));

        var inputs = new AgentLifecycleEventInput[]
        {
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t1"),
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "t1", WaitReason: AgentWaitReason.ToolApproval),
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "t1", WaitReason: AgentWaitReason.PlanApproval),
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "t1", WaitReason: AgentWaitReason.UserInput),
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "t1", WaitReason: AgentWaitReason.UrlElicitation),
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnResumed, TurnId: "t1"),
            new(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "t1"),
            new(project.Id, "sess-2", "codex", AgentLifecycleSurface.Remote, AgentLifecycleEventKind.TurnFailed, TurnId: "t2", FailureKind: AgentLifecycleFailureKind.AuthRequired),
            new(project.Id, "sess-2", "codex", AgentLifecycleSurface.Remote, AgentLifecycleEventKind.TurnFailed, TurnId: "t3", FailureKind: AgentLifecycleFailureKind.AgentError),
            new(project.Id, "sess-3", "gemini", AgentLifecycleSurface.Terminal, AgentLifecycleEventKind.TurnCancelled, TurnId: "t4"),
        };

        foreach (var input in inputs)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.NotNull(harness.Service.Record(input));
        }

        const string pluginId = "test.lifecycle.schema";
        InstallLifecyclePlugin(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync(), ct);

        var page = (await manager.ExecuteCommandAsync(
            $"{pluginId}.read",
            SingleArg(new JsonObject { ["fromStart"] = true, ["projectId"] = project.Id }),
            ct))!.AsObject();
        var events = page["events"]!.AsArray();
        Assert.Equal(inputs.Length, events.Count);

        var previousSeq = 0L;
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i]!.AsObject();
            AssertPrivacyMinimalEvent(ev);
            Assert.Equal(1, ev["schemaVersion"]!.GetValue<int>());
            var seq = ev["sequence"]!.GetValue<long>();
            Assert.True(seq > previousSeq);
            previousSeq = seq;
            Assert.False(string.IsNullOrWhiteSpace(ev["eventId"]!.GetValue<string>()));
            Assert.False(string.IsNullOrWhiteSpace(ev["cursor"]!.GetValue<string>()));
            Assert.Equal(project.Id, ev["projectId"]!.GetValue<string>());
            Assert.Equal(inputs[i].Kind, ev["kind"]!.GetValue<string>());
            Assert.Equal(inputs[i].WaitReason, ev["waitReason"]?.GetValue<string>());
            Assert.Equal(inputs[i].FailureKind, ev["failureKind"]?.GetValue<string>());
        }

        var snapshot = (await manager.ExecuteCommandAsync(
            $"{pluginId}.snapshot",
            SingleArg(new JsonObject { ["projectId"] = project.Id }),
            ct))!.AsObject();
        var sessions = snapshot["sessions"]!.AsArray();
        Assert.NotEmpty(sessions);
        foreach (var node in sessions)
        {
            AssertPrivacyMinimalSnapshot(node!.AsObject());
        }
    }

    [AvaloniaFact]
    public async Task Resumable_cursor_catches_up_after_plugin_restart_and_is_idempotent_and_empty_when_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LifecycleHarness();
        var project = harness.AddTempProject("Restart CatchUp Repo");
        harness.Service.SetProjectEnabled(project.Id, true);

        const string pluginId = "test.lifecycle.resume";
        InstallLifecyclePlugin(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync(), ct);

        // Initial read without cursor returns fast empty tail page.
        var initial = (await manager.ExecuteCommandAsync($"{pluginId}.read", null, ct))!.AsObject();
        Assert.Empty(initial["events"]!.AsArray());
        Assert.False(initial["hasMore"]!.GetValue<bool>());
        Assert.False(initial["cursorExpired"]!.GetValue<bool>());
        var startCursor = initial["nextCursor"]!.GetValue<string>();
        Assert.NotEmpty(startCursor);

        // Emit 2 events while connected, then read and save cursor.
        var e1 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t1"))!;
        var e2 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "t1"))!;

        var firstBatch = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["cursor"] = startCursor }), ct))!.AsObject();
        Assert.Equal([e1.EventId, e2.EventId], firstBatch["events"]!.AsArray().Select(static n => n!["eventId"]!.GetValue<string>()));
        var cursorBeforeDisconnect = firstBatch["nextCursor"]!.GetValue<string>();

        // Simulate plugin disconnect / restart while 2 new events occur.
        await WaitAsync(manager.SetEnabledAsync(pluginId, false), ct);
        var e3 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t2"))!;
        var e4 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "t2", WaitReason: AgentWaitReason.UserInput))!;
        await WaitAsync(manager.SetEnabledAsync(pluginId, true), ct);
        await WaitAsync(manager.EnsureActiveAsync(pluginId, ct), ct);

        // Catch up from saved cursor.
        var catchUp = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["cursor"] = cursorBeforeDisconnect }), ct))!.AsObject();
        Assert.False(catchUp["cursorExpired"]!.GetValue<bool>());
        var caughtIds = catchUp["events"]!.AsArray().Select(static n => n!["eventId"]!.GetValue<string>()).ToList();
        Assert.Equal([e3.EventId, e4.EventId], caughtIds);

        // Re-reading from the same cursor returns identical eventIds (idempotent).
        var replay = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["cursor"] = cursorBeforeDisconnect }), ct))!.AsObject();
        Assert.Equal(caughtIds, replay["events"]!.AsArray().Select(static n => n!["eventId"]!.GetValue<string>()));

        // Reading from the latest cursor when idle returns empty.
        var tailCursor = catchUp["nextCursor"]!.GetValue<string>();
        var idle = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["cursor"] = tailCursor }), ct))!.AsObject();
        Assert.Empty(idle["events"]!.AsArray());
        Assert.False(idle["hasMore"]!.GetValue<bool>());
        Assert.False(idle["cursorExpired"]!.GetValue<bool>());
        Assert.Equal(tailCursor, idle["nextCursor"]!.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task Expired_cursor_returns_cursorExpired_with_reconciliation_active_session_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LifecycleHarness(retentionDays: 7, maxEvents: 2);
        var project = harness.AddTempProject("Expiry Reconciliation Repo");
        harness.Service.SetProjectEnabled(project.Id, true);

        var e1 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-live", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.SessionStarted))!;
        var staleCursor = e1.Cursor;
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-live", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t1"));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-live", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "t1", WaitReason: AgentWaitReason.ToolApproval));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-done", "codex", AgentLifecycleSurface.Terminal, AgentLifecycleEventKind.SessionEnded));

        Assert.True(harness.Store.Prune() >= 2);

        const string pluginId = "test.lifecycle.expired";
        InstallLifecyclePlugin(pluginId);
        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync(), ct);

        var page = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["cursor"] = staleCursor }), ct))!.AsObject();
        Assert.True(page["cursorExpired"]!.GetValue<bool>());
        Assert.Empty(page["events"]!.AsArray());
        Assert.False(string.IsNullOrWhiteSpace(page["nextCursor"]!.GetValue<string>()));

        var reconciliation = page["reconciliation"]!.AsArray();
        var liveSnap = Assert.Single(reconciliation)!.AsObject();
        AssertPrivacyMinimalSnapshot(liveSnap);
        Assert.Equal(project.Id, liveSnap["projectId"]!.GetValue<string>());
        Assert.Equal("sess-live", liveSnap["sessionId"]!.GetValue<string>());
        Assert.Equal("claude", liveSnap["agentId"]!.GetValue<string>());
        Assert.Equal(AgentLifecycleSurface.Gui, liveSnap["surface"]!.GetValue<string>());
        Assert.Equal(AgentLifecycleSessionState.Waiting, liveSnap["state"]!.GetValue<string>());
        Assert.Equal("t1", liveSnap["turnId"]!.GetValue<string>());
        Assert.Equal(AgentWaitReason.ToolApproval, liveSnap["waitReason"]!.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task Revoking_project_opt_in_immediately_stops_delivery_and_purges_history()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LifecycleHarness();
        var projectA = harness.AddTempProject("Project A");
        var projectB = harness.AddTempProject("Project B");
        harness.Service.SetProjectEnabled(projectA.Id, true);
        harness.Service.SetProjectEnabled(projectB.Id, true);

        const string pluginId = "test.lifecycle.revoke";
        InstallLifecyclePlugin(pluginId, grantLifecycle: true, autoSubscribe: true);
        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync(), ct);

        harness.Service.Record(new AgentLifecycleEventInput(projectA.Id, "sess-a", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "ta1"));
        harness.Service.Record(new AgentLifecycleEventInput(projectB.Id, "sess-b", "codex", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "tb1"));

        await UntilAsync(async () =>
        {
            var live = (await manager.ExecuteCommandAsync($"{pluginId}.live", null, ct))!.AsArray();
            return live.Count >= 2;
        }, "plugin did not receive initial live lifecycle events", ct);

        // Revoke Project A: historical events are purged immediately and future events are dropped.
        harness.Service.SetProjectEnabled(projectA.Id, false);
        Assert.False(harness.Service.IsProjectEnabled(projectA.Id));

        var afterRevoke = (await manager.ExecuteCommandAsync($"{pluginId}.read", SingleArg(new JsonObject { ["fromStart"] = true }), ct))!.AsObject();
        var remaining = afterRevoke["events"]!.AsArray();
        Assert.Single(remaining);
        Assert.Equal(projectB.Id, remaining[0]!["projectId"]!.GetValue<string>());

        Assert.Null(harness.Service.Record(new AgentLifecycleEventInput(projectA.Id, "sess-a", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "ta1")));
        var bNext = harness.Service.Record(new AgentLifecycleEventInput(projectB.Id, "sess-b", "codex", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "tb1"))!;

        await UntilAsync(async () =>
        {
            var live = (await manager.ExecuteCommandAsync($"{pluginId}.live", null, ct))!.AsArray();
            return live.Any(n => n!["eventId"]!.GetValue<string>() == bNext.EventId);
        }, "plugin did not receive continued events for still-enabled project", ct);

        var finalLive = (await manager.ExecuteCommandAsync($"{pluginId}.live", null, ct))!.AsArray();
        Assert.Single(finalLive, n => n!["projectId"]!.GetValue<string>() == projectA.Id);
    }

    [AvaloniaFact]
    public async Task Unsubscribing_stops_live_delivery_and_missing_permission_is_denied()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LifecycleHarness();
        var project = harness.AddTempProject("Unsubscribe Repo");
        harness.Service.SetProjectEnabled(project.Id, true);

        const string subscriberId = "test.lifecycle.unsub";
        const string unprivilegedId = "test.lifecycle.denied";
        InstallLifecyclePlugin(subscriberId, grantLifecycle: true, autoSubscribe: true);
        InstallLifecyclePlugin(unprivilegedId, grantLifecycle: false, autoSubscribe: true);

        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync(), ct);

        // Plugin without agents.sessions.lifecycle is denied on read RPC.
        var denied = (await manager.ExecuteCommandAsync($"{unprivilegedId}.tryRead", null, ct))!.AsObject();
        Assert.False(denied["allowed"]!.GetValue<bool>());
        Assert.Equal("PermissionDenied", denied["code"]!.GetValue<string>());
        Assert.Equal("agents.sessions.lifecycle", denied["permission"]!.GetValue<string>());

        // Event #1 reaches subscriber, not unprivileged plugin.
        var e1 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t1"))!;
        await UntilAsync(async () =>
        {
            var live = (await manager.ExecuteCommandAsync($"{subscriberId}.live", null, ct))!.AsArray();
            return live.Any(n => n!["eventId"]!.GetValue<string>() == e1.EventId);
        }, "subscriber did not receive first live lifecycle event", ct);

        // Unsubscribe and wait for host to process events.unsubscribe.
        var disposed = await manager.ExecuteCommandAsync($"{subscriberId}.unsubscribe", null, ct);
        Assert.True(disposed!.GetValue<bool>());
        await Task.Delay(50, ct);
        Dispatcher.UIThread.RunJobs();

        // Event #2 is persisted to store but NOT pushed to the unsubscribed plugin.
        var e2 = harness.Service.Record(new AgentLifecycleEventInput(project.Id, "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "t1"))!;
        await Task.Delay(50, ct);
        Dispatcher.UIThread.RunJobs();

        var liveAfterUnsub = (await manager.ExecuteCommandAsync($"{subscriberId}.live", null, ct))!.AsArray();
        Assert.Single(liveAfterUnsub);
        Assert.Equal(e1.EventId, liveAfterUnsub[0]!["eventId"]!.GetValue<string>());

        var unprivLive = (await manager.ExecuteCommandAsync($"{unprivilegedId}.live", null, ct))!.AsArray();
        Assert.Empty(unprivLive);

        // Persistent read still contains both events.
        var all = (await manager.ExecuteCommandAsync($"{subscriberId}.read", SingleArg(new JsonObject { ["fromStart"] = true }), ct))!.AsObject();
        Assert.Equal([e1.EventId, e2.EventId], all["events"]!.AsArray().Select(static n => n!["eventId"]!.GetValue<string>()));
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken ct, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5, ct);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static async Task WaitAsync(Task task, CancellationToken ct, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5, ct);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        await task;
    }

    private static async Task UntilAsync(Func<Task<bool>> predicate, string message, CancellationToken ct, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            if (await predicate()) return;
            await Task.Delay(20, ct);
        }
        Assert.Fail(message);
    }
}
