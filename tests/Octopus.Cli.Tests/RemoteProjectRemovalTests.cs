using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class RemoteProjectRemovalTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "octopus-remote-remove-" + Guid.NewGuid().ToString("N"));

    public RemoteProjectRemovalTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void RemoveProject_hides_a_remote_project_and_keeps_it_hidden_after_host_sync()
    {
        var projects = CreateService();
        var kept = projects.AddRemoteProject("host-b", "r1", "/home/octo/workspace/kept", "kept");
        var removed = projects.AddRemoteProject("host-b", "r2", "/home/octo/workspace/gone", "gone");
        Assert.Equal(removed.Id, projects.Current?.Id);

        projects.RemoveProject(removed.Id);

        Assert.True(removed.IsHidden);
        Assert.Contains(removed, projects.Projects);
        Assert.Equal(kept.Id, projects.Current?.Id);

        // The host still lists both projects; the resync must not bring the removed one back or duplicate it.
        projects.SyncRemoteHost("host-b",
        [
            Snapshot("r1", "kept", "/home/octo/workspace/kept"),
            Snapshot("r2", "gone", "/home/octo/workspace/gone"),
        ]);

        Assert.Equal(2, projects.Projects.Count(p => p.RemoteHost == "host-b"));
        Assert.True(removed.IsHidden);
        Assert.Equal(kept.Id, projects.Current?.Id);
    }

    [Fact]
    public void RemoveProject_of_the_last_visible_remote_project_clears_the_current_project()
    {
        var projects = CreateService();
        var only = projects.AddRemoteProject("host-b", "r1", "/srv/only", "only");

        projects.RemoveProject(only.Id);

        Assert.True(only.IsHidden);
        Assert.Null(projects.Current);
    }

    private static RemoteProjectSnapshot Snapshot(string remoteId, string name, string path) =>
        new(remoteId, path, name, Color: null, Icon: null, RemoteImage: null, CachedImage: null, RemoteGroupId: null);

    private ProjectService CreateService()
    {
        var paths = new FixedAppPaths(Path.Combine(_tempRoot, "data"));
        var settings = new JsonSettingsStore(paths);
        settings.Load();
        return new ProjectService(new JsonProjectStore(paths), new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()), settings);
    }
}
