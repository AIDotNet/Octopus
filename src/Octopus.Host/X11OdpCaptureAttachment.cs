using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;
using Octopus.Remote.Host;

namespace Octopus.Host;

/// <summary>
/// Linux native X11 (<c>libX11</c> + <c>libXdamage</c> + <c>libXtst</c>) desktop capture &amp; input host speaking
/// <b>Octopus Desktop Protocol v2 (ODP v2)</b>: event-driven dirty-rect capture via XDamage, 64×64 xxHash64
/// Persistent Tile Cache, <c>FrameAck</c> end-to-end backpressure, dynamic resize, and UTF-8 / PNG rich clipboard.
/// Falls back cleanly to RFB (<c>TcpDesktopAttachment</c>) if any X11 library is unavailable.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class X11OdpCaptureAttachment : IDesktopStreamAttachment
{
    private const int ZPixmap = 2;
    private const int DamageReportRawRectangles = 0;
    private const ulong AllPlanes = ~0UL;
    private const int IpcPrivate = 0;
    private const int IpcCreate0600 = 0x200 | 0x180; // IPC_CREAT | 0600
    private const int IpcRmid = 0;

    private readonly string _displayName;
    private readonly Action _onClosed;
    private readonly Action _onActivity;
    private readonly Pipe _clientInputPipe = new();
    private readonly PipeOutputStream _outputStream;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _x11Gate = new();
    private readonly SemaphoreSlim _clipboardPollSignal = new(0, 1);
    private readonly nint _rootWindow;
    private readonly int _damageEventBase;
    private readonly int _screen;
    private readonly XrandrDisplayResizer _resizer;

    private nint _display;
    private nint _damage;
    private nint _shmImage;
    private XShmSegmentInfo _shmInfo;
    private bool _shmSupported;
    private bool _shmAttached;
    private int _shmWidth;
    private int _shmHeight;
    private int _width;
    private int _height;
    private byte _lastButtonMask;
    private byte[] _framebuffer = [];
    private OdpEncoder? _encoder;
    private FfmpegH264Encoder? _h264Encoder;
    private int _consecutiveMotionFrames;
    private bool _needsIdleLosslessRefinement;
    private long _lastH264FrameTickMs;
    private long _lastUserInputTickMs;
    private bool _controlKeyDown;
    private string? _lastSyncedClipboardText;
    private int _disposed;

    private X11OdpCaptureAttachment(
        string sessionId,
        string displayName,
        nint display,
        int screen,
        nint rootWindow,
        nint damage,
        int damageEventBase,
        bool shmSupported,
        int width,
        int height,
        bool chromeRunning,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        Action onActivity)
    {
        SessionId = sessionId;
        _displayName = displayName;
        _display = display;
        _screen = screen;
        _rootWindow = rootWindow;
        _damage = damage;
        _damageEventBase = damageEventBase;
        _shmSupported = shmSupported;
        _width = width;
        _height = height;
        ChromeRunning = chromeRunning;
        _onClosed = onClosed;
        _onActivity = onActivity;
        _outputStream = new PipeOutputStream(onOutput);
        _resizer = new XrandrDisplayResizer(displayName);
    }

    public string SessionId { get; }
    public int Width => Volatile.Read(ref _width);
    public int Height => Volatile.Read(ref _height);
    public bool ChromeRunning { get; }
    public string Protocol => "odp2";

    public static X11OdpCaptureAttachment? TryCreate(
        string sessionId,
        string displayName,
        bool chromeRunning,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        Action onActivity)
    {
        if (!OperatingSystem.IsLinux()) return null;

        nint display = 0;
        nint damage = 0;
        try
        {
            _ = XInitThreads();
            X11ErrorTraps.Install();
            display = XOpenDisplay(displayName);
            if (display == 0) return null;
            X11ErrorTraps.Watch(display);

            if (XDamageQueryExtension(display, out var damageEventBase, out _) == 0)
            {
                CloseDisplay(display);
                return null;
            }

            if (XTestQueryExtension(display, out _, out _, out _, out _) == 0)
            {
                CloseDisplay(display);
                return null;
            }

            var screen = XDefaultScreen(display);
            var root = XRootWindow(display, screen);
            if (XGetWindowAttributes(display, root, out var attrs) == 0 || attrs.Width <= 0 || attrs.Height <= 0)
            {
                CloseDisplay(display);
                return null;
            }

            damage = XDamageCreate(display, root, DamageReportRawRectangles);
            if (damage == 0)
            {
                CloseDisplay(display);
                return null;
            }

            var shmSupported = false;
            try { shmSupported = XShmQueryExtension(display) != 0; }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }

            _ = XSync(display, discard: 0);
            return new X11OdpCaptureAttachment(
                sessionId,
                displayName,
                display,
                screen,
                root,
                damage,
                damageEventBase,
                shmSupported,
                attrs.Width,
                attrs.Height,
                chromeRunning,
                onOutput,
                onClosed,
                onActivity);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            if (damage != 0 && display != 0)
            {
                try { XDamageDestroy(display, damage); } catch { }
            }

            if (display != 0)
            {
                try { CloseDisplay(display); } catch { }
            }

            return null;
        }
    }

    public void Start() => _ = Task.Run(RunSessionAsync);

    public async ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty || Volatile.Read(ref _disposed) != 0) return;
        _onActivity();
        await _clientInputPipe.Writer.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunSessionAsync()
    {
        var ct = _cts.Token;
        try
        {
            using var inputStream = _clientInputPipe.Reader.AsStream();
            var hello = await OdpProtocol.ReadClientHelloAsync(inputStream, ct).ConfigureAwait(false);

            var cacheCapacity = Math.Clamp((int)hello.TileCacheCapacity, OdpTileCache.MinCapacity, OdpTileCache.MaxCapacity);
            _encoder = new OdpEncoder(cacheCapacity);

            var serverCaps = OdpCapabilities.TileCache
                | OdpCapabilities.ZlibTile
                | (hello.Capabilities & OdpCapabilities.FrameAck)
                | OdpCapabilities.RichClipboard
                | OdpCapabilities.DynamicResize;

            if ((hello.Capabilities & OdpCapabilities.H264Stream) != 0 && FfmpegH264Encoder.IsAvailable)
            {
                _h264Encoder = new FfmpegH264Encoder();
                serverCaps |= OdpCapabilities.H264Stream;
            }

            await _encoder.WriteServerHelloAsync(
                _outputStream,
                _width,
                _height,
                "Octopus Cloud",
                serverCaps,
                ct).ConfigureAwait(false);

            // Start client control/input pump in parallel with XDamage capture loop and X11 clipboard monitor.
            var inputTask = Task.Run(() => PumpClientMessagesAsync(inputStream, ct), CancellationToken.None);
            var captureTask = Task.Run(() => PumpCaptureLoopAsync(ct), CancellationToken.None);
            var clipboardTask = Task.Run(() => PumpClipboardMonitorAsync(ct), CancellationToken.None);

            var first = await Task.WhenAny(inputTask, captureTask).ConfigureAwait(false);
            if (!ct.IsCancellationRequested)
            {
                var role = ReferenceEquals(first, captureTask) ? "capture" : "input";
                if (first.IsFaulted && first.Exception is { } agg)
                {
                    var inner = agg.GetBaseException();
                    Console.Error.WriteLine($"[octopus-host] ODP desktop session {SessionId} {role} loop failed: {inner.GetType().Name}: {inner.Message}");
                }
                else if (ReferenceEquals(first, captureTask))
                {
                    Console.Error.WriteLine($"[octopus-host] ODP desktop session {SessionId} capture loop stopped.");
                }
            }

            await _cts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(inputTask, captureTask, clipboardTask).ConfigureAwait(false); }
            catch (Exception) { }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[octopus-host] ODP desktop session {SessionId} closed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        finally
        {
            await DisposeAsync().ConfigureAwait(false);
            _onClosed();
        }
    }

    private async Task PumpCaptureLoopAsync(CancellationToken ct)
    {
        // Outlives one iteration on purpose: X11 reports damage once, so it is cleared only after a frame was sent.
        var damage = new OdpDamageAccumulator();
        damage.MarkFullFrame();

        while (!ct.IsCancellationRequested)
        {
            var frameStartTs = Stopwatch.GetTimestamp();
            var encoder = _encoder;
            if (encoder is null) break;

            // Check for X11 display size changes + drain XDamage events.
            var resized = false;
            var newW = _width;
            var newH = _height;

            lock (_x11Gate)
            {
                if (!IsDisplayUsable)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        Console.Error.WriteLine($"[octopus-host] ODP desktop session {SessionId} lost X11 display {_displayName}.");
                    }

                    break;
                }
                if (XGetWindowAttributes(_display, _rootWindow, out var attrs) != 0
                    && attrs.Width > 0
                    && attrs.Height > 0
                    && (attrs.Width != _width || attrs.Height != _height))
                {
                    _width = attrs.Width;
                    _height = attrs.Height;
                    newW = _width;
                    newH = _height;
                    resized = true;
                    damage.MarkFullFrame();
                    ReleaseShmLocked();
                }

                DrainDamageEventsLocked(damage);
            }

            if (resized)
            {
                encoder.ResetCache();
                _h264Encoder?.Reset();
                _consecutiveMotionFrames = 0;
                _needsIdleLosslessRefinement = false;
                await encoder.WriteResizeAsync(_outputStream, newW, newH, ct).ConfigureAwait(false);
            }

            if (damage.HasDamage)
            {
                // Keep draining damage, including resizes, without capturing or encoding stale pixels.
                if (encoder.ShouldThrottleFrame())
                {
                    await WaitRemainingFrameBudgetAsync(frameStartTs, encoder.TargetFps, ct).ConfigureAwait(false);
                    continue;
                }

                var w = _width;
                var h = _height;
                var neededBytes = w * h * 4;
                if (_framebuffer.Length != neededBytes)
                {
                    _framebuffer = new byte[neededBytes];
                    damage.MarkFullFrame();
                }

                if (!damage.TryGetBounds(w, h, out var capture))
                {
                    // Everything pending lies outside the screen.
                    damage.Clear();
                    await WaitRemainingFrameBudgetAsync(frameStartTs, encoder.TargetFps, ct).ConfigureAwait(false);
                    continue;
                }

                var dirtyAreaRatio = (double)(capture.W * capture.H) / Math.Max(1, w * h);
                _consecutiveMotionFrames = !damage.IsFullFrame && _h264Encoder is not null && dirtyAreaRatio >= 0.30
                    ? _consecutiveMotionFrames + 1 : 0;
                var video = _consecutiveMotionFrames >= 2 ? _h264Encoder : null;
                // Select the capture region first. A video frame needs the entire screen, not two successive X11 reads.
                var (capX, capY, capW, capH) = video is null ? capture : (0, 0, w, h);
                if (CaptureRegionToFramebuffer(capX, capY, capW, capH, w, h))
                {
                    var sentH264 = false;
                    if (video is not null)
                    {
                        var started = Stopwatch.GetTimestamp();
                        var encodedUnit = await video.EncodeFrameAsync(
                            _framebuffer.AsMemory(0, neededBytes), w, h, encoder.JpegQuality, ct).ConfigureAwait(false);
                        if (encodedUnit is { } unit && unit.AnnexB.Length > 0)
                        {
                            await encoder.WriteH264FrameAsync(
                                _outputStream, 0, 0, w, h, unit.AnnexB, unit.IsKeyFrame, Stopwatch.GetElapsedTime(started), ct).ConfigureAwait(false);
                            _lastH264FrameTickMs = Environment.TickCount64;
                            _needsIdleLosslessRefinement = true;
                            sentH264 = true;
                        }
                    }

                    if (!sentH264)
                    {
                        await encoder.EncodeFrameAsync(
                            _outputStream,
                            _framebuffer.AsMemory(0, neededBytes),
                            w,
                            h,
                            damage.Rects,
                            forceLossless: false,
                            ct).ConfigureAwait(false);
                    }

                    damage.Clear();
                }
            }
            else if (_needsIdleLosslessRefinement
                && Environment.TickCount64 - _lastH264FrameTickMs >= 250
                && !encoder.ShouldThrottleFrame())
            {
                // MS-RDPEGFX Progressive-style idle lossless refinement: sharpen text to 100% lossless clarity once motion settles.
                _consecutiveMotionFrames = 0;
                var w = _width;
                var h = _height;
                var neededBytes = w * h * 4;
                if (_framebuffer.Length == neededBytes && CaptureRegionToFramebuffer(0, 0, w, h, w, h))
                {
                    await encoder.EncodeFrameAsync(
                        _outputStream,
                        _framebuffer.AsMemory(0, neededBytes),
                        w,
                        h,
                        ReadOnlyMemory<(int X, int Y, int W, int H)>.Empty,
                        forceLossless: true,
                        ct).ConfigureAwait(false);
                    _needsIdleLosslessRefinement = false;
                }
            }

            await WaitRemainingFrameBudgetAsync(frameStartTs, encoder.TargetFps, ct).ConfigureAwait(false);
        }
    }

    private static Task WaitRemainingFrameBudgetAsync(long frameStartTs, int targetFps, CancellationToken ct)
    {
        var remainingMs = (1000d / targetFps) - Stopwatch.GetElapsedTime(frameStartTs).TotalMilliseconds;
        return remainingMs > 0 ? Task.Delay((int)Math.Ceiling(remainingMs), ct) : Task.CompletedTask;
    }

    private unsafe void DrainDamageEventsLocked(OdpDamageAccumulator damage)
    {
        var hadDamage = false;
        var evBuf = stackalloc byte[192];
        while (IsDisplayUsable && XPending(_display) > 0)
        {
            _ = XNextEvent(_display, evBuf);
            var evType = *(int*)evBuf;
            if (evType == _damageEventBase)
            {
                // XDamageNotifyEvent layout on LP64: type(0), serial(8), send_event(16), display(24), drawable(32),
                // damage(40), level(48), more(52), timestamp(56), area{short x(64), y(66), ushort w(68), h(70)}.
                var x = *(short*)(evBuf + 64);
                var y = *(short*)(evBuf + 66);
                var w = *(ushort*)(evBuf + 68);
                var h = *(ushort*)(evBuf + 70);
                if (w > 0 && h > 0)
                {
                    damage.Add(x, y, w, h);
                    hadDamage = true;
                }
            }
        }

        if (hadDamage && _damage != 0 && IsDisplayUsable)
        {
            XDamageSubtract(_display, _damage, 0, 0);
        }
    }

    private unsafe bool CaptureRegionToFramebuffer(int x, int y, int width, int height, int fbW, int fbH)
    {
        lock (_x11Gate)
        {
            if (!IsDisplayUsable) return false;

            // Fast path: MIT-SHM zero-copy shared memory capture (eliminates Unix socket copy + XImage malloc/free per frame).
            if (_shmSupported && EnsureShmImageLocked(fbW, fbH)
                && XShmGetImage(_display, _rootWindow, _shmImage, 0, 0, AllPlanes) != 0)
            {
                var shmImg = *(XImageNative*)_shmImage;
                if (shmImg.Data != 0 && shmImg.BitsPerPixel == 32)
                {
                    CopyImageRegionToFramebuffer(shmImg, srcOriginX: x, srcOriginY: y, dstX: x, dstY: y, width, height, fbW, fbH);
                    return true;
                }
            }

            if (!IsDisplayUsable) return false;

            // Fallback path: XGetImage over Unix domain socket for dirty bounding box only.
            var imgPtr = XGetImage(_display, _rootWindow, x, y, (uint)width, (uint)height, AllPlanes, ZPixmap);
            if (imgPtr == 0) return false;

            try
            {
                var img = *(XImageNative*)imgPtr;
                if (img.Data == 0 || img.BitsPerPixel != 32 || img.Width <= 0 || img.Height <= 0)
                {
                    return false;
                }

                CopyImageRegionToFramebuffer(img, srcOriginX: 0, srcOriginY: 0, dstX: x, dstY: y, Math.Min(img.Width, width), Math.Min(img.Height, height), fbW, fbH);
                return true;
            }
            finally
            {
                _ = XDestroyImage(imgPtr);
            }
        }
    }

    private unsafe void CopyImageRegionToFramebuffer(
        XImageNative img,
        int srcOriginX,
        int srcOriginY,
        int dstX,
        int dstY,
        int width,
        int height,
        int fbW,
        int fbH)
    {
        var copyW = Math.Min(width, fbW - dstX);
        var copyH = Math.Min(height, fbH - dstY);
        if (copyW <= 0 || copyH <= 0) return;

        var isBgrx = img.RedMask == 0x00FF_0000UL && img.BlueMask == 0x0000_00FFUL;
        var dstStride = fbW * 4;
        var rowBytes = copyW * 4;
        var srcBase = (byte*)img.Data;

        for (var row = 0; row < copyH; row++)
        {
            var srcRow = new ReadOnlySpan<byte>(srcBase + ((srcOriginY + row) * img.BytesPerLine) + (srcOriginX * 4), rowBytes);
            var dstSlice = _framebuffer.AsSpan(((dstY + row) * dstStride) + (dstX * 4), rowBytes);
            if (isBgrx)
            {
                // AVX2 / NEON SIMD BGRX -> RGBA8888 conversion (8 pixels per instruction on AVX2, 4 on NEON).
                RfbPixelUtils.ConvertBgrxToRgba(srcRow, dstSlice);
            }
            else
            {
                srcRow.CopyTo(dstSlice);
                RfbPixelUtils.ForceOpaqueAlphaInPlace(dstSlice);
            }
        }
    }

    private unsafe bool EnsureShmImageLocked(int width, int height)
    {
        if (_shmAttached && _shmImage != 0 && _shmWidth == width && _shmHeight == height)
        {
            return true;
        }

        ReleaseShmLocked();

        var visual = XDefaultVisual(_display, _screen);
        var depth = (uint)XDefaultDepth(_display, _screen);
        _shmInfo = default;

        var imgPtr = XShmCreateImage(_display, visual, depth, ZPixmap, 0, ref _shmInfo, (uint)width, (uint)height);
        if (imgPtr == 0) return false;

        var img = *(XImageNative*)imgPtr;
        var bytes = (nuint)(img.BytesPerLine * img.Height);
        if (bytes == 0)
        {
            _ = XDestroyImage(imgPtr);
            return false;
        }

        var shmId = ShmGet(IpcPrivate, bytes, IpcCreate0600);
        if (shmId < 0)
        {
            _ = XDestroyImage(imgPtr);
            return false;
        }

        var shmAddr = ShmAt(shmId, 0, 0);
        if (shmAddr == -1 || shmAddr == 0)
        {
            _ = ShmCtl(shmId, IpcRmid, 0);
            _ = XDestroyImage(imgPtr);
            return false;
        }

        _shmInfo.ShmId = shmId;
        _shmInfo.ShmAddr = shmAddr;
        _shmInfo.ReadOnly = 0;
        ((XImageNative*)imgPtr)->Data = shmAddr;

        // The server reports a refused attach (for example no shared IPC namespace) only on the next round trip.
        X11ErrorTraps.ResetLastError();
        if (XShmAttach(_display, ref _shmInfo) == 0
            || !IsDisplayUsable
            || XSync(_display, discard: 0) == 0
            || !IsDisplayUsable
            || X11ErrorTraps.LastError != 0)
        {
            _shmSupported = false;
            _ = ShmDt(shmAddr);
            _shmInfo = default;
            _ = ShmCtl(shmId, IpcRmid, 0);
            ((XImageNative*)imgPtr)->Data = 0;
            _ = XDestroyImage(imgPtr);
            return false;
        }

        // Mark segment for automatic kernel cleanup as soon as both processes detach or exit (prevents container IPC leaks).
        _ = ShmCtl(shmId, IpcRmid, 0);
        _shmImage = imgPtr;
        _shmAttached = true;
        _shmWidth = width;
        _shmHeight = height;
        return true;
    }

    private unsafe void ReleaseShmLocked()
    {
        if (_shmAttached && _display != 0)
        {
            if (IsDisplayUsable) _ = XShmDetach(_display, ref _shmInfo);
            _shmAttached = false;
        }

        if (_shmImage != 0)
        {
            try
            {
                ((XImageNative*)_shmImage)->Data = 0;
                _ = XDestroyImage(_shmImage);
            }
            catch
            {
            }

            _shmImage = 0;
        }

        if (_shmInfo.ShmAddr != 0 && _shmInfo.ShmAddr != -1)
        {
            try { _ = ShmDt(_shmInfo.ShmAddr); } catch { }
            _shmInfo.ShmAddr = 0;
        }

        _shmWidth = 0;
        _shmHeight = 0;
    }

    private async Task PumpClientMessagesAsync(Stream input, CancellationToken ct)
    {
        var scratch = new byte[16];
        while (!ct.IsCancellationRequested)
        {
            var readType = await input.ReadAsync(scratch.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (readType <= 0) break;

            var msgType = (OdpClientMessageType)scratch[0];
            switch (msgType)
            {
                case OdpClientMessageType.FrameAck:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 10), ct).ConfigureAwait(false);
                    var frameId = BinaryPrimitives.ReadUInt32LittleEndian(scratch.AsSpan(0, 4));
                    var queueDepth = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(4, 2));
                    var rttMs = BinaryPrimitives.ReadUInt32LittleEndian(scratch.AsSpan(6, 4));
                    _encoder?.OnFrameAck(frameId, queueDepth, rttMs);
                    break;
                }
                case OdpClientMessageType.PointerEvent:
                {
                    // Matches OdpClient.SendPointerEventAsync layout: [x:u16][y:u16][buttonMask:u8]
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 5), ct).ConfigureAwait(false);
                    var x = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(0, 2));
                    var y = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(2, 2));
                    var buttonMask = scratch[4];
                    InjectPointerEvent(x, y, buttonMask);
                    break;
                }
                case OdpClientMessageType.KeyEvent:
                {
                    // Matches OdpClient.SendKeyEventAsync layout: [keySym:u32][down:u8]
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 5), ct).ConfigureAwait(false);
                    var keySym = BinaryPrimitives.ReadUInt32LittleEndian(scratch.AsSpan(0, 4));
                    var down = scratch[4] != 0;
                    InjectKeyEvent(keySym, down);
                    break;
                }
                case OdpClientMessageType.TextEvent:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var len = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(0, 4));
                    if (len is < 0 or > 65536) throw new InvalidDataException($"Invalid ODP text length {len}.");
                    if (len > 0)
                    {
                        var buf = ArrayPool<byte>.Shared.Rent(len);
                        try
                        {
                            await input.ReadExactlyAsync(buf.AsMemory(0, len), ct).ConfigureAwait(false);
                            var text = Encoding.UTF8.GetString(buf, 0, len);
                            await InjectTextAsync(text, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }

                    break;
                }
                case OdpClientMessageType.RequestResize:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var reqW = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(0, 2));
                    var reqH = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(2, 2));
                    _ = ApplyResizeAsync(reqW, reqH, ct);
                    break;
                }
                case OdpClientMessageType.ClipboardText:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var len = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(0, 4));
                    if (len is < 0 or > OdpProtocol.MaxPayloadBytes) throw new InvalidDataException($"Invalid ODP clipboard text length {len}.");
                    var buf = new byte[len];
                    if (len > 0) await input.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
                    Volatile.Write(ref _lastSyncedClipboardText, Encoding.UTF8.GetString(buf));
                    await WriteXClipAsync(mimeType: null, buf, ct).ConfigureAwait(false);
                    break;
                }
                case OdpClientMessageType.ClipboardImage:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var len = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(0, 4));
                    if (len is < 0 or > OdpProtocol.MaxPayloadBytes) throw new InvalidDataException($"Invalid ODP clipboard image length {len}.");
                    var buf = new byte[len];
                    if (len > 0) await input.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
                    await WriteXClipAsync("image/png", buf, ct).ConfigureAwait(false);
                    break;
                }
                case OdpClientMessageType.QualityHint:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 3), ct).ConfigureAwait(false);
                    _encoder?.SetQualityHint(scratch[0], BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(1, 2)));
                    break;
                }
                default:
                    throw new InvalidDataException($"Unknown ODP client message type {msgType}.");
            }
        }
    }

    private void InjectPointerEvent(int x, int y, byte buttonMask)
    {
        Volatile.Write(ref _lastUserInputTickMs, Environment.TickCount64);
        var releasedButton = (_lastButtonMask & ~buttonMask) != 0;
        lock (_x11Gate)
        {
            if (!IsDisplayUsable) return;
            _ = XTestFakeMotionEvent(_display, -1, x, y, 0);
            var changed = (byte)(buttonMask ^ _lastButtonMask);
            for (var bit = 0; bit < 7; bit++)
            {
                var mask = (byte)(1 << bit);
                if ((changed & mask) != 0)
                {
                    var isPress = (buttonMask & mask) != 0 ? 1 : 0;
                    _ = XTestFakeButtonEvent(_display, (uint)(bit + 1), isPress, 0);
                }
            }

            _lastButtonMask = buttonMask;
            _ = XFlush(_display);
        }

        if (releasedButton)
        {
            SignalClipboardCheck();
        }
    }

    private void InjectKeyEvent(uint keySym, bool down)
    {
        if (keySym == 0) return;
        Volatile.Write(ref _lastUserInputTickMs, Environment.TickCount64);
        if (keySym is RfbKeySyms.ControlL or RfbKeySyms.ControlR)
        {
            _controlKeyDown = down;
        }

        var mayHaveCopied = !down && _controlKeyDown && keySym is 'c' or 'C' or 'x' or 'X';
        lock (_x11Gate)
        {
            if (!IsDisplayUsable) return;
            var keycode = XKeysymToKeycode(_display, keySym);
            if (keycode == 0) return;
            _ = XTestFakeKeyEvent(_display, keycode, down ? 1 : 0, 0);
            _ = XFlush(_display);
        }

        if (mayHaveCopied)
        {
            SignalClipboardCheck();
        }
    }

    private async Task InjectTextAsync(string text, CancellationToken ct)
    {
        var allAscii = true;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7E || text[i] < 0x20)
            {
                allAscii = false;
                break;
            }
        }

        if (allAscii)
        {
            var shiftCode = GetKeycode(RfbKeySyms.ShiftL);
            foreach (var ch in text)
            {
                var sym = (uint)ch;
                var needShift = NeedsShift(ch);
                if (needShift && shiftCode != 0) InjectKeycode(shiftCode, down: true);
                InjectKeyEvent(sym, down: true);
                InjectKeyEvent(sym, down: false);
                if (needShift && shiftCode != 0) InjectKeycode(shiftCode, down: false);
            }

            return;
        }

        // For CJK / Emoji / non-ASCII Unicode, stage into X11 clipboard and trigger Ctrl+V.
        Volatile.Write(ref _lastSyncedClipboardText, text);
        await WriteXClipAsync(mimeType: null, Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
        InjectKeyEvent(RfbKeySyms.ControlL, down: true);
        InjectKeyEvent('v', down: true);
        InjectKeyEvent('v', down: false);
        InjectKeyEvent(RfbKeySyms.ControlL, down: false);
    }

    private uint GetKeycode(uint keySym)
    {
        lock (_x11Gate)
        {
            return !IsDisplayUsable ? 0u : XKeysymToKeycode(_display, keySym);
        }
    }

    private void InjectKeycode(uint keycode, bool down)
    {
        lock (_x11Gate)
        {
            if (!IsDisplayUsable || keycode == 0) return;
            _ = XTestFakeKeyEvent(_display, keycode, down ? 1 : 0, 0);
            _ = XFlush(_display);
        }
    }

    private static bool NeedsShift(char c) =>
        c is (>= 'A' and <= 'Z') or '!' or '@' or '#' or '$' or '%' or '^' or '&' or '*' or '(' or ')' or '_' or '+'
            or '{' or '}' or '|' or ':' or '"' or '<' or '>' or '?' or '~';

    private async Task ApplyResizeAsync(int width, int height, CancellationToken ct)
    {
        var w = Math.Clamp(width, 640, 2560);
        var h = Math.Clamp(height, 480, 1600);
        w -= w % 2;
        h -= h % 2;
        try
        {
            if (!await _resizer.ResizeAsync(w, h, ct).ConfigureAwait(false))
            {
                Console.Error.WriteLine($"[octopus-host] cloud desktop did not accept the size {w}x{h}");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The session ended while the display was being resized.
        }
    }

    private async Task WriteXClipAsync(string? mimeType, byte[] data, CancellationToken ct)
    {
        try
        {
            // Do not redirect stdout/stderr: xclip forks a background owner child that inherits pipes,
            // and leaving stdout/stderr unredirected lets WaitForExitAsync return as soon as the parent
            // has claimed the X11 CLIPBOARD selection (before a subsequent Ctrl+V is injected).
            // For plain text, omit -t so xclip advertises UTF8_STRING, STRING, TEXT and text/plain;charset=utf-8.
            var psi = new ProcessStartInfo
            {
                FileName = "xclip",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            psi.Environment["DISPLAY"] = _displayName;
            psi.ArgumentList.Add("-selection");
            psi.ArgumentList.Add("clipboard");
            if (!string.IsNullOrWhiteSpace(mimeType))
            {
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(mimeType);
            }

            psi.ArgumentList.Add("-i");
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                await proc.StandardInput.BaseStream.WriteAsync(data, ct).ConfigureAwait(false);
                proc.StandardInput.Close();
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(1500);
                try
                {
                    await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
        }
    }

    private void SignalClipboardCheck()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (_clipboardPollSignal.CurrentCount == 0)
            {
                _clipboardPollSignal.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task PumpClipboardMonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var recentlyActive = Environment.TickCount64 - Volatile.Read(ref _lastUserInputTickMs) < 5000;
            var delayMs = recentlyActive ? 600 : 2000;
            try
            {
                var signaled = await _clipboardPollSignal.WaitAsync(delayMs, ct).ConfigureAwait(false);
                if (signaled)
                {
                    // Give the target X11 app (Chrome/XFCE) a brief moment to claim CLIPBOARD after Ctrl+C or menu Copy.
                    await Task.Delay(90, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (_encoder is not { } encoder || !IsDisplayUsable) continue;
            var currentText = await ReadXClipTextAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(currentText)) continue;

            var previous = Volatile.Read(ref _lastSyncedClipboardText);
            if (string.Equals(currentText, previous, StringComparison.Ordinal)) continue;

            Volatile.Write(ref _lastSyncedClipboardText, currentText);
            try
            {
                await encoder.WriteClipboardTextAsync(_outputStream, currentText, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<string?> ReadXClipTextAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "xclip",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["DISPLAY"] = _displayName;
            psi.ArgumentList.Add("-selection");
            psi.ArgumentList.Add("clipboard");
            psi.ArgumentList.Add("-o");
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(1000);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(readCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(readCts.Token);
            try
            {
                await proc.WaitForExitAsync(readCts.Token).ConfigureAwait(false);
                var text = await stdoutTask.ConfigureAwait(false);
                _ = await stderrTask.ConfigureAwait(false);
                if (proc.ExitCode != 0 || text.Length == 0 || text.Length > 512 * 1024) return null;
                return text;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(); } catch { }
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>False once closed or once the X server is gone; no Xlib call may use the display after that.</summary>
    private bool IsDisplayUsable => _display != 0 && !X11ErrorTraps.IsBroken(_display);

    private static void CloseDisplay(nint display)
    {
        // A call on a lost connection can block forever, closing included. Leaking one dead connection when the
        // X server crashes is the lesser evil; its entry stays marked broken because the pointer is never reused.
        if (X11ErrorTraps.IsBroken(display)) return;
        _ = XCloseDisplay(display);
        X11ErrorTraps.Forget(display);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _cts.Cancel();
        _clientInputPipe.Writer.Complete();
        _clientInputPipe.Reader.Complete();
        _h264Encoder?.Dispose();
        _h264Encoder = null;
        _encoder?.Dispose();
        _encoder = null;

        lock (_x11Gate)
        {
            ReleaseShmLocked();
            if (_damage != 0 && IsDisplayUsable)
            {
                try { XDamageDestroy(_display, _damage); } catch { }
                _damage = 0;
            }

            if (_display != 0) CloseDisplay(_display);
            _display = 0;
        }

        _resizer.Dispose();
        _clipboardPollSignal.Dispose();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowAttributes
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int BorderWidth;
        public int Depth;
        public nint Visual;
        public nint Root;
        public int Class;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public nuint BackingPlanes;
        public nuint BackingPixel;
        public int SaveUnder;
        public nint Colormap;
        public int MapInstalled;
        public int MapState;
        public nint AllEventMasks;
        public nint YourEventMask;
        public nint DoNotPropagateMask;
        public int OverrideRedirect;
        public nint Screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XImageNative
    {
        public int Width;
        public int Height;
        public int XOffset;
        public int Format;
        public nint Data;
        public int ByteOrder;
        public int BitmapUnit;
        public int BitmapBitOrder;
        public int BitmapPad;
        public int Depth;
        public int BytesPerLine;
        public int BitsPerPixel;
        public nuint RedMask;
        public nuint GreenMask;
        public nuint BlueMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XShmSegmentInfo
    {
        public nuint ShmSeg;
        public int ShmId;
        public nint ShmAddr;
        public int ReadOnly;
    }

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int XInitThreads();

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? displayName);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XDefaultScreen(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultVisual(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XDefaultDepth(nint display, int screenNumber);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmQueryExtension(nint display);

    [LibraryImport("libXext.so.6")]
    private static partial nint XShmCreateImage(
        nint display,
        nint visual,
        uint depth,
        int format,
        nint data,
        ref XShmSegmentInfo shminfo,
        uint width,
        uint height);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmAttach(nint display, ref XShmSegmentInfo shminfo);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmDetach(nint display, ref XShmSegmentInfo shminfo);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmGetImage(nint display, nint drawable, nint image, int x, int y, ulong planeMask);

    [LibraryImport("libc.so.6", EntryPoint = "shmget")]
    private static partial int ShmGet(int key, nuint size, int shmflg);

    [LibraryImport("libc.so.6", EntryPoint = "shmat")]
    private static partial nint ShmAt(int shmid, nint shmaddr, int shmflg);

    [LibraryImport("libc.so.6", EntryPoint = "shmdt")]
    private static partial int ShmDt(nint shmaddr);

    [LibraryImport("libc.so.6", EntryPoint = "shmctl")]
    private static partial int ShmCtl(int shmid, int cmd, nint buf);

    [LibraryImport("libX11.so.6")]
    private static partial nint XRootWindow(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XGetWindowAttributes(nint display, nint window, out XWindowAttributes attributes);

    [LibraryImport("libX11.so.6")]
    private static partial nint XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, ulong planeMask, int format);

    [LibraryImport("libX11.so.6")]
    private static partial int XDestroyImage(nint ximage);

    [LibraryImport("libX11.so.6")]
    private static partial int XPending(nint display);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial int XNextEvent(nint display, byte* eventReturn);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    [LibraryImport("libX11.so.6")]
    private static partial int XFlush(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial uint XKeysymToKeycode(nint display, nuint keysym);

    [LibraryImport("libXdamage.so.1")]
    private static partial int XDamageQueryExtension(nint display, out int eventBase, out int errorBase);

    [LibraryImport("libXdamage.so.1")]
    private static partial nint XDamageCreate(nint display, nint drawable, int level);

    [LibraryImport("libXdamage.so.1")]
    private static partial void XDamageDestroy(nint display, nint damage);

    [LibraryImport("libXdamage.so.1")]
    private static partial void XDamageSubtract(nint display, nint damage, nint repair, nint parts);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestQueryExtension(nint display, out int eventBase, out int errorBase, out int majorVersion, out int minorVersion);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeButtonEvent(nint display, uint button, int isPress, nuint delay);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeKeyEvent(nint display, uint keycode, int isPress, nuint delay);

    private sealed class PipeOutputStream(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            onOutput(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            onOutput(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            onOutput(buffer, cancellationToken);
    }
}
