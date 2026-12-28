using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.RemoteDesktop.AwAUI;

namespace Octopus.Mobile.Remote;

internal sealed partial class RemoteWorkspace
{
    private bool _cloudEnabled;
    private MobileCloudMachine? _cloudMachine;
    private CloudDefaultBotConfigInfo _defaultBotConfig = CloudDefaultBotConfigInfo.Default;
    private CancellationTokenSource? _cloudPollCts;

    public bool IsCloudEnabled => _cloudEnabled;
    public MobileCloudMachine? CloudMachine => _cloudMachine;
    public CloudDefaultBotConfigInfo CloudDefaultBotConfig => _defaultBotConfig;
    public event Action? CloudChanged;

    public async Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        var created = await CallCloudRelayAsync(ep => RelayCloudClient.CreateMachineAsync(ep, name: name, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(created);
        await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
        EnsureCloudPolling(mapped);
        _ = RefreshAsync();
        return mapped;
    }

    public async Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default)
    {
        var machineId = host?.CloudMachineId ?? _cloudMachine?.Id;
        if (string.IsNullOrWhiteSpace(machineId))
        {
            throw new IOException("No Octopus Cloud computer is provisioned for this account.");
        }

        var started = await CallCloudRelayAsync(ep => RelayCloudClient.StartMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(started);
        await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);

        // Wait until the sandbox container finishes booting and Octopus.Host registers online on the relay.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(65);
        var pollAttempt = 0;
        while (!cancellationToken.IsCancellationRequested
               && (!string.Equals(mapped.State, "running", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(mapped.DeviceId)))
        {
            if (mapped.State is "failed" or "suspended" or "deleted")
            {
                throw new IOException(mapped.LastError ?? $"Cloud computer entered state '{mapped.State}'.");
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                EnsureCloudPolling(mapped);
                throw new IOException("The cloud computer is still starting up. Please try again shortly.");
            }

            var pollMs = pollAttempt switch
            {
                0 => 400,
                1 => 700,
                _ => 1000,
            };
            pollAttempt++;
            await Task.Delay(TimeSpan.FromMilliseconds(pollMs), cancellationToken).ConfigureAwait(false);
            var latest = await CallCloudRelayAsync(ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
            mapped = MapCloudMachine(latest);
            await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var deviceId = mapped.DeviceId!;
        await ConnectCloudWithRetryAsync(deviceId, cancellationToken).ConfigureAwait(false);
        var connectedHost = await UiAsync(() =>
        {
            if (_states.TryGetValue(deviceId, out var existingState))
            {
                existingState.Host.IsPaired = true;
                existingState.Host.AcceptsPassword = false;
                existingState.Host.IsCloud = true;
                existingState.Host.CloudMachineId = mapped.Id;
                existingState.Host.CloudState = mapped.State;
                existingState.Host.DesktopEnabled = mapped.DesktopEnabled;
                Sync(existingState);
                return existingState.Host;
            }
            return null;
        }).ConfigureAwait(false);
        if (connectedHost is not null)
        {
            _ = RefreshAsync();
            return connectedHost;
        }
        await RefreshAsync().ConfigureAwait(false);
        return await UiAsync(() => _states.GetValueOrDefault(deviceId)?.Host).ConfigureAwait(false);
    }

    public async Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default)
    {
        var stopped = await CallCloudRelayAsync(ep => RelayCloudClient.StopMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
        var mapped = MapCloudMachine(stopped);
        await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(mapped.DeviceId))
        {
            await _connections.DisconnectAsync(mapped.DeviceId).ConfigureAwait(false);
        }
        _ = RefreshAsync();
    }

    public async Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        if (host.IsCloudHibernated)
        {
            return await WakeCloudAsync(host, cancellationToken).ConfigureAwait(false);
        }

        if (host.Id.StartsWith("cloud:", StringComparison.Ordinal))
        {
            return await WakeCloudAsync(host, cancellationToken).ConfigureAwait(false);
        }

        await ConnectCloudWithRetryAsync(host.Id, cancellationToken).ConfigureAwait(false);
        var needsRefresh = await UiAsync(() =>
        {
            var wasPaired = host.IsPaired;
            host.IsPaired = true;
            host.AcceptsPassword = false;
            if (_states.TryGetValue(host.Id, out var state))
            {
                Sync(state);
                return !wasPaired;
            }
            return true;
        }).ConfigureAwait(false);
        if (needsRefresh) _ = RefreshAsync();
        return host;
    }

    public async Task<MobileCloudPreview?> CreateCloudPreviewAsync(string machineId, int port, CancellationToken cancellationToken = default)
    {
        var preview = await CallCloudRelayAsync(ep => RelayCloudClient.CreatePreviewAsync(ep, machineId, port, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new MobileCloudPreview(preview.Port, preview.Url, preview.ExpiresAt);
    }

    public async Task<RemoteDesktopSession> AttachCloudDesktopAsync(
        RemoteHost host,
        int width = 1280,
        int height = 800,
        bool launchChrome = true,
        CancellationToken cancellationToken = default)
    {
        var active = host;
        if (host.IsCloudHibernated || host.Id.StartsWith("cloud:", StringComparison.Ordinal) || _connections.ClientOf(host.Id) is null)
        {
            active = await ConnectCloudHostAsync(host, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Cloud computer is not connected.");
        }
        var client = _connections.ClientOf(active.Id) ?? throw new IOException("Cloud computer connection is unavailable.");
        return await RemoteDesktopSession.AttachAsync(client, width, height, launchChrome, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task OpenCloudDesktopUrlAsync(RemoteHost host, string url, CancellationToken cancellationToken = default)
    {
        if (_connections.ClientOf(host.Id) is { } client) await client.OpenDesktopUrlAsync(url, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopCloudDesktopAsync(RemoteHost host, CancellationToken cancellationToken = default)
    {
        if (_connections.ClientOf(host.Id) is { } client) await client.StopDesktopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The paired computers without the cloud ones the account no longer has: a cloud computer that was deleted, or
    /// made again under another id, would otherwise stay in the list for ever as one that cannot be reached.
    /// </summary>
    internal static IReadOnlyList<PairedPeer> StaleCloudPeers(IReadOnlyList<PairedPeer> paired, IReadOnlyList<RelayDevice> devices, MobileCloudMachine? current)
    {
        var known = devices.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        return [.. paired.Where(peer => peer.Kind == DeviceKind.Cloud
            && !known.Contains(peer.Id)
            && !string.Equals(peer.Id, current?.DeviceId, StringComparison.Ordinal))];
    }

    private async Task<CloudMachinesFetchResult?> TryFetchCloudConditionalAsync(RelayEndpoint relay)
    {
        try
        {
            return await RelayCloudClient.ListMachinesConditionalAsync(relay, Volatile.Read(ref _cloudMachinesETag)).ConfigureAwait(false);
        }
        catch (RelayException)
        {
            return null;
        }
    }

    private async Task<T> CallCloudRelayAsync<T>(Func<RelayEndpoint, Task<T>> call, CancellationToken cancellationToken)
    {
        var relay = await _session.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("Sign in to an Octopus account to manage Cloud computers.");
        try
        {
            return await call(relay).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            relay = await _session.GetAsync(fresh: true, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Your session ended. Please sign in again.", e);
            return await call(relay).ConfigureAwait(false);
        }
        catch (RelayException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    private async Task ConnectCloudQuietlyAsync(string hostId)
    {
        try
        {
            await _connections.ConnectCloudAsync(hostId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or HandshakeException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task ConnectCloudWithRetryAsync(string hostId, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await _connections.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HandshakeException)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                last = e;
                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(attempt == 0 ? 350 : 700), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (last is not null) throw new IOException(last.Message, last);
    }

    private void OnCloudHostWaking(string hostId, CloudWakeProgress progress)
    {
        Ui(() =>
        {
            if (_disposed) return;
            if (_states.TryGetValue(hostId, out var state))
            {
                state.Host.IsCloud = true;
                state.Host.CloudState = "starting";
                state.Host.CloudStage = progress.Stage;
            }
            if (_cloudMachine is { } m && (string.Equals(m.Id, progress.MachineId, StringComparison.Ordinal) || string.Equals(m.DeviceId, hostId, StringComparison.Ordinal)))
            {
                var updated = m with { State = "starting", Stage = progress.Stage };
                if (!Equals(_cloudMachine, updated))
                {
                    _cloudMachine = updated;
                    CloudChanged?.Invoke();
                }
            }
        });
    }

    private void EnsureCloudPolling(MobileCloudMachine? machine)
    {
        if (machine is null || machine.State is not ("provisioning" or "starting" or "stopping"))
        {
            StopCloudPolling();
            return;
        }

        if (_cloudPollCts is not null) return;
        var cts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _cloudPollCts, cts, null) is not null)
        {
            cts.Dispose();
            return;
        }

        var machineId = machine.Id;
        _ = Task.Run(() => PollCloudUntilSettledAsync(machineId, cts.Token));
    }

    private void StopCloudPolling()
    {
        var cts = Interlocked.Exchange(ref _cloudPollCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    private async Task PollCloudUntilSettledAsync(string machineId, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
            for (var i = 0; i < 60 && await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false); i++)
            {
                var updated = await CallCloudRelayAsync(ep => RelayCloudClient.GetMachineAsync(ep, machineId, cancellationToken), cancellationToken).ConfigureAwait(false);
                var mapped = MapCloudMachine(updated);
                await ApplyCloudStateOnUiAsync(enabled: true, machine: mapped).ConfigureAwait(false);
                if (mapped.State is not ("provisioning" or "starting" or "stopping"))
                {
                    if (string.Equals(mapped.State, "running", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(mapped.DeviceId))
                    {
                        _ = ConnectCloudQuietlyAsync(mapped.DeviceId);
                    }
                    _ = RefreshAsync();
                    break;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or RelayException)
        {
        }
        finally
        {
            StopCloudPolling();
        }
    }

    private Task ApplyCloudStateOnUiAsync(bool enabled, MobileCloudMachine? machine) => UiAsync(() =>
    {
        var changed = _cloudEnabled != enabled || !Equals(_cloudMachine, machine);
        _cloudEnabled = enabled;
        _cloudMachine = machine;
        if (machine is not null)
        {
            var hostKey = !string.IsNullOrWhiteSpace(machine.DeviceId) ? machine.DeviceId : "cloud:" + machine.Id;
            if (_states.TryGetValue(hostKey, out var state))
            {
                state.Host.IsCloud = true;
                state.Host.CloudMachineId = machine.Id;
                state.Host.CloudState = machine.State;
                state.Host.CloudStage = machine.Stage;
                state.Host.DesktopEnabled = machine.DesktopEnabled;
            }
        }
        if (changed) CloudChanged?.Invoke();
    });

    private static MobileCloudMachine MapCloudMachine(CloudMachineInfo m) => new(
        Id: m.Id,
        Name: m.Name,
        DeviceId: m.DeviceId,
        State: m.State,
        Stage: m.Stage,
        Online: m.Online,
        Throttled: m.Throttled,
        CpuMilli: m.Plan.CpuMilli,
        MemoryMb: m.Plan.MemoryMb,
        DiskGb: m.Plan.DiskGb,
        TrafficGb: m.Plan.TrafficGb,
        TotalTrafficBytes: m.Usage.TotalTrafficBytes,
        TrafficLimitBytes: m.Usage.TrafficLimitBytes,
        DiskPeakBytes: m.Usage.DiskPeakBytes,
        DiskLimitBytes: m.Usage.DiskLimitBytes,
        LastError: m.LastError,
        DesktopEnabled: true);
}
