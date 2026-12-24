using System.Collections.Concurrent;
using Octopus.App.Bots.Remote;
using Octopus.App.Remote;
using Octopus.Platform;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The desktop connects to its paired computers by itself after it starts (#493).</summary>
public sealed class PairedHostAutoConnectTests
{
    [Fact]
    public async Task Starting_dials_paired_computers_until_they_answer_but_not_cloud_or_disconnected_hosts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var client = new RemoteClientRuntime(new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths)), session.Settings);
        using var desktopKey = DeviceIdentity.Create();
        using var disconnectedKey = DeviceIdentity.Create();
        using var cloudKey = DeviceIdentity.Create();
        var desktop = client.Hosts.Add(desktopKey.PublicKey, new DeviceDescription("Desktop", DeviceKind.Desktop), ["ws://192.0.2.10:47600/"]);
        var disconnected = client.Hosts.Add(disconnectedKey.PublicKey, new DeviceDescription("Left", DeviceKind.Desktop), ["ws://192.0.2.20:47600/"]);
        var cloud = client.Hosts.Add(cloudKey.PublicKey, new DeviceDescription("Cloud", DeviceKind.Desktop), ["ws://192.0.2.30:47600/"], PairedVia.Account);
        var dialed = new ConcurrentQueue<string>();
        using var retried = new SemaphoreSlim(0);
        client.Dial = (address, _) =>
        {
            dialed.Enqueue(address.Host);
            if (dialed.Count(static h => h == "192.0.2.10") == 2) retried.Release();
            return Task.FromException<IMessageTransport>(new IOException("Offline"));
        };
        await client.DisconnectAsync(disconnected.Id);

        await client.StartDesktopConnectionsAsync(monitor: null);

        Assert.True(await retried.WaitAsync(TimeSpan.FromSeconds(15), ct), "A computer that is off at startup must be tried again.");
        Assert.DoesNotContain("192.0.2.20", dialed);
        Assert.DoesNotContain("192.0.2.30", dialed);

        // Discovery follows the same rule (#489).
        var hosts = new RemoteClientCrossHostBotTransport(client).ListPairedHosts().ToDictionary(static h => h.HostId);
        Assert.True(hosts[desktop.Id].CanConnect);
        Assert.False(hosts[disconnected.Id].CanConnect);
        Assert.False(hosts[cloud.Id].CanConnect);

        await client.DisconnectAllAsync();
    }
}
