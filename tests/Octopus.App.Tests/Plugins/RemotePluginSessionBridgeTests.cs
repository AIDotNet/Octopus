using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>
/// Coverage for Issue #330 items 2, 3, and 4: forwarding remote/cloud session lifecycle events
/// (<c>turnStarted</c>, <c>turnFinished</c>, <c>sessionEnded</c>) into <see cref="PluginAgentBridge"/>
/// both with and without an open <see cref="RemoteAgentGuiTabViewModel"/>, deduplicating overlapping updates,
/// and querying remote agents with <c>supportsPluginTools</c> end-to-end.
/// </summary>
public sealed class RemotePluginSessionBridgeTests
{
    private sealed class EmptyPaths : IAppPaths, IDisposable
    {
        public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), "octopus-remote-bridge-" + Guid.NewGuid().ToString("N"));
        public string CacheDirectory => Path.Combine(DataDirectory, "cache");

        public void Dispose()
        {
            try { Directory.Delete(DataDirectory, true); } catch (IOException) { }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FakeScanner(params AgentInstallation[] installations) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installations] };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RemoteHostFixture : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectService Projects { get; }
        public ItemActivityService Activity { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public TabContentRegistry HostTabs { get; }
        public PairedPeerStore Devices { get; } = new(null);
        public HostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }

        public RemoteHostFixture()
        {
            Projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
            Activity = new ItemActivityService(Projects, AppHost.Get<IAgentCatalog>());
            var hostScanner = new FakeScanner(
                new AgentInstallation { AgentId = "claude", Path = "/usr/bin/claude", Version = "1.0.0" },
                new AgentInstallation { AgentId = "codex", Path = "/usr/bin/codex", Version = "0.9.0" });
            HostTabs = new TabContentRegistry(
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<IDialogService>(),
                AppHost.Services,
                Sessions);
            Workspace = new HostWorkspace(
                Projects,
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                Sessions,
                HostTabs,
                Activity,
                AppHost.Get<IAgentCatalog>(),
                hostScanner,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<PathComparer>());
            Service = new RemoteHostService(
                Identity,
                () => new DeviceDescription("Cloud Server", DeviceKind.Desktop),
                Devices,
                Workspace,
                RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial(Uri address, CancellationToken cancellationToken)
        {
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Workspace.Dispose();
            Activity.Dispose();
            await HostTabs.ReleaseAllAsync();
            await Sessions.CloseAllAsync();
            Identity.Dispose();
        }
    }

    private static (PluginManager Manager, PluginAgentBridge Bridge, EmptyPaths Paths) CreateBridge(TimeProvider? time = null)
    {
        var paths = new EmptyPaths();
        var stateStore = new JsonPluginStateStore(paths);
        var catalog = new PluginCatalog(
            new PluginPaths(paths),
            stateStore,
            PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions());
        var manager = new PluginManager(catalog, stateStore, new JauntPluginRuntimeFactory(), [], new PluginPaths(paths));
        var bridge = new PluginAgentBridge(manager, time: time);
        return (manager, bridge, paths);
    }

    [Fact]
    public void ReportRemoteItemState_ForwardsTurnStartedFinishedAndSessionEnded_WithoutLocalTabView()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
        var (manager, bridge, paths) = CreateBridge(clock);
        using var _ = manager;
        using var __ = paths;

        var started = new List<JsonObject>();
        var states = new List<JsonObject>();
        var turnsStarted = new List<JsonObject>();
        var turnsFinished = new List<JsonObject>();
        var ended = new List<JsonObject>();
        bridge.SessionStarted += (_, p) => started.Add(p);
        bridge.SessionStateChanged += (_, p) => states.Add(p);
        bridge.TurnStarted += (_, p) => turnsStarted.Add(p);
        bridge.TurnFinished += (_, p) => turnsFinished.Add(p);
        bridge.SessionEnded += (_, p) => ended.Add(p);

        // Initial historical idle sync must NOT emit a spurious turnFinished even if LastCompletedAt is set.
        var historicalAt = clock.GetUtcNow().AddMinutes(-30);
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "remote-item-1", "claude", "Claude Code", "/srv/app", "opus",
            ItemActivity.Idle, SessionOutcome.Completed, historicalAt, IsLiveUpdate: false, IsNewMirror: false));
        Assert.Empty(started);
        Assert.Empty(turnsStarted);
        Assert.Empty(turnsFinished);

        // Live working transition starts a turn.
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "remote-item-1", "claude", "Claude Code", "/srv/app", "opus",
            ItemActivity.Working, SessionOutcome.Completed, historicalAt, IsLiveUpdate: true, IsNewMirror: false));
        Assert.Single(started);
        Assert.Single(turnsStarted);
        Assert.Equal("remote-item-1", turnsStarted[0]["itemId"]?.GetValue<string>());
        Assert.Equal("opus", turnsStarted[0]["modelId"]?.GetValue<string>());

        // Transitioning Working -> Waiting updates state with isWaitingApproval without firing a second turnStarted.
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "remote-item-1", "claude", "Claude Code", "/srv/app", "opus",
            ItemActivity.Waiting, SessionOutcome.Completed, historicalAt, IsLiveUpdate: true, IsNewMirror: false));
        Assert.Single(turnsStarted);
        Assert.True(states[^1]["isWaitingApproval"]?.GetValue<bool>());

        // Turn finishes cleanly after 4.5 seconds.
        clock.Advance(TimeSpan.FromSeconds(4.5));
        var completedAt = clock.GetUtcNow();
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "remote-item-1", "claude", "Claude Code", "/srv/app", "opus",
            ItemActivity.Idle, SessionOutcome.Completed, completedAt, IsLiveUpdate: true, IsNewMirror: false));
        Assert.Single(turnsFinished);
        Assert.Equal("end_turn", turnsFinished[0]["stopReason"]?.GetValue<string>());
        Assert.False(turnsFinished[0]["cancelled"]?.GetValue<bool>());
        Assert.Equal(4.5, turnsFinished[0]["durationSeconds"]?.GetValue<double>());

        // Fast turn completing between pushes (LastCompletedAt advances while idle) still emits turnFinished once.
        clock.Advance(TimeSpan.FromSeconds(2));
        var cancelledAt = clock.GetUtcNow();
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "remote-item-1", "claude", "Claude Code", "/srv/app", "opus",
            ItemActivity.Idle, SessionOutcome.Cancelled, cancelledAt, IsLiveUpdate: true, IsNewMirror: false));
        Assert.Equal(2, turnsFinished.Count);
        Assert.Equal("cancelled", turnsFinished[1]["stopReason"]?.GetValue<string>());
        Assert.True(turnsFinished[1]["cancelled"]?.GetValue<bool>());

        // Repeating the same LastCompletedAt does not double-fire.
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "remote-item-1", "claude", "Claude Code", "/srv/app", "opus",
            ItemActivity.Idle, SessionOutcome.Cancelled, cancelledAt, IsLiveUpdate: false, IsNewMirror: false));
        Assert.Equal(2, turnsFinished.Count);

        // Session ends once even if reported twice.
        bridge.ReportRemoteSessionEnded("remote-item-1", "claude", "removed");
        bridge.ReportRemoteSessionEnded("remote-item-1", "claude", "disposed");
        Assert.Single(ended);
        Assert.Equal("remote-item-1", ended[0]["itemId"]?.GetValue<string>());
        Assert.Equal("removed", ended[0]["reason"]?.GetValue<string>());
    }

    [Fact]
    public void RemoteGuiAndRemoteProjectsUpdates_DeduplicateTurnLifecycleInBothOrders()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 12, 11, 0, 0, TimeSpan.Zero));
        var (manager, bridge, paths) = CreateBridge(clock);
        using var _ = manager;
        using var __ = paths;

        var turnsStarted = new List<JsonObject>();
        var turnsFinished = new List<JsonObject>();
        bridge.TurnStarted += (_, p) => turnsStarted.Add(p);
        bridge.TurnFinished += (_, p) => turnsFinished.Add(p);

        // Order A: RemoteAgentGuiTabViewModel fires first, then RemoteProjects item/changed arrives.
        bridge.ReportRemoteGuiState("item-a", "claude", "Claude Code", "Claude Code", "/srv/a", AgentGuiState.Working, "Thinking", null, "opus");
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "item-a", "claude", "Claude Code", "/srv/a", "opus",
            ItemActivity.Working, null, null, IsLiveUpdate: true, IsNewMirror: false));
        Assert.Single(turnsStarted);

        clock.Advance(TimeSpan.FromSeconds(3));
        bridge.ReportRemoteGuiState("item-a", "claude", "Claude Code", "Claude Code", "/srv/a", AgentGuiState.Error, null, "Quota exceeded", "opus");
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "item-a", "claude", "Claude Code", "/srv/a", "opus",
            ItemActivity.Error, SessionOutcome.Error, clock.GetUtcNow(), IsLiveUpdate: true, IsNewMirror: false));
        Assert.Single(turnsFinished);
        Assert.Equal("error", turnsFinished[0]["stopReason"]?.GetValue<string>());
        Assert.Equal("Quota exceeded", turnsFinished[0]["error"]?.GetValue<string>());

        // Order B: RemoteProjects item/changed fires first, then RemoteAgentGuiTabViewModel update arrives.
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "item-b", "codex", "Codex CLI", "/srv/b", "gpt-5",
            ItemActivity.Working, null, null, IsLiveUpdate: true, IsNewMirror: false));
        bridge.ReportRemoteGuiState("item-b", "codex", "Codex CLI", "Codex CLI", "/srv/b", AgentGuiState.Working, null, null, "gpt-5");
        Assert.Equal(2, turnsStarted.Count);

        clock.Advance(TimeSpan.FromSeconds(2));
        bridge.ReportRemoteItemState(new RemoteItemObservedEvent(
            "cloud-1", "item-b", "codex", "Codex CLI", "/srv/b", "gpt-5",
            ItemActivity.Idle, SessionOutcome.Completed, clock.GetUtcNow(), IsLiveUpdate: true, IsNewMirror: false));
        bridge.ReportRemoteGuiState("item-b", "codex", "Codex CLI", "Codex CLI", "/srv/b", AgentGuiState.Ready, null, null, "gpt-5");
        Assert.Equal(2, turnsFinished.Count);
        Assert.Equal("end_turn", turnsFinished[1]["stopReason"]?.GetValue<string>());
    }

    [AvaloniaFact]
    public void RemoteAgentGuiTabViewModel_ForwardsTransitionsAndRespectsProjectPresenceOnDispose()
    {
        var (manager, bridge, paths) = CreateBridge();
        using var _ = manager;
        using var __ = paths;

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddRemoteProject("cloud-1", "remote-p1", "/srv/app", "Cloud App");
        var item = new ProjectItem { Id = "remote-gui-1", Kind = ProjectItemKind.Agent, Title = "Claude Code", AgentId = "claude", Surface = AgentSurface.Gui };
        projects.AddItem(project, item);

        var started = new List<JsonObject>();
        var turnsStarted = new List<JsonObject>();
        var turnsFinished = new List<JsonObject>();
        var ended = new List<JsonObject>();
        bridge.SessionStarted += (_, p) => started.Add(p);
        bridge.TurnStarted += (_, p) => turnsStarted.Add(p);
        bridge.TurnFinished += (_, p) => turnsFinished.Add(p);
        bridge.SessionEnded += (_, p) => ended.Add(p);

        var vm = new RemoteAgentGuiTabViewModel(
            project,
            item,
            AppHost.Get<RemoteClientRuntime>(),
            projects: projects,
            pluginAgents: bridge);

        vm.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1, State = AcpStates.Ready, AgentId = "claude", AgentName = "Claude Code" });
        Assert.Single(started);
        Assert.Empty(turnsStarted);

        vm.ApplyUpdate(new AcpUpdateMessage { Sequence = 2, State = AcpStates.Working });
        Assert.Single(turnsStarted);

        vm.ApplyUpdate(new AcpUpdateMessage { Sequence = 3, State = AcpStates.Error, ErrorText = "Remote backend crashed" });
        Assert.Single(turnsFinished);
        Assert.Equal("error", turnsFinished[0]["stopReason"]?.GetValue<string>());
        Assert.Equal("Remote backend crashed", turnsFinished[0]["error"]?.GetValue<string>());

        // Disposing the view while the mirrored item still exists on the project must NOT emit sessionEnded.
        vm.Dispose();
        Assert.Empty(ended);

        // Removing the item and disposing a standalone view emits sessionEnded once.
        projects.RemoveItem(item.Id);
        var vm2 = new RemoteAgentGuiTabViewModel(project, item, AppHost.Get<RemoteClientRuntime>(), projects: projects, pluginAgents: bridge);
        vm2.Dispose();
        Assert.Single(ended);
        Assert.Equal("remote-gui-1", ended[0]["itemId"]?.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task EndToEnd_PluginReceivesRemoteTurnAndEndEventsWithoutOpenTab_AndReadsRemoteAgentsList()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new RemoteHostFixture();
        var hostProjectDir = Directory.CreateTempSubdirectory("octopus-remote-plugin-e2e-").FullName;
        var hostProject = host.Projects.AddProject(hostProjectDir, "Cloud Repo");
        var hostAgentItem = new ProjectItem
        {
            Id = "cloud-session-1",
            Kind = ProjectItemKind.Agent,
            Title = "Claude Code",
            AgentId = "claude",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { Model = "opus" },
        };
        host.Projects.AddItem(hostProject, hostAgentItem);

        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = host.Dial;
        host.Service.OpenPairing(TimeSpan.FromMinutes(5));
        var pairCode = "";
        var pairTask = runtime.PairAsync("ws://cloud.test:47600", code =>
        {
            pairCode = code;
            host.Service.PairingRequests[0].Allow();
        }, ct);
        var paired = await WaitAsync(pairTask);
        host.Service.ClosePairing();
        Assert.NotEmpty(pairCode);
        var hostId = paired.Id;

        var remoteProjects = AppHost.Get<RemoteProjects>();
        await WaitAsync(remoteProjects.ImportHostProjectsAsync(hostId, ct));
        var localProjects = AppHost.Get<IProjectService>();
        var mirroredProject = localProjects.Projects.Single(p => p.RemoteHost == hostId && p.RemoteId == hostProject.Id);
        localProjects.SetCurrent(mirroredProject.Id);

        // Ensure PluginAgentBridge is active and install a real JS plugin watching session events & querying agents.list.
        var paths = AppHost.Get<PluginPaths>();
        const string pluginId = "test.remote.events";
        var dir = paths.PackageDirectoryOf(pluginId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{pluginId}}",
              "name": "Remote Events Probe",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "permissions": {
                "projects": "read",
                "devices": "read",
                "agents": { "sessions": "read" }
              },
              "contributes": {
                "commands": [{ "id": "test.remote.events.state", "title": "State" }]
              }
            }
            """);
        File.WriteAllText(Path.Combine(dir, "main.js"), $$"""
            import { agents, commands, devices, sessions } from 'octopus';

            const events = [];

            export async function activate(ctx) {
              ctx.subscriptions.push(
                sessions.onDidStartTurn(e => events.push({ type: 'turnStarted', itemId: e.itemId, agentId: e.agentId })),
                sessions.onDidFinishTurn(e => events.push({ type: 'turnFinished', itemId: e.itemId, agentId: e.agentId, stopReason: e.stopReason, cancelled: e.cancelled })),
                sessions.onDidEndSession(e => events.push({ type: 'sessionEnded', itemId: e.itemId, agentId: e.agentId, reason: e.reason })),
                commands.register('test.remote.events.state', async () => {
                  const localAgents = await agents.list();
                  const remoteByProject = await agents.list({ projectId: '{{mirroredProject.Id}}' });
                  const remoteByDevice = await agents.list({ device: 'remote:{{hostId}}' });
                  const allDevices = await devices.list();
                  return { events, localAgents, remoteByProject, remoteByDevice, allDevices };
                }),
              );
            }
            """);
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[pluginId] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = new Dictionary<string, string>
            {
                ["projects"] = "granted",
                ["devices"] = "granted",
                ["agents.sessions.read"] = "granted",
            },
        });

        var manager = AppHost.Get<PluginManager>();
        await WaitAsync(manager.StartAsync());

        // No local RemoteAgentGuiTabView is ever opened for cloud-session-1.
        // Drive host-side activity transitions and item removal; RemoteProjects pushes them over the wire to PluginAgentBridge.
        host.Activity.ReportStatus(hostAgentItem.Id, ItemActivity.Working);
        await UntilAsync(async () =>
        {
            var snap = (await manager.ExecuteCommandAsync("test.remote.events.state", [], ct))!.AsObject();
            return snap["events"]!.AsArray().Any(static e => e!["type"]!.GetValue<string>() == "turnStarted");
        }, "plugin did not receive remote turnStarted");

        host.Projects.RecordItemCompletion(hostAgentItem.Id, DateTimeOffset.UtcNow, SessionOutcome.Completed);
        host.Activity.ReportStatus(hostAgentItem.Id, ItemActivity.Idle);
        await UntilAsync(async () =>
        {
            var snap = (await manager.ExecuteCommandAsync("test.remote.events.state", [], ct))!.AsObject();
            return snap["events"]!.AsArray().Any(static e => e!["type"]!.GetValue<string>() == "turnFinished");
        }, "plugin did not receive remote turnFinished");

        host.Projects.RemoveItem(hostAgentItem.Id);
        await UntilAsync(async () =>
        {
            var snap = (await manager.ExecuteCommandAsync("test.remote.events.state", [], ct))!.AsObject();
            return snap["events"]!.AsArray().Any(static e => e!["type"]!.GetValue<string>() == "sessionEnded");
        }, "plugin did not receive remote sessionEnded");

        var finalState = (await manager.ExecuteCommandAsync("test.remote.events.state", [], ct))!.AsObject();
        var observed = finalState["events"]!.AsArray();
        Assert.Contains(observed, static e => e!["type"]!.GetValue<string>() == "turnStarted" && e["itemId"]!.GetValue<string>() == "cloud-session-1");
        Assert.Contains(observed, static e => e!["type"]!.GetValue<string>() == "turnFinished" && e["itemId"]!.GetValue<string>() == "cloud-session-1" && e["stopReason"]!.GetValue<string>() == "end_turn");
        Assert.Contains(observed, static e => e!["type"]!.GetValue<string>() == "sessionEnded" && e["itemId"]!.GetValue<string>() == "cloud-session-1");

        // Verify local vs remote supportsPluginTools from the real AppDeviceContext and AppRemoteAgentCatalog.
        var localAgents = finalState["localAgents"]!.AsArray();
        Assert.NotEmpty(localAgents);
        Assert.All(localAgents, static a => Assert.True(a!["supportsPluginTools"]!.GetValue<bool>()));

        var remoteByProject = finalState["remoteByProject"]!.AsArray();
        var remoteByDevice = finalState["remoteByDevice"]!.AsArray();
        Assert.Equal(2, remoteByProject.Count);
        Assert.Equal(2, remoteByDevice.Count);
        Assert.Contains(remoteByProject, static a => a!["id"]!.GetValue<string>() == "claude" && a["installed"]!.GetValue<bool>());
        Assert.Contains(remoteByProject, static a => a!["id"]!.GetValue<string>() == "codex" && a["installed"]!.GetValue<bool>());
        Assert.All(remoteByProject, a =>
        {
            Assert.Equal($"remote:{hostId}", a!["device"]!.GetValue<string>());
            Assert.False(a["supportsPluginTools"]!.GetValue<bool>());
        });

        var allDevices = finalState["allDevices"]!.AsArray();
        var localDevice = allDevices.Select(static n => n!.AsObject()).Single(static d => d["key"]!.GetValue<string>() == "local");
        var remoteDevice = allDevices.Select(static n => n!.AsObject()).Single(d => d["key"]!.GetValue<string>() == $"remote:{hostId}");
        Assert.True(localDevice["supportsPluginTools"]!.GetValue<bool>());
        Assert.False(remoteDevice["supportsPluginTools"]!.GetValue<bool>());
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static Task WaitAsync(Task task, int milliseconds = 8000) =>
        WaitAsync(task.ContinueWith(static t => { t.GetAwaiter().GetResult(); return true; }), milliseconds);

    private static async Task UntilAsync(Func<Task<bool>> predicate, string message, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            if (await predicate()) return;
            await Task.Delay(20);
        }
        Assert.Fail(message);
    }
}
