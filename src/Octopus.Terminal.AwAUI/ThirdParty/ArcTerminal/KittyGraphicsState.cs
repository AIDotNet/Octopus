using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Terminal;
using AwAUI.Imaging;

namespace Octopus.Terminal.AwAUI.ArcTerminal;

internal sealed class KittyGraphicsState
{
    private const int MaxStoredImages = 64;
    private const int MaxPlacements = 256;
    private const int MaxChunkPayloadBytes = 16 * 1024 * 1024;

    private sealed class StoredImage
    {
        public uint Id;
        public int Revision;
        public int Width;
        public int Height;
        public byte[] RgbaPixels = [];
    }

    private sealed class ActivePlacement
    {
        public uint ImageId;
        public uint PlacementId;
        public long AbsRow;
        public int Column;
        public int Columns;
        public int Rows;
        public int ZIndex;
        public int EstimatedRows;
    }

    private sealed class PendingChunkTransfer
    {
        public char Action;
        public int Format;
        public char Medium;
        public char Compression;
        public int PixelWidth;
        public int PixelHeight;
        public uint ImageId;
        public uint PlacementId;
        public int Columns;
        public int Rows;
        public int ZIndex;
        public int Quiet;
        public bool SuppressCursorMove;
        public readonly MemoryStream Buffer = new();
    }

    private readonly Dictionary<uint, StoredImage> _images = new();
    private readonly LinkedList<uint> _imageOrder = new();
    private readonly List<ActivePlacement> _placements = new();
    private PendingChunkTransfer? _pendingChunk;
    private uint _nextAutoImageId = 0x8000_0001u;

    public void Reset()
    {
        _images.Clear();
        _imageOrder.Clear();
        _placements.Clear();
        _pendingChunk?.Buffer.Dispose();
        _pendingChunk = null;
    }

    public void AddSixelImage(
        DecodedTerminalImage decoded,
        int cursorRowAbs,
        int cursorCol,
        int cellWidthPx,
        int cellHeightPx,
        out int advanceRows)
    {
        var id = _nextAutoImageId++;
        StoreImage(id, decoded.Width, decoded.Height, decoded.RgbaPixels);
        var estRows = Math.Max(1, (int)Math.Ceiling((double)decoded.Height / Math.Max(1, cellHeightPx)));
        var estCols = Math.Max(1, (int)Math.Ceiling((double)decoded.Width / Math.Max(1, cellWidthPx)));
        AddPlacement(new ActivePlacement
        {
            ImageId = id,
            PlacementId = 0,
            AbsRow = cursorRowAbs,
            Column = cursorCol,
            Columns = 0,
            Rows = 0,
            ZIndex = 0,
            EstimatedRows = Math.Max(1, estRows),
        });
        _ = estCols;
        advanceRows = estRows;
    }

