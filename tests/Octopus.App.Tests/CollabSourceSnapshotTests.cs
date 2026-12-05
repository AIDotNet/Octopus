using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Snapshots;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Verified source snapshots for collaboration: a coordinator can pin the caller's feature HEAD plus tracked and
/// untracked working-tree bytes, materialize that exact source independently for candidates and read-only reviewers,
/// and receive deterministic refusals before any child prompt when preparation cannot be proven.
/// </summary>
public sealed class CollabSourceSnapshotTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public CollabLaunchEvidence? LaunchedEvidence { get; set; }
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public List<string> DeliveredPrompts { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    private sealed class SnapshotFixture : IDisposable
    {
        public string Root { get; }
        public string FeatureWorktree { get; }
        public string FeatureHead { get; }
        public string RootHead { get; }
        public string UntrackedPayload { get; } = "fixture payload\n";
        public string DirtyTrackedBytes { get; } = "feature-dirty\n";

        public SnapshotFixture()
        {
            Root = RealPathOf(Directory.CreateTempSubdirectory("octopus-snapshot-repo-").FullName);
            FeatureWorktree = Path.Combine(Path.GetDirectoryName(Root)!, Path.GetFileName(Root) + "-feature");
            Run(Root, "init", "-q", "-b", "main");
            File.WriteAllText(Path.Combine(Root, "version"), "root-commit\n");
            Run(Root, "add", "version");
            Run(Root, "commit", "-q", "-m", "root");
            RootHead = Run(Root, "rev-parse", "HEAD").Trim();
            Run(Root, "worktree", "add", "-q", "-b", "feature", FeatureWorktree, "HEAD");
            File.WriteAllText(Path.Combine(FeatureWorktree, "version"), "feature-commit\n");
            Run(FeatureWorktree, "add", "version");
            Run(FeatureWorktree, "commit", "-q", "-m", "feature");
            FeatureHead = Run(FeatureWorktree, "rev-parse", "HEAD").Trim();
            File.WriteAllText(Path.Combine(FeatureWorktree, "version"), DirtyTrackedBytes);
            File.WriteAllText(Path.Combine(FeatureWorktree, "payload.txt"), UntrackedPayload);
        }

        public void MutateCallerAfterPin()
        {
            File.WriteAllText(Path.Combine(FeatureWorktree, "version"), "caller-drifted-after-pin\n");
            File.WriteAllText(Path.Combine(FeatureWorktree, "payload.txt"), "drifted payload\n");
        }

        public void Dispose()
        {
            TryRun(Root, "worktree", "remove", "--force", FeatureWorktree);
            TryDelete(Root);
        }

        private static void TryDelete(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
        }

        private static string RealPathOf(string path) => Octopus.App.Common.RealPath.Resolve(path);

        private static void TryRun(string cwd, params string[] args)
        {
            try { _ = Run(cwd, args); } catch { }
        }

        private static string Run(string cwd, params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            string[] all = ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", .. args];
            foreach (var argument in all) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(20_000);
            Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
            return stdout;
        }
    }

    private static JsonObject Body(JsonObject toolResult)
    {
        var text = toolResult["content"]![0]!["text"]!.GetValue<string>();
        return text.TrimStart().StartsWith('{')
            ? JsonNode.Parse(text)!.AsObject()
            : new JsonObject { ["error"] = "unstructured_tool_error", ["message"] = text };
    }

    private static async Task<(Project Project, ProjectItem Parent, RecordingBridge Bridge, CollabCoordinator Coordinator)> SetUpCallerAsync(SnapshotFixture fixture)
    {
        await Task.Yield();
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(fixture.Root);
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Coordinator",
            Surface = AgentSurface.Gui,
            WorkingDirectory = fixture.FeatureWorktree,
        };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        var bridge = new RecordingBridge(parent.Id, "claude", parent.Title, fixture.FeatureWorktree)
        {
            LaunchedEvidence = new CollabLaunchEvidence(null, fixture.FeatureWorktree, null, "account:default", ModelVendor: "anthropic", ModelVendorSource: "agent_catalog"),
        };
        coordinator.RegisterGuiSession(bridge);
        return (project, parent, bridge, coordinator);
    }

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

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1852:Seal types", Justification = "DispatchProxy requires a non-sealed base type.")]
    private class GitProxy : DispatchProxy
    {
        public IGitService Real = null!;
        public Action<string>? Before;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Before?.Invoke(method!.Name);
            return method!.Invoke(Real, args);
        }
    }

    private static CollabCoordinator LocalWith(ICollabSourceSnapshotService service, CollabMcpServer server) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            server,
            workspaceManagerFactory: () => AppHost.Get<Octopus.App.Services.Workspaces.IWorkspaceManager>(),
            workspaceCleanupFactory: () => AppHost.Get<Octopus.App.Services.Workspaces.IWorkspaceCleanupService>(),
            sourceSnapshots: service,
            git: AppHost.Get<IGitService>());

    private sealed class SnapshotSpy(ICollabSourceSnapshotService real) : ICollabSourceSnapshotService
    {
        public Func<string, Task>? BeforeMaterialize { get; set; }
        public Action? AfterMaterialize { get; set; }

        public Task<CollabSourceSnapshotPrepareResult> PrepareAsync(string owner, string source, string project, bool include, CancellationToken ct) =>
            real.PrepareAsync(owner, source, project, include, ct);

        public CollabSourceSnapshotState? Find(string id) => real.Find(id);

        public void RetireOwner(string id) => real.RetireOwner(id);

        public void Dispose() => real.Dispose();

        public async Task<CollabSourceSnapshotMaterializeResult> MaterializeAsync(string id, string target, CancellationToken ct)
        {
            if (BeforeMaterialize is not null) await BeforeMaterialize(target).ConfigureAwait(false);
            var result = await real.MaterializeAsync(id, target, ct).ConfigureAwait(false);
            AfterMaterialize?.Invoke();
            return result;
        }
    }

    private static string Field(JsonObject row, string key) => row[key]?.GetValue<string>() ?? "";

    private static string FileTable(string root)
    {
        var rows = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => (File: file, Relative: Path.GetRelativePath(root, file)))
            .Where(row => row.Relative != ".git" && !row.Relative.StartsWith(".git/", StringComparison.Ordinal) && row.Relative != "ignored.tmp")
            .OrderBy(row => row.Relative, StringComparer.Ordinal)
            .Select(row => new
            {
                path = row.Relative.Replace(Path.DirectorySeparatorChar, '/'),
                hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(row.File))),
                mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(row.File),
            });
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            head = Git(root, "rev-parse", "HEAD").Trim(),
            index = Git(root, "ls-files", "--stage"),
            status = Git(root, "status", "--porcelain", "-uall"),
            files = rows.ToArray(),
        });
    }

    private static JsonObject DelegateRequest(string target, string title, string isolation, string? snapshotId, string? dedupKey = null)
    {
        var request = new JsonObject
        {
            ["target"] = target,
            ["title"] = title,
            ["goal"] = title,
            ["surface"] = "gui",
            ["isolation"] = isolation,
        };
        if (snapshotId is not null) request["source_snapshot_id"] = snapshotId;
        if (dedupKey is not null) request["dedup_key"] = dedupKey;
        return request;
    }

    private async Task<JsonObject> PrepareAsync(CollabCoordinator coordinator, string callerId, CancellationToken ct) =>
        await coordinator.CallToolAsync(callerId, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = true }, ct);

    private async Task<JsonObject> DelegateWithSnapshotAsync(
        CollabCoordinator coordinator,
        string callerId,
        string snapshotId,
        string target,
        string title,
        string isolation,
        CancellationToken ct)
    {
        HoldDelegatedGuiTurnsInFlight();
        return await coordinator.CallToolAsync(callerId, "delegate_task", new JsonObject
        {
            ["target"] = target,
            ["title"] = title,
            ["goal"] = title,
            ["surface"] = "gui",
            ["isolation"] = isolation,
            ["source_snapshot_id"] = snapshotId,
        }, ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Prepared_snapshot_materializes_feature_head_dirty_and_untracked_bytes_in_independent_candidate_worktrees()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, _, coordinator) = await SetUpCallerAsync(fixture);

        var preparedResult = await PrepareAsync(coordinator, parent.Id, ct);
        Assert.Null(preparedResult["isError"]);
        var prepared = Body(preparedResult);
        var snapshotId = prepared["snapshot_id"]!.GetValue<string>();
        Assert.Equal(fixture.FeatureHead, prepared["head"]!.GetValue<string>());
        Assert.Equal(1, prepared["untracked_file_count"]!.GetValue<int>());
        Assert.True(prepared["include_uncommitted"]!.GetValue<bool>());

        fixture.MutateCallerAfterPin();
        var firstResult = await DelegateWithSnapshotAsync(coordinator, parent.Id, snapshotId, "codex", "Candidate one", "worktree", ct);
        var secondResult = await DelegateWithSnapshotAsync(coordinator, parent.Id, snapshotId, "gemini", "Candidate two", "worktree", ct);
        Assert.Null(firstResult["isError"]);
        Assert.Null(secondResult["isError"]);
        var first = Body(firstResult);
        var second = Body(secondResult);
        Assert.Equal(snapshotId, first["source_snapshot"]!["snapshot_id"]!.GetValue<string>());
        Assert.Equal(snapshotId, second["source_snapshot"]!["snapshot_id"]!.GetValue<string>());
        Assert.Equal(prepared["fingerprint"]!.GetValue<string>(), first["source_snapshot"]!["fingerprint"]!.GetValue<string>());
        Assert.Equal(prepared["fingerprint"]!.GetValue<string>(), second["source_snapshot"]!["fingerprint"]!.GetValue<string>());

        var firstItem = project.Items.Single(i => i.Id == first["session_id"]!.GetValue<string>());
        var secondItem = project.Items.Single(i => i.Id == second["session_id"]!.GetValue<string>());
        Assert.NotEqual(firstItem.WorkingDirectory, secondItem.WorkingDirectory);
        Assert.NotEqual(fixture.FeatureWorktree, firstItem.WorkingDirectory);
        Assert.NotEqual(fixture.FeatureWorktree, secondItem.WorkingDirectory);
        foreach (var item in new[] { firstItem, secondItem })
        {
            Assert.False(string.IsNullOrWhiteSpace(item.WorkspaceId));
            Assert.Equal(fixture.FeatureHead, Git(item.WorkingDirectory!, "rev-parse", "HEAD").Trim());
            Assert.Equal(fixture.DirtyTrackedBytes, File.ReadAllText(Path.Combine(item.WorkingDirectory!, "version")));
            Assert.Equal(fixture.UntrackedPayload, File.ReadAllText(Path.Combine(item.WorkingDirectory!, "payload.txt")));
            Assert.Equal(" M version\n?? payload.txt\n", Git(item.WorkingDirectory!, "status", "--porcelain=v1", "--untracked-files=all"));
        }

        // The frozen snapshot, not later caller drift, is what the candidates receive; the caller remains untouched by preparation.
        Assert.Equal("caller-drifted-after-pin\n", File.ReadAllText(Path.Combine(fixture.FeatureWorktree, "version")));
        Assert.True(File.Exists(Path.Combine(fixture.FeatureWorktree, "payload.txt")));
    }

    [AvaloniaFact, FreshApp]
    public async Task Read_only_reviewer_gets_its_own_verified_matching_worktree_not_the_mutable_caller_directory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var snapshotId = prepared["snapshot_id"]!.GetValue<string>();

        var result = await DelegateWithSnapshotAsync(coordinator, parent.Id, snapshotId, "devin", "Reviewer", "read_only", ct);
        Assert.Null(result["isError"]);
        var body = Body(result);
        var child = project.Items.Single(i => i.Id == body["session_id"]!.GetValue<string>());
        Assert.Equal("read_only", child.CollabIsolation);
        Assert.NotEqual(fixture.FeatureWorktree, child.WorkingDirectory);
        Assert.Equal("plan", body["permission_mode"]!.GetValue<string>());
        Assert.Equal(snapshotId, body["source_snapshot"]!["snapshot_id"]!.GetValue<string>());
        Assert.Equal("worktree_copy_with_agent_plan_mode", body["source_snapshot"]!["read_only_enforcement"]!.GetValue<string>());
        Assert.Equal(fixture.FeatureHead, Git(child.WorkingDirectory!, "rev-parse", "HEAD").Trim());
        Assert.Equal(fixture.DirtyTrackedBytes, File.ReadAllText(Path.Combine(child.WorkingDirectory!, "version")));
        Assert.Equal(fixture.UntrackedPayload, File.ReadAllText(Path.Combine(child.WorkingDirectory!, "payload.txt")));
    }

    [AvaloniaFact, FreshApp]
    public async Task Snapshot_delegation_refuses_non_git_or_unknown_snapshot_before_child_task_or_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory("octopus-snapshot-nongit-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        coordinator.RegisterGuiSession(new RecordingBridge(parent.Id, "claude", parent.Title, dir));
        var itemCount = project.Items.Count;

        var prepared = await PrepareAsync(coordinator, parent.Id, ct);
        Assert.True(prepared["isError"]?.GetValue<bool>());
        Assert.Equal("source_snapshot_unavailable", Body(prepared)["error"]!.GetValue<string>());

        var delegated = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Inspect source",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
            ["source_snapshot_id"] = "snapshot-does-not-exist",
        }, ct);
        Assert.True(delegated["isError"]?.GetValue<bool>());
        Assert.Equal("source_snapshot_unavailable", Body(delegated)["error"]!.GetValue<string>());
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(coordinator.GetThreadsForItem(parent.Id));
        Assert.Equal(itemCount, project.Items.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Unsafe_untracked_symlink_is_refused_at_preparation_without_copying_target_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var outside = Path.Combine(Path.GetTempPath(), "octopus-snapshot-secret-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(outside, "must not be copied\n");
        try
        {
            File.CreateSymbolicLink(Path.Combine(fixture.FeatureWorktree, "linked-secret"), outside);
            var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);

            var prepared = await PrepareAsync(coordinator, parent.Id, ct);
            Assert.True(prepared["isError"]?.GetValue<bool>());
            var body = Body(prepared);
            Assert.Equal("source_snapshot_unavailable", body["error"]!.GetValue<string>());
            Assert.Contains("symlink", body["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Ordinary_worktree_delegation_without_snapshot_keeps_existing_route()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, _, coordinator) = await SetUpCallerAsync(fixture);

        var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["title"] = "Ordinary worker",
            ["goal"] = "Ordinary worker",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
        }, ct);
        Assert.Null(result["isError"]);
        var body = Body(result);
        Assert.Null(body["source_snapshot"]);
        var child = project.Items.Single(i => i.Id == body["session_id"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(child.WorkspaceId));
        Assert.NotEqual(fixture.FeatureWorktree, child.WorkingDirectory);
    }

    [AvaloniaFact, FreshApp]
    public async Task Ordinary_worktree_delegation_without_snapshot_keeps_non_git_shared_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory("octopus-ordinary-nongit-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        coordinator.RegisterGuiSession(new RecordingBridge(parent.Id, "claude", parent.Title, dir));

        var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["title"] = "Ordinary worker",
            ["goal"] = "Ordinary worker",
            ["surface"] = "gui",
            ["isolation"] = "worktree",
        }, ct);
        Assert.Null(result["isError"]);
        var body = Body(result);
        Assert.Null(body["source_snapshot"]);
        Assert.Equal("shared", body["isolation"]!.GetValue<string>());
        Assert.Contains("fell back to shared workspace", body["note"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Independent_copy_preserves_staged_unstaged_binary_executable_and_untracked_state()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var source = fixture.FeatureWorktree;
        File.WriteAllText(Path.Combine(source, "old"), "to rename\n");
        File.WriteAllText(Path.Combine(source, "delete"), "to delete\n");
        File.WriteAllText(Path.Combine(source, ".gitignore"), "ignored.tmp\n");
        File.WriteAllBytes(Path.Combine(source, "image.bin"), [0, 13, 255, 1, 2, 3]);
        Git(source, "add", "old", "delete", "image.bin", ".gitignore");
        Git(source, "-c", "user.name=t", "-c", "user.email=t@invalid", "commit", "-qm", "fixture");
        Git(source, "mv", "old", "renamed");
        Git(source, "rm", "-q", "delete");
        File.WriteAllText(Path.Combine(source, "version"), "staged\n");
        File.WriteAllBytes(Path.Combine(source, "image.bin"), [5, 0, 80, 93, 9, 255]);
        File.SetUnixFileMode(Path.Combine(source, "image.bin"), (UnixFileMode)493);
        Git(source, "add", "image.bin", "version");
        File.WriteAllText(Path.Combine(source, "version"), "unstaged\n");
        File.WriteAllBytes(Path.Combine(source, "image.bin"), [10, 0, 3, 33, 90, 255, 12, 7]);
        Directory.CreateDirectory(Path.Combine(source, "nested", "deeper"));
        var executable = Path.Combine(source, "nested", "deeper", "with space");
        File.WriteAllBytes(executable, [5, 0, 10, 240]);
        File.SetUnixFileMode(executable, (UnixFileMode)493);
        File.WriteAllText(Path.Combine(source, "ignored.tmp"), "ignored fixture");
        var expected = FileTable(source);
        var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        Assert.True(prepared["error"] is null, prepared.ToJsonString());
        var snapshotId = prepared["snapshot_id"]!.GetValue<string>();

        foreach (var (target, isolation) in new[] { ("codex", "worktree"), ("claude", "read_only") })
        {
            var result = Body(await coordinator.CallToolAsync(
                parent.Id,
                "delegate_task",
                DelegateRequest(target, "byte parity " + isolation, isolation, snapshotId),
                ct));
            Assert.Null(result["error"]);
            var copy = result["working_directory"]!.GetValue<string>();
            Assert.Equal(expected, FileTable(copy));
            Assert.False(File.Exists(Path.Combine(copy, "ignored.tmp")));
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Tracked_checkout_bytes_survive_text_normalization_in_materialized_copy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var source = fixture.FeatureWorktree;
        File.WriteAllText(Path.Combine(source, ".gitattributes"), "normalized.txt text eol=lf\n");
        File.WriteAllText(Path.Combine(source, "normalized.txt"), "alpha\nbeta\n");
        Git(source, "add", ".gitattributes", "normalized.txt");
        Git(source, "-c", "user.name=t", "-c", "user.email=t@invalid", "commit", "-qm", "normalized representation");
        File.WriteAllText(Path.Combine(source, "normalized.txt"), "alpha\r\nbeta\r\n");
        var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);

        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        Assert.Null(prepared["error"]);
        var result = Body(await DelegateWithSnapshotAsync(
            coordinator,
            parent.Id,
            prepared["snapshot_id"]!.GetValue<string>(),
            "claude",
            "normalized bytes",
            "read_only",
            ct));

        Assert.Null(result["error"]);
        var copy = result["working_directory"]!.GetValue<string>();
        var expectedBytes = File.ReadAllBytes(Path.Combine(source, "normalized.txt"));
        Assert.Equal(expectedBytes, File.ReadAllBytes(Path.Combine(copy, "normalized.txt")));
        Assert.Equal("616C7068610D0A626574610D0A", Convert.ToHexString(expectedBytes));
    }

    [AvaloniaFact, FreshApp]
    public async Task Initialized_submodule_is_explicitly_refused_before_a_prompt_when_it_cannot_be_reproduced()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        using var library = new SnapshotFixture();
        var source = fixture.FeatureWorktree;
        Git(source, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library.Root, "lib");
        Git(source, "-c", "user.name=t", "-c", "user.email=t@invalid", "commit", "-qm", "source with local library");
        var (project, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var itemCount = project.Items.Count;
        var sessionCount = AppHost.Get<FakeAcpSessionFactory>().Created.Count;

        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));

        Assert.Equal("source_snapshot_unavailable", prepared["error"]?.GetValue<string>());
        Assert.Contains("submodule", prepared["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(itemCount, project.Items.Count);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Equal(sessionCount, AppHost.Get<FakeAcpSessionFactory>().Created.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Capture_that_mixes_two_source_states_is_refused_instead_of_certified()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var coordinator = LocalWith(new CollabSourceSnapshotService(proxy), server);
        coordinator.RegisterGuiSession(bridge);
        var relative = "new-during-save.txt";
        hooks.Before = name =>
        {
            if (name != nameof(IGitService.ListUntrackedFilesNulAsync)) return;
            hooks.Before = null;
            File.WriteAllText(Path.Combine(fixture.FeatureWorktree, "version"), "new version before new file");
            File.WriteAllText(Path.Combine(fixture.FeatureWorktree, relative), "new untracked material");
        };

        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));

        Assert.Equal("source_snapshot_unavailable", prepared["error"]?.GetValue<string>());
        Assert.Contains("changed", prepared["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Present_null_empty_and_whitespace_pins_fail_before_assignment_while_omission_keeps_shared_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        await Task.Yield();
        var directory = Directory.CreateTempSubdirectory("octopus-pin-input-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(directory);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui, WorkingDirectory = directory };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        coordinator.RegisterGuiSession(new RecordingBridge(parent.Id, "claude", parent.Title, directory));

        foreach (var (label, value) in new (string Label, string? Value)[] { ("empty", ""), ("spaces", "  "), ("null", null) })
        {
            var beforeItems = project.Items.Count;
            var request = DelegateRequest("codex", "malformed " + label, "worktree", value);
            if (label == "null") request["source_snapshot_id"] = null;
            var result = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", request, ct));
            Assert.True(result["error"] is not null, label + " must be rejected as a present pin");
            Assert.Equal(beforeItems, project.Items.Count);
            Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        }

        var omitted = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("codex", "omitted pin", "worktree", null), ct));
        Assert.Null(omitted["error"]);
        Assert.Equal("shared", omitted["isolation"]!.GetValue<string>());
        Assert.Contains("fell back to shared workspace", omitted["note"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Replacement_bridge_or_changed_worktree_cannot_inherit_a_prior_pin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var snapshotId = prepared["snapshot_id"]!.GetValue<string>();
        coordinator.UnregisterGuiSession(bridge);
        var replacement = new RecordingBridge(parent.Id, "claude", "replacement generation", fixture.Root);
        coordinator.RegisterGuiSession(replacement);
        HoldDelegatedGuiTurnsInFlight();
        var itemCount = project.Items.Count;

        var result = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            DelegateRequest("codex", "old generation pin", "worktree", snapshotId),
            ct));

        Assert.Equal("source_snapshot_unavailable", result["error"]?.GetValue<string>());
        Assert.Equal(itemCount, project.Items.Count);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Dedup_never_crosses_source_identity_and_explicit_retry_keys_correlate_only_their_own_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var snapshotId = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();
        const string key = "review-run-1";
        var pinnedRequest = DelegateRequest("codex", "same generation", "worktree", snapshotId, key);

        var pinned = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", pinnedRequest, ct));
        Assert.Null(pinned["error"]);
        var ordinaryRequest = DelegateRequest("codex", "same generation", "worktree", null, key);
        var ordinary = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", ordinaryRequest, ct));
        Assert.Null(ordinary["error"]);
        Assert.NotEqual(pinned["task_id"]!.GetValue<string>(), ordinary["task_id"]!.GetValue<string>());
        Assert.Null(ordinary["deduplicated"]);

        var ordinaryRetry = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", ordinaryRequest, ct));
        Assert.True(ordinaryRetry["deduplicated"]?.GetValue<bool>());
        Assert.Equal(ordinary["task_id"]!.GetValue<string>(), ordinaryRetry["task_id"]!.GetValue<string>());
        Assert.Null(ordinaryRetry["source_snapshot"]);

        var pinnedRetry = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", pinnedRequest, ct));
        Assert.True(pinnedRetry["deduplicated"]?.GetValue<bool>());
        Assert.Equal(pinned["task_id"]!.GetValue<string>(), pinnedRetry["task_id"]!.GetValue<string>());
        Assert.Equal(snapshotId, pinnedRetry["source_snapshot"]!["snapshot_id"]!.GetValue<string>());

        var freshSeat = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("codex", "same generation", "worktree", snapshotId), ct));
        Assert.Null(freshSeat["error"]);
        Assert.Null(freshSeat["deduplicated"]);
        Assert.NotEqual(pinned["task_id"]!.GetValue<string>(), freshSeat["task_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancelled_capture_removes_its_unregistered_store()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, _, _) = await SetUpCallerAsync(fixture);
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var cancellation = new CancellationTokenSource();
        var patchCalls = 0;
        hooks.Before = name =>
        {
            if (name == nameof(IGitService.WriteWorktreePatchAsync) && ++patchCalls == 2) cancellation.Cancel();
        };
        string[] Stores() => Directory.GetDirectories(Path.GetTempPath(), "octopus-collab-snapshot-*");
        var before = Stores();
        using var service = new CollabSourceSnapshotService(proxy);

        try
        {
            _ = await service.PrepareAsync(parent.Id, fixture.FeatureWorktree, fixture.Root, includeUncommitted: true, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }

        var leftover = Stores().Except(before).ToArray();
        try
        {
            Assert.Empty(leftover);
        }
        finally
        {
            foreach (var path in leftover) Directory.Delete(path, recursive: true);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancelled_materialization_retains_an_unproven_partial_delegate_worktree_registration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var coordinator = LocalWith(new CollabSourceSnapshotService(proxy), server);
        coordinator.RegisterGuiSession(bridge);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        using var cancellation = new CancellationTokenSource();
        hooks.Before = name =>
        {
            if (name == nameof(IGitService.ApplyPatchAsync)) cancellation.Cancel();
        };
        var before = project.Workspaces.Select(workspace => workspace.Id).ToHashSet();

        var result = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            DelegateRequest("claude", "cancel before first prompt", "read_only", prepared["snapshot_id"]!.GetValue<string>()),
            cancellation.Token));

        Assert.Equal("source_snapshot_unavailable", result["error"]?.GetValue<string>());
        Assert.StartsWith("retained", result["partial_worktree_cleanup"]?.GetValue<string>(), StringComparison.Ordinal);
        var added = project.Workspaces.Where(workspace => !before.Contains(workspace.Id)).ToArray();
        var retained = Assert.Single(added);
        Assert.True(Directory.Exists(retained.Path));
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(AppHost.Get<FakeAcpSessionFactory>().Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Oversized_input_payload_is_refused_before_being_retained()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var oversized = Path.Combine(fixture.FeatureWorktree, "oversized.payload");
        await using (var output = new FileStream(oversized, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[1024 * 1024];
            for (var i = 0; i < 32; i++) await output.WriteAsync(buffer, ct);
            await output.WriteAsync(buffer.AsMemory(0, 1), ct);
        }

        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));

        Assert.Equal("source_snapshot_unavailable", prepared["error"]?.GetValue<string>());
        Assert.Contains("limit", prepared["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact, FreshApp]
    public async Task List_peers_exposes_explicit_vendor_metadata_for_active_and_available_agents()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);

        var result = await coordinator.CallToolAsync(parent.Id, "list_peers", new JsonObject(), ct);
        Assert.Null(result["isError"]);
        var body = Body(result);
        var self = body["active_sessions"]!.AsArray().Cast<JsonObject>().Single(p => p["is_self"]!.GetValue<bool>());
        Assert.Equal("anthropic", self["model_vendor"]!.GetValue<string>());
        Assert.Equal("agent_catalog", self["model_vendor_source"]!.GetValue<string>());

        var agents = body["available_agents"]!.AsArray().Cast<JsonObject>().ToDictionary(a => a["agent_id"]!.GetValue<string>(), StringComparer.Ordinal);
        Assert.Equal("anthropic", agents["claude"]["model_vendor"]!.GetValue<string>());
        Assert.Equal("openai", agents["codex"]["model_vendor"]!.GetValue<string>());
        Assert.Equal("agent_catalog", agents["claude"]["model_vendor_source"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Only_snapshot_owner_can_release_pin_and_remove_capture_storage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var snapshotId = prepared["snapshot_id"]!.GetValue<string>();
        var service = AppHost.Get<ICollabSourceSnapshotService>();
        var store = service.Find(snapshotId)!.StoreDirectory;
        Assert.False(Directory.Exists(Path.Combine(store, "capture-check")));

        var outsider = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", WorkingDirectory = fixture.FeatureWorktree };
        AppHost.Get<IProjectService>().AddItem(project, outsider);
        var input = new JsonObject { ["snapshot_id"] = snapshotId };
        var refused = Body(await coordinator.CallToolAsync(outsider.Id, "release_source_snapshot", input, ct));
        Assert.Equal("source_snapshot_unavailable", refused["error"]?.GetValue<string>());
        Assert.True(Directory.Exists(store));

        var release = Body(await coordinator.CallToolAsync(parent.Id, "release_source_snapshot", input, ct));
        Assert.True(release["released"]!.GetValue<bool>());
        Assert.Null(service.Find(snapshotId));
        Assert.False(Directory.Exists(store));
        var delegation = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task",
            DelegateRequest("codex", "a retired pin", "worktree", snapshotId), ct));
        Assert.Equal("source_snapshot_unavailable", delegation["error"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Head_only_snapshot_materializes_the_pinned_commit_without_dirty_or_uncommitted_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await coordinator.CallToolAsync(parent.Id, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = false }, ct));
        Assert.True(prepared["error"] is null, prepared.ToJsonString());
        HoldDelegatedGuiTurnsInFlight();

        var result = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            DelegateRequest("codex", "head only", "worktree", prepared["snapshot_id"]!.GetValue<string>()),
            ct));

        Assert.Null(result["error"]);
        var copy = result["working_directory"]!.GetValue<string>();
        Assert.Equal(fixture.FeatureHead, Git(copy, "rev-parse", "HEAD").Trim());
        Assert.Equal("feature-commit", Assert.Single(File.ReadAllLines(Path.Combine(copy, "version"))));
        var workspaceId = result["workspace_id"]!.GetValue<string>();
        Assert.Contains(project.Workspaces, workspace => workspace.Id == workspaceId);
        var workspace = Body(await coordinator.CallToolAsync(parent.Id, "workspace_status",
            new JsonObject { ["task_id"] = result["task_id"]!.GetValue<string>() }, ct));
        Assert.Equal(workspaceId, workspace["workspace_id"]?.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(copy, "payload.txt")));
        Assert.Equal("", Git(copy, "status", "--porcelain=v1", "--untracked-files=all"));
    }


    [AvaloniaFact, FreshApp]
    public async Task Partial_cleanup_preserves_a_dirty_checkout_whose_git_identity_changed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var real = new CollabSourceSnapshotService(AppHost.Get<IGitService>());
        var materializer = new SnapshotSpy(real);
        using var coordinator = LocalWith(materializer, server);
        coordinator.RegisterGuiSession(bridge);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        string? target = null;
        materializer.BeforeMaterialize = path =>
        {
            target = path;
            Git(path, "switch", "-qc", "synthetic-replacement");
            File.WriteAllText(Path.Combine(path, "independent-work.txt"), "bounded synthetic user work");
            return Task.CompletedTask;
        };

        var result = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            DelegateRequest("codex", "replacement cleanup", "worktree", prepared["snapshot_id"]!.GetValue<string>()),
            ct));

        Assert.Equal("source_snapshot_mismatch", result["error"]?.GetValue<string>());
        Assert.NotNull(target);
        Assert.True(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(target, "independent-work.txt")));
        Assert.Equal("synthetic-replacement", Git(target, "branch", "--show-current").Trim());
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(AppHost.Get<FakeAcpSessionFactory>().Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancellation_after_materialization_before_admission_retains_the_worktree_without_child_or_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var real = new CollabSourceSnapshotService(AppHost.Get<IGitService>());
        var materializer = new SnapshotSpy(real);
        using var coordinator = LocalWith(materializer, server);
        coordinator.RegisterGuiSession(bridge);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var targetSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        materializer.AfterMaterialize = cancelled.Cancel;
        materializer.BeforeMaterialize = path =>
        {
            targetSeen.TrySetResult(path);
            return Task.CompletedTask;
        };
        var firstPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session => session.PromptHandler = (_, _, _, _) =>
        {
            firstPrompt.TrySetResult();
            return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
        };

        var result = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            DelegateRequest("codex", "late cancellation", "worktree", prepared["snapshot_id"]!.GetValue<string>()),
            cancelled.Token));

        Assert.Equal("delegation_cancelled", result["error"]?.GetValue<string>());
        Assert.StartsWith("retained", result["partial_worktree_cleanup"]?.GetValue<string>(), StringComparison.Ordinal);
        var target = await targetSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(Directory.Exists(target));
        Assert.Single(project.Workspaces);
        Assert.Single(project.Items);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(AppHost.Get<FakeAcpSessionFactory>().Created);
        Assert.False(firstPrompt.Task.IsCompleted);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_different_git_worktree_at_the_same_caller_path_cannot_inherit_the_old_pin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, _, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var former = fixture.FeatureWorktree + "-moved";
        var oldGitDirectory = Git(fixture.FeatureWorktree, "rev-parse", "--absolute-git-dir").Trim();
        Git(fixture.Root, "worktree", "move", fixture.FeatureWorktree, former);
        try
        {
            Git(fixture.Root, "worktree", "add", "-qb", "replacement-caller", fixture.FeatureWorktree, "main");
            var replacementGitDirectory = Git(fixture.FeatureWorktree, "rev-parse", "--absolute-git-dir").Trim();
            Assert.NotEqual(oldGitDirectory, replacementGitDirectory);
            var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session => session.PromptHandler = (_, _, _, _) =>
            {
                delivered.TrySetResult(Git(session.Plan.WorkingDirectory, "rev-parse", "HEAD").Trim());
                return Task.FromResult(new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" });
            };

            var result = Body(await coordinator.CallToolAsync(
                parent.Id,
                "delegate_task",
                DelegateRequest("codex", "same path replacement", "worktree", pin),
                ct));

            Assert.Equal("source_snapshot_unavailable", result["error"]?.GetValue<string>());
            Assert.False(delivered.Task.IsCompleted);
            Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        }
        finally
        {
            try { Git(fixture.Root, "worktree", "remove", "--force", former); } catch { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Retiring_a_stale_bridge_does_not_revoke_the_replacements_fresh_pin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, bridge, coordinator) = await SetUpCallerAsync(fixture);
        var snapshots = AppHost.Get<ICollabSourceSnapshotService>();
        _ = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var replacement = new RecordingBridge(parent.Id, "claude", "replacement", fixture.FeatureWorktree);
        coordinator.RegisterGuiSession(replacement);
        var fresh = Body(await PrepareAsync(coordinator, parent.Id, ct))["snapshot_id"]!.GetValue<string>();

        coordinator.UnregisterGuiSession(bridge);

        Assert.NotNull(snapshots.Find(fresh));
        coordinator.UnregisterGuiSession(replacement);
        Assert.Null(snapshots.Find(fresh));
    }

    [AvaloniaFact, FreshApp]
    public async Task Overlapping_exact_keyed_retries_share_one_materialization_and_changed_context_is_not_a_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var real = new CollabSourceSnapshotService(AppHost.Get<IGitService>());
        var materializer = new SnapshotSpy(real);
        using var coordinator = LocalWith(materializer, server);
        coordinator.RegisterGuiSession(bridge);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        materializer.BeforeMaterialize = async _ =>
        {
            Interlocked.Increment(ref entries);
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        };
        var prompts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session => session.PromptHandler = async (_, text, _, token) =>
        {
            prompts.Enqueue(text);
            await Task.Delay(Timeout.Infinite, token);
            return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
        };
        var request = DelegateRequest("codex", "keyed seat", "worktree", pin, "retry-this-seat");
        request["context_files"] = new JsonArray("version");

        var first = coordinator.CallToolAsync(parent.Id, "delegate_task", (JsonObject)request.DeepClone(), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var second = coordinator.CallToolAsync(parent.Id, "delegate_task", (JsonObject)request.DeepClone(), ct);
        release.TrySetResult();
        var responses = (await Task.WhenAll(first, second)).Select(Body).ToArray();
        for (var i = 0; i < 100 && AppHost.Get<FakeAcpSessionFactory>().Created.Count == 0; i++) await Task.Delay(50, ct);
        var taskIds = responses.Select(r => r["task_id"]?.GetValue<string>()).Where(id => id is not null).Distinct().ToArray();

        Assert.Single(taskIds);
        Assert.True(AppHost.Get<FakeAcpSessionFactory>().Created.Count <= 1);
        Assert.True(prompts.Count <= 1);
        Assert.Equal(1, entries);
        Assert.Equal(2, project.Items.Count);

        materializer.BeforeMaterialize = null;
        var serial = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", (JsonObject)request.DeepClone(), ct));
        Assert.True(serial["deduplicated"]?.GetValue<bool>());
        request["context_files"] = new JsonArray("payload.txt");
        var changed = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", request, ct));
        Assert.Null(changed["error"]);
        Assert.NotEqual(taskIds[0], changed["task_id"]?.GetValue<string>());
        Assert.False(changed["deduplicated"]?.GetValue<bool>() == true);
    }

    [AvaloniaFact, FreshApp]
    public async Task Changed_title_with_the_same_key_is_not_an_exact_inflight_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var materializer = new SnapshotSpy(new CollabSourceSnapshotService(AppHost.Get<IGitService>()));
        using var coordinator = LocalWith(materializer, server);
        coordinator.RegisterGuiSession(bridge);
        var pin = Body(await PrepareAsync(coordinator, parent.Id, ct))["snapshot_id"]!.GetValue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        materializer.BeforeMaterialize = async _ =>
        {
            Interlocked.Increment(ref entries);
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        };
        var request = DelegateRequest("codex", "inflight retry", "worktree", pin, "same-inflight-key");

        var first = coordinator.CallToolAsync(parent.Id, "delegate_task", (JsonObject)request.DeepClone(), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var changed = (JsonObject)request.DeepClone();
        changed["title"] = "changed inflight title";
        var second = coordinator.CallToolAsync(parent.Id, "delegate_task", changed, ct);
        release.TrySetResult();
        var responses = (await Task.WhenAll(first, second)).Select(Body).ToArray();

        Assert.All(responses, response => Assert.Null(response["error"]));
        Assert.Equal(2, responses.Select(response => response["task_id"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal(2, entries);
        Assert.Equal(3, project.Items.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Publication_failure_after_registration_releases_retained_snapshot_capacity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var coordinator = LocalWith(new CollabSourceSnapshotService(proxy), server);
        coordinator.RegisterGuiSession(bridge);
        var untrackedScans = 0;
        hooks.Before = name =>
        {
            if (name == nameof(IGitService.ListUntrackedFilesNulAsync) && Interlocked.Increment(ref untrackedScans) == 2)
            {
                hooks.Before = null;
                coordinator.UnregisterGuiSession(bridge);
            }
        };

        var failed = Body(await PrepareAsync(coordinator, parent.Id, ct));

        Assert.Equal("source_snapshot_unavailable", failed["error"]?.GetValue<string>());
        Assert.Contains("caller bridge", failed["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        coordinator.RegisterGuiSession(bridge);
        for (var index = 0; index < 32; index++)
        {
            var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
            Assert.True(prepared["error"] is null, $"valid preparation {index}: {prepared.ToJsonString()}");
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Oversized_staged_index_blob_is_refused_before_any_patch_is_generated()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var path = Path.Combine(fixture.FeatureWorktree, "queued.dat");
        await using (var stream = File.Create(path)) stream.SetLength(32L * 1024 * 1024 + 1);
        Git(fixture.FeatureWorktree, "add", "queued.dat");
        File.Delete(path);
        var (_, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var coordinator = LocalWith(new CollabSourceSnapshotService(proxy), server);
        coordinator.RegisterGuiSession(bridge);
        var patchCalls = 0;
        hooks.Before = name =>
        {
            if (name == nameof(IGitService.WriteWorktreePatchAsync)) patchCalls++;
        };

        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));

        Assert.Equal("source_snapshot_unavailable", prepared["error"]?.GetValue<string>());
        Assert.Contains("limit", prepared["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, patchCalls);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Unignored_untracked_special_file_is_refused_without_opening_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var fifo = Path.Combine(fixture.FeatureWorktree, "synthetic.fifo");
        using (var mkfifo = Process.Start("/usr/bin/mkfifo", fifo)!)
        {
            await mkfifo.WaitForExitAsync(ct);
            Assert.Equal(0, mkfifo.ExitCode);
        }
        var (_, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var coordinator = LocalWith(new CollabSourceSnapshotService(proxy), server);
        coordinator.RegisterGuiSession(bridge);
        var patchCalls = 0;
        hooks.Before = name =>
        {
            if (name == nameof(IGitService.WriteWorktreePatchAsync)) patchCalls++;
        };

        var prepared = await PrepareAsync(coordinator, parent.Id, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        var body = Body(prepared);

        Assert.Equal("source_snapshot_unavailable", body["error"]?.GetValue<string>());
        Assert.Contains("unsupported", body["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, patchCalls);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
    }


    [AvaloniaFact, FreshApp]
    public async Task Cancellation_after_materialization_retains_independently_written_ignored_content()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        File.AppendAllText(Path.Combine(fixture.Root, ".git", "info", "exclude"), "\nignored.tmp\n");
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var materializer = new SnapshotSpy(new CollabSourceSnapshotService(AppHost.Get<IGitService>()));
        using var coordinator = LocalWith(materializer, server);
        coordinator.RegisterGuiSession(bridge);
        var prepared = Body(await coordinator.CallToolAsync(parent.Id, "prepare_source_snapshot", new JsonObject { ["include_uncommitted"] = false }, ct));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var targetSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        materializer.BeforeMaterialize = path => { targetSeen.TrySetResult(path); return Task.CompletedTask; };
        materializer.AfterMaterialize = () =>
        {
            File.WriteAllText(Path.Combine(targetSeen.Task.Result, "ignored.tmp"), "independent ignored data\n");
            cancelled.Cancel();
        };
        var result = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("codex", "cancel ignored", "worktree", prepared["snapshot_id"]!.GetValue<string>()), cancelled.Token));
        var target = await targetSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("delegation_cancelled", result["error"]?.GetValue<string>());
        Assert.Equal("retained_independent_content", result["partial_worktree_cleanup"]?.GetValue<string>());
        Assert.True(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(target, "ignored.tmp")));
        Assert.Single(project.Items);
    }

    [AvaloniaFact, FreshApp]
    public async Task Caller_replacement_during_materialization_cannot_publish_a_child()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (project, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var materializer = new SnapshotSpy(new CollabSourceSnapshotService(AppHost.Get<IGitService>()));
        using var coordinator = LocalWith(materializer, server);
        coordinator.RegisterGuiSession(bridge);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        materializer.AfterMaterialize = () => coordinator.UnregisterGuiSession(bridge);
        var result = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("codex", "stale caller", "worktree", prepared["snapshot_id"]!.GetValue<string>()), ct));
        Assert.Equal("source_snapshot_unavailable", result["error"]?.GetValue<string>());
        Assert.Single(project.Items);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
        Assert.Empty(AppHost.Get<FakeAcpSessionFactory>().Created);
    }

    [AvaloniaFact, FreshApp]
    public async Task Changed_title_with_the_same_key_is_not_an_exact_admitted_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var (_, parent, bridge, coordinator) = await SetUpCallerAsync(fixture);
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        var pin = prepared["snapshot_id"]!.GetValue<string>();
        HoldDelegatedGuiTurnsInFlight();
        var first = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", DelegateRequest("codex", "same goal", "worktree", pin, "same-key"), ct));
        var changed = DelegateRequest("codex", "same goal", "worktree", pin, "same-key");
        changed["title"] = "different title";
        var second = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", changed, ct));
        Assert.Null(second["error"]);
        Assert.False(second["deduplicated"]?.GetValue<bool>() == true);
        Assert.NotEqual(first["task_id"]?.GetValue<string>(), second["task_id"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Oversized_staged_preimage_is_refused_before_patch_generation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new SnapshotFixture();
        var path = Path.Combine(fixture.FeatureWorktree, "large.bin");
        await using (var stream = File.Create(path)) stream.SetLength(32L * 1024 * 1024 + 1);
        Git(fixture.FeatureWorktree, "add", "large.bin");
        Git(fixture.FeatureWorktree, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "commit", "-qm", "large preimage");
        File.WriteAllText(path, "small\n");
        Git(fixture.FeatureWorktree, "add", "large.bin");
        var (_, parent, bridge, _) = await SetUpCallerAsync(fixture);
        using var server = new CollabMcpServer();
        var proxy = DispatchProxy.Create<IGitService, GitProxy>();
        var hooks = (GitProxy)(object)proxy;
        hooks.Real = AppHost.Get<IGitService>();
        using var coordinator = LocalWith(new CollabSourceSnapshotService(proxy), server);
        coordinator.RegisterGuiSession(bridge);
        var patchCalls = 0;
        hooks.Before = name => { if (name == nameof(IGitService.WriteWorktreePatchAsync)) patchCalls++; };
        var prepared = Body(await PrepareAsync(coordinator, parent.Id, ct));
        Assert.Equal("source_snapshot_unavailable", prepared["error"]?.GetValue<string>());
        Assert.Equal(0, patchCalls);
    }

    private static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(20_000);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }
}
