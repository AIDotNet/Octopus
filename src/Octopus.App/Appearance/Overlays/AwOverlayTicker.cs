using AwA.Arc.Motion;
using AwAUI.UI;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Drives one overlay's animation from the window's shared <see cref="ArcCoalescedClock"/>. Each step advances the overlay and
/// repaints only its drawing surface, at about 30 frames per second; no component is rebuilt. Stopped, it holds no timer.
/// </summary>
internal sealed class AwOverlayTicker(Action<double> advance)
{
    private const double MinStepSeconds = 0.030;

    // After a stall the overlay carries on from where it was instead of jumping ahead.
    private const double MaxStepSeconds = 0.12;

    private IDisposable? _subscription;
    private UIRoot? _root;
    private TimeSpan _last;

    public Ref<Element> Surface { get; } = new();

    public void Sync(UIRoot? root, bool run)
    {
        if (!run || root?.Clock is not { } clock)
        {
            Stop();
            return;
        }

        if (_subscription is not null && ReferenceEquals(_root, root))
        {
            return;
        }

        Stop();
        _root = root;
        _last = clock.Now;
        _subscription = ArcCoalescedClock.Subscribe(root, OnTick);
    }

    public void Stop()
    {
        _subscription?.Dispose();
        _subscription = null;
        _root = null;
    }

    private void OnTick()
    {
        if (_root?.Clock is not { } clock)
        {
            return;
        }

        var now = clock.Now;
        var elapsed = (now - _last).TotalSeconds;
        if (elapsed < MinStepSeconds)
        {
            return;
        }

        _last = now;
        advance(Math.Min(elapsed, MaxStepSeconds));
        (Surface.Current as DrawingSurfaceElement)?.InvalidatePaint();
    }
}
