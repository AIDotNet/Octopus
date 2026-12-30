using Octopus.App.Platform;
using Octopus.App.Updates;
using Octopus.Core.Updates;
using Octopus.Platform.Updates;
using Octopus.Updates;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteUpdateCoordinatorTests
{
    [Fact]
    public async Task Disabled_unsupported_and_invalid_requests_do_not_check_or_download()
    {
        var settings = new InMemoryTestSettingsStore();
        var updater = new FakeUpdater();
        using var coordinator = new RemoteUpdateCoordinator(updater, settings, new AwUiDispatcher(null), () => true);
        Assert.False(coordinator.IsEnabled);
        await coordinator.HandleRequestAsync(new("one", "install"));
        settings.Current.Updates.AllowRemoteUpdate = true;
        Assert.True(coordinator.IsEnabled);
        await coordinator.HandleRequestAsync(new("two", "download", "preview"));
        await coordinator.HandleRequestAsync(new("three", "invalid"));
        updater.Current = updater.Current with { InstallKind = InstallKind.Portable };
        await coordinator.HandleRequestAsync(new("four", "download"));
        updater.Current = updater.Current with { InstallKind = InstallKind.Installed, Status = UpdateStatus.Disabled };
        await coordinator.HandleRequestAsync(new("five", "download"));
        Assert.Equal(0, updater.Checks);
        Assert.Equal(0, updater.Downloads);
    }

    [Fact]
    public async Task Verification_failure_never_restarts_or_arms_an_install()
    {
        var settings = new InMemoryTestSettingsStore();
        settings.Current.Updates.AllowRemoteUpdate = true;
        settings.Current.Updates.AllowRemoteRestart = true;
        var updater = new FakeUpdater { VerificationFailed = true };
        var quit = false;
        using var coordinator = new RemoteUpdateCoordinator(updater, settings, new AwUiDispatcher(null), () => quit = true);
        await coordinator.HandleRequestAsync(new("request", "install"));
        Assert.Equal(1, updater.Downloads);
        Assert.False(quit);
        Assert.False(updater.RelaunchAfterInstall);
    }

    [Theory]
    [InlineData("download", true, false)]
    [InlineData("install", false, false)]
    [InlineData("install", true, true)]
    public async Task Only_install_with_both_opt_ins_requests_a_restart(string action, bool allowRestart, bool expected)
    {
        var settings = new InMemoryTestSettingsStore();
        settings.Current.Updates.AllowRemoteUpdate = true;
        settings.Current.Updates.AllowRemoteRestart = allowRestart;
        var updater = new FakeUpdater();
        var quit = false;
        using var coordinator = new RemoteUpdateCoordinator(updater, settings, new AwUiDispatcher(null), () => quit = true);
        await coordinator.HandleRequestAsync(new("request", action));
        Assert.Equal(1, updater.Checks);
        Assert.Equal(1, updater.Downloads);
        Assert.Equal(expected, quit);
        Assert.Equal(expected, updater.RelaunchAfterInstall);
    }

    [Fact]
    public async Task Auto_download_waits_for_ready_and_rechecks_opt_in_before_restarting()
    {
        var settings = new InMemoryTestSettingsStore();
        settings.Current.Updates.AllowRemoteUpdate = true;
        settings.Current.Updates.AllowRemoteRestart = true;
        var updater = new FakeUpdater { AutoDownload = true };
        var quit = false;
        using var coordinator = new RemoteUpdateCoordinator(updater, settings, new AwUiDispatcher(null), () => quit = true);
        var pending = coordinator.HandleRequestAsync(new("request", "install"));
        Assert.False(pending.IsCompleted);
        await coordinator.HandleRequestAsync(new("duplicate", "install"));
        settings.Current.Updates.AllowRemoteRestart = false;
        updater.FinishDownload();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, updater.Checks);
        Assert.Equal(0, updater.Downloads);
        Assert.False(quit);
        Assert.False(updater.RelaunchAfterInstall);
    }

    private sealed class FakeUpdater : IUpdateService
    {
        public UpdateSnapshot Current { get; set; } = new()
        {
            Status = UpdateStatus.Idle,
            InstallKind = InstallKind.Installed,
            Channel = UpdateChannel.Stable,
            Mode = UpdateMode.Notify,
        };

        public bool AutoDownload { get; init; }
        public bool VerificationFailed { get; init; }
        public int Checks { get; private set; }
        public int Downloads { get; private set; }
        public bool RelaunchAfterInstall { get; set; }
        public AppVersion? JustUpdatedTo => null;
        public event EventHandler? Changed;

        public Task CheckAsync(bool manual)
        {
            Checks++;
            Current = Current with
            {
                Status = AutoDownload ? UpdateStatus.Downloading : UpdateStatus.Available,
                Offer = new UpdateOffer(AppVersion.Parse("2.0.42"), new UpdateManifest(), new UpdateAsset()),
            };
            return Task.CompletedTask;
        }

        public Task DownloadAsync()
        {
            Downloads++;
            FinishDownload();
            return Task.CompletedTask;
        }

        public void FinishDownload()
        {
            Current = VerificationFailed
                ? Current with { Status = UpdateStatus.Failed, Error = UpdateErrorKind.Integrity }
                : Current with { Status = UpdateStatus.Ready };
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Start() => throw new NotSupportedException();
        public void CancelDownload() => throw new NotSupportedException();
        public void SkipOffered() => throw new NotSupportedException();
        public void Defer(TimeSpan duration) => throw new NotSupportedException();
        public void ClearDeferral() => throw new NotSupportedException();
        public bool InstallOnExit() => throw new NotSupportedException();
    }
}
