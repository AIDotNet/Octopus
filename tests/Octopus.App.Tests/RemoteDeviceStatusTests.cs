using System.Text;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Settings;
using Octopus.App.Settings.Remote;
using Octopus.App.Sidebar;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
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
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
            WaitFor(lanHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(relayHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(localHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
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
