using System.Collections.Concurrent;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class CloudDesktopLaneTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DesktopHasItsOwnAuthenticatedConnectionAndRtt_AndClosingItKeepsTheBotOnline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud();
        var bot = await cloud.ConnectAsync(ct);
        await using (var desktop = await bot.AttachDesktopAsync(cancellationToken: ct).WaitAsync(Limit, ct))
        {
            Assert.True(desktop.IsDedicated);
            Assert.Equal("lane-2", desktop.SessionId);
            var bytes = new byte[3];
            await desktop.Input.ReadExactlyAsync(bytes, ct);
            Assert.Equal([2, 3, 4], bytes);
            await desktop.PingAsync(ct).WaitAsync(Limit, ct);
            Assert.NotNull(desktop.LastRtt);
            Assert.Null(bot.LastRtt);
        }
        await cloud.LaneEnded.Task.WaitAsync(Limit, ct);
        Assert.False(bot.Completion.IsCompleted);
        await bot.PingAsync(ct).WaitAsync(Limit, ct);
        Assert.Equal(2, cloud.Dials);
    }

    [Fact]
    public async Task ClosingTheParentClosesTheDesktopLaneEvenBeforeTheViewUnmounts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud();
        var bot = await cloud.ConnectAsync(ct);
        await using var desktop = await bot.AttachDesktopAsync(cancellationToken: ct).WaitAsync(Limit, ct);
        await cloud.DisconnectAsync().WaitAsync(Limit, ct);
        await cloud.LaneEnded.Task.WaitAsync(Limit, ct);
        Assert.True(desktop.IsDedicated);
    }

    [Fact]
    public async Task BusyRelayFallsBackToTheExistingConnectionBeforeSendingAttach()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud { Refusal = RelayFailure.Busy };
        var bot = await cloud.ConnectAsync(ct);
        await using var desktop = await bot.AttachDesktopAsync(cancellationToken: ct).WaitAsync(Limit, ct);
        Assert.False(desktop.IsDedicated);
        Assert.Equal("lane-1", desktop.SessionId);
        Assert.Equal(1, cloud.Attaches);
    }

    [Theory]
    [InlineData(RelayFailure.Unauthorized)]
    [InlineData(RelayFailure.OverQuota)]
    [InlineData(RelayFailure.Rejected)]
    public async Task AuthorizationOrQuotaErrorsNeverFallBack(RelayFailure refusal)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud { Refusal = refusal };
        var bot = await cloud.ConnectAsync(ct);
        var error = await Assert.ThrowsAsync<RelayException>(() => bot.AttachDesktopAsync(cancellationToken: ct));
        Assert.Equal(refusal, error.Failure);
        Assert.Equal(0, cloud.Attaches);
    }

    [Fact]
    public async Task FailedDesktopRequestIsNotReplayedAndReleasesTheLane()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud { DenyAttach = true };
        var bot = await cloud.ConnectAsync(ct);
        await Assert.ThrowsAsync<RemoteException>(() => bot.AttachDesktopAsync(cancellationToken: ct));
        await cloud.LaneEnded.Task.WaitAsync(Limit, ct);
        Assert.Equal(1, cloud.Attaches);
        Assert.False(bot.Completion.IsCompleted);
    }

    [Fact]
    public async Task DesktopStream_ReportsConnectionLost_WhenDedicatedLaneDrops()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud();
        var bot = await cloud.ConnectAsync(ct);
        await using var desktop = await bot.AttachDesktopAsync(cancellationToken: ct).WaitAsync(Limit, ct);
        var header = new byte[3];
        await desktop.Input.ReadExactlyAsync(header, ct).AsTask().WaitAsync(Limit, ct);

        await cloud.DropDesktopLaneAsync().WaitAsync(Limit, ct);

        var buf = new byte[1];
        Assert.Equal(0, await desktop.Input.ReadAsync(buf, ct).AsTask().WaitAsync(Limit, ct));
        Assert.Equal(DesktopStreamCloseKind.ConnectionLost, desktop.CloseKind);
        Assert.False(bot.Completion.IsCompleted);
    }

    [Fact]
    public async Task DesktopStream_ReportsRemoteStreamEnded_WhenHostSendsStreamEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud();
        var bot = await cloud.ConnectAsync(ct);
        await using var desktop = await bot.AttachDesktopAsync(cancellationToken: ct).WaitAsync(Limit, ct);
        var header = new byte[3];
        await desktop.Input.ReadExactlyAsync(header, ct).AsTask().WaitAsync(Limit, ct);

        await cloud.EndDesktopStreamAsync(ct).WaitAsync(Limit, ct);

        var buf = new byte[1];
        Assert.Equal(0, await desktop.Input.ReadAsync(buf, ct).AsTask().WaitAsync(Limit, ct));
        Assert.Equal(DesktopStreamCloseKind.RemoteStreamEnded, desktop.CloseKind);
    }

    [Fact]
    public async Task DesktopStream_ReportsLocal_WhenDisposedByClient()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud();
        var bot = await cloud.ConnectAsync(ct);
        var desktop = await bot.AttachDesktopAsync(cancellationToken: ct).WaitAsync(Limit, ct);
        await desktop.DisposeAsync();
        Assert.Equal(DesktopStreamCloseKind.Local, desktop.CloseKind);
    }

    [Fact]
    public async Task PreferDedicatedLaneFalse_AttachesDirectlyOnParentConnectionWithoutDialingLane()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cloud = new Cloud();
        var bot = await cloud.ConnectAsync(ct);
        await using var desktop = await bot.AttachDesktopAsync(preferDedicatedLane: false, cancellationToken: ct).WaitAsync(Limit, ct);
        Assert.False(desktop.IsDedicated);
        Assert.Equal("lane-1", desktop.SessionId);
        Assert.Equal(1, cloud.Dials);
        Assert.Equal(1, cloud.Attaches);
    }

    private sealed class Cloud : IRelayGate, IAsyncDisposable
    {
        private readonly DeviceIdentity _host = DeviceIdentity.Create();
        private readonly DeviceIdentity _device = DeviceIdentity.Create();
        private readonly ConcurrentBag<Task> _servers = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly RemoteHostConnections _connections;
        private RemoteConnection? _laneConnection;
        private uint _lastDesktopChannel;
        private int _dials;
        private int _attaches;

        public Cloud()
        {
            _connections = new RemoteHostConnections(() => Task.FromResult(_device), () => new PairedPeerStore(null),
                () => new DeviceDescription("Controller", DeviceKind.Desktop), new HelloMessage(), this)
            {
                Dial = DialAsync,
            };
        }

        public int Dials => Volatile.Read(ref _dials);
        public int Attaches => Volatile.Read(ref _attaches);
        public RelayFailure? Refusal { get; init; }
        public bool DenyAttach { get; init; }
        public TaskCompletionSource LaneEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> IsUsableAsync() => Task.FromResult(true);
        public Task<RelayEndpoint?> GetAsync(bool fresh = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteHostClient> ConnectAsync(CancellationToken ct) => _connections.ConnectCloudAsync(_host.Id, ct).WaitAsync(Limit, ct);
        public Task DisconnectAsync() => _connections.DisconnectAsync(_host.Id);

        public async Task DropDesktopLaneAsync()
        {
            if (Volatile.Read(ref _laneConnection) is { } conn)
            {
                await conn.DisposeAsync();
            }
        }

        public async Task EndDesktopStreamAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _laneConnection) is { } conn && _lastDesktopChannel != 0)
            {
                await conn.SendDataAsync(FrameType.StreamEnd, _lastDesktopChannel, new byte[] { 0 }.AsMemory(), ct);
            }
        }

        private Task<IMessageTransport> DialAsync(Uri address, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(RemoteHostConnections.RelayAddress(_host.Id), address);
            var number = Interlocked.Increment(ref _dials);
            if (number > 1 && Refusal is { } failure) throw new RelayException(failure, "Unavailable");
            var (device, host) = InMemoryTransport.CreatePair();
            _servers.Add(ServeAsync(host, number, _stop.Token));
            return Task.FromResult<IMessageTransport>(device);
        }

        private async Task ServeAsync(IMessageTransport transport, int number, CancellationToken ct)
        {
            // Current cloud hosts identify as Desktop and are distinguished by account pairing.
            var channel = await SecureChannel.AcceptAsync(transport, _host, new DeviceDescription("Cloud", DeviceKind.Desktop),
                new Door { Paired = { _device.PublicKey } }, ct);
            await using var connection = new RemoteConnection(channel);
            if (number > 1) Volatile.Write(ref _laneConnection, connection);
            RemoteHello.Answer(connection, new HelloMessage { HostInfo = new HostInfoMessage { Name = "Cloud" } });
            var json = RemoteJsonContext.Default;
            connection.Handle(RemoteMethods.AgentCatalog, json.AgentCatalogRequestMessage, json.AgentListMessage,
                (_, _) => Task.FromResult(new AgentListMessage()));
            connection.Handle(RemoteMethods.DesktopAttach, json.DesktopAttachMessage, json.DesktopAttachResultMessage, async (request, token) =>
            {
                Interlocked.Increment(ref _attaches);
                if (DenyAttach) throw new RemoteException(RemoteMethods.NotAllowed, "Not entitled");
                _lastDesktopChannel = request.Channel;
                await connection.SendDataAsync(FrameType.StreamData, request.Channel, new byte[] { (byte)number, 3, 4 }.AsMemory(), token);
                return new DesktopAttachResultMessage { SessionId = $"lane-{number}", Protocol = "odp2" };
            });
            connection.Handle(RemoteMethods.DesktopDetach, json.DesktopDetachMessage, json.Nothing, (_, _) => Task.FromResult(new Nothing()));
            connection.Start();
            try { await connection.Completion.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            if (number > 1) LaneEnded.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            _connections.Dispose();
            await _stop.CancelAsync();
            await Task.WhenAll(_servers).WaitAsync(Limit, TestContext.Current.CancellationToken);
            _stop.Dispose();
            _device.Dispose();
            _host.Dispose();
        }
    }
}
