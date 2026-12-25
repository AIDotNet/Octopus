namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// The capture loop is the only producer. ACKs and quality hints arrive on the independent input pump.
/// Limit outstanding work before encoding: once encoded, even an obsolete frame can contain a cache or codec dependency.
/// </summary>
internal sealed class OdpFrameControl(int maxInFlightFrames, TimeProvider time)
{
    internal const int MaxWindow = 8;
    internal const int QueueBudgetMs = 80;
    private readonly Lock _gate = new();
    private readonly int _limit = Math.Clamp(maxInFlightFrames, 1, MaxWindow);
    private readonly (long Timestamp, int Bytes)[] _sent = new (long, int)[MaxWindow];
    private readonly OdpFrameMeter _meter = new(time, "encode");
    private uint _lastSent;
    private uint _lastAcked;
    private uint _rttMs;
    private ushort _depth;
    private int _window = Math.Clamp(maxInFlightFrames, 1, 2);
    private int _quality = 6;
    private int _fps = 60;
    private int _clientQuality = 9;
    private int _clientFps = 60;
    private int _linkQuality = 8;
    private long _sampleStart;
    private long _lastDelivery;
    private long _sampleBytes;
    private int _samples;
    private int _delayed;

    public int Quality => Volatile.Read(ref _quality);
    public int TargetFps => Volatile.Read(ref _fps);
    public int Window => Volatile.Read(ref _window);
    public uint LastAcked => Volatile.Read(ref _lastAcked);
    public int Outstanding
    {
        get { lock (_gate) return (int)(_lastSent - _lastAcked); }
    }

    public OdpFrameStats GetStats()
    {
        lock (_gate) return _meter.Snapshot(_rttMs, _depth);
    }

    public bool ShouldThrottle()
    {
        lock (_gate)
        {
            if (_lastSent == _lastAcked) return false;
            if (_lastSent - _lastAcked >= _window) return true;
            var oldest = _sent[(_lastAcked + 1) % MaxWindow];
            return time.GetElapsedTime(oldest.Timestamp).TotalMilliseconds >= _rttMs + QueueBudgetMs;
        }
    }

    public void Sent(uint id, int bytes, double encodeMs)
    {
        lock (_gate)
        {
            _sent[id % MaxWindow] = (time.GetTimestamp(), bytes);
            _lastSent = id;
        }

        _meter.Record(bytes, encodeMs);
    }

    public void Acknowledge(uint id, ushort depth, uint rttMs)
    {
        lock (_gate)
        {
            // Cumulative ACKs, including uint wraparound. Stale or future feedback cannot free send slots.
            var advanced = id - _lastAcked;
            if (advanced == 0 || advanced > _lastSent - _lastAcked) return;
            var now = time.GetTimestamp();
            var elapsedMs = time.GetElapsedTime(_sent[id % MaxWindow].Timestamp, now).TotalMilliseconds;
            if (rttMs == 0)
            {
                // A peer may not have a ping sample yet. Do not grow the window to fit an accumulating queue.
                rttMs = (uint)Math.Clamp(elapsedMs, 1, _rttMs == 0 ? 1000 : _rttMs);
            }

            _rttMs = Math.Min(rttMs, 1000);
            _depth = depth;
            if (_lastSent - _lastAcked <= MaxWindow)
            {
                var bytes = 0L;
                for (var i = 0u; i < advanced; i++) bytes += _sent[(id - i) % MaxWindow].Bytes;
                ObserveDelivery(now, bytes, elapsedMs - _rttMs);
            }

            _lastAcked = id;
            UpdateBudget();
        }

        _meter.RecordFeedback(rttMs, depth);
    }

    public void SetQualityHint(byte quality, ushort targetFps)
    {
        lock (_gate)
        {
            _clientQuality = Math.Clamp((int)quality, 1, 9);
            _clientFps = targetFps == 0 ? 60 : Math.Clamp((int)targetFps, 1, 60);
            UpdateBudget();
        }
    }

    private void ObserveDelivery(long now, long bytes, double extraMs)
    {
        // Low traffic on a static screen is not a bandwidth estimate. Only back off when ACKs are
        // consistently late relative to ping, then probe higher tiers gradually on a healthy link.
        if (_samples == 0 || time.GetElapsedTime(_lastDelivery, now).TotalMilliseconds > 500)
        {
            _sampleStart = _lastDelivery = now;
            _samples = 1;
            _sampleBytes = 0;
            _delayed = 0;
            return;
        }

        _lastDelivery = now;
        _samples++;
        _sampleBytes += bytes;
        if (extraMs >= QueueBudgetMs / 2) _delayed++;
        var durationMs = time.GetElapsedTime(_sampleStart, now).TotalMilliseconds;
        if (durationMs < 500 || _samples < 4) return;

        if (_delayed * 2 >= _samples - 1)
        {
            var kbps = _sampleBytes * 8 / durationMs;
            _linkQuality = kbps switch { < 2000 => 3, < 4000 => 5, < 7000 => 6, _ => 8 };
        }
        else if (_delayed == 0)
        {
            _linkQuality = Math.Min(8, _linkQuality + 1);
        }

        _samples = 0;
    }

    private void UpdateBudget()
    {
        var (quality, fps) = _rttMs switch
        {
            > 180 => (3, 30),
            > 100 => (5, 45),
            > 40 => (6, 60),
            _ => (8, 60),
        };
        // One commit waiting for the next display refresh is normal, two or more indicate a slow consumer.
        var queueQuality = _depth switch { >= 3 => 3, 2 => 5, _ => 8 };
        var budget = Math.Min(queueQuality, _linkQuality);
        _quality = Math.Min(Math.Min(quality, budget), _clientQuality);
        _fps = Math.Min(Math.Min(fps, _clientFps), budget switch { <= 3 => 15, <= 5 => 30, _ => 60 });

        // Enough frames to fill one round trip plus a single scheduling slot, not an unbounded playout buffer.
        var pipeline = 1 + (int)Math.Ceiling(_rttMs * _fps / 1000d);
        _window = Math.Min(_limit, _depth switch { >= 3 => 1, 2 => 2, _ => Math.Max(2, pipeline) });
    }
}
