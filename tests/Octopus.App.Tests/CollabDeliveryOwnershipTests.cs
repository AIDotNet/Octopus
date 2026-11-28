using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Sessions;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Remote.Protocol;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabDeliveryOwnershipTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public Func<string, string?, string?, CancellationToken, Task<bool>>? OnDeliver { get; set; }
        public Func<CollabDeliveryRequest, CancellationToken, Task<bool>>? OnDeliverRequest { get; set; }
        public int ActiveCancelCount { get; private set; }
        public int QueuedCancelReturn { get; set; }
        public bool TracksActiveTurn { get; set; }
        public bool HasActiveTurn { get; set; }
        public CollabTurnRef? ActiveCollabTurn { get; set; }
        public bool SupportsExactDeliveryWithdrawal { get; set; }
        public List<CollabTurnRef> CancelledQueuedTargets { get; } = [];

        public async Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default)
        {
            if (OnDeliver is not null)
            {
                var accepted = await OnDeliver(promptText, threadId, taskId, cancellationToken);
                if (accepted)
                {
                    lock (_gate) DeliveredPrompts.Add(promptText);
                }
                return accepted;
            }
            lock (_gate) DeliveredPrompts.Add(promptText);
            return true;
        }

        public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (OnDeliverRequest is not null)
            {
                var accepted = await OnDeliverRequest(request, cancellationToken);
                if (accepted)
                {
                    lock (_gate) DeliveredPrompts.Add(request.PromptText);
                }
                return accepted;
            }
            if (request.ShouldCommit is not null && !request.ShouldCommit())
            {
                return false;
            }
            return await DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null)
        {
            CancelledQueuedTargets.Add(new CollabTurnRef(threadId, taskId));
            return QueuedCancelReturn;
        }

        public int CancelQueuedCollabPrompts(CollabTurnRef target)
        {
            CancelledQueuedTargets.Add(target);
            return QueuedCancelReturn;
        }

        public Task CancelActiveTurnAsync()
        {
            ActiveCancelCount++;
            return Task.CompletedTask;
        }

        public string ReadRecentSummary(int maxTurns = 5) => "Summary";
    }

    private sealed class FakeRemoteHost : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _sequence;

        public bool SupportsAcpGui => true;
        public bool SupportsScopedCancel { get; set; } = true;
        public Task Completion => _closed.Task;
        public event Action<AcpUpdateMessage>? AcpUpdated;
        public Func<string, CancellationToken, Task<AcpSnapshotMessage>>? AttachHandler { get; set; }
        public List<string> Cancels { get; } = [];
        public AcpSnapshotMessage InitialSnapshot { get; set; } = new()
        {
            ItemId = "remote-1",
            Sequence = 1,
            State = AcpStates.Ready,
            Entries = [],
        };

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct)
        {
            if (AttachHandler is not null)
            {
                var snap = await AttachHandler(itemId, ct);
                _sequence = Math.Max(_sequence, snap.Sequence);
                return snap;
            }
            _sequence = Math.Max(_sequence, InitialSnapshot.Sequence);
            return InitialSnapshot;
        }

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, CancellationToken ct)
        {
            Cancels.Add(itemId);
            return Task.CompletedTask;
        }
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            CancelTurnAsync(itemId, ct);
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;

        public void PushUpdate(string itemId, string state, params AcpEntryMessage[] upserts)
        {
            AcpUpdated?.Invoke(new AcpUpdateMessage
            {
                ItemId = itemId,
                Sequence = Interlocked.Increment(ref _sequence),
                State = state,
                Upserts = [.. upserts],
            });
        }
    }

    private sealed class ControlledTerminalConnection : ITerminalConnection
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Written { get; } = [];
        public int ProcessId => 4242;
        public Task<TerminalExit> Exited => _exited.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? WriteHandler { get; set; }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            Written.Add(Encoding.UTF8.GetString(data.Span));
            return WriteHandler is not null ? WriteHandler(data, cancellationToken) : ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth = 0, int pixelHeight = 0) => ValueTask.CompletedTask;

        public ValueTask SignalAsync(TerminalSignal signal)
        {
            _output.Writer.TryComplete();
            _exited.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public void Emit(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exited.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SingleConnectionFactory(ITerminalConnection connection) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => connection;
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task<(Project Project, ProjectItem Parent, RecordingBridge ParentBridge, ProjectItem Worker, RecordingBridge WorkerBridge, CollabCoordinator Coordinator)>
        SetUpPairAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new RecordingBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return (project, parent, parentBridge, worker, workerBridge, coordinator);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 80 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25, ct);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_reports_structured_delivery_status_for_delivered_and_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, parentBridge, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-reply-");

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Task 1", ["goal"] = "Task 1" },
            ct);
        var threadId = Body(delegated)["thread_id"]!.GetValue<string>();

        parentBridge.OnDeliver = (_, _, _, _) => Task.FromResult(false);
        var failedReply = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Attempt 1", ["status"] = "continue" },
            ct);
        var failedBody = Body(failedReply);
        Assert.Equal("failed", failedBody["delivery"]?.GetValue<string>());
        Assert.Equal("wakeup_not_accepted", failedBody["delivery_error"]?.GetValue<string>());
        Assert.Equal(parent.Id, failedBody["recipient_session_id"]?.GetValue<string>());

        parentBridge.OnDeliver = (_, _, _, _) => Task.FromResult(true);
        var okReply = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Attempt 2", ["status"] = "agreed" },
            ct);
        var okBody = Body(okReply);
        Assert.Equal("delivered", okBody["delivery"]?.GetValue<string>());
        Assert.Equal(parent.Id, okBody["delivered_to"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_reply_for_first_task_followed_by_end_turn_preserves_queued_second_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-order-");

        var firstRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "First", ["goal"] = "First" },
            ct);
        var firstBody = Body(firstRes);
        var firstThreadId = firstBody["thread_id"]!.GetValue<string>();

        var secondRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Second", ["goal"] = "Second" },
            ct);
        var secondTaskId = Body(secondRes)["task_id"]!.GetValue<string>();

        // Worker explicitly replies to Task 1 while Task 2 is queued behind it.
        var replyRes = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = firstThreadId, ["message"] = "First done", ["status"] = "agreed" },
            ct);
        Assert.Null(replyRes["isError"]);

        // Now Task 1's turn finishes with an uncorrelated end-of-turn callback: it must NOT consume Task 2.
        coordinator.NotifyTurnCompleted(worker.Id, "First turn trailing summary");
        await Task.Delay(120, ct);

        var secondTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == secondTaskId);
        Assert.Equal(CollabTaskStatus.Running, secondTask.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancelling_queued_second_task_does_not_interrupt_active_first_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, workerBridge, coordinator) = await SetUpPairAsync("octopus-slice5-qcancel-");

        await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Active first", ["goal"] = "Active first" },
            ct);

        var secondRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Queued second", ["goal"] = "Queued second" },
            ct);
        var secondTaskId = Body(secondRes)["task_id"]!.GetValue<string>();

        var cancelRes = await coordinator.CallToolAsync(
            parent.Id,
            "cancel_task",
            new JsonObject { ["task_id"] = secondTaskId },
            ct);
        Assert.Null(cancelRes["isError"]);
        await Task.Delay(80, ct);

        Assert.Equal(0, workerBridge.ActiveCancelCount);
    }

    [AvaloniaFact, FreshApp]
    public async Task Middle_turn_ending_while_child_task_runs_keeps_parent_task_running()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, root, _, middle, _, coordinator) = await SetUpPairAsync("octopus-slice5-nested-");
        var projects = AppHost.Get<IProjectService>();
        var leaf = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Leaf", Surface = AgentSurface.Gui };
        projects.AddItem(project, leaf, activate: false);
        var leafBridge = new RecordingBridge(leaf.Id, "codex", leaf.Title, project.Path);
        coordinator.RegisterGuiSession(leafBridge);

        var parentTaskRes = await coordinator.CallToolAsync(
            root.Id,
            "delegate_task",
            new JsonObject { ["target"] = middle.Id, ["title"] = "Coordinate", ["goal"] = "Coordinate" },
            ct);
        var parentTaskId = Body(parentTaskRes)["task_id"]!.GetValue<string>();

        var childTaskRes = await coordinator.CallToolAsync(
            middle.Id,
            "delegate_task",
            new JsonObject { ["target"] = leaf.Id, ["title"] = "Subtask", ["goal"] = "Subtask" },
            ct);
        Assert.Null(childTaskRes["isError"]);

        // Middle finishes its turn while leaf is still running; parent task must remain Running (deferred).
        coordinator.NotifyTurnCompleted(middle.Id, "Waiting for leaf to finish");
        await Task.Delay(120, ct);

        var parentTask = coordinator.GetTasksForItem(root.Id).Single(t => t.TaskId == parentTaskId);
        Assert.Equal(CollabTaskStatus.Running, parentTask.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_session_ignores_unrelated_human_turn_on_shared_conversation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, remoteWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-remote-");
        coordinator.UnregisterGuiSession(remoteWorker.Id);

        var host = new FakeRemoteHost
        {
            InitialSnapshot = new AcpSnapshotMessage
            {
                ItemId = remoteWorker.Id,
                Sequence = 1,
                State = AcpStates.Ready,
                Entries = [],
            },
        };
        using var remote = new RemoteCollabSession(
            host,
            "RemoteBox",
            remoteWorker.Id,
            "codex",
            remoteWorker.Title,
            "RemoteBox:/repo",
            parent.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteWorker.Id, ["title"] = "Remote job", ["goal"] = "Remote job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        // An ordinary human prompt and answer finishes on the shared remote conversation: must NOT settle the collab task.
        host.PushUpdate(
            remoteWorker.Id,
            AcpStates.Ready,
            new AcpEntryMessage { Id = "u-human", Kind = AcpEntryKinds.User, Text = "Just a human question" },
            new AcpEntryMessage { Id = "a-human", Kind = AcpEntryKinds.Assistant, Text = "Human answer", IsStreaming = false });

        await Task.Delay(120, ct);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Running, task.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_cancelled_bracketed_paste_before_enter_does_not_steal_next_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new ControlledTerminalConnection();
        var factory = new SingleConnectionFactory(conn);
        var registry = new TerminalSessionRegistry();
        var spec = new LaunchSpec("sh", [], Path.GetTempPath(), new Dictionary<string, string>());
        var session = registry.GetOrStart(
            "term-item",
            spec,
            factory,
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        // Enable bracketed paste mode so delivery uses paste + 60ms delay + Enter.
        conn.Emit("\x1b[?2004h");
        await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

        var bridge = new TerminalCollabSession("term-item", "codex", "CLI", Path.GetTempPath(), registry, activity: null);

        using var cancelBeforeEnter = new CancellationTokenSource(15);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bridge.DeliverCollabPromptAsync("cancelled prompt", "t-1", "task-1", cancelBeforeEnter.Token));

        // Since Enter was never committed, the next terminal Done must not claim an answer for the cancelled prompt.
        conn.Emit("unrelated output\r\n");
        await Task.Delay(40, ct);
        Assert.Null(bridge.TakeAnswer(4000));

        await registry.CloseAsync("term-item");
    }

    [AvaloniaFact, FreshApp]
    public async Task Stale_unaccepted_delivery_is_rejected_cleanly_without_leaving_corrupted_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, workerBridge, coordinator) = await SetUpPairAsync("octopus-slice5-stale-");
        var inDeliver = new TaskCompletionSource<CollabDeliveryRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        workerBridge.OnDeliverRequest = async (req, _) =>
        {
            inDeliver.TrySetResult(req);
            await releaseDeliver.Task;
            return coordinator.TryAcceptCollabDelivery(worker.Id, req);
        };

        var delegateTask = Task.Run(() => coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Stale job", ["goal"] = "Stale job" },
            ct), ct);

        var capturedReq = await inDeliver.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var taskId = Assert.Single(coordinator.GetTasksForItem(parent.Id)).TaskId;
        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.Null(cancelRes["isError"]);

        releaseDeliver.SetResult();
        var delegateRes = await delegateTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(delegateRes["isError"]?.GetValue<bool>());
        Assert.False(coordinator.TryAcceptCollabDelivery(worker.Id, capturedReq));
        Assert.Equal(0, coordinator.TrackedDeliveryCount);
    }

    [AvaloniaFact, FreshApp]
    public async Task StopDelegate_preserves_sibling_queued_prompt_on_same_thread_and_never_interrupts_manual_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, workerBridge, coordinator) = await SetUpPairAsync("octopus-slice5-stop-exact-");
        workerBridge.TracksActiveTurn = true;
        workerBridge.HasActiveTurn = true;
        workerBridge.ActiveCollabTurn = null; // Worker is running an unrelated manual user turn.
        workerBridge.SupportsExactDeliveryWithdrawal = true;
        workerBridge.QueuedCancelReturn = 0;

        var first = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Task 1", ["goal"] = "Task 1" },
            ct);
        var taskId = Body(first)["task_id"]!.GetValue<string>();
        var threadId = Body(first)["thread_id"]!.GetValue<string>();

        // Queue a sibling one-way follow-up on the same thread.
        var follow = await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject
            {
                ["target_session_id"] = worker.Id,
                ["thread_id"] = threadId,
                ["message"] = "Sibling follow-up",
                ["expect_reply"] = false,
            },
            ct);
        Assert.Null(follow["isError"]);

        // Cancel task 1 while worker is running an unrelated manual turn:
        // must withdraw only task 1 (exact delivery id, no broad 2-arg fallback) and must NOT interrupt the manual turn.
        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.Null(cancelRes["isError"]);
        await Task.Delay(80, ct);

        Assert.Equal(0, workerBridge.ActiveCancelCount);
        Assert.Single(workerBridge.CancelledQueuedTargets);
        Assert.False(string.IsNullOrWhiteSpace(workerBridge.CancelledQueuedTargets[0].DeliveryId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_remote_host_without_scoped_cancel_warns_without_interrupting_unrelated_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, remoteWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-legacy-remote-");
        coordinator.UnregisterGuiSession(remoteWorker.Id);

        var host = new FakeRemoteHost { SupportsScopedCancel = false };
        using var remote = new RemoteCollabSession(
            host,
            "OldHost",
            remoteWorker.Id,
            "codex",
            remoteWorker.Title,
            "OldHost:/repo",
            parent.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteWorker.Id, ["title"] = "Legacy job", ["goal"] = "Legacy job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.Null(cancelRes["isError"]);
        await Task.Delay(80, ct);

        Assert.Empty(host.Cancels);
        Assert.Contains("OldHost", Body(cancelRes)["warning"]?.GetValue<string>() ?? "", StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_delivery_accepted_after_link_retires_during_commit_still_settles_on_retirement()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new ControlledTerminalConnection();
        var factory = new SingleConnectionFactory(conn);
        var registry = new TerminalSessionRegistry();
        var spec = new LaunchSpec("sh", [], Path.GetTempPath(), new Dictionary<string, string>());
        var session = registry.GetOrStart(
            "term-retire",
            spec,
            factory,
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        var retiredIds = new List<string>();
        var acceptedIds = new List<string>();
        var bridge = new TerminalCollabSession(
            "term-retire",
            "codex",
            "CLI",
            Path.GetTempPath(),
            registry,
            activity: null,
            onLateRetiredDelivery: id => retiredIds.Add(id),
            onDeliveryAccepted: (id, _) => acceptedIds.Add(id));

        // 1. A delivery whose PTY link exits while WriteAsync is running must be rejected rather than stranded.
        conn.WriteHandler = async (_, _) =>
        {
            await conn.SignalAsync(TerminalSignal.Hangup);
            await WaitUntilAsync(() => !session.IsRunning, ct);
        };
        var deliveredAfterExit = await bridge.DeliverCollabPromptAsync(
            new CollabDeliveryRequest("hello exited", "t-1", "task-1", "dlv-exited-1", ExpectReply: true),
            ct);
        Assert.False(deliveredAfterExit);
        Assert.Empty(acceptedIds);

        // 2. Once a generation is retired (even when onDeliveryAccepted is wired), retirement takes precedence
        //    over acceptance so late-bound deliveries invoke onLateRetiredDelivery instead of stranding (Review §1.1 #3).
        bridge.TakeAcceptedDeliveries(session, session.Generation);
        Assert.True(bridge.ReserveInitialTurn(session, "t-1", "task-1", expectReply: true, deliveryId: "dlv-retire-1"));
        Assert.Contains("dlv-retire-1", retiredIds);
        Assert.DoesNotContain("dlv-retire-1", acceptedIds);

        await registry.CloseAsync("term-retire");
    }

    [Fact]
    public void Ledger_RemovePendingForTask_matches_taskless_followup_and_TakeAllPending_preserves_null_delivery_id()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            // 1. Taskless follow-up on thread t-1 must be matched and removed by RemovePendingForTask(t-1, task-1).
            ledger.EnqueuePending("w1", new PendingExpectation("p1", taskId: null, threadId: "t-1", DateTimeOffset.UtcNow, deliveryId: "dlv-followup"));
            var removed = ledger.RemovePendingForTask("w1", "t-1", "task-1");
            Assert.True(removed.WasPending);
            Assert.True(removed.WasHead);
            Assert.Equal("dlv-followup", removed.RemovedDeliveryId);
            Assert.Contains("dlv-followup", removed.RemovedDeliveryIds);

            // 2. TakeAllPending(onlyDeliveryIds) must NOT remove unrelated entries whose DeliveryId is null/empty.
            ledger.EnqueuePending("w2", new PendingExpectation("p1", taskId: "task-null", threadId: "t-null", DateTimeOffset.UtcNow, deliveryId: null));
            ledger.EnqueuePending("w2", new PendingExpectation("p1", taskId: "task-scoped", threadId: "t-scoped", DateTimeOffset.UtcNow, deliveryId: "dlv-scoped"));

            var taken = ledger.TakeAllPending("w2", onlyDeliveryIds: new HashSet<string>(StringComparer.Ordinal) { "dlv-scoped" });
            var only = Assert.Single(taken);
            Assert.Equal("dlv-scoped", only.DeliveryId);
            Assert.True(ledger.HasActivePendingDelivery("w2", deliveryId: null, threadId: "t-null", taskId: "task-null"));
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delivery_tracker_releases_entries_and_callbacks_run_outside_ledger_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-tracker-");

        // 1. Callbacks in TryAcceptCollabDelivery / TryClaimCollabDelivery must run OUTSIDE _ledger.Gate (no deadlock).
        var acceptCallbackOk = coordinator.TryAcceptCollabDelivery(
            worker.Id,
            new CollabDeliveryRequest("ping", "t-cb", "task-cb", "dlv-cb", ExpectReply: false, ShouldCommit: () =>
            {
                var task = Task.Run(() => coordinator.GetTasksForItem(parent.Id));
                Assert.True(task.Wait(TimeSpan.FromSeconds(2)));
                return true;
            }));
        Assert.True(acceptCallbackOk);

        var claimCallbackOk = coordinator.TryClaimCollabDelivery(
            worker.Id,
            new CollabTurnRef("t-cb", "task-cb", "dlv-cb"),
            shouldDispatch: () =>
            {
                var task = Task.Run(() => coordinator.GetTasksForItem(parent.Id));
                Assert.True(task.Wait(TimeSpan.FromSeconds(2)));
                return true;
            });
        Assert.True(claimCallbackOk);

        // 2. CancelTaskAsync with pre-cancelled token throws without mutating ledger.
        var d1 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Job 1", ["goal"] = "Job 1" },
            ct);
        var task1 = Body(d1)["task_id"]!.GetValue<string>();
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => coordinator.CancelTaskAsync(task1, "nope", cancelledCts.Token));
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task1).Status);

        // 3. After cancel_task, reply_thread + await_events, and RemoveItem, TrackedDeliveryCount returns to 0.
        Assert.True(await coordinator.CancelTaskAsync(task1, "cancel now", ct));
        Assert.Equal(0, coordinator.TrackedDeliveryCount);

        var d2 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Job 2", ["goal"] = "Job 2" },
            ct);
        var thread2 = Body(d2)["thread_id"]!.GetValue<string>();
        await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = thread2, ["message"] = "Done 2", ["status"] = "agreed" },
            ct);
        await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 1 },
            ct);
        Assert.Equal(0, coordinator.TrackedDeliveryCount);

        AppHost.Get<IProjectService>().RemoveItem(worker.Id);
        Assert.Equal(0, coordinator.TrackedDeliveryCount);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_session_reattach_after_cancelled_non_fresh_start_does_not_replay_historical_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, remoteWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-reattach-");
        coordinator.UnregisterGuiSession(remoteWorker.Id);

        var attachAttempts = 0;
        var firstAttachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reattached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeRemoteHost
        {
            AttachHandler = async (_, token) =>
            {
                if (Interlocked.Increment(ref attachAttempts) == 1)
                {
                    firstAttachEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                reattached.TrySetResult();
                return new AcpSnapshotMessage
                {
                    ItemId = remoteWorker.Id,
                    Sequence = 5,
                    State = AcpStates.Ready,
                    Entries =
                    [
                        new AcpEntryMessage { Id = "old-u", Kind = AcpEntryKinds.User, Text = "Historical prompt" },
                        new AcpEntryMessage { Id = "old-a", Kind = AcpEntryKinds.Assistant, Text = "Historical answer", IsStreaming = false },
                    ],
                };
            },
        };

        using var remote = new RemoteCollabSession(
            host,
            "RemoteBox",
            remoteWorker.Id,
            "codex",
            remoteWorker.Title,
            "RemoteBox:/repo",
            parent.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);

        using var startCts = new CancellationTokenSource();
        var startTask = remote.StartAsync(startCts.Token);
        await firstAttachEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Deliver a task while initial non-fresh attach is still in flight, then cancel initial attach so ScheduleReattach runs.
        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteWorker.Id, ["title"] = "Fresh job", ["goal"] = "Fresh job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        startCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask);
        await reattached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(120, ct);

        // Historical answer from the reattach snapshot must NOT have been replayed as the answer to Fresh job.
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task AgentGui_ConnectAsync_ordinary_exception_disposes_failed_session_and_atomically_aborts_queued_collab()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-gui-fail-");
        coordinator.UnregisterGuiSession(worker.Id);

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        FakeAcpSession? failedSession = null;
        factory.ConfigureNext = session =>
        {
            failedSession = session;
            session.StartAsyncHandler = (_, _, _) => throw new InvalidOperationException("simulated connect boom");
        };

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, worker);
        var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Connect fail job", ["goal"] = "Connect fail job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        await WaitUntilAsync(() => vm.State == AgentGuiState.Error, ct);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed, ct);

        Assert.NotNull(failedSession);
        Assert.Equal(1, failedSession!.DisposeCount);
        Assert.Empty(vm.QueuedPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task AgentGui_double_SendNow_preserves_user_prompts_and_clearing_draft_resets_collab_ownership()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-gui-ux-");
        coordinator.UnregisterGuiSession(worker.Id);

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTurnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? acp = null;
        factory.ConfigureNext = session =>
        {
            acp = session;
            session.PromptHandler = async (_, text, _, token) =>
            {
                if (text.Contains("Collab primary", StringComparison.Ordinal))
                {
                    firstTurnStarted.TrySetResult();
                    using var reg = token.Register(() => firstTurnGate.TrySetCanceled(token));
                    return await firstTurnGate.Task;
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, worker);
        var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);
        await vm.ConnectAsync();
        Frames.Pump();
        Assert.NotNull(acp);

        // 1. Start an active collab turn, then queue a second collab prompt.
        var d1 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Collab primary", ["goal"] = "Collab primary" },
            ct);
        var task1 = Body(d1)["task_id"]!.GetValue<string>();
        await firstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var d2 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Queued editable", ["goal"] = "Queued editable" },
            ct);
        var task2 = Body(d2)["task_id"]!.GetValue<string>();
        await WaitUntilAsync(() => vm.QueuedPrompts.Count == 1, ct);

        // 2. Edit queued collab prompt, then clear composer text -> _draftCollabTurn must reset & abort task2,
        //    so a subsequent manual message is NOT mis-attributed to task2.
        vm.EditQueuedPrompt(vm.QueuedPrompts[0]);
        vm.InputText = "";
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task2).Status == CollabTaskStatus.Cancelled, ct);

        // 3. Rapid double Send Now while collab primary is active: neither manual steering prompt may be dropped.
        vm.InputText = "steer one";
        var send1 = vm.SendPromptNowAsync();
        vm.InputText = "steer two";
        var send2 = vm.SendPromptNowAsync();
        await Task.WhenAll(send1, send2);
        await WaitUntilAsync(() => !vm.IsTurnActive && vm.QueuedPrompts.Count == 0, ct);

        Assert.Contains(acp!.SentPrompts, p => p.Text == "steer one");
        Assert.Contains(acp.SentPrompts, p => p.Text == "steer two");
        Assert.Equal(CollabTaskStatus.Completed, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task1).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task HostConversations_CancelAsync_removes_queued_collab_prompt_without_interrupting_manual_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, _, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-host-cancel-");
        coordinator.UnregisterGuiSession(worker.Id);

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? acp = null;
        factory.ConfigureNext = session =>
        {
            acp = session;
            session.PromptHandler = async (_, _, _, token) =>
            {
                manualStarted.TrySetResult();
                using var reg = token.Register(() => manualGate.TrySetCanceled(token));
                return await manualGate.Task;
            };
        };

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, worker);
        var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);
        await vm.ConnectAsync();
        Frames.Pump();

        vm.InputText = "Human active turn";
        _ = vm.SendPromptAsync();
        await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var envelope = CollabEnvelope.Delegation("task_remote_1", "t_remote_1", "RemoteLead", "Remote queued work", []);
        Assert.True(await vm.SendExternalPromptAsync(envelope, [], immediate: false, collabDeliveryId: "dlv-remote-q1"));
        Assert.Single(vm.QueuedPrompts);

        var conversations = new HostConversations(tabRegistry);
        await conversations.CancelAsync(
            project,
            worker,
            collabThreadId: "t_remote_1",
            collabTaskId: "task_remote_1",
            collabDeliveryId: "dlv-remote-q1");
        Frames.Pump();

        Assert.Empty(vm.QueuedPrompts);
        Assert.Equal(0, acp!.CancelCount);

        manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await WaitUntilAsync(() => !vm.IsTurnActive, ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Targeted_item_change_subscription_only_notifies_related_observers()
    {
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-perf01-");
        var projects = AppHost.Get<IProjectService>();
        var unrelated = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Unrelated", Surface = AgentSurface.Gui };
        projects.AddItem(project, unrelated, activate: false);

        var parentEvents = new List<(string? ItemId, CollabChangeKind Kind)>();
        var unrelatedEvents = new List<(string? ItemId, CollabChangeKind Kind)>();
        using var subParent = coordinator.SubscribeItemChanges(parent.Id, (id, kind) => parentEvents.Add((id, kind)));
        using var subUnrelated = coordinator.SubscribeItemChanges(unrelated.Id, (id, kind) => unrelatedEvents.Add((id, kind)));

        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);
        projects.SetItemTitle(parent.Id, "Renamed Parent");

        Assert.Contains(parentEvents, e => e.ItemId == parent.Id && e.Kind == CollabChangeKind.Activity);
        Assert.Contains(parentEvents, e => e.ItemId == parent.Id && e.Kind == CollabChangeKind.Title);
        Assert.Empty(unrelatedEvents);
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancel_task_during_in_flight_terminal_paste_cancels_delivery_without_submit_or_affecting_successor()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-pty-cancel-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI Worker", Surface = AgentSurface.Terminal };
        projects.AddItem(project, caller);
        projects.AddItem(project, cli, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var registry = AppHost.Get<TerminalSessionRegistry>();
        var pasteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new ControlledTerminalConnection
        {
            WriteHandler = async (data, _) =>
            {
                var text = Encoding.UTF8.GetString(data.Span);
                if (text.Contains("retired-pty-goal", StringComparison.Ordinal))
                {
                    pasteObserved.TrySetResult();
                    await cancelReturned.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
                }
            },
        };
        var session = registry.GetOrStart(
            cli.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            conn.Emit("\x1b[?2004h");
            await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

            // Start delegation whose bracketed paste is held at the PTY while cancel_task executes.
            var delegation = coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = cli.Id, ["goal"] = "retired-pty-goal" },
                ct);
            await pasteObserved.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            var taskId = Assert.Single(coordinator.GetTasksForItem(caller.Id)).TaskId;
            var cancelRes = await coordinator.CallToolAsync(caller.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
            Assert.Null(cancelRes["isError"]);
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);

            cancelReturned.TrySetResult();
            var delegationRes = await delegation.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Assert.True(delegationRes["isError"]?.GetValue<bool>());
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);
            Assert.Equal(0, coordinator.TrackedDeliveryCount);

            // PTY must have seen only the bracketed paste for the retired prompt: NO Enter (\r) and NO Esc (\x1b).
            Assert.Contains(conn.Written, w => w.Contains("retired-pty-goal", StringComparison.Ordinal));
            Assert.DoesNotContain("\r", conn.Written);
            Assert.DoesNotContain("\x1b", conn.Written);

            // A successor delegation to the same terminal must still deliver cleanly (paste + Enter) without being cancelled.
            var successorRes = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = cli.Id, ["goal"] = "successor-pty-goal" },
                ct);
            Assert.Null(successorRes["isError"]);
            var successorTaskId = Body(successorRes)["task_id"]!.GetValue<string>();
            Assert.Contains(conn.Written, w => w.Contains("successor-pty-goal", StringComparison.Ordinal));
            Assert.Contains("\r", conn.Written);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == successorTaskId).Status);
        }
        finally
        {
            cancelReturned.TrySetResult();
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_turn_abort_during_in_flight_terminal_paste_cancels_child_delivery_without_submit_or_affecting_older_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, caller, _, olderWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-gui-abort-pty-");
        var projects = AppHost.Get<IProjectService>();
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI Target", Surface = AgentSurface.Terminal };
        projects.AddItem(project, cli, activate: false);

        var olderRes = await coordinator.CallToolAsync(
            caller.Id,
            "delegate_task",
            new JsonObject { ["target"] = olderWorker.Id, ["goal"] = "older-untouched-goal" },
            ct);
        var olderTaskId = Body(olderRes)["task_id"]!.GetValue<string>();

        var turnStartedAt = DateTimeOffset.UtcNow;
        await Task.Delay(5, ct);

        var registry = AppHost.Get<TerminalSessionRegistry>();
        var pasteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCascaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new ControlledTerminalConnection
        {
            WriteHandler = async (data, _) =>
            {
                var text = Encoding.UTF8.GetString(data.Span);
                if (text.Contains("aborted-turn-pty-goal", StringComparison.Ordinal))
                {
                    pasteObserved.TrySetResult();
                    await abortCascaded.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
                }
            },
        };
        var session = registry.GetOrStart(
            cli.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            conn.Emit("\x1b[?2004h");
            await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

            var delegation = coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = cli.Id, ["goal"] = "aborted-turn-pty-goal" },
                ct);
            await pasteObserved.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            var newerTaskId = coordinator.GetTasksForItem(caller.Id).Single(t => t.TargetItemId == cli.Id).TaskId;
            coordinator.NotifyTurnAborted(caller.Id, "The user stopped this session before it finished.", failed: false, cancelDelegationsSince: turnStartedAt);
            await WaitUntilAsync(() => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == newerTaskId).Status == CollabTaskStatus.Cancelled, ct);

            abortCascaded.TrySetResult();
            var delegationRes = await delegation.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Assert.True(delegationRes["isError"]?.GetValue<bool>());

            // Retired PTY delivery must NOT receive Enter (\r) or Esc (\x1b), and the older task stays Running.
            Assert.DoesNotContain("\r", conn.Written);
            Assert.DoesNotContain("\x1b", conn.Written);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == olderTaskId).Status);
        }
        finally
        {
            abortCascaded.TrySetResult();
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }
}
