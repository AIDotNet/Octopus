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
            if (IPAddress.TryParse(link.Address?.HostAddress, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
            {
                remote.SetWifiNetworkAsync(address, link.PrefixLength, network.NetworkHandle, ensureAccessAsync).SafeFireAndForget("NETWORK");
                return;
            }
        }
        remote.SetWifiNetworkAsync(null, 0).SafeFireAndForget("NETWORK");
    }

    public override void OnLost(Network network)
    {
        if (_networkHandle != network.NetworkHandle) return;
        _networkHandle = null;
        remote.SetWifiNetworkAsync(null, 0).SafeFireAndForget("NETWORK");
    }
}
