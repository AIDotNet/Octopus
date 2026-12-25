using AwA.Arc;
using AwA.Arc.Gestures;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.UI;
using Octopus.Mobile.Diagnostics;
using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Shell;

public enum MobileNavigationKind
{
    Push,
    Pop,
}

/// <summary>
/// The pages of the app, one above the other. A page that is covered stays mounted (hidden), so going back finds it as
/// it was left: scroll position, half-typed text, open connections. Arc's own stack builds the page below anew.
/// A push slides in from the right, a pop back out, and dragging from the left edge peeks at the page below.
/// </summary>
public sealed partial class MobileNavigationStack : Component
{
    private enum Transition
    {
        None,
        Push,
        Pop,
        Peek,
    }

    /// <summary>How far the page below moves along, as a part of the width.</summary>
    public const double ParallaxFraction = 0.3;

    /// <summary>The strip at the left edge where a swipe back may begin.</summary>
    public const double EdgeWidth = 24.0;

    private const double DragThreshold = 8.0;
    private const double FlickVelocity = 500.0;
    private static readonly TimeSpan Projection = TimeSpan.FromSeconds(0.2);
    private static readonly TimeSpan FirstFrame = TimeSpan.FromMilliseconds(16);
    private static bool? s_usesSystemBackGestureOverride;

    private readonly List<Layer> _layers = [];
    private readonly Ref<Element> _host = new();
    private readonly Ref<Element> _dim = new();
    private readonly MotionValue _x = new();
    private long? _swipePointer;
    private Point _swipeStart;
    private double _swipeLastX;
    private long _swipeLastTime;
    private double _swipeVelocity;
    private bool _swipeActive;
    private Transition _transition;
    private Layer? _under;
    private Layer? _sliding;
    private bool _startPush;
    private IDisposable? _starting;
    private int _transitionId;
    private int _nextId;

    public MobileNavigationStack()
    {
        _x.OnUpdate = _ => Apply();
    }

    /// <summary>Android and HarmonyOS have a back gesture of their own at both edges; the app must not have a second one.</summary>
    public static bool UsesSystemBackGesture
    {
        get => s_usesSystemBackGestureOverride ?? MobileHost.HasSystemBackGesture;
        set => s_usesSystemBackGestureOverride = value;
    }

    internal static void ResetUsesSystemBackGesture() => s_usesSystemBackGestureOverride = null;

    public bool IsSwipeBackEnabled { get; set; } = true;

    /// <summary>Asked before a swipe back begins: an open sheet keeps the gesture to itself.</summary>
    public Func<bool>? CanBeginSwipeBack { get; set; }

    public Component? RootPage => _layers.Count > 0 ? _layers[0].Page : null;

    public Component? Top => _layers.Count > 0 ? _layers[^1].Page : null;

    public int Depth => _layers.Count;

    public bool CanGoBack => _layers.Count > 1;

    internal bool IsTransitioning => _transition != Transition.None;

    public event Action<MobileNavigationKind, Component?>? Navigated;

    /// <summary>The page that shows again after the one above it left.</summary>
    public event Action<Component>? PageRevealed;

    /// <summary>The page that is no longer on top because another one came above it.</summary>
    public event Action<Component>? PageCovered;

    /// <summary>A page that left the stack for good.</summary>
    public event Action<Component>? PageClosed;

    /// <summary>Starts over with <paramref name="page"/>; the pages that were there are dropped without a notice.</summary>
    public void SetRoot(Component page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Settle();
        _layers.Clear();
        _layers.Add(new Layer(_nextId++, page));
        Changed();
    }

    public void Push(Component page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Settle();
        ClearFocusedInput();
        var previous = _layers.Count > 0 ? _layers[^1] : null;
        var layer = new Layer(_nextId++, page);
        _layers.Add(layer);
        if (Animates && previous is not null)
        {
            _under = previous;
            _sliding = layer;
            _transition = Transition.Push;
            _startPush = true;
        }
        Changed();
        if (previous is not null) PageCovered?.Invoke(previous.Page);
        Navigated?.Invoke(MobileNavigationKind.Push, page);
    }

    /// <summary>Puts <paramref name="page"/> in the place of the top page and returns that one; the caller closes it.</summary>
    public Component? ReplaceTop(Component page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Settle();
        ClearFocusedInput();
        if (_layers.Count < 2)
        {
            Push(page);
            return null;
        }
        var old = _layers[^1].Page;
        _layers[^1] = new Layer(_nextId++, page);
        Changed();
        Navigated?.Invoke(MobileNavigationKind.Push, page);
        return old;
    }

    public bool Pop()
    {
        Settle();
        if (_layers.Count < 2) return false;
        ClearFocusedInput();
        _sliding = _layers[^1];
        _under = _layers[^2];
        CommitPop(null);
        return true;
    }

