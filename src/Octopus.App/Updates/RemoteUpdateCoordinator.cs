using Octopus.App.Platform;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Updates;
using Octopus.Platform.Updates;
using Octopus.Remote.Relay;
using Octopus.Storage;
using Octopus.Updates;

namespace Octopus.App.Updates;

internal sealed class RemoteUpdateCoordinator(
    IUpdateService updates,
    ISettingsStore settings,
    AwUiDispatcher dispatcher,
    Func<bool> requestQuit) : IDisposable
{
    private RemoteHostRuntime? _host;
    private int _busy;
    private bool _advertised;
    private volatile bool _disposed;
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool IsEnabled => !_disposed && settings.Current.Updates.AllowRemoteUpdate
        && updates.Current is { InstallKind: InstallKind.Installed, Status: not UpdateStatus.Disabled, Mode: not UpdateMode.Off };

    internal void Start(RemoteHostRuntime host)
    {
        if (_disposed || _host is not null) return;
        _host = host;
        host.CanAcceptRemoteUpdate = () => IsEnabled;
        host.RelayDeviceUpdateRequested += OnRequest;
        settings.Changed += OnChanged;
        updates.Changed += OnChanged;
        _advertised = IsEnabled;
        _ = host.AnnounceFeaturesAsync();
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        var enabled = IsEnabled;
        if (_disposed || enabled == _advertised || _host is not { } host) return;
        _advertised = enabled;
        _ = host.AnnounceFeaturesAsync();
    }

    private void OnRequest(RelayDeviceUpdateRequest request) => _ = HandleRequestAsync(request);

    internal async Task HandleRequestAsync(RelayDeviceUpdateRequest request)
    {
        Task ReportAsync(string state, string? version = null, string? error = null) =>
            _host?.ReportRelayDeviceUpdateStatusAsync(state, version, error, request.RequestId) ?? Task.CompletedTask;

        if (_disposed || Interlocked.Exchange(ref _busy, 1) != 0) return;
        try
        {
            if (string.IsNullOrWhiteSpace(request.RequestId) || request.Action is not ("download" or "install")
                || (request.Channel is not null
                    && !string.Equals(request.Channel, updates.Current.Channel.ToString(), StringComparison.OrdinalIgnoreCase)))
            {
                await ReportAsync("failed", error: "invalid_request").ConfigureAwait(false);
                return;
            }

            if (!IsEnabled || updates.Current.IsExplicitlyDeferred)
            {
                await ReportAsync("failed", error: "remote_update_disabled").ConfigureAwait(false);
                return;
            }

            // Only the local updater chooses a feed, verifies the manifest and stages the signed release.
            if (updates.Current.Status is not (UpdateStatus.Ready or UpdateStatus.Downloading))
            {
                await ReportAsync("checking").ConfigureAwait(false);
                if (!IsEnabled) return;
                await updates.CheckAsync(manual: true).ConfigureAwait(false);
            }

            var snapshot = updates.Current;
            if (snapshot.Status == UpdateStatus.UpToDate)
            {
                await ReportAsync("up_to_date", snapshot.CurrentVersion?.ToString()).ConfigureAwait(false);
                return;
            }

            if (snapshot is { Status: UpdateStatus.Available or UpdateStatus.Downloading, CanInstall: true, Error: null })
            {
                await ReportAsync("downloading", snapshot.Offer?.Version.ToString()).ConfigureAwait(false);
                if (!IsEnabled) return;
                if (snapshot.Status == UpdateStatus.Available)
                {
                    await updates.DownloadAsync().ConfigureAwait(false);
                }

                // Auto mode may already have started a background download during CheckAsync.
                await WaitForDownloadAsync().ConfigureAwait(false);
                snapshot = updates.Current;
            }

            if (!IsEnabled || snapshot.Status != UpdateStatus.Ready || snapshot.Offer is null || snapshot.Error is not null)
            {
                await ReportAsync("failed", error: snapshot.Error?.ToString() ?? "update_not_ready").ConfigureAwait(false);
                return;
            }

            var version = snapshot.Offer.Version.ToString();
            if (request.Action != "install" || !settings.Current.Updates.AllowRemoteRestart)
            {
                await ReportAsync("ready", version).ConfigureAwait(false);
                return;
            }

            await ReportAsync("restarting", version).ConfigureAwait(false);
            var restarting = false;
            await dispatcher.InvokeAsync(() =>
            {
                if (!IsEnabled || dispatcher.IsShutDown || !settings.Current.Updates.AllowRemoteRestart
                    || updates.Current is not { Status: UpdateStatus.Ready, Error: null, IsExplicitlyDeferred: false }
                    || updates.Current.Offer != snapshot.Offer)
                {
                    return;
                }

                updates.RelaunchAfterInstall = true;
                try
                {
                    restarting = requestQuit();
                }
                finally
                {
                    if (!restarting) updates.RelaunchAfterInstall = false;
                }
            }).ConfigureAwait(false);
            if (!restarting) await ReportAsync("failed", error: "restart_unavailable").ConfigureAwait(false);
        }
        catch (Exception ex) when (AwCrashLog.ShouldRecover(ex))
        {
            // Never forward local exception messages (paths, feed URLs) over the relay.
            await ReportAsync("failed", error: "update_failed").ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task WaitForDownloadAsync()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs e)
        {
            if (updates.Current.Status != UpdateStatus.Downloading) completed.TrySetResult();
        }

        updates.Changed += Check;
        try
        {
            Check(null, EventArgs.Empty);
            await Task.WhenAny(completed.Task, _stopped.Task).ConfigureAwait(false);
        }
        finally
        {
            updates.Changed -= Check;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopped.TrySetResult();
        settings.Changed -= OnChanged;
        updates.Changed -= OnChanged;
        if (_host is { } host)
        {
            host.RelayDeviceUpdateRequested -= OnRequest;
            host.CanAcceptRemoteUpdate = null;
            _host = null;
        }
    }
}