    public byte[]? ProcessApcPayload(
        string apcPayload,
        int cursorRowAbs,
        int cursorCol,
        int cellWidthPx,
        int cellHeightPx,
        out bool mutated,
        out int advanceRows)
    {
        mutated = false;
        advanceRows = 0;
        if (string.IsNullOrEmpty(apcPayload) || apcPayload[0] != 'G')
        {
            return null;
        }

        var semi = apcPayload.IndexOf(';', 1);
        var control = semi >= 0 ? apcPayload.AsSpan(1, semi - 1) : apcPayload.AsSpan(1);
        var payloadBase64 = semi >= 0 ? apcPayload.AsSpan(semi + 1) : ReadOnlySpan<char>.Empty;

        ParseControlData(
            control,
            out var action,
            out var format,
            out var medium,
            out var compression,
            out var pixelWidth,
            out var pixelHeight,
            out var imageId,
            out var placementId,
            out var cols,
            out var rows,
            out var zIndex,
            out var moreChunks,
            out var quiet,
            out var noCursorMove,
            out var deleteTarget,
            out var xParam,
            out var yParam,
            out var hasAction,
            out var hasFormat);

        // Continuation of an active chunked transfer
        if (_pendingChunk is not null)
        {
            var chunk = _pendingChunk;
            if (!AppendBase64Chunk(chunk.Buffer, payloadBase64))
            {
                _pendingChunk.Buffer.Dispose();
                _pendingChunk = null;
                return BuildReply(chunk.ImageId, chunk.PlacementId, "EINVAL:invalid base64 or size exceeded", chunk.Quiet, isError: true);
            }

            if (moreChunks == 1)
            {
                return null;
            }

            _pendingChunk = null;
            var fullPayload = chunk.Buffer.ToArray();
            chunk.Buffer.Dispose();
            return FinalizeTransmit(
                chunk.Action, chunk.Format, chunk.Medium, chunk.Compression,
                chunk.PixelWidth, chunk.PixelHeight, chunk.ImageId, chunk.PlacementId,
                chunk.Columns, chunk.Rows, chunk.ZIndex, chunk.Quiet, chunk.SuppressCursorMove,
                fullPayload, cursorRowAbs, cursorCol, cellHeightPx, out mutated, out advanceRows);
        }

        if (!hasAction)
        {
            action = 'T';
        }
        if (!hasFormat)
        {
            format = 32;
        }

        if (action == 'd')
        {
            mutated = ExecuteDelete(deleteTarget, imageId, placementId, cursorRowAbs, cursorCol, xParam, yParam);
            return null;
        }

        if (action == 'p')
        {
            if (imageId == 0 || !_images.TryGetValue(imageId, out var existing))
            {
                return BuildReply(imageId, placementId, "ENOENT:image not found", quiet, isError: true);
            }
            var estRows = rows > 0
                ? rows
                : Math.Max(1, (int)Math.Ceiling((double)existing.Height / Math.Max(1, cellHeightPx)));
            AddPlacement(new ActivePlacement
            {
                ImageId = imageId,
                PlacementId = placementId,
                AbsRow = cursorRowAbs,
                Column = cursorCol,
                Columns = cols,
                Rows = rows,
                ZIndex = zIndex,
                EstimatedRows = estRows,
            });
            mutated = true;
            advanceRows = noCursorMove ? 0 : estRows;
            return BuildReply(imageId, placementId, "OK", quiet, isError: false);
        }

        if (action is 't' or 'T' or 'q')
        {
            if (moreChunks == 1 && action != 'q')
            {
                var transfer = new PendingChunkTransfer
                {
                    Action = action,
                    Format = format,
                    Medium = medium,
                    Compression = compression,
                    PixelWidth = pixelWidth,
                    PixelHeight = pixelHeight,
                    ImageId = imageId,
                    PlacementId = placementId,
                    Columns = cols,
                    Rows = rows,
                    ZIndex = zIndex,
                    Quiet = quiet,
                    SuppressCursorMove = noCursorMove,
                };
                if (!AppendBase64Chunk(transfer.Buffer, payloadBase64))
                {
                    transfer.Buffer.Dispose();
                    return BuildReply(imageId, placementId, "EINVAL:invalid base64 or size exceeded", quiet, isError: true);
                }
                _pendingChunk = transfer;
                return null;
            }

            if (!TryDecodeBase64(payloadBase64, out var rawPayload))
            {
                return BuildReply(imageId, placementId, "EINVAL:invalid base64", quiet, isError: true);
            }

            return FinalizeTransmit(
                action, format, medium, compression,
                pixelWidth, pixelHeight, imageId, placementId,
                cols, rows, zIndex, quiet, noCursorMove,
                rawPayload, cursorRowAbs, cursorCol, cellHeightPx, out mutated, out advanceRows);
        }

        return BuildReply(imageId, placementId, "ENOTSUP:unsupported action", quiet, isError: true);
    }

    public IReadOnlyList<TerminalImagePlacement> CaptureViewportPlacements(long viewportOffset, int viewportRows, int columns)
    {
        if (_placements.Count == 0) return [];
        List<TerminalImagePlacement>? visible = null;
        var viewportEnd = viewportOffset + viewportRows;
        for (var i = 0; i < _placements.Count; i++)
        {
            var p = _placements[i];
            if (!_images.TryGetValue(p.ImageId, out var img)) continue;
            var top = p.AbsRow;
            var bottom = top + Math.Max(1, p.EstimatedRows);
            if (bottom <= viewportOffset || top >= viewportEnd) continue;
            if (p.Column >= columns) continue;

            visible ??= new List<TerminalImagePlacement>(4);
            visible.Add(new TerminalImagePlacement
            {
                ImageId = img.Id,
                Revision = img.Revision,
                PlacementId = p.PlacementId,
                Row = (int)(top - viewportOffset),
                Column = p.Column,
                Columns = p.Columns,
                Rows = p.Rows,
                PixelWidth = img.Width,
                PixelHeight = img.Height,
                RgbaPixels = img.RgbaPixels,
                ZIndex = p.ZIndex,
            });
        }
        return visible is null ? [] : visible;
    }

