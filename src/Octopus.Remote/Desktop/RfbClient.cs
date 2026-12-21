using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Octopus.Remote.Desktop;

/// <summary>
/// Pure-C#, NativeAOT-compatible RFB 3.8 (VNC) client operating over any full-duplex pair of streams
/// (such as <c>RemoteDesktopStream</c> inside the E2E encrypted <c>RemoteConnection</c>).
/// Supports ZRLE, CopyRect, Raw, DesktopSize, ExtendedDesktopSize (dynamic SetDesktopSize), pointer/wheel,
/// keyboard/Unicode input, and bidirectional clipboard sync.
/// </summary>
public sealed class RfbClient : IAsyncDisposable
{
    private const int EncodingRaw = 0;
    private const int EncodingCopyRect = 1;
    private const int EncodingZrle = 16;
    private const int PseudoDesktopSize = -223;
    private const int PseudoExtendedDesktopSize = -308;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly RfbZrleDecoder _zrle = new();
    private readonly byte[] _readBuf = new byte[64 * 1024];
    private readonly byte[] _msgScratch = new byte[24];
    private readonly byte[] _writeScratch = new byte[24];
    private int _readBufPos;
    private int _readBufLen;

    private Task? _readLoop;
    private bool _supportsExtendedDesktopSize;
    private uint _primaryScreenId = 1;
    private int _disposed;

    public RfbClient(Stream input, Stream output)
    {
        _input = input;
        _output = output;
    }

    public RfbFramebuffer Framebuffer { get; } = new();
    public string DesktopName { get; private set; } = "";
    public bool SupportsRemoteResize => _supportsExtendedDesktopSize;

    public event Action? FrameUpdated;
    public event Action<int, int>? DesktopResized;
    public event Action<string>? ServerClipboardReceived;
    public event Action<string?>? Disconnected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var ct = linked.Token;

        // 1. ProtocolVersion handshake (12 bytes: "RFB 003.008\n")
        var versionBuf = new byte[12];
        await ReadExactAsync(versionBuf, ct).ConfigureAwait(false);
        var serverVersion = Encoding.ASCII.GetString(versionBuf);
        if (!serverVersion.StartsWith("RFB ", StringComparison.Ordinal))
        {
            throw new IOException($"Unexpected RFB server banner: '{serverVersion.Trim()}'.");
        }

        var minor = serverVersion.Length >= 11 && int.TryParse(serverVersion.AsSpan(8, 3), out var m) ? m : 8;
        var replyVersion = minor >= 8 ? "RFB 003.008\n" : (minor >= 7 ? "RFB 003.007\n" : "RFB 003.003\n");
        await WriteRawAsync(Encoding.ASCII.GetBytes(replyVersion), ct).ConfigureAwait(false);

        // 2. Security negotiation (local Xvnc inside E2E channel advertises SecurityType.None = 1)
        if (minor >= 7)
        {
            var countBuf = new byte[1];
            await ReadExactAsync(countBuf, ct).ConfigureAwait(false);
            var typeCount = countBuf[0];
            if (typeCount == 0)
            {
                var reason = await ReadReasonStringAsync(ct).ConfigureAwait(false);
                throw new IOException($"RFB server rejected connection: {reason}");
            }

            var types = new byte[typeCount];
            await ReadExactAsync(types, ct).ConfigureAwait(false);
            if (!types.Contains((byte)1))
            {
                throw new IOException("RFB server did not offer SecurityType None inside encrypted tunnel.");
            }

            await WriteRawAsync(new byte[] { 1 }, ct).ConfigureAwait(false);

            if (minor >= 8)
            {
                var resultBuf = new byte[4];
                await ReadExactAsync(resultBuf, ct).ConfigureAwait(false);
                var status = BinaryPrimitives.ReadUInt32BigEndian(resultBuf);
                if (status != 0)
                {
                    var reason = await ReadReasonStringAsync(ct).ConfigureAwait(false);
                    throw new IOException($"RFB authentication failed: {reason}");
                }
            }
        }
        else
        {
            var secBuf = new byte[4];
            await ReadExactAsync(secBuf, ct).ConfigureAwait(false);
            var secType = BinaryPrimitives.ReadUInt32BigEndian(secBuf);
            if (secType != 1)
            {
                throw new IOException($"Unsupported RFB 3.3 security type {secType}.");
            }
        }

        // 3. ClientInit (shared = 1)
        await WriteRawAsync(new byte[] { 1 }, ct).ConfigureAwait(false);

