using AwAUI;
using Octopus.App.Explorer;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests;

public sealed class GitBranchGraphViewTests
{
    private static readonly Size PanelSize = new(340, 640);

    /// <summary>main: base, work, merge of feat/x (one commit, tagged).</summary>
    private static readonly IReadOnlyList<GitGraphCommit> History =
    [
        Commit("merge000", "Merge branch 'feat/x'", ["work0000", "feat0000"], ["main"]),
        Commit("feat0000", "feat: a branch", ["base0000"], ["feat/x"], tag: "v1.0", body: "Why it is needed.", files: 2),
        Commit("work0000", "fix: on main", ["base0000"], []),
        Commit("base0000", "Initial commit", ["older000"], []),
    ];

    [Fact]
    public void Rows_show_lanes_branches_tags_and_the_checked_out_commit()
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.MountNode(new AwExplorerPanelView { State = StateWith(OpenRepository()) }, PanelSize);

        Assert.Equal("0", handle.FindByAttribute("data-hash", "merge000")!.GetAttribute("data-lane"));
        Assert.Equal("1", handle.FindByAttribute("data-hash", "feat0000")!.GetAttribute("data-lane"));
        Assert.Equal("0", handle.FindByAttribute("data-hash", "work0000")!.GetAttribute("data-lane"));
        Assert.Contains("head", handle.FindByAttribute("data-hash", "merge000")!.GetAttribute("class")!.Split(' '));
        Assert.NotNull(handle.FindByAttribute("title", "feat/x"));
        Assert.NotNull(handle.FindByAttribute("data-slot", "git-graph-tag"));
    }

    [Fact]
    public void Rows_touch_so_the_lines_are_not_interrupted()
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.MountNode(new AwExplorerPanelView { State = StateWith(OpenRepository()) }, PanelSize);

        for (var i = 1; i < History.Count; i++)
        {
            var above = handle.FindByAttribute("data-hash", History[i - 1].Hash)!.GetBoundingRect();
            var below = handle.FindByAttribute("data-hash", History[i].Hash)!.GetBoundingRect();
            Assert.Equal(above.Y + above.Height, below.Y, 0.51f);
        }
    }

    [Fact]
    public void Click_opens_the_commit_loads_its_files_and_a_second_click_closes_it()
    {
        using var session = AwTestApp.Fresh();
        var requested = new List<string>();
        string? opened = null;
        using var handle = session.MountNode(
            new AwExplorerPanelView
            {
                State = StateWith(OpenRepository()),
                OnToggleCommitFiles = (_, commit) =>
                {
                    requested.Add(commit.Hash);
                    commit.ChangedFiles.Add(AwGitChangeEntry.FromGitCommitFile(new GitCommitFile("src/A.cs", GitChangeKind.Modified), "/repo"));
                },
                OnOpenCommitFileDiff = (_, commit, file) => opened = $"{commit.Hash}:{file.Path}",
            },
            PanelSize);

        handle.ClickAttribute("data-hash", "feat0000");
        Assert.Equal(["feat0000"], requested);
        Assert.NotNull(handle.FindByAttribute("data-slot", "git-graph-detail"));

        handle.ClickAttribute("data-path", "src/A.cs");
        Assert.Equal("feat0000:src/A.cs", opened);

        handle.ClickAttribute("data-slot", "git-graph-parent");
        Assert.Equal(["feat0000", "base0000"], requested);

        handle.ClickAttribute("data-hash", "base0000");
        Assert.Null(handle.FindByAttribute("data-slot", "git-graph-detail"));
    }

    [Fact]
    public void Load_more_is_offered_only_when_there_is_more()
    {
        using var session = AwTestApp.Fresh();
        var repo = OpenRepository();
        var asked = 0;
        using var handle = session.MountNode(
            new AwExplorerPanelView { State = StateWith(repo), OnLoadMoreGitBranchGraph = _ => asked++ }, PanelSize);
        Assert.Null(handle.FindByAttribute("data-slot", "git-graph-load-more"));

        repo.CanLoadMoreBranchGraph = true;
        session.PumpFrames(2);
        handle.ClickAttribute("data-slot", "git-graph-load-more");

        Assert.Equal(1, asked);
    }

    [Fact]
    public void Open_graph_survives_the_repositories_being_read_again()
    {
        var state = StateWith(OpenRepository());

        // A remote project empties the list first and fills it when the host has answered.
        state.ReplaceGitRepositories([]);
        var again = new AwGitRepositoryGroup("repo", "repo", "/repo");
        var other = new AwGitRepositoryGroup("other", "other", "/other");
        state.ReplaceGitRepositories([again, other]);

        Assert.True(again.IsBranchGraphVisible);
        Assert.Same(History, again.BranchGraphCommits);
        Assert.False(other.IsBranchGraphVisible);

        again.IsBranchGraphVisible = false;
        var closed = new AwGitRepositoryGroup("repo", "repo", "/repo");
        state.ReplaceGitRepositories([closed]);
        Assert.False(closed.IsBranchGraphVisible);
    }

    private static AwExplorerPanelState StateWith(AwGitRepositoryGroup repo)
    {
        var state = new AwExplorerPanelState("/repo") { ActiveTab = AwExplorerTabKind.Git };
        state.GitRepositories.Add(repo);
        return state;
    }

    private static AwGitRepositoryGroup OpenRepository() => new("repo", "repo", "/repo", "main")
    {
        IsBranchGraphVisible = true,
        BranchGraphCommits = History,
    };

    private static GitGraphCommit Commit(
        string hash, string subject, string[] parents, string[] branches, string? tag = null, string? body = null, int? files = null) =>
        new(hash, hash[..7], parents, branches, tag, subject, body, "Ada", DateTimeOffset.UnixEpoch, files * 10, files, files);
}
