using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Updates;
using Octopus.Core.Updates;
using Octopus.Platform.Updates;
using Octopus.Remote.Relay;
using Octopus.Storage;
using Octopus.Updates;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteUpdateCoordinatorTests
{
    [Fact]
    public async Task Coordinator_refuses_remote_update_when_opt_in_disabled_by_default()
    {
        var settings = AppHost.Get<ISettingsStore>();
        Assert.False(settings.Current.Updates.AllowRemoteUpdate);
        Assert.False(settings.Current.Updates.AllowRemoteRestart);

        var updates = new FakeUpdateService(new UpdateSnapshot
        {
            Status = UpdateStatus.Idle,
            CurrentVersion = AppVersion.Parse("1.0.3050"),
            InstallKind = InstallKind.Installed,
            Channel = UpdateChannel.Stable,
        });
        var hostRuntime = AppHost.Get<RemoteHostRuntime>();
        var restarted = false;
        using var coordinator = new RemoteUpdateCoordinator(updates, settings, hostRuntime, () => restarted = true);

        await coordinator.HandleRequestAsync(new RelayDeviceUpdateRequest("req-1", "install"), TestContext.Current.CancellationToken);

        Assert.Equal(0, updates.CheckCalls);
        Assert.Equal(0, updates.DownloadCalls);
        Assert.False(restarted);
    }

    [Fact]
    public async Task Coordinator_checks_downloads_and_only_restarts_when_remote_restart_is_opted_in()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Updates.AllowRemoteUpdate = true;
            s.Updates.AllowRemoteRestart = false;
        });

        var offer = new UpdateOffer(
            AppVersion.Parse("1.0.3099"),
            new UpdateManifest { Version = "1.0.3099" },
            Asset: new UpdateAsset { Url = "https://octoterm.si/releases/v1.0.3099/Octopus.dmg", Sha256 = "00" });
        var updates = new FakeUpdateService(new UpdateSnapshot
        {
            Status = UpdateStatus.Idle,
            CurrentVersion = AppVersion.Parse("1.0.3050"),
            InstallKind = InstallKind.Installed,
            Channel = UpdateChannel.Stable,
        })
        {
            OfferOnCheck = offer,
        };
        var hostRuntime = AppHost.Get<RemoteHostRuntime>();
        var restartCount = 0;
        using var coordinator = new RemoteUpdateCoordinator(updates, settings, hostRuntime, () => restartCount++);

        // Even with action="install", AllowRemoteRestart=false must stage the update without restarting.
        await coordinator.HandleRequestAsync(new RelayDeviceUpdateRequest("req-2", "install"), TestContext.Current.CancellationToken);

        Assert.Equal(1, updates.CheckCalls);
        Assert.Equal(1, updates.DownloadCalls);
        Assert.Equal(0, restartCount);
        Assert.False(updates.RelaunchAfterInstall);

        // Enabling AllowRemoteRestart allows action="install" to trigger restart.
        settings.Update(s => s.Updates.AllowRemoteRestart = true);
        await coordinator.HandleRequestAsync(new RelayDeviceUpdateRequest("req-3", "install"), TestContext.Current.CancellationToken);

        Assert.Equal(1, restartCount);
        Assert.True(updates.RelaunchAfterInstall);
    }

    private sealed class FakeUpdateService(UpdateSnapshot initial) : IUpdateService
    {
        public UpdateSnapshot Current { get; private set; } = initial;
        public UpdateOffer? OfferOnCheck { get; set; }
        public int CheckCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public AppVersion? JustUpdatedTo => null;
        public bool RelaunchAfterInstall { get; set; }
        public event EventHandler? Changed;

        public void Start() { }

        public Task CheckAsync(bool manual = false)
        {
            CheckCalls++;
            if (Current.Status == UpdateStatus.Ready)
            {
                return Task.CompletedTask;
            }
            Current = OfferOnCheck is { } offer
                ? Current with { Status = UpdateStatus.Available, Offer = offer }
                : Current with { Status = UpdateStatus.UpToDate };
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task DownloadAsync()
        {
            DownloadCalls++;
            Current = Current with { Status = UpdateStatus.Ready };
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public void CancelDownload() { }
        public void SkipOffered() { }
        public void Defer(TimeSpan duration) { }
        public void ClearDeferral() { }
        public bool InstallOnExit() => false;
        public void Dispose() { }
    }
}
