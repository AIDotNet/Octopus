using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Octopus.Remote.Relay;

// A pin belongs to one authenticated offer, not to a global TLS callback or a previously visited IP.
internal sealed class DesktopNodePins
{
    private readonly string _address;
    private readonly byte[][] _pins;
    private readonly TimeProvider _clock;
    private volatile bool _verified;
    private volatile bool _rejected;

    private DesktopNodePins(string address, byte[][] pins, TimeProvider clock)
    {
        _address = address;
        _pins = pins;
        _clock = clock;
    }

    public bool Verified => _verified && !_rejected;
    public bool Rejected => _rejected;

    public static DesktopNodePins? Parse(IPAddress address, string[]? pins, TimeProvider? clock = null)
    {
        if (pins is not { Length: 1 or 2 } || pins.Any(pin => pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit))
            || (pins.Length == 2 && string.Equals(pins[0], pins[1], StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        return new DesktopNodePins(address.ToString(), Array.ConvertAll(pins, Convert.FromHexString), clock ?? TimeProvider.System);
    }

    // A QUIC callback can finish after TCP has started. Share the immutable pins, never the verification result.
    public DesktopNodePins ForNewHandshake() => new(_address, _pins, _clock);

    public void Configure(SslClientAuthenticationOptions options)
    {
        // A resumed session must not skip pin verification after rotation, even on an unchanged endpoint.
        _verified = false;
        options.AllowTlsResume = false;
        options.RemoteCertificateValidationCallback = Validate;
    }

    private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        try
        {
            if (!_rejected && certificate is X509Certificate2 leaf && Matches(leaf, chain, errors))
            {
                _verified = true;
                return true;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            // A malformed or unsupported certificate cannot establish node identity. Retain the relay seat.
        }
        _rejected = true;
        return false;
    }

    private bool Matches(X509Certificate2 leaf, X509Chain? chain, SslPolicyErrors errors)
    {
        // Trust the exact SPKI instead of a public CA. No other certificate error is waived.
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
        if (chain is not null && chain.ChainStatus.Any(status =>
            (status.Status & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0))
        {
            return false;
        }
        var now = _clock.GetUtcNow();
        if (now < leaf.NotBefore.ToUniversalTime() || now >= leaf.NotAfter.ToUniversalTime()
            || !leaf.MatchesHostname(_address, allowWildcards: false, allowCommonName: false))
        {
            return false;
        }
        if (leaf.Extensions["2.5.29.19"] is not X509BasicConstraintsExtension { CertificateAuthority: false }
            || leaf.Extensions["2.5.29.15"] is not X509KeyUsageExtension usage || (usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0
            || leaf.Extensions["2.5.29.37"] is not X509EnhancedKeyUsageExtension purposes
            || !purposes.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1"))
        {
            return false;
        }
        var actual = SHA256.HashData(leaf.PublicKey.ExportSubjectPublicKeyInfo());
        return _pins.Any(expected => CryptographicOperations.FixedTimeEquals(expected, actual));
    }
}
