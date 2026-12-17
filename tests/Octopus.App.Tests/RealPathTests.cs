using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RealPathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-realpath-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: the temp folder is cleaned by the OS eventually.
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_link_whose_target_passes_through_another_link_resolves_to_the_real_folder(bool absoluteTarget)
    {
        var real = Directory.CreateDirectory(Path.Combine(_root, "real", "repo")).FullName;
        var hop = Path.Combine(_root, "hop");
        var alias = Path.Combine(_root, "alias");
        if (!TryLink(hop, Path.Combine(_root, "real"))) return;
        // The alias is stored as "hop/repo", so its target is a path through the other link, not the real folder.
        if (!TryLink(alias, absoluteTarget ? Path.Combine(hop, "repo") : Path.Combine("hop", "repo"))) return;

        Assert.Equal(RealPath.Resolve(real), RealPath.Resolve(alias));
        Assert.Equal(RealPath.Resolve(Path.Combine(real, "src")), RealPath.Resolve(Path.Combine(alias, "src")));
    }

    [Fact]
    public void A_link_cycle_returns_the_path_unchanged()
    {
        var first = Path.Combine(_root, "first");
        var second = Path.Combine(_root, "second");
        if (!TryLink(first, second) || !TryLink(second, first)) return;

        var path = Path.Combine(first, "child");
        Assert.Equal(path, RealPath.Resolve(path));
    }

    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Creating links can require elevated privileges on Windows.
            return false;
        }
    }
}
