using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Tests.Explorer;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public class ProjectRelocateTests
{
    private static (ProjectService Service, InMemoryProjectStore Store) CreateService(bool ignoreCase = false)
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase));
        service.LoadAsync().GetAwaiter().GetResult();
        return (service, store);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met within the timeout.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Relocate_preserves_project_id_and_all_metadata_and_persists()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-meta-").FullName;
        var oldDir = Path.Combine(root, "MyApp");
        var newDir = Path.Combine(root, "Work", "MyApp-v2");
        var missingWsDir = Path.Combine(root, "old-worktree");
        Directory.CreateDirectory(Path.Combine(oldDir, "packages", "web"));
        Directory.CreateDirectory(Path.Combine(newDir, "packages", "web"));
        File.WriteAllText(Path.Combine(oldDir, "README.md"), "# old");
        File.WriteAllText(Path.Combine(newDir, "README.md"), "# new");
        try
        {
            var (service, store) = CreateService();
            var project = service.AddProject(oldDir, "My Custom App");
            var originalId = project.Id;
            var originalCreatedAt = project.CreatedAt;

            service.SetProjectAppearance(project.Id, "#10B981", "rocket", "thumb-1.png");
            service.SetProjectHidden(project.Id, true);
            service.SetProjectAgentAccount(project.Id, "claude", "acc-pro");
            service.SetProjectAgentBackend(project.Id, "codex", "provider:openai-team");
            service.SetProjectSandbox(project.Id, new ProjectSandboxConfig { Enabled = true, ProfileId = "docker-default" });
            var runConfig = service.AddRunConfiguration(project, new ProjectRunConfiguration { Name = "Test", Command = "dotnet test" });
            var group = service.AddGroup("Backend", [project.Id]);

            var ws = service.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/login",
                Branch = "feat/login",
                Path = missingWsDir,
                IsPinned = true,
                Task = new WorkspaceTaskLink { Kind = WorkspaceTaskKind.GitHubIssue, Key = "#180", Title = "Relocate" },
            });

            var defaultAgent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Claude",
                CustomTitle = "Lead Architect",
                AcpSessionId = "acp-42",
                Launch = new AgentLaunchOptions { SessionId = "sess-42", Model = "claude-opus" },
                WorkingDirectory = null,
            };
            var explicitRootTerminal = new ProjectItem
            {
                Kind = ProjectItemKind.Terminal,
                Title = "zsh",
                WorkingDirectory = oldDir,
            };
            var subdirTerminal = new ProjectItem
            {
                Kind = ProjectItemKind.Terminal,
                Title = "web",
                WorkingDirectory = Path.Combine(oldDir, "packages", "web"),
            };
            var worktreeAgent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Title = "Codex",
                WorkspaceId = ws.Id,
                WorkingDirectory = missingWsDir,
            };
            var readmeFile = new ProjectItem
            {
                Kind = ProjectItemKind.File,
                Title = "README.md",
                FilePath = Path.Combine(oldDir, "README.md"),
            };

            service.AddItem(project, defaultAgent);
            service.AddItem(project, explicitRootTerminal);
            service.AddItem(project, subdirTerminal);
            service.AddItem(project, worktreeAgent);
            service.AddItem(project, readmeFile);
            service.ActivateItem(defaultAgent.Id);
            service.SetDockLayout(project, "{\"layout\":\"keep\"}");

            // Simulate user moving/deleting old folder before relocating.
            Directory.Delete(oldDir, recursive: true);

            ProjectChangedEventArgs? relocatedEvent = null;
            service.Changed += (_, e) =>
            {
                if (e.Kind == ProjectChangeKind.Projects && e.PreviousPath is not null)
                {
                    relocatedEvent = e;
                }
            };

            var result = service.RelocateProject(project.Id, newDir + Path.DirectorySeparatorChar);

            Assert.True(result.Succeeded);
            Assert.Equal(ProjectRelocateError.None, result.Error);
            Assert.Equal(oldDir, result.PreviousPath);
            Assert.Equal(newDir, result.NewPath);
            Assert.NotNull(relocatedEvent);
            Assert.Equal(oldDir, relocatedEvent!.PreviousPath);
            Assert.Same(project, relocatedEvent.Project);

            // Identity and metadata are fully preserved.
            Assert.Equal(originalId, project.Id);
            Assert.Equal("My Custom App", project.Name);
            Assert.Equal(newDir, project.Path);
            Assert.Equal(group.Id, project.GroupId);
            Assert.Equal("#10B981", project.Color);
            Assert.Equal("rocket", project.Icon);
            Assert.Equal("thumb-1.png", project.Image);
            Assert.True(project.IsHidden);
            Assert.Equal("acc-pro", project.AgentAccounts["claude"]);
            Assert.Equal("provider:openai-team", project.AgentBackends["codex"]);
            Assert.Equal("docker-default", project.Sandbox?.ProfileId);
            Assert.Single(project.RunConfigurations, c => c.Id == runConfig.Id);
            Assert.Equal(originalCreatedAt, project.CreatedAt);
            Assert.Equal(defaultAgent.Id, project.ActiveItemId);
            Assert.Equal("{\"layout\":\"keep\"}", project.DockLayout);

            // Items & workspaces preserved, with default-workspace paths remapped cleanly.
            Assert.Equal(5, project.Items.Count);
            Assert.Equal("acp-42", defaultAgent.AcpSessionId);
            Assert.Equal("sess-42", defaultAgent.Launch?.SessionId);
            Assert.Null(defaultAgent.WorkingDirectory);
            Assert.Equal(newDir, AgentLaunchPaths.EffectiveWorkingDirectory(project, defaultAgent));
            Assert.Equal(newDir, explicitRootTerminal.WorkingDirectory);
            Assert.Equal(Path.Combine(newDir, "packages", "web"), subdirTerminal.WorkingDirectory);
            Assert.Equal(ws.Id, worktreeAgent.WorkspaceId);
            Assert.Equal(missingWsDir, worktreeAgent.WorkingDirectory);
            // Missing worktree directory falls back cleanly to new project root on launch while keeping WorkspaceId.
            Assert.Equal(newDir, AgentLaunchPaths.EffectiveWorkingDirectory(project, worktreeAgent));
            Assert.Equal(Path.Combine(newDir, "README.md"), readmeFile.FilePath);
            var keptWs = Assert.Single(project.Workspaces);
            Assert.Equal(ws.Id, keptWs.Id);
            Assert.Equal(missingWsDir, keptWs.Path);
            Assert.True(keptWs.IsPinned);
            Assert.Equal("#180", keptWs.Task?.Key);

            // Flush & reload preserves everything on disk.
            await service.FlushAsync();
            var saved = await store.LoadAsync(TestContext.Current.CancellationToken);
            var savedProject = Assert.Single(saved.Projects);
            Assert.Equal(originalId, savedProject.Id);
            Assert.Equal(newDir, savedProject.Path);
            Assert.Equal(group.Id, savedProject.GroupId);
            Assert.Equal("rocket", savedProject.Icon);
            Assert.Equal("thumb-1.png", savedProject.Image);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Relocate_rejects_missing_file_invalid_duplicate_and_remote_paths()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-validate-").FullName;
        var dirA = Path.Combine(root, "AppA");
        var dirB = Path.Combine(root, "AppB");
        var filePath = Path.Combine(root, "not-a-dir.txt");
        var missingDir = Path.Combine(root, "does-not-exist");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllText(filePath, "hello");
        try
        {
            var (service, _) = CreateService(ignoreCase: true);
            var projectA = service.AddProject(dirA, "Alpha");
            var projectB = service.AddProject(dirB, "Beta");
            var sshProject = service.AddProject("/srv/app", "SshApp", sshHost: "devbox");
            var remoteProject = service.AddRemoteProject("host-1", "r-1", "/srv/remote", "RemoteApp");

            // Unknown project
            Assert.Equal(ProjectRelocateError.ProjectNotFound, service.RelocateProject("missing-id", dirB).Error);

            // Remote / SSH unsupported in local MVP
            Assert.Equal(ProjectRelocateError.UnsupportedLocation, service.RelocateProject(sshProject.Id, dirB).Error);
            Assert.Equal(ProjectRelocateError.UnsupportedLocation, service.RelocateProject(remoteProject.Id, dirB).Error);

            // Empty / whitespace
            Assert.Equal(ProjectRelocateError.PathRequired, service.RelocateProject(projectA.Id, "   ").Error);

            // Relative / malformed paths
            Assert.Equal(ProjectRelocateError.InvalidPath, service.RelocateProject(projectA.Id, "relative/path").Error);
            Assert.Equal(ProjectRelocateError.InvalidPath, service.RelocateProject(projectA.Id, Path.Combine(root, "bad\0dir")).Error);

            // Regular file (not a directory)
            Assert.Equal(ProjectRelocateError.NotADirectory, service.RelocateProject(projectA.Id, filePath).Error);

            // Non-existent directory
            Assert.Equal(ProjectRelocateError.DirectoryNotFound, service.RelocateProject(projectA.Id, missingDir).Error);

            // Occupied by another project (exact, trailing slash, and case-insensitive match)
            var dupExact = service.RelocateProject(projectA.Id, dirB);
            Assert.False(dupExact.Succeeded);
            Assert.Equal(ProjectRelocateError.PathAlreadyInUse, dupExact.Error);
            Assert.Same(projectB, dupExact.ConflictingProject);

            var dupSlash = service.RelocateProject(projectA.Id, dirB + Path.DirectorySeparatorChar);
            Assert.Equal(ProjectRelocateError.PathAlreadyInUse, dupSlash.Error);

            // Project A was untouched by all rejected calls
            Assert.Equal(dirA, projectA.Path);

            // Relocating to its own existing path is allowed (e.g., folder restored at same location)
            var selfResult = service.RelocateProject(projectA.Id, dirA);
            Assert.True(selfResult.Succeeded);
            Assert.Equal(dirA, projectA.Path);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void PathComparer_handles_case_insensitivity_and_trailing_separators()
    {
        var caseInsensitive = new PathComparer(ignoreCase: true);
        Assert.True(caseInsensitive.Equals("/Users/Dev/MyApp", "/users/dev/myapp/"));
        Assert.True(caseInsensitive.IsUnderOrEqual("/Users/Dev/MyApp", "/users/dev/myapp/src/Program.cs"));
        Assert.False(caseInsensitive.IsUnderOrEqual("/Users/Dev/MyApp", "/users/dev/myapp-v2/src/Program.cs"));

        var caseSensitive = new PathComparer(ignoreCase: false);
        Assert.False(caseSensitive.Equals("/Users/Dev/MyApp", "/users/dev/myapp"));

        // Nearest existing ancestor lookup walks up from a missing path.
        var root = Directory.CreateTempSubdirectory("octopus-nearest-").FullName;
        try
        {
            var missingChild = Path.Combine(root, "Moved", "Deep");
            Assert.Equal(root, RelocateProjectView.FindNearestExistingDirectory(missingChild));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Rail_group_icon_and_context_menu_reflect_relocated_project()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-rail-").FullName;
        var oldDir = Path.Combine(root, "OldFolder");
        var newDir = Path.Combine(root, "NewFolder");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var rail = AppHost.Get<ProjectRailViewModel>();
            var opener = AppHost.Get<IItemOpener>();
            var dialogs = AppHost.Get<FakeDialogService>();

            var project = projects.AddProject(oldDir, "Atlas");
            var other = projects.AddProject(Path.Combine(root, "Other"), "Other");
            Directory.CreateDirectory(other.Path);
            projects.SetProjectAppearance(project.Id, "#0EA5E9", nameof(TKCode.Arc.Icons.Lucide.LucideIconKind.Rocket), null);
            var group = projects.AddGroup("Core", [project.Id]);
            var ssh = projects.AddProject("/srv/code", "RemoteBox", sshHost: "devbox", activate: false);

            var localChipBefore = rail.Chips.Single(c => c.Id == project.Id);
            Assert.True(localChipBefore.CanRelocate);
            var localEntries = ProjectChipView.ContextMenuEntriesOf(localChipBefore);
            Assert.Contains(localEntries, e => e.Header == AppLangResources.Get(AppLangResourceKind.RelocateProject));

            projects.SetActiveDevice(DeviceKeys.Ssh("devbox"));
            var sshChip = rail.Chips.Single(c => c.Id == ssh.Id);
            Assert.False(sshChip.CanRelocate);
            var sshEntries = ProjectChipView.ContextMenuEntriesOf(sshChip);
            Assert.DoesNotContain(sshEntries, e => e.Header == AppLangResources.Get(AppLangResourceKind.RelocateProject));

            projects.SetActiveDevice(DeviceKeys.Local);

            // Interactive flow via PickAndRelocateProjectAsync: rejects missing, rejects duplicate, then succeeds!
            dialogs.RelocateAnswers.Enqueue(Path.Combine(root, "missing"));
            dialogs.RelocateAnswers.Enqueue(other.Path);
            dialogs.RelocateAnswers.Enqueue(newDir);

            var result = await opener.PickAndRelocateProjectAsync(project.Id);

            Assert.NotNull(result);
            Assert.True(result!.Succeeded);
            Assert.Equal(3, dialogs.RelocatePrompts.Count);
            Assert.Null(dialogs.RelocatePrompts[0].InitialError);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.NewProjectFolderMissing), dialogs.RelocatePrompts[1].InitialError);
            Assert.Equal(
                AppLangResources.Format(AppLangResourceKind.RelocateProjectErrorDuplicate, "Other"),
                dialogs.RelocatePrompts[2].InitialError);

            // Rail preserves project id, group membership, icon, and updates path & tooltip.
            var chipAfter = rail.Chips.Single(c => c.Id == project.Id);
            Assert.Equal("Atlas", chipAfter.Name);
            Assert.Equal(newDir, chipAfter.Path);
            Assert.Equal(group.Id, chipAfter.GroupId);
            Assert.Contains(newDir, chipAfter.Tip);
            Assert.Equal(TKCode.Arc.Icons.Lucide.LucideIconKind.Rocket, chipAfter.IconKind);
            var groupVm = rail.Entries.OfType<ProjectGroupViewModel>().Single(g => g.Id == group.Id);
            Assert.Contains(groupVm.Chips, c => c.Id == project.Id);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Project_panel_detects_missing_path_preserves_missing_workspace_and_refreshes_git_after_relocate()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repo = new ExplorerFixture();
        repo.InitRepository();
        repo.Write("hello.txt", "world\n");
        repo.Git("add", ".");
        repo.Git("commit", "-q", "-m", "init");

        var root = Directory.CreateTempSubdirectory("octopus-relocate-panel-").FullName;
        var vanishedDir = Path.Combine(root, "VanishedApp");
        var missingWsDir = Path.Combine(root, "VanishedWorktree");
        Directory.CreateDirectory(vanishedDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var panel = AppHost.Get<ProjectPanelViewModel>();
            panel.WorkspaceSyncDelay = TimeSpan.Zero;
            var workspaceManager = AppHost.Get<IWorkspaceManager>();

            var project = projects.AddProject(vanishedDir, "MovedRepo");
            var ws = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/old",
                Branch = "feat/old",
                Path = missingWsDir,
            });
            Directory.Delete(vanishedDir, recursive: true);

            // Force re-probe after folder disappeared
            projects.SetCurrent(project.Id);
            // Switch away and back to trigger fresh probe on the missing folder
            var dummyDir = Path.Combine(root, "Dummy");
            Directory.CreateDirectory(dummyDir);
            var dummy = projects.AddProject(dummyDir, "Dummy");
            projects.SetCurrent(project.Id);

            await WaitUntil(() => panel.IsProjectPathMissing);
            Assert.True(panel.IsProjectPathMissing);
            Assert.False(panel.IsGitProject);

            // Relocate to the real git repo directory.
            var relocated = projects.RelocateProject(project.Id, repo.Root);
            Assert.True(relocated.Succeeded);

            await WaitUntil(() => !panel.IsProjectPathMissing && panel.IsGitProject);
            Assert.Equal(repo.Root, panel.ProjectPath);
            Assert.False(panel.IsProjectPathMissing);
            Assert.True(panel.IsGitProject);
            Assert.False(string.IsNullOrWhiteSpace(panel.DefaultBranchName));

            // Syncing workspaces does NOT delete the missing worktree record and marks it missing in the UI.
            await workspaceManager.SyncAsync(project, TestContext.Current.CancellationToken);
            Assert.Contains(project.Workspaces, w => w.Id == ws.Id);
            await WaitUntil(() => panel.WorkspaceGroups.Any(g => g.Workspace?.Id == ws.Id && g.IsPathMissing));
            var missingGroup = panel.WorkspaceGroups.Single(g => g.Workspace?.Id == ws.Id);
            Assert.True(missingGroup.IsPathMissing);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Relocate_refreshes_shell_explorer_watchers_git_and_terminal_launch_cwd()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repoA = new ExplorerFixture();
        repoA.Write("old-only.txt", "old\n");

        using var repoB = new ExplorerFixture();
        repoB.InitRepository();
        repoB.Write("new-file.txt", "initial\n");
        repoB.Git("add", ".");
        repoB.Git("commit", "-q", "-m", "initial commit");

        var projects = AppHost.Get<IProjectService>();
        var shell = AppHost.Get<ShellViewModel>();
        var explorer = AppHost.Get<ExplorerPanelViewModel>();
        explorer.GitRefreshDelay = TimeSpan.FromMilliseconds(100);
        var launcher = AppHost.Get<IItemLaunchService>();

        var project = projects.AddProject(repoA.Root, "Demo");
        var terminal = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "shell" };
        projects.AddItem(project, terminal);

        await explorer.SetProjectAsync(shell.CurrentProjectPath, shell.CurrentProjectName, rootPath: shell.CurrentProjectRootPath);
        await explorer.Files.ReadAheadIdle;
        Assert.Equal(["old-only.txt"], explorer.Files.Roots.Select(n => n.Name).ToArray());
        Assert.False(explorer.IsGitRepository);

        var contextEvents = 0;
        shell.ProjectContextChanged += (_, _) => contextEvents++;

        var result = projects.RelocateProject(project.Id, repoB.Root);
        Assert.True(result.Succeeded);
        Assert.Equal(repoB.Root, shell.CurrentProjectPath);
        Assert.Equal(repoB.Root, shell.CurrentProjectRootPath);
        Assert.True(contextEvents >= 1);

        // Terminal launch plan now uses the relocated path.
        var spec = launcher.Plan(project, terminal);
        Assert.Equal(repoB.Root, spec.WorkingDirectory);

        // Explorer reloads file tree, detects git repository, and watches files in the new folder.
        await explorer.SetProjectAsync(shell.CurrentProjectPath, shell.CurrentProjectName, rootPath: shell.CurrentProjectRootPath);
        await explorer.Files.ReadAheadIdle;
        Assert.Equal(repoB.Root, explorer.ProjectPath);
        Assert.Contains(explorer.Files.Roots, n => n.Name == "new-file.txt");
        Assert.DoesNotContain(explorer.Files.Roots, n => n.Name == "old-only.txt");
        Assert.True(explorer.IsGitRepository);

        // File watcher in the new folder picks up edits automatically.
        repoB.Write("new-file.txt", "modified\n");
        await WaitUntil(() => explorer.ChangeCount == 1);
        Assert.Equal(1, explorer.ChangeCount);

        explorer.Dispose();
        shell.Dispose();
    }

    [AvaloniaFact, FreshApp]
    public void Codex_sidebar_popover_offers_relocate_only_for_local_projects()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-codex-").FullName;
        var localDir = Path.Combine(root, "LocalApp");
        Directory.CreateDirectory(localDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var codex = AppHost.Get<CodexSidebarViewModel>();

            var local = projects.AddProject(localDir, "LocalApp");
            var ssh = projects.AddProject("/srv/app", "SshApp", sshHost: "devbox");

            var localNode = new CodexProjectNodeViewModel(local, true, true, [], _ => { }, _ => { });
            codex.PrepareProjectPopover(localNode);
            Assert.Contains(codex.ActiveProjectMenuActions, a => a.Title == AppLangResources.Get(AppLangResourceKind.RelocateProject));

            var sshNode = new CodexProjectNodeViewModel(ssh, false, false, [], _ => { }, _ => { });
            codex.PrepareProjectPopover(sshNode);
            Assert.DoesNotContain(codex.ActiveProjectMenuActions, a => a.Title == AppLangResources.Get(AppLangResourceKind.RelocateProject));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void Relocate_project_view_displays_current_path_and_clears_error_on_edit()
    {
        var form = new RelocateProjectView("/old/MyApp", null, "/old/MyApp");
        var current = form.FindControl<TextBlock>("CurrentPathText")!;
        var input = form.FindControl<Input>("PathInput")!;

        Assert.Equal("/old/MyApp", current.Text);
        Assert.Equal("/old/MyApp", form.FolderPath);

        form.ShowError("Folder missing");
        Assert.Equal("Folder missing", input.ErrorMessage);

        input.Text = "/new/MyApp-v2";
        Assert.Equal("/new/MyApp-v2", form.FolderPath);
        Assert.Null(input.ErrorMessage);
    }

    [AvaloniaFact, FreshApp]
    public async Task Agent_gui_tab_updates_working_directory_when_project_is_relocated()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-gui-").FullName;
        var oldDir = Path.Combine(root, "OldApp");
        var newDir = Path.Combine(root, "RenamedApp");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(oldDir, "MyApp");
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Claude",
                Surface = AgentSurface.Gui,
            };
            projects.AddItem(project, item);

            var def = AppHost.Get<IAgentCatalog>().Find("claude")!;
            using var vm = new AgentGuiTabViewModel(
                project,
                item,
                def,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                AppHost.Get<IAcpSessionFactory>(),
                AppHost.Get<AcpDialectRegistry>(),
                projects,
                AppHost.Get<IItemOpener>());

            Assert.Equal(oldDir, vm.WorkingDirectory);
            Assert.Equal("OldApp", vm.WorkingDirectoryName);

            var result = projects.RelocateProject(project.Id, newDir);
            Assert.True(result.Succeeded);

            await WaitUntil(() => string.Equals(vm.WorkingDirectory, newDir, StringComparison.Ordinal));
            Assert.Equal(newDir, vm.WorkingDirectory);
            Assert.Equal("RenamedApp", vm.WorkingDirectoryName);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
