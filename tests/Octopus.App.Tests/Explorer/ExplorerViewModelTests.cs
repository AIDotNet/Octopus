using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Explorer.Files;
using Octopus.App.Explorer.Git;
using Octopus.App.Explorer.Search;
using Octopus.App.Localization;
using Octopus.FileSystem;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests.Explorer;

public class ExplorerViewModelTests
{
    [AvaloniaFact]
    public async Task The_tree_reads_folders_one_step_ahead_so_opening_one_never_shows_an_empty_row()
    {
        using var project = new ExplorerFixture();
        project.Write("src/Program.cs", "class P {}");
        project.Write("src/deep/x.txt");
        project.Write("src/empty/.keep-not");
        project.Write("README.md");
        project.Write(".env");
        Directory.CreateDirectory(Path.Combine(project.Root, "void"));
        var tree = AppHost.Get<FileTreeViewModel>();

        tree.Load(project.Root);
        await tree.ReadAheadIdle;

        Assert.Equal(["src", "void", ".env", "README.md"], tree.Roots.Select(n => n.Name).ToArray());
        var src = tree.Roots[0];
        Assert.True(src.IsDirectory);
        // The folders of the first level are already read: they have their real children, and no stand-in rows.
        Assert.True(src.IsLoaded);
        Assert.Equal(["deep", "empty", "Program.cs"], src.Children.Select(n => n.Name).ToArray());
        Assert.Empty(tree.Roots[1].Children);                 // an empty folder has nothing to open
        Assert.True(tree.Roots[2].IsHidden);
        // The next level is read when its parent opens.
        var deep = src.Children[0];
        Assert.False(deep.IsLoaded);
        Assert.Empty(deep.Children);

        tree.EnsureLoaded(src);
        await tree.ReadAheadIdle;

        Assert.True(deep.IsLoaded);
        Assert.Equal(["x.txt"], deep.Children.Select(n => n.Name).ToArray());
    }

    [AvaloniaFact]
    public async Task A_changed_directory_keeps_the_rows_that_remain()
    {
        using var project = new ExplorerFixture();
        project.Write("src/a.cs");
        project.Write("src/b.cs");
        var tree = AppHost.Get<FileTreeViewModel>();
        tree.Load(project.Root);
        await tree.ReadAheadIdle;
        var src = tree.Roots[0];
        tree.EnsureLoaded(src);
        var a = src.Children[0];
        tree.SelectedNode = a;

        project.Write("src/0.cs");
        File.Delete(Path.Combine(project.Root, "src", "b.cs"));
        tree.RefreshDirectory(src.FullPath);

        Assert.Equal(["0.cs", "a.cs"], src.Children.Select(n => n.Name).ToArray());
        Assert.Same(a, src.Children[1]);
        Assert.Same(a, tree.SelectedNode);
    }

    [AvaloniaFact]
    public void Hidden_files_can_be_left_out()
    {
        using var project = new ExplorerFixture();
        project.Write(".env");
        project.Write("a.txt");
        var tree = AppHost.Get<FileTreeViewModel>();
        tree.Load(project.Root);
        Assert.Equal(2, tree.Roots.Count);

        tree.ShowHidden = false;

        Assert.Equal(["a.txt"], tree.Roots.Select(n => n.Name).ToArray());
    }

    [AvaloniaFact]
    public async Task Search_finds_files_by_name_and_by_content()
    {
        using var project = new ExplorerFixture();
        project.Write("src/Widget.cs", "class Widget\n{\n    // find the Needle here\n}\n");
        project.Write("docs/widget-notes.md", "nothing\n");
        project.Write("node_modules/Widget.js", "Needle");
        var search = AppHost.Get<FileSearchViewModel>();
        search.SetRoot(project.Root);

        search.Query = "widget";
        await search.SearchNowAsync();
        Assert.True(search.IsActive);
        Assert.Equal(["Widget.cs", "widget-notes.md"], search.Results.Select(r => r.Title).ToArray());
        Assert.Equal("src", search.Results[0].Subtitle);

        search.ModeKey = "content";
        search.Query = "needle";
        await search.SearchNowAsync();
        Assert.Equal(2, search.Results.Count);
        Assert.True(search.Results[0].IsHeader);
        var match = search.Results[1];
        Assert.Equal(3, match.Line);
        Assert.Equal("// find the Needle here", match.Title);
        Assert.Equal("Needle", match.Title.Substring(match.HighlightStart, match.HighlightLength));

        search.Query = "zzz-not-there";
        await search.SearchNowAsync();
        Assert.True(search.HasNoMatches);
    }

