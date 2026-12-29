namespace Octopus.Git.Tests;

public sealed class GitDiffPreviewTests
{
    [Fact]
    public void FromTexts_KeepsNearbyContextOnceAndPreservesBothLineNumbers()
    {
        var before = "zero\none\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\neleven\ntwelve\n";
        var after = "one\ntwo\nTHREE\nfour\nfive\nsix\nseven\neight\nnine\nten\neleven\ntwelve\nlast\n";

        var diff = GitDiffParser.FromTexts(before, after);

        Assert.Equal(2, diff.Added);
        Assert.Equal(2, diff.Removed);
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Removed, 1, null, "zero"), diff.Lines[0]);
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Context, 2, 1, "one"), Assert.Single(diff.Lines, line => line.Text == "one"));
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Added, null, 3, "THREE"), Assert.Single(diff.Lines, line => line.Text == "THREE"));
        Assert.Single(diff.Lines, line => line.Kind == GitDiffLineKind.Hunk);
        Assert.DoesNotContain(diff.Lines, line => line.Text == "seven");
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Added, null, 13, "last"), diff.Lines[^1]);
    }

    [Theory]
    [InlineData("a\r\nb\r\n", "a\nb\n", 0, 0)]
    [InlineData("", "a\nb\n", 2, 0)]
    [InlineData("a\nb\n", "", 0, 2)]
    [InlineData("b\nc", "a\nb", 1, 1)]
    public void FromTexts_HandlesEmptySidesAndLineEndings(string before, string after, int added, int removed)
    {
        var diff = GitDiffParser.FromTexts(before, after);
        Assert.Equal(added, diff.Added);
        Assert.Equal(removed, diff.Removed);
        Assert.Equal(added + removed == 0 ? GitFileDiffKind.Empty : GitFileDiffKind.Text, diff.Kind);
    }

    [Fact]
    public void ParsePatch_PreservesCodeBeginningWithDiffMarkersAndIgnoresMetadata()
    {
        const string patch = "diff --git a/file b/file\n--- a/file\n+++ b/file\n@@ -9 +9 @@\n---value;\n+++value;\n";
        var diff = GitDiffParser.ParsePatch(patch);

        Assert.Equal((1, 1), (diff.Added, diff.Removed));
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Removed, 9, null, "--value;"), diff.Lines[1]);
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Added, null, 9, "++value;"), diff.Lines[2]);
    }

    [Fact]
    public void ParsePatch_ReadsHunkFragmentsWithoutInventingCoordinates()
    {
        const string patch = " context\r\n-outdated\r\n+replacement\r\n+new\r\n";
        var diff = GitDiffParser.ParsePatch(patch);

        Assert.Equal((2, 1), (diff.Added, diff.Removed));
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Context, null, null, "context"), diff.Lines[0]);
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Removed, null, null, "outdated"), diff.Lines[1]);
        Assert.Equal(new GitDiffLine(GitDiffLineKind.Added, null, null, "replacement"), diff.Lines[2]);
        Assert.Equal(GitFileDiffKind.Empty, GitDiffParser.Parse(patch).Kind);
    }

    [Fact]
    public void ParsePatch_PreservesNonTextChanges()
    {
        Assert.Equal(GitFileDiffKind.Binary, GitDiffParser.ParsePatch("Binary files a/icon.png and b/icon.png differ\n").Kind);
        Assert.Equal(GitFileDiffKind.Empty, GitDiffParser.ParsePatch("diff --git a/file b/file\nold mode 100644\nnew mode 100755\n").Kind);
    }

    [Fact]
    public void FromTexts_BoundsPreviewWithoutLosingTotals()
    {
        var text = string.Join('\n', Enumerable.Range(0, GitDiffParser.MaxLines + 1));
        var diff = GitDiffParser.FromTexts(string.Empty, text);
        Assert.True(diff.IsTruncated);
        Assert.Equal(GitDiffParser.MaxLines, diff.Lines.Count);
        Assert.Equal(GitDiffParser.MaxLines + 1, diff.Added);
    }
}
