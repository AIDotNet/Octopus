using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common;

namespace Octopus.Mobile.Common;

/// <summary>
/// Keeps a growing list at its end until the person scrolls up, and again once they are back near it. What they read
/// further up stays where it is when rows come in above: the scroll container anchors that itself.
/// </summary>
public sealed class PinnedScroll(double tolerance = 36)
{
    private readonly AwScrollEndGlide _glide = new();
    private Element? _element;
    private ScrollController? _scroll;
    private UIRoot? _root;
    private double _lastOffset;
    private double _lastMax;
    private bool _hadOverflow;
    private bool _isTouched;
    private bool _followDeferred;
    private bool _inProgrammaticJump;

    /// <summary>Whether the list follows its end.</summary>
    public bool IsPinned { get; private set; } = true;

    public bool HasOverflow => _scroll is { } scroll && scroll.ContentSize.Height > scroll.ViewportSize.Height + 1;

    /// <summary>Whether a button that leads back to the end makes sense now.</summary>
    public bool ShowsReturn => !IsPinned && HasOverflow;

    public double Offset => _scroll?.OffsetY ?? 0;

    /// <summary>Raised when <see cref="ShowsReturn"/> may have changed.</summary>
    public event Action? Changed;

    /// <summary>Raised when the person scrolls towards the start.</summary>
    public event Action? ScrolledUp;

    public event Action? Scrolled;

    /// <summary>Follows the scroll container of a page; called after every build of it.</summary>
    public void Attach(Element? element)
    {
        if (ReferenceEquals(_element, element)) return;
        Detach();
        _element = element;
        _scroll = element?.ScrollController;
        _root = element?.Root;
        if (_scroll is null || _root is null) return;
        _lastOffset = _scroll.OffsetY;
        _lastMax = _scroll.MaxOffset.Y;
        _hadOverflow = _lastMax > 1;
        _scroll.Scrolled += OnScrolled;
        _scroll.ScrollEnd += OnScrollEnd;
        _root.LayoutCompleted += OnLayoutCompleted;
    }

    public void Detach()
    {
        _glide.Stop();
        _scroll?.Scrolled -= OnScrolled;
        _scroll?.ScrollEnd -= OnScrollEnd;
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _element = null;
        _scroll = null;
        _root = null;
        _lastOffset = 0;
        _lastMax = 0;
        _hadOverflow = false;
        _isTouched = false;
        _followDeferred = false;
        _inProgrammaticJump = false;
    }

    /// <summary>To the end, and stay there.</summary>
    public void ToEnd()
    {
        _glide.Stop();
        _isTouched = false;
        _followDeferred = false;
        SetPinned(true);
        JumpToEnd();
    }

    /// <summary>Like <see cref="ToEnd"/>, but moving there: for the button that leads back to the end.</summary>
    public void GlideToEnd()
    {
        var isAnimated = ArcThemeManager.Peek().MotionLevel == ArcMotionLevel.Full && !MobileHost.PreferReducedMotion;
        if (!isAnimated || _scroll is not { } scroll || _root?.Clock is not { } clock || !_glide.TryStart(clock, scroll, MayGlide, ToEnd))
        {
            ToEnd();
            return;
        }
        _followDeferred = false;
        SetPinned(true);
    }

    /// <summary>Stay with what is on screen, also when that is the end: more rows are about to come in above it.</summary>
    public void Release()
    {
        _glide.Stop();
        _followDeferred = false;
        SetPinned(false);
    }

    /// <summary>Shifts the offset without re-pinning, keeping the anchored row in place when earlier rows are prepended.</summary>
    public void AdjustOffset(double deltaY)
    {
        if (_scroll is not { } scroll || Math.Abs(deltaY) <= 0.5) return;
        scroll.AdjustForContentChange(0, deltaY);
        _lastOffset = scroll.OffsetY;
        _lastMax = scroll.MaxOffset.Y;
    }

    /// <summary>While a finger is down the list must not move under it.</summary>
    public void OnPointerDownCapture(PointerEvent e)
    {
        _isTouched = true;
        if (_glide.IsRunning) StopGlideHere();
    }

    public void OnPointerUpCapture(PointerEvent e)
    {
        _isTouched = false;
        ResumeDeferredFollow();
    }

    public void OnPointerCancel(PointerEvent e)
    {
        _isTouched = false;
        // When ScrollManager starts a touch drag it sends PointerCancel while setting scroll.IsScrolling = true,
        // so ResumeDeferredFollow() stays deferred until the drag and any fling inertia finish in OnScrollEnd.
        ResumeDeferredFollow();
    }

    private bool IsUserInteracting()
    {
        if (_isTouched && _root?.Input.HasActivePointers != true)
        {
            _isTouched = false;
        }

        // Match desktop's IsUserHoldingTimeline(): never jump while a finger is down or while ScrollController
        // owns an active drag, touch fling inertia, bounce-back, or wheel/trackpad gesture.
        return _isTouched || (_scroll is { IsScrolling: true } && !_glide.IsRunning);
    }

    private void ResumeDeferredFollow()
    {
        if (!_followDeferred || IsUserInteracting() || _glide.IsRunning) return;
        _followDeferred = false;
        if (IsPinned) Follow();
    }

    /// <summary>A mouse wheel or a scrollbar takes over as well; those do not touch the list first.</summary>
    private bool MayGlide()
    {
        if (_scroll is not { IsScrolling: true }) return true;
        StopGlideHere();
        return false;
    }

