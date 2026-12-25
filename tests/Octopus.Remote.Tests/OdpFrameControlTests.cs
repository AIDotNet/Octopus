using System.Buffers.Binary;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class OdpFrameControlTests
{
    [Fact]
    public void CleanLongLink_FillsThePipeline_ButStopsOnOverdueFrames()
    {
        var clock = new ManualClock();
        var flow = new OdpFrameControl(8, clock);
        Assert.Equal(2, flow.Window);
        flow.Sent(1, 1024, 1);
        clock.Advance(100);
        flow.Acknowledge(1, 1, 100);
        Assert.Equal(7, flow.Window);
        Assert.Equal(60, flow.TargetFps);

        for (var id = 2u; id <= 8; id++)
        {
            Assert.False(flow.ShouldThrottle());
            flow.Sent(id, 1024, 1);
            clock.Advance(16);
        }

        Assert.True(flow.ShouldThrottle());
        flow.Acknowledge(7, 0, 100);
        Assert.Equal(1, flow.Outstanding);
        Assert.False(flow.ShouldThrottle());
        clock.Advance(164);
        Assert.True(flow.ShouldThrottle());
        flow.Acknowledge(8, 0, 100);
        Assert.False(flow.ShouldThrottle());
    }

    [Fact]
    public void QueuePressure_ShrinksWindowAndRecovers_WithoutAcceptingInvalidAcks()
    {
        var clock = new ManualClock();
        var flow = new OdpFrameControl(8, clock);
        flow.Sent(1, 100, 1);
        flow.Sent(2, 100, 1);
        clock.Advance(90);
        flow.Acknowledge(1, 3, 90);
        Assert.Equal(1, flow.Window);
        Assert.Equal(15, flow.TargetFps);
        Assert.True(flow.ShouldThrottle());
        flow.Acknowledge(1, 0, 10);
        flow.Acknowledge(3, 0, 10);
        flow.Acknowledge(uint.MaxValue, 0, 10);
        Assert.Equal(1u, flow.LastAcked);
        Assert.True(flow.ShouldThrottle());
        flow.Acknowledge(2, 0, 0); // Use the measured frame round trip until the first ping.
        Assert.Equal(90u, flow.GetStats().RttMs);
        Assert.Equal(60, flow.TargetFps);
        Assert.Equal(7, flow.Window);
        flow.SetQualityHint(5, 24);
        Assert.Equal(24, flow.TargetFps);
        Assert.Equal(4, flow.Window);
        Assert.Equal(5, flow.Quality);
    }

    [Fact]
    public void DeliveryRate_LowersBudgetOnlyForSustainedBacklog_AndRecovers()
    {
        var clock = new ManualClock();
        var flow = new OdpFrameControl(8, clock);
        var id = 0u;
        Deliver(6, 20, 100);
        Assert.Equal(60, flow.TargetFps);
        Deliver(6, 100, 10_000); // 800 kb/s delivered, ACKs 80 ms behind the ping.
        Assert.Equal(15, flow.TargetFps);
        Assert.Equal(3, flow.Quality);
        Deliver(30, 20, 100);
        Assert.Equal(60, flow.TargetFps);
        Assert.Equal(8, flow.Quality);

        void Deliver(int count, int delay, int bytes)
        {
            for (var i = 0; i < count; i++)
            {
                clock.Advance(100 - delay);
                flow.Sent(++id, bytes, 1);
                clock.Advance(delay);
                flow.Acknowledge(id, 1, 20);
            }
        }
    }

    [Fact]
    public async Task NoFrameAckNegotiated_DoesNotStallOrCountUnchangedFrames()
    {
        var ct = TestContext.Current.CancellationToken;
        using var encoder = new OdpEncoder(maxInFlightFrames: 1, timeProvider: new ManualClock());
        await encoder.WriteServerHelloAsync(Stream.Null, 1, 1, "test", OdpCapabilities.TileCache, ct);
        var pixels = new byte[4];
        var dirty = new[] { (0, 0, 1, 1) };
        Assert.Equal(1u, await encoder.EncodeFrameAsync(Stream.Null, pixels, 1, 1, dirty, cancellationToken: ct));
        Assert.Equal(0u, await encoder.EncodeFrameAsync(Stream.Null, pixels, 1, 1, dirty, cancellationToken: ct));
        Assert.False(encoder.ShouldThrottleFrame());
        pixels[0] = 255;
        Assert.Equal(2u, await encoder.EncodeFrameAsync(Stream.Null, pixels, 1, 1, dirty, cancellationToken: ct));
        Assert.Equal(0, encoder.InFlightFrames);
        Assert.Equal(2, encoder.GetStats().FramesPerSecond);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrameAck_ReportsUnpaintedFrames_AndExistingQualityHintCarriesDecodeBudget(bool lostPing)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock();
        using var decoder = new TimedDecoder(clock);
        using var encoder = new OdpEncoder(timeProvider: clock);
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await encoder.WriteServerHelloAsync(input, 1, 1, "test", OdpCapabilities.FrameAck | OdpCapabilities.H264Stream, ct);
        for (var i = 0; i < 20; i++)
        {
            await encoder.WriteH264FrameAsync(input, 0, 0, 1, 1, new byte[] { 1 }, true, TimeSpan.FromMilliseconds(6), ct);
        }

        Assert.Equal(6, encoder.GetStats().AverageCodecMs);
        input.Position = 0;
        await using var client = new OdpClient(input, output, new OdpClientOptions
        {
            VideoDecoder = decoder,
            TimeProvider = clock,
            RttProvider = () => TimeSpan.FromMilliseconds(12),
            ProbeRttAsync = _ => lostPing
                ? Task.FromException<TimeSpan>(new IOException("Ping lost"))
                : Task.FromResult(TimeSpan.FromMilliseconds(80)),
        });
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += _ => done.TrySetResult();
        var painted = -1L;
        var size = -1L;
        client.FrameUpdated += () =>
        {
            // Each picture arrives 100 ms apart. Time outside decode must not count against the codec.
            clock.Advance(100 - decoder.CostMs);
            if (decoder.Frames > 2)
            {
                client.Framebuffer.TryCopyDirtyRect(ref painted, ref size, (_, _) => { }, (_, _, _) => { }, out _, out _);
            }
        };

        await client.ConnectAsync(ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        output.Position = 0;
        _ = await OdpProtocol.ReadClientHelloAsync(output, ct);
        var ack = new byte[11];
        var hint = new byte[4];
        for (var id = 1u; id <= 20; id++)
        {
            await output.ReadExactlyAsync(ack, ct);
            Assert.Equal((byte)OdpClientMessageType.FrameAck, ack[0]);
            Assert.Equal(id, BinaryPrimitives.ReadUInt32LittleEndian(ack.AsSpan(1)));
            Assert.Equal((ushort)(id <= 2 ? id : 0), BinaryPrimitives.ReadUInt16LittleEndian(ack.AsSpan(5)));
            Assert.Equal(id == 1 ? 12u : lostPing ? 0u : 80u, BinaryPrimitives.ReadUInt32LittleEndian(ack.AsSpan(7)));
            if (id is not (10 or 20)) continue;
            await output.ReadExactlyAsync(hint, ct);
            Assert.Equal((byte)OdpClientMessageType.QualityHint, hint[0]);
            Assert.Equal(id == 10 ? 15 : 60, BinaryPrimitives.ReadUInt16LittleEndian(hint.AsSpan(2)));
        }

        Assert.Equal(output.Length, output.Position);
        var stats = client.GetStats().Performance;
        Assert.Equal(10, stats.FramesPerSecond);
        Assert.Equal(10 * (7 + 14 + 1 + 5) * 8, stats.BitsPerSecond);
        Assert.Equal(5, stats.AverageCodecMs);
        clock.Advance(1000);
        Assert.Equal(0, client.GetStats().Performance.FramesPerSecond);
    }

    [Fact]
    public async Task PointerMappingAndCursorVersion_DoNotWaitForHardwareDecode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var output = new MemoryStream();
        await using var client = new OdpClient(Stream.Null, output);
        var fb = client.Framebuffer;
        fb.Resize(80, 60);
        var version = fb.Version;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var decode = Task.Run(() => fb.WriteJpegRect(0, 0, 80, 60, _ =>
        {
            entered.SetResult();
            release.Wait(ct);
            return true;
        }), ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var move = Task.Run(async () =>
            {
                Assert.Equal(version, fb.Version);
                await client.SendPointerEventAsync(100, 70, 0, ct);
            }, ct);
            await move.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal([(byte)OdpClientMessageType.PointerEvent, 79, 0, 59, 0, 0], output.ToArray());
        }
        finally
        {
            release.Set();
            Assert.True(await decode);
        }
    }

    private sealed class TimedDecoder(ManualClock clock) : IOdpVideoDecoder
    {
        public int Frames { get; private set; }
        public int CostMs => Frames <= 10 ? 50 : 5;

        public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
        {
            Frames++;
            clock.Advance(CostMs);
            writeRow(0, [0, 0, 0, 255]);
            return true;
        }

        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Advance(int ms) => _now += ms;
    }
}
