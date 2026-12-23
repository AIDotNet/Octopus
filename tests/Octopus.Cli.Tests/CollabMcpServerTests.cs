using System.Net;
using System.Net.Sockets;
using System.Text;
using Octopus.App.Collab;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class CollabMcpServerTests
{
    [Fact]
    public async Task Accept_loop_survives_transient_socket_error_and_serves_next_client()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new CollabMcpServer();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var client = new TcpClient();
        using var peerListener = new TcpListener(IPAddress.Loopback, 0);
        peerListener.Start();
        var port = ((IPEndPoint)peerListener.LocalEndpoint).Port;

        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var serverSide = await peerListener.AcceptTcpClientAsync(ct);
        var attempts = 0;
        var handoff = 0;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ValueTask<TcpClient> AcceptAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                return ValueTask.FromException<TcpClient>(new SocketException((int)SocketError.ConnectionReset));
            }
            if (Interlocked.Exchange(ref handoff, 1) == 0)
            {
                accepted.TrySetResult();
                return ValueTask.FromResult(serverSide);
            }
            return new ValueTask<TcpClient>(WaitForCancellationAsync(token));
        }

        var loop = server.AcceptLoopAsync(AcceptAsync, stop.Token);
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var request = "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n"u8.ToArray();
        await client.GetStream().WriteAsync(request, ct);
        await client.GetStream().FlushAsync(ct);

        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[512];
        var read = await client.GetStream().ReadAsync(buffer, readCts.Token);
        var response = Encoding.ASCII.GetString(buffer, 0, read);
        Assert.StartsWith("HTTP/1.1 404 Not Found", response, StringComparison.Ordinal);

        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private static Task<TcpClient> WaitForCancellationAsync(CancellationToken token)
    {
        var completion = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = token.Register(() => completion.TrySetCanceled(token));
        return completion.Task;
    }
}