    public bool PopToRoot()
    {
        Settle();
        if (_layers.Count < 2) return false;
        for (var i = _layers.Count - 2; i > 0; i--)
        {
            var middle = _layers[i];
            _layers.RemoveAt(i);
            NotifyPageClosed(middle.Page);
        }
        return Pop();
    }

    /// <summary>Ends a running transition at once, as if it had come to its end.</summary>
    internal void Settle()
    {
        _transitionId++;
        _starting?.Dispose();
        _starting = null;
        _startPush = false;
        if (_transition == Transition.None) return;
        _x.Stop();
        Complete();
    }

    internal bool CanStartSwipeAt(double x) =>
        IsSwipeBackEnabled
        && !UsesSystemBackGesture
        && x is >= 0 and <= EdgeWidth
        && _layers.Count > 1
        && _transition == Transition.None
        && (CanBeginSwipeBack?.Invoke() ?? true);

    protected override void OnUnmount()
    {
        Settle();
        _x.Stop();
        ResetSwipeState();
        base.OnUnmount();
    }

    protected override Node Build()
    {
        // A new object each time: without a dependency that changes, an effect runs after the first build only.
        UseEffect(() =>
        {
            StartPush();
            return null;
        }, new object());

        var layers = new NodeList();
        foreach (var layer in _layers) layers.Add(BuildLayer(layer));
        // The page sliding out has left the stack already, but not the screen.
        if (_transition == Transition.Pop && _sliding is { } leaving) layers.Add(BuildLayer(leaving));
        layers.Add(new Div
        {
            Key = "dim",
            Ref = _dim,
            Class = _transition == Transition.None ? "nav-dim" : "nav-dim shown",
        });
        return new Div
        {
            Class = "nav-stack",
            Ref = _host,
            OnPointerDownCapture = OnHostPointerDown,
            OnPointerMoveCapture = OnHostPointerMove,
            OnPointerUpCapture = OnHostPointerUp,
            OnPointerCancel = OnHostPointerCancel,
            Children = layers,
        };
    }

    private Div BuildLayer(Layer layer)
    {
        var isSliding = ReferenceEquals(layer, _sliding);
        var isUnder = ReferenceEquals(layer, _under);
        var isTop = _transition != Transition.Pop && ReferenceEquals(layer, _layers[^1]);
        var cls = isSliding ? "nav-layer sliding" : isUnder ? "nav-layer under" : isTop ? "nav-layer" : "nav-layer covered";
        return new Div
        {
            Key = layer.Id,
            Ref = layer.Element,
            Class = cls,
            Style = isSliding && _transition == Transition.Push ? "transform: translateX(100%);" : "",
            Children = [layer.Page],
        };
    }

    private bool Animates => IsMounted && Width > 0 && ArcThemeManager.Peek().MotionLevel == ArcMotionLevel.Full && !MobileHost.PreferReducedMotion;

    private double Width => _host.Current?.BoundingRect.Width ?? 0;

    private double HostLeft => _host.Current?.BoundingRect.Left ?? 0;

    private void Changed()
    {
        if (IsMounted) Invalidate();
    }

    private void ClearFocusedInput() => Root?.FocusManager.ClearFocus();

    // Only touches starting in the left edge strip (when swipe-back is allowed) participate, so horizontal drags
    // inside sliders, cards, and bottom sheets never have their pointer capture stolen by the navigation stack.
    private void OnHostPointerDown(PointerEvent e)
    {
        if (_swipePointer is not null || !e.IsPrimary) return;
        if (!CanStartSwipeAt(e.Position.X - HostLeft)) return;
        _swipePointer = e.PointerId;
        _swipeStart = e.Position;
        _swipeLastX = e.Position.X;
        _swipeLastTime = Environment.TickCount64;
        _swipeVelocity = 0;
        _swipeActive = false;
    }

