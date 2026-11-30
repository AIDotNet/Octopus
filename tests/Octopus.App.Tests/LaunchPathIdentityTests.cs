using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LaunchPathIdentityTests
{
    [Fact]
    public void Trailing_space_follows_the_platform_file_identity()
    {
        var directory = Directory.CreateTempSubdirectory("octopus-path-identity-").FullName;
        try
        {
            var spaced = directory + " ";
            // Win32/NTFS trims a trailing ASCII space from a segment; Unix keeps it as part of the name.
            Assert.Equal(OperatingSystem.IsWindows(), LaunchPathIdentity.Same(spaced, directory, directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Relative_values_use_the_child_working_directory_and_follow_links()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var root = Directory.CreateTempSubdirectory("octopus-path-links-").FullName;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            Directory.CreateDirectory(Path.Combine(real, "child"));
            Directory.CreateSymbolicLink(Path.Combine(root, "moved"), real);
            Assert.True(LaunchPathIdentity.Same("moved/child", "real/child", root));
            Assert.False(LaunchPathIdentity.Same("moved/child", "real", root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