    [AvaloniaFact]
    public async Task A_folder_outside_git_has_no_git_tab()
    {
        using var project = new ExplorerFixture();
        project.Write("a.txt");
        var panel = AppHost.Get<ExplorerPanelViewModel>();

        await panel.SetProjectAsync(project.Root, "Plain");
        panel.ShowGitCommand.Execute(null);

        Assert.True(panel.HasProject);
        Assert.False(panel.IsGitRepository);
        Assert.True(panel.IsFilesTab);
        Assert.False(panel.IsGitTab);
        Assert.Equal("Plain", panel.ProjectName);
        panel.Dispose();
    }

    [AvaloniaFact]
    public async Task No_project_shows_the_empty_state()
    {
        var panel = AppHost.Get<ExplorerPanelViewModel>();
        await panel.SetProjectAsync(null, null);
        Assert.True(panel.HasNoProject);
        Assert.False(panel.IsFilesTab);
        Assert.Empty(panel.Files.Roots);
        panel.Dispose();
    }

    [AvaloniaFact]
    public async Task A_repository_has_a_git_tab_with_grouped_changes()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.InitRepository();
        project.Write("a.txt", "one\n");
        project.Write("b.txt", "bee\n");
        project.Write("c.txt", "see\n");
        project.Git("add", ".");
        project.Git("commit", "-q", "-m", "first");
        project.Write("a.txt", "one\ntwo\n");           // changed
        project.Write("b.txt", "bee\nstaged\n");        // staged
        project.Git("add", "b.txt");
        File.Delete(Path.Combine(project.Root, "c.txt")); // deleted
        project.Write("new/file.txt", "x");             // untracked

        var panel = AppHost.Get<ExplorerPanelViewModel>();
        await panel.SetProjectAsync(project.Root, "Repo");

        Assert.True(panel.IsGitRepository);
        Assert.Equal(4, panel.ChangeCount);
        Assert.True(panel.HasChanges);
        Assert.NotEmpty(panel.Git.BranchName);
        Assert.Equal(
            [AppLangResources.Get(AppLangResourceKind.ExplorerStagedChanges), AppLangResources.Get(AppLangResourceKind.ExplorerChanges), AppLangResources.Get(AppLangResourceKind.ExplorerUntracked)],
            panel.Git.Groups.Select(g => g.Title).ToArray());
        Assert.Equal(["b.txt"], panel.Git.Groups[0].Rows.Select(r => r.Name).ToArray());
        Assert.Equal(["a.txt", "c.txt"], panel.Git.Groups[1].Rows.Select(r => r.Name).ToArray());
        Assert.Equal(["file.txt"], panel.Git.Groups[2].Rows.Select(r => r.Name).ToArray());
        Assert.Equal("new", panel.Git.Groups[2].Rows[0].Directory);
        // The commits are read when the Git tab opens.
        panel.ShowGitCommand.Execute(null);
        await panel.Git.RefreshAsync();
        Assert.True(panel.IsGitTab);
        Assert.Single(panel.Git.Commits);
        Assert.Equal("first", panel.Git.Commits[0].Subject);

        // The tree is decorated: the changed file has its letter and the folder with an untracked file a dot.
        var a = panel.Files.Roots.Single(n => n.Name == "a.txt");
        Assert.Equal(GitChangeKind.Modified, a.GitKind);
        Assert.True(panel.Files.Roots.Single(n => n.Name == "new").HasChangedDescendant);

