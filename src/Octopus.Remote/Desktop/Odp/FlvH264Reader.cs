using System.Buffers.Binary;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Reads H.264 pictures from an FLV stream and returns them as Annex-B access units. FLV states the size of every
/// picture, so one is complete as soon as its bytes are here. A raw Annex-B stream only ends a picture where the next
/// one starts, which would keep a live encoder one frame behind.
/// </summary>
public sealed class FlvH264Reader(Stream input)
{
    private const int FileHeaderBytes = 9;
    private const int TagHeaderBytes = 11;
    private const int VideoHeaderBytes = 5;
    private const int PreviousTagSizeBytes = 4;
    private const byte VideoTag = 9;
    private const byte AvcCodec = 7;
    private const byte KeyFrame = 1;

    private readonly byte[] _header = new byte[TagHeaderBytes];
    private byte[] _parameterSets = [];
    private bool _started;

    /// <summary>The next picture, or null at the end of the stream.</summary>
    public async Task<(byte[] AnnexB, bool IsKeyFrame)?> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!_started)
        {
            if (!await TryFillAsync(_header.AsMemory(0, FileHeaderBytes), cancellationToken).ConfigureAwait(false)) return null;
            if (!_header.AsSpan(0, 3).SequenceEqual("FLV"u8)) throw new InvalidDataException("Not an FLV stream.");
            await input.ReadExactlyAsync(_header.AsMemory(0, PreviousTagSizeBytes), cancellationToken).ConfigureAwait(false);
            _started = true;
        }

        while (await TryFillAsync(_header, cancellationToken).ConfigureAwait(false))
        {
            var tagType = _header[0] & 0x1F;
            var size = (_header[1] << 16) | (_header[2] << 8) | _header[3];
            if (size > OdpProtocol.MaxPayloadBytes) throw new InvalidDataException($"FLV tag of {size} bytes is too large.");

            var body = new byte[size];
            await input.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
            await input.ReadExactlyAsync(_header.AsMemory(0, PreviousTagSizeBytes), cancellationToken).ConfigureAwait(false);

            if (tagType != VideoTag || size < VideoHeaderBytes) continue;
            if ((body[0] & 0x0F) != AvcCodec) throw new InvalidDataException("The FLV stream does not carry H.264.");

            switch (body[1])
            {
                case 0:
                    _parameterSets = ReadParameterSets(body.AsSpan(VideoHeaderBytes));
                    break;
                case 1 when size > VideoHeaderBytes:
                    return ToAnnexB(body.AsSpan(VideoHeaderBytes), isKeyFrame: body[0] >> 4 == KeyFrame);
            }
        }

        return null;
    }

    private (byte[] AnnexB, bool IsKeyFrame) ToAnnexB(ReadOnlySpan<byte> avcc, bool isKeyFrame)
    {
        avcc = SkipInfoBeforeDelimiter(avcc);

        // A decoder that joins here needs the parameter sets in band; the encoder may leave them to the FLV header.
        var prefix = isKeyFrame && !ContainsSps(avcc) ? _parameterSets : [];
        var annexB = new byte[prefix.Length + avcc.Length];
        prefix.CopyTo(annexB, 0);
        avcc.CopyTo(annexB.AsSpan(prefix.Length));

        // Length prefix and start code are both four bytes, so the units stay where they are.
        for (var pos = prefix.Length; pos < annexB.Length;)
        {
            var length = ReadUnitLength(annexB.AsSpan(pos));
            BinaryPrimitives.WriteUInt32BigEndian(annexB.AsSpan(pos, 4), 1);
            pos += 4 + length;
        }

        return (annexB, isKeyFrame);
    }

    /// <summary>
    /// For FLV, ffmpeg puts x264's version note (an SEI unit) in front of the first picture, ahead of its delimiter. The
    /// delimiter has to come first in a picture, and decoders that start on the note fail to find the stream format.
    /// </summary>
    private static ReadOnlySpan<byte> SkipInfoBeforeDelimiter(ReadOnlySpan<byte> avcc)
    {
        var rest = avcc;
        while (!rest.IsEmpty)
        {
            var length = ReadUnitLength(rest);
            var type = rest[4] & 0x1F;
            if (type == H264NalUnit.TypeAud) return rest;
            if (type != H264NalUnit.TypeSei) break;
            rest = rest[(4 + length)..];
        }

        return avcc;
    }

    private static bool ContainsSps(ReadOnlySpan<byte> avcc)
    {
        while (!avcc.IsEmpty)
        {
            var length = ReadUnitLength(avcc);
            if ((avcc[4] & 0x1F) == H264NalUnit.TypeSps) return true;
            avcc = avcc[(4 + length)..];
        }

        return false;
    }

    private static int ReadUnitLength(ReadOnlySpan<byte> avcc)
    {
        var length = avcc.Length > 4 ? BinaryPrimitives.ReadUInt32BigEndian(avcc) : 0;
        if (length == 0 || length > avcc.Length - 4) throw new InvalidDataException("Invalid H.264 unit length in FLV.");
        return (int)length;
    }

    /// <summary>SPS and PPS of an AVCDecoderConfigurationRecord as Annex-B units.</summary>
    private static byte[] ReadParameterSets(ReadOnlySpan<byte> record)
    {
        if (record.Length < 7) throw new InvalidDataException("Truncated H.264 configuration in FLV.");
        if ((record[4] & 0x03) != 3) throw new InvalidDataException("FLV uses an unsupported H.264 length size.");

        var result = new List<byte>(record.Length + 8);
        var pos = 5;
        foreach (var countMask in (ReadOnlySpan<byte>)[0x1F, 0xFF])
        {
            if (pos >= record.Length) throw new InvalidDataException("Truncated H.264 configuration in FLV.");
            var count = record[pos++] & countMask;
            for (var i = 0; i < count; i++)
            {
                if (pos + 2 > record.Length) throw new InvalidDataException("Truncated H.264 configuration in FLV.");
                var length = BinaryPrimitives.ReadUInt16BigEndian(record[pos..]);
                pos += 2;
                if (pos + length > record.Length) throw new InvalidDataException("Truncated H.264 configuration in FLV.");
                result.AddRange([0, 0, 0, 1]);
                result.AddRange(record.Slice(pos, length));
                pos += length;
            }
        }

        return [.. result];
    }

    /// <summary>False when the stream ends before the first byte; a partial read is an error.</summary>
    private async ValueTask<bool> TryFillAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0) return false;
        return read == buffer.Length ? true : throw new EndOfStreamException("The FLV stream ended inside a tag.");
    }
}