    public IEnumerable<long> PlacementRows()
    {
        foreach (var placement in _placements) yield return placement.AbsRow;
    }

    public void RemapPlacements(Func<long, int, (long Row, int Col)> map)
    {
        foreach (var placement in _placements)
            (placement.AbsRow, placement.Column) = map(placement.AbsRow, placement.Column);
    }

    public void TrimScrollback(int removedTopRows)
    {
        if (removedTopRows <= 0 || _placements.Count == 0) return;
        for (var i = _placements.Count - 1; i >= 0; i--)
        {
            var p = _placements[i];
            p.AbsRow -= removedTopRows;
            if (p.AbsRow + Math.Max(1, p.EstimatedRows) <= 0)
            {
                _placements.RemoveAt(i);
            }
        }
    }

    private byte[]? FinalizeTransmit(
        char action,
        int format,
        char medium,
        char compression,
        int pixelWidth,
        int pixelHeight,
        uint imageId,
        uint placementId,
        int cols,
        int rows,
        int zIndex,
        int quiet,
        bool noCursorMove,
        byte[] rawPayload,
        int cursorRowAbs,
        int cursorCol,
        int cellHeightPx,
        out bool mutated,
        out int advanceRows)
    {
        mutated = false;
        advanceRows = 0;

        if (medium != 'd' && medium != '\0')
        {
            return BuildReply(imageId, placementId, "ENOTSUP:only direct transmission is supported", quiet, isError: true);
        }

        var data = rawPayload;
        if (compression == 'z')
        {
            if (!TryDecompressZlib(rawPayload, out data))
            {
                return BuildReply(imageId, placementId, "EINVAL:zlib decompression failed", quiet, isError: true);
            }
        }

        if (!TryDecodeKittyPixels(format, pixelWidth, pixelHeight, data, out var w, out var h, out var rgba))
        {
            return BuildReply(imageId, placementId, "EINVAL:invalid image payload or dimensions", quiet, isError: true);
        }

        if (action == 'q')
        {
            return BuildReply(imageId, placementId, "OK", quiet, isError: false);
        }

        var resolvedId = imageId != 0 ? imageId : _nextAutoImageId++;
        StoreImage(resolvedId, w, h, rgba);
        mutated = true;

        if (action == 'T')
        {
            var estRows = rows > 0
                ? rows
                : Math.Max(1, (int)Math.Ceiling((double)h / Math.Max(1, cellHeightPx)));
            AddPlacement(new ActivePlacement
            {
                ImageId = resolvedId,
                PlacementId = placementId,
                AbsRow = cursorRowAbs,
                Column = cursorCol,
                Columns = cols,
                Rows = rows,
                ZIndex = zIndex,
                EstimatedRows = estRows,
            });
            advanceRows = noCursorMove ? 0 : estRows;
        }

        return BuildReply(resolvedId, placementId, "OK", quiet, isError: false);
    }

    private bool ExecuteDelete(char target, uint imageId, uint placementId, int cursorRowAbs, int cursorCol, int xParam, int yParam)
    {
        var freeData = char.IsUpper(target);
        var kind = target == '\0' ? 'a' : char.ToLowerInvariant(target);
        var changed = false;

        switch (kind)
        {
            case 'a':
                changed = _placements.Count > 0 || (freeData && _images.Count > 0);
                _placements.Clear();
                if (freeData)
                {
                    _images.Clear();
                    _imageOrder.Clear();
                }
                break;
            case 'i':
                for (var i = _placements.Count - 1; i >= 0; i--)
                {
                    var p = _placements[i];
                    if (p.ImageId == imageId && (placementId == 0 || p.PlacementId == placementId))
                    {
                        _placements.RemoveAt(i);
                        changed = true;
                    }
                }
                if (freeData && placementId == 0 && _images.Remove(imageId))
                {
                    _imageOrder.Remove(imageId);
                    changed = true;
                }
                break;
            case 'c':
                for (var i = _placements.Count - 1; i >= 0; i--)
                {
                    var p = _placements[i];
                    if (cursorRowAbs >= p.AbsRow && cursorRowAbs < p.AbsRow + Math.Max(1, p.EstimatedRows)
                        && cursorCol >= p.Column)
                    {
                        _placements.RemoveAt(i);
                        changed = true;
                    }
                }
                break;
            case 'p':
                var targetCol = Math.Max(0, xParam - 1);
                var targetRow = Math.Max(0, yParam - 1);
                for (var i = _placements.Count - 1; i >= 0; i--)
                {
                    var p = _placements[i];
                    if (p.AbsRow == targetRow && p.Column == targetCol)
                    {
                        _placements.RemoveAt(i);
                        changed = true;
                    }
                }
                break;
        }

        return changed;
    }