        // A deleted file does not open; a changed one does.
        var opened = new List<string>();
        panel.FileOpenRequested += (_, path) => opened.Add(path);
        panel.Git.RequestOpen(panel.Git.Groups[1].Rows.Single(r => r.Name == "c.txt"));
        panel.Git.RequestOpen(panel.Git.Groups[1].Rows.Single(r => r.Name == "a.txt"));
        Assert.Single(opened);
        Assert.EndsWith("a.txt", opened[0]);
        panel.Dispose();
    }

    [AvaloniaFact]
    public async Task Editing_a_file_or_running_git_elsewhere_updates_the_git_tab()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.InitRepository();
        project.Write("a.txt", "one\n");
        project.Git("add", ".");
        project.Git("commit", "-q", "-m", "first");
        var panel = AppHost.Get<ExplorerPanelViewModel>();
        panel.GitRefreshDelay = TimeSpan.FromMilliseconds(100);
        await panel.SetProjectAsync(project.Root, "Repo");
        panel.ShowGitCommand.Execute(null);
        await WaitUntil(() => panel.Git.Commits.Count == 1);
        Assert.Equal(0, panel.ChangeCount);

        // A file that is already tracked is saved: the change shows up without any other event.
        project.Write("a.txt", "one\ntwo\n");
        await WaitUntil(() => panel.ChangeCount == 1);
        Assert.Equal(GitChangeKind.Modified, panel.Files.Roots.Single(n => n.Name == "a.txt").GitKind);

        // `git add` in a terminal only touches .git/index.
        project.Git("add", "a.txt");
        await WaitUntil(() => panel.Git.Groups.Count == 1 && panel.Git.Groups[0].Title == AppLangResources.Get(AppLangResourceKind.ExplorerStagedChanges));

        // `git commit` moves HEAD's branch and empties the list; the log follows because the Git tab is open.
        project.Git("commit", "-q", "-m", "second");
        await WaitUntil(() => panel.ChangeCount == 0 && panel.Git.Commits.Count == 2);
        Assert.True(panel.Git.IsClean);
        Assert.Null(panel.Files.Roots.Single(n => n.Name == "a.txt").GitKind);
        panel.Dispose();
    }

    [AvaloniaFact]
    public async Task A_project_below_the_repository_root_follows_git_run_above_it()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repo = new ExplorerFixture();
        repo.InitRepository();
        repo.Write("top.txt", "one\n");
        repo.Write("apps/web/a.txt", "one\n");
        repo.Git("add", ".");
        repo.Git("commit", "-q", "-m", "first");
        var panel = AppHost.Get<ExplorerPanelViewModel>();
        panel.GitRefreshDelay = TimeSpan.FromMilliseconds(100);
        // The project is a sub-folder: the repository's .git is two levels above what the tree watcher sees.
        await panel.SetProjectAsync(Path.Combine(repo.Root, "apps", "web"), "Web");
        panel.ShowGitCommand.Execute(null);
        await WaitUntil(() => panel.Git.Commits.Count == 1);
        Assert.True(panel.IsGitRepository);
        await Task.Delay(1000);   // the platform may still replay the events of the setup

        // Stage a file outside the project folder: only .git/index moves, and nothing inside the project.
        repo.Write("top.txt", "one\ntwo\n");
        repo.Git("add", "top.txt");
        await WaitUntil(() => panel.Git.Groups.Count == 1 && panel.Git.Groups[0].Rows.Any(r => r.Name == "top.txt" && r.Change.IsStaged));

        // `git commit` and `git checkout -b` from a terminal: HEAD, the branch ref and the log follow.
        repo.Git("commit", "-q", "-m", "second");
        await WaitUntil(() => panel.ChangeCount == 0 && panel.Git.Commits.Count == 2);
        repo.Git("checkout", "-q", "-b", "feature");
        await WaitUntil(() => panel.Git.BranchName == "feature");
        panel.Dispose();
    }

    [AvaloniaFact]
    public async Task Workspace_lists_all_repositories_and_commits_only_to_the_requested_one()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.Write("first/a.txt", "one");
        project.Write("second/b.txt", "two");
        project.Git("-C", "first", "init", "-q", "-b", "test");
        project.Git("-C", "second", "init", "-q", "-b", "dev");
        project.Git("-C", "second", "config", "user.name", "Test");
        project.Git("-C", "second", "config", "user.email", "test@example.com");
        project.Git("-C", "second", "config", "commit.gpgsign", "false");
        using var panel = AppHost.Get<ExplorerPanelViewModel>();
        await panel.SetProjectAsync(project.Root, "Workspace");
        panel.ShowGit();
        var view = new ExplorerPanelView { DataContext = panel };
        var window = new Window { Width = 370, Height = 600, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            var shown = view.GetVisualDescendants().OfType<GitTabView>().Where(tab => tab.IsEffectivelyVisible).ToArray();
            Assert.Equal(panel.GitRepositories, shown.Select(tab => Assert.IsType<GitPanelViewModel>(tab.DataContext)));
            Assert.All(shown, tab => Assert.True(tab.Bounds.Height > 0));
        }
        finally
        {
            window.Close();
        }

        Assert.True(panel.IsGitRepository);
        Assert.True(panel.HasMultipleGitRepositories);
        Assert.Equal(["first", "second"], panel.GitRepositories.Select(repo => repo.RepositoryGroupName));
        var first = panel.GitRepositories[0];
        var second = panel.GitRepositories[1];
        Assert.Equal("test", first.BranchName);
        Assert.Equal("dev", second.BranchName);
        first.ToggleRepositoryCommand.Execute(null);
        Assert.False(first.ShowRepositoryContent);
        Assert.True(second.ShowRepositoryContent);
        first.ToggleRepositoryCommand.Execute(null);
        Assert.True(first.ShowRepositoryContent);
        Assert.Equal("a.txt", Assert.Single(Assert.IsType<GitStatus>(first.LastStatus).Changes).Path);
        Assert.Equal("b.txt", Assert.Single(Assert.IsType<GitStatus>(second.LastStatus).Changes).Path);
        Assert.Equal("Workspace", panel.ProjectName);
        Assert.Equal(2, panel.Files.Roots.Count);
        Assert.Equal(2, panel.ChangeCount);
        Assert.All(panel.Files.Roots, node => Assert.True(node.HasChangedDescendant));

        first.CommitMessage = "Keep this draft";
        second.CommitMessage = "Commit only b.txt";
        await second.CommitCommand.ExecuteAsync(null);
        Assert.Equal("Commit only b.txt", Assert.Single(second.Commits).Subject);
        Assert.Empty(first.Commits);
        Assert.Equal("Keep this draft", first.CommitMessage);
        Assert.Equal(1, panel.ChangeCount);
        project.Write("second/c.txt", "three");
        await WaitUntil(() => second.LastStatus?.Changes.Any(change => change.Path == "c.txt") == true && panel.ChangeCount == 2);

        await panel.SetProjectAsync(Path.Combine(project.Root, "second"), "Single repository");
        Assert.Empty(panel.GitRepositories);
        Assert.Same(panel.Git, panel.SingleGitPanel);
        Assert.True(panel.Git.ShowRepositoryContent);
        Assert.Empty(panel.Git.CommitMessage);
    }

    [Fact]
    public void Discovery_matches_a_linked_folder_to_the_real_git_root()
    {
        using var project = new ExplorerFixture();
        var root = Directory.CreateDirectory(Path.Combine(project.Root, "real")).FullName;
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var alias = Path.Combine(project.Root, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, root);
        }
        catch (UnauthorizedAccessException)
        {
            // Creating links can require elevated privileges on Windows.
            return;
        }
        var repository = Assert.Single(LocalGitRepositoryDiscovery.Find(alias, RealPath.Resolve(root)));
        Assert.Equal(".", repository.Name);
        Assert.Equal(RealPath.Resolve(root), repository.Path);
    }

    [AvaloniaFact]
    public void Discovery_keeps_one_entry_when_the_folder_and_git_spell_the_root_in_different_case()
    {
        using var project = new ExplorerFixture();
        Directory.CreateDirectory(Path.Combine(project.Root, ".git"));
        var otherCase = OtherCaseSpelling(project.Root);
        if (otherCase is null) return; // case-sensitive file system: the second spelling names no folder

        // The walk starts from the folder as typed; git reports the root as it is on disk.
        var repository = Assert.Single(LocalGitRepositoryDiscovery.Find(
            otherCase, RealPath.Resolve(project.Root), pathComparer: new PathComparer(ignoreCase: true)));
        Assert.Equal(RealPath.Resolve(project.Root), repository.Path);
        Assert.Equal(".", repository.Name);
    }

    [AvaloniaFact]
    public async Task A_project_opened_with_different_letter_case_lists_its_repository_once()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.InitRepository();
        var otherCase = OtherCaseSpelling(project.Root);
        if (otherCase is null) return;
        var panel = AppHost.Get<ExplorerPanelViewModel>();
        await panel.SetProjectAsync(otherCase, "Workspace");

        // One repository: no per-repository groups (GitRepositories stays empty), just the single Git panel.
        Assert.True(panel.IsGitRepository);
        Assert.False(panel.HasMultipleGitRepositories);
        Assert.Empty(panel.GitRepositories);
        panel.Dispose();
    }

    /// <summary>The folder with its last name upper-cased, when the file system finds it under that spelling too.</summary>
    private static string? OtherCaseSpelling(string folder)
    {
        var parent = Path.GetDirectoryName(folder);
        if (parent is null) return null;
        var other = Path.Combine(parent, Path.GetFileName(folder).ToUpperInvariant());
        return other != folder && Directory.Exists(other) ? other : null;
    }

    [AvaloniaFact]
    public async Task Switching_back_reuses_discovery_and_restores_each_repository_draft_and_expansion()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.Write("one/a.txt");
        project.Write("two/b.txt");
        project.Git("-C", "one", "init", "-q");
        project.Git("-C", "two", "init", "-q");
        using var panel = AppHost.Get<ExplorerPanelViewModel>();
        await panel.SetProjectAsync(project.Root, "Workspace");
        panel.Git.CommitMessage = "first draft";
        var second = panel.GitRepositories[1];
        second.CommitMessage = "second draft";
        second.IsRepositoryExpanded = false;
        second.IsChangesExpanded = false;
        second.IsCommitsExpanded = true;
        await panel.SetProjectAsync(null, null);
        // A fresh discovery would include this third repository.
        project.Write("three/c.txt");
        project.Git("-C", "three", "init", "-q");
        project.Write("two/new.txt");
        await panel.SetProjectAsync(project.Root, "Workspace");
        Assert.Equal(["first draft", "second draft"], panel.GitRepositories.Select(p => p.CommitMessage));
        var restored = panel.GitRepositories[1];
        Assert.False(restored.IsRepositoryExpanded);
        Assert.False(restored.IsChangesExpanded);
        Assert.True(restored.IsCommitsExpanded);
        Assert.Equal(3, panel.ChangeCount);
        Assert.Contains(restored.Groups.SelectMany(g => g.Rows), row => row.Change.Path == "new.txt");
    }

    [AvaloniaFact]
    public async Task Switching_back_to_a_non_git_folder_reuses_its_cached_lookup()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.Write("notes.txt", "plain");
        using var panel = AppHost.Get<ExplorerPanelViewModel>();

        await panel.SetProjectAsync(project.Root, "Plain");
        Assert.False(panel.IsGitRepository);

        await panel.SetProjectAsync(null, null);
        // Dropping a repository after leaving must not trigger a rescan when returning from cache.
        project.Write("sub/a.txt", "a");
        project.Git("-C", "sub", "init", "-q");

        await panel.SetProjectAsync(project.Root, "Plain");
        Assert.False(panel.IsGitRepository);
        Assert.Empty(panel.GitRepositories);
    }

    [AvaloniaFact]
    public async Task File_change_in_one_repository_refreshes_only_that_repository()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.Write("first/a.txt", "one");
        project.Write("second/b.txt", "two");
        project.Git("-C", "first", "init", "-q");
        project.Git("-C", "second", "init", "-q");

        using var panel = AppHost.Get<ExplorerPanelViewModel>();
        panel.GitRefreshDelay = TimeSpan.FromMilliseconds(80);
        await panel.SetProjectAsync(project.Root, "Workspace");
        await Task.Delay(500);

        var first = panel.GitRepositories[0];
        var second = panel.GitRepositories[1];
        var firstRefreshes = 0;
        var secondRefreshes = 0;
        first.StatusChanged += (_, _) => firstRefreshes++;
        second.StatusChanged += (_, _) => secondRefreshes++;

        project.Write("second/c.txt", "three");
        await WaitUntil(() => secondRefreshes > 0 && panel.ChangeCount == 3);
        Assert.Equal(0, firstRefreshes);
    }

    [Fact]
    public void Discovery_skips_nested_worktree_and_build_directories()
    {
        using var project = new ExplorerFixture();
        Directory.CreateDirectory(Path.Combine(project.Root, ".git"));
        Directory.CreateDirectory(Path.Combine(project.Root, ".worktrees", "wt1"));
        File.WriteAllText(Path.Combine(project.Root, ".worktrees", "wt1", ".git"), "gitdir: ../../.git/worktrees/wt1");
        Directory.CreateDirectory(Path.Combine(project.Root, ".claude", "worktrees", "wt2"));
        File.WriteAllText(Path.Combine(project.Root, ".claude", "worktrees", "wt2", ".git"), "gitdir: ../../../.git/worktrees/wt2");
        Directory.CreateDirectory(Path.Combine(project.Root, "packages", "sub", ".git"));

        var repos = LocalGitRepositoryDiscovery.Find(project.Root, project.Root);
        Assert.Equal([".", "packages/sub"], repos.Select(r => r.Name).ToArray());
    }

    [AvaloniaFact]
    public async Task Failed_status_read_keeps_the_last_changes_until_a_successful_refresh()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.InitRepository();
        project.Write("a.txt");
        var git = new GitPanelViewModel(AppHost.Get<IGitService>());
        git.SetRepository(project.Root);
        await git.RefreshAsync(includeLog: false);
        var status = Assert.IsType<GitStatus>(git.LastStatus);
        var metadata = Path.Combine(project.Root, ".git");
        Directory.Move(metadata, metadata + ".offline");
        var notifications = 0;
        git.StatusChanged += (_, _) => notifications++;
        await git.RefreshAsync(includeLog: false);
        Assert.Same(status, git.LastStatus);
        Assert.Equal(0, notifications);
        Directory.Move(metadata + ".offline", metadata);
        project.Write("b.txt");
        await git.RefreshAsync(includeLog: false);
        Assert.Equal(1, notifications);
        Assert.Equal(2, Assert.IsType<GitStatus>(git.LastStatus).Changes.Count);
    }

    [AvaloniaFact]
    public async Task A_repository_workspace_also_lists_its_nested_repository()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var project = new ExplorerFixture();
        project.InitRepository();
        project.Write("nested/a.txt", "one");
        project.Git("-C", "nested", "init", "-q");
        var panel = AppHost.Get<ExplorerPanelViewModel>();
        await panel.SetProjectAsync(project.Root, "Workspace");

        Assert.Equal([Path.GetFileName(project.Root), "nested"], panel.GitRepositories.Select(repo => repo.RepositoryGroupName));
        Assert.Same(panel.Git, panel.GitRepositories[0]);
        Assert.Contains(Assert.IsType<GitStatus>(panel.GitRepositories[1].LastStatus).Changes, change => change.Path == "a.txt");
        panel.Dispose();
    }

    [AvaloniaFact]
    public void Many_untracked_files_are_not_marked_one_by_one_in_the_tree()
    {
        using var project = new ExplorerFixture();
        for (var i = 0; i < FileTreeViewModel.UntrackedMarkLimit + 1; i++) project.Write($"u/f{i}.txt");
        project.Write("m.txt");
        var tree = AppHost.Get<FileTreeViewModel>();
        tree.Load(project.Root);
        var root = RealPath.Resolve(project.Root);
        GitChange Untracked(string path) => new(path, Path.Combine(root, path), GitChangeKind.Untracked, false);
        var changes = Enumerable.Range(0, FileTreeViewModel.UntrackedMarkLimit + 1).Select(i => Untracked($"u/f{i}.txt")).ToList();
        changes.Add(new GitChange("m.txt", Path.Combine(root, "m.txt"), GitChangeKind.Modified, false));

        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, changes), root);

        var u = tree.Roots.Single(n => n.Name == "u");
        Assert.False(u.HasChangedDescendant);
        Assert.Equal(GitChangeKind.Modified, tree.Roots.Single(n => n.Name == "m.txt").GitKind);

        // At the limit they are marked.
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, changes.Take(FileTreeViewModel.UntrackedMarkLimit).ToList()), root);
        Assert.True(u.HasChangedDescendant);
    }

    [AvaloniaFact]
    public void An_untracked_folder_listed_whole_is_marked_and_cannot_be_opened()
    {
        using var project = new ExplorerFixture();
        project.Write("bulk/a.txt");
        var tree = AppHost.Get<FileTreeViewModel>();
        tree.Load(project.Root);
        var root = RealPath.Resolve(project.Root);
        var folder = new GitChange("bulk", Path.Combine(root, "bulk"), GitChangeKind.Untracked, false, IsDirectory: true);

        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, [folder]), root);
        Assert.True(tree.Roots.Single().HasChangedDescendant);

        var git = AppHost.Get<GitPanelViewModel>();
        var opened = 0;
        git.OpenRequested += (_, _) => opened++;
        var row = new GitChangeRowViewModel(folder);
        git.RequestOpen(row);
        Assert.Equal("bulk/", row.Name);
        Assert.Equal(0, opened);
    }

    [AvaloniaFact]
    public async Task Large_folder_uses_single_batch_reset_and_incremental_git_decoration_updates_cleanly()
    {
        using var project = new ExplorerFixture();
        for (var i = 0; i < 80; i++) project.Write($"file_{i:000}.cs", "class C {}");
        var tree = AppHost.Get<FileTreeViewModel>();

        var notifications = 0;
        tree.Roots.CollectionChanged += (_, _) => notifications++;

        tree.Load(project.Root);
        await tree.ReadAheadIdle;

        Assert.Equal(80, tree.Roots.Count);
        // Load clears once and replaces 80 rows in a single batch Reset (2 notifications, not 80+ individual inserts).
        Assert.True(notifications <= 2, $"Expected <= 2 collection notifications, got {notifications}");

        var root = RealPath.Resolve(project.Root);
        var modified = new GitChange("file_010.cs", Path.Combine(root, "file_010.cs"), GitChangeKind.Modified, false);
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, [modified]), root);
        Assert.Equal(GitChangeKind.Modified, tree.Roots.Single(n => n.Name == "file_010.cs").GitKind);
        Assert.Null(tree.Roots.Single(n => n.Name == "file_011.cs").GitKind);

        // Subsequent status clears the previous file and marks the new one incrementally.
        var added = new GitChange("file_020.cs", Path.Combine(root, "file_020.cs"), GitChangeKind.Added, true);
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, [added]), root);
        Assert.Null(tree.Roots.Single(n => n.Name == "file_010.cs").GitKind);
        Assert.Equal(GitChangeKind.Added, tree.Roots.Single(n => n.Name == "file_020.cs").GitKind);

        // Async reload picks up newly added files off the UI thread.
        project.Write("file_999.ts", "export const x = 1;");
        await tree.ReloadAsync();
        Assert.Contains(tree.Roots, n => n.Name == "file_999.ts" && n.IconKey == "typescript");
    }

    [AvaloniaFact]
    public async Task Async_remote_directory_refresh_notifies_parent_and_survives_read_ahead_race()
    {
        const string root = "/cloud/workspace";
        const string folderA = "/cloud/workspace/alpha";
        const string folderB = "/cloud/workspace/beta";

        var blockBeta = new ManualResetEventSlim(false);
        var alphaListed = false;
        var betaListed = false;
        var alphaReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new AsyncRemoteTreeStub(dir =>
        {
            if (dir == root)
            {
                return
                [
                    new FileEntry("alpha", folderA, IsDirectory: true, IsHidden: false),
                    new FileEntry("beta", folderB, IsDirectory: true, IsHidden: false),
                ];
            }
            if (dir == folderA)
            {
                if (!alphaListed)
                {
                    alphaListed = true;
                    return [];
                }
                return [new FileEntry("a.cs", folderA + "/a.cs", IsDirectory: false, IsHidden: false)];
            }
            if (dir == folderB)
            {
                if (!betaListed)
                {
                    alphaReady.TrySetResult();
                    blockBeta.Wait(TimeSpan.FromSeconds(5));
                    betaListed = true;
                    return [];
                }
                return [new FileEntry("b.cs", folderB + "/b.cs", IsDirectory: false, IsHidden: false)];
            }
            return [];
        });

        var tree = AppHost.Get<FileTreeViewModel>();
        var view = new FileTreeView { DataContext = tree };
        var window = new Window { Width = 320, Height = 300, Content = view };
        window.Show();
        Frames.Pump();
        try
        {
            var arcTree = view.GetVisualDescendants().OfType<TKCode.Arc.TreeView>().Single();

            tree.Load(root, service);
            Assert.Equal(["alpha", "beta"], tree.Roots.Select(n => n.Name).ToArray());

            // Race case: alpha's async remote notification arrives while ReadAheadAsync is still blocked listing beta.
            await alphaReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await tree.RefreshDirectoryAsync(folderA);
            blockBeta.Set();
            await tree.ReadAheadIdle;

            var alpha = tree.Roots.Single(n => n.Name == "alpha");
            var beta = tree.Roots.Single(n => n.Name == "beta");
            Assert.Equal(["a.cs"], alpha.Children.Select(n => n.Name).ToArray());

            // Normal async case: beta finished read-ahead with [], then its remote listing arrives later.
            Assert.Empty(beta.Children);
            await tree.RefreshDirectoryAsync(folderB);
            Frames.Pump();

            Assert.Equal(["b.cs"], beta.Children.Select(n => n.Name).ToArray());

            // Both collapsed folders must now be expandable in Arc TreeView via keyboard / click (HasChildren == true).
            static Control RowOf(TKCode.Arc.TreeView t, FileNodeViewModel node) =>
                t.GetVisualDescendants().OfType<Grid>().First(g => ReferenceEquals(g.DataContext, node))
                    .GetVisualAncestors().OfType<Control>().First(c => c.GetType().Name == "TreeViewRow");

            var alphaRow = RowOf(arcTree, alpha);
            alphaRow.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, Source = alphaRow });
            Frames.Pump();
            Assert.True(arcTree.IsItemExpanded(alpha));

            var betaRow = RowOf(arcTree, beta);
            betaRow.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, Source = betaRow });
            Frames.Pump();
            Assert.True(arcTree.IsItemExpanded(beta));
            Assert.True(arcTree.IsItemExpanded(alpha));
        }
        finally
        {
            blockBeta.Set();
            window.Close();
        }
    }

    private sealed class AsyncRemoteTreeStub(Func<string, IReadOnlyList<FileEntry>> list) : IFileTreeService
    {
        public IReadOnlyList<FileEntry> List(string directory) => list(directory);
        public IDisposable Watch(string root, Action<string> onDirectoryChanged) => DummyDisposable.Instance;
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => DummyDisposable.Instance;
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => DummyDisposable.Instance;
        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => DummyDisposable.Instance;
        public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private sealed class DummyDisposable : IDisposable
        {
            public static readonly DummyDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition(), "the condition did not become true in time");
    }
}
