using System.Diagnostics;
using AwAUI.UI;

namespace Octopus.Mobile.Common;

/// <summary>
/// Holding a finger on something in an area: what is held is the nearest <c>data-hold</c> above the pressed element.
/// One recognizer on the area serves all of its rows, however many there are.
/// </summary>
public sealed class HoldArea
{
    private const double Slop = 10;
    private static readonly long ScrollCooldownTicks = (long)(Stopwatch.Frequency * 0.28);

    private readonly LongPressGestureRecognizer _recognizer;
    private readonly Action<string> _held;
    private readonly bool _ignoreControls;
    private readonly double _edgeGuard;
    private Element? _area;
    private string? _pressed;
    private long _lastScroll;

    /// <param name="held">Gets the value of <c>data-hold</c>.</param>
    /// <param name="delay">How long to hold.</param>
    /// <param name="ignoreControls">Buttons and fields inside keep their presses to themselves.</param>
    /// <param name="edgeGuard">A strip at both sides that does not count: a palm, or the start of a swipe back.</param>
    public HoldArea(Action<string> held, TimeSpan delay, bool ignoreControls = false, double edgeGuard = 0)
    {
        _held = held;
        _ignoreControls = ignoreControls;
        _edgeGuard = edgeGuard;
        _recognizer = new LongPressGestureRecognizer { Duration = delay, MaxDistance = (float)Slop };
    }

    /// <summary>Follows the area's element; called after every build of its page.</summary>
    public void Attach(Element? area)
    {
        if (ReferenceEquals(_area, area)) return;
        _area?.RemoveGestureRecognizer(_recognizer);
        _area = area;
        _area?.AddGestureRecognizer(_recognizer);
    }

    /// <summary>A press right after scrolling stops the momentum and means nothing else.</summary>
    public void Scrolled() => _lastScroll = Stopwatch.GetTimestamp();

    public void OnPointerDownCapture(PointerEvent e) => _pressed = Find(e);

    public void OnLongPress(LongPressEvent e)
    {
        if (e.Phase != LongPressPhase.Started || _pressed is not { } pressed) return;
        _pressed = null;
        _held(pressed);
    }

    private string? Find(PointerEvent e)
    {
        if (_area is null || (_lastScroll != 0 && Stopwatch.GetTimestamp() - _lastScroll < ScrollCooldownTicks)) return null;
        var bounds = _area.BoundingRect;
        if (_edgeGuard > 0 && (e.Position.X < bounds.Left + _edgeGuard || e.Position.X > bounds.Right - _edgeGuard)) return null;
        string? found = null;
        for (var element = e.Target; element is not null && !ReferenceEquals(element, _area); element = element.Parent)
        {
            if (_ignoreControls && element.Tag is "button" or "input" or "textarea" or "a") return null;
            found ??= element.GetAttribute("data-hold");
        }
        return found ?? _area.GetAttribute("data-hold");
    }
}
