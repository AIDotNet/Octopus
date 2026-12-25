using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.AgentGui;

/// <summary>
/// A small copy of an attachment image. The renderer shrinks a bitmap on the CPU the first time it draws it, which for a
/// screenshot shown at 60 px means walking millions of pixels during a frame; here that happens on the decoding thread.
/// </summary>
internal sealed class AwAttachmentThumbnailSource(string path, ImageSource full) : ImageSource
{
    /// <summary>The 60 px card at 3x scale, with a little to spare.</summary>
    internal const int MinSide = 192;

    public override object Key { get; } = $"thumbnail:{full.Key}";

    public override bool PreferAsync => full.PreferAsync;

    protected override ImageContent Load(ImageLoadContext context)
    {
        var content = ImageContent.Decode(File.ReadAllBytes(path), context);
        if (content.Animation is not null || content.Bitmap is not { } bitmap)
        {
            return content;
        }

        var factor = Math.Min(bitmap.Width, bitmap.Height) / MinSide;
        if (factor < 2)
        {
            return content;
        }

        using (bitmap)
        {
            return ImageContent.FromBitmap(Shrink(bitmap, factor), takeOwnership: true);
        }
    }

    /// <summary>Averages blocks of <paramref name="factor"/> x <paramref name="factor"/> pixels.</summary>
    internal static Bitmap Shrink(Bitmap source, int factor)
    {
        var width = source.Width / factor;
        var height = source.Height / factor;
        var result = new Bitmap(new PixelSize(width, height), source.Format);
        var sums = new int[width * 4];
        var area = factor * factor;
        for (var y = 0; y < height; y++)
        {
            Array.Clear(sums);
            for (var sy = y * factor; sy < (y + 1) * factor; sy++)
            {
                ReadOnlySpan<byte> row = source.GetRow(sy);
                var at = 0;
                for (var x = 0; x < sums.Length; x += 4)
                {
                    for (var i = 0; i < factor; i++, at += 4)
                    {
                        sums[x] += row[at];
                        sums[x + 1] += row[at + 1];
                        sums[x + 2] += row[at + 2];
                        sums[x + 3] += row[at + 3];
                    }
                }
            }

            var target = result.GetRow(y);
            for (var i = 0; i < sums.Length; i++)
            {
                target[i] = (byte)((sums[i] + (area / 2)) / area);
            }
        }

        return result;
    }
}
