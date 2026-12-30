using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>
/// The short glide to the end of a conversation behind "jump to latest", shared by the desktop and the phone. It covers a share
/// of what is left on every frame rather than heading for a fixed offset: the end moves while rows are measured and while a reply
/// streams in. For the same reason <see cref="ScrollController.ScrollTo(double, double, ScrollAnimation?)"/> does not fit, a row
/// measurement stops it.
/// </summary>
internal sealed class AwScrollEndGlide
{
    private const double Seconds = 0.4;

    // A slow frame, such as the one that realizes the last rows, delays the glide instead of swallowing it.
    private const double MaxStepSeconds = 0.05;

    // Rows are parsed as they come into view, so gliding through a whole conversation would stutter. Only the last stretch is shown.
    private const double MaxViewports = 2.0;

    private IDisposable? _frame;
    private TimeSpan _last;
    private double _elapsed;

    public bool IsRunning => _frame is not null;

    /// <summary>Starts towards the end; false when there is no way to go.</summary>
    /// <param name="mayMove">Asked before every step; the glide ends where it is once this returns false.</param>
    /// <param name="arrived">Called instead of the last step; brings the list to its very end.</param>
    public bool TryStart(UIClock clock, ScrollController scroll, Func<bool> mayMove, Action arrived)
    {
        Stop();
        scroll.Stop();
        var longest = scroll.ViewportSize.Height * MaxViewports;
        var end = scroll.MaxOffset.Y;
        var remaining = end - scroll.OffsetY;
        if (longest <= 0.0 || remaining <= 1.0)
        {
            return false;
        }

        if (remaining > longest)
        {
            scroll.JumpTo(scroll.OffsetX, end - longest);
        }

        _elapsed = 0.0;
        _last = clock.Now;
        _frame = clock.ScheduleFrame(Step);
        return true;

        void Step()
        {
            _frame = null;
            if (!mayMove())
            {
                return;
            }

            var before = Left(_elapsed);
            var now = clock.Now;
            _elapsed += Math.Clamp((now - _last).TotalSeconds, 0.0, MaxStepSeconds);
            _last = now;
            if (_elapsed >= Seconds)
            {
                arrived();
                return;
            }

            var maxY = scroll.MaxOffset.Y;
            var left = Math.Max(0.0, maxY - scroll.OffsetY);
            scroll.JumpTo(scroll.OffsetX, maxY - (left * Left(_elapsed) / before));
            _frame = clock.ScheduleFrame(Step);
        }
    }

    public void Stop()
    {
        _frame?.Dispose();
        _frame = null;
    }

    /// <summary>Share of the way still ahead, from 1 to 0, on a cubic ease-out.</summary>
    private static double Left(double elapsed) => Math.Pow(1.0 - (elapsed / Seconds), 3);
}
