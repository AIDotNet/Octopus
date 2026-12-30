using Octopus.App.Remote;
using Octopus.Remote.Protocol;

namespace Octopus.App.Settings.Providers;

internal sealed class GatewayDeviceList(RemoteClientRuntime? runtime, Action changed) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private bool _refreshPending;

    internal IReadOnlyList<RemoteGatewayDevice> Devices { get; private set; } = [];
    internal bool Busy { get; private set; }
    internal bool Failed { get; private set; }

    internal void Start()
    {
        if (runtime is null) return;
        runtime.StateChanged += OnStateChanged;
        runtime.GatewaysChanged += OnGatewaysChanged;
        Refresh();
    }

    private void OnStateChanged(string _) => OnGatewaysChanged();

    private void OnGatewaysChanged() => AwSettingsUiThread.Post(Refresh);

    internal void Refresh()
    {
        if (Busy)
        {
            _refreshPending = true;
            return;
        }
        Update([], false);
    }

    internal void Update(IReadOnlyList<RemoteGatewayDevice> targets, bool useLocalGateway)
    {
        if (_disposed || Busy || runtime is null) return;
        Busy = true;
        Failed = false;
        changed();
        _ = UpdateAsync(runtime, targets, useLocalGateway, _lifetime.Token);
    }

    private async Task UpdateAsync(
        RemoteClientRuntime client,
        IReadOnlyList<RemoteGatewayDevice> targets,
        bool useLocalGateway,
        CancellationToken cancellationToken)
    {
        var failed = false;
        IReadOnlyList<RemoteGatewayDevice> devices = [];
        try
        {
            foreach (var device in targets)
            {
                try
                {
                    await client.SetGatewayDefaultAsync(device.Id, useLocalGateway, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (Recoverable(e, cancellationToken))
                {
                    // A disconnected peer must not cancel changes to the other selected devices.
                    failed = true;
                }
            }

            devices = await client.GetGatewayDevicesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (Recoverable(e, cancellationToken))
        {
            failed = true;
        }

        AwSettingsUiThread.Post(() =>
        {
            if (_disposed) return;
            Devices = devices;
            Failed = failed;
            Busy = false;
            changed();
            if (_refreshPending)
            {
                _refreshPending = false;
                Refresh();
            }
        });
    }

    private static bool Recoverable(Exception e, CancellationToken cancellationToken) =>
        e is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException or RemoteException
        || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    public void Dispose()
    {
        _disposed = true;
        if (runtime is not null)
        {
            runtime.StateChanged -= OnStateChanged;
            runtime.GatewaysChanged -= OnGatewaysChanged;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
