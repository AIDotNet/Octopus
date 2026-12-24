namespace Octopus.Mobile.Common.Ui;

/// <summary>A repeating timer whose <see cref="Tick"/> runs on the UI thread and never after <see cref="Stop"/>.</summary>
public sealed class UiTimer : IDisposable
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private ITimer? _timer;
    private TimeSpan _interval = TimeSpan.FromSeconds(1);
    private int _generation;
    private int _pending;

    public UiTimer(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    public UiTimer(TimeSpan interval, Action tick, TimeProvider? time = null)
        : this(time)
    {
        Interval = interval;
        Tick += tick;
    }

    public event Action? Tick;

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            lock (_gate)
            {
                _interval = value;
                _timer?.Change(value, value);
            }
        }
    }

    public bool IsEnabled
    {
        get { lock (_gate) return _timer is not null; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_timer is not null) return;
            var generation = ++_generation;
            _timer = _time.CreateTimer(_ => OnElapsed(generation), null, _interval, _interval);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _generation++;
            _timer?.Dispose();
            _timer = null;
        }
    }

    public void Dispose() => Stop();

    /// <summary>Runs <paramref name="action"/> once on the UI thread after <paramref name="delay"/> unless disposed first.</summary>
    public static IDisposable RunOnce(Action action, TimeSpan delay, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var timer = new UiTimer(time) { Interval = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1) };
        timer.Tick += () =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
        return timer;
    }

    private void OnElapsed(int generation)
    {
        // A busy UI thread must not collect a backlog of ticks.
        if (Interlocked.Exchange(ref _pending, 1) != 0) return;
        UiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            lock (_gate)
            {
                if (generation != _generation) return;
            }
            Tick?.Invoke();
        });
    }
}
