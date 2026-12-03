using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Tools;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>@ another computer's agent and delegate_task(device=…) (design/27 §7).</summary>
public class CollabDeviceDelegationTests
{
    private sealed class TestPaths(string root) : Octopus.Platform.IAppPaths
    {
        public string DataDirectory { get; } = root;
        public string CacheDirectory { get; } = root;
    }

    private sealed class FakeDeviceHost : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<CreateItemMessage> Created { get; } = [];
        public List<(string ItemId, string Text, string? DeliveryId)> SentPrompts { get; } = [];
        public int AttachCount { get; private set; }
        public Func<string, AcpSnapshotMessage>? SnapshotFactory { get; set; }
        public bool SupportsAcpGui => true;
        public Task Completion => _completion.Task;
        public event Action<AcpUpdateMessage>? AcpUpdated;

        public void Disconnect() => _completion.TrySetResult();
        public void PushUpdate(AcpUpdateMessage update) => AcpUpdated?.Invoke(update);

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct)
        {
            Created.Add(request);
            return Task.FromResult(new ItemMessage { Id = "host-item-1", Kind = ItemKinds.Agent, AgentId = request.AgentId, Title = request.Title ?? "", Surface = ItemSurfaces.Gui });
        }

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct)
        {
            AttachCount++;
            return Task.FromResult(SnapshotFactory?.Invoke(itemId) ?? new AcpSnapshotMessage { ItemId = itemId, Sequence = 1, State = AcpStates.Working });
        }
        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct)
        {
            SentPrompts.Add((itemId, text, null));
            return Task.CompletedTask;
        }
        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct)
        {
            SentPrompts.Add((itemId, text, collabDeliveryId));
            return Task.CompletedTask;
        }
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeDevices(FakeDeviceHost host, bool online) : ICollabRemoteHosts
    {
        public FakeDeviceHost CurrentHost { get; set; } = host;
        public List<(string Branch, string BaseDirectory)> Prepared { get; } = [];
        public bool Online { get; set; } = online;
        public event Action<string>? HostConnected;

        public void SimulateConnected(string hostId)
        {
            Online = true;
            HostConnected?.Invoke(hostId);
        }

        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct) =>
            Online
                ? Task.FromResult<ICollabRemoteHost>(CurrentHost)
                : Task.FromException<ICollabRemoteHost>(new IOException("Cloud host offline"));
        public string HostName(string hostId) => "Mini";
        public void RequestSync(string hostId) { }

        public IReadOnlyList<CollabDeviceInfo> ListDevices() =>
            [new CollabDeviceInfo("host-1", "Mini", Online, [new CollabDeviceAgentInfo("codex", "Codex", true), new CollabDeviceAgentInfo("claude", "Claude Code", false)])];

        public Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct)
        {
            Prepared.Add((branch, baseDirectory));
            var workspace = new ProjectWorkspace
            {
                Name = branch,
                Branch = branch,
                Path = "/Users/mini/.octopus/workspaces/app/" + branch.Replace('/', '-'),
                InitialHead = "abcdef1234567890",
                Device = new WorkspaceDeviceBinding { HostId = hostId, HostName = "Mini", RemoteProjectId = "rp-1", RemoteWorkspaceId = "rw-1" },
            };
            project.Workspaces.Add(workspace);
            return Task.FromResult(new CollabDeviceWorkspace(workspace, "abcdef1234567890", null, null));
        }
    }

    private static JsonObject Body(JsonObject result) => JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();

    private static (CollabCoordinator Coordinator, IProjectService Projects, Project Project, ProjectItem Caller) Setup(ICollabRemoteHosts devices)
    {
        var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-device-collab-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.SetCurrent(project.Id);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            remoteHostsFactory: () => devices,
            store: new CollabStateStore(new TestPaths(Directory.CreateTempSubdirectory("octopus-device-collab-state-").FullName)));
        return (coordinator, projects, project, caller);
    }

    private static void SetMentionable(bool on) => AppHost.Get<ISettingsStore>().Update(s =>
    {
        s.Agents.Collab.Enabled = true;
        s.Agents.Collab.Devices ??= [];
        if (on) s.Agents.Collab.Devices["host-1"] = new CollabDeviceOptions { Mentionable = true };
        else s.Agents.Collab.Devices.Remove("host-1");
    });

    [AvaloniaFact, FreshApp]
    public async Task A_device_is_offered_only_when_its_switch_is_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, _, _, caller) = Setup(new FakeDevices(new FakeDeviceHost(), online: true));
        using var _ = coordinator;
        try
        {
            SetMentionable(false);
            Assert.Empty(coordinator.ListDevices());
            Assert.Null(Body(await coordinator.CallToolAsync(caller.Id, "list_peers", new JsonObject(), ct))["devices"]);
            var refused = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
            }, ct);
            Assert.True(refused["isError"]?.GetValue<bool>());

            SetMentionable(true);
            var device = Assert.Single(coordinator.ListDevices());
            Assert.Equal("host-1", device.DeviceId);
            var listed = Body(await coordinator.CallToolAsync(caller.Id, "list_peers", new JsonObject(), ct))["devices"]!.AsArray();
            Assert.Equal("host-1", listed[0]!["device_id"]!.GetValue<string>());
            Assert.Equal(2, listed[0]!["agents"]!.AsArray().Count);

            // The mention tells the caller exactly how to delegate.
            var block = coordinator.FormatMentionContextBlock(caller.Id,
                [new CollabMentionReference(CollabMentionKinds.DeviceAgent, CollabMentionKinds.DeviceAgentTarget("host-1", "codex"), "@Mini/Codex", "codex")]);
            Assert.Contains("<device-agent", block, StringComparison.Ordinal);
            Assert.Contains("device_id=\"host-1\"", block, StringComparison.Ordinal);
            Assert.Contains("delegate_task(target=<agent>, device=<device_id>", block, StringComparison.Ordinal);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegating_to_a_device_starts_its_agent_in_a_new_branch_workspace_there()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeDeviceHost();
        var devices = new FakeDevices(host, online: true);
        var (coordinator, projects, project, caller) = Setup(devices);
        using var _ = coordinator;
        try
        {
            SetMentionable(true);
            var unknown = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "gemini",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
            }, ct);
            Assert.True(unknown["isError"]?.GetValue<bool>());
            var readOnly = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
                ["isolation"] = "read_only",
            }, ct);
            Assert.True(readOnly["isError"]?.GetValue<bool>());
            Assert.Empty(devices.Prepared);

            var result = Body(await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix the flaky test.",
                ["device"] = "host-1",
            }, ct));

            var (branch, baseDirectory) = Assert.Single(devices.Prepared);
            Assert.StartsWith("collab/codex-", branch, StringComparison.Ordinal);
            Assert.Equal(project.Path, baseDirectory);
            var request = Assert.Single(host.Created);
            Assert.Equal("rp-1", request.ProjectId);
            Assert.Equal("rw-1", request.WorkspaceId);
            Assert.Equal("codex", request.AgentId);
            Assert.Contains(branch, request.Prompt, StringComparison.Ordinal);

            Assert.Equal("worktree", result["isolation"]!.GetValue<string>());
            Assert.Equal(branch, result["worktree_branch"]!.GetValue<string>());
            Assert.Equal("host-1", result["device_id"]!.GetValue<string>());

            var mirror = projects.FindItem("host-item-1");
            Assert.NotNull(mirror);
            Assert.Equal(caller.Id, mirror.ParentItemId);
            var workspace = project.Workspaces.Single(w => w.IsOnOtherDevice());
            Assert.Equal(workspace.Id, mirror.WorkspaceId);
            var task = Assert.Single(coordinator.GetTasksForItem(caller.Id));
            Assert.Equal(CollabIsolationMode.Worktree, task.Isolation);
            Assert.Equal(branch, task.WorktreeBranch);
            Assert.Null(task.WorktreePath);
            Assert.Equal("host-1", task.RemoteHostId);
            Assert.Equal("Mini", coordinator.HostNameOf("host-item-1"));
        }
        finally
        {
            SetMentionable(false);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
        }
        Assert.True(predicate(), $"Timed out waiting for: {what}");
    }

    [AvaloniaFact, FreshApp]
    public async Task Reopening_desktop_reattaches_remote_task_and_recovers_finished_cloud_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var statePaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-device-recover-state-").FullName);
        var projectStore = new InMemoryProjectStore();
        var projectPath = Directory.CreateTempSubdirectory("octopus-device-recover-proj-").FullName;

        var host = new FakeDeviceHost();
        var devices = new FakeDevices(host, online: true);
        var projects1 = new ProjectService(projectStore, AppHost.Get<PathComparer>());
        var project = projects1.AddProject(projectPath);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects1.AddItem(project, caller);
        projects1.SetCurrent(project.Id);

        string taskId;
        string threadId;
        string deliveryId;
        try
        {
            SetMentionable(true);
            using (var coordinator1 = new CollabCoordinator(
                projects1,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                remoteHostsFactory: () => devices,
                store: new CollabStateStore(statePaths)))
            {
                var delegated = Body(await coordinator1.CallToolAsync(caller.Id, "delegate_task", new JsonObject
                {
                    ["target"] = "codex",
                    ["goal"] = "Run overnight fix on Cloud.",
                    ["device"] = "host-1",
                }, ct));
                taskId = delegated["task_id"]!.GetValue<string>();
                threadId = delegated["thread_id"]!.GetValue<string>();
                deliveryId = delegated["delivery_id"]!.GetValue<string>();
                var runningTask = Assert.Single(coordinator1.GetTasksForItem(caller.Id));
                Assert.Equal(CollabTaskStatus.Running, runningTask.Status);
                Assert.Equal("host-1", runningTask.RemoteHostId);
                // Dispose simulates desktop crash / shutdown while Cloud keeps running.
            }

            // While the desktop was offline, the Cloud agent finished the turn.
            host.SnapshotFactory = itemId => new AcpSnapshotMessage
            {
                ItemId = itemId,
                Sequence = 5,
                State = AcpStates.Ready,
                Entries =
                [
                    new AcpEntryMessage
                    {
                        Id = "u1",
                        Kind = AcpEntryKinds.User,
                        Text = "Run overnight fix on Cloud.",
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                    new AcpEntryMessage
                    {
                        Id = "a1",
                        Kind = AcpEntryKinds.Assistant,
                        IsStreaming = false,
                        Text = "Finished on Cloud while desktop was offline.",
                        StopKind = AcpStopKinds.EndTurn,
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                ],
            };

            // Reopen the desktop app with the persisted projects and collab ledger.
            var projects2 = new ProjectService(projectStore, AppHost.Get<PathComparer>());
            using var coordinator2 = new CollabCoordinator(
                projects2,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                remoteHostsFactory: () => devices,
                store: new CollabStateStore(statePaths));

            await WaitUntilAsync(
                () => coordinator2.GetTasksForItem(caller.Id).FirstOrDefault(t => t.TaskId == taskId)?.Status == CollabTaskStatus.Completed,
                "restored cloud task settles to Completed after desktop reopen");

            var recovered = Assert.Single(coordinator2.GetTasksForItem(caller.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabTaskStatus.Completed, recovered.Status);
            Assert.Equal(CollabExitReasons.Agreed, recovered.ExitReason);
            Assert.Contains("Finished on Cloud while desktop was offline.", recovered.ResultSummary ?? "", StringComparison.Ordinal);
            var thread = coordinator2.GetThreadsForItem(caller.Id).Single(t => t.ThreadId == threadId);
            Assert.Equal(CollabThreadStatus.Agreed, thread.Status);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Reopening_desktop_waits_when_cloud_offline_and_recovers_once_host_reconnects()
    {
        var ct = TestContext.Current.CancellationToken;
        var statePaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-device-offline-state-").FullName);
        var projectStore = new InMemoryProjectStore();
        var projectPath = Directory.CreateTempSubdirectory("octopus-device-offline-proj-").FullName;

        var host = new FakeDeviceHost();
        var devices = new FakeDevices(host, online: true);
        var projects1 = new ProjectService(projectStore, AppHost.Get<PathComparer>());
        var project = projects1.AddProject(projectPath);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects1.AddItem(project, caller);
        projects1.SetCurrent(project.Id);

        string taskId;
        string threadId;
        string deliveryId;
        try
        {
            SetMentionable(true);
            using (var coordinator1 = new CollabCoordinator(
                projects1,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                remoteHostsFactory: () => devices,
                store: new CollabStateStore(statePaths)))
            {
                var delegated = Body(await coordinator1.CallToolAsync(caller.Id, "delegate_task", new JsonObject
                {
                    ["target"] = "codex",
                    ["goal"] = "Continue running on Cloud.",
                    ["device"] = "host-1",
                }, ct));
                taskId = delegated["task_id"]!.GetValue<string>();
                threadId = delegated["thread_id"]!.GetValue<string>();
                deliveryId = delegated["delivery_id"]!.GetValue<string>();
            }

            // Desktop reopens before Cloud relay is connected; agent is still actively working on Cloud.
            devices.Online = false;
            host.SnapshotFactory = itemId => new AcpSnapshotMessage
            {
                ItemId = itemId,
                Sequence = 2,
                State = AcpStates.Working,
                Entries =
                [
                    new AcpEntryMessage
                    {
                        Id = "u1",
                        Kind = AcpEntryKinds.User,
                        Text = "Continue running on Cloud.",
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                    new AcpEntryMessage
                    {
                        Id = "a1",
                        Kind = AcpEntryKinds.Assistant,
                        IsStreaming = true,
                        Text = "Still working...",
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                ],
            };

            var projects2 = new ProjectService(projectStore, AppHost.Get<PathComparer>());
            using var coordinator2 = new CollabCoordinator(
                projects2,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                remoteHostsFactory: () => devices,
                store: new CollabStateStore(statePaths));

            await WaitUntilAsync(
                () => (coordinator2.GetTasksForItem(caller.Id).FirstOrDefault(t => t.TaskId == taskId)?.LatestActivity ?? "")
                    .Contains("Waiting for Mini to reconnect", StringComparison.Ordinal),
                "restored task records waiting-for-reconnect activity while Cloud is offline");

            var waitingTask = Assert.Single(coordinator2.GetTasksForItem(caller.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabTaskStatus.Running, waitingTask.Status);

            // Cloud reconnects; desktop automatically re-attaches and receives the live completion update.
            var attachesBefore = host.AttachCount;
            devices.SimulateConnected("host-1");
            await WaitUntilAsync(
                () => host.AttachCount > attachesBefore,
                "re-attached remote session calls AttachConversationAsync after HostConnected");

            host.PushUpdate(new AcpUpdateMessage
            {
                ItemId = "host-item-1",
                Sequence = 3,
                State = AcpStates.Ready,
                Upserts =
                [
                    new AcpEntryMessage
                    {
                        Id = "a1",
                        Kind = AcpEntryKinds.Assistant,
                        IsStreaming = false,
                        Text = "Live completion received after reconnect.",
                        StopKind = AcpStopKinds.EndTurn,
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true },
                    },
                ],
            });

            await WaitUntilAsync(
                () => coordinator2.GetTasksForItem(caller.Id).FirstOrDefault(t => t.TaskId == taskId)?.Status == CollabTaskStatus.Completed,
                "live completion update settles restored Cloud task");

            var completed = Assert.Single(coordinator2.GetTasksForItem(caller.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabTaskStatus.Completed, completed.Status);
            Assert.Contains("Live completion received after reconnect.", completed.ResultSummary ?? "", StringComparison.Ordinal);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Read_session_and_send_message_reconnect_device_workspace_session_after_disconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var host1 = new FakeDeviceHost();
        var devices = new FakeDevices(host1, online: true);
        var (coordinator, _, _, caller) = Setup(devices);
        using var _ = coordinator;
        try
        {
            SetMentionable(true);
            var delegated = Body(await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix #182 on Cloud.",
                ["device"] = "host-1",
            }, ct));
            var taskId = delegated["task_id"]!.GetValue<string>();
            var threadId = delegated["thread_id"]!.GetValue<string>();

            // Cloud disconnects mid-run -> task fails with connect_failed and mirror is dropped.
            host1.Disconnect();
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed,
                "task settles to Failed on host disconnect");

            // Cloud comes back online on a fresh connection with real completed output.
            var host2 = new FakeDeviceHost
            {
                SnapshotFactory = itemId => new AcpSnapshotMessage
                {
                    ItemId = itemId,
                    Sequence = 4,
                    State = AcpStates.Ready,
                    Entries =
                    [
                        new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix #182 on Cloud." },
                        new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, IsStreaming = false, Text = "Committed #182 fix on collab/agy-c94a.", StopKind = AcpStopKinds.EndTurn },
                    ],
                },
            };
            devices.CurrentHost = host2;

            // read_session must re-attach to Cloud for device-workspace items and return real remote output.
            var readResult = await coordinator.CallToolAsync(caller.Id, "read_session", new JsonObject
            {
                ["target_session_id"] = "host-item-1",
            }, ct);
            Assert.False(readResult["isError"]?.GetValue<bool>() == true);
            var readBody = Body(readResult);
            Assert.Contains("Committed #182 fix on collab/agy-c94a.", readBody["summary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal(1, host2.AttachCount);

            // send_message must NOT return "session not running"; it delivers to Cloud, reopens the task, and settles on reply.
            var sendResult = await coordinator.CallToolAsync(caller.Id, "send_message", new JsonObject
            {
                ["target_session_id"] = "host-item-1",
                ["thread_id"] = threadId,
                ["message"] = "Please confirm commit SHA.",
            }, ct);
            Assert.False(sendResult["isError"]?.GetValue<bool>() == true);
            var sent = Assert.Single(host2.SentPrompts);
            Assert.Equal("host-item-1", sent.ItemId);
            Assert.False(string.IsNullOrWhiteSpace(sent.DeliveryId));
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);

            host2.PushUpdate(new AcpUpdateMessage
            {
                ItemId = "host-item-1",
                Sequence = 5,
                State = AcpStates.Ready,
                Upserts =
                [
                    new AcpEntryMessage
                    {
                        Id = "u2",
                        Kind = AcpEntryKinds.User,
                        Text = sent.Text,
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = sent.DeliveryId, ExpectsReply = true },
                    },
                    new AcpEntryMessage
                    {
                        Id = "a2",
                        Kind = AcpEntryKinds.Assistant,
                        IsStreaming = false,
                        Text = "Confirmed commit 910ba1b on collab/agy-c94a.",
                        StopKind = AcpStopKinds.EndTurn,
                        Collab = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = sent.DeliveryId, ExpectsReply = true },
                    },
                ],
            });

            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed,
                "send_message reply settles reopened Cloud task");
            var settled = coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId);
            Assert.Contains("Confirmed commit 910ba1b", settled.ResultSummary ?? "", StringComparison.Ordinal);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Manual_continue_on_disconnected_cloud_task_reattaches_and_settles_parent_on_completion()
    {
        var ct = TestContext.Current.CancellationToken;
        var host1 = new FakeDeviceHost();
        var devices = new FakeDevices(host1, online: true);
        var (coordinator, _, _, caller) = Setup(devices);
        using var _ = coordinator;
        try
        {
            SetMentionable(true);
            var delegated = Body(await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix #205 on Cloud.",
                ["device"] = "host-1",
            }, ct));
            var taskId = delegated["task_id"]!.GetValue<string>();
            var threadId = delegated["thread_id"]!.GetValue<string>();

            host1.Disconnect();
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed,
                "task fails with connect_failed on disconnect");
            Assert.Equal(CollabThreadStatus.Blocked, coordinator.GetThreadsForItem(caller.Id).Single(t => t.ThreadId == threadId).Status);

            // Cloud reconnects; user opens the tab and types plain "继续" (triggering TryResumeDisconnectedRemoteTaskAsync).
            var host2 = new FakeDeviceHost
            {
                SnapshotFactory = itemId => new AcpSnapshotMessage
                {
                    ItemId = itemId,
                    Sequence = 2,
                    State = AcpStates.Ready,
                    Entries = [new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix #205 on Cloud." }],
                },
            };
            devices.CurrentHost = host2;

            var resumeDeliveryId = await coordinator.TryResumeDisconnectedRemoteTaskAsync("host-item-1", ct);
            Assert.False(string.IsNullOrWhiteSpace(resumeDeliveryId));
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);
            Assert.Equal(CollabThreadStatus.Active, coordinator.GetThreadsForItem(caller.Id).Single(t => t.ThreadId == threadId).Status);

            // Unmodified Cloud host echoes only DeliveryId with ExpectsReply=false because user typed plain "继续".
            host2.PushUpdate(new AcpUpdateMessage
            {
                ItemId = "host-item-1",
                Sequence = 3,
                State = AcpStates.Ready,
                Upserts =
                [
                    new AcpEntryMessage
                    {
                        Id = "u2",
                        Kind = AcpEntryKinds.User,
                        Text = "继续",
                        Collab = new AcpCollabCorrelationMessage { DeliveryId = resumeDeliveryId, ExpectsReply = false },
                    },
                    new AcpEntryMessage
                    {
                        Id = "a2",
                        Kind = AcpEntryKinds.Assistant,
                        IsStreaming = false,
                        Text = "已完成 Issue #205，已提交 commit 7a45b8e。",
                        StopKind = AcpStopKinds.EndTurn,
                        Collab = new AcpCollabCorrelationMessage { DeliveryId = resumeDeliveryId, ExpectsReply = false },
                    },
                ],
            });

            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed,
                "manual continue completion settles task and wakes parent");
            var completed = coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId);
            Assert.Contains("已完成 Issue #205", completed.ResultSummary ?? "", StringComparison.Ordinal);
            Assert.Equal(CollabThreadStatus.Agreed, coordinator.GetThreadsForItem(caller.Id).Single(t => t.ThreadId == threadId).Status);
        }
        finally
        {
            SetMentionable(false);
        }
    }
}