    private void StoreImage(uint id, int width, int height, byte[] rgba)
    {
        if (_images.TryGetValue(id, out var existing))
        {
            existing.Revision++;
            existing.Width = width;
            existing.Height = height;
            existing.RgbaPixels = rgba;
            _imageOrder.Remove(id);
            _imageOrder.AddLast(id);
            return;
        }

        while (_images.Count >= MaxStoredImages && _imageOrder.First is { } oldest)
        {
            var evictId = oldest.Value;
            _imageOrder.RemoveFirst();
            _images.Remove(evictId);
            for (var i = _placements.Count - 1; i >= 0; i--)
            {
                if (_placements[i].ImageId == evictId) _placements.RemoveAt(i);
            }
        }

        _images[id] = new StoredImage
        {
            Id = id,
            Revision = 1,
            Width = width,
            Height = height,
            RgbaPixels = rgba,
        };
        _imageOrder.AddLast(id);
    }

    private void AddPlacement(ActivePlacement placement)
    {
        if (placement.PlacementId != 0)
        {
            for (var i = _placements.Count - 1; i >= 0; i--)
            {
                if (_placements[i].ImageId == placement.ImageId && _placements[i].PlacementId == placement.PlacementId)
                {
                    _placements.RemoveAt(i);
                }
            }
        }

        while (_placements.Count >= MaxPlacements)
        {
            _placements.RemoveAt(0);
        }
        _placements.Add(placement);
    }

    private static bool TryDecodeKittyPixels(
        int format,
        int pixelWidth,
        int pixelHeight,
        byte[] data,
        out int width,
        out int height,
        out byte[] rgba)
    {
        width = 0;
        height = 0;
        rgba = [];

        if (format == 100)
        {
            // PNG format: inspect IHDR dimensions before full decode to guard against decompression bombs.
            if (!TryReadPngDimensions(data, out var pngW, out var pngH))
            {
                return false;
            }
            if (pngW <= 0 || pngH <= 0
                || pngW > TerminalGraphicsDecoder.MaxImageDimension
                || pngH > TerminalGraphicsDecoder.MaxImageDimension
                || (long)pngW * pngH * 4L > TerminalGraphicsDecoder.MaxImagePixelBytes)
            {
                return false;
            }
            try
            {
                using var bmp = PngCodec.Decode(data);
                width = bmp.Width;
                height = bmp.Height;
                rgba = bmp.ToRgbaUnpremultiplied();
                return width > 0 && height > 0;
            }
            catch
            {
                return false;
            }
        }

        if (pixelWidth <= 0 || pixelHeight <= 0
            || pixelWidth > TerminalGraphicsDecoder.MaxImageDimension
            || pixelHeight > TerminalGraphicsDecoder.MaxImageDimension)
        {
            return false;
        }

        var pixelCount = (long)pixelWidth * pixelHeight;
        if (pixelCount * 4L > TerminalGraphicsDecoder.MaxImagePixelBytes)
        {
            return false;
        }

        if (format == 32)
        {
            var expected = pixelCount * 4L;
            if (data.Length < expected) return false;
            width = pixelWidth;
            height = pixelHeight;
            if (data.Length == expected)
            {
                rgba = data;
            }
            else
            {
                rgba = new byte[expected];
                Buffer.BlockCopy(data, 0, rgba, 0, (int)expected);
            }
            return true;
        }

        if (format == 24)
        {
            var expected = pixelCount * 3L;
            if (data.Length < expected) return false;
            width = pixelWidth;
            height = pixelHeight;
            rgba = new byte[pixelCount * 4L];
            var src = 0;
            var dst = 0;
            for (long p = 0; p < pixelCount; p++)
            {
                rgba[dst++] = data[src++];
                rgba[dst++] = data[src++];
                rgba[dst++] = data[src++];
                rgba[dst++] = 255;
            }
            return true;
        }

        return false;
    }

