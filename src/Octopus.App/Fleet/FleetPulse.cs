using System.Diagnostics;
using Octopus.App.Common.Abstractions;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

/// <summary>
/// The slow beat of everything that lives on the page without telling news: lights, floating parts, screens. One timer for all of
/// them keeps their changes in the same few frames. A beat at which nothing changes draws nothing, and without listeners there is
/// no timer. Used on the UI thread only.
/// </summary>
internal sealed class FleetPulse(IUiDispatcher ui) : IDisposable
{
    private readonly List<Action<double>> _listeners = [];
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private IUiTimer? _timer;

    public double Seconds { get; private set; }

    public bool IsBeating => _timer is { IsEnabled: true };

    public IDisposable Subscribe(Action<double> beat)
    {
        _listeners.Add(beat);
        _timer ??= ui.CreateTimer(TimeSpan.FromSeconds(FleetTimeline.StepSeconds), () => Beat(_watch.Elapsed.TotalSeconds));
        if (!_timer.IsEnabled) _timer.Start();
        return new Subscription(this, beat);
    }

    internal void Beat(double seconds)
    {
        Seconds = seconds;
        // Listeners come and go while they are told.
        foreach (var listener in _listeners.ToArray()) listener(seconds);
    }

    public void Dispose()
    {
        _listeners.Clear();
        _timer?.Dispose();
        _timer = null;
    }

    private void Remove(Action<double> beat)
    {
        _ = _listeners.Remove(beat);
        if (_listeners.Count == 0) _timer?.Stop();
    }

    private sealed class Subscription(FleetPulse owner, Action<double> beat) : IDisposable
    {
        private FleetPulse? _owner = owner;

        public void Dispose()
        {
            _owner?.Remove(beat);
            _owner = null;
        }
    }
}
