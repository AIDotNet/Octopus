using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// PRIM-03: reply_thread carries a typed result (outcome, summary, artifacts, modified files, exit reason) and the
/// delegator reads it back through await_events, across a restart, without losing the legacy status/message fields.
/// </summary>
public sealed class CollabStructuredResultTests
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
        public List<string> Prompts { get; } = [];
        public bool SupportsExactDeliveryWithdrawal => true;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (_gate) Prompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "(fake summary)";
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 80 && !condition(); i++) await Task.Delay(25, ct);
        Assert.True(condition());
    }

    private sealed record Pair(Project Project, ProjectItem Parent, RecordingBridge ParentBridge, ProjectItem Worker, RecordingBridge WorkerBridge, CollabCoordinator Coordinator) : IDisposable
    {
        public void Dispose() => Coordinator.Dispose();
    }

    private static async Task<Pair> SetUpPairAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: AppHost.Get<CollabStateStore>());
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new RecordingBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return new Pair(project, parent, parentBridge, worker, workerBridge, coordinator);
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_reports_typed_result_and_await_events_reads_it_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Implement", ["goal"] = "Implement the change.", ["surface"] = "gui" },
            ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        var reply = Body(await pair.Coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Implemented the change.",
                ["outcome"] = "agreed",
                ["summary"] = "All tests pass; report attached.",
                ["artifacts"] = new JsonArray("reports/unit.xml", "https://example.test/artifacts/1"),
                ["modified_files"] = new JsonArray("src/Feature.cs"),
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "reply-implement-1",
            },
            ct));

        Assert.Null(reply["isError"]);
        Assert.True(reply["recorded"]!.GetValue<bool>());
        Assert.Equal("delivered", reply["delivery"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, reply["delivered_to"]!.GetValue<string>());
        Assert.Equal("agreed", reply["status"]!.GetValue<string>());
        Assert.Equal("agreed", reply["outcome"]!.GetValue<string>());
        Assert.Equal("agreed", reply["exit_reason"]!.GetValue<string>());
        Assert.Equal("All tests pass; report attached.", reply["summary"]!.GetValue<string>());
        Assert.Equal(deliveryId, reply["delivery_id"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(reply["reply_id"]!.GetValue<string>()));
        Assert.False(reply["deduplicated"]!.GetValue<bool>());
        var structured = reply["structured_result"]!.AsObject();
        Assert.Equal("agreed", structured["outcome"]!.GetValue<string>());
        Assert.Equal("All tests pass; report attached.", structured["summary"]!.GetValue<string>());
        Assert.Equal(2, structured["artifacts"]!.AsArray().Count);
        Assert.Equal("src/Feature.cs", Assert.Single(structured["modified_files"]!.AsArray())!.GetValue<string>());

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("agreed", task["exit_reason"]!.GetValue<string>());
        Assert.Equal(deliveryId, task["delivery_id"]!.GetValue<string>());
        Assert.Equal("agreed", task["structured_result"]!["outcome"]!.GetValue<string>());
        Assert.Equal("All tests pass; report attached.", task["structured_result"]!["summary"]!.GetValue<string>());

        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("agreed", thread["status"]!.GetValue<string>());
        Assert.Equal("Implemented the change.", thread["latest_message"]!.GetValue<string>());
        Assert.Equal("agreed", thread["exit_reason"]!.GetValue<string>());
        Assert.Equal(deliveryId, thread["delivery_id"]!.GetValue<string>());
        Assert.Equal("src/Feature.cs", Assert.Single(thread["structured_result"]!["modified_files"]!.AsArray())!.GetValue<string>());

        // The ledger keeps the references verbatim and reads no reported path: no file exists at either location.
        Assert.False(File.Exists(Path.Combine(pair.Project.Path, "reports/unit.xml")));
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_idempotency_key_records_once_and_survives_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var pair = await SetUpPairAsync("octopus-prim03-idem-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Audit", ["goal"] = "Audit the change.", ["surface"] = "gui" },
            ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var replyArgs = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = "Audit complete.",
            ["outcome"] = "agreed",
            ["summary"] = "No findings.",
            ["idempotency_key"] = "audit-once",
        };
        var first = Body(await pair.Coordinator.CallToolAsync(childId, "reply_thread", replyArgs.DeepClone().AsObject(), ct));
        Assert.False(first["deduplicated"]!.GetValue<bool>());
        var messageCount = pair.Coordinator.FindThread(threadId)!.Messages.Count;
        Assert.Equal(2, messageCount); // delegation + reply

        var repeated = Body(await pair.Coordinator.CallToolAsync(childId, "reply_thread", replyArgs.DeepClone().AsObject(), ct));
        Assert.True(repeated["deduplicated"]!.GetValue<bool>());
        Assert.Equal("skipped", repeated["delivery"]!.GetValue<string>());
        Assert.Equal(first["reply_id"]!.GetValue<string>(), repeated["reply_id"]!.GetValue<string>());
        Assert.Equal(messageCount, pair.Coordinator.FindThread(threadId)!.Messages.Count);

        var store = AppHost.Get<CollabStateStore>();
        pair.Coordinator.Dispose(); // flushes the ledger
        Assert.True(File.Exists(store.FilePath));
        using var restored = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

        var afterRestart = Body(await restored.CallToolAsync(childId, "reply_thread", replyArgs.DeepClone().AsObject(), ct));
        Assert.True(afterRestart["deduplicated"]!.GetValue<bool>());
        Assert.Equal(messageCount, restored.FindThread(threadId)!.Messages.Count);

        var read = Body(await restored.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("No findings.", thread["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal("agreed", thread["exit_reason"]!.GetValue<string>());
        Assert.Equal(taskId, read["tasks"]!.AsArray().Single()!["task_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_needs_input_keeps_the_task_open_and_reports_the_exit_reason()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-input-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Migrate", ["goal"] = "Migrate the schema." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var reply = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Which database should I target?",
                ["outcome"] = "needs_input",
                ["summary"] = "Blocked on the database choice.",
            },
            ct));
        Assert.Equal("needs_input", reply["outcome"]!.GetValue<string>());
        Assert.Equal("needs_input", reply["exit_reason"]!.GetValue<string>());
        Assert.Equal("continue", reply["status"]!.GetValue<string>());
        Assert.Equal(CollabTaskStatus.Running, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Equal("needs_input", task["exit_reason"]!.GetValue<string>());
        Assert.Equal("needs_input", task["structured_result"]!["outcome"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Implicit_end_of_turn_result_is_tentative_and_keeps_the_legacy_agreed_status()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-implicit-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Check", ["goal"] = "Check the build." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        // The worker ends its turn without calling reply_thread: a reported outcome we did not get from the tool.
        pair.Coordinator.NotifyTurnCompleted(pair.Worker.Id, "I believe the build is green.");
        await WaitUntilAsync(() => pair.Coordinator.FindThread(threadId)!.Messages.Last().FromItemId == pair.Worker.Id, ct);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("agreed", thread["status"]!.GetValue<string>()); // legacy behaviour
        Assert.Equal("I believe the build is green.", thread["latest_message"]!.GetValue<string>());
        Assert.Equal("tentative_implicit_report", thread["exit_reason"]!.GetValue<string>());
        Assert.Null(thread["structured_result"]?["outcome"]?.GetValue<string>());

        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Equal("tentative_implicit_report", task["exit_reason"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Uncorrelated_terminal_result_is_ambiguous_rather_than_a_definite_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-prim03-pty-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI", Surface = AgentSurface.Terminal };
        projects.AddItem(project, parent);
        projects.AddItem(project, cli, activate: false);
        using var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            signals: AppHost.Get<ISignalHub>(),
            terminalSessions: AppHost.Get<TerminalSessionRegistry>());
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);

        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<TerminalSessionRegistry>().GetOrStart(
            cli.Id, AppHost.Get<IItemLaunchService>().Plan(project, cli), factory,
            new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark, TKCode.Terminal.Core.ColorScheme.Dark, 1000, out _);
        var pty = factory.Connections.Last();
        string Written() => string.Concat(pty.Written);

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = cli.Id, ["title"] = "Run", ["goal"] = "Run the suite." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        await WaitUntilAsync(() => Written().Contains("Run the suite.", StringComparison.Ordinal), ct);

        AppHost.Get<ISignalHub>().Publish(new AgentSignal("claude", "stop", cli.Id, "", 0, 0, "{}"));
        await WaitUntilAsync(() => coordinator.FindThread(threadId)!.Messages.Last().FromItemId == cli.Id, ct);

        var read = Body(await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("ambiguous_terminal_output", thread["exit_reason"]!.GetValue<string>());
        Assert.Null(thread["structured_result"]?["outcome"]?.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(thread["latest_message"]!.GetValue<string>()));

        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Equal("ambiguous_terminal_output", task["exit_reason"]!.GetValue<string>());
    }
}
