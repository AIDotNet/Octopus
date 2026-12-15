using System.Net;
using System.Net.Sockets;
using Android.Content;
using Android.Net;
using Octopus.Mobile.Common;
using Octopus.Mobile.Remote;

namespace Octopus.Mobile.Android;

internal sealed class WifiNetworkObserver(MobileRemote remote, Func<Task<bool>> ensureAccessAsync) : ConnectivityManager.NetworkCallback
{
    private long? _networkHandle;

    public static void Register(Context application, MobileRemote remote, Func<Task<bool>> ensureAccessAsync)
    {
        if (application.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager) return;
        try
        {
            using var builder = new NetworkRequest.Builder();
            builder.AddTransportType(TransportType.Wifi);
            using var request = builder.Build();
            if (request is null) return;
            manager.RegisterNetworkCallback(request, new WifiNetworkObserver(remote, ensureAccessAsync));
            remote.SupportsLanRoaming = true;
        }
        catch (Java.Lang.RuntimeException error)
        {
            Diagnostics.MobileDiagnostics.Warn("NETWORK", $"Wi-Fi notifications unavailable: {error.GetType().Name}");
        }
    }

    public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
    {
        _networkHandle = network.NetworkHandle;
        foreach (var link in linkProperties.LinkAddresses ?? [])
        {
            if (IPAddress.TryParse(link.Address?.HostAddress, out var address)
                && IsPrivateIpv4(address)
                && link.PrefixLength is >= 8 and <= 30)
            {
                remote.SetWifiNetworkAsync(address, link.PrefixLength, network.NetworkHandle, ensureAccessAsync).SafeFireAndForget("NETWORK");
                return;
            }
        }
        remote.SetWifiNetworkAsync(null, 0).SafeFireAndForget("NETWORK");
    }

    private static bool IsPrivateIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4) return false;
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    public override void OnLost(Network network)
    {
        if (_networkHandle != network.NetworkHandle) return;
        _networkHandle = null;
        remote.SetWifiNetworkAsync(null, 0).SafeFireAndForget("NETWORK");
    }
}
