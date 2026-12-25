using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class DesktopNodePinsTests
{
    [Fact]
    public void PinIdentifiesTheKeyNotTheCertificateAndOnlyWithinTheOfferedWindow()
    {
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var old = Certificate(oldKey, IPAddress.Loopback);
        using var reissued = Certificate(oldKey, IPAddress.Loopback);
        using var next = Certificate(newKey, IPAddress.Loopback);
        var first = Pin(oldKey);
        var second = Pin(newKey);
        Assert.True(Verify(reissued, [first]));
        Assert.True(Verify(old, [first, second]));
        Assert.True(Verify(next, [first, second]));
        Assert.False(Verify(old, [second], SslPolicyErrors.None));
        Assert.True(Verify(next, [second]));
    }

    [Fact]
    public void Late_quic_validation_cannot_verify_the_tcp_handshake()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = Certificate(key, IPAddress.Loopback);
        var tcp = Assert.IsType<DesktopNodePins>(DesktopNodePins.Parse(IPAddress.Loopback, [Pin(key)]));
        var quic = tcp.ForNewHandshake();
        var first = new SslClientAuthenticationOptions();
        var second = new SslClientAuthenticationOptions();
        quic.Configure(first);
        tcp.Configure(second);
        var validate = Assert.IsType<RemoteCertificateValidationCallback>(first.RemoteCertificateValidationCallback);
        Assert.True(validate(first, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(quic.Verified);
        Assert.False(tcp.Verified);
    }

    [Fact]
    public void PinNeverOverridesWrongIpInvalidTimeOrInvalidUsage()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pin = Pin(key);
        using var valid = Certificate(key, IPAddress.Loopback);
        using var wrongIp = Certificate(key, IPAddress.IPv6Loopback);
        using var expired = Certificate(key, IPAddress.Loopback, -2);
        using var future = Certificate(key, IPAddress.Loopback, 2);
        using var clientOnly = Certificate(key, IPAddress.Loopback, clientOnly: true);
        Assert.False(Verify(valid, [pin], SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(Verify(valid, [pin], SslPolicyErrors.RemoteCertificateNotAvailable));
        Assert.False(Verify(wrongIp, [pin]));
        Assert.False(Verify(expired, [pin]));
        Assert.False(Verify(future, [pin]));
        Assert.False(Verify(clientOnly, [pin]));
    }

    [Fact]
    public void MissingInvalidAndOversizedPinSetsAreNotUsable()
    {
        var pin = new string('a', 64);
        Assert.Null(DesktopNodePins.Parse(IPAddress.Loopback, null));
        Assert.Null(DesktopNodePins.Parse(IPAddress.Loopback, []));
        Assert.Null(DesktopNodePins.Parse(IPAddress.Loopback, [pin, ""]));
        Assert.Null(DesktopNodePins.Parse(IPAddress.Loopback, [new string('x', 64)]));
        Assert.Null(DesktopNodePins.Parse(IPAddress.Loopback, [pin, pin.ToUpperInvariant()]));
        Assert.Null(DesktopNodePins.Parse(IPAddress.Loopback, [pin, new string('b', 64), new string('c', 64)]));
    }

    private static string Pin(ECDsa key) => Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    private static bool Verify(X509Certificate2 certificate, string[] pins, SslPolicyErrors errors = SslPolicyErrors.RemoteCertificateChainErrors)
    {
        var policy = Assert.IsType<DesktopNodePins>(DesktopNodePins.Parse(IPAddress.Loopback, pins));
        var options = new SslClientAuthenticationOptions();
        policy.Configure(options);
        Assert.False(options.AllowTlsResume);
        Assert.False(policy.Verified);
        var validate = Assert.IsType<RemoteCertificateValidationCallback>(options.RemoteCertificateValidationCallback);
        var verified = validate(options, certificate, null, errors);
        Assert.Equal(verified, policy.Verified);
        Assert.NotEqual(verified, policy.Rejected);
        return verified;
    }

    private static X509Certificate2 Certificate(ECDsa key, IPAddress address, int offsetDays = 0, bool clientOnly = false)
    {
        var request = new CertificateRequest("CN=Gateway", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(clientOnly ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, true));
        var now = DateTimeOffset.UtcNow.AddDays(offsetDays);
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
    }
}
