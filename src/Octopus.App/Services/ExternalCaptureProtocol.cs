using System.Buffers.Binary;
using System.Text.Json;
using Avalonia;
using SkiaSharp;

namespace Octopus.App.Services;

internal sealed record ExternalCapture(string Source, string Context, byte[] Png, bool WantsCardBounds);

internal static class ExternalCaptureProtocol
{
    internal const int MaxMetadataBytes = 2_000_000;
    internal const int MaxPngBytes = 40_000_000;
    private const int MaxPixels = 24_000_000;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static ReadOnlySpan<byte> PngEnd => [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];

    internal static async Task<ExternalCapture?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            var header = new byte[8];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            var metadataLength = BinaryPrimitives.ReadInt32BigEndian(header);
            var pngLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            if (metadataLength is < 1 or > MaxMetadataBytes || pngLength is < 20 or > MaxPngBytes) return null;

            var metadata = new byte[metadataLength];
            await stream.ReadExactlyAsync(metadata, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(metadata);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != 1
                || !root.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("context", out var context) || context.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var sourceText = source.GetString();
            var contextText = context.GetString();
            if (string.IsNullOrWhiteSpace(sourceText) || sourceText.Length > 256
                || string.IsNullOrWhiteSpace(contextText))
            {
                return null;
            }

            var wantsBounds = false;
            if (root.TryGetProperty("cardBounds", out var bounds))
            {
                if (bounds.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                wantsBounds = bounds.GetBoolean();
            }

            var png = new byte[pngLength];
            await stream.ReadExactlyAsync(png, cancellationToken).ConfigureAwait(false);
            return IsValidPng(png) ? new(sourceText, contextText, png, wantsBounds) : null;
        }
        catch (Exception error) when (error is EndOfStreamException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsValidPng(byte[] png)
    {
        if (!png.AsSpan().StartsWith(PngSignature) || !png.AsSpan().EndsWith(PngEnd)) return false;
        using var stream = new MemoryStream(png, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png) return false;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > MaxPixels) return false;

        var decodedInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var decoded = new SKBitmap(decodedInfo);
        return codec.GetPixels(decodedInfo, decoded.GetPixels()) == SKCodecResult.Success;
    }

    internal static byte[] Reply(bool accepted, Rect? bounds)
    {
        if (!accepted) return [0];
        if (bounds is not { Width: > 0, Height: > 0 } rect) return [1];

        var reply = new byte[33];
        reply[0] = 2;
        BinaryPrimitives.WriteDoubleBigEndian(reply.AsSpan(1), rect.X);
        BinaryPrimitives.WriteDoubleBigEndian(reply.AsSpan(9), rect.Y);
        BinaryPrimitives.WriteDoubleBigEndian(reply.AsSpan(17), rect.Width);
        BinaryPrimitives.WriteDoubleBigEndian(reply.AsSpan(25), rect.Height);
        return reply;
    }
}
