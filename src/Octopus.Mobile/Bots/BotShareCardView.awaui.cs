using AwA.Arc.Mobile;
using AwAUI.UI;

namespace Octopus.Mobile.Bots;

/// <summary>Horizontal swipe-to-switch-theme gesture for the virtual persona share poster card.</summary>
public partial class BotShareCardView
{
    private const double SwipeLockSlop = 10;
    private const double SwipeCommitDistance = 42;
    private const double SwipeFlickDistance = 18;
    private const double SwipeFlickVelocity = 350;

    private readonly Ref<Element> _card = new();
    private long? _pointer;
    private double _startX;
    private double _startY;
    private double _dragX;
    private long _lastTime;
    private double _velocityX;
    private bool _swiping;

    protected override void OnUnmount()
    {
        ResetSwipeVisuals();
        _pointer = null;
        _swiping = false;
        base.OnUnmount();
    }

    private void OnCardPointerDown(PointerEvent e)
    {
        if (_pointer is not null || !e.IsPrimary) return;
        _pointer = e.PointerId;
        _startX = e.Position.X;
        _startY = e.Position.Y;
        _dragX = 0;
        _velocityX = 0;
        _lastTime = Environment.TickCount64;
        _swiping = false;
    }

    private void OnCardPointerMove(PointerEvent e)
    {
        if (_pointer != e.PointerId) return;
        var dx = e.Position.X - _startX;
        var dy = e.Position.Y - _startY;

        if (!_swiping)
        {
            if (Math.Abs(dx) < SwipeLockSlop && Math.Abs(dy) < SwipeLockSlop) return;
            if (Math.Abs(dy) > Math.Abs(dx))
            {
                // Yield to vertical scrolling inside the sheet.
                _pointer = null;
                return;
            }

            _swiping = true;
            _card.Current?.SetStyleOverride("transition", "none");
            e.CurrentTarget?.SetPointerCapture(e.PointerId);
        }

        var now = Environment.TickCount64;
        if (now > _lastTime) _velocityX = (dx - _dragX) * 1000.0 / (now - _lastTime);
        _lastTime = now;
        _dragX = dx;
        var visualOffset = Math.Clamp(dx * 0.55, -72, 72);
        _card.Current?.SetStyleOverride("transform", FormattableString.Invariant($"translateX({visualOffset:0.##}px)"));
        e.PreventDefault();
        e.StopPropagation();
    }

    private void OnCardPointerUp(PointerEvent e) => EndSwipe(e, cancelled: false);

    private void OnCardPointerCancel(PointerEvent e) => EndSwipe(e, cancelled: true);

    private void EndSwipe(PointerEvent e, bool cancelled)
    {
        if (_pointer != e.PointerId) return;
        var wasSwiping = _swiping;
        var dragX = _dragX;
        var velocityX = _velocityX;
        _pointer = null;
        _swiping = false;
        if (wasSwiping)
        {
            e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
            ResetSwipeVisuals();
        }

        if (cancelled || !wasSwiping) return;
        var commit = Math.Abs(dragX) >= SwipeCommitDistance
            || (Math.Abs(dragX) >= SwipeFlickDistance && Math.Abs(velocityX) >= SwipeFlickVelocity);
        if (!commit) return;

        // Swiping left advances to the next theme; swiping right goes to the previous theme.
        Vm.StepShareCardTheme(dragX < 0 ? 1 : -1);
        Haptics.Trigger(HapticKind.Selection);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void ResetSwipeVisuals()
    {
        _card.Current?.SetStyleOverride("transition", null);
        _card.Current?.SetStyleOverride("transform", null);
    }
}
