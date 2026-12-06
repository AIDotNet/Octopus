using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Restart recovery for local delegated work: unfinished local tasks are cancelled as interrupted, recorded once in
/// the owner's durable inbox, and the owner is woken exactly once when its GUI session reconnects. Sealed all/idle-only
/// batches keep their single aggregate wake; standalone tasks get one interruption reply. A second restart never
/// duplicates either the inbox event or the wake.
/// </summary>
public sealed class CollabRestartRecoveryTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();
        private readonly List<string> _prompts = [];

        /// <summary>Runs before the bridge decides whether to accept, so a test can hold a delivery in flight.</summary>
        public Func<string, Task>? BeforeDeliver { get; set; }

        /// <summary>Runs with the caller's cancellation token, so a test can observe a close-time cancellation.</summary>
        public Func<string, CancellationToken, Task>? BeforeDeliverWithCancellation { get; set; }

        /// <summary>Returns an exception to throw for a matching prompt, simulating an uncertain delivery attempt.</summary>
        public Func<string, Exception?>? FailWhen { get; set; }

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }

        public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (BeforeDeliver is not null) await BeforeDeliver(request.PromptText).ConfigureAwait(false);
            if (BeforeDeliverWithCancellation is not null)
            {
                await BeforeDeliverWithCancellation(request.PromptText, cancellationToken).ConfigureAwait(false);
            }
            if (request.ShouldCommit is not null && !request.ShouldCommit()) return false;
            if (FailWhen?.Invoke(request.PromptText) is { } failure) throw failure;
            lock (_gate) _prompts.Add(request.PromptText);
            return true;
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;

        public string ReadRecentSummary(int maxTurns = 5) => "Summary";

        public List<string> Prompts()
        {
            lock (_gate) return [.. _prompts];
        }
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        private string _dataDirectory = Path.Combine(root, "data");
        private int _reads;
        private int _blockNextRead;

        /// <summary>One-shot injected storage failure, consumed by the next path lookup inside the state store.</summary>
        public int FailNextDataRead;

        public ManualResetEventSlim BlockEntered { get; } = new(false);
        public ManualResetEventSlim BlockRelease { get; } = new(false);

        public string DataDirectory
        {
            get
            {
                if (Interlocked.Exchange(ref FailNextDataRead, 0) != 0)
                {
                    throw new IOException("injected storage failure");
                }
                var read = Interlocked.Increment(ref _reads);
                if (Interlocked.CompareExchange(ref _blockNextRead, 0, read) == read)
                {
                    BlockEntered.Set();
                    BlockRelease.Wait(TimeSpan.FromSeconds(15));
                }
                return _dataDirectory;
            }
            set => _dataDirectory = value;
        }

        /// <summary>Holds the n-th path lookup inside a save so a test can act while that save is in flight.</summary>
        public void BlockNextDataRead(int number = 1)
        {
            BlockEntered.Reset();
            BlockRelease.Reset();
            Interlocked.Exchange(ref _reads, 0);
            Interlocked.Exchange(ref _blockNextRead, number);
        }

        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            BlockRelease.Set();
            BlockEntered.Dispose();
            BlockRelease.Dispose();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private sealed record Workspace(
        string Directory,
        Project Project,
        ProjectItem Parent,
        ProjectItem Stranger,
        ProjectItem[] Workers);

    private static Workspace CreateWorkspace(int workerCount)
    {
        var dir = Directory.CreateTempSubdirectory("octopus-restart-recovery-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var stranger = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "gemini", Title = "Stranger", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, stranger, activate: false);
        var workers = new ProjectItem[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = $"Worker {i + 1}", Surface = AgentSurface.Gui };
            projects.AddItem(project, workers[i], activate: false);
        }
        return new Workspace(dir, project, parent, stranger, workers);
    }

    private static CollabCoordinator NewCoordinator(CollabStateStore store) => new(
        AppHost.Get<IProjectService>(),
        AppHost.Get<IAgentCatalog>(),
        AppHost.Get<IAgentScanner>(),
        AppHost.Get<ISettingsStore>(),
        new CollabMcpServer(),
        activity: AppHost.Get<IItemActivityService>(),
        terminalSessions: AppHost.Get<TerminalSessionRegistry>(),
        store: store);

    private static RecordingBridge NewBridge(Workspace w, ProjectItem item) =>
        new(item.Id, item.AgentId ?? "", item.Title, w.Directory);

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task<string> OpenBatchAsync(
        CollabCoordinator coordinator,
        ProjectItem parent,
        string joinPolicy,
        CancellationToken ct)
    {
        var opened = Body(await coordinator.CallToolAsync(
            parent.Id,
            "batch_open",
            new JsonObject
            {
                ["title"] = "Restart wave",
                ["join_policy"] = joinPolicy,
                ["wake_policy"] = "idle_only",
            },
            ct));
        return opened["batch_id"]!.GetValue<string>();
    }

    private static async Task<JsonObject> DelegateAsync(
        CollabCoordinator coordinator,
        ProjectItem parent,
        ProjectItem worker,
        string goal,
        string? batchId,
        CancellationToken ct)
    {
        var args = new JsonObject
        {
            ["target"] = worker.Id,
            ["goal"] = goal,
        };
        if (batchId is not null) args["batch_id"] = batchId;
        return Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", args, ct));
    }

    private static async Task SealAsync(CollabCoordinator coordinator, ProjectItem parent, string batchId, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));

    /// <summary>A seal retry whose returned payload matters to the test.</summary>
    private static async Task<JsonObject> SealResultAsync(
        CollabCoordinator coordinator,
        ProjectItem parent,
        string batchId,
        CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));

    private static async Task<JsonObject> ReportAsync(
        CollabCoordinator coordinator,
        ProjectItem worker,
        string threadId,
        string message,
        CancellationToken ct,
        string status = "agreed",
        string? idempotencyKey = null)
    {
        var args = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = message,
            ["status"] = status,
        };
        if (idempotencyKey is not null) args["idempotency_key"] = idempotencyKey;
        return Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", args, ct));
    }

    private static Task<JsonObject> AwaitFromZeroAsync(
        CollabCoordinator coordinator,
        ProjectItem caller,
        string taskId,
        CancellationToken ct) =>
        coordinator.CallToolAsync(
            caller.Id,
            "await_events",
            new JsonObject
            {
                ["after_seq"] = 0,
                ["ids"] = new JsonArray(taskId),
                ["timeout_seconds"] = 0,
            },
            ct);

    private static JsonObject SingleInterruptedEvent(JsonObject result) =>
        Assert.Single(result["events"]!.AsArray())!.AsObject();

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20, ct);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!await condition().ConfigureAwait(false))
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20, ct);
        }
    }

    private static JsonArray PersistedInbox(CollabStateStore store) =>
        JsonNode.Parse(File.ReadAllText(store.FilePath))!["inbox"]!.AsArray();

    private static string? StateOf(JsonArray inbox, string taskId) =>
        inbox.FirstOrDefault(e => e!["task_id"]?.GetValue<string>() == taskId)?["state"]?.GetValue<string>();

    private static string? TaskStatusOf(CollabStateStore store, string taskId) =>
        JsonNode.Parse(File.ReadAllText(store.FilePath))!["tasks"]!.AsArray()
            .Single(t => t!["task_id"]!.GetValue<string>() == taskId)!["status"]!.GetValue<string>();

    /// <summary>Records a durable report that could not project its task, so no replay will ever restore it.</summary>
    private static void MarkReportProjectionBlocked(CollabStateStore store, string idempotencyKey)
    {
        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var keyed = document["idempotency"]!.AsArray().Single(i =>
            i!["tool"]!.GetValue<string>() == "reply_thread"
            && i["key"]!.GetValue<string>() == idempotencyKey);
        var eventId = keyed!["event_id"]!.GetValue<string>();
        var reportEvent = document["inbox"]!.AsArray()
            .Single(e => e!["event_id"]!.GetValue<string>() == eventId)!.AsObject();
        var payload = JsonNode.Parse(reportEvent["payload"]!.GetValue<string>())!.AsObject();
        payload["task_projection_blocked"] = true;
        reportEvent["payload"] = payload.ToJsonString();
        File.WriteAllText(store.FilePath, document.ToJsonString());
    }

    /// <summary>
    /// Makes a task a remote one, which keeps running across this desktop's restart instead of being interrupted.
    /// </summary>
    private static void MarkTaskRemote(CollabStateStore store, string taskId)
    {
        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var task = document["tasks"]!.AsArray()
            .Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
        task["remote_host"] = "test-remote-host";
        File.WriteAllText(store.FilePath, document.ToJsonString());
    }

    private static void SetCollabDirectoryWritable(CollabStateStore store, bool writable)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.GetDirectoryName(store.FilePath)!;
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(
            directory,
            writable
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    [AvaloniaFact, FreshApp]
    public async Task Sealed_all_batch_interrupted_by_restart_recovers_inbox_and_wakes_once_on_parent_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string firstTaskId;
        string secondTaskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            var parentBridge = NewBridge(w, w.Parent);
            coordinator.RegisterGuiSession(parentBridge);
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));

            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var first = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First half.", batchId, ct);
            var second = await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second half.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
            Assert.Empty(parentBridge.Prompts());
            firstTaskId = first["task_id"]!.GetValue<string>();
            secondTaskId = second["task_id"]!.GetValue<string>();
        }

        // Restart: providers are registered, but the parent GUI session has not reconnected yet.
        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var ownerRead = Body(await AwaitFromZeroAsync(restarted, w.Parent, firstTaskId, ct));
            var firstEvent = SingleInterruptedEvent(ownerRead);
            Assert.Equal("task_interrupted", firstEvent["kind"]!.GetValue<string>());
            Assert.Equal("recorded", firstEvent["state"]!.GetValue<string>());
            Assert.Equal(w.Parent.Id, firstEvent["owner_session_id"]!.GetValue<string>());
            Assert.Equal(w.Workers[0].Id, firstEvent["actor_session_id"]!.GetValue<string>());
            Assert.Equal(firstTaskId, firstEvent["task_id"]!.GetValue<string>());
            Assert.Equal("interrupted_by_restart", firstEvent["payload"]!["reason"]!.GetValue<string>());
            Assert.Equal("cancelled", firstEvent["payload"]!["status"]!.GetValue<string>());
            Assert.Contains("restarted", firstEvent["payload"]!["result"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal(batchId, firstEvent["payload"]!["batch_id"]!.GetValue<string>());

            // The owner recovers both interrupted members; a different session sees neither.
            var ownerAll = Body(await restarted.CallToolAsync(
                w.Parent.Id,
                "await_events",
                new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 0 },
                ct));
            Assert.Equal(
                [firstTaskId, secondTaskId],
                ownerAll["events"]!.AsArray().Select(e => e!["task_id"]!.GetValue<string>()).Order().ToArray());

            var strangerRead = Body(await AwaitFromZeroAsync(restarted, w.Stranger, firstTaskId, ct));
            Assert.Empty(strangerRead["events"]!.AsArray());
            Assert.Contains(firstTaskId, strangerRead["unknown_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

            var freshParent = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(freshParent);
            await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
            var prompt = Assert.Single(freshParent.Prompts());
            Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
            Assert.Contains(batchId, prompt, StringComparison.Ordinal);
            Assert.Contains("0/2 tasks settled", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain(freshParent.Prompts(), p => p.StartsWith("[Octopus Collab Reply", StringComparison.Ordinal));

            await WaitUntilAsync(() => PersistedInbox(store).Count == 2, ct);
            Assert.All(
                PersistedInbox(store),
                e =>
                {
                    Assert.Equal("task_interrupted", e!["kind"]!.GetValue<string>());
                    Assert.Equal("recorded", e["state"]!.GetValue<string>());
                });
        }

        // Second restart: the batch is already settled and the events are already durable.
        using (var third = NewCoordinator(store))
        {
            third.Server.Start();
            var thirdParent = NewBridge(w, w.Parent);
            third.RegisterGuiSession(thirdParent);
            await Task.Delay(500, ct);
            Assert.Empty(thirdParent.Prompts());

            var reread = Body(await AwaitFromZeroAsync(third, w.Parent, firstTaskId, ct));
            Assert.Equal("task_interrupted", SingleInterruptedEvent(reread)["kind"]!.GetValue<string>());
        }
        Assert.Equal(2, PersistedInbox(store).Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Standalone_interrupted_task_recovers_inbox_and_wakes_once_on_parent_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-standalone-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var ownerRead = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
            var interrupted = SingleInterruptedEvent(ownerRead);
            Assert.Equal("task_interrupted", interrupted["kind"]!.GetValue<string>());
            Assert.Equal("recorded", interrupted["state"]!.GetValue<string>());
            Assert.Null(interrupted["payload"]!["batch_id"]);
            Assert.Equal(w.Workers[0].Id, interrupted["actor_session_id"]!.GetValue<string>());

            var strangerRead = Body(await AwaitFromZeroAsync(restarted, w.Stranger, taskId, ct));
            Assert.Empty(strangerRead["events"]!.AsArray());
            Assert.Contains(taskId, strangerRead["unknown_ids"]!.AsArray().Select(n => n!.GetValue<string>()));

            var freshParent = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(freshParent);
            await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
            var prompt = Assert.Single(freshParent.Prompts());
            Assert.StartsWith("[Octopus Collab Reply", prompt, StringComparison.Ordinal);
            Assert.Contains("restarted", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain(freshParent.Prompts(), p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));

            await WaitUntilAsync(
                () => PersistedInbox(store).Any(e => e!["state"]!.GetValue<string>() == "delivered"),
                ct);
            var stored = Assert.Single(PersistedInbox(store));
            Assert.Equal("task_interrupted", stored!["kind"]!.GetValue<string>());
            Assert.Equal("delivered", stored["state"]!.GetValue<string>());
        }

        using (var third = NewCoordinator(store))
        {
            third.Server.Start();
            var thirdParent = NewBridge(w, w.Parent);
            third.RegisterGuiSession(thirdParent);
            await Task.Delay(500, ct);
            Assert.Empty(thirdParent.Prompts());

            var reread = Body(await AwaitFromZeroAsync(third, w.Parent, taskId, ct));
            var recovered = SingleInterruptedEvent(reread);
            Assert.Equal("task_interrupted", recovered["kind"]!.GetValue<string>());
            Assert.Equal("delivered", recovered["state"]!.GetValue<string>());
        }
        Assert.Single(PersistedInbox(store));
    }

    [AvaloniaFact, FreshApp]
    public async Task Open_batch_interrupted_by_restart_gets_no_batch_or_reply_wake_on_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-open-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Open work.", batchId, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var ownerRead = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
        Assert.Equal("task_interrupted", SingleInterruptedEvent(ownerRead)["kind"]!.GetValue<string>());

        var parentBridge = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parentBridge);
        await Task.Delay(500, ct);
        Assert.Empty(parentBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Manual_batch_interrupted_by_restart_does_not_settle_on_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-manual-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string firstTaskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "manual", ct);
            var first = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Manual one.", batchId, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Manual two.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
            firstTaskId = first["task_id"]!.GetValue<string>();
        }

        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var ownerRead = Body(await AwaitFromZeroAsync(restarted, w.Parent, firstTaskId, ct));
            Assert.Equal("task_interrupted", SingleInterruptedEvent(ownerRead)["kind"]!.GetValue<string>());

            var parentBridge = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(parentBridge);
            await Task.Delay(500, ct);
            Assert.Empty(parentBridge.Prompts());
        }

        Assert.False(JsonNode.Parse(File.ReadAllText(store.FilePath))!["batches"]![0]!["triggered"]!.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Batch_with_one_completed_and_one_interrupted_member_settles_with_both_in_one_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-mixed-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            var parentBridge = NewBridge(w, w.Parent);
            coordinator.RegisterGuiSession(parentBridge);
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var first = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Finished half.", batchId, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Interrupted half.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], first["thread_id"]!.GetValue<string>(), "Early result.", ct, idempotencyKey: "early-result");
            Assert.Empty(parentBridge.Prompts());
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var freshParent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(freshParent);
        await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(freshParent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains(batchId, prompt, StringComparison.Ordinal);
        Assert.Contains("1/2 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("Early result.", prompt, StringComparison.Ordinal);
        Assert.Contains("cancelled", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(freshParent.Prompts(), p => p.StartsWith("[Octopus Collab Reply", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task Standalone_task_with_earlier_progress_reports_still_records_interruption_and_wakes_on_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-progress-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            var threadId = delegated["thread_id"]!.GetValue<string>();
            await ReportAsync(coordinator, w.Workers[0], threadId, "Still working.", ct, status: "continue", idempotencyKey: "progress-1");
            await ReportAsync(coordinator, w.Workers[0], threadId, "Which mode should I use?", ct, status: "needs_input", idempotencyKey: "question-1");
        }

        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var ownerRead = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
            var events = ownerRead["events"]!.AsArray().Select(e => e!.AsObject()).ToList();
            Assert.Contains(events, e => e["kind"]!.GetValue<string>() == "task_interrupted");
            // The progress receipts stay readable beside the interruption; neither suppresses it.
            Assert.Equal(2, events.Count(e => e["kind"]!.GetValue<string>() == "report"));

            var freshParent = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(freshParent);
            await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
            Assert.Contains("restarted", Assert.Single(freshParent.Prompts()), StringComparison.Ordinal);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Stale_legacy_seen_from_before_restart_does_not_suppress_the_interruption_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-seen-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();

            // The legacy poll stores the current sequence for both the task and its thread without any after_seq cursor.
            var legacy = Body(await coordinator.CallToolAsync(
                w.Parent.Id,
                "await_events",
                new JsonObject { ["ids"] = new JsonArray(taskId), ["timeout_seconds"] = 0 },
                ct));
            Assert.True(legacy["events"] is null || legacy["events"]!.AsArray().Count == 0);
        }

        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var freshParent = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(freshParent);
            await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
            Assert.Contains("restarted", Assert.Single(freshParent.Prompts()), StringComparison.Ordinal);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Failing_interruption_delivery_marks_only_that_event_ambiguous_and_delivers_the_rest()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(3);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-failure-store-").FullName);
        var store = new CollabStateStore(paths);

        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            for (var i = 0; i < w.Workers.Length; i++)
            {
                coordinator.RegisterGuiSession(NewBridge(w, w.Workers[i]));
                await DelegateAsync(coordinator, w.Parent, w.Workers[i], $"Work {i + 1}.", batchId: null, ct);
            }
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var all = Body(await restarted.CallToolAsync(
            w.Parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 0 },
            ct));
        var events = all["events"]!.AsArray().Select(e => e!.AsObject()).ToList();
        Assert.Equal(3, events.Count);
        var firstTaskId = events[0]["task_id"]!.GetValue<string>();
        var firstThreadId = events[0]["thread_id"]!.GetValue<string>();
        var laterTaskIds = events.Skip(1).Select(e => e["task_id"]!.GetValue<string>()).ToList();

        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            BeforeDeliver = prompt => prompt.Contains($"Thread #{firstThreadId}", StringComparison.Ordinal)
                ? HoldFirstAsync()
                : Task.CompletedTask,
            FailWhen = prompt => prompt.Contains($"Thread #{firstThreadId}", StringComparison.Ordinal)
                ? new InvalidOperationException("delivery failed")
                : null,
        };
        async Task HoldFirstAsync()
        {
            reached.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
        }

        restarted.RegisterGuiSession(parent);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("dispatching", StateOf(PersistedInbox(store), firstTaskId));
        foreach (var laterTaskId in laterTaskIds)
        {
            Assert.Equal("recorded", StateOf(PersistedInbox(store), laterTaskId));
        }

        release.SetResult(true);
        await WaitUntilAsync(() => parent.Prompts().Count == 2, ct);
        await WaitUntilAsync(
            () => StateOf(PersistedInbox(store), firstTaskId) == "ambiguous"
                && laterTaskIds.All(id => StateOf(PersistedInbox(store), id) == "delivered"),
            ct);

        var reread = Body(await AwaitFromZeroAsync(restarted, w.Parent, firstTaskId, ct));
        Assert.Equal("ambiguous", SingleInterruptedEvent(reread)["state"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Immediate_unregister_before_standalone_delivery_leaves_the_task_eligible_for_the_next_registration()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-unregister-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closing = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
            {
                BeforeDeliver = _ =>
                {
                    reached.TrySetResult(true);
                    return release.Task;
                },
            };
            restarted.RegisterGuiSession(closing);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            restarted.UnregisterGuiSession(closing);
            release.SetResult(true);
            await Task.Delay(300, ct);
            Assert.Empty(closing.Prompts());

            var reopened = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(reopened);
            await WaitUntilAsync(() => reopened.Prompts().Count > 0, ct);
            Assert.Contains("restarted", Assert.Single(reopened.Prompts()), StringComparison.Ordinal);
            await WaitUntilAsync(() => StateOf(PersistedInbox(store), taskId) == "delivered", ct);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Immediate_unregister_before_batch_delivery_leaves_the_batch_eligible_for_the_next_registration()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-unregister-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var first = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Finished half.", batchId, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Interrupted half.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], first["thread_id"]!.GetValue<string>(), "Early result.", ct, idempotencyKey: "early-result");
        }

        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closing = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
            {
                BeforeDeliver = _ =>
                {
                    reached.TrySetResult(true);
                    return release.Task;
                },
            };
            restarted.RegisterGuiSession(closing);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            restarted.UnregisterGuiSession(closing);
            release.SetResult(true);
            await Task.Delay(300, ct);

            var reopened = NewBridge(w, w.Parent);
            restarted.RegisterGuiSession(reopened);
            await WaitUntilAsync(() => reopened.Prompts().Count > 0, ct);
            var prompt = Assert.Single(reopened.Prompts());
            Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
            Assert.Contains(batchId, prompt, StringComparison.Ordinal);
            Assert.Contains("1/2 tasks settled", prompt, StringComparison.Ordinal);
            Assert.Contains("Early result.", prompt, StringComparison.Ordinal);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Failing_batch_settlement_does_not_block_another_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-batch-isolation-store-").FullName);
        var store = new CollabStateStore(paths);

        string failingBatchId;
        string deliveredBatchId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            failingBatchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Batch one.", failingBatchId, ct);
            await SealAsync(coordinator, w.Parent, failingBatchId, ct);
            deliveredBatchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Batch two.", deliveredBatchId, ct);
            await SealAsync(coordinator, w.Parent, deliveredBatchId, ct);
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            FailWhen = prompt => prompt.Contains(failingBatchId, StringComparison.Ordinal)
                ? new InvalidOperationException("first batch wake failed")
                : null,
        };
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(
            () => parent.Prompts().Any(p => p.Contains(deliveredBatchId, StringComparison.Ordinal)),
            ct);
        Assert.DoesNotContain(parent.Prompts(), p => p.Contains(failingBatchId, StringComparison.Ordinal));
        Assert.Contains("cancelled", parent.Prompts().Single(p => p.Contains(deliveredBatchId, StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Failed_restore_save_hides_the_interruption_until_storage_recovers()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-save-failure-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        SetCollabDirectoryWritable(store, false);
        try
        {
            using var restarted = NewCoordinator(store);
            restarted.Server.Start();
            var hidden = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
            Assert.Empty(hidden["events"]!.AsArray());

            SetCollabDirectoryWritable(store, true);
            await WaitUntilAsync(
                async () => Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct))["events"]!.AsArray().Count == 1,
                ct,
                timeoutMs: 15000);
            var visible = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
            Assert.Equal("task_interrupted", SingleInterruptedEvent(visible)["kind"]!.GetValue<string>());
        }
        finally
        {
            SetCollabDirectoryWritable(store, true);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Transient_claim_save_failure_redrives_the_wake_after_storage_recovers()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-claim-retry-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        // Restore and the automatic wake both write the ledger; keep storage unwritable long enough for the claim to fail.
        using (var restarted = NewCoordinator(store))
        {
            restarted.Server.Start();
            SetCollabDirectoryWritable(store, false);
            try
            {
                var freshParent = NewBridge(w, w.Parent);
                restarted.RegisterGuiSession(freshParent);
                await Task.Delay(500, ct);
                Assert.Empty(freshParent.Prompts());
                Assert.Equal("recorded", StateOf(PersistedInbox(store), taskId) ?? "recorded");

                SetCollabDirectoryWritable(store, true);
                await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct, timeoutMs: 15000);
                Assert.Contains("restarted", Assert.Single(freshParent.Prompts()), StringComparison.Ordinal);
                await WaitUntilAsync(() => StateOf(PersistedInbox(store), taskId) == "delivered", ct, timeoutMs: 15000);
            }
            finally
            {
                SetCollabDirectoryWritable(store, true);
            }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Second_restart_before_any_reconnect_recovers_once_after_the_second_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-second-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using (var firstRestart = NewCoordinator(store))
        {
            firstRestart.Server.Start();
            Assert.Equal("task_interrupted", SingleInterruptedEvent(Body(await AwaitFromZeroAsync(firstRestart, w.Parent, taskId, ct)))["kind"]!.GetValue<string>());
        }

        using (var secondRestart = NewCoordinator(store))
        {
            secondRestart.Server.Start();
            var freshParent = NewBridge(w, w.Parent);
            secondRestart.RegisterGuiSession(freshParent);
            await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
            Assert.Contains("restarted", Assert.Single(freshParent.Prompts()), StringComparison.Ordinal);
        }

        using (var third = NewCoordinator(store))
        {
            third.Server.Start();
            var thirdParent = NewBridge(w, w.Parent);
            third.RegisterGuiSession(thirdParent);
            await Task.Delay(500, ct);
            Assert.Empty(thirdParent.Prompts());
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Durable_inbox_reads_by_thread_empty_ids_exact_cursor_and_worker_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-reads-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            threadId = delegated["thread_id"]!.GetValue<string>();
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var byThread = Body(await restarted.CallToolAsync(
            w.Parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["ids"] = new JsonArray(threadId), ["timeout_seconds"] = 0 },
            ct));
        var eventByThread = Assert.Single(byThread["events"]!.AsArray())!.AsObject();
        Assert.Equal(taskId, eventByThread["task_id"]!.GetValue<string>());

        var byEmptyIds = Body(await restarted.CallToolAsync(
            w.Parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["ids"] = new JsonArray(), ["timeout_seconds"] = 0 },
            ct));
        Assert.Single(byEmptyIds["events"]!.AsArray());

        var exact = Body(await restarted.CallToolAsync(
            w.Parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = eventByThread["seq"]!.GetValue<long>(), ["ids"] = new JsonArray(taskId), ["timeout_seconds"] = 0 },
            ct));
        Assert.Empty(exact["events"]!.AsArray());

        var workerRead = Body(await AwaitFromZeroAsync(restarted, w.Workers[0], taskId, ct));
        Assert.Empty(workerRead["events"]!.AsArray());
        Assert.Contains(taskId, workerRead["unknown_ids"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [AvaloniaFact, FreshApp]
    public async Task Null_legacy_thread_id_wakes_with_task_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-null-thread-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var task = document["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
        task["thread_id"] = null;
        File.WriteAllText(store.FilePath, document.ToJsonString());

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var fired = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
        Assert.Null(SingleInterruptedEvent(fired)["thread_id"]);

        var freshParent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(freshParent);
        await WaitUntilAsync(() => freshParent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(freshParent.Prompts());
        Assert.Contains($"Task #{taskId}", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Thread #", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Preoccupied_maximum_sequence_with_two_interrupted_tasks_stays_readable_across_two_restores()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-saturated-store-").FullName);
        var store = new CollabStateStore(paths);

        string firstTaskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            var first = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First interrupted task.", batchId: null, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second interrupted task.", batchId: null, ct);
            firstTaskId = first["task_id"]!.GetValue<string>();
        }

        // A retained event already owns the last positive sequence; no newer positive sequence exists for a receipt.
        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        document["event_seq"] = long.MaxValue;
        document["inbox"]!.AsArray().Add(new JsonObject
        {
            ["event_id"] = "occupied_max",
            ["seq"] = long.MaxValue,
            ["owner"] = w.Parent.Id,
            ["actor"] = w.Workers[0].Id,
            ["tool"] = "reply_thread",
            ["kind"] = "report",
            ["state"] = "delivered",
            ["payload"] = "{}",
        });
        File.WriteAllText(store.FilePath, document.ToJsonString());

        using (var first = NewCoordinator(store))
        {
            first.Server.Start();
            var read = Body(await first.CallToolAsync(
                w.Parent.Id,
                "await_events",
                new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 0 },
                ct));
            Assert.DoesNotContain(read["events"]!.AsArray(), e => e!["kind"]!.GetValue<string>() == "task_interrupted");

            var parent = NewBridge(w, w.Parent);
            first.RegisterGuiSession(parent);
            await Task.Delay(400, ct);
            Assert.Empty(parent.Prompts());
        }

        using (var second = NewCoordinator(store))
        {
            second.Server.Start();
            var parent = NewBridge(w, w.Parent);
            second.RegisterGuiSession(parent);
            await Task.Delay(400, ct);
            Assert.Empty(parent.Prompts());
            var read = Body(await AwaitFromZeroAsync(second, w.Parent, firstTaskId, ct));
            Assert.Empty(read["events"]!.AsArray());
        }

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        Assert.False(ledger.IsStorePreserved);
        lock (ledger.Gate)
        {
            Assert.Equal(long.MaxValue, ledger.LatestEventSeq);
            Assert.DoesNotContain(ledger.Inbox, e => e.Kind == "task_interrupted");
            Assert.All(ledger.Tasks.Values, task => Assert.Equal(CollabTaskStatus.Cancelled, task.Status));
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Disabled_collab_does_not_wake_interrupted_tasks()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-disabled-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Collab.Enabled = false);
        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);
        await Task.Delay(500, ct);
        Assert.Empty(parent.Prompts());
        Assert.Equal("recorded", StateOf(PersistedInbox(store), taskId));
    }

    private static string? BatchWakeState(CollabStateStore store, string batchId) =>
        JsonNode.Parse(File.ReadAllText(store.FilePath))!["batches"]!.AsArray()
            .FirstOrDefault(b => b!["batch_id"]!.GetValue<string>() == batchId)?["wake_delivery_state"]?.GetValue<string>();

    /// <summary>The owners whose recovery is deferred until storage recovers.</summary>
    private static HashSet<string> DeferredRecoveryItems(CollabCoordinator coordinator) =>
        (HashSet<string>)typeof(CollabCoordinator)
            .GetField("_restartRecoveryDeferred", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;

    private static CollabLedger LedgerOf(CollabCoordinator coordinator) =>
        (CollabLedger)typeof(CollabCoordinator)
            .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;

    [AvaloniaFact, FreshApp]
    public async Task Reopened_keyed_batch_member_still_records_interruption_and_settles_after_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-reopened-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string reopenedTaskId;
        string reopenedDeliveryId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var first = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First half.", batchId, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second half.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
            reopenedTaskId = first["task_id"]!.GetValue<string>();
            reopenedDeliveryId = first["delivery_id"]!.GetValue<string>();
            var threadId = first["thread_id"]!.GetValue<string>();
            await ReportAsync(coordinator, w.Workers[0], threadId, "First half done.", ct, idempotencyKey: "first-half");

            // The accepted follow-up reopens the completed member for a new turn.
            var followUp = Body(await coordinator.CallToolAsync(
                w.Parent.Id,
                "send_message",
                new JsonObject
                {
                    ["target_session_id"] = w.Workers[0].Id,
                    ["thread_id"] = threadId,
                    ["message"] = "One more pass.",
                    ["expect_reply"] = true,
                },
                ct));
            Assert.False(followUp.ContainsKey("error"), followUp.ToJsonString());
        }

        // A reopened turn no longer names the earlier result, while the report receipt stays recorded for the batch.
        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var task = document["tasks"]!.AsArray()
            .Single(t => t!["task_id"]!.GetValue<string>() == reopenedTaskId)!.AsObject();
        Assert.Equal("Running", task["status"]!.GetValue<string>());
        Assert.Equal(reopenedDeliveryId, task["delivery_id"]!.GetValue<string>());
        task["result_delivery_id"] = null;
        File.WriteAllText(store.FilePath, document.ToJsonString());

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var interrupted = Body(await restarted.CallToolAsync(
            w.Parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 0 },
            ct));
        var reopenedEvent = Assert.Single(
            interrupted["events"]!.AsArray(),
            e => e!["task_id"]!.GetValue<string>() == reopenedTaskId
                && e["kind"]!.GetValue<string>() == "task_interrupted");
        Assert.Equal("recorded", reopenedEvent!["state"]!.GetValue<string>());

        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("0/2 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("cancelled", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Stale_seen_on_an_unchanged_paused_budget_thread_does_not_suppress_the_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-paused-seen-store-").FullName);
        var store = new CollabStateStore(paths);
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Collab.MaxNegotiationHops = 2);

        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            threadId = delegated["thread_id"]!.GetValue<string>();
            await ReportAsync(coordinator, w.Workers[0], threadId, "Round one.", ct, status: "continue", idempotencyKey: "round-1");
            await ReportAsync(coordinator, w.Workers[0], threadId, "Round two.", ct, status: "continue", idempotencyKey: "round-2");

            // The legacy poll stores the thread's current sequence without an after_seq cursor.
            await coordinator.CallToolAsync(
                w.Parent.Id,
                "await_events",
                new JsonObject { ["ids"] = new JsonArray(threadId), ["timeout_seconds"] = 0 },
                ct);
        }

        var threadStatus = JsonNode.Parse(File.ReadAllText(store.FilePath))!["threads"]!.AsArray()
            .Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!["status"]!.GetValue<string>();
        Assert.Equal("paused_budget", threadStatus);

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        Assert.Contains("restarted", Assert.Single(parent.Prompts()), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Fast_reconnect_to_a_replacement_bridge_hands_the_standalone_wake_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-handoff-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            BeforeDeliver = _ =>
            {
                reached.TrySetResult(true);
                return release.Task;
            },
        };
        restarted.RegisterGuiSession(first);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var replacement = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(replacement);
        release.SetResult(true);

        await WaitUntilAsync(() => replacement.Prompts().Count > 0, ct);
        Assert.Empty(first.Prompts());
        Assert.Contains("restarted", Assert.Single(replacement.Prompts()), StringComparison.Ordinal);
        await WaitUntilAsync(() => StateOf(PersistedInbox(store), taskId) == "delivered", ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Fast_reconnect_to_a_replacement_bridge_hands_the_batch_wake_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-handoff-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Batch work.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            BeforeDeliver = _ =>
            {
                reached.TrySetResult(true);
                return release.Task;
            },
        };
        restarted.RegisterGuiSession(first);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var replacement = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(replacement);
        release.SetResult(true);

        await WaitUntilAsync(() => replacement.Prompts().Count > 0, ct);
        Assert.Empty(first.Prompts());
        var prompt = Assert.Single(replacement.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains(batchId, prompt, StringComparison.Ordinal);
        await WaitUntilAsync(() => BatchWakeState(store, batchId) == "delivered", ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Bridge_local_cancellation_marks_the_event_ambiguous_and_delivers_later_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(3);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-local-cancel-store-").FullName);
        var store = new CollabStateStore(paths);

        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            for (var i = 0; i < w.Workers.Length; i++)
            {
                coordinator.RegisterGuiSession(NewBridge(w, w.Workers[i]));
                await DelegateAsync(coordinator, w.Parent, w.Workers[i], $"Work {i + 1}.", batchId: null, ct);
            }
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var all = Body(await restarted.CallToolAsync(
            w.Parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["timeout_seconds"] = 0 },
            ct));
        var events = all["events"]!.AsArray().Select(e => e!.AsObject()).ToList();
        Assert.Equal(3, events.Count);
        var firstTaskId = events[0]["task_id"]!.GetValue<string>();
        var firstThreadId = events[0]["thread_id"]!.GetValue<string>();
        var laterTaskIds = events.Skip(1).Select(e => e["task_id"]!.GetValue<string>()).ToList();

        var parent = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            FailWhen = prompt => prompt.Contains($"Thread #{firstThreadId}", StringComparison.Ordinal)
                ? new OperationCanceledException("bridge-local cancellation")
                : null,
        };
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(
            () => StateOf(PersistedInbox(store), firstTaskId) == "ambiguous"
                && laterTaskIds.All(id => StateOf(PersistedInbox(store), id) == "delivered"),
            ct);
        Assert.Equal(2, parent.Prompts().Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Batch_delivery_exception_with_a_live_owner_records_an_ambiguous_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-batch-throw-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Batch work.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            FailWhen = _ => new InvalidOperationException("batch wake failed"),
        };
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(() => BatchWakeState(store, batchId) == "ambiguous", ct);
        Assert.Empty(parent.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Close_during_a_standalone_wake_records_ambiguous_and_never_redelivers()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-close-standalone-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            BeforeDeliverWithCancellation = async (_, token) =>
            {
                entered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            },
        };
        restarted.RegisterGuiSession(closing);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Closing the owner cancels the in-flight prompt. It may already have reached the agent, so the receipt must
        // stay ambiguous instead of returning to the retryable state a replacement would deliver again.
        restarted.UnregisterGuiSession(closing);
        await WaitUntilAsync(() => StateOf(PersistedInbox(store), taskId) == "ambiguous", ct);
        Assert.Empty(closing.Prompts());

        var reopened = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(reopened);
        await Task.Delay(500, ct);
        Assert.Empty(reopened.Prompts());
        Assert.Equal("ambiguous", StateOf(PersistedInbox(store), taskId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Close_during_a_batch_aggregate_records_ambiguous_and_never_redelivers()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-close-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Batch work.", batchId, ct);
            await SealAsync(coordinator, w.Parent, batchId, ct);
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            BeforeDeliverWithCancellation = async (_, token) =>
            {
                entered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            },
        };
        restarted.RegisterGuiSession(closing);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        restarted.UnregisterGuiSession(closing);
        await WaitUntilAsync(() => BatchWakeState(store, batchId) == "ambiguous", ct);
        Assert.Empty(closing.Prompts());

        var reopened = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(reopened);
        await Task.Delay(500, ct);
        Assert.Empty(reopened.Prompts());
        Assert.Equal("ambiguous", BatchWakeState(store, batchId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Closed_owner_is_not_re_deferred_after_a_failed_recovery_claim()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-closed-owner-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var ledger = LedgerOf(restarted);
        SetCollabDirectoryWritable(store, false);
        try
        {
            var closing = NewBridge(w, w.Parent);
            paths.BlockNextDataRead(1);
            restarted.RegisterGuiSession(closing);
            Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));

            // Close the owner while the claim's save is still held. The failed save must not re-defer the closed owner.
            await Task.Run(() => restarted.UnregisterGuiSession(closing)).WaitAsync(TimeSpan.FromSeconds(5), ct);
            paths.BlockRelease.Set();

            // Keep storage failing until the pass has rolled its staged claim back; a successful save would re-drive
            // the deferred set and hide what the pass left behind.
            var staged = false;
            await WaitUntilAsync(
                () =>
                {
                    lock (ledger.Gate)
                    {
                        var state = ledger.Inbox
                            .First(e => string.Equals(e.TaskId, taskId, StringComparison.Ordinal)).State;
                        if (string.Equals(state, "dispatching", StringComparison.Ordinal)) staged = true;
                        return staged && string.Equals(state, "recorded", StringComparison.Ordinal);
                    }
                },
                ct);
            await Task.Delay(100, ct);

            // The outer pass itself must not retain the closed owner. A retained owner would be re-driven by the
            // next unrelated persistence recovery.
            Assert.Empty(DeferredRecoveryItems(restarted));
        }
        finally
        {
            SetCollabDirectoryWritable(store, true);
        }

        Assert.Equal("recorded", StateOf(PersistedInbox(store), taskId) ?? "recorded");
        Assert.True(ledger.Flush());
        var flushDeadline = Environment.TickCount64 + 5000;
        while (DeferredRecoveryItems(restarted).Count > 0 && Environment.TickCount64 < flushDeadline)
        {
            await Task.Delay(25, ct);
        }
        Assert.Empty(DeferredRecoveryItems(restarted));
    }

    [AvaloniaFact, FreshApp]
    public async Task Concurrent_successful_save_after_a_failed_claim_redrives_the_deferred_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-recovery-race-store-").FullName);
        var store = new CollabStateStore(paths);

        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First work.", batchId: null, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second work.", batchId: null, ct);
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new RecordingBridge(w.Parent.Id, w.Parent.AgentId ?? "", w.Parent.Title, w.Directory)
        {
            BeforeDeliver = _ =>
            {
                reached.TrySetResult(true);
                return release.Task;
            },
        };

        // The first claim's save fails; the second claim's save succeeds while the recovery pass is still running.
        paths.FailNextDataRead = 1;
        restarted.RegisterGuiSession(parent);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        release.SetResult(true);

        await WaitUntilAsync(() => parent.Prompts().Count == 2, ct);
        await WaitUntilAsync(
            () => PersistedInbox(store).All(e => e!["state"]!.GetValue<string>() == "delivered"),
            ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Non_string_report_payload_does_not_break_restore()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-bad-payload-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        string deliveryId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            deliveryId = delegated["delivery_id"]!.GetValue<string>();
        }

        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var inbox = document["inbox"]!.AsArray();
        var nextSeq = (document["event_seq"]?.GetValue<long>() ?? 0) + 1;
        inbox.Add(new JsonObject
        {
            ["event_id"] = "malformed_outcome",
            ["seq"] = nextSeq,
            ["owner"] = w.Parent.Id,
            ["actor"] = w.Workers[0].Id,
            ["tool"] = "reply_thread",
            ["kind"] = "report",
            ["task_id"] = taskId,
            ["delivery_id"] = deliveryId,
            ["state"] = "recorded",
            ["payload"] = """{"outcome": 7}""",
        });
        inbox.Add(new JsonObject
        {
            ["event_id"] = "malformed_status",
            ["seq"] = nextSeq + 1,
            ["owner"] = w.Parent.Id,
            ["actor"] = w.Workers[0].Id,
            ["tool"] = "reply_thread",
            ["kind"] = "report",
            ["task_id"] = taskId,
            ["delivery_id"] = deliveryId,
            ["state"] = "recorded",
            ["payload"] = """{"status": {"value": "agreed"}, "delivery": 3}""",
        });
        document["event_seq"] = nextSeq + 1;
        File.WriteAllText(store.FilePath, document.ToJsonString());

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var read = Body(await AwaitFromZeroAsync(restarted, w.Parent, taskId, ct));
        Assert.Contains(read["events"]!.AsArray(), e => e!["kind"]!.GetValue<string>() == "task_interrupted");
    }

    /// <summary>
    /// Rewrites a completed batch member report into the state left by a crash after its durable receipt was saved and
    /// before any projection or settlement was persisted: the task is running, the thread has no report message, and
    /// the owning batch is still sealed and untriggered.
    /// </summary>
    private static void RevertReportToCrashBeforeProjection(
        CollabStateStore store,
        string idempotencyKey,
        string taskId,
        string threadId,
        string workerId)
    {
        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var keyed = document["idempotency"]!.AsArray().Single(i =>
            i!["tool"]!.GetValue<string>() == "reply_thread"
            && i["key"]!.GetValue<string>() == idempotencyKey);
        var eventId = keyed!["event_id"]!.GetValue<string>();
        var reportEvent = document["inbox"]!.AsArray()
            .Single(e => e!["event_id"]!.GetValue<string>() == eventId)!.AsObject();
        reportEvent["state"] = "recorded";
        var payload = JsonNode.Parse(reportEvent["payload"]!.GetValue<string>())!.AsObject();
        var messageId = payload["message_id"]?.GetValue<string>();
        payload.Remove("delivery");
        payload.Remove("local_publication");
        payload.Remove("delivery_error");
        reportEvent["payload"] = payload.ToJsonString();

        var task = document["tasks"]!.AsArray()
            .Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
        task["status"] = "Running";
        task["activity"] = null;
        task["result"] = null;
        task["reported_summary"] = null;
        task["result_delivery_id"] = null;
        task["outcome"] = null;
        task["exit_reason"] = null;
        task["completed"] = null;

        var thread = document["threads"]!.AsArray()
            .Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!.AsObject();
        var messages = thread["messages"]!.AsArray();
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i]!;
            var fromReporter = message["from"]?.GetValue<string>() == workerId;
            var isReport = messageId is not null && message["id"]?.GetValue<string>() == messageId;
            if (fromReporter || isReport) messages.RemoveAt(i);
        }
        thread["status"] = "active";

        var batch = document["batches"]?.AsArray()
            .SingleOrDefault(b => b!["members"]!.AsArray().Any(m => m!["task_id"]?.GetValue<string>() == taskId));
        if (batch is not null)
        {
            var batchObject = batch.AsObject();
            batchObject["state"] = "sealed";
            batchObject["triggered"] = false;
            batchObject["triggered_reason"] = null;
            batchObject["settled"] = null;
            batchObject["wake_delivery_id"] = null;
            batchObject["wake_delivery_state"] = null;
            foreach (var member in batchObject["members"]!.AsArray())
            {
                member!["reported"] = false;
                member["tentative_reported"] = false;
                member["report_status"] = null;
                member["report_text"] = null;
                member["reported_at"] = null;
            }
        }

        File.WriteAllText(store.FilePath, document.ToJsonString());
    }

    /// <summary>
    /// Replaces a thread's retained tail with 40 unrelated messages whose rounds are all newer than a replay's reserved
    /// round, so the report message has provably aged out of the persisted window.
    /// </summary>
    private static void ReplaceThreadWithAgedOutTail(
        CollabStateStore store,
        string threadId,
        string parentId,
        string workerId)
    {
        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var thread = document["threads"]!.AsArray()
            .Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!.AsObject();
        var messages = new JsonArray();
        for (var i = 0; i < 40; i++)
        {
            messages.Add(new JsonObject
            {
                ["id"] = $"aged_{i}",
                ["from"] = parentId,
                ["from_label"] = "Parent",
                ["to"] = workerId,
                ["text"] = $"Unrelated message {i}.",
                ["status"] = "continue",
                ["round"] = 10 + i,
                ["at"] = DateTimeOffset.UtcNow,
            });
        }
        thread["messages"] = messages;
        thread["hops"] = 49;
        File.WriteAllText(store.FilePath, document.ToJsonString());
    }

    [AvaloniaFact, FreshApp]
    public async Task Replay_before_reconnect_settles_a_sealed_batch_whose_only_member_was_fully_recovered()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-replay-batch-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string taskId;
        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Only half.", batchId, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            threadId = delegated["thread_id"]!.GetValue<string>();
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "recovered-final");
        }

        RevertReportToCrashBeforeProjection(store, "recovered-final", taskId, threadId, w.Workers[0].Id);

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();

        // The worker retries its durable receipt before the parent reconnects. The replay restores the member and task
        // but dispatches nothing itself, so the batch is ready yet still untriggered when the parent arrives.
        var replay = await ReportAsync(restarted, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "recovered-final");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());

        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("1/1 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("Recovered final result.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Seal_retry_before_replay_keeps_the_batch_sealed_until_the_durable_final_is_projected()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-seal-before-replay-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string taskId;
        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Only half.", batchId, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            threadId = delegated["thread_id"]!.GetValue<string>();
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "recovered-final");
        }

        RevertReportToCrashBeforeProjection(store, "recovered-final", taskId, threadId, w.Workers[0].Id);

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);

        // Retrying the seal before the receipt is replayed must not settle the batch with the restart cancellation as
        // the member's result; it stays sealed until the durable terminal report is projected.
        var earlySeal = await SealResultAsync(restarted, w.Parent, batchId, ct);
        Assert.False(earlySeal["triggered"]!.GetValue<bool>());
        Assert.Equal("sealed", earlySeal["state"]!.GetValue<string>());
        await Task.Delay(300, ct);
        Assert.Empty(parent.Prompts());

        var replay = await ReportAsync(restarted, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "recovered-final");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());

        var settled = await SealResultAsync(restarted, w.Parent, batchId, ct);
        Assert.True(settled["triggered"]!.GetValue<bool>());
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.Contains("1/1 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("Recovered final result.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Aged_out_retained_history_does_not_hide_a_replay_that_restores_an_interrupted_member()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-aged-out-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string taskId;
        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Only half.", batchId, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            threadId = delegated["thread_id"]!.GetValue<string>();
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "recovered-final");
        }

        RevertReportToCrashBeforeProjection(store, "recovered-final", taskId, threadId, w.Workers[0].Id);
        ReplaceThreadWithAgedOutTail(store, threadId, w.Parent.Id, w.Workers[0].Id);

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();

        // The report's round is older than every retained message, which used to look like an already projected
        // replay. The interrupted task still needs its recovered result and member state.
        var replay = await ReportAsync(restarted, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "recovered-final");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());

        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("1/1 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("Recovered final result.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Failed_claim_save_racing_a_replacement_bridge_hands_recovery_to_the_replacement()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-replacement-race-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
        }

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var ledger = LedgerOf(restarted);
        var first = NewBridge(w, w.Parent);
        var replacement = NewBridge(w, w.Parent);

        // The real outer recovery pass holds its claim save in flight while the replacement takes ownership. The save
        // then fails, so the pass must hand the wake to the live replacement instead of keeping the replaced owner.
        paths.BlockNextDataRead(1);
        SetCollabDirectoryWritable(store, false);
        try
        {
            restarted.RegisterGuiSession(first);
            Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
            restarted.RegisterGuiSession(replacement);
            paths.BlockRelease.Set();
            await WaitUntilAsync(
                () =>
                {
                    lock (ledger.Gate)
                    {
                        return ledger.Inbox.Any(e =>
                            string.Equals(e.TaskId, taskId, StringComparison.Ordinal)
                            && string.Equals(e.State, "recorded", StringComparison.Ordinal));
                    }
                },
                ct);
        }
        finally
        {
            SetCollabDirectoryWritable(store, true);
        }

        // A successful save after the failure re-drives the deferred work for the session that owns the item now.
        Assert.True(ledger.Flush());

        await WaitUntilAsync(() => replacement.Prompts().Count > 0, ct);
        Assert.Empty(first.Prompts());
        Assert.Contains("restarted", Assert.Single(replacement.Prompts()), StringComparison.Ordinal);
        await WaitUntilAsync(() => StateOf(PersistedInbox(store), taskId) == "delivered", ct);
        Assert.Empty(DeferredRecoveryItems(restarted));
    }

    [AvaloniaFact, FreshApp]
    public async Task Duplicate_json_property_names_stay_readable_and_replayable()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-duplicate-payload-store-").FullName);
        var store = new CollabStateStore(paths);

        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Final work.", batchId: null, ct);
            threadId = delegated["thread_id"]!.GetValue<string>();
            await ReportAsync(coordinator, w.Workers[0], threadId, "Original result.", ct, idempotencyKey: "duplicate-payload");
        }

        var document = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var keyed = document["idempotency"]!.AsArray().Single(i =>
            i!["tool"]!.GetValue<string>() == "reply_thread"
            && i["key"]!.GetValue<string>() == "duplicate-payload");
        var reportEvent = document["inbox"]!.AsArray()
            .Single(e => e!["event_id"]!.GetValue<string>() == keyed!["event_id"]!.GetValue<string>())!.AsObject();
        var payload = reportEvent["payload"]!.GetValue<string>();
        reportEvent["payload"] = payload[..^1] + ",\"summary\":\"first\",\"summary\":\"last\"}";
        File.WriteAllText(store.FilePath, document.ToJsonString());

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();

        // await_events materializes and trims the payload, and a keyed retry reads its stored summary and status.
        var reread = Body(await AwaitFromZeroAsync(restarted, w.Parent, threadId, ct));
        var recovered = Assert.Single(reread["events"]!.AsArray(), e => e!["kind"]!.GetValue<string>() == "report");
        Assert.Equal("last", recovered!["payload"]!["summary"]!.GetValue<string>());

        var replay = await ReportAsync(restarted, w.Workers[0], threadId, "Retried result.", ct, idempotencyKey: "duplicate-payload");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Replay_of_a_crashed_member_settles_a_mixed_restart_batch_without_another_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-mixed-replay-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string replayedTaskId;
        string interruptedTaskId;
        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var replayed = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First half.", batchId, ct);
            var interrupted = await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second half.", batchId, ct);
            replayedTaskId = replayed["task_id"]!.GetValue<string>();
            interruptedTaskId = interrupted["task_id"]!.GetValue<string>();
            threadId = replayed["thread_id"]!.GetValue<string>();
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "member-a-final");
        }

        // Member A's terminal receipt survived the crash before its projection; member B was still running.
        RevertReportToCrashBeforeProjection(store, "member-a-final", replayedTaskId, threadId, w.Workers[0].Id);
        Assert.Equal("Running", TaskStatusOf(store, interruptedTaskId));

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);

        // The reconnect pass skips the batch: member A's final is unconfirmed and member B is interrupted.
        await Task.Delay(300, ct);
        Assert.Empty(parent.Prompts());

        // Member A's replay restores it. Member B still depends on restart recovery, so the already-connected owner
        // gets the one aggregate wake without a second reconnect or a manual seal.
        var replay = await ReportAsync(restarted, w.Workers[0], threadId, "Recovered final result.", ct, idempotencyKey: "member-a-final");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());

        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("1/2 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("Recovered final result.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Keyed_final_from_one_member_does_not_settle_a_batch_with_an_unconfirmed_member_final()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-unconfirmed-member-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string unconfirmedTaskId;
        string unconfirmedThreadId;
        string reportingTaskId;
        string reportingThreadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var unconfirmed = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First half.", batchId, ct);
            var reporting = await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second half.", batchId, ct);
            unconfirmedTaskId = unconfirmed["task_id"]!.GetValue<string>();
            unconfirmedThreadId = unconfirmed["thread_id"]!.GetValue<string>();
            reportingTaskId = reporting["task_id"]!.GetValue<string>();
            reportingThreadId = reporting["thread_id"]!.GetValue<string>();
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], unconfirmedThreadId, "First final.", ct, idempotencyKey: "member-a-final");
        }

        RevertReportToCrashBeforeProjection(store, "member-a-final", unconfirmedTaskId, unconfirmedThreadId, w.Workers[0].Id);
        // Member B ran on a paired computer, so this desktop's restart did not interrupt its turn.
        MarkTaskRemote(store, reportingTaskId);

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);

        // Member B's new keyed final restores B, but member A's different receipt is still unprojected: the batch must
        // stay sealed instead of permanently recording A as cancelled by the restart.
        await ReportAsync(restarted, w.Workers[1], reportingThreadId, "Second final.", ct, idempotencyKey: "member-b-final");

        var ledger = LedgerOf(restarted);
        lock (ledger.Gate)
        {
            var batch = ledger.FindBatch(batchId)!;
            Assert.False(batch.Triggered);
            Assert.Equal(CollabBatchState.Sealed, batch.State);
        }
        await Task.Delay(300, ct);
        Assert.Empty(parent.Prompts());

        // Member A's replay supplies its recovered final; sealing now settles with both results intact.
        var replay = await ReportAsync(restarted, w.Workers[0], unconfirmedThreadId, "First final.", ct, idempotencyKey: "member-a-final");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        var sealedResult = await SealResultAsync(restarted, w.Parent, batchId, ct);
        Assert.True(sealedResult["triggered"]!.GetValue<bool>());
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.Contains("2/2 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("First final.", prompt, StringComparison.Ordinal);
        Assert.Contains("Second final.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Aged_out_progress_replay_does_not_re_append_or_advance_an_interrupted_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(1);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-aged-out-progress-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        string threadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            var delegated = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "Long-running work.", batchId: null, ct);
            taskId = delegated["task_id"]!.GetValue<string>();
            threadId = delegated["thread_id"]!.GetValue<string>();
            await ReportAsync(coordinator, w.Workers[0], threadId, "Still working.", ct, status: "continue", idempotencyKey: "progress-1");
        }

        RevertReportToCrashBeforeProjection(store, "progress-1", taskId, threadId, w.Workers[0].Id);
        ReplaceThreadWithAgedOutTail(store, threadId, w.Parent.Id, w.Workers[0].Id);

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();

        // The aged-out progress receipt looks already projected, and the restart-interrupted task must not be used as
        // an excuse to replay it: an old hop would be appended again and the thread status rewritten.
        var replay = await ReportAsync(restarted, w.Workers[0], threadId, "Still working.", ct, status: "continue", idempotencyKey: "progress-1");
        Assert.True(replay["deduplicated"]!.GetValue<bool>());

        var thread = restarted.FindThread(threadId)!;
        Assert.Equal(40, thread.Messages.Count);
        Assert.Equal(49, thread.Hops);
        Assert.DoesNotContain(thread.Messages, m => string.Equals(m.Text, "Still working.", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task Projection_blocked_final_does_not_suppress_interruption_or_block_batch_settlement()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = CreateWorkspace(2);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-restart-projection-blocked-store-").FullName);
        var store = new CollabStateStore(paths);

        string batchId;
        string blockedTaskId;
        string blockedThreadId;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.Server.Start();
            coordinator.RegisterGuiSession(NewBridge(w, w.Parent));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[0]));
            coordinator.RegisterGuiSession(NewBridge(w, w.Workers[1]));
            batchId = await OpenBatchAsync(coordinator, w.Parent, "all", ct);
            var blocked = await DelegateAsync(coordinator, w.Parent, w.Workers[0], "First half.", batchId, ct);
            await DelegateAsync(coordinator, w.Parent, w.Workers[1], "Second half.", batchId, ct);
            blockedTaskId = blocked["task_id"]!.GetValue<string>();
            blockedThreadId = blocked["thread_id"]!.GetValue<string>();
            await SealAsync(coordinator, w.Parent, batchId, ct);
            await ReportAsync(coordinator, w.Workers[0], blockedThreadId, "Blocked final.", ct, idempotencyKey: "blocked-final");
        }

        // The receipt survives the crash, but its payload says the task projection was blocked, so no replay can ever
        // restore the member. The restart interruption is the authoritative record of how that task ended.
        RevertReportToCrashBeforeProjection(store, "blocked-final", blockedTaskId, blockedThreadId, w.Workers[0].Id);
        MarkReportProjectionBlocked(store, "blocked-final");

        using var restarted = NewCoordinator(store);
        restarted.Server.Start();
        var read = Body(await AwaitFromZeroAsync(restarted, w.Parent, blockedTaskId, ct));
        var interruptedEvent = Assert.Single(
            read["events"]!.AsArray(),
            e => e!["kind"]!.GetValue<string>() == "task_interrupted");
        Assert.Equal("recorded", interruptedEvent!["state"]!.GetValue<string>());

        var parent = NewBridge(w, w.Parent);
        restarted.RegisterGuiSession(parent);
        await WaitUntilAsync(() => parent.Prompts().Count > 0, ct);
        var prompt = Assert.Single(parent.Prompts());
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("0/2 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("cancelled", prompt, StringComparison.Ordinal);
    }
}
