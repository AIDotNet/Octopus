using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Octopus.Core.Fleet;

/// <summary>Fills polygons into a bitmap and writes it as PNG, so an agent can look at what it made on any computer.</summary>
public sealed class FleetRaster
{
    private const int SubRows = 4;

    private readonly float[] _pixels;
    private readonly float[] _coverage;

    public FleetRaster(int width, int height, FleetRgba background)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        _pixels = new float[width * height * 3];
        _coverage = new float[width];
        for (var i = 0; i < _pixels.Length; i += 3)
        {
            (_pixels[i], _pixels[i + 1], _pixels[i + 2]) = (background.R, background.G, background.B);
        }
    }

    public int Width { get; }

    public int Height { get; }

    public (byte R, byte G, byte B) this[int x, int y]
    {
        get
        {
            var i = ((y * Width) + x) * 3;
            return ((byte)MathF.Round(_pixels[i]), (byte)MathF.Round(_pixels[i + 1]), (byte)MathF.Round(_pixels[i + 2]));
        }
    }

    /// <summary>Draws the fills moved by <paramref name="offset"/> and then enlarged.</summary>
    public void Draw(IReadOnlyList<FleetFill> fills, Vector2 offset, float scale, double opacity = 1)
    {
        ArgumentNullException.ThrowIfNull(fills);
        foreach (var fill in fills)
        {
            Fill(fill, offset, scale, (float)(fill.Color.A / 255.0 * opacity));
        }
    }

    public void Draw(FleetImage image, Vector2 corner, Vector2 size, double opacity = 1)
    {
        ArgumentNullException.ThrowIfNull(image);
        for (var y = Math.Max(0, (int)corner.Y); y < Math.Min(Height, corner.Y + size.Y); y++)
        {
            for (var x = Math.Max(0, (int)corner.X); x < Math.Min(Width, corner.X + size.X); x++)
            {
                var u = Math.Clamp((int)((x + .5f - corner.X) / size.X * image.Width), 0, image.Width - 1);
                var v = Math.Clamp((int)((y + .5f - corner.Y) / size.Y * image.Height), 0, image.Height - 1);
                var from = image.Pixels.AsSpan(((v * image.Width) + u) * 4, 4);
                var amount = (float)(from[3] / 255.0 * opacity);
                var i = ((y * Width) + x) * 3;
                for (var channel = 0; channel < 3; channel++) _pixels[i + channel] += (from[channel] - _pixels[i + channel]) * amount;
            }
        }
    }

    private void Fill(FleetFill fill, Vector2 offset, float scale, float alpha)
    {
        var edges = new List<(Vector2 Top, Vector2 Bottom, int Winding)>();
        float upper = Height, lower = 0;
        foreach (var contour in fill.Contours)
        {
            for (var i = 0; i < contour.Length; i++)
            {
                var a = (contour[i] + offset) * scale;
                var b = (contour[(i + 1) % contour.Length] + offset) * scale;
                if (a.Y == b.Y)
                {
                    continue;
                }

                edges.Add(a.Y < b.Y ? (a, b, 1) : (b, a, -1));
                upper = MathF.Min(upper, MathF.Min(a.Y, b.Y));
                lower = MathF.Max(lower, MathF.Max(a.Y, b.Y));
            }
        }

        var crossings = new List<(float X, int Winding)>();
        for (var y = Math.Max(0, (int)upper); y < Math.Min(Height, (int)MathF.Ceiling(lower)); y++)
        {
            Array.Clear(_coverage);
            for (var sub = 0; sub < SubRows; sub++)
            {
                var at = y + ((sub + .5f) / SubRows);
                crossings.Clear();
                foreach (var (top, bottom, winding) in edges)
                {
                    if (at >= top.Y && at < bottom.Y)
                    {
                        crossings.Add((top.X + ((at - top.Y) / (bottom.Y - top.Y) * (bottom.X - top.X)), winding));
                    }
                }

                crossings.Sort(static (a, b) => a.X.CompareTo(b.X));
                var inside = 0;
                for (var i = 0; i + 1 < crossings.Count; i++)
                {
                    inside += crossings[i].Winding;
                    if (inside != 0) Cover(crossings[i].X, crossings[i + 1].X);
                }
            }

            for (var x = 0; x < Width; x++)
            {
                if (_coverage[x] <= 0)
                {
                    continue;
                }

                var amount = MathF.Min(1, _coverage[x]) * alpha;
                var i = ((y * Width) + x) * 3;
                _pixels[i] += (fill.Color.R - _pixels[i]) * amount;
                _pixels[i + 1] += (fill.Color.G - _pixels[i + 1]) * amount;
                _pixels[i + 2] += (fill.Color.B - _pixels[i + 2]) * amount;
            }
        }
    }

    private void Cover(float from, float to)
    {
        from = MathF.Max(0, from);
        to = MathF.Min(Width, to);
        for (var x = (int)from; x < to; x++)
        {
            _coverage[x] += (MathF.Min(to, x + 1) - MathF.Max(from, x)) / SubRows;
        }
    }

    public byte[] ToPng()
    {
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Optimal, leaveOpen: true))
        {
            var row = new byte[(Width * 3) + 1];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    (row[(x * 3) + 1], row[(x * 3) + 2], row[(x * 3) + 3]) = this[x, y];
                }

                zlib.Write(row);
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], Height);
        // 8 bits per channel, RGB.
        (header[8], header[9]) = (8, 2);
        Chunk("IHDR"u8, header);
        Chunk("IDAT"u8, data.ToArray());
        Chunk("IEND"u8, []);
        return png.ToArray();

        void Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> content)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
            png.Write(number);
            png.Write(type);
            png.Write(content);
            BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, type), content));
            png.Write(number);
        }
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return crc;
    }
}
