using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Relay;

internal sealed class DesktopOffer
{
    public string? Endpoint { get; set; }
    public string? Ticket { get; set; }
    public string[]? SpkiSha256 { get; set; }
}

/// <summary>Both peers authenticate over the ordinary tunnel before enabling the independent desktop route.</summary>
public sealed class CloudDesktopTransport : IMessageTransport, ISendProgressTransport
{
    private readonly IMessageTransport _relay;
    private readonly Func<CancellationToken, Task<IMessageTransport?>>? _connect;
    private readonly CloudDesktopIngress? _ingress;
    private readonly string? _invitation;
    private IMessageTransport _active;
    private readonly Lock _gate = new();
    private bool _disposed;

    internal CloudDesktopTransport(IMessageTransport relay, Func<CancellationToken, Task<IMessageTransport?>> connect)
    {
        _relay = _active = relay;
        _connect = connect;
    }

    internal CloudDesktopTransport(IMessageTransport relay, CloudDesktopIngress? ingress, string invitation)
    {
        _relay = _active = relay;
        if (ingress?.Reserve(invitation) == true) (_ingress, _invitation) = (ingress, invitation);
    }

    public bool IsDirect => _active is DesktopFailoverTransport { IsDirect: true };
    public long LastSendProgressTick => _active is ISendProgressTransport progress ? progress.LastSendProgressTick : 0;

    // The selection itself is encrypted. Host and device must agree before either writes the first protocol hello.
    public async Task ActivateAsync(SecureChannel channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        IMessageTransport? candidate = null;
        try
        {
            bool selected;
            if (_connect is not null)
            {
                candidate = await _connect(cancellationToken).ConfigureAwait(false);
                await channel.SendAsync(new byte[] { candidate is null ? (byte)0 : (byte)1 }, cancellationToken).ConfigureAwait(false);
                selected = await ReadSelectionAsync(channel, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var requested = await ReadSelectionAsync(channel, cancellationToken).ConfigureAwait(false);
                if (_invitation is not null) candidate = _ingress?.Claim(_invitation);
                selected = requested && candidate is not null;
                await channel.SendAsync(new byte[] { selected ? (byte)1 : (byte)0 }, cancellationToken).ConfigureAwait(false);
            }
            if (selected)
            {
                if (candidate is null) throw new RelayException(RelayFailure.Protocol, "Unexpected desktop selection.");
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _active = new DesktopFailoverTransport(candidate, _relay);
                    candidate = null;
                }
            }
        }
        finally
        {
            if (candidate is not null) await candidate.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadSelectionAsync(SecureChannel channel, CancellationToken cancellationToken) =>
        await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false) switch
        {
            [1] => true,
            [0] => false,
            null => throw new IOException("The desktop tunnel closed during route selection."),
            _ => throw new RelayException(RelayFailure.Protocol, "Invalid desktop selection."),
        };

    internal static async Task<IMessageTransport?> DialNodeAsync(DesktopOffer offer, string tunnel, CancellationToken cancellationToken)
    {
        // An offer contains only a single-use capability. Never send the user's relay credentials to a node.
        if (offer.Ticket is not { Length: 64 } ticket || !ticket.All(char.IsAsciiHexDigit)
            || !Uri.TryCreate(offer.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps
            || endpoint.UserInfo != "" || endpoint.PathAndQuery != "/" || endpoint.Fragment != "" || endpoint.Port <= 0)
        {
            return null;
        }

        DesktopNodePins? pins = null;
        if (IPAddress.TryParse(endpoint.IdnHost, out var address))
        {
            pins = DesktopNodePins.Parse(address, offer.SpkiSha256);
            if (pins is null) return null;
        }
        else if (offer.SpkiSha256 is not null)
        {
            // A managed IP offer cannot be redirected to a DNS/PKI connection.
            return null;
        }

        if (RelaySockets.IsQuicAvailable)
        {
            var uri = new UriBuilder("quic", endpoint.IdnHost, endpoint.Port).Uri;
            try
            {
                var quicPins = pins?.ForNewHandshake();
                var quic = await RelaySockets.TryConnectQuicTunnelAsync(uri, tunnel, "desktop", ticket, quicPins, cancellationToken)
                    .ConfigureAwait(false);
                if (quic is not null) return quic;
                if (quicPins?.Rejected == true) return null;
            }
            catch (RelayException ex) when (ex.Failure == RelayFailure.Unreachable)
            {
                // Redemption may already have consumed this ticket. Keep the authenticated relay seat.
                return null;
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
        var socket = new TcpClient { NoDelay = true };
        SslStream? stream = null;
        var transferred = false;
        try
        {
            await socket.ConnectAsync(endpoint.IdnHost, endpoint.Port, timeout.Token).ConfigureAwait(false);
            stream = new SslStream(socket.GetStream());
            var options = new SslClientAuthenticationOptions { TargetHost = endpoint.IdnHost, ApplicationProtocols = [RelaySockets.QuicRelayAlpn] };
            if (pins is null) RelayHttp.ConfigureQuic(options);
            else pins.Configure(options);
            await stream.AuthenticateAsClientAsync(options, timeout.Token).ConfigureAwait(false);
            if (pins is { Verified: false } || stream.NegotiatedApplicationProtocol != RelaySockets.QuicRelayAlpn) return null;
            var reply = await RelaySockets.JoinStreamAsync(stream, tunnel, "desktop", ticket, timeout.Token).ConfigureAwait(false);
            if (reply is not { Ok: true })
            {
                if (reply?.Error is "unauthorized" or "forbidden") throw new RelayException(RelayFailure.Rejected, "Desktop route refused.");
                return null;
            }
            transferred = true;
            return new FramedStreamTransport(stream, owner: socket);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SocketException or AuthenticationException
            or (IOException and not RelayException) or OperationCanceledException or JsonException or PlatformNotSupportedException)
        {
            return null;
        }
        finally
        {
            if (!transferred)
            {
                if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
                socket.Dispose();
            }
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
        _active.SendAsync(message, cancellationToken);
    public ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default) =>
        _active.ReceiveAsync(maxLength, cancellationToken);
    public ValueTask<RentedBuffer> ReceivePooledAsync(int maxLength, CancellationToken cancellationToken = default) =>
        _active.ReceivePooledAsync(maxLength, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (_invitation is not null && _ingress?.Claim(_invitation) is { } unused) await unused.DisposeAsync().ConfigureAwait(false);
        await _active.DisposeAsync().ConfigureAwait(false);
    }
}