    private static bool TryReadPngDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 24) return false;
        if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47
            || data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A)
        {
            return false;
        }
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
        {
            return false;
        }
        width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        return true;
    }

    private static bool TryDecompressZlib(byte[] compressed, out byte[] output)
    {
        output = [];
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var result = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = zlib.Read(buf, 0, buf.Length)) > 0)
            {
                if (result.Length + read > TerminalGraphicsDecoder.MaxImagePixelBytes)
                {
                    return false;
                }
                result.Write(buf, 0, read);
            }
            output = result.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool AppendBase64Chunk(MemoryStream target, ReadOnlySpan<char> base64)
    {
        if (base64.IsEmpty) return true;
        if (!TryDecodeBase64(base64, out var decoded)) return false;
        if (target.Length + decoded.Length > MaxChunkPayloadBytes) return false;
        target.Write(decoded, 0, decoded.Length);
        return true;
    }

    private static bool TryDecodeBase64(ReadOnlySpan<char> base64, out byte[] decoded)
    {
        decoded = [];
        if (base64.IsEmpty) return true;
        var maxBytes = (base64.Length / 4) * 3 + 3;
        if (maxBytes > MaxChunkPayloadBytes) return false;
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            if (!Convert.TryFromBase64Chars(base64, rented, out var bytesWritten))
            {
                return false;
            }
            if (bytesWritten == 0)
            {
                return true;
            }
            decoded = new byte[bytesWritten];
            Buffer.BlockCopy(rented, 0, decoded, 0, bytesWritten);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[]? BuildReply(uint imageId, uint placementId, string message, int quiet, bool isError)
    {
        if (quiet >= 2) return null;
        if (quiet == 1 && !isError) return null;
        var sb = new StringBuilder(32);
        sb.Append("\x1b_G");
        var hasKey = false;
        if (imageId != 0)
        {
            sb.Append("i=").Append(imageId.ToString(CultureInfo.InvariantCulture));
            hasKey = true;
        }
        if (placementId != 0)
        {
            if (hasKey) sb.Append(',');
            sb.Append("p=").Append(placementId.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append(';').Append(message).Append("\x1b\\");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static void ParseControlData(
        ReadOnlySpan<char> control,
        out char action,
        out int format,
        out char medium,
        out char compression,
        out int pixelWidth,
        out int pixelHeight,
        out uint imageId,
        out uint placementId,
        out int cols,
        out int rows,
        out int zIndex,
        out int moreChunks,
        out int quiet,
        out bool noCursorMove,
        out char deleteTarget,
        out int xParam,
        out int yParam,
        out bool hasAction,
        out bool hasFormat)
    {
        action = 'T';
        format = 32;
        medium = 'd';
        compression = '\0';
        pixelWidth = 0;
        pixelHeight = 0;
        imageId = 0;
        placementId = 0;
        cols = 0;
        rows = 0;
        zIndex = 0;
        moreChunks = 0;
        quiet = 0;
        noCursorMove = false;
        deleteTarget = 'a';
        xParam = 0;
        yParam = 0;
        hasAction = false;
        hasFormat = false;

        var start = 0;
        while (start < control.Length)
        {
            var comma = control[start..].IndexOf(',');
            var pair = comma >= 0 ? control.Slice(start, comma) : control[start..];
            start = comma >= 0 ? start + comma + 1 : control.Length;

            var eq = pair.IndexOf('=');
            if (eq != 1 || pair.Length < 3) continue;
            var key = pair[0];
            var val = pair[2..];

            switch (key)
            {
                case 'a': action = val[0]; hasAction = true; break;
                case 'f':
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fVal))
                    {
                        format = fVal;
                        hasFormat = true;
                    }
                    break;
                case 't': medium = val[0]; break;
                case 'o': compression = val[0]; break;
                case 's': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out pixelWidth); break;
                case 'v': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out pixelHeight); break;
                case 'i': uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out imageId); break;
                case 'p': uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out placementId); break;
                case 'c': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out cols); break;
                case 'r': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out rows); break;
                case 'z': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out zIndex); break;
                case 'm': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out moreChunks); break;
                case 'q': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out quiet); break;
                case 'C': noCursorMove = val.Length > 0 && val[0] == '1'; break;
                case 'd': deleteTarget = val[0]; break;
                case 'x': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out xParam); break;
                case 'y': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out yParam); break;
            }
        }
    }
}