    private void OnHostPointerMove(PointerEvent e)
    {
        if (_swipePointer != e.PointerId) return;
        var dx = e.Position.X - _swipeStart.X;
        var dy = e.Position.Y - _swipeStart.Y;
        if (!_swipeActive)
        {
            if ((dx * dx) + (dy * dy) <= DragThreshold * DragThreshold) return;
            if (dx <= 0 || Math.Abs(dy) > Math.Abs(dx) || !CanStartSwipeAt(_swipeStart.X - HostLeft))
            {
                _swipePointer = null;
                return;
            }
            _swipeActive = true;
            _host.Current?.SetPointerCapture(e.PointerId);
            BeginPeek();
        }

        var now = Environment.TickCount64;
        if (now > _swipeLastTime) _swipeVelocity = (e.Position.X - _swipeLastX) * 1000.0 / (now - _swipeLastTime);
        _swipeLastX = e.Position.X;
        _swipeLastTime = now;
        MovePeek(dx);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void OnHostPointerUp(PointerEvent e) => FinishSwipe(e, cancelled: false);

    private void OnHostPointerCancel(PointerEvent e) => FinishSwipe(e, cancelled: true);

    private void FinishSwipe(PointerEvent e, bool cancelled)
    {
        if (_swipePointer != e.PointerId) return;
        var wasActive = _swipeActive;
        var velocity = cancelled ? 0.0 : _swipeVelocity;
        ResetSwipeState();
        if (!wasActive) return;
        _host.Current?.ReleasePointerCapture(e.PointerId);
        EndPeek(velocity);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void ResetSwipeState()
    {
        _swipePointer = null;
        _swipeActive = false;
        _swipeVelocity = 0;
    }

    // The new page's first build and layout are the most expensive frame; the slide starts in the one after, or it
    // would skip its first part.
    private void StartPush()
    {
        if (!_startPush) return;
        _startPush = false;
        _x.Jump(Width);
        var id = _transitionId;
        _starting = Root?.Clock?.Schedule(FirstFrame, () =>
        {
            _starting = null;
            if (id == _transitionId) Animate(0.0, null, Transition.Push);
        });
        if (_starting is null) Settle();
    }

    private void Animate(double target, double? velocity, Transition kind)
    {
        var id = ++_transitionId;
        _x.AnimateTo(Animates ? Root?.Clock : null, target, ArcSpring.Smooth, velocity, () =>
        {
            if (id == _transitionId && _transition == kind) Complete();
        });
    }

    private void Apply()
    {
        var width = Width;
        if (_transition == Transition.None || width <= 0) return;
        var x = Math.Clamp(_x.Peek(), 0.0, width);
        Shift(_sliding, x);
        Shift(_under, -ParallaxFraction * (width - x));
        _dim.Current?.SetStyleOverride("opacity", FormattableString.Invariant($"{1.0 - x / width:0.###}"));
    }

    private static void Shift(Layer? layer, double x) =>
        layer?.Element.Current?.SetStyleOverride("transform", FormattableString.Invariant($"translate3d({x:0.##}px, 0, 0)"));

    private static void Unshift(Layer? layer) => layer?.Element.Current?.SetStyleOverride("transform", null);

    private void CommitPop(double? velocity)
    {
        _layers.RemoveAt(_layers.Count - 1);
        var continues = _transition == Transition.Peek;
        _transition = Transition.Pop;
        if (!continues) _x.Jump(0.0);
        Changed();
        Navigated?.Invoke(MobileNavigationKind.Pop, Top);
        // Listeners may have navigated on already, which settled this pop.
        if (_transition == Transition.Pop) Animate(Width, velocity, Transition.Pop);
    }

    private void Complete()
    {
        var kind = _transition;
        var sliding = _sliding;
        var under = _under;
        _transition = Transition.None;
        _sliding = null;
        _under = null;
        Unshift(sliding);
        Unshift(under);
        _dim.Current?.SetStyleOverride("opacity", null);
        Changed();
        if (kind != Transition.Pop) return;
        if (sliding is not null) NotifyPageClosed(sliding.Page);
        if (Top is { } revealed) PageRevealed?.Invoke(revealed);
    }

    private void BeginPeek()
    {
        ClearFocusedInput();
        _under = _layers[^2];
        _sliding = _layers[^1];
        _transition = Transition.Peek;
        _x.Jump(0.0);
        Changed();
    }

    private void MovePeek(double offset)
    {
        if (_transition == Transition.Peek) _x.Jump(Math.Clamp(offset, 0.0, Width));
    }

    private void EndPeek(double velocity)
    {
        if (_transition != Transition.Peek) return;
        ReadOnlySpan<double> points = [0.0, Width];
        var projection = SnapProjection.Linear(Projection, 0, FlickVelocity);
        if (MomentumProjector.SelectSnapPoint(points, _x.Peek(), velocity, in projection) == 1) CommitPop(velocity);
        else Animate(0.0, velocity, Transition.Peek);
    }

    private void NotifyPageClosed(Component page)
    {
        PageClosed?.Invoke(page);
        if (page is not IClosablePage closable) return;
        try
        {
            closable.OnClosed();
        }
        catch (Exception ex)
        {
            MobileDiagnostics.RecordCrash($"MobileNavigationStack.Close({page.GetType().Name})", ex, isTerminating: false, isRecovered: true);
        }
    }

    private sealed class Layer(int id, Component page)
    {
        public int Id { get; } = id;
        public Component Page { get; } = page;
        public Ref<Element> Element { get; } = new();
    }
}