        // 4. ServerInit (24 bytes header + name)
        var initBuf = new byte[24];
        await ReadExactAsync(initBuf, ct).ConfigureAwait(false);
        var width = BinaryPrimitives.ReadUInt16BigEndian(initBuf.AsSpan(0, 2));
        var height = BinaryPrimitives.ReadUInt16BigEndian(initBuf.AsSpan(2, 2));
        var nameLen = BinaryPrimitives.ReadUInt32BigEndian(initBuf.AsSpan(20, 4));
        if (nameLen > 0 && nameLen <= 4096)
        {
            var nameBuf = new byte[nameLen];
            await ReadExactAsync(nameBuf, ct).ConfigureAwait(false);
            DesktopName = Encoding.UTF8.GetString(nameBuf);
        }

        Framebuffer.Resize(width, height);

        // 5. SetPixelFormat: 32bpp, depth 24, little-endian, true-color, R=0, G=8, B=16 (direct RGBA8888 layout!)
        var pixelFormat = new byte[20];
        pixelFormat[0] = 0; // SetPixelFormat
        pixelFormat[4] = 32; // bits-per-pixel
        pixelFormat[5] = 24; // depth
        pixelFormat[6] = 0; // big-endian-flag = false (little-endian)
        pixelFormat[7] = 1; // true-colour-flag = true
        BinaryPrimitives.WriteUInt16BigEndian(pixelFormat.AsSpan(8, 2), 255); // red-max
        BinaryPrimitives.WriteUInt16BigEndian(pixelFormat.AsSpan(10, 2), 255); // green-max
        BinaryPrimitives.WriteUInt16BigEndian(pixelFormat.AsSpan(12, 2), 255); // blue-max
        pixelFormat[14] = 0; // red-shift
        pixelFormat[15] = 8; // green-shift
        pixelFormat[16] = 16; // blue-shift
        await WriteRawAsync(pixelFormat, ct).ConfigureAwait(false);

        // 6. SetEncodings (ZRLE, CopyRect, Raw, ExtendedDesktopSize, DesktopSize)
        int[] encodings = [EncodingZrle, EncodingCopyRect, EncodingRaw, PseudoExtendedDesktopSize, PseudoDesktopSize];
        var encMsg = new byte[4 + (encodings.Length * 4)];
        encMsg[0] = 2; // SetEncodings
        BinaryPrimitives.WriteUInt16BigEndian(encMsg.AsSpan(2, 2), (ushort)encodings.Length);
        for (var i = 0; i < encodings.Length; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(encMsg.AsSpan(4 + (i * 4), 4), encodings[i]);
        }

        await WriteRawAsync(encMsg, ct).ConfigureAwait(false);

