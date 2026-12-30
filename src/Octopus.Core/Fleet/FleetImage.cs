using System.Buffers.Binary;
using System.IO.Compression;

namespace Octopus.Core.Fleet;

/// <summary>A decoded PNG of an asset: straight (not premultiplied) RGBA, row by row.</summary>
/// <remarks>Read here and not by the graphics library, because the command line checks and previews assets too.</remarks>
public sealed class FleetImage(int width, int height, byte[] pixels)
{
    public const int MaxSide = 2048;
    public const int MaxFileBytes = 6 * 1024 * 1024;

    // Enough for the widest picture at the largest zoom on a display with doubled pixels.
    private const int KeptSide = 640;

    public int Width { get; } = width;

    public int Height { get; } = height;

    public byte[] Pixels { get; } = pixels;

    /// <returns>The image, or what is wrong with the file.</returns>
    public static (FleetImage? Image, string? Error) Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return !file.Exists ? (null, "the file does not exist")
                : file.Length > MaxFileBytes ? (null, $"the file is larger than {MaxFileBytes / 1024 / 1024} MB")
                : Decode(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, e.Message);
        }
    }

    public static (FleetImage? Image, string? Error) Decode(ReadOnlySpan<byte> file)
    {
        const string damaged = "the PNG file is damaged";
        if (file.Length < 33 || !file[..8].SequenceEqual<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return (null, "is not a PNG file");
        }

        int width = BinaryPrimitives.ReadInt32BigEndian(file[16..]), height = BinaryPrimitives.ReadInt32BigEndian(file[20..]);
        if (width is < 1 or > MaxSide || height is < 1 or > MaxSide)
        {
            return (null, $"must be at most {MaxSide} x {MaxSide} pixels");
        }

        var channels = file[25] switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (file[24] != 8 || channels == 0 || file[28] != 0)
        {
            return (null, "must be saved with 8 bits per channel and without interlacing");
        }

        ReadOnlySpan<byte> palette = default, alphas = default;
        using var packed = new MemoryStream();
        for (var at = 8; at + 12 <= file.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(file[at..]);
            if (length < 0 || length > file.Length - at - 12)
            {
                return (null, damaged);
            }

            var type = file.Slice(at + 4, 4);
            var content = file.Slice(at + 8, length);
            if (type.SequenceEqual("PLTE"u8)) palette = content;
            else if (type.SequenceEqual("tRNS"u8)) alphas = content;
            else if (type.SequenceEqual("IDAT"u8)) packed.Write(content);
            at += length + 12;
        }

        packed.Position = 0;
        var stride = width * channels;
        var rows = new byte[(stride + 1) * height];
        try
        {
            using var zlib = new ZLibStream(packed, CompressionMode.Decompress);
            zlib.ReadExactly(rows);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            return (null, damaged);
        }

        if (!Unfilter(rows, stride, height, channels))
        {
            return (null, damaged);
        }

        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var row = rows.AsSpan((y * (stride + 1)) + 1, stride);
            for (var x = 0; x < width; x++)
            {
                var from = row[(x * channels)..];
                var to = pixels.AsSpan(((y * width) + x) * 4, 4);
                switch (file[25])
                {
                    case 3:
                        var index = from[0];
                        if ((index * 3) + 3 > palette.Length)
                        {
                            return (null, damaged);
                        }

                        palette.Slice(index * 3, 3).CopyTo(to);
                        to[3] = index < alphas.Length ? alphas[index] : (byte)255;
                        break;
                    case 2 or 6:
                        from[..3].CopyTo(to);
                        to[3] = channels == 4 ? from[3] : (byte)255;
                        break;
                    default:
                        to[..3].Fill(from[0]);
                        to[3] = channels == 2 ? from[1] : (byte)255;
                        break;
                }
            }
        }

        return (Smaller(new FleetImage(width, height, pixels)), null);
    }

    private static bool Unfilter(byte[] rows, int stride, int height, int channels)
    {
        for (var y = 0; y < height; y++)
        {
            var start = y * (stride + 1);
            var filter = rows[start];
            if (filter > 4)
            {
                return false;
            }

            for (var i = 0; filter != 0 && i < stride; i++)
            {
                var at = start + 1 + i;
                var left = i >= channels ? rows[at - channels] : (byte)0;
                var up = y > 0 ? rows[at - stride - 1] : (byte)0;
                var corner = y > 0 && i >= channels ? rows[at - stride - 1 - channels] : (byte)0;
                rows[at] += (byte)(filter switch { 1 => left, 2 => up, 3 => (left + up) / 2, _ => Paeth(left, up, corner) });
            }
        }

        return true;

        static int Paeth(int left, int up, int corner)
        {
            var guess = left + up - corner;
            int a = Math.Abs(guess - left), b = Math.Abs(guess - up), c = Math.Abs(guess - corner);
            return a <= b && a <= c ? left : b <= c ? up : corner;
        }
    }

    /// <summary>Averages blocks of pixels until the picture is no larger than it is ever shown.</summary>
    private static FleetImage Smaller(FleetImage image)
    {
        var by = (Math.Max(image.Width, image.Height) + KeptSide - 1) / KeptSide;
        if (by <= 1)
        {
            return image;
        }

        int width = Math.Max(1, image.Width / by), height = Math.Max(1, image.Height / by);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                int r = 0, g = 0, b = 0, a = 0, count = 0;
                for (var v = y * by; v < Math.Min((y + 1) * by, image.Height); v++)
                {
                    for (var u = x * by; u < Math.Min((x + 1) * by, image.Width); u++)
                    {
                        var from = image.Pixels.AsSpan(((v * image.Width) + u) * 4, 4);
                        // Transparent pixels carry any color; they must not tint the edge.
                        r += from[0] * from[3];
                        g += from[1] * from[3];
                        b += from[2] * from[3];
                        a += from[3];
                        count++;
                    }
                }

                var at = ((y * width) + x) * 4;
                if (a > 0) (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = ((byte)(r / a), (byte)(g / a), (byte)(b / a), (byte)(a / count));
            }
        }

        return new FleetImage(width, height, pixels);
    }
}
