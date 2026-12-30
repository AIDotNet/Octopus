using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class ReverseAccessTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static async Task<(RemoteHostService Service, RemoteHostClient Client, DeviceIdentity ClientIdentity)> ConnectAsync(
        DeviceKind clientKind,
        bool advertise,
        CancellationToken cancellationToken)
    {
        var hostIdentity = DeviceIdentity.Create();
        var clientIdentity = DeviceIdentity.Create();
        var peerStore = new PairedPeerStore(null);
        peerStore.Add(clientIdentity.PublicKey, new DeviceDescription("Laptop", clientKind));

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.0-test",
            Capabilities = advertise ? [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityPeerReverse] : [RemoteMethods.CapabilityWorkspace],
        };

        var service = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Host", DeviceKind.Desktop),
            peerStore,
            new StubWorkspace(),
            hello);

        var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
        _ = service.ServeAsync(hostEnd);

        var client = await RemoteHostClient.ConnectAsync(
            clientEnd,
            clientIdentity,
            new DeviceDescription("Laptop", clientKind),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            hello,
            cancellationToken: cancellationToken).WaitAsync(Limit, cancellationToken);

        return (service, client, clientIdentity);
    }

    [Fact]
    public async Task Offer_reaches_the_host_with_the_connected_device_and_only_usable_addresses()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, identity) = await ConnectAsync(DeviceKind.Desktop, advertise: true, ct);
        await using var _ = service;
        await using var __ = client;
        DevicePublicKey? seenKey = null;
        DeviceDescription? seenDescription = null;
        IReadOnlyList<string>? seenAddresses = null;
        service.ReverseAccessOffered = (key, description, addresses) =>
        {
            (seenKey, seenDescription, seenAddresses) = (key, description, addresses);
            return true;
        };

        Assert.True(client.SupportsPeerReverse);
        var accepted = await client.OfferReverseAccessAsync(
            ["ws://192.168.1.5:47600", "ws://127.0.0.1:47600", "http://192.168.1.6:47600", "not an address"], ct);

        Assert.True(accepted);
        Assert.Equal(identity.PublicKey, seenKey);
        Assert.Equal(DeviceKind.Desktop, seenDescription?.Kind);
        Assert.Equal(["ws://192.168.1.5:47600"], seenAddresses);
    }

    [Fact]
    public async Task Offer_keeps_no_more_than_eight_addresses()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, _) = await ConnectAsync(DeviceKind.Desktop, advertise: true, ct);
        await using var _ = service;
        await using var __ = client;
        IReadOnlyList<string>? seen = null;
        service.ReverseAccessOffered = (_, _, addresses) =>
        {
            seen = addresses;
            return true;
        };

        await client.OfferReverseAccessAsync([.. Enumerable.Range(1, 20).Select(i => $"ws://10.0.0.{i}:47600")], ct);

        Assert.Equal(8, seen?.Count);
    }

    [Fact]
    public async Task Offer_is_refused_when_the_host_has_no_handler()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, _) = await ConnectAsync(DeviceKind.Desktop, advertise: true, ct);
        await using var _ = service;
        await using var __ = client;

        Assert.False(await client.OfferReverseAccessAsync(["ws://192.168.1.5:47600"], ct));
    }

    [Fact]
    public async Task Offer_from_a_phone_is_refused_without_reaching_the_handler()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, _) = await ConnectAsync(DeviceKind.Phone, advertise: true, ct);
        await using var _ = service;
        await using var __ = client;
        var called = false;
        service.ReverseAccessOffered = (_, _, _) => called = true;

        Assert.False(await client.OfferReverseAccessAsync(["ws://192.168.1.5:47600"], ct));
        Assert.False(called);
    }

    [Fact]
    public async Task Host_that_does_not_advertise_the_capability_is_reported_as_unsupported()
    {
        var ct = TestContext.Current.CancellationToken;
        var (service, client, _) = await ConnectAsync(DeviceKind.Desktop, advertise: false, ct);
        await using var _ = service;
        await using var __ = client;

        Assert.False(client.SupportsPeerReverse);
    }

    private sealed class StubWorkspace : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new() { Name = "Host", Os = "linux", AppVersion = "1.0.0-test", Home = "/srv" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }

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
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new Noop());
        public Task<IDisposable> WatchAsync(string folder, Action<IReadOnlyList<string>?> changedWithPaths) => Task.FromResult<IDisposable>(new Noop());

        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/srv");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }
}
