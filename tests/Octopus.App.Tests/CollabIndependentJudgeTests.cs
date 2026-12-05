using System.Diagnostics;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Vendor-independent judges and bounded artifact evidence handoff.</summary>
public sealed class CollabIndependentJudgeTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public CollabLaunchEvidence? LaunchedEvidence { get; set; }
        public long? CurrentSessionGeneration { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }
        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    private sealed class RepoFixture : IDisposable
    {
        public string Root { get; }
        public string Worktree { get; }
        public string Head { get; }
        public RepoFixture()
        {
            Root = Directory.CreateTempSubdirectory("independent-judge-repo-").FullName;
            Worktree = Root + "-feature";
            Git(Root, "init", "-q", "-b", "main");
            File.WriteAllText(Path.Combine(Root, "version"), "root\n");
            Git(Root, "add", "version");
            Git(Root, "commit", "-qm", "root");
            Git(Root, "worktree", "add", "-q", "-b", "feature", Worktree, "HEAD");
            File.WriteAllText(Path.Combine(Worktree, "version"), "feature\n");
            File.WriteAllText(Path.Combine(Worktree, "payload.txt"), "payload\n");
            Git(Worktree, "add", "version");
            Git(Worktree, "commit", "-qm", "feature");
            File.WriteAllText(Path.Combine(Worktree, "version"), "dirty\n");
            Head = Git(Worktree, "rev-parse", "HEAD").Trim();
        }
        public void Dispose()
        {
            try { Git(Root, "worktree", "remove", "--force", Worktree); } catch { }
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + description);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, ct);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private static CollabLaunchEvidence EvidenceWithVendor(
        string? workingDirectory,
        string? backendRef,
        string? vendor,
        string? vendorSource,
        long? generation = null,
        string? runtimeSessionId = null) =>
        new(null, workingDirectory, null, backendRef, null, false, vendor, vendorSource, generation, runtimeSessionId);

    private static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        string[] all = ["-c", "user.name=t", "-c", "user.email=t@invalid", "-c", "commit.gpgsign=false", .. args];
        foreach (var arg in all) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(20_000);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr}");
        return stdout;
    }

    private static JsonObject Body(JsonObject result)
    {
        if (result["content"] is not JsonArray content || content.Count == 0) return result;
        var text = content[0]!["text"]!.GetValue<string>();
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<(Project Project, ProjectItem Parent, RecordingBridge Bridge, CollabCoordinator Coordinator)> SetUpAsync(
        RepoFixture fixture, string parentAgent = "codex", string parentBackend = "account:default")
    {
        await Task.Yield();
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(fixture.Root);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = parentAgent, Title = "parent", Surface = AgentSurface.Gui, WorkingDirectory = fixture.Worktree };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        var parentVendor = parentBackend.StartsWith("provider:", StringComparison.Ordinal)
            ? null
            : parentAgent switch { "codex" => "openai", "claude" => "anthropic", _ => null };
        var bridge = new RecordingBridge(parent.Id, parentAgent, "parent", fixture.Worktree)
        {
            LaunchedEvidence = EvidenceWithVendor(fixture.Worktree, parentBackend, parentVendor, parentVendor is null ? null : "agent_catalog"),
        };
        coordinator.RegisterGuiSession(bridge);
        return (project, parent, bridge, coordinator);
    }

    private static JsonObject DelegateRequest(string target, string goal, string snapshotId, bool expectJudge)
    {
        var request = new JsonObject
        {
            ["target"] = target,
            ["goal"] = goal,
            ["surface"] = "gui",
            ["isolation"] = "read_only",
            ["source_snapshot_id"] = snapshotId,
        };
        if (expectJudge) request["expect_independent_judge"] = true;
        return request;
    }

    private static async Task<JsonObject> PrepareAsync(CollabCoordinator coordinator, string caller, CancellationToken ct) =>
        Body(await coordinator.CallToolAsync(caller, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = true }, ct));

    private static void HoldDelegatedGuiTurnsInFlight()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
            };
        };
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Provider_vendor_roundtrips_and_project_aware_rows_do_not_use_retired_live_evidence()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, bridge, coordinator) = await SetUpAsync(fixture);
        var providers = AppHost.Get<IModelProviderService>();
        var saved = await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "sim",
            Name = "offline",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "OpenAI",
        }, cancellationToken: ct);
        Assert.Equal("openai", saved.ModelVendor);
        Assert.Equal("openai", providers.Find("sim")?.ModelVendor);
        project.AgentBackends["claude"] = "provider:sim";

        JsonObject Row(string agent)
        {
            var peers = Body(coordinator.CallToolAsync(parent.Id, "list_peers", new JsonObject(), ct).Result);
            return peers["available_agents"]!.AsArray().Cast<JsonObject>().Single(row => row["agent_id"]!.GetValue<string>() == agent);
        }
        var claude = Row("claude");
        Assert.Equal("openai", claude["model_vendor"]?.GetValue<string>());
        Assert.Equal("managed_provider_metadata", claude["model_vendor_source"]?.GetValue<string>());

        bridge.LaunchedEvidence = new CollabLaunchEvidence(null, fixture.Worktree, null, "provider:sim");
        coordinator.UnregisterGuiSession(bridge);
        var peers = Body(await coordinator.CallToolAsync(parent.Id, "list_peers", new JsonObject(), ct));
        var self = peers["active_sessions"]!.AsArray().Cast<JsonObject>().Single(row => row["is_self"]!.GetValue<bool>());
        Assert.Null(self["model_vendor"]?.GetValue<string>());
        Assert.Equal("unknown", self["model_vendor_source"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Independent_judge_check_rejects_same_or_unknown_vendor_and_receipts_distinct_vendor()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();

        var distinct = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "judge distinct", pin, true), ct));
        Assert.Null(distinct["error"]);
        Assert.Equal("planned", distinct["independent_judge"]?["status"]?.GetValue<string>());
        Assert.Equal("openai", distinct["independent_judge"]?["parent_vendor"]?.GetValue<string>());
        Assert.Equal("anthropic", distinct["independent_judge"]?["judge_vendor"]?.GetValue<string>());

        var sameParent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "claude parent", Surface = AgentSurface.Gui, WorkingDirectory = fixture.Worktree };
        AppHost.Get<IProjectService>().AddItem(project, sameParent);
        var sameBridge = new RecordingBridge(sameParent.Id, "claude", "same parent", fixture.Worktree)
        {
            LaunchedEvidence = EvidenceWithVendor(fixture.Worktree, "account:default", "anthropic", "agent_catalog"),
        };
        coordinator.RegisterGuiSession(sameBridge);
        var before = project.Items.Count;
        var samePrepared = await PrepareAsync(coordinator, sameParent.Id, ct);
        var same = Body(await coordinator.CallToolAsync(sameParent.Id, "delegate_task", DelegateRequest("cc", "same vendor", samePrepared["snapshot_id"]!.GetValue<string>(), true), ct));
        Assert.Equal("independent_judge_unavailable", same["error"]?.GetValue<string>());
        Assert.Equal(before, project.Items.Count);

        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "drift-openai",
            Name = "drifted route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "openai",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:drift-openai";
        var beforeDriftedLaunch = project.Items.Count;
        var drifted = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "route drifted before dispatch", pin, true), ct));
        Assert.Equal("independent_judge_unavailable", drifted["error"]?.GetValue<string>());
        Assert.Equal("same_vendor", drifted["independent_judge"]?["reason"]?.GetValue<string>());
        Assert.Equal(beforeDriftedLaunch, project.Items.Count);

        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "blank",
            Name = "blank",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:blank";
        var unknown = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("claude", "unknown vendor", pin, true), ct));
        Assert.Equal("independent_judge_unavailable", unknown["error"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Unknown_parent_vendor_refuses_a_requested_independent_judge_without_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, bridge, coordinator) = await SetUpAsync(fixture, parentAgent: "opencode", parentBackend: "provider:missing");
        bridge.LaunchedEvidence = new CollabLaunchEvidence(null, fixture.Worktree, null, "provider:missing");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var before = project.Items.Count;
        var result = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "unknown parent", prepared["snapshot_id"]!.GetValue<string>(), true), ct));
        Assert.Equal("independent_judge_unavailable", result["error"]?.GetValue<string>());
        Assert.Equal("refused", result["independent_judge"]?["status"]?.GetValue<string>());
        Assert.Equal("parent_vendor_unknown", result["independent_judge"]?["reason"]?.GetValue<string>());
        Assert.Equal(before, project.Items.Count);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Live_parent_vendor_comes_from_launch_evidence_not_mutated_provider_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, bridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "provider:parent-route");
        bridge.LaunchedEvidence = EvidenceWithVendor(fixture.Worktree, "provider:parent-route", "openai", "managed_provider_metadata");
        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord { Id = "parent-route", Name = "parent route", Protocol = ProviderProtocol.Anthropic, BaseUrl = "http://127.0.0.1:1", ModelVendor = "anthropic" }, cancellationToken: ct);
        await providers.SaveAsync(new ModelProviderRecord { Id = "judge-route", Name = "judge route", Protocol = ProviderProtocol.Anthropic, BaseUrl = "http://127.0.0.1:1", ModelVendor = "anthropic" }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var result = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "parent relabeled after launch", prepared["snapshot_id"]!.GetValue<string>(), true), ct));
        Assert.Null(result["error"]);
        Assert.Equal("openai", result["independent_judge"]?["parent_vendor"]?.GetValue<string>());
        Assert.Equal("planned", result["independent_judge"]?["status"]?.GetValue<string>());
        Assert.Equal("pending_first_prompt", result["independent_judge"]?["confirmation"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Independent_judge_flag_is_refused_before_shared_or_existing_delivery()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var existing = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "existing", Surface = AgentSurface.Gui, WorkingDirectory = fixture.Worktree };
        AppHost.Get<IProjectService>().AddItem(project, existing);
        var bridge = new RecordingBridge(existing.Id, "codex", "existing", fixture.Worktree);
        coordinator.RegisterGuiSession(bridge);
        foreach (var target in new[] { "codex", existing.Id })
        {
            var result = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
            {
                ["target"] = target,
                ["goal"] = "unpinned judge",
                ["surface"] = "gui",
                ["isolation"] = "shared",
                ["expect_independent_judge"] = true,
            }, ct));
            Assert.Equal("independent_judge_unavailable", result["error"]?.GetValue<string>());
        }
        Assert.Empty(bridge.DeliveredPrompts);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Named_independent_judge_retry_is_guarded_before_reuse_or_batch_side_effects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();

        const string key = "independent-judge-seat";
        var ordinary = DelegateRequest("cc", "guarded retry seat", pin, false);
        ordinary["dedup_key"] = key;
        var ordinaryResult = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", ordinary, ct));
        Assert.Null(ordinaryResult["error"]);
        var itemCount = project.Items.Count;

        var opened = Body(await coordinator.CallToolAsync(parent.Id, "batch_open", new JsonObject
        {
            ["title"] = "judge retry side effects",
            ["join_policy"] = "manual",
        }, ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var judgeRetry = DelegateRequest("cc", "guarded retry seat", pin, true);
        judgeRetry["dedup_key"] = key;
        judgeRetry["batch_id"] = batchId;
        var refused = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", judgeRetry, ct));
        Assert.Equal("independent_judge_unavailable", refused["error"]?.GetValue<string>());
        Assert.Null(refused["deduplicated"]);
        Assert.Equal(itemCount, project.Items.Count);

        var sealRefusal = await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        Assert.Contains("has no members", sealRefusal["content"]![0]!["text"]!.GetValue<string>());

        const string judgeKey = "independent-judge-original";
        var judgeRequest = DelegateRequest("cc", "guarded original judge", pin, true);
        judgeRequest["dedup_key"] = judgeKey;
        var originalJudge = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", judgeRequest, ct));
        Assert.Null(originalJudge["error"]);
        Assert.Equal("planned", originalJudge["independent_judge"]?["status"]?.GetValue<string>());
        var judgeItemCount = project.Items.Count;

        var idempotent = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", judgeRequest, ct));
        Assert.Null(idempotent["error"]);
        Assert.True(idempotent["deduplicated"]?.GetValue<bool>());
        Assert.Equal(originalJudge["task_id"]!.GetValue<string>(), idempotent["task_id"]!.GetValue<string>());
        Assert.Equal("planned", idempotent["independent_judge"]?["status"]?.GetValue<string>());
        Assert.Equal("pending_first_prompt", idempotent["independent_judge"]?["confirmation"]?.GetValue<string>());
        Assert.Equal(judgeItemCount, project.Items.Count);

        var ordinaryPolicyRetry = DelegateRequest("cc", "guarded original judge", pin, false);
        ordinaryPolicyRetry["dedup_key"] = judgeKey;
        var policyMismatch = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", ordinaryPolicyRetry, ct));
        Assert.NotNull(policyMismatch["error"]);
        Assert.Null(policyMismatch["deduplicated"]);
        Assert.Equal(judgeItemCount, project.Items.Count);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Artifact_read_refuses_a_stale_workspace_object_even_at_the_same_path()
    {
        if (!OwnedDirectoryReader.IsSupported) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        Assert.Null(candidate["error"]);
        var taskId = candidate["task_id"]!.GetValue<string>();
        var originalRoot = candidate["working_directory"]!.GetValue<string>();
        File.WriteAllText(Path.Combine(originalRoot, "design.txt"), "stable object artifact\n");
        var child = project.Items.Single(item => item.Id == candidate["session_id"]!.GetValue<string>());
        var workspace = project.Workspaces.Single(item => item.Id == child.WorkspaceId);
        var index = project.Workspaces.IndexOf(workspace);

        project.Workspaces[index] = new ProjectWorkspace
        {
            Id = workspace.Id,
            Name = workspace.Name,
            Branch = workspace.Branch,
            BaseRef = workspace.BaseRef,
            Path = workspace.Path,
            IsDelegated = workspace.IsDelegated,
            InitialHead = workspace.InitialHead,
        };
        var stale = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
        Assert.Equal("artifact_unavailable", stale["error"]?.GetValue<string>());

        project.Workspaces[index] = workspace;
        var recovered = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
        Assert.Equal("stable object artifact\n", recovered["content"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Artifact_read_refuses_same_path_directory_replacement()
    {
        if (!OwnedDirectoryReader.IsSupported) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        Assert.Null(candidate["error"]);
        var taskId = candidate["task_id"]!.GetValue<string>();
        var originalRoot = candidate["working_directory"]!.GetValue<string>();
        File.WriteAllText(Path.Combine(originalRoot, "design.txt"), "original object artifact\n");

        var before = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
        Assert.Equal("original object artifact\n", before["content"]?.GetValue<string>());

        var parkedRoot = originalRoot + "-parked-real";
        var replacementSource = originalRoot + "-replacement-real";
        Directory.Move(originalRoot, parkedRoot);
        Directory.CreateDirectory(replacementSource);
        File.WriteAllText(Path.Combine(replacementSource, "design.txt"), "replacement object artifact\n");
        Directory.Move(replacementSource, originalRoot);
        try
        {
            var replaced = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
            Assert.Equal("artifact_unavailable", replaced["error"]?.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(originalRoot)) Directory.Move(originalRoot, replacementSource);
            if (Directory.Exists(parkedRoot)) Directory.Move(parkedRoot, originalRoot);
            try { Directory.Delete(replacementSource, true); } catch (IOException) { }
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Artifact_read_fails_closed_where_os_support_is_unverified()
    {
        if (OwnedDirectoryReader.IsSupported) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (_, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        Assert.Null(candidate["error"]);
        var read = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = candidate["task_id"]!.GetValue<string>(), ["path"] = "tracked.txt" }, ct));
        Assert.Equal("artifact_unavailable", read["error"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Artifact_read_accepts_a_stable_alias_of_the_same_workspace_object()
    {
        if (!OwnedDirectoryReader.IsSupported) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        Assert.Null(candidate["error"]);
        var taskId = candidate["task_id"]!.GetValue<string>();
        var root = candidate["working_directory"]!.GetValue<string>();
        File.WriteAllText(Path.Combine(root, "design.txt"), "aliased artifact\n");
        var child = project.Items.Single(item => item.Id == candidate["session_id"]!.GetValue<string>());
        var workspace = project.Workspaces.Single(item => item.Id == child.WorkspaceId);
        var alias = root + "-alias";
        Directory.CreateSymbolicLink(alias, root);
        workspace.Path = alias;
        try
        {
            var read = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
            Assert.Equal("aliased artifact\n", read["content"]?.GetValue<string>());
        }
        finally
        {
            workspace.Path = root;
            try { Directory.Delete(alias); } catch (IOException) { }
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Artifact_read_refuses_a_special_file_without_blocking()
    {
        if (!OwnedDirectoryReader.IsSupported || OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        Assert.Null(candidate["error"]);
        var taskId = candidate["task_id"]!.GetValue<string>();
        var root = candidate["working_directory"]!.GetValue<string>();
        var fifo = Path.Combine(root, "artifact.fifo");
        using (var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", fifo) { RedirectStandardError = true })!)
        {
            mkfifo.WaitForExit(5_000);
            Assert.Equal(0, mkfifo.ExitCode);
        }

        var readTask = Task.Run(() => coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "artifact.fifo" }, ct), ct);
        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(2), ct));
        if (!ReferenceEquals(completed, readTask))
        {
            // Let the inherited blocking open complete so the failing Red run does not strand a thread-pool worker.
            using var opener = Process.Start(new ProcessStartInfo("/bin/sh", $"-c 'printf x > \"{fifo}\"'") { RedirectStandardError = true })!;
            opener.WaitForExit(5_000);
            await readTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.Fail("read_delegated_artifact blocked while opening a non-regular artifact file");
        }
        var read = Body(await readTask);
        Assert.Equal("artifact_unavailable", read["error"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Named_independent_judge_retry_binds_the_key_to_first_prompt_context()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();

        var original = DelegateRequest("cc", "judge with prompt context", pin, true);
        original["dedup_key"] = "judge-context-key";
        original["title"] = "original judge title";
        original["context_files"] = new JsonArray("design.txt");
        var first = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", original, ct));
        Assert.Null(first["error"]);
        var itemCount = project.Items.Count;

        var exact = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", original, ct));
        Assert.True(exact["deduplicated"]?.GetValue<bool>());
        Assert.Equal(itemCount, project.Items.Count);

        var changedContext = DelegateRequest("cc", "judge with prompt context", pin, true);
        changedContext["dedup_key"] = "judge-context-key";
        changedContext["title"] = "original judge title";
        changedContext["context_files"] = new JsonArray("other.txt");
        var changed = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", changedContext, ct));
        Assert.NotNull(changed["error"]);
        Assert.Null(changed["deduplicated"]);
        Assert.Equal(itemCount, project.Items.Count);

        var changedTitle = DelegateRequest("cc", "judge with prompt context", pin, true);
        changedTitle["dedup_key"] = "judge-context-key";
        changedTitle["title"] = "changed judge title";
        changedTitle["context_files"] = new JsonArray("design.txt");
        var titleMismatch = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", changedTitle, ct));
        Assert.NotNull(titleMismatch["error"]);
        Assert.Null(titleMismatch["deduplicated"]);
        Assert.Equal(itemCount, project.Items.Count);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Post_claim_budget_refusal_does_not_publish_judge_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (_, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var startEntered = new ManualResetEventSlim();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.ConfigureNext = session =>
        {
            session.StartEntered = startEntered;
            session.StartGate = startGate;
            session.PromptHandler = async (_, _, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
            };
        };
        var judge = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "budget blocked judge", pin, true), ct));
        Assert.Null(judge["error"]);
        await WaitUntilAsync(() => startEntered.IsSet, "judge startup before the first prompt", ct);

        var guard = AppHost.Get<IUsageBudgetGuard>();
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 1.0,
            Action = UsageBudgetActions.PauseBackgroundOnly,
        });
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 2.0, WeekUsd: 2.0, MonthUsd: 2.0));
        startGate.TrySetResult();
        await WaitUntilAsync(() => factory.Created.Count > 0 && factory.Created[^1].StartCount > 0, "the fake session startup to finish", ct);
        // Give the pump ample time to claim and process the initial delivery: a pre-submission confirmation
        // (the R5 defect) appears within this window even though the budget blocks the prompt itself.
        var leaked = false;
        try
        {
            await WaitUntilAsync(() =>
            {
                if (factory.Created[^1].SentPrompts.Count > 0) return true;
                var probe = Body(coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
                {
                    ["after_seq"] = 0,
                    ["ids"] = new JsonArray(JsonValue.Create(judge["task_id"]!.GetValue<string>())),
                }, ct).Result);
                return probe["events"]!.AsArray().Cast<JsonObject>().Any(e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
            }, "no judge prompt or confirmation within the settling window", ct);
            leaked = true;
        }
        catch (TimeoutException)
        {
            leaked = false;
        }
        Assert.False(leaked, "a budget-blocked judge produced a prompt or a positive confirmation");
        Assert.Empty(factory.Created[^1].SentPrompts);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Artifact_read_uses_delegation_workspace_identity_not_current_item_directory()
    {
        if (!OwnedDirectoryReader.IsSupported) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        var taskId = candidate["task_id"]!.GetValue<string>();
        var originalRoot = candidate["working_directory"]!.GetValue<string>();
        File.WriteAllText(Path.Combine(originalRoot, "design.txt"), "original artifact\n");
        var child = project.Items.Single(item => item.Id == candidate["session_id"]!.GetValue<string>());
        var moved = Directory.CreateTempSubdirectory("artifact-moved-").FullName;
        File.WriteAllText(Path.Combine(moved, "design.txt"), "wrong mutable directory\n");
        child.WorkingDirectory = moved;
        var read = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
        Assert.Equal("original artifact\n", read["content"]?.GetValue<string>());
        Assert.Equal(taskId, read["task_id"]?.GetValue<string>());
        Assert.Equal("codex", read["target_agent_id"]?.GetValue<string>());

        var shared = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "ordinary shared candidate",
            ["surface"] = "gui",
            ["isolation"] = "shared",
        }, ct));
        if (shared["error"] is null)
        {
            var unapproved = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = shared["task_id"]!.GetValue<string>(), ["path"] = "version" }, ct));
            Assert.Equal("artifact_unavailable", unapproved["error"]?.GetValue<string>());
        }

        child.WorkingDirectory = originalRoot;
        var hidden = Directory.CreateTempSubdirectory("artifact-hidden-").FullName;
        File.WriteAllText(Path.Combine(hidden, "design.txt"), "replaced root\n");
        var parkedRoot = originalRoot + "-parked";
        Directory.Move(originalRoot, parkedRoot);
        File.CreateSymbolicLink(originalRoot, hidden);
        var replaced = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject { ["task_id"] = taskId, ["path"] = "design.txt" }, ct));
        Assert.Equal("artifact_unavailable", replaced["error"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Read_delegated_artifact_returns_bounded_verified_content_and_refuses_foreign_or_unsafe_paths()
    {
        if (!OwnedDirectoryReader.IsSupported) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var candidate = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "candidate",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = prepared["snapshot_id"]!.GetValue<string>(),
        }, ct));
        Assert.Null(candidate["error"]);
        const string artifactName = "design..revision.txt";
        var path = Path.Combine(candidate["working_directory"]!.GetValue<string>(), artifactName);
        File.WriteAllText(path, "candidate artifact\n");

        var read = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = candidate["task_id"]!.GetValue<string>(),
            ["path"] = artifactName,
        }, ct));
        Assert.Equal("candidate artifact\n", read["content"]?.GetValue<string>());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("candidate artifact\n"))).ToLowerInvariant(), read["sha256"]?.GetValue<string>());
        Assert.Equal(artifactName, read["path"]?.GetValue<string>());

        foreach (var bad in new[] { "../version", "/etc/passwd", ".git/config", "nested/../escape", "invalid\0name" })
        {
            var refused = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject
            {
                ["task_id"] = candidate["task_id"]!.GetValue<string>(),
                ["path"] = bad,
            }, ct));
            Assert.Equal("artifact_unavailable", refused["error"]?.GetValue<string>());
        }

        var outsider = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "outsider", Surface = AgentSurface.Gui, WorkingDirectory = fixture.Worktree };
        AppHost.Get<IProjectService>().AddItem(project, outsider);
        coordinator.RegisterGuiSession(new RecordingBridge(outsider.Id, "codex", "outsider", fixture.Worktree));
        var foreign = Body(await coordinator.CallToolAsync(outsider.Id, "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = candidate["task_id"]!.GetValue<string>(),
            ["path"] = artifactName,
        }, ct));
        Assert.Equal("artifact_unavailable", foreign["error"]?.GetValue<string>());

        var outside = Path.Combine(fixture.Worktree, "outside.txt");
        File.WriteAllText(outside, "not delegate evidence");
        File.CreateSymbolicLink(Path.Combine(candidate["working_directory"]!.GetValue<string>(), "linked.txt"), outside);
        var symlink = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = candidate["task_id"]!.GetValue<string>(),
            ["path"] = "linked.txt",
        }, ct));
        Assert.Equal("artifact_unavailable", symlink["error"]?.GetValue<string>());

        var largePath = Path.Combine(candidate["working_directory"]!.GetValue<string>(), "large.bin");
        File.WriteAllBytes(largePath, new byte[270 * 1024]);
        foreach (var maxBytes in new int?[] { null, 1024, 300 * 1024 })
        {
            var request = new JsonObject
            {
                ["task_id"] = candidate["task_id"]!.GetValue<string>(),
                ["path"] = "large.bin",
            };
            if (maxBytes is not null) request["max_bytes"] = maxBytes.Value;
            var large = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", request, ct));
            Assert.Equal("artifact_unavailable", large["error"]?.GetValue<string>());
        }

        var binaryPath = Path.Combine(candidate["working_directory"]!.GetValue<string>(), "binary.bin");
        var binaryBytes = new byte[] { 0, 1, 2, 255 };
        File.WriteAllBytes(binaryPath, binaryBytes);
        var binary = Body(await coordinator.CallToolAsync(parent.Id, "read_delegated_artifact", new JsonObject
        {
            ["task_id"] = candidate["task_id"]!.GetValue<string>(),
            ["path"] = "binary.bin",
        }, ct));
        Assert.Equal("base64", binary["encoding"]?.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(binaryBytes), binary["content_base64"]?.GetValue<string>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Provider_vendor_metadata_survives_real_store_save_and_reload()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("provider-vendor-store-").FullName;
        try
        {
            var paths = new TestPaths(root);
            var first = new ModelProviderService(new JsonProviderStore(paths), new MemorySecretStore());
            var saved = await first.SaveAsync(new ModelProviderRecord
            {
                Id = "synthetic",
                Name = "synthetic offline",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "http://127.0.0.1:1",
                ModelVendor = " OpenAI ",
            }, cancellationToken: ct);
            Assert.Equal("openai", saved.ModelVendor);

            var reloadedStore = new JsonProviderStore(paths);
            reloadedStore.Load();
            var reloaded = new ModelProviderService(reloadedStore, new MemorySecretStore()).Find("synthetic");
            Assert.Equal("openai", reloaded?.ModelVendor);
            var persisted = Assert.Single(reloadedStore.Current.Providers);
            Assert.Equal("openai", persisted.ModelVendor);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task First_prompt_probe_pins_distinct_judge_backend_and_blocks_vendor_drift_during_startup()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "judge-route",
            Name = "judge route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "anthropic",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var factory = AppHost.Get<FakeAcpSessionFactory>();

        var positivePrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.ConfigureNext = session => session.PromptHandler = (_, _, _, _) =>
        {
            positivePrompt.TrySetResult();
            return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
        };
        var positive = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "positive pinned judge", pin, true), ct));
        Assert.Null(positive["error"]);
        Assert.Equal("planned", positive["independent_judge"]?["status"]?.GetValue<string>());
        var positiveChild = project.Items.Single(item => item.Id == positive["session_id"]!.GetValue<string>());
        Assert.Equal("provider:judge-route", positiveChild.Launch?.BackendRef);
        project.AgentBackends["claude"] = "account:default";
        await positivePrompt.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
        Assert.Single(factory.Created[^1].SentPrompts);
        Assert.Contains("plan", factory.Created[^1].SetModes);

        var positiveTaskId = positive["task_id"]!.GetValue<string>();
        JsonObject? durable = null;
        await WaitUntilAsync(() =>
        {
            durable = Body(coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
            {
                ["after_seq"] = 0,
                ["ids"] = new JsonArray(JsonValue.Create(positiveTaskId)),
            }, ct).Result);
            return durable["events"]!.AsArray().Cast<JsonObject>().Any(e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
        }, "the durable independent-judge confirmation to publish after the prompt write", ct);
        var confirmation = Assert.Single(durable!["events"]!.AsArray().Cast<JsonObject>(), e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
        Assert.Equal(positiveTaskId, confirmation["task_id"]?.GetValue<string>());
        Assert.Equal(positive["delivery_id"]!.GetValue<string>(), confirmation["delivery_id"]?.GetValue<string>());
        Assert.Equal(positive["thread_id"]!.GetValue<string>(), confirmation["thread_id"]?.GetValue<string>());
        var confirmationPayload = confirmation["payload"]!.AsObject();
        Assert.Equal("initial_prompt_submitted", confirmationPayload["confirmation"]?.GetValue<string>());
        Assert.Equal("acp_jsonrpc_session_prompt_write_completed", confirmationPayload["transport_milestone"]?.GetValue<string>());
        Assert.Equal("durable_before_publication", confirmationPayload["persistence"]?.GetValue<string>());
        Assert.Equal("openai", confirmationPayload["parent_vendor"]?.GetValue<string>());
        Assert.Equal("anthropic", confirmationPayload["judge_vendor"]?.GetValue<string>());
        Assert.True(confirmationPayload["session_generation"]?.GetValue<long>() > 0);

        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "judge-route",
            Name = "judge route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "anthropic",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";
        var startEntered = new ManualResetEventSlim();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var negativePrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.ConfigureNext = session =>
        {
            session.StartEntered = startEntered;
            session.StartGate = startGate;
            session.PromptHandler = (_, _, _, _) =>
            {
                negativePrompt.TrySetResult();
                return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
            };
        };
        var negative = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "drifting judge", pin, true), ct));
        Assert.Null(negative["error"]);
        await WaitUntilAsync(() => startEntered.IsSet, "judge ACP startup to reach the deterministic gate", ct);
        var negativeChildId = negative["session_id"]!.GetValue<string>();
        var violation = coordinator.ValidateIndependentJudgeLaunch(
            negativeChildId,
            EvidenceWithVendor(null, "provider:judge-route", "openai", "managed_provider_metadata"));
        Assert.Contains("dispatch-planned vendor", violation);
        startGate.TrySetResult();
        await WaitUntilAsync(
            () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == negative["task_id"]!.GetValue<string>() && task.Status == CollabTaskStatus.Failed),
            "the drifted judge task to fail before its first prompt",
            ct);
        Assert.Empty(factory.Created[^1].SentPrompts);
        Assert.False(negativePrompt.Task.IsCompleted);
        var negativeDurable = Body(await coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
        {
            ["after_seq"] = 0,
            ["ids"] = new JsonArray(JsonValue.Create(negative["task_id"]!.GetValue<string>())),
        }, ct));
        Assert.DoesNotContain(negativeDurable["events"]!.AsArray().Cast<JsonObject>(), e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
    }

    private static async Task<bool> PumpUntilAsync(Func<bool> condition, int milliseconds, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, ct);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private async Task<(JsonObject Receipt, FakeAcpSession Session)> DelegateJudgeWithCapturedWriteAsync(
        Project project, ProjectItem parent, CollabCoordinator coordinator, string pin, string goal, CancellationToken ct, bool holdInFlight = false, JsonObject? requestOverride = null)
    {
        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "judge-route",
            Name = "judge route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "anthropic",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.DeferSubmissionCallback = true;
            session.PromptHandler = async (_, _, _, token) =>
            {
                if (holdInFlight) await Task.Delay(Timeout.Infinite, token);
                return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" };
            };
        };
        var receipt = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", requestOverride ?? DelegateRequest("cc", goal, pin, true), ct));
        Assert.Null(receipt["error"]);
        Assert.Equal("planned", receipt["independent_judge"]?["status"]?.GetValue<string>());
        await WaitUntilAsync(
            () => factory.Created.Count > 0 && factory.Created[^1].SentPrompts.Count > 0 && factory.Created[^1].StoredSubmissionCallback is not null,
            "the judge initial prompt write with its captured submission callback",
            ct);
        return (receipt, factory.Created[^1]);
    }

    private static bool ConfirmationVisible(CollabCoordinator coordinator, string parentId, string taskId, CancellationToken ct)
    {
        var events = Body(coordinator.CallToolAsync(parentId, "await_events", new JsonObject
        {
            ["after_seq"] = 0,
            ["ids"] = new JsonArray(JsonValue.Create(taskId)),
            ["timeout_ms"] = 0,
        }, ct).Result);
        return events["events"]!.AsArray().Cast<JsonObject>().Any(e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_fast_judge_report_cannot_prevent_recording_the_eligible_prompt_write()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, parentBridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "fast reporting judge", ct);
        var taskId = receipt["task_id"]!.GetValue<string>();

        // No premature publication: the write callback has not run, so nothing may be visible yet.
        Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));

        // The judge settles fast, but success is evidence-gated: before the delayed write callback the
        // implicit report is retained without projecting a completed task or thread reply.
        var withheld = await PumpUntilAsync(
            () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Completed),
            700,
            ct);
        Assert.False(withheld, "a fast judge report must not complete the task before durable write confirmation");
        Assert.Contains(coordinator.GetTasksForItem(parent.Id), task => task.TaskId == taskId && task.Status == CollabTaskStatus.Running);
        Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));

        // The transport write callback, delayed behind the report, still proves an eligible write; durable
        // confirmation then releases the exact ordinary report completion path.
        session.StoredSubmissionCallback!.Invoke();
        var published = await PumpUntilAsync(() => ConfirmationVisible(coordinator, parent.Id, taskId, ct), 4000, ct);
        Assert.True(published, "the eligible write must be recorded even though the fast report arrived first");
        await WaitUntilAsync(
            () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Completed),
            "durable confirmation to release the withheld fast report",
            ct);

        // A replayed write signal publishes nothing twice: exactly one durable confirmation exists.
        session.StoredSubmissionCallback!.Invoke();
        await PumpUntilAsync(() => false, 700, ct);
        var events = Body(await coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
        {
            ["after_seq"] = 0,
            ["ids"] = new JsonArray(JsonValue.Create(taskId)),
            ["timeout_ms"] = 0,
        }, ct));
        Assert.Single(events["events"]!.AsArray().Cast<JsonObject>(), e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_write_signal_without_originating_authority_can_never_confirm()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, _) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "unqualified write judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();

        // A write signal that carries no immutable originating generation is unqualified and must never confirm.
        coordinator.ConfirmIndependentJudgePromptWritten(
            childId,
            taskId,
            receipt["thread_id"]!.GetValue<string>(),
            receipt["delivery_id"]!.GetValue<string>());
        var published = await PumpUntilAsync(() => ConfirmationVisible(coordinator, parent.Id, taskId, ct), 1500, ct);
        Assert.False(published, "an unqualified write signal must never publish judge confirmation");
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_failed_confirmation_save_uses_ordinary_cleanup_and_leaves_no_durable_trace()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, parentBridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "doomed save judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();

        var storePath = AppHost.Get<CollabStateStore>().FilePath;
        var storeDir = Path.GetDirectoryName(storePath)!;
        const UnixFileMode readOnlyDir = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        const UnixFileMode writableDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(storeDir);
        File.SetUnixFileMode(storeDir, readOnlyDir);
        try
        {
            session.StoredSubmissionCallback!.Invoke();
            var failed = await PumpUntilAsync(
                () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Failed),
                4000,
                ct);
            Assert.True(failed, "a failed durable save must fail the judge task rather than stranding it");

            // Ordinary cleanup contract: the exact delivery is drained and its thread is closed.
            var threadClosed = await PumpUntilAsync(() =>
            {
                var thread = coordinator.FindThread(threadId);
                return thread is not null && thread.Status != CollabThreadStatus.Active;
            }, 2000, ct);
            Assert.True(threadClosed, "a failed confirmation save must close the delivery thread through the ordinary cleanup contract");

            Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
        }
        finally
        {
            File.SetUnixFileMode(storeDir, writableDir);
        }

        // A later successful save followed by a reload must never resurrect the rejected event.
        var followup = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "unrelated later traffic",
            ["surface"] = "gui",
            ["isolation"] = "shared",
        }, ct));
        Assert.Null(followup["error"]);
        var saved = await PumpUntilAsync(() =>
        {
            if (!File.Exists(storePath)) return false;
            try { return File.ReadAllText(storePath).Contains("unrelated later traffic", StringComparison.Ordinal); }
            catch (IOException) { return false; }
        }, 4000, ct);
        Assert.True(saved, "the repaired store must persist later ledger traffic");
        var persisted = File.ReadAllText(storePath);
        Assert.DoesNotContain("independent_judge_confirmed", persisted, StringComparison.Ordinal);

        using (var reloaded = new CollabLedger(AppHost.Get<CollabStateStore>()))
        {
            reloaded.Restore();
            lock (reloaded.Gate)
            {
                Assert.DoesNotContain(reloaded.Inbox, e => e.Kind == "independent_judge_confirmed");
            }
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Named_judge_retry_normalizes_the_effective_title_before_matching()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();

        const string key = "independent-judge-title-seat";
        var original = DelegateRequest("cc", "normalized title judge", pin, true);
        original["dedup_key"] = key;
        original["title"] = "  Independent Judge Retry Seat  ";
        var originalResult = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", original, ct));
        Assert.Null(originalResult["error"]);
        Assert.Equal("planned", originalResult["independent_judge"]?["status"]?.GetValue<string>());
        var itemCount = project.Items.Count;

        // The effective title is trimmed at creation, so an exact retry in trimmed form matches the same seat.
        var retry = DelegateRequest("cc", "normalized title judge", pin, true);
        retry["dedup_key"] = key;
        retry["title"] = "Independent Judge Retry Seat";
        var deduplicated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", retry, ct));
        Assert.Null(deduplicated["error"]);
        Assert.True(deduplicated["deduplicated"]?.GetValue<bool>());
        Assert.Equal(originalResult["task_id"]!.GetValue<string>(), deduplicated["task_id"]!.GetValue<string>());
        Assert.Equal(itemCount, project.Items.Count);
    }
    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_reconnect_retiring_the_runtime_during_the_write_cannot_confirm_the_stale_generation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "reconnect race judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();

        // A reconnect on the same session instance retires the runtime: the generation counter moves forward.
        // The write that completed on the retired runtime carries the old generation and must never confirm,
        // even though the numeric pin matches the validation record and the instance is still registered.
        var vmField = typeof(AgentGuiTabViewModel).GetField("ActiveTabModels", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var table = (System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<AgentGuiTabViewModel>>)vmField!.GetValue(null)!;
        AgentGuiTabViewModel? maybeVm = null;
        var found = table.TryGetValue(childId, out var weak) && weak.TryGetTarget(out maybeVm);
        Assert.True(found, "the child judge VM is tracked");
        var vm = maybeVm!;
        var generationField = typeof(AgentGuiTabViewModel).GetField("_credentialSessionGeneration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var before = (long)generationField!.GetValue(vm)!;
        generationField.SetValue(vm, before + 1);

        session.StoredSubmissionCallback!.Invoke();
        await WaitUntilAsync(
            () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Failed),
            "a retired runtime's unconfirmed task to fail",
            ct);
        Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_replaced_registration_during_the_confirmation_transaction_cannot_publish()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "replacement race judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();

        // Replace the registered session inside the commit staging boundary itself. The production registry is
        // serialized with authority validation; this private synthetic hook proves that even a replacement at the
        // latest selected boundary cannot borrow the original bridge's completed write.
        var replacement = new RecordingBridge(childId, "claude", "replacement", fixture.Worktree);
        var sessionsField = typeof(CollabCoordinator).GetField("_sessions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(sessionsField);
        var registry = sessionsField!.GetValue(coordinator);
        var register = sessionsField.FieldType.GetMethod("Register");
        Assert.NotNull(register);
        var replacements = 0;
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            OnCommitStage = () =>
            {
                if (Interlocked.Exchange(ref replacements, 1) == 0)
                {
                    register!.Invoke(registry, [replacement]);
                }
            },
        };
        try
        {
            session.StoredSubmissionCallback!.Invoke();
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Failed),
                "the revoked confirmation claim to fail its task",
                ct);
            Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
            Assert.Equal(1, replacements);
        }
        finally
        {
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_fast_report_interleaved_with_a_failed_confirmation_save_never_leaves_a_successful_outcome()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();

        var releaseTurn = new TaskCompletionSource();
        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "judge-route",
            Name = "judge route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "anthropic",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.DeferSubmissionCallback = true;
            session.PromptHandler = async (_, _, _, token) =>
            {
                await releaseTurn.Task.WaitAsync(token);
                return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" };
            };
        };
        var receipt = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "interleaved failure judge", pin, true), ct));
        Assert.Null(receipt["error"]);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        await WaitUntilAsync(
            () => factory.Created.Count > 0 && factory.Created[^1].StoredSubmissionCallback is not null,
            "the judge initial prompt write with its captured submission callback",
            ct);
        var session = factory.Created[^1];

        var storePath = AppHost.Get<CollabStateStore>().FilePath;
        var storeDir = Path.GetDirectoryName(storePath)!;
        const UnixFileMode readOnlyDir = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        const UnixFileMode writableDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(storeDir);
        File.SetUnixFileMode(storeDir, readOnlyDir);
        try
        {
            // Capture the eligible write first (the confirmation transaction starts and its save will fail),
            // then let the fast implicit end-turn report settle while the transaction is still in flight.
            session.StoredSubmissionCallback!.Invoke();
            releaseTurn.TrySetResult();
            var failed = await PumpUntilAsync(
                () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Failed),
                5000,
                ct);
            Assert.True(failed, "a judge outcome whose required confirmation save failed must fail through ordinary cleanup, never complete successfully");
            Assert.False(
                coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Completed),
                "a missing required confirmation cannot leave a successful judge outcome");
            var threadClosed = await PumpUntilAsync(() =>
            {
                var thread = coordinator.FindThread(threadId);
                return thread is not null && thread.Status != CollabThreadStatus.Active;
            }, 2000, ct);
            Assert.True(threadClosed, "the failed confirmation must close the delivery thread through the ordinary cleanup contract");
            Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
        }
        finally
        {
            File.SetUnixFileMode(storeDir, writableDir);
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_confirmation_exception_fails_the_delivery_and_does_not_acknowledge_the_waiting_report()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "judge store exception", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();
        var report = new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = receipt["delivery_id"]!.GetValue<string>(),
            ["message"] = "This verdict requires durable confirmation.",
            ["status"] = "agreed",
        };
        var submission = coordinator.CallToolAsync(childId, "reply_thread", report, ct);
        Assert.False(submission.IsCompleted);
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            OnCommitStage = () => throw new InvalidOperationException("Synthetic confirmation fault."),
        };
        try
        {
            session.StoredSubmissionCallback!.Invoke();

            var response = Body(await submission.WaitAsync(TimeSpan.FromSeconds(8), ct));
            Assert.Equal("independent_judge_unavailable", response["error"]?.GetValue<string>());
            Assert.Null(response["recorded"]);
            Assert.Contains(coordinator.GetTasksForItem(parent.Id), task => task.TaskId == taskId && task.Status == CollabTaskStatus.Failed);
            Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
            var retryReport = (JsonObject)report.DeepClone();
            retryReport["idempotency_key"] = "after-failed-confirmation";
            var retry = Body(await coordinator.CallToolAsync(childId, "reply_thread", retryReport, ct));
            Assert.Equal("independent_judge_unavailable", retry["error"]?.GetValue<string>());
            Assert.Null(retry["recorded"]);
            Assert.DoesNotContain(coordinator.FindThread(threadId)!.Messages, message => message.Outcome == CollabResults.Agreed);
        }
        finally
        {
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Named_judge_retry_binds_the_effective_configuration_snapshot_within_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        settings.Update(model => model.Agents.DefaultModel = "eff-model-1");

        const string key = "independent-judge-effective-config";
        var original = DelegateRequest("cc", "effective config judge", pin, true);
        original["dedup_key"] = key;
        var originalResult = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", original, ct));
        Assert.Null(originalResult["error"]);
        Assert.Equal("planned", originalResult["independent_judge"]?["status"]?.GetValue<string>());
        var itemCount = project.Items.Count;

        // An explicit retry value equal to the omitted global default resolves to the same effective snapshot:
        // it matches the same seat idempotently with no new session.
        var equivalent = DelegateRequest("cc", "effective config judge", pin, true);
        equivalent["dedup_key"] = key;
        equivalent["model"] = "eff-model-1";
        var deduplicated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", equivalent, ct));
        Assert.Null(deduplicated["error"]);
        Assert.True(deduplicated["deduplicated"]?.GetValue<bool>());
        Assert.Equal(originalResult["task_id"]!.GetValue<string>(), deduplicated["task_id"]!.GetValue<string>());
        Assert.Equal(itemCount, project.Items.Count);

        // Real drift - an explicit different model - resolves a different effective snapshot and is refused
        // before reuse, startup, delivery or batch side effects.
        var drifted = DelegateRequest("cc", "effective config judge", pin, true);
        drifted["dedup_key"] = key;
        drifted["model"] = "eff-model-other";
        var refused = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", drifted, ct));
        Assert.NotNull(refused["error"]);
        Assert.Equal(itemCount, project.Items.Count);

        // A drifted global default after admission is honest too: the omitted retry now resolves a different
        // effective model than the original admission and cannot silently replay the seat.
        settings.Update(model => model.Agents.DefaultModel = "eff-model-2");
        var driftedDefault = DelegateRequest("cc", "effective config judge", pin, true);
        driftedDefault["dedup_key"] = key;
        var refusedDrift = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", driftedDefault, ct));
        Assert.NotNull(refusedDrift["error"]);
        Assert.Equal(itemCount, project.Items.Count);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task An_explicit_report_before_capture_is_acknowledged_only_after_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, parentBridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "explicit evidence-gated judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        var deliveryId = receipt["delivery_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();

        var report = new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = deliveryId,
            ["message"] = "Judge verdict is clean.",
            ["status"] = "agreed",
            ["idempotency_key"] = "judge-explicit-before-capture",
        };
        var submission = coordinator.CallToolAsync(childId, "reply_thread", report, ct);
        Assert.False(submission.IsCompleted);

        Assert.Contains(coordinator.GetTasksForItem(parent.Id), task => task.TaskId == taskId && task.Status == CollabTaskStatus.Running);
        Assert.DoesNotContain(coordinator.FindThread(threadId)!.Messages, message => message.Outcome == CollabResults.Agreed);
        Assert.Empty(parentBridge.DeliveredPrompts);
        Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));

        session.StoredSubmissionCallback!.Invoke();
        var accepted = Body(await submission.WaitAsync(TimeSpan.FromSeconds(8), ct));
        Assert.Null(accepted["error"]);
        Assert.True(accepted["recorded"]!.GetValue<bool>());
        Assert.False(accepted["deduplicated"]!.GetValue<bool>());
        await WaitUntilAsync(
            () => coordinator.GetTasksForItem(parent.Id).Any(task => task.TaskId == taskId && task.Status == CollabTaskStatus.Completed),
            "confirmation to release the withheld explicit report",
            ct);
        Assert.Contains(coordinator.FindThread(threadId)!.Messages, message => message.Outcome == CollabResults.Agreed);
        await WaitUntilAsync(
            () => parentBridge.DeliveredPrompts.Count == 1,
            "the replayed ordinary report projection to deliver its parent wake",
            ct);
        Assert.Single(parentBridge.DeliveredPrompts);

        var replay = Body(await coordinator.CallToolAsync(childId, "reply_thread", report, ct));
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Single(parentBridge.DeliveredPrompts);
        var events = Body(await coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
        {
            ["after_seq"] = 0,
            ["ids"] = new JsonArray(JsonValue.Create(taskId)),
            ["timeout_ms"] = 0,
        }, ct));
        Assert.Single(events["events"]!.AsArray().Cast<JsonObject>(), e => e["kind"]?.GetValue<string>() == "independent_judge_confirmed");
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_same_generation_replacement_cannot_inherit_the_old_write_but_can_rearm_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "same-generation replacement judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        var deliveryId = receipt["delivery_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();

        var vmField = typeof(AgentGuiTabViewModel).GetField("ActiveTabModels", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var table = (System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<AgentGuiTabViewModel>>)vmField!.GetValue(null)!;
        AgentGuiTabViewModel? maybeVm = null;
        Assert.True(table.TryGetValue(childId, out var weak) && weak.TryGetTarget(out maybeVm));
        var vm = maybeVm!;
        var generationField = typeof(AgentGuiTabViewModel).GetField("_credentialSessionGeneration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var generation = (long)generationField!.GetValue(vm)!;

        var replacement = new RecordingBridge(childId, "claude", "replacement", fixture.Worktree)
        {
            CurrentSessionGeneration = generation,
            LaunchedEvidence = EvidenceWithVendor(
                fixture.Worktree,
                "provider:judge-route",
                "anthropic",
                "managed_provider_metadata",
                generation,
                "replacement-runtime-session"),
        };
        coordinator.RegisterGuiSession(replacement);
        Assert.Null(coordinator.ValidateIndependentJudgeLaunch(childId, replacement.LaunchedEvidence, replacement));
        var replacementAuthority = coordinator.CaptureIndependentJudgeWriteAuthority(childId, replacement);
        Assert.NotNull(replacementAuthority);

        session.StoredSubmissionCallback!.Invoke();
        var oldPublished = await PumpUntilAsync(() => ConfirmationVisible(coordinator, parent.Id, taskId, ct), 700, ct);
        Assert.False(oldPublished, "the old bridge write must not publish through a same-generation replacement");

        coordinator.ConfirmIndependentJudgePromptWritten(childId, taskId, threadId, deliveryId, replacementAuthority);
        var rearmedPublished = await PumpUntilAsync(() => ConfirmationVisible(coordinator, parent.Id, taskId, ct), 4000, ct);
        Assert.True(rearmedPublished, "the replacement's own exact validated write must be able to confirm");
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_null_effective_judge_model_stays_explicitly_absent_when_a_default_appears_before_construction()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        settings.Update(model => model.Agents.DefaultModel = null);
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            OnLaunchInputsResolved = () => settings.Update(model => model.Agents.DefaultModel = "late-default-model"),
        };
        try
        {
            var receipt = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "null pinned judge", pin, true), ct));
            Assert.Null(receipt["error"]);
            var childId = receipt["session_id"]!.GetValue<string>();
            var child = Assert.Single(project.Items, item => item.Id == childId);
            Assert.True(child.Launch?.ModelPinned);
            Assert.True(child.Launch?.EffortPinned);
            Assert.True(child.Launch?.BackendPinned);
            Assert.Null(child.Launch?.Model);

            var factory = AppHost.Get<FakeAcpSessionFactory>();
            await WaitUntilAsync(() => factory.Created.Count > 0, "the pinned judge session construction", ct);
            var session = factory.Created[^1];
            Assert.DoesNotContain(session.Plan.Arguments, argument => argument.Contains("late-default-model", StringComparison.Ordinal));
            Assert.DoesNotContain(session.Plan.Environment, pair => pair.Value.Contains("late-default-model", StringComparison.Ordinal));
            Assert.DoesNotContain(session.SetModels, model => model == "late-default-model");
            Assert.DoesNotContain(session.SetConfigs, config => config.Value == "late-default-model");
        }
        finally
        {
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaTheory, FreshApp]
    [InlineData("all")]
    [InlineData("any")]
    public async Task A_batch_report_before_capture_wakes_the_batch_only_after_confirmation(string joinPolicy)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, parentBridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var opened = Body(await coordinator.CallToolAsync(parent.Id, "batch_open", new JsonObject
        {
            ["join_policy"] = joinPolicy,
            ["wake_policy"] = "idle_only",
        }, ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var request = DelegateRequest("cc", joinPolicy + " batch judge", pin, true);
        request["batch_id"] = batchId;
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, joinPolicy + " batch judge", ct, holdInFlight: true, requestOverride: request);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        var deliveryId = receipt["delivery_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();
        await coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        var submission = coordinator.CallToolAsync(childId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = deliveryId,
            ["message"] = "Batch member is done.",
            ["status"] = "agreed",
            ["idempotency_key"] = "judge-batch-" + joinPolicy,
        }, ct);
        Assert.False(submission.IsCompleted);
        Assert.Contains(coordinator.GetTasksForItem(parent.Id), task => task.TaskId == taskId && task.Status == CollabTaskStatus.Running);
        Assert.Empty(parentBridge.DeliveredPrompts);

        session.StoredSubmissionCallback!.Invoke();
        var accepted = Body(await submission.WaitAsync(TimeSpan.FromSeconds(8), ct));
        Assert.Null(accepted["error"]);
        await WaitUntilAsync(
            () => parentBridge.DeliveredPrompts.Count == 1,
            joinPolicy + " batch wake after durable confirmation",
            ct);
        Assert.Contains("Batch member is done.", parentBridge.DeliveredPrompts[0], StringComparison.Ordinal);
        Assert.Contains(coordinator.GetTasksForItem(parent.Id), task => task.TaskId == taskId && task.Status == CollabTaskStatus.Completed);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_default_model_drifting_while_a_retry_is_queued_cannot_match_the_original_judge_seat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        settings.Update(model => model.Agents.DefaultModel = "queued-model-1");
        var firstResolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolvedCount = 0;
        var waitingCount = 0;
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            OnLaunchInputsResolved = () =>
            {
                if (Interlocked.Increment(ref resolvedCount) == 1)
                {
                    firstResolved.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                }
            },
            OnDedupAdmissionWaiting = () =>
            {
                if (Interlocked.Increment(ref waitingCount) == 2) secondWaiting.TrySetResult();
            },
        };
        const string key = "independent-judge-queued-default-drift";
        try
        {
            var firstRequest = DelegateRequest("cc", "queued default drift judge", pin, true);
            firstRequest["dedup_key"] = key;
            var firstCall = Task.Run(() => coordinator.CallToolAsync(parent.Id, "delegate_task", firstRequest, ct), ct);
            await firstResolved.Task.WaitAsync(ct);
            var retryRequest = DelegateRequest("cc", "queued default drift judge", pin, true);
            retryRequest["dedup_key"] = key;
            var retryCall = coordinator.CallToolAsync(parent.Id, "delegate_task", retryRequest, ct);
            await secondWaiting.Task.WaitAsync(ct);
            settings.Update(model => model.Agents.DefaultModel = "queued-model-2");
            releaseFirst.TrySetResult();
            var first = Body(await firstCall);
            var retry = Body(await retryCall);
            Assert.Null(first["error"]);
            Assert.NotNull(retry["error"]);
            Assert.Null(retry["deduplicated"]);
            Assert.Equal(2, project.Items.Count);
        }
        finally
        {
            releaseFirst.TrySetResult();
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task A_backend_route_drifting_while_a_retry_is_queued_cannot_match_the_original_judge_seat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture);
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();
        var providers = AppHost.Get<IModelProviderService>();
        foreach (var id in new[] { "queued-route-1", "queued-route-2" })
        {
            await providers.SaveAsync(new ModelProviderRecord
            {
                Id = id,
                Name = id,
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "http://127.0.0.1:1",
                ModelVendor = "anthropic",
            }, cancellationToken: ct);
        }
        project.AgentBackends["claude"] = "provider:queued-route-1";
        var firstResolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolvedCount = 0;
        var waitingCount = 0;
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            OnLaunchInputsResolved = () =>
            {
                if (Interlocked.Increment(ref resolvedCount) == 1)
                {
                    firstResolved.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                }
            },
            OnDedupAdmissionWaiting = () =>
            {
                if (Interlocked.Increment(ref waitingCount) == 2) secondWaiting.TrySetResult();
            },
        };
        const string key = "independent-judge-queued-route-drift";
        try
        {
            var firstRequest = DelegateRequest("cc", "queued route drift judge", pin, true);
            firstRequest["dedup_key"] = key;
            var firstCall = Task.Run(() => coordinator.CallToolAsync(parent.Id, "delegate_task", firstRequest, ct), ct);
            await firstResolved.Task.WaitAsync(ct);
            var retryRequest = DelegateRequest("cc", "queued route drift judge", pin, true);
            retryRequest["dedup_key"] = key;
            var retryCall = coordinator.CallToolAsync(parent.Id, "delegate_task", retryRequest, ct);
            await secondWaiting.Task.WaitAsync(ct);
            project.AgentBackends["claude"] = "provider:queued-route-2";
            releaseFirst.TrySetResult();
            var first = Body(await firstCall);
            var retry = Body(await retryCall);
            Assert.Null(first["error"]);
            Assert.NotNull(retry["error"]);
            Assert.Equal(2, project.Items.Count);
        }
        finally
        {
            releaseFirst.TrySetResult();
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Held_judge_report_recovers_cleanly_after_restart_once_confirmation_is_persisted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        const string verdictText = "Independent verdict: clean and verified across restart.";

        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "judge-route",
            Name = "judge route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "anthropic",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.DeferSubmissionCallback = true;
            session.PromptHandler = (_, _, _, _) =>
            {
                session.Emit(new Octopus.Acp.Protocol.AcpTextDeltaEvent("assistant", verdictText, null));
                return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var replaySuppressed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            ShouldStartHeldReportReplay = id =>
            {
                replaySuppressed.TrySetResult(id);
                return false;
            },
        };

        var receipt = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "restart recovery judge", pin, true), ct));
        Assert.Null(receipt["error"]);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        await WaitUntilAsync(
            () => factory.Created.Count > 0 && factory.Created[^1].StoredSubmissionCallback is not null,
            "judge prompt write callback capture",
            ct);
        var session = factory.Created[^1];

        var store = AppHost.Get<CollabStateStore>();
        // Wait for the fast automatic turn-completion report to be held and persisted as a recovery intent.
        await WaitUntilAsync(() =>
        {
            lock (coordinator.LedgerForTests.Gate)
            {
                return coordinator.LedgerForTests.Tasks.TryGetValue(taskId, out var t)
                    && t.HeldJudgeReport is not null
                    && !t.IsFinished;
            }
        }, "held judge report intent to be staged", ct);
        await WaitUntilAsync(
            () => File.Exists(store.FilePath) && File.ReadAllText(store.FilePath).Contains("held_judge_report", StringComparison.Ordinal),
            "held judge report intent to flush to disk",
            ct);
        Assert.DoesNotContain(coordinator.FindThread(threadId)!.Messages, m => m.Text.Contains(verdictText, StringComparison.Ordinal));

        // Commit confirmation to disk, but suppress live replay to simulate process exit before replay finishes.
        session.StoredSubmissionCallback!.Invoke();
        Assert.Equal(taskId, await replaySuppressed.Task.WaitAsync(TimeSpan.FromSeconds(8), ct));
        Assert.True(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
        Assert.Contains(coordinator.GetTasksForItem(parent.Id), t => t.TaskId == taskId && t.Status == CollabTaskStatus.Running);
        var persistedBeforeRestart = File.ReadAllText(store.FilePath);
        Assert.Contains("\"independent_judge_confirmed\":true", persistedBeforeRestart, StringComparison.Ordinal);
        Assert.Contains("\"held_judge_report\":", persistedBeforeRestart, StringComparison.Ordinal);

        // Simulate process restart with a fresh coordinator reading the same state store.
        coordinator.Dispose();
        using var restarted = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<Octopus.Agents.IAgentCatalog>(),
            AppHost.Get<Octopus.Agents.IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        Assert.True(restarted.Server.Start());

        await WaitUntilAsync(
            () => restarted.GetTasksForItem(parent.Id).Any(t => t.TaskId == taskId && t.Status == CollabTaskStatus.Completed),
            "startup recovery to replay and settle the confirmed held judge report",
            ct);

        var recoveredTask = Assert.Single(restarted.GetTasksForItem(parent.Id), t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Completed, recoveredTask.Status);
        Assert.NotEqual("Interrupted by restart", recoveredTask.LatestActivity);
        Assert.Contains(verdictText, recoveredTask.ReportedSummary ?? "", StringComparison.Ordinal);
        Assert.Equal(CollabResults.TentativeImplicitReport, recoveredTask.ExitReason);
        Assert.Null(recoveredTask.HeldJudgeReport);
        Assert.True(recoveredTask.IndependentJudgeConfirmed);

        var recoveredThread = restarted.FindThread(threadId);
        Assert.NotNull(recoveredThread);
        Assert.Equal(CollabThreadStatus.Agreed, recoveredThread!.Status);
        Assert.Single(recoveredThread.Messages, m => m.Text.Contains(verdictText, StringComparison.Ordinal));

        // A subsequent restart sees the settled Completed state with no pending held report or duplicate message.
        restarted.Dispose();
        using var reloaded = new CollabLedger(store);
        reloaded.Restore();
        lock (reloaded.Gate)
        {
            var finalTask = reloaded.Tasks[taskId];
            Assert.Equal(CollabTaskStatus.Completed, finalTask.Status);
            Assert.Null(finalTask.HeldJudgeReport);
            Assert.True(finalTask.IndependentJudgeConfirmed);
            Assert.Single(reloaded.Threads[threadId].Messages, m => m.Text.Contains(verdictText, StringComparison.Ordinal));
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Unconfirmed_held_judge_report_is_discarded_and_never_replayed_on_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        const string verdictText = "Unconfirmed verdict that must never surface.";

        var providers = AppHost.Get<IModelProviderService>();
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "judge-route",
            Name = "judge route",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:1",
            ModelVendor = "anthropic",
        }, cancellationToken: ct);
        project.AgentBackends["claude"] = "provider:judge-route";

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.DeferSubmissionCallback = true;
            session.PromptHandler = (_, _, _, _) =>
            {
                session.Emit(new Octopus.Acp.Protocol.AcpTextDeltaEvent("assistant", verdictText, null));
                return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var receipt = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("cc", "unconfirmed restart judge", pin, true), ct));
        Assert.Null(receipt["error"]);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();

        var store = AppHost.Get<CollabStateStore>();
        await WaitUntilAsync(
            () => File.Exists(store.FilePath) && File.ReadAllText(store.FilePath).Contains("held_judge_report", StringComparison.Ordinal),
            "unconfirmed held report intent to flush to disk",
            ct);

        // Restart without ever confirming the judge write.
        coordinator.Dispose();
        using var restarted = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<Octopus.Agents.IAgentCatalog>(),
            AppHost.Get<Octopus.Agents.IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        Assert.True(restarted.Server.Start());

        var restoredTask = Assert.Single(restarted.GetTasksForItem(parent.Id), t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Cancelled, restoredTask.Status);
        Assert.Equal("Interrupted by restart", restoredTask.LatestActivity);
        Assert.Null(restoredTask.HeldJudgeReport);
        Assert.False(restoredTask.IndependentJudgeConfirmed);
        var restoredThread = restarted.FindThread(threadId);
        Assert.NotNull(restoredThread);
        Assert.Equal(CollabThreadStatus.Interrupted, restoredThread!.Status);
        Assert.DoesNotContain(restoredThread.Messages, m => m.Text.Contains(verdictText, StringComparison.Ordinal));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Held_judge_report_replay_retries_transient_faults_and_recovers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, parentBridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "transient replay fault judge", ct);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();

        await WaitUntilAsync(() =>
        {
            lock (coordinator.LedgerForTests.Gate)
            {
                return coordinator.LedgerForTests.Tasks.TryGetValue(taskId, out var t) && t.HeldJudgeReport is not null;
            }
        }, "held judge report to be captured", ct);

        var attempts = 0;
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            HeldReportReplayRetryDelay = TimeSpan.FromMilliseconds(10),
            OnHeldReportReplayAttempt = (id, attempt) =>
            {
                if (id != taskId) return;
                Interlocked.Increment(ref attempts);
                if (attempt == 1) throw new InvalidOperationException("Synthetic transient replay failure.");
            },
        };
        try
        {
            session.StoredSubmissionCallback!.Invoke();
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(parent.Id).Any(t => t.TaskId == taskId && t.Status == CollabTaskStatus.Completed),
                "retry to recover the held judge report after transient failure",
                ct);
            Assert.Equal(2, Volatile.Read(ref attempts));
            var completed = Assert.Single(coordinator.GetTasksForItem(parent.Id), t => t.TaskId == taskId);
            Assert.Null(completed.HeldJudgeReport);
            Assert.Equal(CollabThreadStatus.Agreed, coordinator.FindThread(threadId)!.Status);
            await WaitUntilAsync(() => parentBridge.DeliveredPrompts.Count == 1, "parent wakeup delivery after retry", ct);
        }
        finally
        {
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Held_judge_report_replay_permanent_failure_settles_task_as_failed_deterministically()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, parentBridge, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "permanent replay fault judge", ct);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();

        await WaitUntilAsync(() =>
        {
            lock (coordinator.LedgerForTests.Gate)
            {
                return coordinator.LedgerForTests.Tasks.TryGetValue(taskId, out var t) && t.HeldJudgeReport is not null;
            }
        }, "held judge report to be captured", ct);

        var attempts = 0;
        coordinator.IndependentJudgeHooksForTests = new CollabCoordinator.IndependentJudgeTestHooks
        {
            HeldReportReplayRetryDelay = TimeSpan.FromMilliseconds(10),
            OnHeldReportReplayAttempt = (id, _) =>
            {
                if (id != taskId) return;
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("Synthetic permanent replay failure.");
            },
        };
        try
        {
            session.StoredSubmissionCallback!.Invoke();
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(parent.Id).Any(t => t.TaskId == taskId && t.Status == CollabTaskStatus.Failed),
                "exhausted replay retries to settle the task as Failed",
                ct);
            Assert.Equal(3, Volatile.Read(ref attempts));
            var failedTask = Assert.Single(coordinator.GetTasksForItem(parent.Id), t => t.TaskId == taskId);
            Assert.Equal(CollabTaskStatus.Failed, failedTask.Status);
            Assert.Equal("independent_judge_held_report_replay_failed", failedTask.ExitReason);
            Assert.Contains("Synthetic permanent replay failure.", failedTask.ResultSummary ?? "", StringComparison.Ordinal);
            Assert.Null(failedTask.HeldJudgeReport);
            Assert.Equal(CollabThreadStatus.Blocked, coordinator.FindThread(threadId)!.Status);
            await WaitUntilAsync(() => parentBridge.DeliveredPrompts.Count == 1, "parent failure wakeup after replay exhaustion", ct);
        }
        finally
        {
            coordinator.IndependentJudgeHooksForTests = null;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact, FreshApp]
    public async Task Confirmation_evidence_survives_inbox_FIFO_pruning_for_final_report_and_idempotent_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new RepoFixture();
        var (project, parent, _, coordinator) = await SetUpAsync(fixture, parentAgent: "codex", parentBackend: "account:default");
        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var (receipt, session) = await DelegateJudgeWithCapturedWriteAsync(project, parent, coordinator, pin, "fifo prune durability judge", ct, holdInFlight: true);
        var taskId = receipt["task_id"]!.GetValue<string>();
        var threadId = receipt["thread_id"]!.GetValue<string>();
        var deliveryId = receipt["delivery_id"]!.GetValue<string>();
        var childId = receipt["session_id"]!.GetValue<string>();

        session.StoredSubmissionCallback!.Invoke();
        Assert.True(await PumpUntilAsync(() => ConfirmationVisible(coordinator, parent.Id, taskId, ct), 4000, ct));

        // Flood >1000 subsequent inbox events to trigger both in-memory FIFO pruning and the 500-entry persistence cap.
        var ledger = coordinator.LedgerForTests;
        lock (ledger.Gate)
        {
            for (var i = 0; i < 1050; i++)
            {
                ledger.AppendEvent(
                    parent.Id,
                    "noise-worker",
                    "report",
                    threadId: null,
                    taskId: null,
                    deliveryId: null,
                    state: "recorded",
                    payload: $$"""{"seq_noise":{{i}}}""");
            }
        }
        Assert.True(ledger.Flush());

        // Confirm the inbox event itself was FIFO-pruned from both in-memory inbox and await_events.
        Assert.False(ConfirmationVisible(coordinator, parent.Id, taskId, ct));
        lock (ledger.Gate)
        {
            Assert.DoesNotContain(ledger.Inbox, e => e.Kind == "independent_judge_confirmed" && e.TaskId == taskId);
            Assert.True(ledger.Tasks[taskId].IndependentJudgeConfirmed);
        }

        // The judge's final report and its idempotent retry must still succeed using durable task-level evidence.
        var report = new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = deliveryId,
            ["message"] = "Final verdict after >1000 inbox events.",
            ["status"] = "agreed",
            ["idempotency_key"] = "post-fifo-prune-verdict",
        };
        var first = Body(await coordinator.CallToolAsync(childId, "reply_thread", report, ct));
        Assert.Null(first["error"]);
        Assert.True(first["recorded"]?.GetValue<bool>());
        Assert.False(first["deduplicated"]?.GetValue<bool>());
        Assert.Contains(coordinator.GetTasksForItem(parent.Id), t => t.TaskId == taskId && t.Status == CollabTaskStatus.Completed);

        var retry = Body(await coordinator.CallToolAsync(childId, "reply_thread", report, ct));
        Assert.Null(retry["error"]);
        Assert.True(retry["deduplicated"]?.GetValue<bool>());

        // Restart from disk (where inbox holds only the latest 500 events and no confirmation event) and verify
        // the durable evidence persists across restart and idempotent retry is never falsely rejected.
        var store = AppHost.Get<CollabStateStore>();
        Assert.True(ledger.Flush());
        var persistedJson = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("\"independent_judge_confirmed\",\"", persistedJson, StringComparison.Ordinal);
        Assert.Contains("\"independent_judge_confirmed\":true", persistedJson, StringComparison.Ordinal);

        coordinator.Dispose();
        using var restarted = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<Octopus.Agents.IAgentCatalog>(),
            AppHost.Get<Octopus.Agents.IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        Assert.True(restarted.Server.Start());

        lock (restarted.LedgerForTests.Gate)
        {
            Assert.DoesNotContain(restarted.LedgerForTests.Inbox, e => e.Kind == "independent_judge_confirmed" && e.TaskId == taskId);
            Assert.True(restarted.LedgerForTests.Tasks[taskId].IndependentJudgeConfirmed);
        }

        var postRestartRetry = Body(await restarted.CallToolAsync(childId, "reply_thread", report, ct));
        Assert.Null(postRestartRetry["error"]);
        Assert.True(postRestartRetry["deduplicated"]?.GetValue<bool>());
    }
}
