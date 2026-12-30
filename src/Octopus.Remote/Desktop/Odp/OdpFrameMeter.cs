using System.Diagnostics.Metrics;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>ODP frame payloads in the trailing second, excluding clipboard, audio and transport overhead.</summary>
public readonly record struct OdpFrameStats(int FramesPerSecond, long BitsPerSecond, double AverageCodecMs, uint RttMs, ushort QueueDepth);

internal sealed class OdpFrameMeter(TimeProvider time, string stage)
{
    // Process-wide diagnostics carry only the codec stage, never machine or session identifiers.
    private static readonly Meter Instruments = new("Octopus.Remote.Odp");
    private static readonly Counter<long> Frames = Instruments.CreateCounter<long>("odp.frames", "{frame}");
    private static readonly Counter<long> Bits = Instruments.CreateCounter<long>("odp.bits", "bit");
    private static readonly Histogram<double> CodecTime = Instruments.CreateHistogram<double>("odp.codec.duration", "ms");
    private static readonly Histogram<double> RoundTrip = Instruments.CreateHistogram<double>("odp.rtt", "ms");
    private static readonly Histogram<int> QueueDepth = Instruments.CreateHistogram<int>("odp.queue.depth", "{frame}");
    private readonly KeyValuePair<string, object?> _stage = new("stage", stage);

    // Both capture and decode can burst, but the host targets at most 60 Hz. No timer or allocations per frame.
    private readonly (long Timestamp, int Bytes, double CodecMs)[] _samples = new (long, int, double)[128];
    private readonly Lock _gate = new();
    private int _next;
    private int _count;

    public void Record(int bytes, double codecMs)
    {
        lock (_gate)
        {
            _samples[_next] = (time.GetTimestamp(), bytes, codecMs);
            _next = (_next + 1) % _samples.Length;
            _count = Math.Min(_count + 1, _samples.Length);
        }

        Frames.Add(1, _stage);
        Bits.Add(bytes * 8L, _stage);
        CodecTime.Record(codecMs, _stage);
    }

    public void RecordFeedback(uint rttMs, ushort depth)
    {
        if (rttMs != 0) RoundTrip.Record(rttMs, _stage);
        QueueDepth.Record(depth, _stage);
    }

    public OdpFrameStats Snapshot(uint rttMs, ushort queueDepth)
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            var frames = 0;
            var bits = 0L;
            var codecMs = 0d;
            for (; frames < _count; frames++)
            {
                var sample = _samples[(_next + _samples.Length - frames - 1) % _samples.Length];
                if (time.GetElapsedTime(sample.Timestamp, now) >= TimeSpan.FromSeconds(1)) break;
                bits += sample.Bytes * 8L;
                codecMs += sample.CodecMs;
            }

            return new OdpFrameStats(frames, bits, frames == 0 ? 0 : codecMs / frames, rttMs, queueDepth);
        }
    }
}
