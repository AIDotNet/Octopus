using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class GitBranchReadTests
{
    [Fact]
    public void Reads_the_branch_from_a_normal_repository()
    {
        var root = Directory.CreateTempSubdirectory("octopus-branch-");
        Directory.CreateDirectory(Path.Combine(root.FullName, ".git"));
        File.WriteAllText(Path.Combine(root.FullName, ".git", "HEAD"), "ref: refs/heads/develop_feiyou\n");
        Assert.Equal("develop_feiyou", GitModule.ReadHeadBranch(root.FullName));
    }

    [Fact]
    public void Reads_the_branch_through_a_worktree_gitdir_file()
    {
        var root = Directory.CreateTempSubdirectory("octopus-worktree-");
        var gitDir = Directory.CreateTempSubdirectory("octopus-worktree-git-");
        File.WriteAllText(Path.Combine(root.FullName, ".git"), $"gitdir: {gitDir.FullName}\n");
        File.WriteAllText(Path.Combine(gitDir.FullName, "HEAD"), "ref: refs/heads/feature/cards\n");
        Assert.Equal("feature/cards", GitModule.ReadHeadBranch(root.FullName));
    }

    [Fact]
    public void Falls_back_to_the_short_hash_on_a_detached_head()
    {
        var root = Directory.CreateTempSubdirectory("octopus-detached-");
        Directory.CreateDirectory(Path.Combine(root.FullName, ".git"));
        File.WriteAllText(Path.Combine(root.FullName, ".git", "HEAD"), "0123456789abcdef0123456789abcdef01234567\n");
        Assert.Equal("0123456", GitModule.ReadHeadBranch(root.FullName));
    }
}
