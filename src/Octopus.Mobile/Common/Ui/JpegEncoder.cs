using System.Buffers.Binary;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A baseline JPEG writer (4:2:0 chroma, the standard Huffman tables of ITU T.81 Annex K). AwAUI only encodes PNG, and a
/// camera photo as PNG is several times larger than what a host accepts for an upload.
/// </summary>
public static class JpegEncoder
{
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private static readonly byte[] LumaQuant =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];

    private static readonly byte[] ChromaQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];

    private static readonly byte[] DcLumaCounts = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcChromaCounts = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static readonly byte[] DcValues = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];

    private static readonly byte[] AcLumaCounts = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    private static readonly byte[] AcLumaValues = Convert.FromHexString(
        "01020300041105122131410613516107227114328191A1082342B1C11552D1F02433627282090A161718191A25262728292A3435363738393A"
        + "434445464748494A535455565758595A636465666768696A737475767778797A838485868788898A92939495969798999AA2A3A4A5A6A7A8A9AA"
        + "B2B3B4B5B6B7B8B9BAC2C3C4C5C6C7C8C9CAD2D3D4D5D6D7D8D9DAE1E2E3E4E5E6E7E8E9EAF1F2F3F4F5F6F7F8F9FA");

    private static readonly byte[] AcChromaCounts = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    private static readonly byte[] AcChromaValues = Convert.FromHexString(
        "0001020311040521310612415107617113223281081442" + "91A1B1C109233352F0156272D10A162434E125F11718191A262728292A35363738393A"
        + "434445464748494A535455565758595A636465666768696A737475767778797A82838485868788898A92939495969798999AA2A3A4A5A6A7A8A9AA"
        + "B2B3B4B5B6B7B8B9BAC2C3C4C5C6C7C8C9CAD2D3D4D5D6D7D8D9DAE2E3E4E5E6E7E8E9EAF2F3F4F5F6F7F8F9FA");

    private static readonly Huffman DcLuma = new(DcLumaCounts, DcValues);
    private static readonly Huffman DcChroma = new(DcChromaCounts, DcValues);
    private static readonly Huffman AcLuma = new(AcLumaCounts, AcLumaValues);
    private static readonly Huffman AcChroma = new(AcChromaCounts, AcChromaValues);

    /// <summary>DCT basis, <c>Cosine[u * 8 + x]</c>, scaled so that two passes give the JPEG normalization.</summary>
    private static readonly float[] Cosine = BuildCosine();

    /// <summary>Encodes tightly packed RGBA pixels; alpha is ignored, so compose onto a background first.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, ushort.MaxValue);
        if (rgba.Length < (long)width * height * 4) throw new ArgumentException("Too few pixels for the size.", nameof(rgba));

        var luma = ScaleQuant(LumaQuant, quality);
        var chroma = ScaleQuant(ChromaQuant, quality);
        using var output = new MemoryStream(width * height / 4 + 1024);
        WriteHeaders(output, width, height, luma, chroma);

        var bits = new BitWriter(output);
        Span<float> y = stackalloc float[256];
        Span<float> cb = stackalloc float[64];
        Span<float> cr = stackalloc float[64];
        Span<float> block = stackalloc float[64];
        int dcY = 0, dcCb = 0, dcCr = 0;
        for (var top = 0; top < height; top += 16)
        {
            for (var left = 0; left < width; left += 16)
            {
                LoadMacroblock(rgba, width, height, left, top, y, cb, cr);
                for (var part = 0; part < 4; part++)
                {
                    var from = (part >> 1) * 128 + (part & 1) * 8;
                    for (var row = 0; row < 8; row++) y.Slice(from + row * 16, 8).CopyTo(block[(row * 8)..]);
                    WriteBlock(bits, block, luma, DcLuma, AcLuma, ref dcY);
                }
                WriteBlock(bits, cb, chroma, DcChroma, AcChroma, ref dcCb);
                WriteBlock(bits, cr, chroma, DcChroma, AcChroma, ref dcCr);
            }
        }
        bits.Flush();
        output.Write([0xFF, 0xD9]);
        return output.ToArray();
    }

    /// <summary>One 16x16 macroblock as YCbCr centered on zero; pixels past the edge repeat the last row and column.</summary>
    private static void LoadMacroblock(
        ReadOnlySpan<byte> rgba, int width, int height, int left, int top, Span<float> y, Span<float> cb, Span<float> cr)
    {
        cb.Clear();
        cr.Clear();
        for (var row = 0; row < 16; row++)
        {
            var line = Math.Min(top + row, height - 1) * width;
            for (var column = 0; column < 16; column++)
            {
                var at = (line + Math.Min(left + column, width - 1)) * 4;
                float r = rgba[at], g = rgba[at + 1], b = rgba[at + 2];
                y[row * 16 + column] = 0.299f * r + 0.587f * g + 0.114f * b - 128f;
                var half = (row >> 1) * 8 + (column >> 1);
                cb[half] += (-0.168736f * r - 0.331264f * g + 0.5f * b) * 0.25f;
                cr[half] += (0.5f * r - 0.418688f * g - 0.081312f * b) * 0.25f;
            }
        }
    }

    private static void WriteBlock(BitWriter bits, ReadOnlySpan<float> samples, ReadOnlySpan<byte> quant, Huffman dc, Huffman ac, ref int previousDc)
    {
        Span<float> rows = stackalloc float[64];
        Span<int> coefficients = stackalloc int[64];
        for (var row = 0; row < 8; row++)
        {
            for (var u = 0; u < 8; u++)
            {
                var sum = 0f;
                for (var x = 0; x < 8; x++) sum += samples[row * 8 + x] * Cosine[u * 8 + x];
                rows[row * 8 + u] = sum;
            }
        }
        for (var i = 0; i < 64; i++)
        {
            var natural = ZigZag[i];
            var (v, u) = (natural >> 3, natural & 7);
            var sum = 0f;
            for (var row = 0; row < 8; row++) sum += rows[row * 8 + u] * Cosine[v * 8 + row];
            coefficients[i] = (int)MathF.Round(sum / quant[natural]);
        }

        var difference = coefficients[0] - previousDc;
        previousDc = coefficients[0];
        var size = BitSize(difference);
        bits.Write(dc.Codes[size], dc.Lengths[size]);
        bits.Write(Magnitude(difference, size), size);

        var run = 0;
        for (var i = 1; i < 64; i++)
        {
            var value = coefficients[i];
            if (value == 0)
            {
                run++;
                continue;
            }
            for (; run >= 16; run -= 16) bits.Write(ac.Codes[0xF0], ac.Lengths[0xF0]);
            size = BitSize(value);
            var symbol = (run << 4) | size;
            bits.Write(ac.Codes[symbol], ac.Lengths[symbol]);
            bits.Write(Magnitude(value, size), size);
            run = 0;
        }
        if (run > 0) bits.Write(ac.Codes[0], ac.Lengths[0]);
    }

    private static int BitSize(int value) => 32 - int.LeadingZeroCount(Math.Abs(value));

    private static int Magnitude(int value, int size) => value >= 0 ? value : value + (1 << size) - 1;

    private static byte[] ScaleQuant(byte[] table, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        return [.. table.Select(value => (byte)Math.Clamp((value * scale + 50) / 100, 1, 255))];
    }

    private static void WriteHeaders(MemoryStream output, int width, int height, byte[] luma, byte[] chroma)
    {
        output.Write([0xFF, 0xD8, 0xFF, 0xE0, 0, 16]);
        output.Write("JFIF\0"u8);
        output.Write([1, 1, 0, 0, 1, 0, 1, 0, 0]);
        output.Write([0xFF, 0xDB, 0, 132, 0]);
        foreach (var natural in ZigZag) output.WriteByte(luma[natural]);
        output.WriteByte(1);
        foreach (var natural in ZigZag) output.WriteByte(chroma[natural]);

        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(size[2..], (ushort)width);
        output.Write([0xFF, 0xC0, 0, 17, 8]);
        output.Write(size);
        output.Write([3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);

        WriteHuffman(output, 0x00, DcLumaCounts, DcValues);
        WriteHuffman(output, 0x10, AcLumaCounts, AcLumaValues);
        WriteHuffman(output, 0x01, DcChromaCounts, DcValues);
        WriteHuffman(output, 0x11, AcChromaCounts, AcChromaValues);
        output.Write([0xFF, 0xDA, 0, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0]);
    }

    private static void WriteHuffman(MemoryStream output, byte id, byte[] counts, byte[] values)
    {
        var length = 3 + counts.Length + values.Length;
        output.Write([0xFF, 0xC4, (byte)(length >> 8), (byte)length, id]);
        output.Write(counts);
        output.Write(values);
    }

    private static float[] BuildCosine()
    {
        var table = new float[64];
        for (var u = 0; u < 8; u++)
        {
            var scale = u == 0 ? Math.Sqrt(0.125) : 0.5;
            for (var x = 0; x < 8; x++) table[u * 8 + x] = (float)(scale * Math.Cos((2 * x + 1) * u * Math.PI / 16));
        }
        return table;
    }

    private sealed class Huffman
    {
        public Huffman(byte[] counts, byte[] values)
        {
            var code = 0;
            var at = 0;
            for (var length = 1; length <= counts.Length; length++)
            {
                for (var i = 0; i < counts[length - 1]; i++)
                {
                    Codes[values[at]] = code++;
                    Lengths[values[at]] = length;
                    at++;
                }
                code <<= 1;
            }
        }

        public int[] Codes { get; } = new int[256];

        public int[] Lengths { get; } = new int[256];
    }

    private sealed class BitWriter(MemoryStream output)
    {
        private uint _bits;
        private int _count;

        public void Write(int value, int length)
        {
            _bits = (_bits << length) | (uint)value;
            _count += length;
            while (_count >= 8)
            {
                _count -= 8;
                var next = (byte)(_bits >> _count);
                output.WriteByte(next);
                // A 0xFF inside the scan would read as a marker.
                if (next == 0xFF) output.WriteByte(0);
            }
            _bits &= (1u << _count) - 1;
        }

        public void Flush()
        {
            if (_count > 0) Write((1 << (8 - _count)) - 1, 8 - _count);
        }
    }
}
