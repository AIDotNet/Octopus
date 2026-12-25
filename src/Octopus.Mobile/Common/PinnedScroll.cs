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
    private bool _isTouched;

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
        _scroll.Scrolled += OnScrolled;
        _root.LayoutCompleted += OnLayoutCompleted;
    }

    public void Detach()
    {
        _glide.Stop();
        _scroll?.Scrolled -= OnScrolled;
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _element = null;
        _scroll = null;
        _root = null;
        _isTouched = false;
    }

    /// <summary>To the end, and stay there.</summary>
    public void ToEnd()
    {
        _glide.Stop();
        SetPinned(true);
        Follow();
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
        SetPinned(true);
    }

    /// <summary>Stay with what is on screen, also when that is the end: more rows are about to come in above it.</summary>
    public void Release()
    {
        _glide.Stop();
        SetPinned(false);
    }

    /// <summary>While a finger is down the list must not move under it.</summary>
    public void OnPointerDownCapture(PointerEvent e)
    {
        _isTouched = true;
        if (_glide.IsRunning) StopGlideHere();
    }

    public void OnPointerUpCapture(PointerEvent e) => _isTouched = false;

    public void OnPointerCancel(PointerEvent e) => _isTouched = false;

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
        if (_scroll is not { } scroll) return;
        _lastOffset = scroll.OffsetY;
        _lastMax = scroll.MaxOffset.Y;
        SetPinned(_lastMax - _lastOffset <= tolerance);
    }

    private void Follow()
    {
        if (_scroll is not { } scroll || !IsPinned || _isTouched || _glide.IsRunning) return;
        var end = scroll.MaxOffset.Y;
        if (Math.Abs(end - scroll.OffsetY) > 0.5) scroll.JumpTo(scroll.OffsetX, end);
        _lastOffset = scroll.OffsetY;
        _lastMax = end;
    }

    private void OnLayoutCompleted(UIRoot root)
    {
        if (_scroll is not { } scroll) return;
        var had = _lastMax > 1;
        var max = scroll.MaxOffset.Y;
        if (IsPinned) Follow();
        else if (max <= 1) SetPinned(true);
        _lastMax = max;
        if (had != max > 1) Changed?.Invoke();
    }

    private void OnScrolled(ScrollEvent e)
    {
        if (_scroll is not { } scroll) return;
        var offset = scroll.OffsetY;
        var max = scroll.MaxOffset.Y;
        var delta = offset - _lastOffset;
        // A list that got shorter pushes the offset up by itself; that is not the person scrolling.
        var pushed = Math.Max(0, _lastMax - max);
        _lastOffset = offset;
        _lastMax = max;
        Scrolled?.Invoke();
        if (_glide.IsRunning) return;
        if (delta < -(pushed + 1) && max - offset > 1)
        {
            SetPinned(false);
            ScrolledUp?.Invoke();
        }
        else if (delta > 0.5 && max - offset <= tolerance)
        {
            SetPinned(true);
        }
    }

    private void SetPinned(bool pinned)
    {
        if (IsPinned == pinned) return;
        IsPinned = pinned;
        Changed?.Invoke();
    }
}
