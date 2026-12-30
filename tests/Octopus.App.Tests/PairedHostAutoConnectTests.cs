using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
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
        // Repeated startup/follow calls must not spawn duplicate dials.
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

    [Fact]
    public async Task Offline_paired_host_recovers_populates_shared_bots_resyncs_on_reconnect_and_cleans_up_on_unpair()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        using var remoteHostIdentity = DeviceIdentity.Create();
        var workspace = new BotHostWorkspace(
            "Studio",
            [
                new BotMessage
                {
                    Id = "bot-studio-1",
                    Name = "Studio Reviewer",
                    Slug = "studio-reviewer",
                    AgentId = "claude",
                    Color = "#22c55e",
                    HomeChatId = "chat-studio-1",
                    Chats = [new BotChatMessage { Id = "chat-studio-1", BotId = "bot-studio-1", Kind = "home", Title = "Home", IsOpen = true }],
                },
            ]);
        RemoteHostService? hostService = null;
        var serveTasks = new ConcurrentBag<Task>();

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var workbench = AwAppHost.Get<AwWorkbenchRuntime>();
            await workbench.InitializeAsync(ct);
            var clientRuntime = AwAppHost.Get<RemoteClientRuntime>();
            var localIdentity = await AwAppHost.Get<RemoteIdentityProvider>().GetAsync();
            var hostPeers = new PairedPeerStore(null);
            hostPeers.Add(localIdentity.PublicKey, new DeviceDescription("Local", DeviceKind.Desktop), []);
            hostService = new RemoteHostService(
                remoteHostIdentity,
                () => new DeviceDescription("Studio", DeviceKind.Desktop),
                hostPeers,
                workspace,
                BotHostHello());

            var attempts = 0;
            clientRuntime.Dial = (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    return Task.FromException<IMessageTransport>(new IOException("Offline at startup"));
                }

                var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
                serveTasks.Add(hostService.ServeAsync(hostTransport, cancellationToken: ct));
                return Task.FromResult<IMessageTransport>(clientTransport);
            };

            clientRuntime.Hosts.Add(remoteHostIdentity.PublicKey, new DeviceDescription("Studio", DeviceKind.Desktop), ["ws://192.0.2.10:47600/"]);
            var botBridge = Assert.IsType<AwBotRuntimeBridge>(workbench.BotBridge);

            // Start desktop connections while staying on the local device (never switching to the remote host).
            await clientRuntime.StartDesktopConnectionsAsync(monitor: null);

            await WaitUntilAsync(
                () => clientRuntime.StateOf(remoteHostIdentity.Id) == RemoteHostState.Connected
                    && botBridge.Bots.Any(b => string.Equals(b.Id, "bot-studio-1", StringComparison.Ordinal)),
                "An offline paired host must connect on retry and automatically populate shared Bots while staying on Local.",
                ct);

            Assert.Equal(2, Volatile.Read(ref attempts));
            Assert.Equal("local", workbench.SidebarState.ActiveDeviceId);

            // Manual disconnect stops retries and FollowPairedHosts respects hold-off.
            await clientRuntime.DisconnectAsync(remoteHostIdentity.Id);
            clientRuntime.FollowPairedHosts();
            Assert.Equal(RemoteHostState.Disconnected, clientRuntime.StateOf(remoteHostIdentity.Id));
            Assert.True(clientRuntime.IsHeldOff(remoteHostIdentity.Id));
            Assert.Null(clientRuntime.ClientOf(remoteHostIdentity.Id));

            // While disconnected, the remote host adds a second Bot; reconnecting must re-sync it automatically.
            workspace.Bots.Add(new BotMessage
            {
                Id = "bot-studio-2",
                Name = "Studio Ops",
                Slug = "studio-ops",
                AgentId = "claude",
                Color = "#0284c7",
                HomeChatId = "chat-studio-2",
                Chats = [new BotChatMessage { Id = "chat-studio-2", BotId = "bot-studio-2", Kind = "home", Title = "Home", IsOpen = true }],
            });

            await clientRuntime.ConnectAsync(remoteHostIdentity.Id).WaitAsync(TimeSpan.FromSeconds(10), ct);
            await WaitUntilAsync(
                () => botBridge.Bots.Any(b => string.Equals(b.Id, "bot-studio-2", StringComparison.Ordinal)),
                "Reconnecting a paired host must re-sync newly added shared Bots.",
                ct);

            // Unpairing the host must clean up its cached shared Bots.
            await clientRuntime.RemoveHostAsync(remoteHostIdentity.Id);
            await WaitUntilAsync(
                () => botBridge.Bots.All(b => !string.Equals(b.Id, "bot-studio-1", StringComparison.Ordinal)
                    && !string.Equals(b.Id, "bot-studio-2", StringComparison.Ordinal)),
                "Unpairing a host must remove its cached shared Bots.",
                ct);
        }
        finally
        {
            if (hostService is not null)
            {
                await hostService.DisposeAsync();
            }

            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    [Fact]
    public async Task Newly_paired_host_reconnects_automatically_after_connection_loss()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var client = new RemoteClientRuntime(new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths)), session.Settings);
        using var hostIdentity = DeviceIdentity.Create();
        var workspace = new BotHostWorkspace("NewHost", []);
        var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("NewHost", DeviceKind.Desktop),
            new PairedPeerStore(null),
            workspace,
            BotHostHello());

        var dials = 0;
        var serveTasks = new ConcurrentBag<Task>();
        client.Dial = (_, _) =>
        {
            Interlocked.Increment(ref dials);
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            serveTasks.Add(hostService.ServeAsync(hostTransport, cancellationToken: ct));
            return Task.FromResult<IMessageTransport>(clientTransport);
        };

        try
        {
            await client.StartDesktopConnectionsAsync(monitor: null);
            hostService.OpenPairing(TimeSpan.FromMinutes(1));
            var link = hostService.CreatePairingLink(["ws://192.0.2.11:47600/"])!;

            await client.PairAsync(link.ToString(), null, ct);
            var first = client.ClientOf(hostIdentity.Id);
            Assert.NotNull(first);
            Assert.Equal(1, Volatile.Read(ref dials));

            await first!.DisposeAsync();

            await WaitUntilAsync(
                () => client.ClientOf(hostIdentity.Id) is { } next && !ReferenceEquals(next, first),
                "A newly paired desktop host must reconnect automatically after its connection drops.",
                ct);
            Assert.True(Volatile.Read(ref dials) >= 2);
        }
        finally
        {
            await client.DisconnectAllAsync();
            await hostService.DisposeAsync();
        }
    }

    private static HelloMessage BotHostHello() => new()
    {
        Protocol = RemoteProtocol.Version,
        MinProtocol = RemoteProtocol.Version,
        MaxProtocol = RemoteProtocol.LatestVersion,
        AppVersion = "2.0.1-test",
        Capabilities =
        [
            RemoteMethods.CapabilityWorkspace,
            RemoteMethods.CapabilityFiles,
            RemoteMethods.CapabilityAcpGui,
            RemoteMethods.CapabilityBots,
        ],
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
            {
                Assert.Fail(message);
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    private sealed class NoAutoStartService : IAutoStartService
    {
        public bool IsSupported => false;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => true;
    }

    private sealed class BotHostWorkspace(string name, List<BotMessage> bots) : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new() { Name = name };
        public List<BotMessage> Bots { get; } = bots;

        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

        public Task<IReadOnlyList<BotMessage>> ListBotsAsync() => Task.FromResult<IReadOnlyList<BotMessage>>([.. Bots]);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>(
            [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, IsDefault = true, DefaultSurface = ItemSurfaces.Gui }]);
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path) => throw new NotSupportedException();
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();
    }
}
