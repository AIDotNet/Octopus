using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;

namespace Octopus.Mobile.Common.Ui;

/// <summary>Decodes, scales and re-encodes pictures off the UI thread.</summary>
public static class MobileImages
{
    /// <summary>A phone camera takes up to 50 megapixels; more than this is not worth the memory it needs decoded.</summary>
    public const long MaxDecodePixels = 64L * 1024 * 1024;

    /// <summary>
    /// Decodes a picture and scales it down so that its longer side is at most <paramref name="maxSide"/> pixels.
    /// Throws <see cref="InvalidDataException"/> or <see cref="NotSupportedException"/> for a picture it cannot read.
    /// </summary>
    public static Bitmap Decode(byte[] data, int maxSide = int.MaxValue, long maxPixels = MaxDecodePixels)
    {
        var bitmap = ImageDecoder.Decode(data, maxPixels);
        var side = Math.Max(bitmap.Width, bitmap.Height);
        if (side <= maxSide) return bitmap;
        using (bitmap)
        {
            var scale = (double)maxSide / side;
            return Downscale(
                bitmap,
                Math.Max(1, (int)Math.Round(bitmap.Width * scale)),
                Math.Max(1, (int)Math.Round(bitmap.Height * scale)));
        }
    }

    /// <summary>Area-averages <paramref name="source"/> to a smaller size, which keeps small text in screenshots readable.</summary>
    public static Bitmap Downscale(Bitmap source, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, source.Width);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, source.Height);
        var result = new Bitmap(new PixelSize(width, height), source.Format);
        var horizontal = Spans(source.Width, width);
        var vertical = Spans(source.Height, height);
        var line = new float[width * 4];
        for (var y = 0; y < height; y++)
        {
            Array.Clear(line);
            var (top, bottom) = vertical[y];
            for (var sy = (int)top; sy < bottom; sy++)
            {
                var rowWeight = (float)(Math.Min(sy + 1, bottom) - Math.Max(sy, top));
                if (rowWeight <= 0) continue;
                ReadOnlySpan<byte> row = source.GetRow(Math.Min(sy, source.Height - 1));
                for (var x = 0; x < width; x++)
                {
                    var (left, right) = horizontal[x];
                    for (var sx = (int)left; sx < right; sx++)
                    {
                        var weight = rowWeight * (float)(Math.Min(sx + 1, right) - Math.Max(sx, left));
                        var at = Math.Min(sx, source.Width - 1) * 4;
                        line[x * 4] += row[at] * weight;
                        line[x * 4 + 1] += row[at + 1] * weight;
                        line[x * 4 + 2] += row[at + 2] * weight;
                        line[x * 4 + 3] += row[at + 3] * weight;
                    }
                }
            }
            var area = (float)((double)source.Width / width * ((double)source.Height / height));
            var target = result.GetRow(y);
            for (var i = 0; i < line.Length; i++) target[i] = (byte)Math.Clamp(line[i] / area + 0.5f, 0f, 255f);
        }
        GC.KeepAlive(source);
        return result;
    }

    /// <summary>Puts a picture on white (a JPEG has no transparency) and encodes it.</summary>
    public static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        var pixels = new byte[bitmap.Width * bitmap.Height * 4];
        var swap = bitmap.Format == PixelFormat.Bgra8888;
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.GetRow(y);
            var target = pixels.AsSpan(y * bitmap.Width * 4, row.Length);
            for (var i = 0; i < row.Length; i += 4)
            {
                // The channels are premultiplied, so white only fills in what alpha leaves open.
                var rest = 255 - row[i + 3];
                target[i] = (byte)Math.Min(255, row[swap ? i + 2 : i] + rest);
                target[i + 1] = (byte)Math.Min(255, row[i + 1] + rest);
                target[i + 2] = (byte)Math.Min(255, row[swap ? i : i + 2] + rest);
                target[i + 3] = 255;
            }
        }
        GC.KeepAlive(bitmap);
        return JpegEncoder.Encode(pixels, bitmap.Width, bitmap.Height, quality);
    }

    private static (double From, double To)[] Spans(int source, int target)
    {
        var step = (double)source / target;
        var spans = new (double, double)[target];
        for (var i = 0; i < target; i++) spans[i] = (i * step, Math.Min(source, (i + 1) * step));
        return spans;
    }
}
