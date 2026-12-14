using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Client;

public partial class RemoteHostConnections
{
    private static readonly TimeSpan LanProbeLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LanDialLimit = TimeSpan.FromSeconds(1);
    private static readonly IPNetwork MeshRange = IPNetwork.Parse("100.64.0.0/10");
    private static readonly IPNetwork[] PrivateRanges =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16")];
    private volatile WifiLink? _wifi;

    private sealed record WifiLink(IPAddress Address, int PrefixLength, long NetworkHandle, Func<Task<bool>>? EnsureAccessAsync)
    {
        public Task<bool> CanUseAsync() => EnsureAccessAsync?.Invoke() ?? Task.FromResult(true);

        public bool Contains(IPAddress candidate)
        {
            if (candidate.AddressFamily != AddressFamily.InterNetwork || candidate.Equals(Address)
                || !PrivateRanges.Any(range => range.Contains(candidate)))
            {
                return false;
            }
            var mask = uint.MaxValue << (32 - PrefixLength);
            var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
            var remote = BinaryPrimitives.ReadUInt32BigEndian(candidate.GetAddressBytes());
            return (local & mask) == (remote & mask) && (remote & ~mask) != 0 && (remote & ~mask) != ~mask;
        }
    }

    public async Task SetWifiNetworkAsync(IPAddress? address, int prefixLength, long networkHandle = 0, Func<Task<bool>>? ensureAccessAsync = null)
    {
        var wifi = address is { AddressFamily: AddressFamily.InterNetwork } && prefixLength is >= 8 and <= 30
            && PrivateRanges.Any(range => range.Contains(address)) ? new WifiLink(address, prefixLength, networkHandle, ensureAccessAsync) : null;
        List<(string HostId, RemoteHostClient Client)> active;
        lock (_gate)
        {
            if (_disposed || _wifi == wifi) return;
            _wifi = wifi;
            if (_retriesPaused) return;
            active = [];
            foreach (var (hostId, link) in _links)
            {
                if (link.Client is { } client && !link.IsEphemeralTeam && (link.UsingLearnedLan || link.MeshEndpoint is not null))
                {
                    active.Add((hostId, client));
                }
            }
        }
        await Task.WhenAll(active.Select(item => ProbeOneAsync(item.HostId, item.Client, LanProbeLimit))).ConfigureAwait(false);
    }

    private static bool IsMesh(Uri? route) =>
        route is { Scheme: "ws", AbsolutePath: "/" or WebSocketTransport.Path, UserInfo: "", Query: "", Fragment: "" }
        && IPAddress.TryParse(route.Host, out var ip) && MeshRange.Contains(ip);

    private static Uri? CachedLanRoute(PairedPeer peer, WifiLink? wifi)
    {
        if (wifi is null || peer.Kind != DeviceKind.Desktop || peer.Via == PairedVia.Account
            || !IPAddress.TryParse(peer.LastLanIp, out var ip) || !wifi.Contains(ip))
        {
            return null;
        }
        var mesh = peer.Addresses.Select(ParseAddress).FirstOrDefault(IsMesh);
        return mesh is null ? null : new UriBuilder("ws", ip.ToString(), mesh.Port).Uri;
    }

    private async Task PreferLanAsync(string hostId, RemoteHostClient current)
    {
        if (_wifi is not { } wifi || !current.SupportsSystemMetrics || current.HostDescription.Kind != DeviceKind.Desktop
            || Hosts.Find(hostId) is not { Kind: DeviceKind.Desktop, Via: not PairedVia.Account })
        {
            return;
        }
        Link link;
        Uri mesh;
        lock (_gate)
        {
            if (_disposed || _retriesPaused || !_links.TryGetValue(hostId, out var active) || !ReferenceEquals(active.Client, current)
                || active.IsEphemeralTeam || active.MeshEndpoint is not { } endpoint || ReferenceEquals(active.ProbingWifi, wifi))
            {
                return;
            }
            link = active;
            mesh = endpoint;
            link.ProbingWifi = wifi;
        }
        try
        {
            using var query = new CancellationTokenSource(LanProbeLimit);
            var snapshot = await current.GetSystemMetricsAsync(new SystemMetricsRequestMessage
            {
                IncludeNetwork = true,
                IncludeCpu = false,
                IncludeMemory = false,
                IncludeDisk = false,
                IncludeProcesses = false,
            }, query.Token).ConfigureAwait(false);
            if (snapshot.Network is null) return;
            var candidates = snapshot.Network.Select(adapter => IPAddress.TryParse(adapter.Ipv4, out var ip) ? ip : null)
                .OfType<IPAddress>().Where(wifi.Contains).Distinct().Take(2).ToArray();
            if (candidates.Length == 0 || !ReferenceEquals(_wifi, wifi) || current.Completion.IsCompleted
                || !await wifi.CanUseAsync().ConfigureAwait(false))
            {
                return;
            }
            using var budget = new CancellationTokenSource(LanProbeLimit);
            foreach (var ip in candidates)
            {
                if (!ReferenceEquals(_wifi, wifi) || current.Completion.IsCompleted || budget.IsCancellationRequested) return;
                var route = new UriBuilder("ws", ip.ToString(), mesh.Port).Uri;
                RemoteHostClient next;
                try
                {
                    using var dial = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    dial.CancelAfter(LanDialLimit);
                    var identity = await _identity().ConfigureAwait(false);
                    var transport = await Dial(route, dial.Token).ConfigureAwait(false);
                    next = await RemoteHostClient.ConnectAsync(transport, identity, Description, PeerExpectation.Paired(current.Host),
                        _hello, cancellationToken: dial.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (IsRouteFailure(error))
                {
                    continue;
                }
                for (var attempt = 0; attempt < 10 && !current.CanChangeRoute && !budget.IsCancellationRequested; attempt++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                }
                if (!ReferenceEquals(_wifi, wifi) || !ReferenceEquals(ClientOf(hostId), current) || next.Completion.IsCompleted)
                {
                    await next.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                if (Adopt(hostId, link, next, replacing: current, wifi: wifi))
                {
                    await current.DisposeAsync().ConfigureAwait(false);
                }
                Hosts.Touch(hostId, verifiedLanIp: ip.ToString());
                return;
            }
        }
        catch (Exception error) when (IsRouteFailure(error))
        {
            return;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(link.ProbingWifi, wifi) && ReferenceEquals(link.Client, current)) link.ProbingWifi = null;
            }
        }
    }

    private static bool IsRouteFailure(Exception error) => error is IOException or SocketException or WebSocketException
        or HandshakeException or RemoteException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException
        or System.Text.Json.JsonException or TimeoutException;
}
