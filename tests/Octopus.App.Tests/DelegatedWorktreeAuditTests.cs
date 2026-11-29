using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-of-delegation worktree lifecycle audit. It is read-only, registers an unmanaged worktree with the existing
/// cleanup service, retains dirty/ahead/untracked/uncertain work, and lets the user's cleanup settings decide whether
/// clean work may be removed later. The audit itself never merges, discards or removes a real worktree.
/// </summary>
public sealed class DelegatedWorktreeAuditTests
{
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class RecordingCleanup : IWorkspaceCleanupService
    {
        public event EventHandler? Changed;
        public WorkspaceCleanupRunSummary? LastRun => null;
        public bool IsRunning => false;
        public List<(Project Project, string Path, string? Branch)> Audits { get; } = [];

        public void Start() { }

        public Task<IReadOnlyList<WorkspaceCleanupCandidate>> InspectAllAsync(bool? fetchRemotes = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkspaceCleanupCandidate>>([]);

        public Task<WorkspaceCleanupRunSummary> RunAutoCleanupAsync(bool isAutomatic = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkspaceCleanupRunSummary(DateTimeOffset.UtcNow, isAutomatic, 0, []));

        public Task<WorkspaceCleanupRunSummary> CleanSelectedAsync(IReadOnlyList<WorkspaceCleanupSelection> selections, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkspaceCleanupRunSummary(DateTimeOffset.UtcNow, false, 0, []));

        public Task<DelegatedWorktreeAudit> AuditDelegatedWorktreeAsync(Project project, string worktreePath, string? branch, CancellationToken cancellationToken = default)
        {
            Audits.Add((project, worktreePath, branch));
            return Task.FromResult(new DelegatedWorktreeAudit(
                "", worktreePath, branch, DelegatedWorktreeAuditState.Retained,
                false, false, false, false, false, 0, 0, 0,
                WorkspaceCleanupReason.None, WorkspaceProtectionReason.None, "recorded"));
        }

        public void Dispose()
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string? FindGit()
    {
        var locator = new Octopus.Platform.Unix.UnixExecutableLocator();
        return locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
    }

    private static void Git(string dir, params string[] args)
    {
        var git = FindGit()!;
        var r = new ProcessRunner().RunAsync(git, ["-C", dir, "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", .. args]).GetAwaiter().GetResult();
        Assert.True(r.Succeeded, r.StandardError);
    }

    private static (string Root, string Repo) CreateGitRepo(string name = "AuditDemo")
    {
        var root = Directory.CreateTempSubdirectory("octopus-audit-test-").FullName;
        var repo = Path.Combine(root, name);
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "user.name", "Tester");
        Git(repo, "config", "user.email", "t@example.com");
        Git(repo, "config", "commit.gpgsign", "false");
        Git(repo, "config", "core.hooksPath", "/dev/null");
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-q", "-m", "init");
        return (root, repo);
    }

    private static WorkspaceCleanupService CreateAuditService(TimeProvider? time = null) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IWorkspaceManager>(),
            AppHost.Get<IGitService>(),
            new StubGitHubTasks(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<TerminalSessionRegistry>(),
            options: new WorkspaceCleanupOptions { AutoStart = false, TimeProvider = time });

    private sealed class StubGitHubTasks : IGitHubTaskProvider
    {
        public Task<TaskProviderResult> ListIssuesAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TaskProviderResult(true, null, []));

        public Task<TaskProviderResult> ListPullRequestsAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TaskProviderResult(true, null, []));