    private void StopGlideHere()
    {
        _glide.Stop();
        _followDeferred = false;
        if (_scroll is not { } scroll) return;
        _lastOffset = scroll.OffsetY;
        _lastMax = scroll.MaxOffset.Y;
        SetPinned(_lastMax - _lastOffset <= tolerance);
    }

    private void JumpToEnd()
    {
        if (_scroll is not { } scroll || !IsPinned || _glide.IsRunning) return;
        if (IsUserInteracting())
        {
            _followDeferred = true;
            return;
        }

        _followDeferred = false;
        var end = scroll.MaxOffset.Y;
        if (Math.Abs(end - scroll.OffsetY) > 0.5)
        {
            _inProgrammaticJump = true;
            try
            {
                scroll.JumpTo(scroll.OffsetX, end);
            }
            finally
            {
                _inProgrammaticJump = false;
            }
        }

        _lastOffset = scroll.OffsetY;
        _lastMax = end;
    }

    private void Follow() => JumpToEnd();

    private bool IsUserUpwardScroll(double offset, double max)
    {
        // A list that got shorter pushes the offset up by itself; that is not the person scrolling.
        var pushed = Math.Max(0, _lastMax - max);
        var delta = offset - _lastOffset;
        if (delta >= -(pushed + 1) || max - offset <= 1) return false;
        // Bouncing back from bottom rubber-band overscroll into the bottom tolerance zone is not scrolling up.
        if (_lastOffset > _lastMax + 0.5 && max - offset <= tolerance) return false;
        return true;
    }

    private void OnLayoutCompleted(UIRoot root)
    {
        if (_scroll is not { } scroll || scroll.ViewportSize.Height <= 0) return;
        var max = scroll.MaxOffset.Y;
        var offset = scroll.OffsetY;
        var pushed = Math.Max(0, _lastMax - max);
        var movedUp = offset < _lastOffset - pushed - 0.5 && max - offset > 1
            && !(_lastOffset > _lastMax + 0.5 && max - offset <= tolerance);
        var hasOverflow = max > 1;
        if (IsPinned)
        {
            // LayoutCompleted runs before ScrollManager.EndFrame raises Scrolled. Touch drags cancel the pointer once
            // scroll takes over (clearing _isTouched while scroll.IsScrolling becomes true), and non-smooth wheels or
            // programmatic jumps move offset up before EndFrame: never snap back to the end over a user scroll.
            if (!_glide.IsRunning && IsUserUpwardScroll(offset, max))
            {
                _lastOffset = offset;
                _lastMax = max;
                _followDeferred = false;
                SetPinned(false);
                ScrolledUp?.Invoke();
            }
            else if (IsUserInteracting())
            {
                if (!movedUp && max > _lastMax + 0.5) _followDeferred = true;
            }
            else if (!movedUp)
            {
                Follow();
            }
        }
        else if (!hasOverflow && !IsUserInteracting())
        {
            SetPinned(true);
        }

        // Only advance _lastMax when no unreported offset change is waiting for EndFrame -> OnScrolled, so OnScrolled
        // still sees the true shrink delta ("pushed") and upward movement.
        if (Math.Abs(offset - _lastOffset) <= 0.01) _lastMax = max;
        if (_hadOverflow != hasOverflow)
        {
            _hadOverflow = hasOverflow;
            Changed?.Invoke();
        }
    }

    private void OnScrolled(ScrollEvent e)
    {
        if (_scroll is not { } scroll) return;
        var offset = scroll.OffsetY;
        var max = scroll.MaxOffset.Y;
        var delta = offset - _lastOffset;
        // A list that got shorter pushes the offset up by itself; that is not the person scrolling.
        var pushed = Math.Max(0, _lastMax - max);
        var wasPinned = IsPinned;
        Scrolled?.Invoke();
        if (_glide.IsRunning || _inProgrammaticJump)
        {
            _lastOffset = offset;
            _lastMax = max;
            return;
        }

        if (IsUserUpwardScroll(offset, max))
        {
            _lastOffset = offset;
            _lastMax = max;
            _followDeferred = false;
            SetPinned(false);
            ScrolledUp?.Invoke();
        }
        else if (delta > 0.5 && max - offset <= tolerance)
        {
            _lastOffset = offset;
            _lastMax = max;
            SetPinned(true);
        }
        else
        {
            // Preserve the baseline pinned offset across tiny (< 1px/frame) upward steps near the end so slow drags
            // still cross the 1px unpin threshold instead of shifting _lastOffset down unnoticed.
            _lastOffset = wasPinned && delta < -pushed ? Math.Min(_lastOffset - pushed, max) : offset;
            _lastMax = max;
        }
    }

    private void OnScrollEnd()
    {
        if (_scroll is not { } scroll || _glide.IsRunning || _inProgrammaticJump) return;
        var offset = scroll.OffsetY;
        var max = scroll.MaxOffset.Y;
        if (IsPinned && IsUserUpwardScroll(offset, max))
        {
            _lastOffset = offset;
            _lastMax = max;
            _followDeferred = false;
            SetPinned(false);
            ScrolledUp?.Invoke();
            return;
        }

        _lastOffset = offset;
        _lastMax = max;
        ResumeDeferredFollow();
    }

    private void SetPinned(bool pinned)
    {
        if (IsPinned == pinned) return;
        IsPinned = pinned;
        if (!pinned) _followDeferred = false;
        Changed?.Invoke();
    }
}
