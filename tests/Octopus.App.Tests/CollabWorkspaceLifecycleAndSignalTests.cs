using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Collab.Tools;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Covers design/27 P4 &amp; design/18 P4.5: cross-device default full access permission, autonomous workspace
/// lifecycle MCP tools (workspace_status / fetch_workspace / remove_workspace), auto_fetch on completion,
/// hidden coalesced internal collab wakeup queue (never entering user QueuedPrompts), compact single-line
/// timeline signal rendering, and live reconnect self-healing.
/// </summary>
public sealed class CollabWorkspaceLifecycleAndSignalTests
{
    private sealed class TestPaths(string root) : Octopus.Platform.IAppPaths
    {
        public string DataDirectory { get; } = root;
        public string CacheDirectory { get; } = root;
    }

    private sealed class FakeRemoteHost : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _itemSeq;
        public List<CreateItemMessage> Created { get; } = [];
        public Func<string, AcpSnapshotMessage>? SnapshotFactory { get; set; }
        public bool SupportsAcpGui => true;
        public Task Completion => _completion.Task;
        public event Action<AcpUpdateMessage>? AcpUpdated;

        public void Disconnect() => _completion.TrySetResult();
        public void PushUpdate(AcpUpdateMessage update) => AcpUpdated?.Invoke(update);

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct)
        {
            Created.Add(request);
            var id = $"cloud-item-{Interlocked.Increment(ref _itemSeq)}";
            return Task.FromResult(new ItemMessage
            {
                Id = id,
                Kind = ItemKinds.Agent,
                AgentId = request.AgentId,
                Title = request.Title ?? "",
                Surface = ItemSurfaces.Gui,
            });
        }

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) =>
            Task.FromResult(SnapshotFactory?.Invoke(itemId)
                ?? new AcpSnapshotMessage { ItemId = itemId, Sequence = 1, State = AcpStates.Working });

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeRemoteHosts(FakeRemoteHost host) : ICollabRemoteHosts
    {
        public FakeRemoteHost CurrentHost { get; set; } = host;
        public bool Online { get; set; } = true;
        public DeviceWorkspaceStatus NextStatus { get; set; } =
            new(Reachable: true, Exists: true, ChangedFiles: 0, RunningItems: 0, Ahead: 2, HeadSha: "deadbeef12345678", Branch: null);
        public Func<ProjectWorkspace, bool, DeviceFetchResult>? FetchHandler { get; set; }
        public List<(string WorkspaceId, bool CommitDirty)> FetchCalls { get; } = [];
        public List<(string WorkspaceId, bool Force, bool DeleteBranch, bool ForceDeleteBranch)> RemoveCalls { get; } = [];
        public List<string> ForgetCalls { get; } = [];

        public event Action<string>? HostConnected;

        public void SimulateReconnect(string hostId, FakeRemoteHost replacement)
        {
            CurrentHost = replacement;
            Online = true;
            HostConnected?.Invoke(hostId);
        }

        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct) =>
            Online
                ? Task.FromResult<ICollabRemoteHost>(CurrentHost)
                : Task.FromException<ICollabRemoteHost>(new IOException("Host offline"));

        public string HostName(string hostId) => "Octopus Cloud";
        public void RequestSync(string hostId) { }

        public IReadOnlyList<CollabDeviceInfo> ListDevices() =>
        [
            new CollabDeviceInfo(
                "cloud-1",
                "Octopus Cloud",
                Online,
                [new CollabDeviceAgentInfo("agy", "Antigravity CLI", true), new CollabDeviceAgentInfo("claude", "Claude Code", false)]),
        ];

        public Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(
            Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct)
        {
            var ws = new ProjectWorkspace
            {
                Name = branch,
                Branch = branch,
                Path = "/home/octo/.octopus/workspaces/app/" + branch.Replace('/', '-'),
                IsDelegated = true,
                InitialHead = "1111111122222222",
                Device = new WorkspaceDeviceBinding
                {
                    HostId = hostId,
                    HostName = "Octopus Cloud",
                    RemoteProjectId = "rp-1",
                    RemoteWorkspaceId = "rw-" + Guid.NewGuid().ToString("N")[..6],
                },
            };
            project.Workspaces.Add(ws);
            return Task.FromResult(new CollabDeviceWorkspace(ws, "1111111122222222", null, null));
        }

        public Task<DeviceWorkspaceStatus> GetDeviceWorkspaceStatusAsync(Project project, ProjectWorkspace workspace, CancellationToken ct) =>
            Task.FromResult(NextStatus with { Branch = NextStatus.Branch ?? workspace.Branch });

        public Task<DeviceFetchResult> FetchDeviceWorkspaceAsync(Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken ct)
        {
            FetchCalls.Add((workspace.Id, commitDirty));
            if (FetchHandler is not null)
            {
                return Task.FromResult(FetchHandler(workspace, commitDirty));
            }
            var localBranch = $"octopus/device/octopus-cloud/{workspace.Branch}";
            return Task.FromResult(new DeviceFetchResult(
                Succeeded: true,
                LocalBranch: localBranch,
                HeadSha: NextStatus.HeadSha ?? "deadbeef12345678",
                DiffStat: " 3 files changed, 42 insertions(+), 5 deletions(-)",
                Committed: commitDirty && NextStatus.ChangedFiles > 0,
                LeftUncommitted: commitDirty ? 0 : NextStatus.ChangedFiles));
        }

        public Task<DeviceWorkspaceRemoval> RemoveDeviceWorkspaceAsync(
            Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken ct)
        {
            RemoveCalls.Add((workspace.Id, force, deleteBranch, forceDeleteBranch));
            project.Workspaces.Remove(workspace);
            return Task.FromResult(new DeviceWorkspaceRemoval(Removed: true, Kept: false, BranchDeleted: deleteBranch && forceDeleteBranch));
        }

        public Task ForgetDeviceWorkspaceAsync(Project project, ProjectWorkspace workspace)
        {
            ForgetCalls.Add(workspace.Id);
            project.Workspaces.Remove(workspace);
            return Task.CompletedTask;
        }
    }

    private static JsonObject Body(JsonObject result) =>
        JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static (CollabCoordinator Coordinator, IProjectService Projects, Project Project, ProjectItem Caller, ProjectItem Sibling) Setup(
        ICollabRemoteHosts hosts)
    {
        var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-ws-lifecycle-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Lead", Surface = AgentSurface.Gui };
        var sibling = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Other Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, sibling);
        projects.SetCurrent(project.Id);

        AppHost.Get<ISettingsStore>().Update(s =>
        {
            s.Agents.Collab.Enabled = true;
            s.Agents.Collab.DefaultRemotePermission = PermissionModes.Full;
            s.Agents.Collab.AutoFetchDeviceWorkspaces = true;
            s.Agents.Collab.Devices ??= [];
            s.Agents.Collab.Devices["cloud-1"] = new CollabDeviceOptions { Mentionable = true };
        });

        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            remoteHostsFactory: () => hosts,
            store: new CollabStateStore(new TestPaths(Directory.CreateTempSubdirectory("octopus-ws-state-").FullName)));
        return (coordinator, projects, project, caller, sibling);
    }

    [AvaloniaFact, FreshApp]
    public async Task Workspace_status_requires_consistent_delegation_selectors()
    {
        var ct = TestContext.Current.CancellationToken;
        var hosts = new FakeRemoteHosts(new FakeRemoteHost());
        var (coordinator, _, _, caller, _) = Setup(hosts);
        using var lease = coordinator;

        async Task<JsonObject> DelegateAsync(string goal) => Body(await coordinator.CallToolAsync(
            caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "agy",
                ["device"] = "cloud-1",
                ["goal"] = goal,
            }, ct));

        var first = await DelegateAsync("First workspace");
        var second = await DelegateAsync("Second workspace");
        var workspaceId = first["workspace_id"]!.GetValue<string>();
        var input = new JsonObject
        {
            ["task_id"] = first["task_id"]!.DeepClone(),
            ["session_id"] = first["session_id"]!.DeepClone(),
            ["workspace_id"] = workspaceId,
        };
        var status = await coordinator.CallToolAsync(caller.Id, "workspace_status", input, ct);
        Assert.Null(status["isError"]);
        Assert.Equal(workspaceId, Body(status)["workspace_id"]!.GetValue<string>());

        input["workspace_id"] = second["workspace_id"]!.DeepClone();
        status = await coordinator.CallToolAsync(caller.Id, "workspace_status", input, ct);
        Assert.True(status["isError"]?.GetValue<bool>());

        input["workspace_id"] = workspaceId;
        input["session_id"] = second["session_id"]!.DeepClone();
        status = await coordinator.CallToolAsync(caller.Id, "workspace_status", input, ct);
        Assert.True(status["isError"]?.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task CrossDevice_delegation_defaults_to_full_permission_and_completes_workspace_lifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeRemoteHost();
        var hosts = new FakeRemoteHosts(host);
        var (coordinator, _, project, caller, sibling) = Setup(hosts);

        // 1. Delegate to Octopus Cloud: defaults to permission="full" and auto_fetch=true.
        var delegatedRaw = await coordinator.CallToolAsync(
            caller.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "agy",
                ["device"] = "cloud-1",
                ["title"] = "Fix #182",
                ["goal"] = "Fix timeline width",
            },
            ct);
        Assert.Null(delegatedRaw["isError"]);
        var delegated = Body(delegatedRaw);
        var taskId = delegated["task_id"]!.GetValue<string>();
        var workspaceId = delegated["workspace_id"]!.GetValue<string>();
        Assert.Equal(PermissionModes.Full, delegated["permission"]!.GetValue<string>());
        Assert.True(delegated["auto_fetch"]!.GetValue<bool>());
        Assert.Equal(PermissionModes.Full, Assert.Single(host.Created).Permission);

        // 2. Sibling session is forbidden from inspecting, fetching, or removing caller's workspace.
        var forbiddenStatus = await coordinator.CallToolAsync(sibling.Id, "workspace_status", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.True(forbiddenStatus["isError"]?.GetValue<bool>());
        var forbiddenRemove = await coordinator.CallToolAsync(sibling.Id, "remove_workspace", new JsonObject { ["workspace_id"] = workspaceId, ["force"] = true }, ct);
        Assert.True(forbiddenRemove["isError"]?.GetValue<bool>());

        // 3. User-managed non-delegated workspace can never be removed even with force=true.
        var userWs = new ProjectWorkspace
        {
            Name = "manual-branch",
            Branch = "manual-branch",
            Path = "/tmp/manual-branch",
            IsDelegated = false,
            Device = new WorkspaceDeviceBinding { HostId = "cloud-1", HostName = "Octopus Cloud", RemoteProjectId = "rp-1", RemoteWorkspaceId = "rw-manual" },
        };
        project.Workspaces.Add(userWs);
        var forbiddenManual = await coordinator.CallToolAsync(caller.Id, "remove_workspace", new JsonObject { ["workspace_id"] = userWs.Id, ["force"] = true }, ct);
        Assert.True(forbiddenManual["isError"]?.GetValue<bool>());

        // 4. Before fetching: status reports is_head_fetched_locally=false and remove_workspace(force=false) refuses with unfetched_commits.
        var statusBefore = Body(await coordinator.CallToolAsync(caller.Id, "workspace_status", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.False(statusBefore["is_head_fetched_locally"]!.GetValue<bool>());
        Assert.Equal("deadbeef12345678", statusBefore["head_sha"]!.GetValue<string>());

        var keptUnfetched = Body(await coordinator.CallToolAsync(caller.Id, "remove_workspace", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.False(keptUnfetched["removed"]!.GetValue<bool>());
        Assert.True(keptUnfetched["kept"]!.GetValue<bool>());
        Assert.Equal("unfetched_commits", keptUnfetched["reason"]!.GetValue<string>());
        Assert.Empty(hosts.RemoveCalls);

        // 5. Running session and dirty file guards also refuse when force=false.
        hosts.NextStatus = hosts.NextStatus with { RunningItems = 1 };
        var keptRunning = Body(await coordinator.CallToolAsync(caller.Id, "remove_workspace", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.Equal("running_sessions", keptRunning["reason"]!.GetValue<string>());

        hosts.NextStatus = hosts.NextStatus with { RunningItems = 0, ChangedFiles = 2 };
        var keptDirty = Body(await coordinator.CallToolAsync(caller.Id, "remove_workspace", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.Equal("uncommitted_changes", keptDirty["reason"]!.GetValue<string>());

        // 6. Fetch commits locally, then clean up cleanly (force=false, delete_branch=true passes forceDeleteBranch=true).
        hosts.NextStatus = hosts.NextStatus with { ChangedFiles = 0 };
        var fetched = Body(await coordinator.CallToolAsync(caller.Id, "fetch_workspace", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.True(fetched["fetched"]!.GetValue<bool>());
        Assert.StartsWith("octopus/device/octopus-cloud/collab/", fetched["local_branch"]!.GetValue<string>(), StringComparison.Ordinal);

        var statusAfter = Body(await coordinator.CallToolAsync(caller.Id, "workspace_status", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.True(statusAfter["is_head_fetched_locally"]!.GetValue<bool>());

        var removed = Body(await coordinator.CallToolAsync(caller.Id, "remove_workspace", new JsonObject { ["task_id"] = taskId }, ct));
        Assert.True(removed["removed"]!.GetValue<bool>());
        Assert.True(removed["remote_branch_deleted"]!.GetValue<bool>());
        var call = Assert.Single(hosts.RemoveCalls);
        Assert.True(call.DeleteBranch);
        Assert.True(call.ForceDeleteBranch);
    }

    [AvaloniaFact, FreshApp]
    public async Task AutoFetch_runs_on_remote_completion_and_populates_await_events_with_timeout_zero()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeRemoteHost();
        var hosts = new FakeRemoteHosts(host);
        var (coordinator, _, _, caller, _) = Setup(hosts);

        var delegated = Body(await coordinator.CallToolAsync(
            caller.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "agy",
                ["device"] = "cloud-1",
                ["title"] = "Auto fetch task",
                ["goal"] = "Implement feature",
            },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var sessionId = delegated["session_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        // Complete the remote turn via mirrored ACP update.
        host.PushUpdate(new AcpUpdateMessage
        {
            ItemId = sessionId,
            Sequence = 2,
            State = AcpStates.Ready,
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Text = "Implemented and tested.",
                    StopKind = AcpStopKinds.EndTurn,
                    Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                },
            ],
        });

        await WaitUntilAsync(() => hosts.FetchCalls.Count == 1, ct);

        // Non-blocking poll (timeout_seconds=0) returns immediately with auto-fetched local branch metadata.
        var polled = Body(await coordinator.CallToolAsync(
            caller.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 0 },
            ct));
        var taskRow = Assert.Single(polled["tasks"]!.AsArray())!.AsObject();
        Assert.Equal(taskId, taskRow["task_id"]!.GetValue<string>());
        Assert.Equal("completed", taskRow["status"]!.GetValue<string>());
        Assert.StartsWith("octopus/device/octopus-cloud/collab/", taskRow["local_branch"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("deadbeef12345678", taskRow["fetched_head_sha"]!.GetValue<string>());
        Assert.Contains("3 files changed", taskRow["diff_stat"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Reconnect_self_heals_connect_failed_remote_task_and_auto_fetches_finished_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var host1 = new FakeRemoteHost();
        var hosts = new FakeRemoteHosts(host1);
        var (coordinator, _, _, caller, _) = Setup(hosts);

        var delegated = Body(await coordinator.CallToolAsync(
            caller.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "agy",
                ["device"] = "cloud-1",
                ["title"] = "Transient drop task",
                ["goal"] = "Finish despite blip",
            },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        // Simulate transient relay disconnect -> task initially fails with connect_failed.
        hosts.Online = false;
        host1.Disconnect();
        await WaitUntilAsync(() =>
            coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId) is { Status: CollabTaskStatus.Failed, ExitReason: CollabExitReasons.ConnectFailed },
            ct);

        // Host reconnects and the remote agent has already finished its turn in the meantime.
        var host2 = new FakeRemoteHost
        {
            SnapshotFactory = id => new AcpSnapshotMessage
            {
                ItemId = id,
                Sequence = 5,
                State = AcpStates.Ready,
                Entries =
                [
                    new AcpEntryMessage
                    {
                        Id = "u1",
                        Kind = AcpEntryKinds.User,
                        Text = "Finish despite blip",
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                    new AcpEntryMessage
                    {
                        Id = "a1",
                        Kind = AcpEntryKinds.Assistant,
                        IsStreaming = false,
                        Text = "Finished while disconnected!",
                        StopKind = AcpStopKinds.EndTurn,
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                ],
            },
        };
        hosts.SimulateReconnect("cloud-1", host2);

        await WaitUntilAsync(() =>
            coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed,
            ct);
        await WaitUntilAsync(() => hosts.FetchCalls.Count == 1, ct);

        var task = coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId);
        Assert.NotNull(task.FetchedLocalBranch);
        Assert.Contains("Finished while disconnected!", task.ResultSummary);
    }

    [AvaloniaFact, FreshApp]
    public async Task Internal_collab_wakeups_bypass_user_QueuedPrompts_and_coalesce_into_single_signal_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-internal-wakeup-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "internal-wakeup");
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);

        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTurnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? acp = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            acp = session;
            session.PromptHandler = async (_, text, _, token) =>
            {
                if (text == "Human prompt")
                {
                    firstTurnStarted.TrySetResult();
                    using var reg = token.Register(() => firstTurnGate.TrySetCanceled(token));
                    return await firstTurnGate.Task;
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        try
        {
            var registry = AppHost.Get<ITabContentRegistry>();
            var control = registry.GetOrCreate(project, parent);
            var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);
            await vm.ConnectAsync();
            Dispatcher.UIThread.RunJobs();

            // 1. Start a human turn so the parent agent is busy.
            vm.InputText = "Human prompt";
            var humanTurnTask = vm.SendPromptAsync();
            await firstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // 2. Deliver two internal collab reply wakeups while the parent is busy.
            var w1 = CollabEnvelope.Reply("t_1", "Fix #182", "Antigravity CLI @ Octopus Cloud", 1, 6, "agreed", "Fixed layout.");
            var w2 = CollabEnvelope.Reply("t_2", "Feat #189", "Antigravity CLI @ Octopus Cloud", 1, 6, "agreed", "Added font settings.");
            Assert.True(await vm.DeliverCollabPromptAsync(new CollabDeliveryRequest(w1, ThreadId: "t_1", DeliveryId: "wkp_1", ExpectReply: false, IsInternalWakeup: true), ct));
            Assert.True(await vm.DeliverCollabPromptAsync(new CollabDeliveryRequest(w2, ThreadId: "t_2", DeliveryId: "wkp_2", ExpectReply: false, IsInternalWakeup: true), ct));

            // User-visible send queue must remain completely empty!
            Assert.Empty(vm.QueuedPrompts);
            Assert.False(vm.HasQueuedPrompts);
            Assert.Equal(2, vm.PendingInternalCollabCount);

            // 3. Finish human turn -> both wakeups coalesce into ONE single compact Collab Signal turn.
            firstTurnGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await humanTurnTask;
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.PendingInternalCollabCount == 0 && acp!.SentPrompts.Count == 2, ct);

            Assert.Equal(2, acp!.SentPrompts.Count);
            var signalPrompt = acp.SentPrompts[1].Text;
            Assert.StartsWith("[Octopus Collab Signal · 2 updates]", signalPrompt, StringComparison.Ordinal);
            Assert.Contains("await_events(timeout_seconds=0)", signalPrompt, StringComparison.Ordinal);

            // Timeline renders that turn as a compact collapsed signal divider (Option A), NOT a user bubble.
            var signalItem = Assert.Single(vm.Timeline.OfType<UserTurnItem>(), u => u.IsCollabSignal);
            Assert.False(signalItem.IsRegularUserMessage);
            Assert.False(signalItem.IsCollabTaskMessage);
            Assert.False(signalItem.IsCollabSignalExpanded);
            Assert.Equal("Collab Signal · 2 updates", signalItem.CollabSignalSummary);
        }
        finally
        {
            factory.ConfigureNext = null;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for condition.");
            }
            await Task.Delay(25, ct);
        }
    }
}
