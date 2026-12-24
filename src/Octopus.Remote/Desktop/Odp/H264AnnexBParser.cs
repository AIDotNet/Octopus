using System.Buffers.Binary;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>H.264 NAL unit slice represented as a byte range inside an Annex-B buffer (excluding the start code).</summary>
public readonly record struct H264NalUnit(int Offset, int Length, byte NalType)
{
    public const byte TypeNonIdrSlice = 1;
    public const byte TypeIdrSlice = 5;
    public const byte TypeSei = 6;
    public const byte TypeSps = 7;
    public const byte TypePps = 8;
    public const byte TypeAud = 9;

    public bool IsVcl => NalType is >= 1 and <= 5;
}

/// <summary>
/// Zero-allocation H.264 Annex-B byte-stream parser and Annex-B → AVCC converter used by the client hardware
/// decoders (Apple VideoToolbox, Windows MF, Android MediaCodec, HarmonyOS AVCodec).
/// </summary>
public static class H264AnnexBParser
{
    /// <summary>
    /// Scans <paramref name="annexB"/> for <c>00 00 01</c> and <c>00 00 00 01</c> start codes and appends each NAL unit
    /// (excluding start code bytes) into <paramref name="output"/>.
    /// </summary>
    public static int ParseNalUnits(ReadOnlySpan<byte> annexB, List<H264NalUnit> output)
    {
        output.Clear();
        var len = annexB.Length;
        var pos = 0;

        while (pos < len)
        {
            var startCodePos = FindStartCode(annexB, pos, out var startCodeLen);
            if (startCodePos < 0) break;

            var nalStart = startCodePos + startCodeLen;
            var nextStartCode = FindStartCode(annexB, nalStart, out _);
            var nalEnd = nextStartCode >= 0 ? nextStartCode : len;

            // Trim trailing zero padding bytes before the next start code if any.
            while (nalEnd > nalStart && annexB[nalEnd - 1] == 0 && nextStartCode < 0)
            {
                nalEnd--;
            }

            if (nalEnd > nalStart)
            {
                var nalType = (byte)(annexB[nalStart] & 0x1F);
                output.Add(new H264NalUnit(nalStart, nalEnd - nalStart, nalType));
            }

            pos = nextStartCode >= 0 ? nextStartCode : len;
        }

        return output.Count;
    }

    /// <summary>
    /// Converts VCL NAL units in <paramref name="annexB"/> into 4-byte big-endian length-prefixed AVCC format
    /// (required by Apple VideoToolbox <c>CMSampleBuffer</c>), while optionally extracting the latest SPS/PPS NALs.
    /// Returns the number of AVCC bytes written to <paramref name="avccDestination"/>.
    /// </summary>
    public static int ConvertToAvcc(
        ReadOnlySpan<byte> annexB,
        Span<byte> avccDestination,
        List<H264NalUnit> scratchNals,
        out ReadOnlySpan<byte> sps,
        out ReadOnlySpan<byte> pps,
        out bool isKeyFrame)
    {
        sps = default;
        pps = default;
        isKeyFrame = false;

        ParseNalUnits(annexB, scratchNals);
        var written = 0;

        for (var i = 0; i < scratchNals.Count; i++)
        {
            var nal = scratchNals[i];
            var slice = annexB.Slice(nal.Offset, nal.Length);

            if (nal.NalType == H264NalUnit.TypeSps)
            {
                sps = slice;
                continue;
            }

            if (nal.NalType == H264NalUnit.TypePps)
            {
                pps = slice;
                continue;
            }

            if (nal.NalType is H264NalUnit.TypeAud or H264NalUnit.TypeSei)
            {
                continue;
            }

            if (nal.NalType == H264NalUnit.TypeIdrSlice)
            {
                isKeyFrame = true;
            }

            if (written + 4 + nal.Length > avccDestination.Length)
            {
                return -1;
            }

            BinaryPrimitives.WriteUInt32BigEndian(avccDestination.Slice(written, 4), (uint)nal.Length);
            slice.CopyTo(avccDestination.Slice(written + 4, nal.Length));
            written += 4 + nal.Length;
        }

        return written;
    }

    /// <summary>Finds the next <c>00 00 01</c> or <c>00 00 00 01</c> start code at or after <paramref name="startIndex"/>.</summary>
    public static int FindStartCode(ReadOnlySpan<byte> data, int startIndex, out int startCodeLength)
    {
        var len = data.Length;
        var i = startIndex;
        while (i + 2 < len)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    startCodeLength = 3;
                    return i;
                }

                if (i + 3 < len && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    startCodeLength = 4;
                    return i;
                }
            }

            i++;
        }

        startCodeLength = 0;
        return -1;
    }
}
