using Avalonia;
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
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.Git;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Explorer;

/// <summary>Issue #337: Git status toggle, colorized filenames, File Tree "Show diff", and Git tab "Open source file" context menu.</summary>
public sealed class FileTreeGitStatusTests
{
    [AvaloniaFact]
    public async Task ShowGitStatus_toggle_controls_indicators_and_filename_color_classes()
    {
        using var project = new ExplorerFixture();
        project.Write("modified.cs", "class M {}");
        project.Write("added.cs", "class A {}");
        project.Write("untracked.cs", "class U {}");
        project.Write("deleted.cs", "class D {}");
        project.Write("conflicted.cs", "class C {}");
        project.Write("renamed.cs", "class R {}");
        project.Write("clean.cs", "class Clean {}");
        project.Write("dir/child.cs", "class Child {}");

        var tree = AppHost.Get<FileTreeViewModel>();
        tree.Load(project.Root);
        await tree.ReadAheadIdle;

        var root = RealPath.Resolve(project.Root);
        var changes = new List<GitChange>
        {
            new("modified.cs", Path.Combine(root, "modified.cs"), GitChangeKind.Modified, false),
            new("added.cs", Path.Combine(root, "added.cs"), GitChangeKind.Added, true),
            new("untracked.cs", Path.Combine(root, "untracked.cs"), GitChangeKind.Untracked, false),
            new("deleted.cs", Path.Combine(root, "deleted.cs"), GitChangeKind.Deleted, false),
            new("conflicted.cs", Path.Combine(root, "conflicted.cs"), GitChangeKind.Conflicted, false),
            new("renamed.cs", Path.Combine(root, "renamed.cs"), GitChangeKind.Renamed, true, OriginalPath: "old.cs"),
            new("dir/child.cs", Path.Combine(root, "dir/child.cs"), GitChangeKind.Modified, false),
        };
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, changes), root);

        var view = new FileTreeView { DataContext = tree };
        var window = new Window { Width = 320, Height = 500, Content = view };
        window.Show();
        Frames.Pump();
        try
        {
            TextBlock NameBlock(string fileName) =>
                view.GetVisualDescendants().OfType<TextBlock>()
                    .Single(tb => tb.Classes.Contains("node-name") && tb.Text == fileName);

            Assert.True(tree.ShowGitStatus);
            Assert.True(tree.Roots.Single(n => n.Name == "modified.cs").IsGitModified);
            Assert.True(tree.Roots.Single(n => n.Name == "added.cs").IsGitAdded);
            Assert.True(tree.Roots.Single(n => n.Name == "untracked.cs").IsGitAdded);
            Assert.True(tree.Roots.Single(n => n.Name == "deleted.cs").IsGitDeleted);
            Assert.True(tree.Roots.Single(n => n.Name == "conflicted.cs").IsGitDeleted);
            Assert.True(tree.Roots.Single(n => n.Name == "renamed.cs").IsGitRenamed);
            Assert.True(tree.Roots.Single(n => n.Name == "dir").HasChangedDescendant);

            Assert.Contains("git-modified", NameBlock("modified.cs").Classes);
            Assert.Contains("git-added", NameBlock("added.cs").Classes);
            Assert.Contains("git-added", NameBlock("untracked.cs").Classes);
            Assert.Contains("git-deleted", NameBlock("deleted.cs").Classes);
            Assert.Contains("git-deleted", NameBlock("conflicted.cs").Classes);
            Assert.Contains("git-renamed", NameBlock("renamed.cs").Classes);
            Assert.DoesNotContain("git-modified", NameBlock("clean.cs").Classes);

            // Toggle off: indicators, folder dots, and filename color classes all clear.
            tree.ToggleGitStatusCommand.Execute(null);
            Frames.Pump();

            Assert.False(tree.ShowGitStatus);
            Assert.Null(tree.Roots.Single(n => n.Name == "modified.cs").GitKind);
            Assert.False(tree.Roots.Single(n => n.Name == "modified.cs").IsGitModified);
            Assert.False(tree.Roots.Single(n => n.Name == "added.cs").IsGitAdded);
            Assert.False(tree.Roots.Single(n => n.Name == "deleted.cs").IsGitDeleted);
            Assert.False(tree.Roots.Single(n => n.Name == "renamed.cs").IsGitRenamed);
            Assert.False(tree.Roots.Single(n => n.Name == "dir").HasChangedDescendant);
            Assert.DoesNotContain("git-modified", NameBlock("modified.cs").Classes);
            Assert.DoesNotContain("git-added", NameBlock("added.cs").Classes);
            Assert.DoesNotContain("git-deleted", NameBlock("deleted.cs").Classes);
            Assert.DoesNotContain("git-renamed", NameBlock("renamed.cs").Classes);

            // Toggle back on: indicators, folder dots, and filename color classes restore immediately.
            tree.ToggleGitStatusCommand.Execute(null);
            Frames.Pump();

            Assert.True(tree.ShowGitStatus);
            Assert.Equal(GitChangeKind.Modified, tree.Roots.Single(n => n.Name == "modified.cs").GitKind);
            Assert.True(tree.Roots.Single(n => n.Name == "dir").HasChangedDescendant);
            Assert.Contains("git-modified", NameBlock("modified.cs").Classes);
            Assert.Contains("git-added", NameBlock("added.cs").Classes);
            Assert.Contains("git-deleted", NameBlock("deleted.cs").Classes);
            Assert.Contains("git-renamed", NameBlock("renamed.cs").Classes);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task FilesTabView_shows_git_status_toggle_only_for_git_repositories()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var plain = new ExplorerFixture();
        plain.Write("a.txt", "plain");
        using var repo = new ExplorerFixture();
        repo.InitRepository();
        repo.Write("a.txt", "one\n");
        repo.Git("add", ".");
        repo.Git("commit", "-q", "-m", "first");
        repo.Write("a.txt", "two\n");

        var panel = AppHost.Get<ExplorerPanelViewModel>();
        var view = new FilesTabView { DataContext = panel };
        var window = new Window { Width = 320, Height = 400, Content = view };
        window.Show();
        try
        {
            await panel.SetProjectAsync(plain.Root, "Plain");
            Frames.Pump();
            var toggleButton = view.GetVisualDescendants().OfType<TKCode.Arc.Button>()
                .Single(b => b.Name == "GitStatusToggleButton");
            Assert.False(toggleButton.IsVisible);

            await panel.SetProjectAsync(repo.Root, "Repo");
            Frames.Pump();
            Assert.True(panel.IsGitRepository);
            Assert.True(toggleButton.IsVisible);
            Assert.Contains("active", toggleButton.Classes);

            panel.Files.ToggleGitStatusCommand.Execute(null);
            Frames.Pump();
            Assert.False(panel.Files.ShowGitStatus);
            Assert.DoesNotContain("active", toggleButton.Classes);
            Assert.Null(panel.Files.Roots.Single(n => n.Name == "a.txt").GitKind);

            panel.Files.ToggleGitStatusCommand.Execute(null);
            Frames.Pump();
            Assert.True(panel.Files.ShowGitStatus);
            Assert.Contains("active", toggleButton.Classes);
            Assert.Equal(GitChangeKind.Modified, panel.Files.Roots.Single(n => n.Name == "a.txt").GitKind);
        }
        finally
        {
            window.Close();
            panel.Dispose();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task FileTree_show_diff_context_menu_opens_diff_only_for_changed_files()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repo = new ExplorerFixture();
        repo.InitRepository();
        repo.Write("apps/web/changed.txt", "one\n");
        repo.Write("apps/web/clean.txt", "same\n");
        repo.Write("apps/web/sub/nested.txt", "nest\n");
        repo.Git("add", ".");
        repo.Git("commit", "-q", "-m", "first");
        repo.Write("apps/web/changed.txt", "one\ntwo\n");

        var panel = AppHost.Get<ExplorerPanelViewModel>();
        var diffs = new List<DiffTabRequest>();
        panel.DiffRequested += (_, r) => diffs.Add(r);

        // Open a subdirectory of the Git repo to verify RepositoryRoot matches Git's root.
        await panel.SetProjectAsync(Path.Combine(repo.Root, "apps", "web"), "Web");
        var view = new FileTreeView { DataContext = panel.Files };
        var window = new Window { Width = 320, Height = 320, Content = view };
        window.Show();
        Frames.Pump();
        try
        {
            var arcTree = view.GetVisualDescendants().OfType<TKCode.Arc.TreeView>().Single();
            var menu = TKCode.Arc.ContextMenu.GetMenu(arcTree);
            Assert.NotNull(menu);
            var showDiffEntry = menu!.Items.OfType<MenuEntry>()
                .Single(entry => string.Equals(entry.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerShowDiff), StringComparison.Ordinal));

            var cleanNode = panel.Files.Roots.Single(n => n.Name == "clean.txt");
            var folderNode = panel.Files.Roots.Single(n => n.Name == "sub");
            var changedNode = panel.Files.Roots.Single(n => n.Name == "changed.txt");

            static Control RowOf(TKCode.Arc.TreeView t, FileNodeViewModel node) =>
                t.GetVisualDescendants().OfType<Grid>().First(g => ReferenceEquals(g.DataContext, node))
                    .GetVisualAncestors().OfType<Control>().First(c => c.GetType().Name == "TreeViewRow");

            void RaiseRightClickContextMenu(FileNodeViewModel node)
            {
                var row = RowOf(arcTree, node);
                var pointArgs = new ContextRequestedEventArgs(new PointerReleasedEventArgs(
                    row,
                    new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true),
                    arcTree,
                    new Point(4, 10),
                    0,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.RightButtonReleased),
                    KeyModifiers.None,
                    MouseButton.Right));
                row.RaiseEvent(pointArgs);
                Frames.Pump();
            }

            RaiseRightClickContextMenu(cleanNode);
            Assert.Same(cleanNode, panel.Files.ContextNode);
            Assert.False(panel.Files.ShowDiffContextCommand.CanExecute(null));
            Assert.False(showDiffEntry.IsEffectivelyEnabled);
            menu.Close(returnFocus: false);
            Frames.Pump();

            panel.Files.ContextNode = folderNode;
            Assert.False(panel.Files.ShowDiffContextCommand.CanExecute(null));

            RaiseRightClickContextMenu(changedNode);
            Assert.Same(changedNode, panel.Files.ContextNode);
            Assert.True(panel.Files.ShowDiffContextCommand.CanExecute(null));
            Assert.True(showDiffEntry.IsEffectivelyEnabled);

            panel.Files.ShowDiffContextCommand.Execute(null);
            var diff = Assert.Single(diffs);
            Assert.Equal(panel.Git.RepositoryRoot, diff.RepositoryRoot);
            Assert.Equal("apps/web/changed.txt", diff.Path);
            Assert.False(diff.Staged);

            // Show Diff remains available even when visual Git status indicators are toggled off.
            panel.Files.ToggleGitStatusCommand.Execute(null);
            Assert.Null(changedNode.GitKind);
            Assert.True(panel.Files.ShowDiffContextCommand.CanExecute(null));

            menu.Close(returnFocus: false);
        }
        finally
        {
            window.Close();
            panel.Dispose();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task GitPanel_open_source_file_command_and_context_menu_open_file_and_handle_deleted_rows()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repo = new ExplorerFixture();
        repo.InitRepository();
        repo.Write("modified.txt", "one\n");
        repo.Write("deleted.txt", "bye\n");
        repo.Git("add", ".");
        repo.Git("commit", "-q", "-m", "first");
        repo.Write("modified.txt", "one\ntwo\n");
        File.Delete(Path.Combine(repo.Root, "deleted.txt"));

        var panel = AppHost.Get<ExplorerPanelViewModel>();
        var opened = new List<string>();
        var diffs = new List<DiffTabRequest>();
        panel.FileOpenRequested += (_, path) => opened.Add(path);
        panel.DiffRequested += (_, request) => diffs.Add(request);

        await panel.SetProjectAsync(repo.Root, "Repo");
        await panel.Git.RefreshAsync();

        var modifiedRow = panel.Git.Groups.SelectMany(g => g.Rows).Single(r => r.Name == "modified.txt");
        var deletedRow = panel.Git.Groups.SelectMany(g => g.Rows).Single(r => r.Name == "deleted.txt");
        var dirRow = new GitChangeRowViewModel(new GitChange("bulk", Path.Combine(repo.Root, "bulk"), GitChangeKind.Untracked, false, IsDirectory: true));

        Assert.True(panel.Git.OpenSourceFileCommand.CanExecute(modifiedRow));
        Assert.False(panel.Git.OpenSourceFileCommand.CanExecute(deletedRow));
        Assert.False(panel.Git.OpenSourceFileCommand.CanExecute(dirRow));
        Assert.True(panel.Git.OpenDiffCommand.CanExecute(modifiedRow));
        Assert.False(panel.Git.OpenDiffCommand.CanExecute(dirRow));

        // Verify menu entries for modified and deleted rows.
        var modifiedMenu = GitTabView.BuildChangeContextMenu(panel.Git, modifiedRow);
        var entries = modifiedMenu.Items.OfType<MenuEntry>().ToList();
        var openSourceEntry = entries.Single(e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerOpenSourceFile), StringComparison.Ordinal));
        var showDiffEntry = entries.Single(e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerShowDiff), StringComparison.Ordinal));
        Assert.Contains(entries, e => string.Equals(e.Header as string, modifiedRow.ActionText, StringComparison.Ordinal));
        Assert.Contains(entries, e => string.Equals(e.Header as string, modifiedRow.DiscardText, StringComparison.Ordinal));

        Assert.True(openSourceEntry.Command!.CanExecute(openSourceEntry.CommandParameter));
        openSourceEntry.Command.Execute(openSourceEntry.CommandParameter);
        Assert.Single(opened);
        Assert.Equal(modifiedRow.FullPath, opened[0]);

        Assert.True(showDiffEntry.Command!.CanExecute(showDiffEntry.CommandParameter));
        showDiffEntry.Command.Execute(showDiffEntry.CommandParameter);
        Assert.Single(diffs);
        Assert.Equal("modified.txt", diffs[0].Path);

        var deletedMenu = GitTabView.BuildChangeContextMenu(panel.Git, deletedRow);
        var deletedOpenEntry = deletedMenu.Items.OfType<MenuEntry>()
            .Single(e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerOpenSourceFile), StringComparison.Ordinal));
        Assert.False(deletedOpenEntry.Command!.CanExecute(deletedOpenEntry.CommandParameter));

        // Verify ContextRequested on a realized GitTabView row selects the row and opens the menu without triggering diff.
        diffs.Clear();
        var view = new GitTabView { DataContext = panel.Git };
        var window = new Window { Width = 320, Height = 500, Content = view };
        window.Show();
        Frames.Pump();
        try
        {
            var rowBorder = view.GetVisualDescendants().OfType<Border>()
                .First(b => ReferenceEquals(b.DataContext, modifiedRow));
            var args = new ContextRequestedEventArgs();
            rowBorder.RaiseEvent(args);
            Frames.Pump();

            Assert.True(args.Handled);
            Assert.Same(modifiedRow, panel.Git.SelectedChange);
            Assert.Empty(diffs);
        }
        finally
        {
            window.Close();
            panel.Dispose();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Fact]
    public void RealPath_RelativeCrossPlatform_handles_windows_and_posix_remote_paths()
    {
        Assert.Equal("src/App.cs", RealPath.RelativeCrossPlatform(@"C:\Users\dev\repo", @"c:\users\dev\repo\src\App.cs"));
        Assert.Equal("src/App.cs", RealPath.RelativeCrossPlatform("/workspace/repo", "/workspace/repo/src/App.cs"));
        Assert.Equal("file.txt", RealPath.RelativeCrossPlatform("/workspace/repo/", "/workspace/repo/file.txt"));
        Assert.Null(RealPath.RelativeCrossPlatform("/workspace/repo", "/workspace/repo-other/file.txt"));
        Assert.Null(RealPath.RelativeCrossPlatform(@"C:\repo\apps\web", @"C:\repo\apps\api\Program.cs"));
    }

    [AvaloniaFact]
    public async Task ApplyGitStatus_decorates_remote_windows_and_symlinked_linux_file_trees()
    {
        using var fixture = new ExplorerFixture();
        fixture.Write("src/App.cs", "class App {}");
        fixture.Write("README.md", "hello");

        var tree = AppHost.Get<FileTreeViewModel>();
        tree.Load(fixture.Root);
        await tree.ReadAheadIdle;

        // 1. Remote Windows host paths (fails local Path.GetRelativePath on macOS/Linux clients without RelativeCrossPlatform).
        var winChanges = new List<GitChange>
        {
            new("src/App.cs", @"C:\Users\dev\repo\src\App.cs", GitChangeKind.Modified, false),
            new("README.md", @"c:\users\dev\repo\README.md", GitChangeKind.Added, true),
        };
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, winChanges), @"C:\Users\dev\repo", @"C:\Users\dev\repo");
        Assert.True(tree.Roots.Single(n => n.Name == "src").HasChangedDescendant);
        Assert.Equal(GitChangeKind.Added, tree.Roots.Single(n => n.Name == "README.md").GitKind);

        // 2. Remote symlinked root (projectRealPath is /workspace/repo while git reports /mnt/data/repo).
        var symlinkChanges = new List<GitChange>
        {
            new("README.md", "/mnt/data/repo/README.md", GitChangeKind.Modified, false),
        };
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, symlinkChanges), "/workspace/repo", "/mnt/data/repo");
        Assert.Equal(GitChangeKind.Modified, tree.Roots.Single(n => n.Name == "README.md").GitKind);

        // 3. Monorepo subdirectory project must NOT leak sibling changes via repo-relative fallback.
        var monorepoChanges = new List<GitChange>
        {
            new("other/README.md", "/repo/other/README.md", GitChangeKind.Modified, false),
        };
        tree.ApplyGitStatus(new GitStatus("main", null, null, 0, 0, monorepoChanges), "/repo/apps/web", "/repo");
        Assert.Null(tree.Roots.Single(n => n.Name == "README.md").GitKind);
    }
}
