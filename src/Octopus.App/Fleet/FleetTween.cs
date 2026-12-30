using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>One movement from here to there. Holds nothing once it has arrived.</summary>
internal sealed class FleetTween
{
    // A slow frame, such as the first one of a panel, delays the movement instead of swallowing it.
    private const double MaxStepSeconds = .05;

    private IDisposable? _next;

    public bool IsRunning => _next is not null;

    /// <param name="step">Gets the way covered, from 0 to 1, slowing down toward the end.</param>
    public void Start(UIRoot? root, double seconds, Action<double> step, Action? done = null)
    {
        Stop();
        if (root?.Clock is not { } clock || !FleetMotionPolicy.IsOn)
        {
            step(1);
            done?.Invoke();
            return;
        }

        var (last, elapsed) = (clock.Now, 0.0);
        _next = clock.ScheduleFrame(Tick);
        step(0);

        void Tick()
        {
            elapsed += Math.Min((clock.Now - last).TotalSeconds, MaxStepSeconds);
            last = clock.Now;
            if (elapsed >= seconds)
            {
                _next = null;
                step(1);
                done?.Invoke();
                return;
            }

            _next = clock.ScheduleFrame(Tick);
            step(1 - Math.Pow(1 - (elapsed / seconds), 3));
        }
    }

    public void Stop()
    {
        _next?.Dispose();
        _next = null;
    }
}
