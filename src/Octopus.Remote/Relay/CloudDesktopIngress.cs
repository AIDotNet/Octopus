using System.Net;
using System.Net.Sockets;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Relay;

/// <summary>Container-private ingress, never a standalone remote listener. Only an existing relay seat can claim a socket.</summary>
public sealed class CloudDesktopIngress : IAsyncDisposable
{
    public const int DefaultPort = 47602;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TcpClient?> _waiting = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private bool _disposed;

    public CloudDesktopIngress(IPAddress address, int port = DefaultPort)
    {
        var listener = new TcpListener(address, port);
        listener.Start(32);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _loop = AcceptAsync(listener, _stop.Token);
    }

    public int Port { get; }

    internal bool Reserve(string invitation)
    {
        lock (_gate)
        {
            return !_disposed && _waiting.Count < 64 && invitation.Length == 64 && invitation.All(char.IsAsciiHexDigit)
                && _waiting.TryAdd(invitation, null);
        }
    }

    internal IMessageTransport? Claim(string invitation)
    {
        lock (_gate)
        {
            if (!_waiting.Remove(invitation, out var socket) || socket is null) return null;
            return new FramedStreamTransport(socket.GetStream(), owner: socket);
        }
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var owned = listener;
        var pending = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                pending.RemoveAll(static task => task.IsCompleted);
                if (pending.Count >= 32) socket.Dispose();
                else pending.Add(AdmitAsync(socket, cancellationToken));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(pending).ConfigureAwait(false); }
    }

    private async Task AdmitAsync(TcpClient socket, CancellationToken cancellationToken)
    {
        var admitted = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            socket.NoDelay = true;
            var stream = socket.GetStream();
            var key = new byte[32];
            await stream.ReadExactlyAsync(key, timeout.Token).ConfigureAwait(false);
            var invitation = Convert.ToHexStringLower(key);
            lock (_gate)
            {
                if (!_waiting.TryGetValue(invitation, out var current) || current is not null) return;
                _waiting[invitation] = socket;
                admitted = true;
            }
            // The gateway cannot report success before this socket is visible to the authenticated host.
            await stream.WriteAsync(new byte[] { 1 }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // An incomplete invitation never starts a remote session. The seat releases any unclaimed socket.
        }
        finally
        {
            if (!admitted) socket.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var socket in _waiting.Values) socket?.Dispose();
            _waiting.Clear();
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stop.Dispose();
    }
}
