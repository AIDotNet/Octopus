using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class HeadlessCollabAwaitEventsTests
{
    [Fact]
    public async Task ListTools_includes_await_events_and_capabilities_reports_support()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var tools = harness.Handler.ListTools();
        Assert.NotNull(tools);

        JsonObject? awaitTool = null;
        foreach (var node in tools!)
        {
            if (node is JsonObject obj && string.Equals(obj["name"]?.GetValue<string>(), "await_events", StringComparison.Ordinal))
            {
                awaitTool = obj;
                break;
            }
        }

        Assert.NotNull(awaitTool);
        var props = Assert.IsType<JsonObject>(awaitTool!["inputSchema"]?["properties"]);
        Assert.True(props.ContainsKey("timeout_seconds"));
        Assert.True(props.ContainsKey("after_seq"));
        Assert.True(props.ContainsKey("cursor"));
        Assert.True(props.ContainsKey("thread_id"));

        var capsResult = await harness.Handler.CallToolAsync(harness.Lead.Id, "orchestrator_capabilities", null, ct);
        var caps = ParsePayload(capsResult);
        Assert.True(caps["supports_await_events"]?.GetValue<bool>());
    }

    [Fact]
    public async Task Messages_between_sessions_are_peer_threads_and_delegated_tasks_are_not()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();
        var changes = new List<string[]>();
        harness.Handler.ThreadParticipantsChanged += ids => changes.Add([.. ids.Order(StringComparer.Ordinal)]);

        var sent = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject { ["item_id"] = harness.PeerA.Id, ["message"] = "Hello" },
            ct));
        await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = sent["thread_id"]!.GetValue<string>(), ["outcome"] = "agreed", ["summary"] = "Hi" },
            ct);

        string[] both = [.. new[] { harness.Lead.Id, harness.PeerA.Id }.Order(StringComparer.Ordinal)];
        Assert.Equal(both, Assert.Single(changes));
        Assert.Equal(both, Assert.Single(harness.Handler.GetPeerThreads(harness.PeerA.Id)).Order(StringComparer.Ordinal));

        var delegated = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "delegate_task",
            new JsonObject { ["agent"] = "claude", ["agent_id"] = "claude", ["prompt"] = "Audit", ["goal"] = "Audit" },
            ct));
        var childId = delegated["item_id"]?.GetValue<string>();
        Assert.NotNull(childId);
        Assert.Empty(harness.Handler.GetPeerThreads(childId));
        Assert.Single(harness.Handler.GetPeerThreads(harness.Lead.Id));
    }

    [Fact]
    public async Task SendMessage_then_ReplyThread_is_returned_by_AwaitEvents_poll()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var sentResult = await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerA.Id,
                ["message"] = "Please audit the parser changes.",
            },
            ct);
        var sent = ParsePayload(sentResult);
        Assert.True(sent["delivered"]?.GetValue<bool>());
        var threadId = sent["thread_id"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(threadId));

        // Caller's own outgoing dispatch is not echoed back to the initiator.
        var beforeReply = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 0 },
            ct));
        Assert.Empty(Assert.IsType<JsonArray>(beforeReply["events"]));
        Assert.False(beforeReply["timed_out"]?.GetValue<bool>());

        // Recipient can observe the incoming send_message event.
        var peerInbox = ParsePayload(await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 0 },
            ct));
        var peerEvents = Assert.IsType<JsonArray>(peerInbox["events"]);
        var incoming = Assert.IsType<JsonObject>(Assert.Single(peerEvents));
        Assert.Equal("send_message", incoming["kind"]?.GetValue<string>());
        Assert.Equal(threadId, incoming["thread_id"]?.GetValue<string>());
        Assert.Equal(harness.Lead.Id, incoming["from_item_id"]?.GetValue<string>());

        var replyResult = await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["outcome"] = "agreed",
                ["summary"] = "Parser diff looks clean.",
            },
            ct);
        var replyPayload = ParsePayload(replyResult);
        Assert.True(replyPayload["recorded"]?.GetValue<bool>());
        var replySeq = replyPayload["seq"]!.GetValue<long>();
        Assert.True(replySeq > 0);

        var polled = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 0 },
            ct));
        var events = Assert.IsType<JsonArray>(polled["events"]);
        var ev = Assert.IsType<JsonObject>(Assert.Single(events));
        Assert.Equal("reply_thread", ev["kind"]?.GetValue<string>());
        Assert.Equal(threadId, ev["thread_id"]?.GetValue<string>());
        Assert.Equal(harness.PeerA.Id, ev["from_item_id"]?.GetValue<string>());
        Assert.Equal(harness.PeerA.Id, ev["caller_item_id"]?.GetValue<string>());
        Assert.Equal("agreed", ev["outcome"]?.GetValue<string>());
        Assert.Equal("Parser diff looks clean.", ev["summary"]?.GetValue<string>());
        Assert.Equal(replySeq, ev["seq"]?.GetValue<long>());
        Assert.False(string.IsNullOrWhiteSpace(ev["timestamp"]?.GetValue<string>()));
        Assert.Equal(replySeq, polled["next_seq"]?.GetValue<long>());
        Assert.Equal(replySeq, polled["cursor"]?.GetValue<long>());
        Assert.False(polled["timed_out"]?.GetValue<bool>());
    }

    [Fact]
    public async Task AwaitEvents_after_seq_and_cursor_deduplicate_events()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var sent = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerA.Id,
                ["message"] = "Check step 1.",
            },
            ct));
        var threadId = sent["thread_id"]!.GetValue<string>();

        await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["outcome"] = "continue",
                ["summary"] = "First update.",
            },
            ct);

        var firstPoll = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 0 },
            ct));
        var firstEvents = Assert.IsType<JsonArray>(firstPoll["events"]);
        Assert.Single(firstEvents);
        var cursor1 = firstPoll["cursor"]!.GetValue<long>();
        Assert.Equal(cursor1, firstPoll["next_seq"]!.GetValue<long>());

        // Polling with after_seq or cursor returns no duplicates.
        var emptyByAfterSeq = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["after_seq"] = cursor1,
            },
            ct));
        Assert.Empty(Assert.IsType<JsonArray>(emptyByAfterSeq["events"]));
        Assert.Equal(cursor1, emptyByAfterSeq["next_seq"]!.GetValue<long>());

        var emptyByCursor = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["cursor"] = cursor1,
            },
            ct));
        Assert.Empty(Assert.IsType<JsonArray>(emptyByCursor["events"]));

        // Second reply arrives with higher seq and is returned when polling after cursor1.
        await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["outcome"] = "agreed",
                ["summary"] = "Final update.",
            },
            ct);

        var secondPoll = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["after_seq"] = cursor1,
            },
            ct));
        var secondEvents = Assert.IsType<JsonArray>(secondPoll["events"]);
        var secondEvent = Assert.IsType<JsonObject>(Assert.Single(secondEvents));
        Assert.Equal("Final update.", secondEvent["summary"]?.GetValue<string>());
        Assert.Equal("agreed", secondEvent["outcome"]?.GetValue<string>());
        var cursor2 = secondPoll["cursor"]!.GetValue<long>();
        Assert.True(cursor2 > cursor1);
        Assert.Equal(cursor2, secondEvent["seq"]!.GetValue<long>());
    }

    [Fact]
    public async Task AwaitEvents_filters_by_thread_id_across_concurrent_threads()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var threadA = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerA.Id,
                ["message"] = "Audit backend",
            },
            ct))["thread_id"]!.GetValue<string>();

        var threadB = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerB.Id,
                ["message"] = "Audit frontend",
            },
            ct))["thread_id"]!.GetValue<string>();

        await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadA,
                ["outcome"] = "agreed",
                ["summary"] = "Backend ok",
            },
            ct);

        await harness.Handler.CallToolAsync(
            harness.PeerB.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadB,
                ["outcome"] = "blocked",
                ["summary"] = "Frontend needs design spec",
            },
            ct);

        var onlyA = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["thread_id"] = threadA,
            },
            ct));
        var aEvents = Assert.IsType<JsonArray>(onlyA["events"]);
        var aEvent = Assert.IsType<JsonObject>(Assert.Single(aEvents));
        Assert.Equal(threadA, aEvent["thread_id"]?.GetValue<string>());
        Assert.Equal("Backend ok", aEvent["summary"]?.GetValue<string>());

        var onlyB = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["thread_id"] = threadB,
            },
            ct));
        var bEvents = Assert.IsType<JsonArray>(onlyB["events"]);
        var bEvent = Assert.IsType<JsonObject>(Assert.Single(bEvents));
        Assert.Equal(threadB, bEvent["thread_id"]?.GetValue<string>());
        Assert.Equal("blocked", bEvent["outcome"]?.GetValue<string>());
        Assert.Equal("Frontend needs design spec", bEvent["summary"]?.GetValue<string>());

        // An unrelated peer cannot see events from threads it does not participate in.
        var outsider = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Outsider.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["thread_id"] = threadA,
            },
            ct));
        Assert.Empty(Assert.IsType<JsonArray>(outsider["events"]));
    }

    [Fact]
    public async Task AwaitEvents_blocking_wakes_immediately_when_reply_thread_is_called()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var threadId = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerA.Id,
                ["message"] = "Waiting for your reply.",
            },
            ct))["thread_id"]!.GetValue<string>();

        var waitTask = harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 5,
                ["thread_id"] = threadId,
            },
            ct);

        await WaitForPendingCountAsync(harness.Handler, expected: 1, ct);

        await harness.Handler.CallToolAsync(
            harness.PeerA.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["outcome"] = "agreed",
                ["summary"] = "Woke up waiter.",
            },
            ct);

        var result = await waitTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
        var payload = ParsePayload(result);
        Assert.False(payload["timed_out"]?.GetValue<bool>());
        var events = Assert.IsType<JsonArray>(payload["events"]);
        var ev = Assert.IsType<JsonObject>(Assert.Single(events));
        Assert.Equal(threadId, ev["thread_id"]?.GetValue<string>());
        Assert.Equal("agreed", ev["outcome"]?.GetValue<string>());
        Assert.Equal("Woke up waiter.", ev["summary"]?.GetValue<string>());
        Assert.Equal(0, harness.Handler.PendingAwaitCount);
    }

    [Fact]
    public async Task AwaitEvents_timeout_returns_empty_events_without_throwing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var threadId = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerA.Id,
                ["message"] = "No reply will come.",
            },
            ct))["thread_id"]!.GetValue<string>();

        var result = await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0.05,
                ["thread_id"] = threadId,
            },
            ct);
        var payload = ParsePayload(result);
        Assert.True(payload["timed_out"]?.GetValue<bool>());
        Assert.Empty(Assert.IsType<JsonArray>(payload["events"]));
        Assert.Equal(0, harness.Handler.PendingAwaitCount);
    }

    [Fact]
    public async Task AwaitEvents_cancellation_token_cancels_waiting_call_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var threadId = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "send_message",
            new JsonObject
            {
                ["item_id"] = harness.PeerA.Id,
                ["message"] = "Will cancel waiter.",
            },
            ct))["thread_id"]!.GetValue<string>();

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waitTask = harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 30,
                ["thread_id"] = threadId,
            },
            waitCts.Token);

        await WaitForPendingCountAsync(harness.Handler, expected: 1, ct);
        await waitCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
        Assert.Equal(0, harness.Handler.PendingAwaitCount);
    }

    [Fact]
    public async Task DelegateTask_nests_the_new_session_without_taking_the_user_away_from_the_current_one()
    {
        using var harness = TestHarness.Create();
        var project = harness.Projects.FindProjectOf(harness.Lead.Id)!;
        project.ActiveItemId = harness.Lead.Id;

        var delegated = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "delegate_task",
            new JsonObject { ["agent_id"] = "claude", ["prompt"] = "1+1=?" },
            TestContext.Current.CancellationToken));

        var child = harness.Projects.FindItem(delegated["item_id"]!.GetValue<string>());
        Assert.Equal(harness.Lead.Id, child?.ParentItemId);
        Assert.Equal(harness.Lead.Id, project.ActiveItemId);
    }

    [Fact]
    public async Task DelegateTask_reply_and_CancelTask_include_task_id_for_initiator()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = TestHarness.Create();

        var delegated = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "delegate_task",
            new JsonObject
            {
                ["agent_id"] = "claude",
                ["prompt"] = "Inspect build warnings.",
            },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var childItemId = delegated["item_id"]!.GetValue<string>();

        await harness.Handler.CallToolAsync(
            childItemId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["outcome"] = "needs_input",
                ["summary"] = "Which target framework?",
            },
            ct);

        var firstPoll = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["thread_id"] = threadId,
            },
            ct));
        var firstEvent = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(firstPoll["events"])));
        Assert.Equal(taskId, firstEvent["task_id"]?.GetValue<string>());
        Assert.Equal("needs_input", firstEvent["outcome"]?.GetValue<string>());
        var afterReplySeq = firstPoll["cursor"]!.GetValue<long>();

        var cancelled = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "cancel_task",
            new JsonObject { ["task_id"] = taskId },
            ct));
        Assert.True(cancelled["cancelled"]?.GetValue<bool>());

        var cancelPoll = ParsePayload(await harness.Handler.CallToolAsync(
            harness.Lead.Id,
            "await_events",
            new JsonObject
            {
                ["timeout_seconds"] = 0,
                ["after_seq"] = afterReplySeq,
                ["thread_id"] = threadId,
            },
            ct));
        var cancelEvent = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(cancelPoll["events"])));
        Assert.Equal("cancel_task", cancelEvent["kind"]?.GetValue<string>());
        Assert.Equal(taskId, cancelEvent["task_id"]?.GetValue<string>());
        Assert.Equal("cancelled", cancelEvent["outcome"]?.GetValue<string>());
    }

    private static async Task WaitForPendingCountAsync(HeadlessCollabHandler handler, int expected, CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (handler.PendingAwaitCount == expected)
            {
                return;
            }

            await Task.Delay(10, ct);
        }

        Assert.Equal(expected, handler.PendingAwaitCount);
    }

    private static JsonObject ParsePayload(JsonObject toolResult)
    {
        Assert.False(toolResult["isError"]?.GetValue<bool>(), toolResult.ToJsonString());
        var content = Assert.IsType<JsonArray>(toolResult["content"]);
        var text = Assert.IsType<JsonObject>(content[0])["text"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(text));
        return Assert.IsType<JsonObject>(JsonNode.Parse(text!));
    }

    private sealed class TestHarness : IDisposable
    {
        private readonly TempAppPaths _paths;

        private TestHarness(
            TempAppPaths paths,
            ProjectService projects,
            HeadlessCollabHandler handler,
            ProjectItem lead,
            ProjectItem peerA,
            ProjectItem peerB,
            ProjectItem outsider)
        {
            _paths = paths;
            Projects = projects;
            Handler = handler;
            Lead = lead;
            PeerA = peerA;
            PeerB = peerB;
            Outsider = outsider;
        }

        public ProjectService Projects { get; }
        public HeadlessCollabHandler Handler { get; }
        public ProjectItem Lead { get; }
        public ProjectItem PeerA { get; }
        public ProjectItem PeerB { get; }
        public ProjectItem Outsider { get; }

        public static TestHarness Create()
        {
            var paths = new TempAppPaths();
            var settings = new InMemoryTestSettingsStore();
            settings.Update(s => s.Agents.Collab.Enabled = true);

            var projectDir = Path.Combine(paths.Root, "repo");
            Directory.CreateDirectory(projectDir);

            var store = new JsonProjectStore(paths);
            var projects = new ProjectService(store, new PathComparer(!OperatingSystem.IsLinux()), settings);
            var project = projects.AddProject(projectDir, "repo");

            var lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
            var peerA = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Peer A", Surface = AgentSurface.Gui };
            var peerB = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Peer B", Surface = AgentSurface.Gui };
            var outsider = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Outsider", Surface = AgentSurface.Gui };

            projects.AddItem(project, lead);
            projects.AddItem(project, peerA);
            projects.AddItem(project, peerB);
            projects.AddItem(project, outsider);

            var catalog = new AgentCatalog(paths);
            var scanner = new FakeAgentScanner();
            var sessionHost = new FakeSessionHost(projectDir);
            var handler = new HeadlessCollabHandler(projects, catalog, scanner, settings, () => sessionHost);

            return new TestHarness(paths, projects, handler, lead, peerA, peerB, outsider);
        }

        public void Dispose() => _paths.Dispose();
    }

    private sealed class FakeAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class FakeSessionHost(string cwd) : IRuntimeSessionHost
    {
        private readonly Dictionary<string, FakeCollabBridge> _bridges = new(StringComparer.Ordinal);

        public Func<Task>? CaptureForRelease(string itemId) => null;

        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item)
        {
            if (!_bridges.TryGetValue(item.Id, out var bridge))
            {
                bridge = new FakeCollabBridge(item.Id, item.AgentId ?? "claude", item.DisplayTitle, cwd);
                _bridges[item.Id] = bridge;
            }

            return bridge;
        }

        public ICollabSessionBridge? FindCollabBridge(string itemId) =>
            _bridges.TryGetValue(itemId, out var bridge) ? bridge : null;
    }

    private sealed class FakeCollabBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => "Idle";

        public Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public string ReadRecentSummary(int maxTurns = 5) => string.Empty;
    }
}
