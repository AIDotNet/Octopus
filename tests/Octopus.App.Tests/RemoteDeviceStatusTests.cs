using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.App.Settings;
using Octopus.App.Settings.Remote;
using Octopus.App.Sidebar;
using Octopus.Platform;
using Octopus.Plugins.Security;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteDeviceStatusTests
{
    [Fact]
    public void DeviceEntry_StatusText_and_LocalizeSubtitle_distinguish_relay_lan_and_cloud()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage("zh-CN");

            var relayOnline = new AwDeviceEntry(
                "host-relay",
                "Office PC",
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay),
                AwDeviceKind.Remote,
                AwDeviceConnectionStatus.Online,
                IsThroughRelay: true);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusRelay), relayOnline.StatusText);
            Assert.NotEqual(AppLangResources.Get(AppLangResourceKind.DeviceStatusLan), relayOnline.StatusText);
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay),
                AwDeviceSwitcherView.LocalizeSubtitle(relayOnline));

            var lanOnline = new AwDeviceEntry(
                "host-lan",
                "Studio Mac",
                "ws://192.168.1.25:47600/",
                AwDeviceKind.Remote,
                AwDeviceConnectionStatus.Online,
                IsThroughRelay: false);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusLan), lanOnline.StatusText);
            Assert.Equal("ws://192.168.1.25:47600/", AwDeviceSwitcherView.LocalizeSubtitle(lanOnline));

            var cloudOnline = new AwDeviceEntry(
                "host-cloud",
                "Cloud Box",
                AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge),
                AwDeviceKind.Cloud,
                AwDeviceConnectionStatus.Online,
                IsThroughRelay: true);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStateRunning), cloudOnline.StatusText);
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge),
                AwDeviceSwitcherView.LocalizeSubtitle(cloudOnline));

            AppLangResources.TrySetLanguage("en-US");
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusRelay), relayOnline.StatusText);
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay),
                AwDeviceSwitcherView.LocalizeSubtitle(relayOnline));
            Assert.Equal(
                AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge),
                AwDeviceSwitcherView.LocalizeSubtitle(cloudOnline));
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
        }
    }

    [Fact]
    public void Desktop_roaming_uses_wired_and_wireless_prefixes_but_excludes_virtual_links()
    {
        var wifi = IPAddress.Parse("192.168.40.12");
        var wired = IPAddress.Parse("10.1.2.4");
        var networks = RemoteClientRuntime.SelectLanNetworks(
        [
            new(IPAddress.Parse("10.9.0.2"), "tun0", "Tunnel", NetworkInterfaceType.Tunnel, true, 8),
            new(IPAddress.Parse("172.17.0.1"), "docker0", "Bridge", NetworkInterfaceType.Ethernet, false, 16),
            new(IPAddress.Parse("10.2.0.1"), "en3", "Virtual adapter", NetworkInterfaceType.Ethernet, true, 8),
            new(wifi, "en0", "Wi-Fi", NetworkInterfaceType.Wireless80211, true, 22),
            new(wired, "en1", "Ethernet", NetworkInterfaceType.Ethernet, false, 24),
        ]);
        Assert.Equal([(wifi, 22), (wired, 24)], networks);
    }

    [Fact]
    public void Remote_hosts_page_changes_LAN_preference_per_desktop_and_excludes_cloud()
    {
        using var session = AwTestApp.Fresh();
        var identity = new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths));
        using var client = new RemoteClientRuntime(identity, session.Settings);
        using var first = DeviceIdentity.Create();
        using var second = DeviceIdentity.Create();
        using var cloud = DeviceIdentity.Create();
        var normal = client.Hosts.Add(first.PublicKey, new DeviceDescription("Home", DeviceKind.Desktop), ["ws://home.example.test:47600/"]);
        var password = client.Hosts.Add(second.PublicKey, new DeviceDescription("Work", DeviceKind.Desktop), via: PairedVia.Password);
        var account = client.Hosts.Add(cloud.PublicKey, new DeviceDescription("Cloud", DeviceKind.Desktop), via: PairedVia.Account);
        var page = new AwRemoteHostsPageView { Settings = session.Settings, RemoteClientRuntime = client };
        using var handle = session.MountNode(page, new Size(900, 720));

        Element? Toggle(PairedPeer peer)
        {
            var row = FindByAttr(handle.Root.RootElement, "data-host-id", peer.Id);
            Assert.NotNull(row);
            return FindByAttr(row, "data-slot", "remote-host-prefer-lan");
        }

        void ClickToggle(PairedPeer peer)
        {
            var toggle = Toggle(peer);
            Assert.NotNull(toggle);
            var rect = toggle.GetBoundingRect();
            Assert.True(rect.Width > 0 && rect.Height > 0);
            var point = new Point(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f);
            var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, point,
                PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
            var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, point,
                PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
            handle.Window.SendPointer(in down);
            handle.Window.SendPointer(in up);
            session.PumpFrames(2);
        }

        Assert.True(Assert.Single(page.Hosts, row => row.Id == normal.Id).PreferLan);
        Assert.False(Assert.Single(page.Hosts, row => row.Id == password.Id).PreferLan);
        Assert.Null(Toggle(account));
        ClickToggle(password);
        Assert.True(password.PreferLan);
        Assert.True(Assert.Single(page.Hosts, row => row.Id == password.Id).PreferLan);
        normal.LastLanAddress = "ws://192.168.42.5:47600/";
        ClickToggle(normal);
        Assert.False(normal.PreferLan);
        Assert.Null(normal.LastLanAddress);
        Assert.True(password.PreferLan);
        Assert.Null(account.PreferLan);
    }

    [Fact]
    public void RemoteHostBridge_and_settings_views_report_relay_vs_lan_connections_accurately()
    {
        var ct = TestContext.Current.CancellationToken;
        var previousLang = AppLangResources.CurrentLanguage;
        using var session = AwTestApp.Fresh();
        var remoteDir = Path.Combine(session.Paths.DataDirectory, "remote");
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(remoteDir);

        using var localHostIdentity = DeviceIdentity.Create();
        using var relayPeerIdentity = DeviceIdentity.Create();
        using var lanPeerIdentity = DeviceIdentity.Create();

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "2.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace],
        };

        var localPeers = new PairedPeerStore(Path.Combine(remoteDir, "local-devices.json"));
        var relayHostPeers = new PairedPeerStore(Path.Combine(remoteDir, "relay-host-devices.json"));
        var lanHostPeers = new PairedPeerStore(Path.Combine(remoteDir, "lan-host-devices.json"));

        var localHostService = new RemoteHostService(
            localHostIdentity,
            () => new DeviceDescription("Local-Mac", DeviceKind.Desktop),
            localPeers,
            new StubHostWorkspace("Local-Mac"),
            hello);
        var relayHostService = new RemoteHostService(
            relayPeerIdentity,
            () => new DeviceDescription("Relay-Desktop", DeviceKind.Desktop),
            relayHostPeers,
            new StubHostWorkspace("Relay-Desktop"),
            hello);
        var lanHostService = new RemoteHostService(
            lanPeerIdentity,
            () => new DeviceDescription("Lan-Desktop", DeviceKind.Desktop),
            lanHostPeers,
            new StubHostWorkspace("Lan-Desktop"),
            hello);

        relayHostService.OpenPairing(TimeSpan.FromMinutes(2));
        lanHostService.OpenPairing(TimeSpan.FromMinutes(2));

        var identityProvider = new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths));
        using var clientRuntime = new RemoteClientRuntime(identityProvider, session.Settings);
        using var bridge = new AwRemoteHostBridge(
            localHostService,
            "Local-Mac",
            clientRuntime: clientRuntime,
            dispatcher: session.PlatformServices.Dispatcher);

        var serveTasks = new List<Task>();
        clientRuntime.Dial = (address, _) =>
        {
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            var targetService = string.Equals(address.Scheme, RemoteHostConnections.RelayScheme, StringComparison.OrdinalIgnoreCase)
                ? relayHostService
                : lanHostService;
            serveTasks.Add(targetService.ServeAsync(hostTransport, cancellationToken: ct));
            return Task.FromResult<IMessageTransport>(clientTransport);
        };

        try
        {
            AppLangResources.TrySetLanguage("zh-CN");

            var relayLink = relayHostService.CreatePairingLink([RemoteHostConnections.RelayAddress(relayPeerIdentity.Id).ToString()])!.ToString();
            var lanAddress = "ws://192.168.1.25:47600/";
            var lanLink = lanHostService.CreatePairingLink([lanAddress])!.ToString();

            var relayPeer = WaitFor(clientRuntime.PairAsync(relayLink, null, ct), session, TimeSpan.FromSeconds(10), ct);
            var lanPeer = WaitFor(clientRuntime.PairAsync(lanLink, null, ct), session, TimeSpan.FromSeconds(10), ct);

            Assert.True(clientRuntime.IsThroughRelay(relayPeer.Id));
            Assert.False(clientRuntime.IsThroughRelay(lanPeer.Id));

            var entries = bridge.BuildDeviceEntries();
            var relayEntry = Assert.Single(entries, e => string.Equals(e.Id, relayPeer.Id, StringComparison.Ordinal));
            var lanEntry = Assert.Single(entries, e => string.Equals(e.Id, lanPeer.Id, StringComparison.Ordinal));

            Assert.True(relayEntry.IsThroughRelay);
            Assert.Equal(AwDeviceConnectionStatus.Online, relayEntry.Status);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusRelay), relayEntry.StatusText);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay), relayEntry.Subtitle);

            Assert.False(lanEntry.IsThroughRelay);
            Assert.Equal(AwDeviceConnectionStatus.Online, lanEntry.Status);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusLan), lanEntry.StatusText);
            Assert.Equal(lanAddress, lanEntry.Subtitle);

            var hostsPage = new AwRemoteHostsPageView
            {
                Settings = session.Settings,
                RemoteHostBridge = bridge,
                RemoteClientRuntime = clientRuntime,
            };
            using (session.MountNode(hostsPage, new Size(760, 520)))
            {
                var relayRow = Assert.Single(hostsPage.Hosts, h => string.Equals(h.Id, relayPeer.Id, StringComparison.Ordinal));
                var lanRow = Assert.Single(hostsPage.Hosts, h => string.Equals(h.Id, lanPeer.Id, StringComparison.Ordinal));
                Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay), relayRow.RouteSummary);
                Assert.Equal(lanAddress, lanRow.RouteSummary);
            }

            var settingsView = new AwSettingsView
            {
                Settings = session.Settings,
                RemoteHostBridge = bridge,
                RemoteClientRuntime = clientRuntime,
            };
            var relayDeviceOption = Assert.Single(
                settingsView.EffectiveDevices,
                d => string.Equals(d.Key, AwSettingsDeviceOption.RemoteKey(relayPeer.Id), StringComparison.Ordinal));
            var lanDeviceOption = Assert.Single(
                settingsView.EffectiveDevices,
                d => string.Equals(d.Key, AwSettingsDeviceOption.RemoteKey(lanPeer.Id), StringComparison.Ordinal));
            Assert.Equal("中继在线", relayDeviceOption.Subtitle);
            Assert.Equal("局域网直连", lanDeviceOption.Subtitle);

            WaitFor(clientRuntime.DisconnectAsync(relayPeer.Id), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(clientRuntime.DisconnectAsync(lanPeer.Id), session, TimeSpan.FromSeconds(5), ct);

            // A verified address learned on another network must replace the displayed route only while active.
            const string learned = "ws://192.168.42.25:47600/";
            clientRuntime.Hosts.Touch(lanPeer.Id, verifiedLanAddress: learned);
            clientRuntime.SetLanNetworks([(IPAddress.Parse("192.168.42.10"), 24)]);
            WaitFor(clientRuntime.ConnectAsync(lanPeer.Id), session, TimeSpan.FromSeconds(10), ct);
            var updated = new AwRemoteHostsPageView { RemoteClientRuntime = clientRuntime };
            using (session.MountNode(updated, new Size(760, 520)))
            {
                Assert.Equal(learned, Assert.Single(updated.Hosts, row => row.Id == lanPeer.Id).RouteSummary);
                Assert.Equal(learned, Assert.Single(bridge.BuildDeviceEntries(), e => e.Id == lanPeer.Id).Subtitle);
                Assert.Equal(lanAddress, Assert.Single(lanPeer.Addresses));
                WaitFor(clientRuntime.DisconnectAsync(lanPeer.Id), session, TimeSpan.FromSeconds(5), ct);
                session.PumpFrames(2);
                Assert.Equal(lanAddress, Assert.Single(updated.Hosts, row => row.Id == lanPeer.Id).RouteSummary);
            }
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
            WaitFor(lanHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(relayHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(localHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact]
    public void BuildDeviceEntries_says_the_relay_is_unreachable_until_the_link_is_back()
    {
        using var session = AwTestApp.Fresh();
        var ct = TestContext.Current.CancellationToken;
        using var hostIdentity = DeviceIdentity.Create();
        var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Cloud", DeviceKind.Desktop),
            new PairedPeerStore(null),
            new StubHostWorkspace("Cloud"),
            new HelloMessage
            {
                MinProtocol = RemoteProtocol.Version,
                MaxProtocol = RemoteProtocol.LatestVersion,
                AppVersion = "2.0.0-test",
                Capabilities = [RemoteMethods.CapabilityWorkspace],
            });
        hostService.OpenPairing(TimeSpan.FromMinutes(2));
        var identityProvider = new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths));
        using var clientRuntime = new RemoteClientRuntime(identityProvider, session.Settings);
        using var bridge = new AwRemoteHostBridge(hostService, "Local-Mac", clientRuntime: clientRuntime, dispatcher: session.PlatformServices.Dispatcher);
        var serveTasks = new List<Task>();
        Task<IMessageTransport> Serve()
        {
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            serveTasks.Add(hostService.ServeAsync(hostTransport, cancellationToken: ct));
            return Task.FromResult<IMessageTransport>(clientTransport);
        }

        clientRuntime.Dial = (_, _) => Serve();
        try
        {
            var link = hostService.CreatePairingLink(["ws://192.168.1.25:47600/"])!.ToString();
            var peer = WaitFor(clientRuntime.PairAsync(link, null, ct), session, TimeSpan.FromSeconds(10), ct);
            WaitFor(clientRuntime.DisconnectAsync(peer.Id), session, TimeSpan.FromSeconds(5), ct);

            clientRuntime.Dial = (_, _) => throw new RelayException(RelayFailure.Unreachable, "The relay cannot be reached.");
            Assert.Throws<IOException>(() => { _ = WaitFor(clientRuntime.ConnectAsync(peer.Id), session, TimeSpan.FromSeconds(10), ct); });
            var down = Assert.Single(bridge.BuildDeviceEntries(), e => e.Id == peer.Id);
            Assert.Equal(AwDeviceConnectionStatus.Connecting, down.Status);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusRelayUnreachable), down.StatusText);

            clientRuntime.Dial = (_, _) => Serve();
            WaitFor(clientRuntime.ReconnectAsync(peer.Id), session, TimeSpan.FromSeconds(10), ct);
            var up = Assert.Single(bridge.BuildDeviceEntries(), e => e.Id == peer.Id);
            Assert.Equal(AwDeviceConnectionStatus.Online, up.Status);
            Assert.False(up.IsRelayUnreachable);
        }
        finally
        {
            WaitFor(hostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
        }
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Cloud_DeviceEntry_StatusText_reflects_lifecycle_states_and_wake_stages(string lang)
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage(lang);

            var running = new AwDeviceEntry(
                "cloud-1",
                "HK Cloud",
                AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge),
                AwDeviceKind.Cloud,
                AwDeviceConnectionStatus.Online,
                IsThroughRelay: true,
                CloudState: "running");
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStateRunning), running.StatusText);

            var hibernated = new AwDeviceEntry(
                "cloud-1",
                "HK Cloud",
                AppLangResources.Get(AppLangResourceKind.DeviceCloudHibernated),
                AwDeviceKind.Cloud,
                AwDeviceConnectionStatus.Offline,
                IsThroughRelay: true,
                CloudState: "hibernated");
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStateHibernated), hibernated.StatusText);

            var startingOffline = hibernated with { CloudState = "starting" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceCloudStarting), startingOffline.StatusText);

            var startingConnecting = hibernated with { Status = AwDeviceConnectionStatus.Connecting, CloudState = "starting" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceCloudStarting), startingConnecting.StatusText);

            // Up, or not known yet: the connection is being made, the machine is not waking.
            var runningConnecting = startingConnecting with { CloudState = "running" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusConnecting), runningConnecting.StatusText);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusConnecting), (startingConnecting with { CloudState = null }).StatusText);

            // Without the relay the last known cloud state says nothing, whatever it was.
            foreach (var state in new[] { "running", "starting", null })
            {
                var unreachable = startingConnecting with { CloudState = state, CloudWakeStage = "waiting_host", IsRelayUnreachable = true };
                Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusRelayUnreachable), unreachable.StatusText);
            }

            var provisioningOffline = hibernated with { CloudState = "provisioning" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceCloudProvisioning), provisioningOffline.StatusText);

            var provisioningConnecting = hibernated with { Status = AwDeviceConnectionStatus.Connecting, CloudState = "provisioning" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceCloudProvisioning), provisioningConnecting.StatusText);

            var stoppingOffline = hibernated with { CloudState = "stopping" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceCloudStopping), stoppingOffline.StatusText);

            var stoppingConnecting = hibernated with { Status = AwDeviceConnectionStatus.Connecting, CloudState = "stopping" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceCloudStopping), stoppingConnecting.StatusText);

            var failed = hibernated with { CloudState = "failed" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStateFailed), failed.StatusText);

            var suspended = hibernated with { CloudState = "suspended" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStateSuspended), suspended.StatusText);

            var offlineUnknown = hibernated with { CloudState = null };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline), offlineUnknown.StatusText);

            var wakingScheduling = hibernated with
            {
                Status = AwDeviceConnectionStatus.Connecting,
                CloudState = "starting",
                CloudWakeStage = "scheduling",
            };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStageScheduling), wakingScheduling.StatusText);

            var wakingContainer = wakingScheduling with { CloudWakeStage = "starting_container" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStageStartingContainer), wakingContainer.StatusText);

            var wakingHost = wakingScheduling with { CloudWakeStage = "waiting_host" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStageWaitingHost), wakingHost.StatusText);

            var stoppingContainer = wakingScheduling with { CloudWakeStage = "stopping_container" };
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AccountCloudStageStoppingContainer), stoppingContainer.StatusText);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
        }
    }

    [Fact]
    public void RemoteHostBridge_BuildDeviceEntries_excludes_inbound_phone_peers_but_keeps_PairedDevices()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var remoteDir = Path.Combine(session.Paths.DataDirectory, "remote");
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(remoteDir);

        using var localHostIdentity = DeviceIdentity.Create();
        using var phoneIdentity = DeviceIdentity.Create();

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "2.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace],
        };

        var hostPeers = new PairedPeerStore(Path.Combine(remoteDir, "host-devices.json"));
        var phoneHosts = new PairedPeerStore(Path.Combine(remoteDir, "phone-hosts.json"));
        var hostService = new RemoteHostService(
            localHostIdentity,
            () => new DeviceDescription("Local-Mac", DeviceKind.Desktop),
            hostPeers,
            new StubHostWorkspace("Local-Mac"),
            hello);

        try
        {
            using var bridge = new AwRemoteHostBridge(
                hostService,
                "Local-Mac",
                dispatcher: session.PlatformServices.Dispatcher);
            using var pairingBridge = new AwDevicePairingBridge(bridge, session.PlatformServices.Dispatcher);

            var link = WaitFor(
                pairingBridge.OpenPairingSessionAsync(overrideAddresses: ["ws://127.0.0.1:49210"], cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(5),
                ct);
            Assert.NotNull(link);

            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            var serveTask = hostService.ServeAsync(hostTransport, cancellationToken: ct);

            var paired = WaitFor(
                AwDevicePairingBridge.PairWithUriAsync(
                    pairingBridge.PairingUri,
                    phoneIdentity,
                    new DeviceDescription("iPhone-16", DeviceKind.Phone),
                    (_, _) => Task.FromResult<IMessageTransport>(clientTransport),
                    clientHostStore: phoneHosts,
                    clientHello: hello,
                    cancellationToken: ct),
                session,
                TimeSpan.FromSeconds(10),
                ct);

            try
            {
                Assert.True(session.PumpUntil(() => bridge.PairedDevices.Count > 0));

                var pairedPhone = Assert.Single(
                    bridge.PairedDevices,
                    p => string.Equals(p.DeviceId, phoneIdentity.Id, StringComparison.Ordinal));
                Assert.False(pairedPhone.IsHostConnection);
                Assert.Equal(DeviceKind.Phone, pairedPhone.Kind);

                var entries = bridge.BuildDeviceEntries();
                Assert.Contains(entries, e => string.Equals(e.Id, "local", StringComparison.Ordinal));
                Assert.DoesNotContain(entries, e => string.Equals(e.Id, phoneIdentity.Id, StringComparison.Ordinal));
            }
            finally
            {
                WaitFor(paired.Client.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
                _ = serveTask;
            }
        }
        finally
        {
            WaitFor(hostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
        }
    }

    [Fact]
    public void DeviceSwitcherView_renders_AccountStatusRelayOff_for_off_and_AccountStatusOnline_for_online()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        using var session = AwTestApp.Fresh();

        try
        {
            AppLangResources.TrySetLanguage("zh-CN");

            var sidebarState = new AwSidebarState();
            sidebarState.SetDevices(
            [
                new AwDeviceEntry(
                    Id: "local",
                    Name: "Local-Mac",
                    Subtitle: AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal),
                    Kind: AwDeviceKind.Local,
                    Status: AwDeviceConnectionStatus.Online),
            ]);

            void AssertRelayPillText(string? relayState, AppLangResourceKind expectedResource)
            {
                var view = new AwDeviceSwitcherView
                {
                    State = sidebarState,
                    IsAccountSignedIn = true,
                    AccountDisplayName = "Alice",
                    AccountEmail = "alice@octoterm.si",
                    AccountRelayState = relayState,
                };
                using var handle = session.MountNode(view, new Size(380, 480));
                var pill = FindByAttr(handle.Root.RootElement, "data-slot", "device-popover-relay-pill");
                Assert.NotNull(pill);
                Assert.Equal(AppLangResources.Get(expectedResource), CollectText(pill).Trim());
            }

            AssertRelayPillText("off", AppLangResourceKind.AccountStatusRelayOff);
            AssertRelayPillText("relay_off", AppLangResourceKind.AccountStatusRelayOff);
            AssertRelayPillText("online", AppLangResourceKind.AccountStatusOnline);
            AssertRelayPillText("connecting", AppLangResourceKind.AccountStatusConnecting);
            AssertRelayPillText("offline", AppLangResourceKind.DeviceStatusOffline);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
        }
    }

    [Fact]
    public void DeviceSwitcher_shows_account_plan_wallet_and_single_compact_footer_row()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();
            var sidebarState = new AwSidebarState
            {
                IsDeviceSwitcherOpen = true,
            };
            sidebarState.SetDevices(
            [
                new AwDeviceEntry(
                    Id: "local",
                    Name: "Token的Mac",
                    Subtitle: AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal),
                    Kind: AwDeviceKind.Local,
                    Status: AwDeviceConnectionStatus.Online,
                    ProjectCount: 30),
            ]);

            var walletStub = new StubWalletService(
                isSignedIn: true,
                billing: new BillingSummaryInfo(
                    OwnerType: "user",
                    OwnerId: "u1",
                    EffectivePlanId: "pro",
                    EffectivePlanName: "Pro",
                    IsPaidPlan: true,
                    CreditsPerUsd: 1000,
                    RemainingCredits: 1200m,
                    TotalCredits: 2000m,
                    ReservedCredits: 0m,
                    PeriodStart: null,
                    PeriodEnd: null,
                    PeriodPlanUsageCredits: 800m,
                    PeriodOverageUsageCredits: 0m,
                    EffectiveAllowOverage: true,
                    AllowOverageOverride: null,
                    EffectiveDiscountRate: 1m,
                    DiscountExpiresAt: null,
                    Wallet: new BillingWalletSummaryInfo("USD", 12.50m, 10m, 2.50m, 0m, 5m, Bound: true)),
                status: new CoWorkIntegrationStatus(
                    Enabled: true,
                    Bound: true,
                    Status: "active",
                    CoWorkUserId: "cw1",
                    CoWorkEmail: "token@octoterm.si",
                    CoWorkDisplayName: "token",
                    SelectedTeamId: "t1",
                    SelectedTeamName: "Acme",
                    TeamRole: "owner",
                    Wallet: null,
                    GatewayBaseUrl: "https://octoterm.si",
                    BindUrl: null,
                    BoundAt: null,
                    Error: null));

            var walletOpened = false;
            var view = new AwDeviceSwitcherView
            {
                State = sidebarState,
                WalletService = walletStub,
                IsAccountSignedIn = true,
                AccountDisplayName = "token",
                AccountEmail = "239573049@qq.com",
                // Reject before network I/O so the fallback is deterministic.
                AccountAvatarUrl = "https://example.test/" + new string('a', RelayAccountInfo.MaxAvatarUrlLength),
                AccountRelayState = "online",
                OnOpenWallet = () => walletOpened = true,
            };

            using var handle = session.MountNode(view, new Size(360, 480));
            var root = handle.Root.RootElement;

            var avatar = FindByAttr(root, "data-slot", "account-avatar-view");
            Assert.NotNull(avatar);
            Assert.Equal("T", CollectText(avatar).Trim());

            var planPill = FindByAttr(root, "data-slot", "device-popover-plan-pill");
            Assert.NotNull(planPill);
            Assert.Equal("Pro", CollectText(planPill!).Trim());

            var accountRow = FindByAttr(root, "data-slot", "device-popover-account");
            Assert.NotNull(accountRow);
            Assert.Contains("239573049@qq.com · Acme", CollectText(accountRow!));

            var walletRow = FindByAttr(root, "data-slot", "device-popover-wallet");
            Assert.NotNull(walletRow);
            var walletValue = FindByAttr(walletRow!, "data-slot", "device-popover-wallet-value");
            Assert.NotNull(walletValue);
            Assert.Equal("1,200 Credits · $12.50", CollectText(walletValue!).Trim());

            var footer = FindByAttr(root, "data-slot", "device-popover-footer");
            Assert.NotNull(footer);
            Assert.NotNull(FindByAttr(footer!, "data-slot", "device-manage-remote-btn"));
            Assert.NotNull(FindByAttr(footer!, "data-slot", "device-manage-ssh-btn"));
            Assert.NotNull(FindByAttr(footer!, "data-slot", "device-popover-signout"));
            Assert.Null(FindByAttr(root, "data-slot", "device-popover-account-devices"));

            var walletRect = walletRow!.GetBoundingClientRect();
            var clickPoint = new Point(walletRect.X + (walletRect.Width / 2), walletRect.Y + (walletRect.Height / 2));
            handle.Root.Input.DispatchPointer(
                new RawPointerEvent(
                    RawPointerEventType.Down,
                    PointerType.Mouse,
                    0,
                    clickPoint,
                    PointerButtons.Left,
                    PointerButtons.Left,
                    KeyModifiers.None,
                    TimeSpan.Zero),
                walletRow);
            handle.Root.Input.DispatchPointer(
                new RawPointerEvent(
                    RawPointerEventType.Up,
                    PointerType.Mouse,
                    0,
                    clickPoint,
                    PointerButtons.Left,
                    PointerButtons.None,
                    KeyModifiers.None,
                    TimeSpan.FromMilliseconds(10)),
                walletRow);
            session.PumpFrames(1);

            Assert.True(walletOpened);
            Assert.False(sidebarState.IsDeviceSwitcherOpen);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
        }
    }

    [Fact]
    public void DeviceSwitcher_formats_wallet_summary_and_hides_wallet_when_signed_out()
    {
        var creditsOnly = new BillingSummaryInfo(
            OwnerType: "user",
            OwnerId: "u1",
            EffectivePlanId: "free",
            EffectivePlanName: "Free",
            IsPaidPlan: false,
            CreditsPerUsd: 1000,
            RemainingCredits: 500m,
            TotalCredits: 500m,
            ReservedCredits: 0m,
            PeriodStart: null,
            PeriodEnd: null,
            PeriodPlanUsageCredits: 0m,
            PeriodOverageUsageCredits: 0m,
            EffectiveAllowOverage: false,
            AllowOverageOverride: null,
            EffectiveDiscountRate: 1m,
            DiscountExpiresAt: null,
            Wallet: null);

        var coworkOnly = new CoWorkIntegrationStatus(
            Enabled: true,
            Bound: true,
            Status: "active",
            CoWorkUserId: "cw1",
            CoWorkEmail: null,
            CoWorkDisplayName: null,
            SelectedTeamId: null,
            SelectedTeamName: null,
            TeamRole: null,
            Wallet: new CoWorkWalletInfo("CNY", 88.50m, 88.50m, 0m, 0m, 0m),
            GatewayBaseUrl: "https://octoterm.si",
            BindUrl: null,
            BoundAt: null,
            Error: null);

        Assert.Equal("500 Credits", AwDeviceSwitcherView.FormatWalletSummary(creditsOnly, null));
        Assert.Equal("¥88.50", AwDeviceSwitcherView.FormatWalletSummary(null, coworkOnly));
        Assert.Equal("500 Credits · ¥88.50", AwDeviceSwitcherView.FormatWalletSummary(creditsOnly, coworkOnly));
        Assert.Null(AwDeviceSwitcherView.FormatWalletSummary(null, null));

        using var session = AwTestApp.Fresh();
        var sidebarState = new AwSidebarState();
        sidebarState.SetDevices(
        [
            new AwDeviceEntry("local", "Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
        ]);
        var view = new AwDeviceSwitcherView
        {
            State = sidebarState,
            IsAccountSignedIn = false,
        };
        using var handle = session.MountNode(view, new Size(360, 320));
        var root = handle.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "device-popover-signin"));
        Assert.Null(FindByAttr(root, "data-slot", "device-popover-wallet"));
        Assert.Null(FindByAttr(root, "data-slot", "device-popover-signout"));
        Assert.NotNull(FindByAttr(root, "data-slot", "device-manage-remote-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "device-manage-ssh-btn"));
    }

    [Fact]
    public void DeviceOrdering_OnlineFirst_orders_reachable_hosts_stably()
    {
        AwDeviceEntry Device(string id, AwDeviceKind kind, AwDeviceConnectionStatus status) =>
            new(id, id, string.Empty, kind, status);

        var ordered = AwDeviceOrdering.OnlineFirst(
            [
                Device("off-1", AwDeviceKind.Remote, AwDeviceConnectionStatus.Offline),
                Device("conn-1", AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
                Device("on-1", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online),
                Device("ssh-1", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady),
                Device("off-2", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Offline),
                Device("on-2", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online),
                Device("conn-2", AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
            ]).Select(static d => d.Id).ToList();

        Assert.Equal(["on-1", "ssh-1", "on-2", "conn-1", "conn-2", "off-1", "off-2"], ordered);
    }

    [Fact]
    public void DeviceSwitcher_lists_online_remote_hosts_before_connecting_and_offline()
    {
        using var session = AwTestApp.Fresh();
        var sidebarState = new AwSidebarState();
        sidebarState.SetDevices(
            [
                new AwDeviceEntry("local", "Local", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("surface", "Surface", "ws://192.168.1.2", AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
                new AwDeviceEntry("macbook", "MacBook", "ws://192.168.1.3", AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
                new AwDeviceEntry("mac-mini", "MacMini", "ws://192.168.1.4", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("old-pc", "Old PC", "ws://192.168.1.5", AwDeviceKind.Remote, AwDeviceConnectionStatus.Offline),
            ],
            activeDeviceId: "mac-mini");

        using var handle = session.MountNode(new AwDeviceSwitcherView { State = sidebarState }, new Size(380, 520));
        session.PumpFrames(2);

        Assert.Equal(
            ["local", "mac-mini", "surface", "macbook", "old-pc"],
            CollectAttrValues(handle.Root.RootElement, "data-device-row"));

        // When another host finishes connecting, it moves up into the online group without disturbing peers.
        sidebarState.SetDevices(
            [
                new AwDeviceEntry("local", "Local", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("surface", "Surface", "ws://192.168.1.2", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("macbook", "MacBook", "ws://192.168.1.3", AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
                new AwDeviceEntry("mac-mini", "MacMini", "ws://192.168.1.4", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("old-pc", "Old PC", "ws://192.168.1.5", AwDeviceKind.Remote, AwDeviceConnectionStatus.Offline),
            ],
            activeDeviceId: "mac-mini");
        session.PumpFrames(2);

        Assert.Equal(
            ["local", "surface", "mac-mini", "macbook", "old-pc"],
            CollectAttrValues(handle.Root.RootElement, "data-device-row"));
    }

    [Fact]
    public void NewProjectLocations_list_online_remote_hosts_right_after_local()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        try
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            runtime.SidebarState.SetDevices(
                [
                    new AwDeviceEntry("local", "Local", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                    new AwDeviceEntry("surface", "Surface", string.Empty, AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
                    new AwDeviceEntry("macbook", "MacBook", string.Empty, AwDeviceKind.Remote, AwDeviceConnectionStatus.Connecting),
                    new AwDeviceEntry("mac-mini", "MacMini", string.Empty, AwDeviceKind.Remote, AwDeviceConnectionStatus.Online),
                    new AwDeviceEntry("off-cloud", "Cloud", string.Empty, AwDeviceKind.Cloud, AwDeviceConnectionStatus.Offline),
                ],
                activeDeviceId: "mac-mini");

            var locations = runtime.BuildNewProjectLocations();
            Assert.Equal("local", locations[0].Value);
            Assert.Equal(
                ["local", "octopus:mac-mini", "octopus:surface", "octopus:macbook", "octopus:off-cloud"],
                locations.Select(static l => l.Value).ToList());

            var dialog = new AwNewProjectDialogView
            {
                Locations = locations,
                InitialLocation = "octopus:mac-mini",
            };
            using var handle = session.MountNode(dialog, new Size(640, 560));
            session.PumpFrames(2);

            Assert.Equal(
                locations.Select(static l => l.Value).ToList(),
                CollectAttrValues(handle.Root.RootElement, "data-dialog-location"));
            Assert.Equal("octopus:mac-mini", dialog.CurrentLocation);
            var selectedChip = FindByAttr(handle.Root.RootElement, "data-dialog-location", "octopus:mac-mini");
            Assert.NotNull(selectedChip);
            Assert.Equal("true", selectedChip!.GetAttribute("data-selected"));
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    private static List<string> CollectAttrValues(Element root, string name)
    {
        var values = new List<string>();
        CollectAttrValuesCore(root, name, values);
        return values;
    }

    private static void CollectAttrValuesCore(Element element, string name, List<string> values)
    {
        if (element.GetAttribute(name) is { Length: > 0 } value)
        {
            values.Add(value);
        }

        foreach (var child in element.ElementChildren)
        {
            CollectAttrValuesCore(child, name, values);
        }
    }

    private sealed class StubWalletService(
        bool isSignedIn,
        BillingSummaryInfo? billing,
        CoWorkIntegrationStatus? status) : ICoWorkWalletService
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public CoWorkIntegrationStatus? Status => status;
        public BillingSummaryInfo? BillingSummary => billing;
        public bool IsSignedIn => isSignedIn;
        public string? AccountId => isSignedIn ? "u1" : null;
        public bool IsBound => status is { Bound: true };
        public IReadOnlyList<CoWorkTeamInfo> Teams => [];
        public CoWorkRechargeOptionsInfo? CachedRechargeOptions => null;
        public string? GetBindPageUrl() => null;
        public Task<CoWorkIntegrationStatus?> RefreshStatusAsync(bool autoSyncProviders = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(status);
        public Task<(bool Succeeded, string? Error)> SelectTeamAsync(string teamId, CancellationToken cancellationToken = default) =>
            Task.FromResult((false, (string?)"not_supported"));
        public Task<CoWorkRechargeOptionsResult> GetRechargeOptionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CoWorkRechargeOptionsResult(false, null, "not_supported"));
        public Task<CoWorkRechargeCheckoutResult> CreateRechargeCheckoutAsync(decimal amount, string? currency = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CoWorkRechargeCheckoutResult(false, null, "not_supported"));
        public Task<CoWorkRechargeOrderResult> GetRechargeOrderAsync(string orderNo, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CoWorkRechargeOrderResult(false, null, "not_supported"));
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        if (root.Children.Count == 0)
        {
            return root.TextContent ?? string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var child in root.Children)
        {
            sb.Append(CollectText(child));
        }

        return sb.ToString();
    }

    private static T WaitFor<T>(Task<T> task, AwTestSession session, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        return task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Task task, AwTestSession session, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        task.GetAwaiter().GetResult();
    }

    private sealed class StubHostWorkspace(string name) : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new()
        {
            Name = name,
            Os = "macos",
            AppVersion = "2.0.0-test",
            Home = "/tmp/stub",
        };

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<ItemMessage>? ItemChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new NoopDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/tmp/stub");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
