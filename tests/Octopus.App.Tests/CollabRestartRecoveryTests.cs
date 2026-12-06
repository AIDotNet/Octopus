using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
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

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (request.ShouldCommit is not null && !request.ShouldCommit()) return Task.FromResult(false);
            lock (_gate) _prompts.Add(request.PromptText);
            return Task.FromResult(true);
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
        public string DataDirectory { get; set; } = Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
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

    private static async Task<JsonObject> ReportAsync(
        CollabCoordinator coordinator,
        ProjectItem worker,
        string threadId,
        string message,
        CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = message,
                ["status"] = "agreed",
            },
            ct));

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

    private static JsonArray PersistedInbox(CollabStateStore store) =>
        JsonNode.Parse(File.ReadAllText(store.FilePath))!["inbox"]!.AsArray();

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
            await ReportAsync(coordinator, w.Workers[0], first["thread_id"]!.GetValue<string>(), "Early result.", ct);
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
}
