using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The <c>manual</c> join policy and <c>batch_resume</c>: reports, failures and aborts stay silent, and the owner collects
/// the batch with one explicit resume. A resume is owner-scoped, needs a sealed batch, refuses batches that settle on
/// their own, and never sends a second wake after the batch has settled.
/// </summary>
public sealed class CollabBatchManualTests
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
        public bool Accept { get; set; } = true;
        public List<string> DeliveredPrompts { get; } = [];
        public TaskCompletionSource<bool> DeliveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool>? DeliveryGate { get; set; }

        public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (Accept)
            {
                DeliveryStarted.TrySetResult(true);
                if (DeliveryGate is { } gate)
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
                lock (_gate) DeliveredPrompts.Add(request.PromptText);
            }
            return Accept;
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "Summary";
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

    private static JsonObject Body(JsonObject toolResult)
    {
        var text = toolResult["content"]![0]!["text"]!.GetValue<string>();
        try
        {
            return JsonNode.Parse(text)!.AsObject();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Tool result is not a JSON object: {text}", ex);
        }
    }

    private static string Message(JsonObject result) => result["content"]![0]!["text"]!.GetValue<string>();

    private sealed record Fixture(
        Project Project,
        ProjectItem Parent,
        RecordingBridge ParentBridge,
        ProjectItem[] Workers,
        RecordingBridge[] WorkerBridges,
        CollabCoordinator Coordinator,
        CollabStateStore Store);

    private static async Task<Fixture> CreateAsync(int workerCount, CollabStateStore? store = null)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory("octopus-0c-batch-manual-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var workers = new ProjectItem[workerCount];
        var bridges = new RecordingBridge[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = $"Worker {i + 1}", Surface = AgentSurface.Gui };
            projects.AddItem(project, workers[i], activate: false);
            bridges[i] = new RecordingBridge(workers[i].Id, "codex", workers[i].Title, dir);
        }
        var effectiveStore = store ?? AppHost.Get<CollabStateStore>();
        var coordinator = store is null
            ? (CollabCoordinator)AppHost.Get<ICollabCoordinator>()
            : new CollabCoordinator(
                projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                store: store);
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        foreach (var bridge in bridges) coordinator.RegisterGuiSession(bridge);
        return new Fixture(project, parent, parentBridge, workers, bridges, coordinator, effectiveStore);
    }

    private static async Task<string> OpenManualAsync(CollabCoordinator coordinator, ProjectItem parent, CancellationToken ct)
    {
        var opened = Body(await coordinator.CallToolAsync(
            parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Manual wave", ["join_policy"] = "manual", ["wake_policy"] = "idle_only" },
            ct));
        return opened["batch_id"]!.GetValue<string>();
    }

    private static async Task<JsonObject> DelegateAsync(
        CollabCoordinator coordinator, ProjectItem parent, ProjectItem worker, string goal, string batchId, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = goal, ["batch_id"] = batchId },
            ct));

    private static async Task<JsonObject> ReportAsync(
        CollabCoordinator coordinator, ProjectItem worker, string threadId, string message, string status, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = message, ["status"] = status },
            ct));

    private static Task<JsonObject> ResumeAsync(CollabCoordinator coordinator, ProjectItem parent, string batchId, CancellationToken ct) =>
        coordinator.CallToolAsync(parent.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId, ["note"] = "Collect the wave." }, ct);

    private static void SetBatchState(CollabCoordinator coordinator, string batchId, CollabBatchState state)
    {
        var ledger = (CollabLedger)typeof(CollabCoordinator)
            .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
        lock (ledger.Gate)
        {
            ledger.SetBatchState(ledger.FindBatch(batchId)!, state);
        }
        Assert.True(ledger.Flush());
    }

    private static string BatchOperationGateKeyForTests(string callerItemId, string batchId) =>
        $"batch:{callerItemId.Length}:{callerItemId}{batchId.Length}:{batchId}";

    private static object BatchOperationGates(CollabCoordinator coordinator) =>
        typeof(CollabCoordinator)
            .GetField("_batchOperationGates", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;

    private static async Task<IDisposable> AcquireBatchOperationGateForTests(
        CollabCoordinator coordinator,
        string callerItemId,
        string batchId,
        CancellationToken ct)
    {
        var gates = BatchOperationGates(coordinator);
        var key = BatchOperationGateKeyForTests(callerItemId, batchId);
        var acquire = gates.GetType().GetMethod("AcquireAsync", BindingFlags.Instance | BindingFlags.Public)!;
        return await ((Task<IDisposable>)acquire.Invoke(gates, [key, ct])!).WaitAsync(ct);
    }

    private static int BatchOperationGateReferenceCount(CollabCoordinator coordinator, string callerItemId, string batchId)
    {
        var gates = BatchOperationGates(coordinator);
        var entries = (System.Collections.IDictionary)gates
            .GetType()
            .GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(gates)!;
        var key = BatchOperationGateKeyForTests(callerItemId, batchId);
        if (!entries.Contains(key)) return 0;
        var entry = entries[key]!;
        return (int)entry.GetType().GetField("References", BindingFlags.Instance | BindingFlags.Public)!.GetValue(entry)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10, ct);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task A_manual_batch_stays_silent_until_one_resume_collects_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(3);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            tasks.Add(await DelegateAsync(f.Coordinator, f.Parent, worker, "Manual part.", batchId, ct));
        }
        var sealedResult = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());
        Assert.False(sealedResult["triggered"]!.GetValue<bool>());

        await ReportAsync(f.Coordinator, f.Workers[0], tasks[0]["thread_id"]!.GetValue<string>(), "One.", "agreed", ct);
        await ReportAsync(f.Coordinator, f.Workers[1], tasks[1]["thread_id"]!.GetValue<string>(), "Two.", "continue", ct);
        await ReportAsync(f.Coordinator, f.Workers[2], tasks[2]["thread_id"]!.GetValue<string>(), "Three.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var resumed = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal("settled", resumed["state"]!.GetValue<string>());
        Assert.Equal("delivered", resumed["delivery"]!.GetValue<string>());
        Assert.Equal("delivered", resumed["wake_delivery_state"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Note: Collect the wave.", prompt, StringComparison.Ordinal);
        Assert.Contains("One.", prompt, StringComparison.Ordinal);
        Assert.Contains("Two.", prompt, StringComparison.Ordinal);
        Assert.Contains("Three.", prompt, StringComparison.Ordinal);

        var again = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(again["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", again["delivery"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_manual_batch_collects_failed_members_without_an_earlier_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will fail.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will finish.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, "Process exited unexpectedly.", failed: true);
        await Task.Delay(120, ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var resumed = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal(1, resumed["failed_count"]!.GetValue<int>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("failed", prompt, StringComparison.Ordinal);
        Assert.Contains("Process exited unexpectedly.", prompt, StringComparison.Ordinal);
        Assert.NotNull(first["thread_id"]);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_manual_batch_collects_cancelled_members_without_an_earlier_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Finish normally.", batchId, ct);
        var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Be cancelled.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], first["thread_id"]!.GetValue<string>(), "Finished.", "agreed", ct);
        var cancelled = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "cancel_task",
            new JsonObject { ["task_id"] = second["task_id"]!.GetValue<string>(), ["reason"] = "No longer needed." },
            ct));
        Assert.Equal("cancelled", cancelled["status"]!.GetValue<string>());
        await Task.Delay(120, ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var resumed = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal(1, resumed["failed_count"]!.GetValue<int>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Finished.", prompt, StringComparison.Ordinal);
        Assert.Contains("cancelled", prompt, StringComparison.Ordinal);
        Assert.Contains("No longer needed.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Overlapping_manual_resumes_do_not_report_the_non_owner_as_a_fresh_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Concurrent resume member.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        var parentDeliveryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.ParentBridge.DeliveryGate = parentDeliveryGate;
        var blocker = await AcquireBatchOperationGateForTests(f.Coordinator, f.Parent.Id, batchId, ct);
        var firstResume = ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        var secondResume = ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Task<JsonObject>? nonOwningTask = null;
        try
        {
            await WaitUntilAsync(
                () => BatchOperationGateReferenceCount(f.Coordinator, f.Parent.Id, batchId) >= 3,
                ct);
            blocker.Dispose();

            nonOwningTask = await Task.WhenAny(firstResume, secondResume);
            await f.ParentBridge.DeliveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            var nonOwningRaw = await nonOwningTask;
            var nonOwning = Body(nonOwningRaw);
            Assert.True(nonOwning["deduplicated"]!.GetValue<bool>(), Message(nonOwningRaw));
            Assert.Equal("in_flight", nonOwning["delivery"]!.GetValue<string>());
            Assert.Null(nonOwning["wake_delivery_state"]);
            Assert.False(nonOwning["wake_delivered"]!.GetValue<bool>());
        }
        finally
        {
            blocker.Dispose();
            parentDeliveryGate.TrySetResult(true);
        }

        var owningTask = ReferenceEquals(nonOwningTask, firstResume) ? secondResume : firstResume;
        var owning = Body(await owningTask);
        Assert.False(owning["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", owning["delivery"]!.GetValue<string>());
        Assert.Equal("delivered", owning["wake_delivery_state"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains(batchId, prompt, StringComparison.Ordinal);

        var after = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(after["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", after["delivery"]!.GetValue<string>());
        Assert.Equal("delivered", after["wake_delivery_state"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_denied_manual_wake_is_reported_as_failed_on_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Only member.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        f.ParentBridge.Accept = false;
        var first = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.Equal("failed", first["delivery"]!.GetValue<string>());
        Assert.False(first["wake_delivered"]!.GetValue<bool>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        f.ParentBridge.Accept = true;
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Finished after the denial.", "agreed", ct);
        var retry = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(retry["deduplicated"]!.GetValue<bool>());
        Assert.Equal("failed", retry["delivery"]!.GetValue<string>());
        Assert.False(retry["wake_delivered"]!.GetValue<bool>());
        Assert.Equal(1, retry["settled_count"]!.GetValue<int>());
        Assert.DoesNotContain("sent earlier", retry["note"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Resume_requires_ownership_valid_input_and_a_sealed_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var stranger = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Stranger", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(f.Project, stranger, activate: false);
        f.Coordinator.RegisterGuiSession(new RecordingBridge(stranger.Id, "claude", stranger.Title, f.Project.Path));

        var foreign = await f.Coordinator.CallToolAsync(stranger.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId }, ct);
        var unknown = await f.Coordinator.CallToolAsync(stranger.Id, "batch_resume", new JsonObject { ["batch_id"] = "batch_999_none" }, ct);
        Assert.True(foreign["isError"]!.GetValue<bool>());
        Assert.Equal(
            Message(foreign).Replace(batchId, "<id>", StringComparison.Ordinal),
            Message(unknown).Replace("batch_999_none", "<id>", StringComparison.Ordinal));

        var malformedId = await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_resume", new JsonObject { ["batch_id"] = 7 }, ct);
        Assert.True(malformedId["isError"]!.GetValue<bool>());
        Assert.Contains("batch_id", Message(malformedId), StringComparison.Ordinal);
        var malformedNote = await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId, ["note"] = 7 }, ct);
        Assert.True(malformedNote["isError"]!.GetValue<bool>());
        Assert.Contains("note", Message(malformedNote), StringComparison.Ordinal);

        var open = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(open["isError"]!.GetValue<bool>());
        Assert.Contains("seal", Message(open), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Only member.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        var owned = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(owned["triggered"]!.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Resume_refuses_a_batch_that_settles_on_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var opened = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["wake_policy"] = "idle_only" },
            ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Automatic.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        var resumed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(resumed["isError"]!.GetValue<bool>());
        Assert.Contains("automatically", Message(resumed), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("all")]
    [InlineData("any")]
    [InlineData("milestone")]
    public async Task Resume_refuses_an_automatically_settled_batch_after_settlement_without_extra_wake(string joinPolicy)
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var openArgs = new JsonObject { ["join_policy"] = joinPolicy, ["wake_policy"] = "idle_only" };
        if (joinPolicy == "milestone") openArgs["milestone_count"] = 1;
        var opened = Body(await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_open", openArgs, ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Auto settle.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Done automatically.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var resumed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(resumed["isError"]?.GetValue<bool>() ?? false, Message(resumed));
        Assert.Contains("automatically", Message(resumed), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(joinPolicy, Message(resumed), StringComparison.Ordinal);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var stranger = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Stranger", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(f.Project, stranger, activate: false);
        f.Coordinator.RegisterGuiSession(new RecordingBridge(stranger.Id, "claude", stranger.Title, f.Project.Path));
        var foreign = await f.Coordinator.CallToolAsync(stranger.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId }, ct);
        Assert.True(foreign["isError"]?.GetValue<bool>() ?? false, Message(foreign));
        Assert.Contains("Unknown batch", Message(foreign), StringComparison.Ordinal);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_formerly_paused_automatic_batch_refuses_resume_retry_once_unpaused_or_settled()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;

        // Case 1: unpaused while still running, then settles later.
        var openedRunning = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["wake_policy"] = "idle_only" },
            ct));
        var runningBatchId = openedRunning["batch_id"]!.GetValue<string>();
        var member = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Paused then resumed.", runningBatchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = runningBatchId }, ct);
        SetBatchState(f.Coordinator, runningBatchId, CollabBatchState.Paused);

        var unpaused = Body(await ResumeAsync(f.Coordinator, f.Parent, runningBatchId, ct));
        Assert.Equal("sealed", unpaused["state"]!.GetValue<string>());
        Assert.Equal("still_running", unpaused["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var retryWhileSealed = await ResumeAsync(f.Coordinator, f.Parent, runningBatchId, ct);
        Assert.True(retryWhileSealed["isError"]?.GetValue<bool>() ?? false, Message(retryWhileSealed));
        Assert.Contains("automatically", Message(retryWhileSealed), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(f.Coordinator, f.Workers[0], member["thread_id"]!.GetValue<string>(), "Finished after unpause.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var retryAfterSettled = await ResumeAsync(f.Coordinator, f.Parent, runningBatchId, ct);
        Assert.True(retryAfterSettled["isError"]?.GetValue<bool>() ?? false, Message(retryAfterSettled));
        Assert.Contains("automatically", Message(retryAfterSettled), StringComparison.OrdinalIgnoreCase);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        // Case 2: member already finished while paused; first resume unpauses and settles once, retry refuses with no extra wake.
        var openedReady = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["wake_policy"] = "idle_only" },
            ct));
        var readyBatchId = openedReady["batch_id"]!.GetValue<string>();
        var readyMember = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Finish while paused.", readyBatchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = readyBatchId }, ct);
        SetBatchState(f.Coordinator, readyBatchId, CollabBatchState.Paused);
        await ReportAsync(f.Coordinator, f.Workers[1], readyMember["thread_id"]!.GetValue<string>(), "Done while paused.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var settledByResume = Body(await ResumeAsync(f.Coordinator, f.Parent, readyBatchId, ct));
        Assert.True(settledByResume["triggered"]!.GetValue<bool>());
        Assert.Equal("settled", settledByResume["state"]!.GetValue<string>());
        Assert.Equal("delivered", settledByResume["delivery"]!.GetValue<string>());
        Assert.False(settledByResume["deduplicated"]!.GetValue<bool>());
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);

        var retryReady = await ResumeAsync(f.Coordinator, f.Parent, readyBatchId, ct);
        Assert.True(retryReady["isError"]?.GetValue<bool>() ?? false, Message(retryReady));
        Assert.Contains("automatically", Message(retryReady), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_paused_automatic_batch_resume_reevaluates_without_forcing_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var opened = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["wake_policy"] = "idle_only" },
            ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First paused member.", batchId, ct);
        var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Second paused member.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        SetBatchState(f.Coordinator, batchId, CollabBatchState.Paused);

        var resumed = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.False(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal("sealed", resumed["state"]!.GetValue<string>());
        Assert.Equal("still_running", resumed["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(f.Coordinator, f.Workers[0], first["thread_id"]!.GetValue<string>(), "First done.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        await ReportAsync(f.Coordinator, f.Workers[1], second["thread_id"]!.GetValue<string>(), "Second done.", "agreed", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("First done.", prompt, StringComparison.Ordinal);
        Assert.Contains("Second done.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_manual_resume_that_cannot_save_is_honest_and_retries_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-manual-outage-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Survive storage.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        var realData = paths.DataDirectory;
        var blocked = Path.Combine(realData, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;

        var failed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(failed["isError"]!.GetValue<bool>());
        Assert.Contains("could not be saved", Message(failed), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        paths.DataDirectory = realData;
        var retried = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(retried["triggered"]!.GetValue<bool>());
        Assert.Equal("delivered", retried["delivery"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var again = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(again["deduplicated"]!.GetValue<bool>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_manual_batch_resumed_after_restart_sends_one_wake_and_no_replay()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-manual-restart-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Survive.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Before restart.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        f.Coordinator.Dispose();

        var reopened = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        reopened.Server.Start();
        using var _ = reopened;
        var fresh = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopened.RegisterGuiSession(fresh);

        var resumed = Body(await ResumeAsync(reopened, f.Parent, batchId, ct));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal("delivered", resumed["delivery"]!.GetValue<string>());
        var prompt = Assert.Single(fresh.DeliveredPrompts);
        Assert.Contains("Before restart.", prompt, StringComparison.Ordinal);

        var again = Body(await ResumeAsync(reopened, f.Parent, batchId, ct));
        Assert.True(again["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", again["delivery"]!.GetValue<string>());
        Assert.Single(fresh.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_long_lived_manual_batch_retains_its_first_wake_receipt_past_200_newer_finished_batches_and_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-manual-retention-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Long-lived manual work.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Long-lived result.", "agreed", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var ledger = (CollabLedger)typeof(CollabCoordinator)
            .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(f.Coordinator)!;
        lock (ledger.Gate)
        {
            var oldCreatedAt = ledger.FindBatch(batchId)!.CreatedAt;
            for (var i = 0; i < 200; i++)
            {
                var createdAt = oldCreatedAt.AddTicks((i + 1) * 10);
                var newer = new CollabBatchRecord
                {
                    BatchId = $"batch_newer_{i:D3}",
                    CallerItemId = f.Parent.Id,
                    Title = $"Newer finished {i}",
                    JoinPolicy = CollabBatchJoinPolicy.All,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                    CreatedAt = createdAt,
                };
                ledger.AddBatch(newer);
                ledger.SealBatch(newer, 1);
                ledger.MarkBatchTriggered(newer, "all_members_settled");
                newer.SettledAt = createdAt;
                newer.WakeDeliveryId = $"bwake_newer_{i:D3}";
                newer.WakeDeliveryState = "delivered";
            }
        }
        Assert.True(ledger.Flush());
        await Task.Delay(15, ct);

        var resumed = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal("settled", resumed["state"]!.GetValue<string>());
        Assert.Equal("delivered", resumed["delivery"]!.GetValue<string>());
        Assert.Equal("delivered", resumed["wake_delivery_state"]!.GetValue<string>());
        var wakeDeliveryId = resumed["wake_delivery"]!.GetValue<string>();
        Assert.StartsWith("bwake_", wakeDeliveryId, StringComparison.Ordinal);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Long-lived result.", prompt, StringComparison.Ordinal);
        f.Coordinator.Dispose();

        using (var restoredLedger = new CollabLedger(store))
        {
            restoredLedger.Restore();
            Assert.Equal(200, restoredLedger.Batches.Values.Count(b => b.IsFinished));
            var saved = restoredLedger.FindBatch(batchId);
            Assert.NotNull(saved);
            Assert.True(saved.Triggered);
            Assert.Equal(CollabBatchState.Settled, saved.State);
            Assert.Equal(wakeDeliveryId, saved.WakeDeliveryId);
            Assert.Equal("delivered", saved.WakeDeliveryState);
            Assert.Null(restoredLedger.FindBatch("batch_newer_000"));
        }

        var reopened = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        reopened.Server.Start();
        using var _ = reopened;
        var fresh = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopened.RegisterGuiSession(fresh);

        var replayRaw = await ResumeAsync(reopened, f.Parent, batchId, ct);
        Assert.False(replayRaw["isError"]?.GetValue<bool>() ?? false, Message(replayRaw));
        var replay = Body(replayRaw);
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("settled", replay["state"]!.GetValue<string>());
        Assert.Equal(wakeDeliveryId, replay["wake_delivery"]!.GetValue<string>());
        Assert.Equal("delivered", replay["wake_delivery_state"]!.GetValue<string>());
        Assert.Equal("delivered", replay["delivery"]!.GetValue<string>());
        Assert.Empty(fresh.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_long_lived_manual_batch_handles_flush_failure_truthfully_with_200_newer_finished_batches()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-manual-retention-outage-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        var batchId = await OpenManualAsync(f.Coordinator, f.Parent, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Outage retention work.", batchId, ct);
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Outage result.", "agreed", ct);

        var ledger = (CollabLedger)typeof(CollabCoordinator)
            .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(f.Coordinator)!;
        lock (ledger.Gate)
        {
            var oldCreatedAt = ledger.FindBatch(batchId)!.CreatedAt;
            for (var i = 0; i < 200; i++)
            {
                var createdAt = oldCreatedAt.AddTicks((i + 1) * 10);
                var newer = new CollabBatchRecord
                {
                    BatchId = $"batch_outage_newer_{i:D3}",
                    CallerItemId = f.Parent.Id,
                    Title = $"Newer {i}",
                    JoinPolicy = CollabBatchJoinPolicy.All,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                    CreatedAt = createdAt,
                };
                ledger.AddBatch(newer);
                ledger.SealBatch(newer, 1);
                ledger.MarkBatchTriggered(newer, "all_members_settled");
                newer.SettledAt = createdAt;
            }
        }
        Assert.True(ledger.Flush());

        var realData = paths.DataDirectory;
        var blocked = Path.Combine(realData, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;

        var failed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(failed["isError"]?.GetValue<bool>() ?? false, Message(failed));
        Assert.Contains("could not be saved", Message(failed), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        paths.DataDirectory = realData;
        var retried = Body(await ResumeAsync(f.Coordinator, f.Parent, batchId, ct));
        Assert.True(retried["triggered"]!.GetValue<bool>());
        Assert.Equal("delivered", retried["delivery"]!.GetValue<string>());
        var wakeDeliveryId = retried["wake_delivery"]!.GetValue<string>();
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        f.Coordinator.Dispose();

        var reopened = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        reopened.Server.Start();
        using var _ = reopened;
        var fresh = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopened.RegisterGuiSession(fresh);

        var replay = Body(await ResumeAsync(reopened, f.Parent, batchId, ct));
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(wakeDeliveryId, replay["wake_delivery"]!.GetValue<string>());
        Assert.Equal("delivered", replay["wake_delivery_state"]!.GetValue<string>());
        Assert.Empty(fresh.DeliveredPrompts);
    }
}
