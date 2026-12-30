using System.Numerics;
using System.Security.Cryptography;

namespace Octopus.Agents.Providers;

/// <summary>
/// Minimal RFC 8032 Ed25519 signer with RFC 8410 SPKI DER public-key export.
/// Used by <see cref="CodexBrowserAccessHost"/> so Codex's <c>browser-service</c> can authenticate host responses
/// with <c>crypto.verify(null, payload, spkiPubKey, signature)</c> without extra native or NuGet dependencies.
/// </summary>
internal sealed class Ed25519Signer
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly BigInteger D = ModP(-121665 * ModInverse(121666));
    private static readonly BigInteger TwoD = ModP(2 * D);
    private static readonly BigInteger Bx = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly BigInteger By = ModP(4 * ModInverse(5));
    private static readonly ExtendedPoint BasePoint = new(Bx, By, BigInteger.One, ModP(Bx * By));
    private static readonly ExtendedPoint IdentityPoint = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);

    // ASN.1 SubjectPublicKeyInfo header for OID 1.3.101.112 (id-Ed25519) + 32-byte BIT STRING.
    private static readonly byte[] SpkiPrefix =
    [
        0x30, 0x2A,
        0x30, 0x05,
        0x06, 0x03, 0x2B, 0x65, 0x70,
        0x03, 0x21, 0x00,
    ];

    private readonly BigInteger _scalar;
    private readonly byte[] _prefix;
    private readonly byte[] _publicKey;
    private readonly byte[] _spkiDer;

    private Ed25519Signer(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32)
        {
            throw new ArgumentException("Ed25519 seed must be exactly 32 bytes.", nameof(seed));
        }

        Span<byte> digest = stackalloc byte[64];
        SHA512.HashData(seed, digest);

        // RFC 8032 §5.1.5 scalar clamping.
        digest[0] &= 248;
        digest[31] &= 127;
        digest[31] |= 64;

        _scalar = new BigInteger(digest[..32], isUnsigned: true, isBigEndian: false);
        _prefix = digest[32..64].ToArray();
        _publicKey = EncodePoint(ScalarMult(BasePoint, _scalar));

        _spkiDer = new byte[SpkiPrefix.Length + _publicKey.Length];
        SpkiPrefix.CopyTo(_spkiDer, 0);
        _publicKey.CopyTo(_spkiDer, SpkiPrefix.Length);
    }

    public static Ed25519Signer Create()
    {
        Span<byte> seed = stackalloc byte[32];
        RandomNumberGenerator.Fill(seed);
        return new Ed25519Signer(seed);
    }

    public static Ed25519Signer FromSeed(ReadOnlySpan<byte> seed) => new(seed);

    public byte[] PublicKey => [.. _publicKey];

    public byte[] ExportSubjectPublicKeyInfo() => [.. _spkiDer];

    public string ExportSubjectPublicKeyInfoBase64() => Convert.ToBase64String(_spkiDer);

    public byte[] Sign(ReadOnlySpan<byte> message)
    {
        // RFC 8032 §5.1.6: r = SHA-512(prefix || M) mod L
        var rInput = new byte[_prefix.Length + message.Length];
        _prefix.CopyTo(rInput, 0);
        message.CopyTo(rInput.AsSpan(_prefix.Length));

        Span<byte> rDigest = stackalloc byte[64];
        SHA512.HashData(rInput, rDigest);
        var r = ModL(new BigInteger(rDigest, isUnsigned: true, isBigEndian: false));

        var rEncoded = EncodePoint(ScalarMult(BasePoint, r));

        // k = SHA-512(R || A || M) mod L
        var kInput = new byte[rEncoded.Length + _publicKey.Length + message.Length];
        rEncoded.CopyTo(kInput, 0);
        _publicKey.CopyTo(kInput, rEncoded.Length);
        message.CopyTo(kInput.AsSpan(rEncoded.Length + _publicKey.Length));

        Span<byte> kDigest = stackalloc byte[64];
        SHA512.HashData(kInput, kDigest);
        var k = ModL(new BigInteger(kDigest, isUnsigned: true, isBigEndian: false));

        var s = ModL(r + (k * _scalar));

        var signature = new byte[64];
        rEncoded.CopyTo(signature, 0);
        WriteLittleEndian32(s, signature.AsSpan(32, 32));
        return signature;
    }

    private readonly record struct ExtendedPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    private static ExtendedPoint Add(ExtendedPoint p1, ExtendedPoint p2)
    {
        // Complete twisted Edwards addition (a = -1, RFC 8032 §5.1.4).
        var a = ModP((p1.Y - p1.X) * (p2.Y - p2.X));
        var b = ModP((p1.Y + p1.X) * (p2.Y + p2.X));
        var c = ModP(TwoD * p1.T * p2.T);
        var d = ModP(2 * p1.Z * p2.Z);
        var e = ModP(b - a);
        var f = ModP(d - c);
        var g = ModP(d + c);
        var h = ModP(b + a);
        return new ExtendedPoint(ModP(e * f), ModP(g * h), ModP(f * g), ModP(e * h));
    }

    private static ExtendedPoint ScalarMult(ExtendedPoint point, BigInteger scalar)
    {
        var acc = IdentityPoint;
        var cur = point;
        var s = scalar;
        while (s > BigInteger.Zero)
        {
            if (!s.IsEven)
            {
                acc = Add(acc, cur);
            }

            cur = Add(cur, cur);
            s >>= 1;
        }

        return acc;
    }

    private static byte[] EncodePoint(ExtendedPoint point)
    {
        var zInv = ModInverse(point.Z);
        var x = ModP(point.X * zInv);
        var y = ModP(point.Y * zInv);

        var encoded = new byte[32];
        WriteLittleEndian32(y, encoded);
        if (!x.IsEven)
        {
            encoded[31] |= 0x80;
        }

        return encoded;
    }

    private static void WriteLittleEndian32(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        if (!value.TryWriteBytes(destination, out _, isUnsigned: true, isBigEndian: false))
        {
            throw new InvalidOperationException("Value exceeds 32-byte Ed25519 encoding width.");
        }
    }

    private static BigInteger ModInverse(BigInteger value) => BigInteger.ModPow(ModP(value), P - 2, P);

    private static BigInteger ModP(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ModL(BigInteger value)
    {
        var r = value % L;
        return r.Sign < 0 ? r + L : r;
    }
}
