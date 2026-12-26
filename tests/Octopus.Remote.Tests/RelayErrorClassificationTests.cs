using System.Net;
using System.Net.Sockets;
using System.Text;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class RelayErrorClassificationTests
{
    [Theory]
    [InlineData(502)]
    [InlineData(504)]
    public async Task OpenTunnelAsync_classifies_gateway_502_and_504_as_transient_unreachable(int statusCode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            var response = $"HTTP/1.1 {statusCode} Gateway Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        }, ct);

        var endpoint = new RelayEndpoint(new Uri($"http://127.0.0.1:{port}"), "test-token");
        var ex = await Assert.ThrowsAsync<RelayException>(() =>
            RelayDialer.ConnectAsync(endpoint, "host-device-1", ct));
        await serverTask;

        Assert.Equal(RelayFailure.Unreachable, ex.Failure);
        Assert.Contains(statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }
}
