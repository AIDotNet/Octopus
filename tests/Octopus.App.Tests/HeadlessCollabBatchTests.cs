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

public sealed class HeadlessCollabBatchTests : IDisposable
{
    private readonly TempAppPaths _paths = new();
    private readonly InMemoryTestSettingsStore _settings = new();
    private readonly FakeSessionHost _sessions = new();
    private readonly ProjectService _projects;
    private readonly AgentCatalog _catalog;
    private readonly FakeAgentScanner _scanner = new();
    private readonly HeadlessCollabHandler _handler;
    private readonly Project _project;
    private readonly ProjectItem _lead;

    public HeadlessCollabBatchTests()
    {
        _settings.Update(static s => s.Agents.Collab.Enabled = true);
        var repo = Path.Combine(_paths.Root, "repo");
        Directory.CreateDirectory(repo);
        _catalog = new AgentCatalog(_paths);
        _projects = new ProjectService(new JsonProjectStore(_paths), new PathComparer(!OperatingSystem.IsLinux()), _settings);
        _project = _projects.AddProject(repo, "repo");
        _lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui };
        _projects.AddItem(_project, _lead);
        _handler = CreateHandler();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _handler.Dispose();
        _paths.Dispose();
    }

    private HeadlessCollabHandler CreateHandler() =>
        new(_projects, _catalog, _scanner, _settings, () => _sessions, paths: _paths);

    [Fact]
    public async Task Capabilities_and_tool_list_advertise_batch_lifecycle_and_authorized_tools()
    {
        var tools = _handler.ListTools();
        Assert.NotNull(tools);
        var names = tools!
            .OfType<JsonObject>()
            .Select(static t => t["name"]?.GetValue<string>())
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("batch_open", names);
        Assert.Contains("batch_seal", names);
        Assert.Contains("batch_resume", names);
        Assert.Contains("batch_open", CollabMcpToolMatcher.AuthorizedCollabTools);
        Assert.Contains("batch_seal", CollabMcpToolMatcher.AuthorizedCollabTools);
        Assert.Contains("batch_resume", CollabMcpToolMatcher.AuthorizedCollabTools);

        var caps = await CallAsync(_lead.Id, "orchestrator_capabilities", null);
        Assert.True(caps["supports_batches"]?.GetValue<bool>());
        Assert.False(caps["strict_isolation"]?.GetValue<bool>());
        var joinPolicies = Assert.IsType<JsonArray>(caps["batch_join_policies"])
            .Select(static n => n?.GetValue<string>())
            .ToArray();
        Assert.Contains("all", joinPolicies);
        Assert.Contains("any", joinPolicies);
        Assert.Contains("manual", joinPolicies);
    }

    [Fact]
    public async Task Batch_open_idempotency_and_empty_seal_rejection_work_as_contracted()
    {
        var open1 = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Wave 1",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
            ["idempotency_key"] = "open-wave-1",
        });

        var batchId = Text(open1, "batch_id");
        Assert.Equal("open", Text(open1, "state"));
        Assert.Equal("all", Text(open1, "join_policy"));
        Assert.Equal("idle_only", Text(open1, "wake_policy"));
        Assert.False(open1["deduplicated"]!.GetValue<bool>());

        var open2 = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Wave 1",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
            ["idempotency_key"] = "open-wave-1",
        });

        Assert.Equal(batchId, Text(open2, "batch_id"));
        Assert.True(open2["deduplicated"]!.GetValue<bool>());

        // Empty batch must never seal successfully.
        var emptySeal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 0,
            ["idempotency_key"] = "seal-empty",
        }, expectError: true);
        Assert.Contains("empty", Text(emptySeal, "error"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task All_batch_suppresses_per_member_wakes_and_delivers_single_aggregate_wake_on_terminal_replies()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Parallel Implementation",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
            ["idempotency_key"] = "open-impl",
        });
        var batchId = Text(open, "batch_id");

        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Implement module A",
            ["batch_id"] = batchId,
            ["surface"] = "gui",
            ["permission"] = "full",
            ["model"] = "gpt-5.4",
            ["effort"] = "high",
            ["idempotency_key"] = "seat-a",
        });
        var d2 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "agy",
            ["goal"] = "Implement module B",
            ["batch_id"] = batchId,
            ["surface"] = "gui",
            ["permission"] = "full",
            ["idempotency_key"] = "seat-b",
        });

        // Verify full delegation receipt fields and permission truthfulness.
        Assert.False(d1["deduplicated"]!.GetValue<bool>());
        Assert.Equal("full", Text(d1, "permission"));
        Assert.Equal("full", Text(d1, "permission_mode"));
        Assert.Equal("gui", Text(d1, "surface"));
        Assert.False(string.IsNullOrWhiteSpace(Text(d1, "session_id")));
        Assert.False(string.IsNullOrWhiteSpace(Text(d1, "delivery_id")));
        Assert.False(string.IsNullOrWhiteSpace(Text(d1, "working_directory")));
        Assert.Equal(batchId, Text(d1, "batch_id"));

        // Duplicate delegation with same idempotency_key returns original receipt with deduplicated=true.
        var d1Retry = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Implement module A",
            ["batch_id"] = batchId,
            ["surface"] = "gui",
            ["permission"] = "full",
            ["model"] = "gpt-5.4",
            ["effort"] = "high",
            ["idempotency_key"] = "seat-a",
        });
        Assert.True(d1Retry["deduplicated"]!.GetValue<bool>());
        Assert.Equal(Text(d1, "task_id"), Text(d1Retry, "task_id"));
        Assert.Equal(Text(d1, "session_id"), Text(d1Retry, "session_id"));

        // Wrong expected_count fails closed.
        var badSeal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 3,
            ["idempotency_key"] = "seal-impl",
        }, expectError: true);
        Assert.Contains("expected_count", Text(badSeal, "error"), StringComparison.OrdinalIgnoreCase);

        // Seal with exact accepted count.
        var seal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 2,
            ["idempotency_key"] = "seal-impl",
        });
        Assert.Equal("sealed", Text(seal, "state"));
        Assert.Equal(2, seal["expected_count"]!.GetValue<int>());
        Assert.Equal(0, seal["settled_count"]!.GetValue<int>());
        Assert.False(seal["triggered"]!.GetValue<bool>());
        Assert.True(seal["settlement_saved"]!.GetValue<bool>());
        Assert.False(seal["deduplicated"]!.GetValue<bool>());

        // First worker finishes with explicit agreed reply: NO wake to coordinator yet.
        var r1 = await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Module A done and tested.",
            ["idempotency_key"] = "rep-a",
        });
        Assert.True(r1["recorded"]!.GetValue<bool>());
        Assert.Empty(_sessions.PromptsOf(_lead.Id));

        // Duplicate reply_thread with same idempotency_key is deduplicated.
        var r1Dup = await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Module A done and tested.",
            ["idempotency_key"] = "rep-a",
        });
        Assert.True(r1Dup["deduplicated"]!.GetValue<bool>());
        Assert.Empty(_sessions.PromptsOf(_lead.Id));

        // Second worker reports needs_input (non-terminal) + one-shot send_message notice.
        var r2Need = await CallAsync(Text(d2, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d2, "thread_id"),
            ["delivery_id"] = Text(d2, "delivery_id"),
            ["outcome"] = "needs_input",
            ["summary"] = "Need API shape confirmation.",
            ["idempotency_key"] = "rep-b-need",
        });
        Assert.True(r2Need["recorded"]!.GetValue<bool>());
        Assert.Empty(_sessions.PromptsOf(_lead.Id));

        var notice = await CallAsync(Text(d2, "session_id"), "send_message", new JsonObject
        {
            ["item_id"] = _lead.Id,
            ["message"] = "Question on task B: confirm API shape.",
            ["expect_reply"] = false,
        });
        Assert.True(notice["delivered"]!.GetValue<bool>());
        Assert.Single(_sessions.PromptsOf(_lead.Id));
        Assert.DoesNotContain("[Octopus Collab Batch", _sessions.PromptsOf(_lead.Id)[0], StringComparison.Ordinal);

        // Coordinator answers on original task thread -> opens a NEW active delivery_id.
        var answer = await CallAsync(_lead.Id, "send_message", new JsonObject
        {
            ["item_id"] = Text(d2, "session_id"),
            ["thread_id"] = Text(d2, "thread_id"),
            ["message"] = "Use record DTOs.",
        });
        var newDeliveryId = Text(answer, "delivery_id");
        Assert.False(string.IsNullOrWhiteSpace(newDeliveryId));
        Assert.NotEqual(Text(d2, "delivery_id"), newDeliveryId);

        // Worker submits final terminal reply using the new active delivery -> triggers SINGLE aggregate wake!
        var r2Final = await CallAsync(Text(d2, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d2, "thread_id"),
            ["delivery_id"] = newDeliveryId,
            ["outcome"] = "agreed",
            ["summary"] = "Module B done with record DTOs.",
            ["idempotency_key"] = "rep-b-final",
        });
        Assert.True(r2Final["recorded"]!.GetValue<bool>());

        var leadPrompts = _sessions.PromptsOf(_lead.Id);
        var batchWakes = leadPrompts.Where(static p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal)).ToList();
        var wake = Assert.Single(batchWakes);
        Assert.Contains(batchId, wake, StringComparison.Ordinal);
        Assert.Contains("Parallel Implementation", wake, StringComparison.Ordinal);
        Assert.Contains("2/2 tasks settled", wake, StringComparison.Ordinal);

        // Same-key reseal is idempotent and NEVER sends a second wake.
        var reseal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 2,
            ["idempotency_key"] = "seal-impl",
        });
        Assert.True(reseal["deduplicated"]!.GetValue<bool>());
        Assert.Equal("settled", Text(reseal, "state"));
        Assert.True(reseal["triggered"]!.GetValue<bool>());
        Assert.Equal("delivered", Text(reseal, "wake_delivery_state"));
        Assert.Single(_sessions.PromptsOf(_lead.Id), static p => p.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Idle_only_batch_queues_wake_while_coordinator_is_busy_and_flushes_once_when_idle()
    {
        var leadBridge = _sessions.GetOrCreate(_lead.Id);
        leadBridge.IsBusy = true;

        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Idle Wake Test",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = Text(open, "batch_id");

        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Quick check",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "All green",
        });

        var seal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
        });
        Assert.Equal("settled", Text(seal, "state"));
        Assert.True(seal["triggered"]!.GetValue<bool>());
        Assert.False(seal["wake_delivered"]!.GetValue<bool>());
        Assert.Equal("queued_for_idle", Text(seal, "wake_delivery_state"));
        Assert.Empty(_sessions.PromptsOf(_lead.Id));

        // Coordinator becomes idle -> queued aggregate wake delivers once.
        leadBridge.IsBusy = false;
        await _handler.NotifySessionIdleAsync(_lead.Id, Ct);
        await _handler.NotifySessionIdleAsync(_lead.Id, Ct);

        var wake = Assert.Single(_sessions.PromptsOf(_lead.Id));
        Assert.StartsWith("[Octopus Collab Batch", wake, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Manual_batch_stays_silent_until_batch_resume_and_all_batch_rejects_batch_resume()
    {
        var openManual = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Manual Gate",
            ["join_policy"] = "manual",
            ["wake_policy"] = "idle_only",
        });
        var manualId = Text(openManual, "batch_id");
        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Check docs",
            ["batch_id"] = manualId,
            ["permission"] = "plan",
        });
        await CallAsync(_lead.Id, "batch_seal", new JsonObject { ["batch_id"] = manualId, ["expected_count"] = 1 });
        await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Docs checked",
        });

        // Still silent until batch_resume.
        Assert.Empty(_sessions.PromptsOf(_lead.Id));

        var resumed = await CallAsync(_lead.Id, "batch_resume", new JsonObject
        {
            ["batch_id"] = manualId,
            ["note"] = "Operator approved resume",
        });
        Assert.Equal("settled", Text(resumed, "state"));
        Assert.True(resumed["triggered"]!.GetValue<bool>());
        Assert.True(resumed["wake_delivered"]!.GetValue<bool>());
        Assert.Single(_sessions.PromptsOf(_lead.Id));

        // Healthy all batch rejects batch_resume.
        var openAll = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Healthy All",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var allId = Text(openAll, "batch_id");
        await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Work",
            ["batch_id"] = allId,
            ["permission"] = "full",
        });
        await CallAsync(_lead.Id, "batch_seal", new JsonObject { ["batch_id"] = allId, ["expected_count"] = 1 });
        _ = await CallAsync(_lead.Id, "batch_resume", new JsonObject { ["batch_id"] = allId }, expectError: true);
    }

    [Fact]
    public async Task Batch_persists_across_restart_and_reports_storage_or_wake_delivery_failures_truthfully()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Durable Batch",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
            ["idempotency_key"] = "durable-open",
        });
        var batchId = Text(open, "batch_id");

        // Reload a fresh handler against the same data directory: open key deduplicates!
        using var reloaded = CreateHandler();
        var reopened = await CallAsync(reloaded, _lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Durable Batch",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
            ["idempotency_key"] = "durable-open",
        });
        Assert.Equal(batchId, Text(reopened, "batch_id"));
        Assert.True(reopened["deduplicated"]!.GetValue<bool>());

        // Wake delivery failure is reported honestly as wake_delivered=false, wake_delivery_state=failed.
        var d1 = await CallAsync(reloaded, _lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Run check",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        await CallAsync(reloaded, Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Done",
        });

        _sessions.GetOrCreate(_lead.Id).AcceptsPrompts = false;
        var failedWakeSeal = await CallAsync(reloaded, _lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
            ["idempotency_key"] = "seal-fail-wake",
        });
        Assert.Equal("settled", Text(failedWakeSeal, "state"));
        Assert.False(failedWakeSeal["wake_delivered"]!.GetValue<bool>());
        Assert.Equal("failed", Text(failedWakeSeal, "wake_delivery_state"));
    }

    [Fact]
    public async Task Tentative_turn_end_does_not_settle_all_batch_but_cancel_task_and_storage_failure_are_truthful()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Tentative And Cancel",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = Text(open, "batch_id");

        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Work 1",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        var d2 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "devin",
            ["goal"] = "Work 2",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });

        await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 2,
        });

        // Plain turn-end without explicit reply_thread is tentative and MUST NOT settle member 1.
        await _handler.NotifyTurnEndedAsync(
            Text(d1, "session_id"),
            Text(d1, "thread_id"),
            Text(d1, "task_id"),
            "Plain summary without reply_thread",
            succeeded: true,
            cancellationToken: Ct);

        await CallAsync(Text(d2, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d2, "thread_id"),
            ["delivery_id"] = Text(d2, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Work 2 complete.",
        });
        Assert.Empty(_sessions.PromptsOf(_lead.Id));

        // Cancelling member 1 makes all members terminal and triggers single aggregate wake.
        await CallAsync(_lead.Id, "cancel_task", new JsonObject { ["task_id"] = Text(d1, "task_id") });
        var wake = Assert.Single(_sessions.PromptsOf(_lead.Id));
        Assert.StartsWith("[Octopus Collab Batch", wake, StringComparison.Ordinal);
        Assert.Contains("1/2 tasks settled (1 failed or stopped)", wake, StringComparison.Ordinal);

        // Storage failure on seal reports settlement_saved=false truthfully.
        var open2 = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Storage Failure",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batch2Id = Text(open2, "batch_id");
        await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Work",
            ["batch_id"] = batch2Id,
            ["permission"] = "full",
        });
        _handler.LedgerSaveOverrideForTests = static _ => false;
        try
        {
            var failedSaveSeal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
            {
                ["batch_id"] = batch2Id,
                ["expected_count"] = 1,
            });
            Assert.False(failedSaveSeal["settlement_saved"]!.GetValue<bool>());
            Assert.False(failedSaveSeal["wake_delivered"]!.GetValue<bool>());
        }
        finally
        {
            _handler.LedgerSaveOverrideForTests = null;
        }
    }

    [Fact]
    public async Task Permission_catalog_and_delegation_receipt_match_collab_batch_contract_for_devin_codex_cursor_agy()
    {
        var devin = _catalog.Find("devin");
        var codex = _catalog.Find("codex");
        var cursor = _catalog.Find("cursor");
        var agy = _catalog.Find("agy");

        Assert.NotNull(devin?.Acp?.PermissionModes);
        Assert.Equal("bypass", devin!.Acp!.PermissionModes!["full"]);
        Assert.Equal("plan", devin.Acp.PermissionModes["plan"]);

        Assert.NotNull(codex?.Acp?.PermissionModes);
        Assert.Equal("agent-full-access", codex!.Acp!.PermissionModes!["full"]);
        Assert.Equal("read-only", codex.Acp.PermissionModes["default"]);

        Assert.NotNull(agy?.Acp);
        Assert.Contains("--dangerously-skip-permissions", agy!.Acp!.FullAccessArgs);
        Assert.Equal("plan", agy.Acp.PermissionModes!["plan"]);

        Assert.NotNull(cursor?.Acp);
        Assert.True(cursor!.Acp!.PermissionModes is null || cursor.Acp.PermissionModes.Count == 0);

        foreach (var target in new[] { "devin", "codex", "cursor", "agy" })
        {
            var receipt = await CallAsync(_lead.Id, "delegate_task", new JsonObject
            {
                ["target"] = target,
                ["goal"] = $"Verify {target}",
                ["surface"] = "gui",
                ["permission"] = "full",
            });
            Assert.Equal("full", Text(receipt, "permission"));
            Assert.Equal("full", Text(receipt, "permission_mode"));
            var item = _projects.FindItem(Text(receipt, "session_id"));
            Assert.Equal(PermissionModes.Full, item?.Launch?.Permission);
        }
    }

    private Task<JsonObject> CallAsync(string callerId, string tool, JsonObject? args, bool expectError = false) =>
        CallAsync(_handler, callerId, tool, args, expectError);

    private static async Task<JsonObject> CallAsync(
        HeadlessCollabHandler handler,
        string callerId,
        string tool,
        JsonObject? args,
        bool expectError = false)
    {
        var result = await handler.CallToolAsync(callerId, tool, args, Ct);
        var isError = result["isError"]?.GetValue<bool>() == true;
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal(expectError, isError);
        return isError ? new JsonObject { ["error"] = text } : JsonNode.Parse(text)!.AsObject();
    }

    private static string Text(JsonObject obj, string key) => obj[key]?.GetValue<string>() ?? "";

    private sealed class FakeAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            Installations =
            [
                new AgentInstallation { AgentId = "claude", Path = "/bin/claude" },
                new AgentInstallation { AgentId = "codex", Path = "/bin/codex" },
                new AgentInstallation { AgentId = "agy", Path = "/bin/agy" },
                new AgentInstallation { AgentId = "devin", Path = "/bin/devin" },
                new AgentInstallation { AgentId = "cursor", Path = "/bin/cursor" },
            ],
        };

        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => Current.Installations.FirstOrDefault(i => i.AgentId == agentId);
    }

    private sealed class FakeSessionHost : IRuntimeSessionHost
    {
        private readonly Dictionary<string, FakeBridge> _bridges = new(StringComparer.Ordinal);

        public FakeBridge GetOrCreate(string itemId)
        {
            if (!_bridges.TryGetValue(itemId, out var bridge))
            {
                bridge = new FakeBridge(itemId);
                _bridges[itemId] = bridge;
            }

            return bridge;
        }

        public IReadOnlyList<string> PromptsOf(string itemId) =>
            _bridges.TryGetValue(itemId, out var b) ? b.Prompts : [];

        public Func<Task>? CaptureForRelease(string itemId) => null;
        public Task WaitForReleaseAsync(string itemId) => Task.CompletedTask;
        public bool IsSessionRunning(string itemId) => _bridges.ContainsKey(itemId);
        public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => null;
        public IAgentConversationTarget? FindConversationTarget(string itemId) => null;
        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item) => GetOrCreate(item.Id);
        public ICollabSessionBridge? FindCollabBridge(string itemId) => _bridges.GetValueOrDefault(itemId);
    }

    private sealed class FakeBridge(string itemId) : ICollabSessionBridge
    {
        public List<string> Prompts { get; } = [];
        public bool AcceptsPrompts { get; set; } = true;
        public string ItemId => itemId;
        public string AgentId => "codex";
        public string DisplayTitle => itemId;
        public string WorkingDirectory => "";
        public bool IsBusy { get; set; }
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            if (!AcceptsPrompts) return Task.FromResult(false);
            Prompts.Add(promptText);
            return Task.FromResult(true);
        }

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (!AcceptsPrompts) return Task.FromResult(false);
            if (request.RequireIdle && IsBusy) return Task.FromResult(false);
            if (request.ShouldCommit is not null && !request.ShouldCommit()) return Task.FromResult(false);
            Prompts.Add(request.PromptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }
}