        // 7. Request initial full framebuffer and start pump loop
        await SendFramebufferUpdateRequestAsync(incremental: false, 0, 0, width, height, ct).ConfigureAwait(false);
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async Task SendPointerEventAsync(int x, int y, byte buttonMask, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var w = Math.Max(1, Framebuffer.Width);
        var h = Math.Max(1, Framebuffer.Height);
        var cx = (ushort)Math.Clamp(x, 0, w - 1);
        var cy = (ushort)Math.Clamp(y, 0, h - 1);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = 5; // PointerEvent
            _writeScratch[1] = buttonMask;
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(2, 2), cx);
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(4, 2), cy);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 6), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SendKeyEventAsync(uint keySym, bool down, CancellationToken cancellationToken = default)
    {
        if (keySym == 0 || Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = 4; // KeyEvent
            _writeScratch[1] = (byte)(down ? 1 : 0);
            _writeScratch[2] = 0;
            _writeScratch[3] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(_writeScratch.AsSpan(4, 4), keySym);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Sends a string as sequential Unicode KeySym press/release pairs in a single coalesced write.</summary>
    public async Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text) || Volatile.Read(ref _disposed) != 0) return;
        var maxBytes = text.Length * 16;
        var buf = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var offset = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                var sym = RfbKeySyms.FromRune(rune);
                if (sym == 0) continue;
                buf[offset] = 4;
                buf[offset + 1] = 1;
                buf[offset + 2] = 0;
                buf[offset + 3] = 0;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset + 4, 4), sym);
                offset += 8;

                buf[offset] = 4;
                buf[offset + 1] = 0;
                buf[offset + 2] = 0;
                buf[offset + 3] = 0;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset + 4, 4), sym);
                offset += 8;
            }

            if (offset > 0)
            {
                await WriteRawAsync(buf.AsMemory(0, offset), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public Task SendClientCutTextAsync(string text, CancellationToken cancellationToken = default)
    {
        var latin1 = Encoding.Latin1.GetBytes(text ?? string.Empty);
        var msg = new byte[8 + latin1.Length];
        msg[0] = 6; // ClientCutText
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), (uint)latin1.Length);
        latin1.CopyTo(msg.AsSpan(8));
        return WriteRawAsync(msg, cancellationToken);
    }

    /// <summary>Requests a dynamic remote framebuffer resize via RFB <c>SetDesktopSize</c> (message 251).</summary>
    public Task RequestDesktopSizeAsync(int width, int height, CancellationToken cancellationToken = default)
    {
        if (!_supportsExtendedDesktopSize) return Task.CompletedTask;
        var w = Math.Clamp(width, 640, 2560);
        var h = Math.Clamp(height, 480, 1600);
        w -= w % 2;
        h -= h % 2;
        if (w == Framebuffer.Width && h == Framebuffer.Height) return Task.CompletedTask;

        // Message 251: 1B type + 1B pad + 2B w + 2B h + 1B numScreens + 1B pad + 16B screen descriptor
        var msg = new byte[24];
        msg[0] = 251;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), (ushort)h);
        msg[6] = 1; // 1 screen
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8, 4), _primaryScreenId);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(12, 2), 0); // x
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(14, 2), 0); // y
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(16, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(18, 2), (ushort)h);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(20, 4), 0); // flags
        return WriteRawAsync(msg, cancellationToken);
    }

    private async Task SendFramebufferUpdateRequestAsync(bool incremental, int x, int y, int width, int height, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = 3; // FramebufferUpdateRequest
            _writeScratch[1] = (byte)(incremental ? 1 : 0);
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(2, 2), (ushort)Math.Max(0, x));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(4, 2), (ushort)Math.Max(0, y));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(6, 2), (ushort)Math.Max(1, width));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(8, 2), (ushort)Math.Max(1, height));
            await _output.WriteAsync(_writeScratch.AsMemory(0, 10), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        string? disconnectReason = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await ReadExactAsync(_msgScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                switch (_msgScratch[0])
                {
                    case 0: // FramebufferUpdate
                        await HandleFramebufferUpdateAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case 1: // SetColourMapEntries
                        await SkipColourMapEntriesAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case 2: // Bell
                        break;
                    case 3: // ServerCutText
                        await HandleServerCutTextAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        throw new IOException($"Unknown RFB server message type {_msgScratch[0]}.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
        {
            disconnectReason = ex.Message;
        }
        finally
        {
            Disconnected?.Invoke(disconnectReason);
        }
    }

    private async Task HandleFramebufferUpdateAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 3), cancellationToken).ConfigureAwait(false);
        var rectCount = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(1, 2));
        var resized = false;

        for (var i = 0; i < rectCount; i++)
        {
            await ReadExactAsync(_msgScratch.AsMemory(0, 12), cancellationToken).ConfigureAwait(false);
            var rx = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(0, 2));
            var ry = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(2, 2));
            var rw = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(4, 2));
            var rh = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(6, 2));
            var encoding = BinaryPrimitives.ReadInt32BigEndian(_msgScratch.AsSpan(8, 4));

            switch (encoding)
            {
                case EncodingRaw:
                {
                    var byteLen = rw * rh * 4;
                    if (byteLen > 0)
                    {
                        var raw = ArrayPool<byte>.Shared.Rent(byteLen);
                        try
                        {
                            await ReadExactAsync(raw.AsMemory(0, byteLen), cancellationToken).ConfigureAwait(false);
                            Framebuffer.WriteRawRect(rx, ry, rw, rh, raw.AsSpan(0, byteLen));
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(raw);
                        }
                    }

                    break;
                }
                case EncodingCopyRect:
                {
                    await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                    var sx = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(0, 2));
                    var sy = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(2, 2));
                    Framebuffer.CopyRect(rx, ry, rw, rh, sx, sy);
                    break;
                }
                case EncodingZrle:
                {
                    await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                    var compressedLen = BinaryPrimitives.ReadInt32BigEndian(_msgScratch.AsSpan(0, 4));
                    if (compressedLen < 0 || compressedLen > 64 * 1024 * 1024)
                    {
                        throw new InvalidDataException($"Invalid ZRLE length {compressedLen}.");
                    }

                    var compressed = ArrayPool<byte>.Shared.Rent(compressedLen);
                    try
                    {
                        await ReadExactAsync(compressed.AsMemory(0, compressedLen), cancellationToken).ConfigureAwait(false);
                        _zrle.DecodeRect(compressed, 0, compressedLen, rx, ry, rw, rh, Framebuffer);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(compressed);
                    }

                    break;
                }
                case PseudoDesktopSize:
                {
                    if (rw > 0 && rh > 0)
                    {
                        Framebuffer.Resize(rw, rh);
                        resized = true;
                    }

                    break;
                }
                case PseudoExtendedDesktopSize:
                {
                    _supportsExtendedDesktopSize = true;
                    await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                    var screenCount = _msgScratch[0];
                    if (screenCount > 0)
                    {
                        var screensBuf = ArrayPool<byte>.Shared.Rent(screenCount * 16);
                        try
                        {
                            await ReadExactAsync(screensBuf.AsMemory(0, screenCount * 16), cancellationToken).ConfigureAwait(false);
                            _primaryScreenId = BinaryPrimitives.ReadUInt32BigEndian(screensBuf.AsSpan(0, 4));
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(screensBuf);
                        }
                    }

                    if (rw > 0 && rh > 0 && (rw != Framebuffer.Width || rh != Framebuffer.Height))
                    {
                        Framebuffer.Resize(rw, rh);
                        resized = true;
                    }

                    break;
                }
                default:
                    throw new IOException($"Unsupported RFB rectangle encoding {encoding}.");
            }
        }

        Framebuffer.CommitFrame();
        if (resized)
        {
            DesktopResized?.Invoke(Framebuffer.Width, Framebuffer.Height);
        }

        FrameUpdated?.Invoke();

        // Request next update immediately (non-incremental right after a resize to repopulate pixels).
        await SendFramebufferUpdateRequestAsync(
            incremental: !resized,
            0,
            0,
            Framebuffer.Width,
            Framebuffer.Height,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SkipColourMapEntriesAsync(CancellationToken cancellationToken)
    {
        var hdr = new byte[5];
        await ReadExactAsync(hdr, cancellationToken).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(3, 2));
        if (count > 0)
        {
            var skip = new byte[count * 6];
            await ReadExactAsync(skip, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleServerCutTextAsync(CancellationToken cancellationToken)
    {
        var hdr = new byte[7];
        await ReadExactAsync(hdr, cancellationToken).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(3, 4));
        if (len == 0) return;
        if (len > 4 * 1024 * 1024)
        {
            throw new InvalidDataException($"ServerCutText length {len} exceeds maximum.");
        }

        var textBytes = new byte[len];
        await ReadExactAsync(textBytes, cancellationToken).ConfigureAwait(false);
        // TigerVNC sends UTF-8 or Latin-1; UTF-8 decode handles ASCII/UTF-8 seamlessly.
        var text = Encoding.UTF8.GetString(textBytes);
        ServerClipboardReceived?.Invoke(text);
    }

    private async Task<string> ReadReasonStringAsync(CancellationToken cancellationToken)
    {
        var lenBuf = new byte[4];
        await ReadExactAsync(lenBuf, cancellationToken).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len == 0 || len > 4096) return "unknown";
        var buf = new byte[len];
        await ReadExactAsync(buf, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buf);
    }

    private async ValueTask ReadExactAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var avail = _readBufLen - _readBufPos;
            if (avail > 0)
            {
                var take = Math.Min(avail, buffer.Length - offset);
                _readBuf.AsMemory(_readBufPos, take).CopyTo(buffer[offset..]);
                _readBufPos += take;
                offset += take;
                continue;
            }

            // Bypass internal buffer for large payloads (Raw/ZRLE rect bodies) to avoid an extra copy.
            if (buffer.Length - offset >= _readBuf.Length)
            {
                var direct = await _input.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
                if (direct <= 0)
                {
                    throw new EndOfStreamException("RFB stream closed by peer.");
                }

                offset += direct;
                continue;
            }

            var filled = await _input.ReadAsync(_readBuf.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (filled <= 0)
            {
                throw new EndOfStreamException("RFB stream closed by peer.");
            }

            _readBufPos = 0;
            _readBufLen = filled;
        }
    }

    private async Task WriteRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            await _output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); }
            catch (Exception) { }
        }

        _zrle.Dispose();
        _writeGate.Dispose();
        _cts.Dispose();
    }
}
