using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Text;
using Octopus.Remote.Desktop;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class RfbClientTests
{
    [Fact]
    public async Task Handshake_Raw_CopyRect_Zrle_Resize_And_Clipboard_WorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        await using var client = new RfbClient(s2c.Reader.AsStream(), c2s.Writer.AsStream());
        var serverTask = RunFakeVncServerAsync(c2s.Reader.AsStream(), s2c.Writer.AsStream(), ct);

        string? clipboard = null;
        var frameCount = 0;
        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ServerClipboardReceived += text => clipboard = text;
        client.FrameUpdated += () =>
        {
            if (Interlocked.Increment(ref frameCount) >= 3)
            {
                frameReady.TrySetResult();
            }
        };

        await client.ConnectAsync(ct);
        Assert.Equal("Octopus Cloud", client.DesktopName);

        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(16, client.Framebuffer.Width);
        Assert.Equal(16, client.Framebuffer.Height);
        Assert.True(client.SupportsRemoteResize);

        var pixels = Array.Empty<byte>();
        Assert.True(client.Framebuffer.TryCopySnapshot(ref pixels, out var w, out var h, out _));
        Assert.Equal(16, w);
        Assert.Equal(16, h);

        // Pixel (0, 0) was written by Raw red (255, 10, 20)
        Assert.Equal(255, pixels[0]);
        Assert.Equal(10, pixels[1]);
        Assert.Equal(20, pixels[2]);
        Assert.Equal(255, pixels[3]);

        // Pixel (8, 0) was copied from (0, 0) via CopyRect
        var copyOffset = 8 * 4;
        Assert.Equal(255, pixels[copyOffset]);
        Assert.Equal(10, pixels[copyOffset + 1]);
        Assert.Equal(20, pixels[copyOffset + 2]);

        // Pixel (0, 8) was painted by ZRLE solid tile green (30, 200, 40)
        var zrleOffset = (8 * 16) * 4;
        Assert.Equal(30, pixels[zrleOffset]);
        Assert.Equal(200, pixels[zrleOffset + 1]);
        Assert.Equal(40, pixels[zrleOffset + 2]);

        // Send pointer, key, clipboard, and desktop resize messages
        await client.SendPointerEventAsync(4, 5, 1, ct);
        await client.SendKeyEventAsync(RfbKeySyms.Return, down: true, ct);
        await client.SendTextAsync("A中", ct);
        await client.SendClientCutTextAsync("hello", ct);
        await client.RequestDesktopSizeAsync(1024, 768, ct);

        Assert.Equal("server-clip", clipboard);

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public void RfbKeySyms_MapsCommonKeysAndUnicode()
    {
        Assert.Equal(RfbKeySyms.Return, RfbKeySyms.FromKeyName("Enter"));
        Assert.Equal(RfbKeySyms.Escape, RfbKeySyms.FromKeyName("Escape"));
        Assert.Equal(RfbKeySyms.ControlL, RfbKeySyms.FromKeyName("ControlLeft"));
        Assert.Equal('a', RfbKeySyms.FromKeyName("KeyA"));
        Assert.Equal('5', RfbKeySyms.FromKeyName("Digit5"));
        Assert.Equal(0x0100_4E2Du, RfbKeySyms.FromRune(new Rune('中')));
    }

    [Fact]
    public void RfbFramebuffer_DirtyRowsOnlyCopiesChangedRows_AndOverlapCopyRectIsExact()
    {
        var fb = new RfbFramebuffer();
        fb.Resize(16, 100);
        fb.CommitFrame();

        var consumerVer = -1L;
        var consumerSizeVer = -1L;
        var copiedRows = new List<int>();

        // Initial sync copies all 100 rows.
        Assert.True(fb.TryCopyDirtyRows(
            ref consumerVer,
            ref consumerSizeVer,
            (_, _) => { },
            (y, _) => copiedRows.Add(y),
            out var w,
            out var h));
        Assert.Equal(16, w);
        Assert.Equal(100, h);
        Assert.Equal(100, copiedRows.Count);

        // No-op when nothing changed.
        copiedRows.Clear();
        Assert.False(fb.TryCopyDirtyRows(
            ref consumerVer,
            ref consumerSizeVer,
            (_, _) => { },
            (y, _) => copiedRows.Add(y),
            out _,
            out _));
        Assert.Empty(copiedRows);

        // Small 4x3 fill at y=40..42 only copies 3 dirty rows!
        fb.FillRect(2, 40, 4, 3, 10, 20, 30);
        fb.CommitFrame();
        Assert.True(fb.TryCopyDirtyRows(
            ref consumerVer,
            ref consumerSizeVer,
            (_, _) => { },
            (y, _) => copiedRows.Add(y),
            out _,
            out _));
        Assert.Equal([40, 41, 42], copiedRows);

        // Overlapping downward CopyRect (y=40..42 -> y=41..43) must not overwrite source rows before reading.
        fb.FillRect(0, 40, 2, 1, 111, 0, 0);
        fb.FillRect(0, 41, 2, 1, 222, 0, 0);
        fb.CopyRect(0, 41, 2, 2, 0, 40);
        var snap = Array.Empty<byte>();
        Assert.True(fb.TryCopySnapshot(ref snap, out _, out _, out _));
        Assert.Equal(111, snap[41 * 16 * 4]);
        Assert.Equal(222, snap[42 * 16 * 4]);
    }

    private static async Task RunFakeVncServerAsync(Stream fromClient, Stream toClient, CancellationToken ct)
    {
        // 1. Banner
        await toClient.WriteAsync("RFB 003.008\n"u8.ToArray(), ct);
        var ver = new byte[12];
        await fromClient.ReadExactlyAsync(ver, ct);

        // 2. SecurityType None (1) + OK
        await toClient.WriteAsync(new byte[] { 1, 1 }, ct);
        var chosen = new byte[1];
        await fromClient.ReadExactlyAsync(chosen, ct);
        Assert.Equal(1, chosen[0]);
        await toClient.WriteAsync(new byte[4], ct); // SecurityResult = OK

        // 3. ClientInit
        var shared = new byte[1];
        await fromClient.ReadExactlyAsync(shared, ct);

        // 4. ServerInit (8x8 initially, name "Octopus Cloud")
        var nameBytes = Encoding.UTF8.GetBytes("Octopus Cloud");
        var init = new byte[24 + nameBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20, 4), (uint)nameBytes.Length);
        nameBytes.CopyTo(init.AsSpan(24));
        await toClient.WriteAsync(init, ct);

        // 5. Read SetPixelFormat (20 bytes) + SetEncodings (4 + 5*4 = 24 bytes) + initial FBUpdateReq (10 bytes)
        await fromClient.ReadExactlyAsync(new byte[20], ct);
        await fromClient.ReadExactlyAsync(new byte[24], ct);
        await fromClient.ReadExactlyAsync(new byte[10], ct);

        // Frame 1: ExtendedDesktopSize resize to 16x16
        var ext = new byte[4 + 12 + 4 + 16];
        ext[0] = 0; // FramebufferUpdate
        BinaryPrimitives.WriteUInt16BigEndian(ext.AsSpan(2, 2), 1); // 1 rect
        BinaryPrimitives.WriteUInt16BigEndian(ext.AsSpan(8, 2), 16); // w
        BinaryPrimitives.WriteUInt16BigEndian(ext.AsSpan(10, 2), 16); // h
        BinaryPrimitives.WriteInt32BigEndian(ext.AsSpan(12, 4), -308); // ExtendedDesktopSize
        ext[16] = 1; // 1 screen
        BinaryPrimitives.WriteUInt32BigEndian(ext.AsSpan(20, 4), 7); // screen id
        await toClient.WriteAsync(ext, ct);

        await fromClient.ReadExactlyAsync(new byte[10], ct); // next FBUpdateReq

        // Frame 2: Raw 4x4 red at (0,0) + CopyRect to (8,0) + ServerCutText
        var rawPixels = new byte[4 * 4 * 4];
        for (var i = 0; i < rawPixels.Length; i += 4)
        {
            rawPixels[i] = 255;
            rawPixels[i + 1] = 10;
            rawPixels[i + 2] = 20;
            rawPixels[i + 3] = 0;
        }

        using (var ms = new MemoryStream())
        {
            ms.Write([0, 0, 0, 2]); // FBUpdate, 2 rects
            // Rect 1: Raw (0,0,4,4)
            WriteRectHeader(ms, 0, 0, 4, 4, 0);
            ms.Write(rawPixels);
            // Rect 2: CopyRect (8,0,4,4) from (0,0)
            WriteRectHeader(ms, 8, 0, 4, 4, 1);
            ms.Write([0, 0, 0, 0]);
            await toClient.WriteAsync(ms.ToArray(), ct);
        }

        // Send ServerCutText "server-clip"
        var clipBytes = Encoding.UTF8.GetBytes("server-clip");
        var cut = new byte[8 + clipBytes.Length];
        cut[0] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(cut.AsSpan(4, 4), (uint)clipBytes.Length);
        clipBytes.CopyTo(cut.AsSpan(8));
        await toClient.WriteAsync(cut, ct);

        await fromClient.ReadExactlyAsync(new byte[10], ct); // next FBUpdateReq

        // Frame 3: ZRLE solid green 8x8 tile at (0,8)
        byte[] zrlePayload;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write([1, 30, 200, 40]); // subencoding 1 (solid) + RGB
                zs.Flush();
            }

            zrlePayload = zms.ToArray();
        }

        using (var ms = new MemoryStream())
        {
            ms.Write([0, 0, 0, 1]);
            WriteRectHeader(ms, 0, 8, 8, 8, 16);
            var lenBuf = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(lenBuf, zrlePayload.Length);
            ms.Write(lenBuf);
            ms.Write(zrlePayload);
            await toClient.WriteAsync(ms.ToArray(), ct);
        }

        // Drain remaining client messages until EOF
        var sink = new byte[256];
        while (await fromClient.ReadAsync(sink, ct) > 0)
        {
        }
    }

    private static void WriteRectHeader(Stream s, int x, int y, int w, int h, int encoding)
    {
        var hdr = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(0, 2), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(2, 2), (ushort)y);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(4, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(6, 2), (ushort)h);
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(8, 4), encoding);
        s.Write(hdr);
    }
}
