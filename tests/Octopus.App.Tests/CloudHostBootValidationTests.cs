using Octopus.Host;
using Octopus.Remote.Security;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudHostBootValidationTests
{
    [Fact]
    public void LegacyHotUpdate_UsesLiveKeyAndSessionInsteadOfStaleMountedIdentity()
    {
        var root = Directory.CreateTempSubdirectory("octopus-hot-update-identity-").FullName;
        try
        {
            var legacyData = Directory.CreateDirectory(Path.Combine(root, "var-lib-octopus")).FullName;
            var liveRemote = Directory.CreateDirectory(Path.Combine(legacyData, "remote")).FullName;
            var mountedData = Directory.CreateDirectory(Path.Combine(root, "home", ".octopus")).FullName;
            var mountedRemote = Directory.CreateDirectory(Path.Combine(mountedData, "machines", "cm_test", "remote")).FullName;
            var runtime = Directory.CreateDirectory(Path.Combine(legacyData, "runtime")).FullName;
            var baked = Directory.CreateDirectory(Path.Combine(root, "baked")).FullName;
            File.WriteAllText(Path.Combine(baked, "version.txt"), "1.0.3055\n");
            File.WriteAllText(Path.Combine(runtime, CloudHostBootValidation.PendingFile), "1.0.3061\n");

            using var activeIdentity = DeviceIdentity.Create();
            using var staleIdentity = DeviceIdentity.Create();
            var staleKey = Convert.ToBase64String(staleIdentity.Export());
            File.WriteAllText(Path.Combine(liveRemote, "device.key"), Convert.ToBase64String(activeIdentity.Export()));
            File.WriteAllText(Path.Combine(liveRemote, "relay.session"), "active-session");
            File.WriteAllText(Path.Combine(mountedRemote, "device.key"), staleKey);

            using var validation = CloudHostBootValidation.Load(runtime, baked, "1.0.3061", mountedRemote, legacyData);
            Assert.True(validation.IsPending);
            Assert.Equal(liveRemote, validation.RemoteDirectory);
            CloudDataMigration.MigrateLegacyDataIfNeeded(new(mountedData, legacyData, validation.RemoteDirectory, legacyData, legacyData));
            Assert.Equal("active-session", File.ReadAllText(Path.Combine(validation.RemoteDirectory, "relay.session")));
            Assert.False(validation.ConfirmOnline(staleIdentity.Id));
            Assert.True(validation.ConfirmOnline(activeIdentity.Id));
            Assert.Equal(staleKey, File.ReadAllText(Path.Combine(mountedRemote, "device.key")));

            File.WriteAllText(Path.Combine(liveRemote, "relay.session"), "rotated-session");
            using var restarted = CloudHostBootValidation.Load(runtime, baked, "1.0.3061", mountedRemote, legacyData);
            Assert.False(restarted.IsPending);
            Assert.Equal("rotated-session", File.ReadAllText(Path.Combine(restarted.RemoteDirectory, "relay.session")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalDeviceDoesNotReconnect_RestartsIntoPreviousOrBakedHost(bool hasPrevious)
    {
        var root = Directory.CreateTempSubdirectory("octopus-hot-update-timeout-").FullName;
        try
        {
            var current = Path.Combine(root, "current");
            var candidate = Directory.CreateDirectory(Path.Combine(root, "candidate")).FullName;
            Directory.CreateSymbolicLink(current, candidate);
            var previous = Directory.CreateDirectory(Path.Combine(root, "old-release")).FullName;
            if (hasPrevious)
            {
                File.WriteAllText(Path.Combine(previous, "octopus-host"), "old binary");
                Directory.CreateSymbolicLink(Path.Combine(root, "previous"), previous);
            }
            var pending = Path.Combine(root, CloudHostBootValidation.PendingFile);
            File.WriteAllText(pending, "1.0.3061\noriginal-device\n");

            using var validation = CloudHostBootValidation.Load(root, root, "1.0.3061", root, null);
            var restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.False(validation.ConfirmOnline("wrong-device"));
            validation.Start(() => restart.SetResult(), timeout: TimeSpan.FromMilliseconds(20));
            await restart.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(File.Exists(pending));
            Assert.False(validation.ConfirmOnline("original-device"));
            Assert.Equal(hasPrevious ? previous : null, new DirectoryInfo(current).LinkTarget);
            Assert.True(Directory.Exists(candidate));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
