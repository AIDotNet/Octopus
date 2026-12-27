using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class DesktopDirectTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task DirectRouteKeepsPayloadOffRelayAndRecoversBothUnacknowledgedTailsExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        var relayed = 0;
        relayA.Outgoing = relayB.Outgoing = bytes =>
        {
            if (bytes.Length != sizeof(long)) Interlocked.Increment(ref relayed);
            return bytes;
        };
        await using var a = new DesktopFailoverTransport(nodeA, relayA);
        await using var b = new DesktopFailoverTransport(nodeB, relayB);
        var image = RandomNumberGenerator.GetBytes(256 * 1024);
        await a.SendAsync(image, ct);
        await b.SendAsync(new byte[] { 1 }, ct);
        Assert.Equal(image, await b.ReceiveAsync(image.Length, ct));
        Assert.Equal([1], await a.ReceiveAsync(4, ct));
        Assert.Equal(0, Volatile.Read(ref relayed));
        Assert.True(a.IsDirect);
        Assert.True(b.IsDirect);

        // Both writes appeared to succeed, but the node died before forwarding them. No app-level retry.
        nodeA.Outgoing = nodeB.Outgoing = _ => null;
        await a.SendAsync(new byte[] { 2 }, ct);
        await b.SendAsync(new byte[] { 3 }, ct);
        await nodeA.DisposeAsync();
        Assert.Equal([2], await b.ReceiveAsync(4, ct).AsTask().WaitAsync(Limit, ct));
        Assert.Equal([3], await a.ReceiveAsync(4, ct).AsTask().WaitAsync(Limit, ct));
        Assert.False(a.IsDirect);
        Assert.False(b.IsDirect);
        Assert.Equal(2, Volatile.Read(ref relayed));
        await a.SendAsync(new byte[] { 4 }, ct);
        Assert.Equal([4], await b.ReceiveAsync(4, ct));
    }

    [Fact]
    public async Task RelayResumesBeforeTheOldNodeStreamFinishesClosing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        var draining = new SlowClose(nodeA);
        await using var a = new DesktopFailoverTransport(draining, relayA);
        await using var b = new DesktopFailoverTransport(nodeB, relayB);
        try
        {
            // The last input was lost on the node. It must precede new inputs even during a slow QUIC drain.
            nodeA.Outgoing = _ => null;
            await a.SendAsync(new byte[] { 1 }, ct);
            await nodeB.DisposeAsync();
            var read = a.ReceiveAsync(4, ct).AsTask();
            await draining.Started.Task.WaitAsync(Limit, ct);
            Assert.False(a.IsDirect);
            await a.SendAsync(new byte[] { 2 }, ct).AsTask().WaitAsync(Limit, ct);
            Assert.Equal([1], await b.ReceiveAsync(4, ct).AsTask().WaitAsync(Limit, ct));
            Assert.Equal([2], await b.ReceiveAsync(4, ct).AsTask().WaitAsync(Limit, ct));
            await b.SendAsync(new byte[] { 3 }, ct);
            Assert.Equal([3], await read.WaitAsync(Limit, ct));
        }
        finally { draining.Finish.TrySetResult(); }
    }

    [Fact]
    public async Task AKeyframeLargerThanTheReplayWindowBackpressuresWithoutAbandoningDirect()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Limit);
        var ct = timeout.Token;
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        await using var a = new DesktopFailoverTransport(nodeA, relayA);
        await using var b = new DesktopFailoverTransport(nodeB, relayB);
        var payload = new byte[1 << 20];
        for (var i = 0; i < 8; i++) await a.SendAsync(payload, ct);
        var pending = a.SendAsync(new byte[] { 42 }, ct).AsTask();
        Assert.False(pending.IsCompleted);
        for (var i = 0; i < 8; i++)
        {
            using var received = await b.ReceivePooledAsync(payload.Length, ct);
            Assert.Equal(payload.Length, received.Length);
        }
        await pending;
        Assert.Equal([42], await b.ReceiveAsync(4, ct));
        Assert.True(a.IsDirect);
        Assert.True(b.IsDirect);
    }

    [Fact]
    public async Task HalfOpenNodeTriggersBoundedFailoverWithoutAnyReadError()
    {
        var ct = TestContext.Current.CancellationToken;
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        var time = new TestTime();
        await using var a = new DesktopFailoverTransport(nodeA, relayA, time);
        await using var b = new DesktopFailoverTransport(nodeB, relayB);
        nodeA.Outgoing = _ => null;
        await a.SendAsync(new byte[] { 9 }, ct);
        time.Advance();
        Assert.Equal([9], await b.ReceiveAsync(4, ct).AsTask().WaitAsync(Limit, ct));
        Assert.False(a.IsDirect);
        Assert.False(b.IsDirect);
    }

    [Fact]
    public async Task StandbyRevocationImmediatelyClosesDirectSessionInsteadOfRerouting()
    {
        var ct = TestContext.Current.CancellationToken;
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        await using var a = new DesktopFailoverTransport(nodeA, relayA);
        await using var other = nodeB;
        var read = a.ReceiveAsync(32, ct).AsTask();
        await relayB.DisposeAsync();
        Assert.Null(await read.WaitAsync(Limit, ct));
        Assert.False(a.IsDirect);
        Assert.Null(await nodeB.ReceiveAsync(32, ct).AsTask().WaitAsync(Limit, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeNegotiationBindsToAuthenticatedChannelAndKeepsCountersOnFailover(bool nodeAvailable)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Limit);
        var ct = timeout.Token;
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        await using var ingress = new CloudDesktopIngress(IPAddress.Loopback, 0);
        var invitation = RandomNumberGenerator.GetBytes(32);
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        using var node = new TcpClient();
        await using var a = new CloudDesktopTransport(relayA, async token =>
        {
            if (!nodeAvailable) return null;
            await node.ConnectAsync(IPAddress.Loopback, ingress.Port, token);
            var stream = node.GetStream();
            await stream.WriteAsync(invitation, token);
            var reply = new byte[1];
            await stream.ReadExactlyAsync(reply, token);
            Assert.Equal(1, reply[0]);
            return new FramedStreamTransport(stream);
        });
        await using var b = new CloudDesktopTransport(relayB, ingress, Convert.ToHexStringLower(invitation));
        var description = new DeviceDescription("Test", DeviceKind.Desktop);
        var accepting = SecureChannel.AcceptAsync(b, host, description, new Door { Paired = { device.PublicKey } }, ct);
        await using var client = await SecureChannel.ConnectAsync(a, device, description,
            PeerExpectation.Paired(host.PublicKey), cancellationToken: ct);
        await using var server = await accepting;
        await Task.WhenAll(a.ActivateAsync(client, ct), b.ActivateAsync(server, ct));
        Assert.Equal(nodeAvailable, a.IsDirect);
        Assert.Equal(nodeAvailable, b.IsDirect);
        await client.SendAsync(new byte[] { 1, 2, 3 }, ct);
        Assert.Equal([1, 2, 3], await server.ReceiveAsync(ct));
        if (nodeAvailable)
        {
            using var replay = new TcpClient();
            await replay.ConnectAsync(IPAddress.Loopback, ingress.Port, ct);
            await replay.GetStream().WriteAsync(invitation, ct);
            Assert.Equal(0, await replay.GetStream().ReadAsync(new byte[1], ct));
            node.Close();
        }
        await server.SendAsync(new byte[] { 4, 5, 6 }, ct);
        Assert.Equal([4, 5, 6], await client.ReceiveAsync(ct));
        Assert.False(a.IsDirect);
        Assert.False(b.IsDirect);
    }

    [Fact]
    public async Task ReplayRefreshesDeadlinePerChunk_SoSlowRelayStillCompletesFailover()
    {
        var ct = TestContext.Current.CancellationToken;
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        var slowRelayA = new DelayedPayloadSendTransport(relayA, TimeSpan.FromMilliseconds(90));
        await using var a = new DesktopFailoverTransport(nodeA, slowRelayA, replayStepTimeout: TimeSpan.FromMilliseconds(220));
        await using var b = new DesktopFailoverTransport(nodeB, relayB);

        // Queue 4 unacknowledged records on the dropped direct path: total replay time (~360ms) exceeds the
        // per-step deadline (220ms), but each individual write completes well within it.
        nodeA.Outgoing = _ => null;
        for (byte i = 1; i <= 4; i++)
        {
            await a.SendAsync(new byte[] { i }, ct);
        }

        await nodeA.DisposeAsync();
        for (byte i = 1; i <= 4; i++)
        {
            var received = await b.ReceiveAsync(4, ct).AsTask().WaitAsync(Limit, ct);
            Assert.NotNull(received);
            Assert.Equal([i], received);
        }

        Assert.False(a.IsDirect);
        Assert.False(b.IsDirect);
    }

    [Fact]
    public async Task RemoteConnectionSendWatchdog_DoesNotKillConnectionDuringProgressingFailoverReplay()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        var (nodeA, nodeB) = InMemoryTransport.CreatePair();
        var (relayA, relayB) = InMemoryTransport.CreatePair();
        var slowRelayA = new DelayedPayloadSendTransport(relayA, TimeSpan.FromMilliseconds(90));
        await using var transportA = new DesktopFailoverTransport(nodeA, slowRelayA, replayStepTimeout: TimeSpan.FromMilliseconds(500));
        await using var transportB = new DesktopFailoverTransport(nodeB, relayB);

        var description = new DeviceDescription("Test", DeviceKind.Desktop);
        var acceptTask = SecureChannel.AcceptAsync(transportB, host, description, new Door { Paired = { device.PublicKey } }, ct);
        var clientChannel = await SecureChannel.ConnectAsync(
            transportA,
            device,
            description,
            PeerExpectation.Paired(host.PublicKey),
            cancellationToken: ct);
        var hostChannel = await acceptTask;

        await using var clientConn = new RemoteConnection(clientChannel)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            ReceiveIdleTimeout = TimeSpan.FromSeconds(10),
            SendTimeout = TimeSpan.FromMilliseconds(220),
        };
        await using var hostConn = new RemoteConnection(hostChannel)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            ReceiveIdleTimeout = TimeSpan.FromSeconds(10),
        };
        var receivedFrames = 0;
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hostConn.DataReceived = (_, _) =>
        {
            if (Interlocked.Increment(ref receivedFrames) >= 5)
            {
                allReceived.TrySetResult();
            }
        };
        clientConn.Start();
        hostConn.Start();

        // Queue 4 unacknowledged frames on direct, drop direct, then immediately send a 5th frame that waits
        // on replay (~360ms total > 220ms SendTimeout, while each replayed record takes only 90ms).
        nodeA.Outgoing = _ => null;
        for (byte i = 1; i <= 4; i++)
        {
            await clientConn.SendDataAsync(FrameType.StreamData, 1, new byte[] { i }, ct);
        }

        await nodeA.DisposeAsync();
        await clientConn.SendDataAsync(FrameType.StreamData, 1, new byte[] { 5 }, ct);
        await allReceived.Task.WaitAsync(Limit, ct);
        Assert.False(clientConn.Completion.IsCompleted);
        Assert.False(hostConn.Completion.IsCompleted);
    }

    [Fact]
    public async Task RemoteConnection_ReceiveLoopCancelsClosedBeforeSlowTransportDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        var (aRaw, bRaw) = InMemoryTransport.CreatePair();
        var slowClose = new SlowClose(aRaw);

        var description = new DeviceDescription("Test", DeviceKind.Desktop);
        var acceptTask = SecureChannel.AcceptAsync(bRaw, host, description, new Door { Paired = { device.PublicKey } }, ct);
        var clientChannel = await SecureChannel.ConnectAsync(
            slowClose,
            device,
            description,
            PeerExpectation.Paired(host.PublicKey),
            cancellationToken: ct);
        var hostChannel = await acceptTask;

        await using var clientConn = new RemoteConnection(clientChannel)
        {
            HeartbeatInterval = Timeout.InfiniteTimeSpan,
        };
        await using var hostConn = new RemoteConnection(hostChannel)
        {
            HeartbeatInterval = Timeout.InfiniteTimeSpan,
        };
        clientConn.Start();
        hostConn.Start();

        try
        {
            // Close the peer so clientConn.ReceiveLoopAsync exits and enters SlowClose.DisposeAsync().
            await hostConn.DisposeAsync();
            await slowClose.Started.Task.WaitAsync(Limit, ct);

            // While channel disposal is still running, clientConn must already be completed and reject sends
            // with "The connection was closed." instead of racing against a disposed SecureChannel ("The channel is closed.").
            Assert.True(clientConn.Completion.IsCompleted);
            var ex = await Assert.ThrowsAsync<IOException>(async () =>
                await clientConn.SendDataAsync(FrameType.StreamData, 1, new byte[] { 1 }, ct));
            Assert.Equal("The connection was closed.", ex.Message);
        }
        finally
        {
            slowClose.Finish.TrySetResult();
        }
    }

    private sealed class DelayedPayloadSendTransport(IMessageTransport inner, TimeSpan delay) : IMessageTransport
    {
        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            if (message.Length != sizeof(long))
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            await inner.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(maxLength, cancellationToken);

        public ValueTask<RentedBuffer> ReceivePooledAsync(int maxLength, CancellationToken cancellationToken = default) =>
            inner.ReceivePooledAsync(maxLength, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class SlowClose(IMessageTransport inner) : IMessageTransport
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
            inner.SendAsync(message, cancellationToken);

        public ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(maxLength, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            Started.TrySetResult();
            await Finish.Task;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        private long _now;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance() => Interlocked.Add(ref _now, 4 * TimestampFrequency);
    }
}
