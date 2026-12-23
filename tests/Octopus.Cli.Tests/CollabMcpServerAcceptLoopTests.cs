using System.Net;
using System.Net.Sockets;
using Octopus.App.Collab;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class CollabMcpServerAcceptLoopTests
{
    [Fact]
    public async Task AcceptLoop_keeps_accepting_after_a_SocketException()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var calls = 0;
        var accepted = new List<TcpClient>();

        ValueTask<TcpClient> Accept(CancellationToken token)
        {
            return Interlocked.Increment(ref calls) switch
            {
                1 or 2 => ValueTask.FromException<TcpClient>(new SocketException((int)SocketError.ConnectionReset)),
                3 => ValueTask.FromResult(new TcpClient()),
                _ => ValueTask.FromCanceled<TcpClient>(new CancellationToken(true)),
            };
        }

        await CollabMcpServer.AcceptLoopAsync(
            Accept,
            client =>
            {
                accepted.Add(client);
                cts.Cancel();
            },
            cts.Token,
            TimeSpan.FromMilliseconds(1));

        Assert.Single(accepted);
        Assert.Equal(3, calls);
        accepted[0].Dispose();
    }

    [Fact]
    public async Task AcceptLoop_stops_when_cancelled_during_backoff()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;

        ValueTask<TcpClient> Accept(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            cts.CancelAfter(20);
            return ValueTask.FromException<TcpClient>(new SocketException((int)SocketError.ConnectionReset));
        }

        await CollabMcpServer.AcceptLoopAsync(Accept, _ => { }, cts.Token, TimeSpan.FromSeconds(30))
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AcceptLoop_ends_when_the_listener_is_disposed()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var loop = CollabMcpServer.AcceptLoopAsync(
            token => listener.AcceptTcpClientAsync(token),
            client => client.Dispose(),
            TestContext.Current.CancellationToken);

        listener.Dispose();

        await loop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