        public Task<IReadOnlyList<PullRequestMergeInfo>> ListMergedPullRequestsAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PullRequestMergeInfo>>([]);
    }

    [AvaloniaFact, FreshApp]
    public async Task Audit_retains_dirty_untracked_and_ahead_worktrees_and_keeps_them_registered()
    {
        if (FindGit() is null) return;
        var (root, repo) = CreateGitRepo();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var manager = AppHost.Get<IWorkspaceManager>();
            var settings = AppHost.Get<ISettingsStore>();
            var project = projects.AddProject(repo, "AuditDemo");

            var dirty = (await manager.CreateAsync(project, new CreateWorkspaceRequest(true, "audit/dirty", "main", false, null, false, WorkspaceAfterCreate.None))).Workspace!;
            File.WriteAllText(Path.Combine(dirty.Path, "README.md"), "changed\n");

            var untracked = (await manager.CreateAsync(project, new CreateWorkspaceRequest(true, "audit/untracked", "main", false, null, false, WorkspaceAfterCreate.None))).Workspace!;
            File.WriteAllText(Path.Combine(untracked.Path, "new-file.txt"), "draft\n");

            var ahead = (await manager.CreateAsync(project, new CreateWorkspaceRequest(true, "audit/ahead", "main", false, null, false, WorkspaceAfterCreate.None))).Workspace!;
            File.WriteAllText(Path.Combine(ahead.Path, "work.txt"), "work\n");
            Git(ahead.Path, "add", ".");
            Git(ahead.Path, "commit", "-q", "-m", "unmerged work");

            settings.Update(s =>
            {
                s.WorkspaceCleanup.DeleteMerged = true;
                s.WorkspaceCleanup.DeleteUnchanged = true;
                s.WorkspaceCleanup.DeleteInactive = true;
                s.WorkspaceCleanup.UnchangedGraceHours = 0;
            });

            using var cleanup = CreateAuditService(new FakeTime(DateTimeOffset.UtcNow.AddDays(40)));

            var dirtyAudit = await cleanup.AuditDelegatedWorktreeAsync(project, dirty.Path, dirty.Branch);
            var untrackedAudit = await cleanup.AuditDelegatedWorktreeAsync(project, untracked.Path, untracked.Branch);
            var aheadAudit = await cleanup.AuditDelegatedWorktreeAsync(project, ahead.Path, ahead.Branch);

            Assert.True(dirtyAudit.IsDirty);
            Assert.False(dirtyAudit.HasUntracked);
            Assert.True(untrackedAudit.HasUntracked);
            Assert.True(aheadAudit.IsAhead);
            Assert.All([dirtyAudit, untrackedAudit, aheadAudit], a =>
            {
                Assert.True(a.IsRetained);
                Assert.False(a.Registered);
                Assert.True(Directory.Exists(a.Path));
                Assert.Contains(project.Workspaces, w => w.Path == a.Path);
            });
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Audit_retains_uncertain_paths_without_registering_them()
    {
        if (FindGit() is null) return;
        var (root, repo) = CreateGitRepo();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(repo, "AuditDemo");
            using var cleanup = CreateAuditService();

            var mainWorktree = await cleanup.AuditDelegatedWorktreeAsync(project, repo, "main");
            var missing = await cleanup.AuditDelegatedWorktreeAsync(project, Path.Combine(root, "missing"), null);

            Assert.True(mainWorktree.IsUncertain);
            Assert.True(mainWorktree.IsRetained);
            Assert.False(mainWorktree.Registered);
            Assert.True(missing.IsUncertain);
            Assert.True(missing.IsRetained);
            Assert.False(missing.Registered);
            Assert.Empty(project.Workspaces);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Audit_registers_an_unmanaged_clean_worktree_with_the_cleanup_service()
    {
        if (FindGit() is null) return;
        var (root, repo) = CreateGitRepo();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var git = AppHost.Get<IGitService>();
            var project = projects.AddProject(repo, "AuditDemo");
            var path = Path.Combine(root, "unmanaged");
            var added = await git.AddWorktreeAsync(repo, path, "audit/unmanaged", "main", createBranch: true);
            Assert.True(added.Succeeded, added.Error);

            using var cleanup = CreateAuditService(new FakeTime(DateTimeOffset.UtcNow.AddDays(40)));
            var audit = await cleanup.AuditDelegatedWorktreeAsync(project, path, "audit/unmanaged");

            Assert.True(audit.Registered);
            Assert.True(audit.IsRetained);
            Assert.Equal("cleanup_disabled", audit.Reason);
            Assert.Single(project.Workspaces);
            Assert.Equal(Path.GetFullPath(path), project.Workspaces[0].Path);
            Assert.True(Directory.Exists(path));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Audit_respects_cleanup_settings_and_never_removes_a_clean_worktree()
    {
        if (FindGit() is null) return;
        var (root, repo) = CreateGitRepo();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var manager = AppHost.Get<IWorkspaceManager>();
            var settings = AppHost.Get<ISettingsStore>();
            var project = projects.AddProject(repo, "AuditDemo");
            var disabled = (await manager.CreateAsync(project, new CreateWorkspaceRequest(true, "audit/disabled", "main", false, null, false, WorkspaceAfterCreate.None))).Workspace!;
            var enabled = (await manager.CreateAsync(project, new CreateWorkspaceRequest(true, "audit/enabled", "main", false, null, false, WorkspaceAfterCreate.None))).Workspace!;

            settings.Update(s =>
            {
                s.WorkspaceCleanup.DeleteUnchanged = false;
                s.WorkspaceCleanup.DeleteMerged = false;
                s.WorkspaceCleanup.DeleteInactive = false;
            });
            var time = new FakeTime(DateTimeOffset.UtcNow.AddDays(40));
            using var cleanup = CreateAuditService(time);

            var disabledAudit = await cleanup.AuditDelegatedWorktreeAsync(project, disabled.Path, disabled.Branch);
            Assert.True(disabledAudit.IsRetained);
            Assert.Equal("cleanup_disabled", disabledAudit.Reason);

            settings.Update(s =>
            {
                s.WorkspaceCleanup.DeleteUnchanged = true;
                s.WorkspaceCleanup.UnchangedGraceHours = 0;
            });
            var enabledAudit = await cleanup.AuditDelegatedWorktreeAsync(project, enabled.Path, enabled.Branch);

            Assert.Equal(DelegatedWorktreeAuditState.EligibleForCleanup, enabledAudit.State);
            Assert.Equal("matches_enabled_cleanup_rules", enabledAudit.Reason);
            Assert.True(Directory.Exists(disabled.Path));
            Assert.True(Directory.Exists(enabled.Path));
            Assert.Equal(2, project.Workspaces.Count);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Audit_retains_a_pinned_clean_worktree_even_when_a_rule_matches()
    {
        if (FindGit() is null) return;
        var (root, repo) = CreateGitRepo();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var manager = AppHost.Get<IWorkspaceManager>();
            var settings = AppHost.Get<ISettingsStore>();
            var project = projects.AddProject(repo, "AuditDemo");
            var pinned = (await manager.CreateAsync(project, new CreateWorkspaceRequest(true, "audit/pinned", "main", false, null, false, WorkspaceAfterCreate.None))).Workspace!;
            projects.SetWorkspacePinned(project, pinned.Id, true);
            settings.Update(s =>
            {
                s.WorkspaceCleanup.DeleteUnchanged = true;
                s.WorkspaceCleanup.UnchangedGraceHours = 0;
            });

            using var cleanup = CreateAuditService(new FakeTime(DateTimeOffset.UtcNow.AddDays(40)));
            var audit = await cleanup.AuditDelegatedWorktreeAsync(project, pinned.Path, pinned.Branch);

            Assert.True(audit.IsRetained);
            Assert.Equal("protected", audit.Reason);
            Assert.True(audit.Protections.HasFlag(WorkspaceProtectionReason.Pinned));
            Assert.True(Directory.Exists(pinned.Path));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task A_settled_worktree_delegation_runs_the_audit()
    {
        if (FindGit() is null) return;
        var (root, repo) = CreateGitRepo();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(repo, "AuditDemo");
            var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main", Surface = AgentSurface.Gui };
            projects.AddItem(project, parent);

            var recording = new RecordingCleanup();
            using var coordinator = new CollabCoordinator(
                projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                tabRegistryFactory: () => AppHost.Get<ITabContentRegistry>(),
                workspaceManagerFactory: () => AppHost.Get<IWorkspaceManager>(),
                workspaceCleanupFactory: () => recording);

            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session =>
            {
                session.PromptHandler = async (_, _, _, token) =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" };
                };
            };

            var ct = TestContext.Current.CancellationToken;
            var result = await coordinator.CallToolAsync(parent.Id, "delegate_task", new System.Text.Json.Nodes.JsonObject
            {
                ["target"] = "codex",
                ["title"] = "Audit worktree",
                ["goal"] = "Do the work.",
                ["isolation"] = "worktree",
                ["surface"] = "gui",
            }, ct);

            Assert.Null(result["isError"]);
            var body = System.Text.Json.Nodes.JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            var childId = body["session_id"]!.GetValue<string>();
            var workspace = Assert.Single(project.Workspaces);
            Assert.Equal(workspace.Path, body["working_directory"]!.GetValue<string>());

            coordinator.NotifyTurnCompleted(childId, "Done.");

            for (var i = 0; i < 100 && coordinator.LastWorktreeAudit is null; i++) await Task.Delay(25, ct);
            var audit = coordinator.LastWorktreeAudit;
            Assert.NotNull(audit);
            await audit!;

            var recorded = Assert.Single(recording.Audits);
            Assert.Equal(workspace.Path, recorded.Path);
            Assert.True(Directory.Exists(workspace.Path));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
