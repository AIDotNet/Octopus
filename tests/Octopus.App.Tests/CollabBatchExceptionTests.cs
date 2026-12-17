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
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Independently configured exception rules on an opt-in batch. The default is record-only; only an explicit
/// wake_immediately, pause_for_human or fail_fast_cancel_batch rule changes the ordinary batch wake. Facts come only
/// from supported producers: blocked explicit reports, bubbled approvals, and classified session/turn aborts.
/// </summary>
public sealed class CollabBatchExceptionTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();
        private int _activeCancelCount;

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public bool ThrowOnBatchNotice { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public int ActiveCancelCount => Volatile.Read(ref _activeCancelCount);

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (ThrowOnBatchNotice && request.PromptText.StartsWith("[octopus batch", StringComparison.Ordinal))
            {
                throw new System.IO.IOException("fixture batch notice failed");
            }
            lock (_gate) DeliveredPrompts.Add(request.PromptText);
            return Task.FromResult(true);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public Task CancelActiveTurnAsync()
        {
            Interlocked.Increment(ref _activeCancelCount);
            return Task.CompletedTask;
        }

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
        var dir = Directory.CreateTempSubdirectory("octopus-batch-exception-").FullName;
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
                activity: AppHost.Get<IItemActivityService>(),
                terminalSessions: AppHost.Get<TerminalSessionRegistry>(),
                store: store);
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        foreach (var bridge in bridges) coordinator.RegisterGuiSession(bridge);
        return new Fixture(project, parent, parentBridge, workers, bridges, coordinator, effectiveStore);
    }

    private static async Task<string> OpenAsync(
        CollabCoordinator coordinator,
        ProjectItem parent,
        string joinPolicy,
        JsonObject? rules,
        CancellationToken ct)
    {
        var args = new JsonObject { ["title"] = "Policy wave", ["join_policy"] = joinPolicy, ["wake_policy"] = "idle_only" };
        if (rules is not null) args["exceptional_rules"] = rules;
        var opened = Body(await coordinator.CallToolAsync(parent.Id, "batch_open", args, ct));
        return opened["batch_id"]!.GetValue<string>();
    }

    private static async Task<JsonObject> DelegateAsync(
        CollabCoordinator coordinator, ProjectItem parent, ProjectItem worker, string goal, string batchId, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = goal, ["batch_id"] = batchId },
            ct));

    private static async Task<JsonObject> SealAsync(CollabCoordinator coordinator, ProjectItem parent, string batchId, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));

    private static async Task<JsonObject> ReportAsync(
        CollabCoordinator coordinator, ProjectItem worker, string threadId, string message, string status, CancellationToken ct, string? idempotencyKey = null)
    {
        var args = new JsonObject { ["thread_id"] = threadId, ["message"] = message, ["status"] = status };
        if (idempotencyKey is not null) args["idempotency_key"] = idempotencyKey;
        return Body(await coordinator.CallToolAsync(worker.Id, "reply_thread", args, ct));
    }

    private static async Task<JsonObject> ResumeAsync(CollabCoordinator coordinator, ProjectItem parent, string batchId, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(parent.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId }, ct));

    private static JsonObject? ReadPersistedBatchJson(CollabStateStore store, string batchId)
    {
        var read = store.Load();
        if (read.Status != CollabStateReadStatus.Present || string.IsNullOrWhiteSpace(read.Text)) return null;
        if (JsonNode.Parse(read.Text) is not JsonObject doc || doc["batches"] is not JsonArray batches) return null;
        foreach (var node in batches)
        {
            if (node is JsonObject obj && string.Equals(obj["batch_id"]?.GetValue<string>(), batchId, StringComparison.Ordinal))
            {
                return obj;
            }
        }
        return null;
    }

    private static IReadOnlyList<string> ReadPersistedExceptionalEvents(CollabStateStore store, string batchId)
    {
        var batch = ReadPersistedBatchJson(store, batchId);
        if (batch?["exceptional_events"] is not JsonArray events) return [];
        return [.. events.Select(e => e?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s))!];
    }

    private static CollabBatchRecord? ReadBatch(CollabStateStore store, string batchId)
    {
        // Copy persisted JSON to a disposable store so Restore()+Dispose() never mutates the live store file.
        var read = store.Load();
        if (read.Status != CollabStateReadStatus.Present || string.IsNullOrWhiteSpace(read.Text)) return null;
        using var copyPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-exception-read-").FullName);
        var copyStore = new CollabStateStore(copyPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(copyStore.FilePath)!);
        File.WriteAllText(copyStore.FilePath, read.Text);
        using var ledger = new CollabLedger(copyStore);
        ledger.Restore();
        return ledger.FindBatch(batchId);
    }

    private static CollabBubbledApproval Approval(ProjectItem parent, ProjectItem worker, string id = "approval-1", string tool = "Run a command") =>
        new(id, parent.Id, worker.Id, "codex", worker.Title, tool, "rm -rf build", null, _ => { });

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 160 && !condition(); i++) await Task.Delay(25, ct);
        Assert.True(condition(), "Timed out waiting for the batch condition.");
    }

    private static ProjectItem AddTerminalParent(Project project)
    {
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "CLI Parent",
            Surface = AgentSurface.Terminal,
        };
        AppHost.Get<IProjectService>().AddItem(project, parent, activate: false);
        return parent;
    }

    private static FakeTerminalConnection StartTerminal(Project project, ProjectItem parent)
    {
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<TerminalSessionRegistry>().GetOrStart(
            parent.Id,
            AppHost.Get<IItemLaunchService>().Plan(project, parent),
            factory,
            new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            TKCode.Terminal.Core.ColorScheme.Dark,
            1000,
            out _);
        return factory.Connections[^1];
    }

    private static string TerminalText(FakeTerminalConnection connection) => string.Concat(connection.Written);

    [AvaloniaFact, FreshApp]
    public async Task A_blocked_report_notifies_immediately_when_configured_and_the_batch_still_settles_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "wake_immediately" }, ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "May fail.", batchId, ct);
        var good = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will finish.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "I am blocked.", "blocked", ct);
        var notice = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.StartsWith("[octopus batch", notice, StringComparison.Ordinal);
        Assert.Contains("error", notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("I am blocked.", notice, StringComparison.Ordinal);

        await ReportAsync(f.Coordinator, f.Workers[1], good["thread_id"]!.GetValue<string>(), "Finished.", "agreed", ct);
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);
        Assert.Contains(f.ParentBridge.DeliveredPrompts, p => p.Contains("Finished.", StringComparison.Ordinal));

        var resealed = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(resealed["triggered"]!.GetValue<bool>());
        var resumed = await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId }, ct);
        Assert.True(resumed["isError"]?.GetValue<bool>() ?? false, Message(resumed));
        Assert.Contains("automatically", Message(resumed), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task The_default_error_rule_only_records_and_the_settlement_reports_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all", rules: null, ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "May fail.", batchId, ct);
        var good = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will finish.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "I am blocked.", "blocked", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        Assert.Contains(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":error", StringComparison.Ordinal));

        await ReportAsync(f.Coordinator, f.Workers[1], good["thread_id"]!.GetValue<string>(), "Finished.", "agreed", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("I am blocked.", prompt, StringComparison.Ordinal);
        Assert.Contains("failed", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task An_approval_is_record_only_by_default_and_a_configured_wake_does_not_repeat()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var silentBatch = await OpenAsync(f.Coordinator, f.Parent, "all", rules: null, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Silent approval.", silentBatch, ct);
        await SealAsync(f.Coordinator, f.Parent, silentBatch, ct);
        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[0], "approval-default"));
        await Task.Delay(120, ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        Assert.Contains(ReadBatch(f.Store, silentBatch)!.ExceptionalEvents, e => e.EndsWith(":approval_required", StringComparison.Ordinal));

        var wakingBatch = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["approval_required"] = "wake_immediately" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Waking approval.", wakingBatch, ct);
        await SealAsync(f.Coordinator, f.Parent, wakingBatch, ct);
        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[0], "approval-wake", "Run a command"));
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        var notice = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("approval", notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Run a command", notice, StringComparison.Ordinal);

        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[0], "approval-repeat", "Edit another file"));
        await Task.Delay(120, ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Pause_for_human_holds_the_settlement_until_resume()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "pause_for_human" }, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Might fail.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Needs a human.", "blocked", ct);
        var notice = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("pause for human", notice, StringComparison.OrdinalIgnoreCase);
        var paused = ReadBatch(f.Store, batchId)!;
        Assert.True(paused.Paused);
        Assert.Equal(CollabBatchState.Sealed, paused.State);
        await Task.Delay(100, ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var resumed = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_resume", new JsonObject { ["batch_id"] = batchId, ["note"] = "Approved by the human." }, ct));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);
        Assert.Contains(f.ParentBridge.DeliveredPrompts, p => p.Contains("Approved by the human.", StringComparison.Ordinal));
        var settled = ReadBatch(f.Store, batchId)!;
        Assert.False(settled.Paused);
        Assert.Equal(CollabBatchState.Settled, settled.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_pause_before_seal_keeps_the_batch_open_for_more_members()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "pause_for_human" }, ct);
        var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First half.", batchId, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], first["thread_id"]!.GetValue<string>(), "Needs a human.", "blocked", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        var paused = ReadBatch(f.Store, batchId)!;
        Assert.True(paused.Paused);
        Assert.Equal(CollabBatchState.Open, paused.State);

        var resumed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.Equal("open", resumed["state"]!.GetValue<string>());
        Assert.False(resumed["triggered"]!.GetValue<bool>());

        var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Second half.", batchId, ct);
        var sealedResult = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.Equal(2, sealedResult["expected_count"]!.GetValue<int>());
        Assert.False(sealedResult["triggered"]!.GetValue<bool>());

        await ReportAsync(f.Coordinator, f.Workers[1], second["thread_id"]!.GetValue<string>(), "Second result.", "agreed", ct);
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);
        Assert.Contains(f.ParentBridge.DeliveredPrompts, p => p.Contains("Second result.", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_manual_fail_fast_settles_without_an_unsolicited_wake_and_resume_never_duplicates_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["error"] = "fail_fast_cancel_batch" }, ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will fail.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will be cancelled.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct);
        await WaitForAsync(() => ReadBatch(f.Store, batchId)?.Triggered == true, ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var reseal = await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(reseal["triggered"]!.GetValue<bool>());
        var resume = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(resume["deduplicated"]!.GetValue<bool>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_keyed_blocked_fail_fast_report_owns_the_single_aggregate_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "fail_fast_cancel_batch" }, ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will fail.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will be cancelled.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        const string key = "blocked-fail-fast-report";
        var first = await ReportAsync(
            f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct, key);
        Assert.Equal("delivered", first["delivery"]!.GetValue<string>());
        Assert.True(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Equal("fail_fast:error", ReadBatch(f.Store, batchId)!.TriggeredReason);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains("Broken.", prompt, StringComparison.Ordinal);

        var stored = JsonNode.Parse(File.ReadAllText(f.Store.FilePath))!.AsObject();
        var durable = Assert.Single(
            stored["inbox"]!.AsArray(),
            node => string.Equals(
                node!["event_id"]?.GetValue<string>(),
                first["event_id"]!.GetValue<string>(),
                StringComparison.Ordinal));
        Assert.Equal("delivered", durable!["state"]!.GetValue<string>());

        var replay = await ReportAsync(
            f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct, key);
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", replay["delivery"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_keyed_manual_fail_fast_report_is_silent_without_becoming_a_wake_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["error"] = "fail_fast_cancel_batch" }, ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will fail.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will be cancelled.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        const string key = "manual-fail-fast-report";
        var first = await ReportAsync(
            f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct, key);
        Assert.Equal("skipped", first["delivery"]!.GetValue<string>());
        Assert.False(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        var settled = ReadBatch(f.Store, batchId)!;
        Assert.True(settled.Triggered);
        Assert.Equal("fail_fast:error", settled.TriggeredReason);
        Assert.Equal("skipped", settled.WakeDeliveryState);

        var replay = await ReportAsync(
            f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct, key);
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal("skipped", replay["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_throwing_exception_notice_does_not_stop_the_batch_settlement()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        f.ParentBridge.ThrowOnBatchNotice = true;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "wake_immediately" }, ct);
        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will fail.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        var reported = await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct);
        Assert.Equal("delivered", reported["delivery"]!.GetValue<string>());
        var aggregate = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.StartsWith("[Octopus Collab Batch", aggregate, StringComparison.Ordinal);
        Assert.Contains("Broken.", aggregate, StringComparison.Ordinal);
        Assert.Equal(CollabBatchState.Settled, ReadBatch(f.Store, batchId)!.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_failed_second_pause_write_does_not_clear_the_durable_pause()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-pause-outage-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(2, store);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(
            f.Coordinator,
            f.Parent,
            "all",
            new JsonObject { ["error"] = "pause_for_human", ["approval_required"] = "pause_for_human" },
            ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will need review.", batchId, ct);
        var good = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will finish after review.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[1], "approval-pause"));
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        Assert.True(ReadBatch(store, batchId)!.Paused);

        var realData = paths.DataDirectory;
        var blocked = Path.Combine(realData, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;
        await ReportAsync(f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Needs a human.", "blocked", ct);
        paths.DataDirectory = realData;

        await ReportAsync(f.Coordinator, f.Workers[1], good["thread_id"]!.GetValue<string>(), "Finished.", "agreed", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var resumed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_user_stop_is_not_a_disconnect_fact()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["disconnect"] = "wake_immediately" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will be stopped.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.NotifyTurnAborted(f.Workers[0].Id, "The user stopped this session.", failed: false, kind: CollabAbortKind.UserStop);
        await Task.Delay(120, ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        Assert.Empty(ReadBatch(f.Store, batchId)!.ExceptionalEvents);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_provider_error_uses_the_error_rule_not_process_exit()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["error"] = "wake_immediately", ["process_exit"] = "record_only" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "May fail.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Provider request rejected.", failed: true, kind: CollabAbortKind.Error);
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        Assert.Contains("Provider request rejected.", Assert.Single(f.ParentBridge.DeliveredPrompts), StringComparison.Ordinal);
        Assert.Contains(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":error", StringComparison.Ordinal));
        Assert.DoesNotContain(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":process_exit", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_channel_close_uses_the_disconnect_rule()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["disconnect"] = "wake_immediately", ["process_exit"] = "record_only" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "May disconnect.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "ACP channel disconnected.", failed: true, kind: CollabAbortKind.Disconnect);
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        Assert.Contains("ACP channel disconnected.", Assert.Single(f.ParentBridge.DeliveredPrompts), StringComparison.Ordinal);
        Assert.Contains(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":disconnect", StringComparison.Ordinal));
        Assert.DoesNotContain(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":process_exit", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_standalone_reused_worker_approval_reaches_only_the_batch_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["approval_required"] = "wake_immediately" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Needs permission.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        var ownerId = f.Coordinator.FindBatchOwnerForItem(f.Workers[0].Id);
        Assert.Equal(f.Parent.Id, ownerId);
        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[0], "approval-standalone", "Read review file"));
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        Assert.Contains(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":approval_required", StringComparison.Ordinal));

        var stranger = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Stranger", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(f.Project, stranger, activate: false);
        var before = f.ParentBridge.DeliveredPrompts.Count;
        f.Coordinator.ReportChildApproval(new CollabBubbledApproval(
            "approval-foreign", stranger.Id, f.Workers[0].Id, "codex", f.Workers[0].Title, "Foreign tool", null, null, _ => { }));
        await Task.Delay(120, ct);
        Assert.Equal(before, f.ParentBridge.DeliveredPrompts.Count);
        Assert.DoesNotContain(ReadBatch(f.Store, batchId)!.ExceptionalEvents, e => e.EndsWith(":approval_required:foreign", StringComparison.Ordinal));
    }

    [AvaloniaFact, FreshApp]
    public async Task Fail_fast_cancels_the_remaining_members_and_settles_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(3);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "fail_fast_cancel_batch" }, ct);
        var bad = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Fails first.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Should be cancelled.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[2], "Also cancelled.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], bad["thread_id"]!.GetValue<string>(), "Broken.", "blocked", ct);
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        await WaitForAsync(() => f.WorkerBridges[1].ActiveCancelCount > 0 && f.WorkerBridges[2].ActiveCancelCount > 0, ct);
        Assert.Contains("Broken.", Assert.Single(f.ParentBridge.DeliveredPrompts), StringComparison.Ordinal);
        Assert.Equal(CollabBatchState.Settled, ReadBatch(f.Store, batchId)!.State);

        await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Process_exit_and_disconnect_have_independent_rules()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["process_exit"] = "wake_immediately", ["disconnect"] = "wake_immediately" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Will exit.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Will disconnect.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Process exited unexpectedly.", failed: true, kind: CollabAbortKind.ProcessExit);
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        f.Coordinator.NotifySessionAborted(f.Workers[1].Id, "Connection lost.", failed: false, kind: CollabAbortKind.Disconnect);
        await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 2, ct);
        Assert.Contains(f.ParentBridge.DeliveredPrompts, p => p.Contains("process exit", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(f.ParentBridge.DeliveredPrompts, p => p.Contains("disconnect", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(CollabBatchState.Sealed, ReadBatch(f.Store, batchId)!.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task Timeout_and_retries_rules_are_stored_but_have_no_producer_yet()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["timeout"] = "wake_immediately", ["retries_exhausted"] = "pause_for_human" }, ct);
        var saved = ReadBatch(f.Store, batchId)!;
        Assert.Equal(CollabBatchExceptionPolicy.WakeImmediately, saved.ExceptionalRules[CollabBatchExceptionKind.Timeout]);
        Assert.Equal(CollabBatchExceptionPolicy.PauseForHuman, saved.ExceptionalRules[CollabBatchExceptionKind.RetriesExhausted]);
        Assert.Equal(CollabBatchExceptionPolicy.RecordOnly, saved.ExceptionalRules[CollabBatchExceptionKind.Error]);

        var task = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Ordinary work.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "All good.", "agreed", ct);
        Assert.Contains("All good.", Assert.Single(f.ParentBridge.DeliveredPrompts), StringComparison.Ordinal);
        Assert.Empty(saved.ExceptionalEvents);
    }

    [AvaloniaFact, FreshApp]
    public async Task Unknown_rule_names_and_policies_are_rejected_and_unset_rules_are_record_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var unknownRule = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["exceptional_rules"] = new JsonObject { ["on_sunrise"] = "record_only" } },
            ct);
        Assert.True(unknownRule["isError"]!.GetValue<bool>());
        Assert.Contains("on_sunrise", Message(unknownRule), StringComparison.Ordinal);

        var unknownPolicy = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all", ["exceptional_rules"] = new JsonObject { ["error"] = "panic" } },
            ct);
        Assert.True(unknownPolicy["isError"]!.GetValue<bool>());
        Assert.Contains("panic", Message(unknownPolicy), StringComparison.Ordinal);

        var accepted = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject
            {
                ["join_policy"] = "manual",
                ["exceptional_rules"] = new JsonObject { ["error"] = "pause_for_human", ["disconnect"] = "record_only" },
            },
            ct));
        var saved = ReadBatch(f.Store, accepted["batch_id"]!.GetValue<string>())!;
        Assert.Equal(CollabBatchExceptionPolicy.PauseForHuman, saved.ExceptionalRules[CollabBatchExceptionKind.Error]);
        Assert.Equal(CollabBatchExceptionPolicy.RecordOnly, saved.ExceptionalRules[CollabBatchExceptionKind.ApprovalRequired]);
        Assert.Equal(CollabBatchExceptionPolicy.RecordOnly, saved.ExceptionalRules[CollabBatchExceptionKind.ProcessExit]);
    }

    [AvaloniaFact, FreshApp]
    public async Task Two_batch_members_sharing_one_session_each_record_their_own_error_fact()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["error"] = "pause_for_human" }, ct);
        var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First delegated task.", batchId, ct);
        var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second delegated task.", batchId, ct);
        Assert.NotEqual(first["thread_id"]!.GetValue<string>(), second["thread_id"]!.GetValue<string>());
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], first["thread_id"]!.GetValue<string>(), "First is blocked.", "blocked", ct);
        await ReportAsync(f.Coordinator, f.Workers[0], second["thread_id"]!.GetValue<string>(), "Second is blocked.", "blocked", ct);
        await Task.Delay(200, ct);

        Assert.Equal(2, ReadBatch(f.Store, batchId)!.ExceptionalEvents.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Two_batch_members_sharing_one_session_each_record_their_own_approval_fact()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual",
            new JsonObject { ["approval_required"] = "record_only" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First approval task.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second approval task.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[0], "approval-reused-session"));
        await WaitForAsync(() => ReadPersistedExceptionalEvents(f.Store, batchId).Count == 2, ct);

        Assert.Equal(2, ReadPersistedExceptionalEvents(f.Store, batchId)
            .Count(e => e.EndsWith(":approval_required", StringComparison.Ordinal)));
    }

    [AvaloniaFact, FreshApp]
    public async Task Approval_fail_fast_does_not_cancel_the_approval_waiting_member()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(3);
        using var _ = f.Coordinator;
        var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
            new JsonObject { ["approval_required"] = "fail_fast_cancel_batch" }, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Needs permission.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Should be cancelled.", batchId, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[2], "Also cancelled.", batchId, ct);
        await SealAsync(f.Coordinator, f.Parent, batchId, ct);

        f.Coordinator.ReportChildApproval(Approval(f.Parent, f.Workers[0], "approval-fail-fast"));
        await WaitForAsync(() => f.WorkerBridges[1].ActiveCancelCount > 0
            && f.WorkerBridges[2].ActiveCancelCount > 0
            && ReadBatch(f.Store, batchId)!.State == CollabBatchState.Settled, ct);

        Assert.Equal(0, f.WorkerBridges[0].ActiveCancelCount);
        Assert.Equal(CollabBatchState.Settled, ReadBatch(f.Store, batchId)!.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_busy_terminal_owner_receives_a_wake_exception_notice_once_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var terminalParent = AddTerminalParent(f.Project);
        var pty = StartTerminal(f.Project, terminalParent);
        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(terminalParent.Id, ItemActivity.Working);
        var batchId = await OpenAsync(f.Coordinator, terminalParent, "manual",
            new JsonObject { ["error"] = "wake_immediately" }, ct);
        var task = await DelegateAsync(f.Coordinator, terminalParent, f.Workers[0], "Will fail.", batchId, ct);
        await SealAsync(f.Coordinator, terminalParent, batchId, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Terminal owner notice.", "blocked", ct);
        await Task.Delay(150, ct);
        Assert.DoesNotContain("Terminal owner notice.", TerminalText(pty), StringComparison.Ordinal);

        activity.ReportStatus(terminalParent.Id, ItemActivity.Idle);
        await WaitForAsync(() => TerminalText(pty).Contains("Terminal owner notice.", StringComparison.Ordinal), ct);
        var firstText = TerminalText(pty);
        var firstCount = firstText.Split("Terminal owner notice.", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, firstCount);

        activity.ReportStatus(terminalParent.Id, ItemActivity.Working);
        activity.ReportStatus(terminalParent.Id, ItemActivity.Idle);
        await Task.Delay(150, ct);
        Assert.Equal(firstCount, TerminalText(pty).Split("Terminal owner notice.", StringSplitOptions.None).Length - 1);
    }

    [AvaloniaFact, FreshApp]
    public async Task The_newest_active_batch_owns_a_reused_standalone_worker_for_approval_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var newerParent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Newer Parent", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(f.Project, newerParent, activate: false);
        var newerBridge = new RecordingBridge(newerParent.Id, "claude", newerParent.Title, f.Project.Path);
        f.Coordinator.RegisterGuiSession(newerBridge);

        var olderBatch = await OpenAsync(f.Coordinator, f.Parent, "manual", rules: null, ct);
        var newerBatch = await OpenAsync(f.Coordinator, newerParent, "manual", rules: null, ct);
        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Older batch task.", olderBatch, ct);
        await DelegateAsync(f.Coordinator, newerParent, f.Workers[0], "Newer batch task.", newerBatch, ct);

        Assert.Equal(newerParent.Id, f.Coordinator.FindBatchOwnerForItem(f.Workers[0].Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_blank_exception_policy_strings_are_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;

        foreach (var blank in new[] { "", "   " })
        {
            var result = await f.Coordinator.CallToolAsync(
                f.Parent.Id,
                "batch_open",
                new JsonObject { ["join_policy"] = "all", ["exceptional_rules"] = new JsonObject { ["error"] = blank } },
                ct);
            Assert.True(result["isError"]?.GetValue<bool>() == true, result.ToJsonString());
            Assert.Contains("policy", Message(result), StringComparison.OrdinalIgnoreCase);
        }

        var omitted = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "all" },
            ct));
        var saved = ReadBatch(f.Store, omitted["batch_id"]!.GetValue<string>())!;
        Assert.Equal(CollabBatchExceptionPolicy.RecordOnly, saved.ExceptionalRules[CollabBatchExceptionKind.Error]);
    }

    [AvaloniaFact, FreshApp]
    public async Task Grouped_same_session_abort_preserves_every_member_fact_and_notice_with_one_aggregate()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1) Sealed all batch with wake_immediately: both same-session members record durable facts and deliver
        //    notices, followed by exactly one aggregate wake.
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-grouped-wake-").FullName);
            var f = await CreateAsync(1, new CollabStateStore(paths));
            using var coordinatorScope = f.Coordinator;
            var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
                new JsonObject { ["process_exit"] = "wake_immediately" }, ct);
            var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First grouped member.", batchId, ct);
            var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second grouped member.", batchId, ct);
            var firstTaskId = first["task_id"]!.GetValue<string>();
            var secondTaskId = second["task_id"]!.GetValue<string>();
            Assert.NotEqual(firstTaskId, secondTaskId);
            await SealAsync(f.Coordinator, f.Parent, batchId, ct);

            f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Worker process exited.", failed: true, kind: CollabAbortKind.ProcessExit);
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 3, ct);

            var events = ReadPersistedExceptionalEvents(f.Store, batchId);
            Assert.Contains($"{firstTaskId}:process_exit", events);
            Assert.Contains($"{secondTaskId}:process_exit", events);
            Assert.Equal(2, events.Count);
            Assert.Equal(2, f.ParentBridge.DeliveredPrompts.Count(p => p.StartsWith("[octopus batch", StringComparison.Ordinal)));
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));
        }

        // 2) Sealed all batch with default record_only: both facts recorded, 0 notices, 1 aggregate wake.
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-grouped-record-").FullName);
            var f = await CreateAsync(1, new CollabStateStore(paths));
            using var coordinatorScope = f.Coordinator;
            var batchId = await OpenAsync(f.Coordinator, f.Parent, "all", rules: null, ct);
            var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First default member.", batchId, ct);
            var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second default member.", batchId, ct);
            await SealAsync(f.Coordinator, f.Parent, batchId, ct);

            f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Worker process exited.", failed: true, kind: CollabAbortKind.ProcessExit);
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);

            var events = ReadPersistedExceptionalEvents(f.Store, batchId);
            Assert.Contains($"{first["task_id"]!.GetValue<string>()}:process_exit", events);
            Assert.Contains($"{second["task_id"]!.GetValue<string>()}:process_exit", events);
            Assert.Equal(2, events.Count);
            var aggregate = Assert.Single(f.ParentBridge.DeliveredPrompts);
            Assert.StartsWith("[Octopus Collab Batch", aggregate, StringComparison.Ordinal);
        }

        // 3) Sealed all batch with pause_for_human: both facts recorded, batch stays paused until explicit resume.
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-grouped-pause-").FullName);
            var f = await CreateAsync(1, new CollabStateStore(paths));
            using var coordinatorScope = f.Coordinator;
            var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
                new JsonObject { ["process_exit"] = "pause_for_human" }, ct);
            var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First paused member.", batchId, ct);
            var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second paused member.", batchId, ct);
            await SealAsync(f.Coordinator, f.Parent, batchId, ct);

            f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Worker process exited.", failed: true, kind: CollabAbortKind.ProcessExit);
            await WaitForAsync(() => ReadPersistedExceptionalEvents(f.Store, batchId).Count == 2, ct);
            await Task.Delay(100, ct);

            var pausedJson = ReadPersistedBatchJson(f.Store, batchId)!;
            Assert.True(pausedJson["paused"]!.GetValue<bool>());
            Assert.False(pausedJson["triggered"]!.GetValue<bool>());
            Assert.DoesNotContain(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));

            var resumed = await ResumeAsync(f.Coordinator, f.Parent, batchId, ct);
            Assert.True(resumed["triggered"]!.GetValue<bool>());
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));
        }

        // 4) Sealed manual batch with record_only: both facts recorded, 0 unsolicited wakes, not triggered.
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-grouped-manual-").FullName);
            var f = await CreateAsync(1, new CollabStateStore(paths));
            using var coordinatorScope = f.Coordinator;
            var batchId = await OpenAsync(f.Coordinator, f.Parent, "manual", rules: null, ct);
            var first = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First manual member.", batchId, ct);
            var second = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second manual member.", batchId, ct);
            await SealAsync(f.Coordinator, f.Parent, batchId, ct);

            f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Worker process exited.", failed: true, kind: CollabAbortKind.ProcessExit);
            await WaitForAsync(() => ReadPersistedExceptionalEvents(f.Store, batchId).Count == 2, ct);
            await Task.Delay(100, ct);

            Assert.False(ReadPersistedBatchJson(f.Store, batchId)!["triggered"]!.GetValue<bool>());
            Assert.Empty(f.ParentBridge.DeliveredPrompts);
        }

        // 5) Sealed all batch with fail_fast_cancel_batch + 3rd sibling: cancels sibling and sends 1 aggregate wake.
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-grouped-failfast-").FullName);
            var f = await CreateAsync(2, new CollabStateStore(paths));
            using var coordinatorScope = f.Coordinator;
            var batchId = await OpenAsync(f.Coordinator, f.Parent, "all",
                new JsonObject { ["process_exit"] = "fail_fast_cancel_batch" }, ct);
            await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First fail-fast member.", batchId, ct);
            await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Second fail-fast member.", batchId, ct);
            await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Sibling to cancel.", batchId, ct);
            await SealAsync(f.Coordinator, f.Parent, batchId, ct);

            f.Coordinator.NotifySessionAborted(f.Workers[0].Id, "Worker process exited.", failed: true, kind: CollabAbortKind.ProcessExit);
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.WorkerBridges[1].ActiveCancelCount > 0, ct);

            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));
        }
    }

    private sealed class SyntheticRemoteHost(string itemId) : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _sequence = 1;

        public bool SupportsAcpGui => true;
        public bool SupportsCollabRemote => true;
        public bool SupportsCollabStopReasons => true;
        public Task Completion => _closed.Task;
        public event Action<AcpUpdateMessage>? AcpUpdated;
        public List<(string Text, string? DeliveryId)> Prompts { get; } = [];

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AcpSnapshotMessage> AttachConversationAsync(string id, CancellationToken ct) =>
            Task.FromResult(new AcpSnapshotMessage
            {
                ItemId = itemId,
                Sequence = _sequence,
                State = AcpStates.Ready,
                Entries = [],
            });

        public Task DetachConversationAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string id, string text, CancellationToken ct) => SendPromptAsync(id, text, null, ct);

        public Task SendPromptAsync(string id, string text, string? collabDeliveryId, CancellationToken ct)
        {
            Prompts.Add((text, collabDeliveryId));
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;

        public void PushUpdate(string state, string? error = null, params AcpEntryMessage[] upserts)
        {
            AcpUpdated?.Invoke(new AcpUpdateMessage
            {
                ItemId = itemId,
                Sequence = Interlocked.Increment(ref _sequence),
                State = state,
                ErrorText = error,
                Upserts = [.. upserts],
            });
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_lifecycle_exception_kind_matches_typed_exit_reasons_without_changing_public_results()
    {
        var ct = TestContext.Current.CancellationToken;

        async Task<(TempPaths Paths, Fixture Fixture, ProjectItem RemoteWorker, SyntheticRemoteHost Host, RemoteCollabSession Remote, string BatchId, string TaskId, string ThreadId, string DeliveryId)>
            StartRemoteBatchAsync(JsonObject rules, string goal)
        {
            var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-remote-exc-").FullName);
            var f = await CreateAsync(1, new CollabStateStore(paths));
            var worker = f.Workers[0];
            f.Coordinator.UnregisterGuiSession(worker.Id);
            var host = new SyntheticRemoteHost(worker.Id);
            var remote = new RemoteCollabSession(
                host, "RemoteBox", worker.Id, "codex", worker.Title, "RemoteBox:/repo", f.Parent.Id, fresh: false, f.Coordinator, _ => { });
            f.Coordinator.RegisterGuiSession(remote);
            await remote.StartAsync(ct);

            var batchId = await OpenAsync(f.Coordinator, f.Parent, "all", rules, ct);
            var delegated = await DelegateAsync(f.Coordinator, f.Parent, worker, goal, batchId, ct);
            await SealAsync(f.Coordinator, f.Parent, batchId, ct);
            return (paths, f, worker, host, remote, batchId,
                delegated["task_id"]!.GetValue<string>(),
                delegated["thread_id"]!.GetValue<string>(),
                delegated["delivery_id"]!.GetValue<string>());
        }

        // 1) Session Error without TransportLost: public ProcessExited + process_exit batch fact (not disconnect).
        {
            var (paths, f, _, host, remote, batchId, taskId, _, _) = await StartRemoteBatchAsync(
                new JsonObject { ["process_exit"] = "wake_immediately", ["disconnect"] = "record_only" },
                "Remote process exit.");
            using var pathsScope = paths;
            using var coordinatorScope = f.Coordinator;
            using var remoteScope = remote;

            host.PushUpdate(AcpStates.Error, error: "agent process exited");
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 2, ct);

            var task = Assert.Single(f.Coordinator.GetTasksForItem(f.Parent.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabExitReasons.ProcessExited, task.ExitReason);
            Assert.Equal([$"{taskId}:process_exit"], ReadPersistedExceptionalEvents(f.Store, batchId));
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[octopus batch", StringComparison.Ordinal) && p.Contains("process-exit", StringComparison.Ordinal));
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));
        }

        // 2) Session Error with latest finished TransportLost turn: public ConnectFailed + disconnect batch fact.
        {
            var (paths, f, _, host, remote, batchId, taskId, threadId, deliveryId) = await StartRemoteBatchAsync(
                new JsonObject { ["disconnect"] = "wake_immediately", ["process_exit"] = "record_only" },
                "Remote session transport loss.");
            using var pathsScope = paths;
            using var coordinatorScope = f.Coordinator;
            using var remoteScope = remote;

            var corr = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true };
            host.PushUpdate(
                AcpStates.Error,
                error: "transport lost",
                new AcpEntryMessage { Id = "u-1", Kind = AcpEntryKinds.User, Text = "prompt", Collab = corr },
                new AcpEntryMessage { Id = "a-1", Kind = AcpEntryKinds.Assistant, Text = "partial", IsStreaming = false, StopKind = AcpStopKinds.TransportLost, Collab = corr });
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 2, ct);

            var task = Assert.Single(f.Coordinator.GetTasksForItem(f.Parent.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabExitReasons.ConnectFailed, task.ExitReason);
            Assert.Equal([$"{taskId}:disconnect"], ReadPersistedExceptionalEvents(f.Store, batchId));
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[octopus batch", StringComparison.Ordinal) && p.Contains("disconnect", StringComparison.Ordinal));
        }

        // 3) Individually processed finished TransportLost turn (session Ready): public ConnectFailed, structured
        //    result cleared, and disconnect batch fact (not error).
        {
            var (paths, f, _, host, remote, batchId, taskId, threadId, deliveryId) = await StartRemoteBatchAsync(
                new JsonObject { ["disconnect"] = "wake_immediately", ["error"] = "record_only" },
                "Remote turn transport loss.");
            using var pathsScope = paths;
            using var coordinatorScope = f.Coordinator;
            using var remoteScope = remote;

            var corr = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true };
            host.PushUpdate(
                AcpStates.Ready,
                error: null,
                new AcpEntryMessage { Id = "u-2", Kind = AcpEntryKinds.User, Text = "prompt", Collab = corr },
                new AcpEntryMessage
                {
                    Id = "a-2",
                    Kind = AcpEntryKinds.Assistant,
                    Text = "partial",
                    IsStreaming = false,
                    StopKind = AcpStopKinds.TransportLost,
                    Collab = corr,
                    StructuredResult = new AcpStructuredResultMessage { DeliveryId = deliveryId, Outcome = CollabResults.Agreed, Summary = "stale" },
                });
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 2, ct);

            var task = Assert.Single(f.Coordinator.GetTasksForItem(f.Parent.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabExitReasons.ConnectFailed, task.ExitReason);
            Assert.Null(task.Outcome);
            Assert.Equal([$"{taskId}:disconnect"], ReadPersistedExceptionalEvents(f.Store, batchId));
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[octopus batch", StringComparison.Ordinal) && p.Contains("disconnect", StringComparison.Ordinal));
        }

        // 4) Individually processed finished ErrorText turn (session Ready): public ProcessExited + process_exit fact.
        {
            var (paths, f, _, host, remote, batchId, taskId, threadId, deliveryId) = await StartRemoteBatchAsync(
                new JsonObject { ["process_exit"] = "wake_immediately", ["error"] = "record_only", ["disconnect"] = "record_only" },
                "Remote turn error exit.");
            using var pathsScope = paths;
            using var coordinatorScope = f.Coordinator;
            using var remoteScope = remote;

            var corr = new AcpCollabCorrelationMessage { ThreadId = threadId, TaskId = taskId, DeliveryId = deliveryId, ExpectsReply = true };
            host.PushUpdate(
                AcpStates.Ready,
                error: null,
                new AcpEntryMessage { Id = "u-3", Kind = AcpEntryKinds.User, Text = "prompt", Collab = corr },
                new AcpEntryMessage
                {
                    Id = "a-3",
                    Kind = AcpEntryKinds.Assistant,
                    Text = "partial",
                    IsStreaming = false,
                    ErrorText = "agent crashed mid-turn",
                    Collab = corr,
                });
            await WaitForAsync(() => ReadPersistedBatchJson(f.Store, batchId)?["triggered"]?.GetValue<bool>() == true, ct);
            await WaitForAsync(() => f.ParentBridge.DeliveredPrompts.Count == 2, ct);

            var task = Assert.Single(f.Coordinator.GetTasksForItem(f.Parent.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabExitReasons.ProcessExited, task.ExitReason);
            Assert.Equal([$"{taskId}:process_exit"], ReadPersistedExceptionalEvents(f.Store, batchId));
            Assert.Single(f.ParentBridge.DeliveredPrompts, p => p.StartsWith("[octopus batch", StringComparison.Ordinal) && p.Contains("process-exit", StringComparison.Ordinal));
        }
    }

}
