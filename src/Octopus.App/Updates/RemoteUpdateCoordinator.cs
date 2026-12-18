using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Octopus.App.Common.Abstractions;
using Octopus.App.Remote;
using Octopus.Platform.Updates;
using Octopus.Remote.Relay;
using Octopus.Storage;
using Octopus.Updates;

namespace Octopus.App.Updates;

/// <summary>
/// Bridges web-console remote update commands (<c>device-update</c>) from <see cref="RemoteHostRuntime"/> into
/// <see cref="IUpdateService"/>. Disabled by default (<see cref="Core.Settings.UpdateSettings.AllowRemoteUpdate"/>);
/// never accepts arbitrary download URLs and always verifies updates through <see cref="IUpdateService"/>'s pinned
/// ECDSA manifest verifier.
/// </summary>
public sealed class RemoteUpdateCoordinator : IDisposable
{
    private readonly IUpdateService _updates;
    private readonly ISettingsStore _settings;
    private readonly RemoteHostRuntime _hostRuntime;
    private readonly Action _requestRestart;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _started;
    private bool _lastAdvertised;
    private bool _disposed;

    public RemoteUpdateCoordinator(
        IUpdateService updates,
        ISettingsStore settings,
        RemoteHostRuntime hostRuntime,
        Action? requestRestart = null)
    {
        _updates = updates;
        _settings = settings;
        _hostRuntime = hostRuntime;
        _requestRestart = requestRestart ?? DefaultRequestRestart;
    }

    public bool IsCapable =>
        _updates.Current.InstallKind == InstallKind.Installed
        && _updates.Current.Status != UpdateStatus.Disabled;

    public bool IsEnabled => _settings.Current.Updates.AllowRemoteUpdate && IsCapable;

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        _lastAdvertised = IsEnabled;
        _hostRuntime.CanAcceptRemoteUpdate = () => IsCapable;
        _hostRuntime.RelayDeviceUpdateRequested += OnDeviceUpdateRequested;
        _settings.Changed += OnSettingsOrUpdateChanged;
        _updates.Changed += OnSettingsOrUpdateChanged;
        _ = _hostRuntime.AnnounceFeaturesAsync();
    }

    private void OnSettingsOrUpdateChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var advertised = IsEnabled;
        if (advertised == _lastAdvertised) return;
        _lastAdvertised = advertised;
        _ = _hostRuntime.AnnounceFeaturesAsync();
    }

    private void OnDeviceUpdateRequested(RelayDeviceUpdateRequest request) =>
        _ = HandleRequestAsync(request);

    public async Task HandleRequestAsync(RelayDeviceUpdateRequest request, CancellationToken cancellationToken = default)
    {
        // Defense-in-depth: refuse any remote trigger unless the local user explicitly opted in.
        if (!_settings.Current.Updates.AllowRemoteUpdate)
        {
            await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                "failed",
                error: "remote_update_disabled",
                requestId: request.RequestId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IsCapable)
        {
            await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                "failed",
                error: "self_update_unsupported",
                requestId: request.RequestId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                "checking",
                requestId: request.RequestId,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await _updates.CheckAsync(manual: true).ConfigureAwait(false);
            var snapshot = _updates.Current;

            if (snapshot.Status == UpdateStatus.UpToDate)
            {
                await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                    "up_to_date",
                    version: snapshot.CurrentVersion?.ToString(),
                    requestId: request.RequestId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            if (snapshot.Status == UpdateStatus.Available)
            {
                var targetVersion = snapshot.Offer?.Version.ToString();
                if (!snapshot.CanInstall)
                {
                    await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                        "failed",
                        version: targetVersion,
                        error: "manual_install_required",
                        requestId: request.RequestId,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return;
                }

                await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                    "downloading",
                    version: targetVersion,
                    requestId: request.RequestId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                await _updates.DownloadAsync().ConfigureAwait(false);
                snapshot = _updates.Current;
            }

            if (snapshot.Status == UpdateStatus.Ready)
            {
                var readyVersion = snapshot.Offer?.Version.ToString();
                var wantsRestart = string.Equals(request.Action, "install", StringComparison.OrdinalIgnoreCase)
                    && _settings.Current.Updates.AllowRemoteRestart;

                if (wantsRestart)
                {
                    await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                        "restarting",
                        version: readyVersion,
                        requestId: request.RequestId,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    _updates.RelaunchAfterInstall = true;
                    _requestRestart();
                }
                else
                {
                    await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                        "ready",
                        version: readyVersion,
                        requestId: request.RequestId,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                "failed",
                version: snapshot.Offer?.Version.ToString(),
                error: snapshot.Error?.ToString() ?? snapshot.Status.ToString(),
                requestId: request.RequestId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await _hostRuntime.ReportRelayDeviceUpdateStatusAsync(
                "failed",
                error: ex.Message,
                requestId: request.RequestId,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void DefaultRequestRestart()
    {
        UiDispatcher.Current.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_started)
        {
            _hostRuntime.RelayDeviceUpdateRequested -= OnDeviceUpdateRequested;
            _settings.Changed -= OnSettingsOrUpdateChanged;
            _updates.Changed -= OnSettingsOrUpdateChanged;
        }
        _gate.Dispose();
    }
}
