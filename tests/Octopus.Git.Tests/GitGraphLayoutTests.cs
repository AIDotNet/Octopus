namespace Octopus.Git.Tests;

public sealed class GitGraphLayoutTests
{
    [Fact]
    public void Linear_history_stays_on_one_lane()
    {
        var layout = GitGraphLayout.Build([Commit("c", "b"), Commit("b", "a"), Commit("a")], "c");

        Assert.Equal(1, layout.LaneCount);
        Assert.All(layout.Rows, static r => Assert.Equal((0, 0), (r.Lane, r.Color)));
        Assert.Empty(layout.Rows[0].Above);
        Assert.Empty(layout.Rows[^1].Below);
        Assert.True(layout.Rows[0].IsHead);
        AssertConnected(layout);
    }

    [Fact]
    public void Merge_opens_a_lane_that_closes_at_the_fork_point()
    {
        var layout = GitGraphLayout.Build([Commit("m", "b", "f"), Commit("f", "a"), Commit("b", "a"), Commit("a")], "m");

        Assert.Equal([0, 1, 0, 0], layout.Rows.Select(static r => r.Lane));
        Assert.True(layout.Rows[0].IsMerge);
        Assert.Contains(layout.Rows[0].Below, static l => l is { From: 0, To: 1 });
        Assert.Contains(layout.Rows[3].Above, static l => l is { From: 1, To: 0 });
        Assert.NotEqual(layout.Rows[0].Color, layout.Rows[1].Color);
        Assert.Equal(2, layout.LaneCount);
        AssertConnected(layout);
    }

    [Fact]
    public void Checked_out_branch_owns_the_first_lane_even_when_another_branch_is_newer()
    {
        var layout = GitGraphLayout.Build([Commit("f2", "f1"), Commit("f1", "a"), Commit("h", "a"), Commit("a")], "h");

        Assert.Equal([1, 1, 0, 0], layout.Rows.Select(static r => r.Lane));
        Assert.Equal(0, layout.Rows[2].Color);
        Assert.DoesNotContain(layout.Rows[0].Below, static l => l.From == 0);
        Assert.DoesNotContain(layout.Rows[2].Above, static l => l.To == 0);
        AssertConnected(layout);
    }

    [Fact]
    public void Branch_ahead_of_the_checked_out_commit_joins_it()
    {
        var layout = GitGraphLayout.Build([Commit("f", "h"), Commit("h", "a"), Commit("a")], "h");

        Assert.Equal([1, 0, 0], layout.Rows.Select(static r => r.Lane));
        Assert.Contains(layout.Rows[1].Above, static l => l is { From: 1, To: 0 });
        AssertConnected(layout);
    }

    [Fact]
    public void Merging_a_commit_another_line_already_leads_to_reuses_that_lane()
    {
        var layout = GitGraphLayout.Build(
            [Commit("t", "p"), Commit("m", "b", "p"), Commit("p", "b"), Commit("b")], "m");

        Assert.Equal(2, layout.LaneCount);
        Assert.Contains(layout.Rows[1].Below, static l => l is { From: 0, To: 1 });
        AssertConnected(layout);
    }

    [Fact]
    public void Octopus_merge_gives_every_parent_its_own_color()
    {
        var layout = GitGraphLayout.Build(
            [Commit("m", "a", "b", "c"), Commit("c", "r"), Commit("b", "r"), Commit("a", "r"), Commit("r")], "m");

        Assert.Equal(3, layout.LaneCount);
        Assert.Equal(3, layout.Rows[0].Below.Select(static l => l.Color).Distinct().Count());
        AssertConnected(layout);
    }

    [Fact]
    public void Unloaded_parents_leave_their_lines_open_and_an_unknown_head_reserves_nothing()
    {
        var layout = GitGraphLayout.Build([Commit("m", "x", "y")], "missing");

        Assert.Equal(0, layout.Rows[0].Lane);
        Assert.Equal([0, 1], layout.Rows[0].Below.Select(static l => l.To));
        Assert.False(layout.Rows[0].IsHead);
        Assert.Same(GitGraphLayout.Empty, GitGraphLayout.Build([]));
    }

    [Fact]
    public void More_side_by_side_branches_than_colors_keep_valid_slots()
    {
        var commits = Enumerable.Range(0, 20).Select(static i => Commit($"t{i}", "r")).Append(Commit("r")).ToList();

        var layout = GitGraphLayout.Build(commits, "r");

        Assert.Equal(21, layout.LaneCount);
        Assert.All(layout.Rows.SkipLast(1), static r => Assert.InRange(r.Color, 1, GitGraphLayout.PaletteSize - 1));
        Assert.Equal(0, layout.Rows[^1].Lane);
        AssertConnected(layout);
    }

    /// <summary>Every stroke leaving a row at the bottom must continue at the same place, in the same color, in the next one.</summary>
    private static void AssertConnected(GitGraphLayout layout)
    {
        for (var i = 1; i < layout.Rows.Count; i++)
        {
            var leaving = layout.Rows[i - 1].Below.Select(static l => (l.To, l.Line, l.Color)).Distinct().Order();
            var entering = layout.Rows[i].Above.Select(static l => (l.From, l.Line, l.Color)).Order();
            Assert.Equal(leaving, entering);
        }
    }

    private static GitGraphCommit Commit(string hash, params string[] parents) =>
        new(hash, hash, parents, [], null, hash, null, "Test", DateTimeOffset.UnixEpoch);
}
