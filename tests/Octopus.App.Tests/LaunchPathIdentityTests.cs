using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LaunchPathIdentityTests
{
    [Fact]
    public void Trailing_space_or_dot_follows_the_platform_file_identity()
    {
        var directory = Directory.CreateTempSubdirectory("octopus-path-identity-").FullName;
        try
        {
            var windows = OperatingSystem.IsWindows();
            Assert.Equal(windows, LaunchPathIdentity.Same(directory + " ", directory, directory));
            Assert.Equal(windows, LaunchPathIdentity.Same(directory + ".", directory, directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Windows_extended_paths_keep_literal_segments()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var directory = Directory.CreateTempSubdirectory("octopus-path-extended-").FullName;
        try
        {
            var extendedDirectory = @"\\?\" + directory;
            var extendedSpaced = extendedDirectory + " ";
            // \\?\ opts out of Win32 trailing-space/dot trimming, so the two names are distinct even when the
            // filesystem cannot create the trailing-space name.
            Assert.False(LaunchPathIdentity.Same(extendedSpaced, extendedDirectory, directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Windows_drive_relative_values_resolve_through_the_child_current_drive()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var root = Path.GetPathRoot(Environment.CurrentDirectory) ?? "C:\\";
        var value = root[..2] + "octopus-relative-probe";
        Assert.Equal(
            Path.GetFullPath(value).TrimEnd(' ', '.'),
            LaunchPathIdentity.Resolve(value, Environment.CurrentDirectory));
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
