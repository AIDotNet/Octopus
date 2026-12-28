using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Platform.Windows;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class HeadlessCollabSnapshotAndJudgeTests : IDisposable
{
    private readonly TempAppPaths _paths = new();
    private readonly InMemoryTestSettingsStore _settings = new();
    private readonly FakeSessionHost _sessions = new();
    private readonly ProjectService _projects;
    private readonly AgentCatalog _catalog;
    private readonly FakeAgentScanner _scanner = new();
    private readonly GitService _gitService;
    private readonly HeadlessCollabHandler _handler;
    private readonly string? _git;
    private readonly string _repo;
    private readonly Project _project;
    private readonly ProjectItem _lead;

    public HeadlessCollabSnapshotAndJudgeTests()
    {
        _settings.Update(static s => s.Agents.Collab.Enabled = true);
        _repo = Path.Combine(_paths.Root, "repo");
        Directory.CreateDirectory(_repo);
        IExecutableLocator locator = OperatingSystem.IsWindows()
            ? new WindowsExecutableLocator()
            : new UnixExecutableLocator();
        _git = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _gitService = new GitService(new ProcessRunner(), locator, new FakeEnv());
        _catalog = new AgentCatalog(_paths);
        _projects = new ProjectService(new JsonProjectStore(_paths), new PathComparer(!OperatingSystem.IsLinux()), _settings);
        _project = _projects.AddProject(_repo, "repo");
        _lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui };
        _projects.AddItem(_project, _lead);
        var leadBridge = _sessions.GetOrCreate(_lead.Id, "claude");
        leadBridge.LaunchedEvidenceOverride = new CollabLaunchEvidence(
            AccountDirectory: null,
            WorkingDirectory: _repo,
            AccountId: "default",
            BackendRef: "account:default",
            ModelVendor: "anthropic",
            ModelVendorSource: "agent_catalog",
            Generation: 1);
        _handler = new HeadlessCollabHandler(
            _projects, _catalog, _scanner, _settings, () => _sessions, git: _gitService, paths: _paths);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _handler.Dispose();
        _paths.Dispose();
    }

    [Fact]
    public async Task Prepare_source_snapshot_and_materialization_pin_uncommitted_state_and_fail_closed_outside_git()
    {
        // Outside a git repo, prepare_source_snapshot fails closed.
        var nonGitErr = await CallAsync(_lead.Id, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = true }, expectError: true);
        Assert.Contains("source_snapshot_unavailable", Text(nonGitErr, "error"), StringComparison.Ordinal);

        InitRepository();
        await File.WriteAllTextAsync(Path.Combine(_repo, ".gitignore"), "ignored.log\n", Ct);
        Git(_repo, "add", ".gitignore");
        Git(_repo, "commit", "-m", "add gitignore");

        // Create staged, unstaged, unignored untracked, and ignored files.
        await File.WriteAllTextAsync(Path.Combine(_repo, "staged.txt"), "staged-content\n", Ct);
        Git(_repo, "add", "staged.txt");
        await File.WriteAllTextAsync(Path.Combine(_repo, "README.md"), "unstaged-change\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(_repo, "untracked.txt"), "untracked-bytes\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(_repo, "ignored.log"), "secret-ignored\n", Ct);

        var snap = await CallAsync(_lead.Id, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = true });
        var snapshotId = Text(snap, "snapshot_id");
        Assert.StartsWith("snap-", snapshotId, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(Text(snap, "fingerprint")));
        Assert.Equal(Git(_repo, "rev-parse", "HEAD"), Text(snap, "head"));
        Assert.False(string.IsNullOrWhiteSpace(Text(snap, "staged_patch_sha256")));
        Assert.False(string.IsNullOrWhiteSpace(Text(snap, "unstaged_patch_sha256")));
        Assert.Equal(1, snap["untracked_file_count"]!.GetValue<int>());
        Assert.True(snap["include_uncommitted"]!.GetValue<bool>());

        // source_snapshot_id with shared isolation fails closed.
        _ = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Must reject shared",
            ["isolation"] = "shared",
            ["source_snapshot_id"] = snapshotId,
        }, expectError: true);

        // Candidate (worktree) and Reviewer (read_only) each get their own verified worktree copy.
        var candidate = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Candidate work",
            ["isolation"] = "worktree",
            ["permission"] = "full",
            ["source_snapshot_id"] = snapshotId,
        });
        var reviewer = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "agy",
            ["goal"] = "Read-only review",
            ["isolation"] = "read_only",
            ["permission"] = "plan",
            ["source_snapshot_id"] = snapshotId,
        });

        var candDir = Text(candidate, "working_directory");
        var revDir = Text(reviewer, "working_directory");
        Assert.NotEqual(_repo, candDir);
        Assert.NotEqual(_repo, revDir);
        Assert.NotEqual(candDir, revDir);
        Assert.False(candidate["isolation_enforced"]!.GetValue<bool>());
        Assert.False(reviewer["isolation_enforced"]!.GetValue<bool>());
        Assert.Equal(Text(snap, "fingerprint"), candidate["source_snapshot"]!["fingerprint"]!.GetValue<string>());
        Assert.Equal(Text(snap, "fingerprint"), reviewer["source_snapshot"]!["fingerprint"]!.GetValue<string>());
        Assert.True(candidate["source_snapshot"]!["materialized"]!.GetValue<bool>());
        Assert.Equal("worktree_copy_with_agent_plan_mode", reviewer["source_snapshot"]!["read_only_enforcement"]!.GetValue<string>());

        foreach (var dir in new[] { candDir, revDir })
        {
            Assert.Equal("staged-content\n", await File.ReadAllTextAsync(Path.Combine(dir, "staged.txt"), Ct));
            Assert.Equal("unstaged-change\n", await File.ReadAllTextAsync(Path.Combine(dir, "README.md"), Ct));
            Assert.Equal("untracked-bytes\n", await File.ReadAllTextAsync(Path.Combine(dir, "untracked.txt"), Ct));
            Assert.False(File.Exists(Path.Combine(dir, "ignored.log")));
        }

        // Release retires the snapshot so subsequent dispatch fails closed.
        var released = await CallAsync(_lead.Id, "release_source_snapshot", new JsonObject { ["snapshot_id"] = snapshotId });
        Assert.True(released["released"]!.GetValue<bool>());
        _ = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "After release",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = snapshotId,
        }, expectError: true);
    }

    [Fact]
    public async Task Strict_isolation_fails_closed_with_isolation_unavailable_without_side_effects()
    {
        InitRepository();
        var err = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Strict work",
            ["isolation"] = "worktree",
            ["strict_isolation"] = true,
        }, expectError: true);

        Assert.Contains("isolation_unavailable", Text(err, "error"), StringComparison.Ordinal);
        Assert.Empty(_project.Workspaces);
        Assert.Single(_project.Items);
    }

    [Fact]
    public async Task Read_delegated_artifact_returns_verified_bytes_and_refuses_boundary_escapes()
    {
        InitRepository();
        var candidate = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Produce artifacts",
            ["isolation"] = "worktree",
            ["permission"] = "full",
        });

        var taskId = Text(candidate, "task_id");
        var candDir = Text(candidate, "working_directory");
        var reportPath = Path.Combine(candDir, "out", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        var reportBytes = Encoding.UTF8.GetBytes("# Arena Candidate\npass\n");
        await File.WriteAllBytesAsync(reportPath, reportBytes, Ct);

        var binPath = Path.Combine(candDir, "out", "blob.bin");
        byte[] binBytes = [0x00, 0xFF, 0x10, 0x20];
        await File.WriteAllBytesAsync(binPath, binBytes, Ct);

        if (!OwnedDirectoryReader.IsSupported)
        {
            var unsupported = await CallAsync(_lead.Id, "read_delegated_artifact", new JsonObject
            {
                ["task_id"] = taskId,
                ["path"] = "out/report.md",
                ["max_bytes"] = 3_000_000_000L,
            }, expectError: true);
            Assert.Contains("artifact_unavailable", Text(unsupported, "error"), StringComparison.Ordinal);
            return;
        }

        var utf8 = await CallAsync(_lead.Id, "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = taskId,
            ["path"] = "out/report.md",
            ["max_bytes"] = 3_000_000_000L,
        });
        Assert.Equal(taskId, Text(utf8, "task_id"));
        Assert.Equal("out/report.md", Text(utf8, "path"));
        Assert.Equal(reportBytes.Length, utf8["byte_count"]!.GetValue<int>());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(reportBytes)), Text(utf8, "sha256"));
        Assert.Equal("utf-8", Text(utf8, "encoding"));
        Assert.Equal("# Arena Candidate\npass\n", Text(utf8, "content"));

        var binary = await CallAsync(_lead.Id, "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = taskId,
            ["path"] = "out/blob.bin",
        });
        Assert.Equal("base64", Text(binary, "encoding"));
        Assert.Equal(Convert.ToBase64String(binBytes), Text(binary, "content_base64"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(binBytes)), Text(binary, "sha256"));

        // Boundary refusals: traversal, .git, absolute path, non-owner caller.
        foreach (var badPath in new[] { "../outside.txt", ".git/HEAD", "/etc/hosts" })
        {
            var refused = await CallAsync(_lead.Id, "read_delegated_artifact", new JsonObject
            {
                ["task_id"] = taskId,
                ["path"] = badPath,
            }, expectError: true);
            Assert.Contains("artifact_unavailable", Text(refused, "error"), StringComparison.Ordinal);
        }

        var outsiderRefused = await CallAsync(Text(candidate, "session_id"), "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = taskId,
            ["path"] = "out/report.md",
        }, expectError: true);
        Assert.Contains("artifact_unavailable", Text(outsiderRefused, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Independent_judge_exposes_vendor_metadata_enforces_cross_vendor_and_persists_unique_confirmation_event()
    {
        InitRepository();

        // list_peers exposes model_vendor, model_vendor_source, backend_ref_kind.
        var peers = await CallAsync(_lead.Id, "list_peers", null);
        var availableAgents = Assert.IsType<JsonArray>(peers["available_agents"]);
        var codexAgent = availableAgents
            .OfType<JsonObject>()
            .FirstOrDefault(static a => string.Equals(a["id"]?.GetValue<string>(), "codex", StringComparison.Ordinal));
        Assert.NotNull(codexAgent);
        Assert.Equal("openai", codexAgent!["model_vendor"]?.GetValue<string>());
        Assert.Equal("agent_catalog", codexAgent["model_vendor_source"]?.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(codexAgent["backend_ref_kind"]?.GetValue<string>()));

        var snap = await CallAsync(_lead.Id, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = true });
        var snapshotId = Text(snap, "snapshot_id");

        // Same-vendor judge (anthropic parent -> claude anthropic judge) is refused.
        var sameVendorErr = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "claude",
            ["goal"] = "Judge candidates",
            ["isolation"] = "read_only",
            ["permission"] = "plan",
            ["surface"] = "gui",
            ["source_snapshot_id"] = snapshotId,
            ["expect_independent_judge"] = true,
        }, expectError: true);
        Assert.Contains("same_vendor", Text(sameVendorErr, "error"), StringComparison.Ordinal);

        // Cross-vendor judge (anthropic parent -> codex openai judge) succeeds with planned/pending_first_prompt.
        var judge = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Judge candidates independently",
            ["isolation"] = "read_only",
            ["permission"] = "plan",
            ["surface"] = "gui",
            ["source_snapshot_id"] = snapshotId,
            ["expect_independent_judge"] = true,
        });

        var judgeInfo = Assert.IsType<JsonObject>(judge["independent_judge"]);
        Assert.Equal("planned", judgeInfo["status"]?.GetValue<string>());
        Assert.Equal("pending_first_prompt", judgeInfo["confirmation"]?.GetValue<string>());
        Assert.Equal("anthropic", judgeInfo["parent_vendor"]?.GetValue<string>());
        Assert.Equal("openai", judgeInfo["judge_vendor"]?.GetValue<string>());

        var judgeTaskId = Text(judge, "task_id");
        var judgeSessionId = Text(judge, "session_id");
        var judgeThreadId = Text(judge, "thread_id");
        var judgeDeliveryId = Text(judge, "delivery_id");

        _sessions.GetOrCreate(judgeSessionId, "codex").LaunchedEvidenceOverride =
            new CollabLaunchEvidence(null, null, null, null, ModelVendor: "openai", ModelVendorSource: "agent_catalog", Generation: 7);

        // Wrong generation, missing deliveryId, or live same-vendor override MUST NOT confirm.
        Assert.False(_handler.ConfirmIndependentJudgePromptWritten(
            judgeSessionId, judgeTaskId, judgeThreadId, judgeDeliveryId, sessionGeneration: 99));
        Assert.False(_handler.ConfirmIndependentJudgePromptWritten(
            judgeSessionId, judgeTaskId, judgeThreadId, deliveryId: null, sessionGeneration: 7));
        _sessions.GetOrCreate(judgeSessionId, "codex").LaunchedEvidenceOverride =
            new CollabLaunchEvidence(null, null, null, null, ModelVendor: "anthropic", ModelVendorSource: "managed_provider_metadata", Generation: 7);
        Assert.False(_handler.ConfirmIndependentJudgePromptWritten(
            judgeSessionId, judgeTaskId, judgeThreadId, judgeDeliveryId, sessionGeneration: 7));
        _sessions.GetOrCreate(judgeSessionId, "codex").LaunchedEvidenceOverride =
            new CollabLaunchEvidence(null, null, null, null, ModelVendor: "openai", ModelVendorSource: "agent_catalog", Generation: 7);

        // Failed ledger persistence MUST NOT publish positive confirmation.
        _handler.LedgerSaveOverrideForTests = static _ => false;
        try
        {
            var failedConfirm = _handler.ConfirmIndependentJudgePromptWritten(
                judgeSessionId, judgeTaskId, judgeThreadId, judgeDeliveryId, sessionGeneration: 7);
            Assert.False(failedConfirm);
        }
        finally
        {
            _handler.LedgerSaveOverrideForTests = null;
        }

        // Real transport prompt-write persists exactly ONE durable independent_judge_confirmed event.
        Assert.True(_handler.ConfirmIndependentJudgePromptWritten(
            judgeSessionId, judgeTaskId, judgeThreadId, judgeDeliveryId, sessionGeneration: 7));
        // Duplicate call is idempotent and does not emit a second event.
        Assert.True(_handler.ConfirmIndependentJudgePromptWritten(
            judgeSessionId, judgeTaskId, judgeThreadId, judgeDeliveryId, sessionGeneration: 7));

        var eventsResp = await CallAsync(_lead.Id, "await_events", new JsonObject
        {
            ["timeout_seconds"] = 0,
            ["after_seq"] = 0,
            ["task_id"] = judgeTaskId,
        });
        var events = Assert.IsType<JsonArray>(eventsResp["events"]);
        var confirmedEvent = Assert.Single(
            events.OfType<JsonObject>(),
            static e => string.Equals(e["kind"]?.GetValue<string>(), "independent_judge_confirmed", StringComparison.Ordinal));
        Assert.Equal(judgeTaskId, confirmedEvent["task_id"]?.GetValue<string>());
        Assert.Equal(judgeThreadId, confirmedEvent["thread_id"]?.GetValue<string>());
        Assert.Equal(judgeDeliveryId, confirmedEvent["delivery_id"]?.GetValue<string>());

        var payload = Assert.IsType<JsonObject>(confirmedEvent["payload"]);
        Assert.Equal("initial_prompt_submitted", payload["confirmation"]?.GetValue<string>());
        Assert.Equal("durable_before_publication", payload["persistence"]?.GetValue<string>());
        Assert.Equal("acp_jsonrpc_session_prompt_write_completed", payload["transport_milestone"]?.GetValue<string>());
        Assert.Equal(7L, payload["session_generation"]?.GetValue<long>());
    }

    private void InitRepository()
    {
        Assert.False(string.IsNullOrWhiteSpace(_git));
        Git(_repo, "init", "-b", "main");
        Git(_repo, "config", "user.email", "test@octopus.local");
        Git(_repo, "config", "user.name", "Octopus Test");
        Git(_repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "initial\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-m", "initial");
    }

    private string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(_git!)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("commit.gpgsign=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.hooksPath=/dev/null");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    private async Task<JsonObject> CallAsync(string callerId, string tool, JsonObject? args, bool expectError = false)
    {
        var result = await _handler.CallToolAsync(callerId, tool, args, Ct);
        var isError = result["isError"]?.GetValue<bool>() == true;
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal(expectError, isError);
        return isError ? new JsonObject { ["error"] = text } : JsonNode.Parse(text)!.AsObject();
    }

    private static string Text(JsonObject obj, string key) => obj[key]?.GetValue<string>() ?? "";

    private sealed class FakeEnv : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "" });
    }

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

        public FakeBridge GetOrCreate(string itemId, string agentId = "codex")
        {
            if (!_bridges.TryGetValue(itemId, out var bridge))
            {
                bridge = new FakeBridge(itemId, agentId);
                _bridges[itemId] = bridge;
            }

            return bridge;
        }

        public Func<Task>? CaptureForRelease(string itemId) => null;
        public Task WaitForReleaseAsync(string itemId) => Task.CompletedTask;
        public bool IsSessionRunning(string itemId) => _bridges.ContainsKey(itemId);
        public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => null;
        public IAgentConversationTarget? FindConversationTarget(string itemId) => null;
        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item) => GetOrCreate(item.Id, item.AgentId ?? "codex");
        public ICollabSessionBridge? FindCollabBridge(string itemId) => _bridges.GetValueOrDefault(itemId);
    }

    private sealed class FakeBridge(string itemId, string agentId) : ICollabSessionBridge
    {
        public CollabLaunchEvidence? LaunchedEvidenceOverride { get; set; }
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => itemId;
        public string WorkingDirectory => "";
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public CollabLaunchEvidence? LaunchedEvidence => LaunchedEvidenceOverride;
        public long? CurrentSessionGeneration => LaunchedEvidenceOverride?.Generation ?? 1;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }
}
