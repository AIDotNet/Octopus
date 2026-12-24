using System.Numerics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.Mobile.Files;

/// <summary>
/// A picture that is pinched, dragged and double-tapped. Where it stands and how large it is lives in the
/// <see cref="MobileImageViewport"/>, which the page's zoom buttons share.
/// </summary>
public sealed partial class MobileImageCanvas : Component
{
    private const float CheckerSize = 8;
    private static readonly Color CheckerLight = Color.FromRgba(128, 128, 128, 24);
    private static readonly Color CheckerDark = Color.FromRgba(128, 128, 128, 48);

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private MobileImageViewport? _watched;
    private Point? _lastPan;
    private bool _pinching;
    private double _pinchStartScale;
    private readonly Ref<Element> _surface = new();
    private readonly DoubleTapGestureRecognizer _doubleTap = new();
    private readonly PinchGestureRecognizer _pinch = new();
    private Element? _listening;
    private int _version;

    public MobileImageCanvas() => _draw = Draw;

    public Bitmap? Source { get; set; }
    public MobileImageViewport? Viewport { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        Watch(Viewport);
        // The gesture events only come from an element with a recognizer for them.
        _listening = _surface.Current;
        _listening?.AddGestureRecognizer(_doubleTap);
        _listening?.AddGestureRecognizer(_pinch);
    }

    protected override void OnUnmount()
    {
        _listening?.RemoveGestureRecognizer(_doubleTap);
        _listening?.RemoveGestureRecognizer(_pinch);
        _listening = null;
        Watch(null);
        _lastPan = null;
        _pinching = false;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (IsMounted) Watch(Viewport);
        return new DrawingSurface(_draw)
        {
            Ref = _surface,
            PaintVersion = HashCode.Combine(_version, Source),
            Class = "image-canvas",
            Style = Style ?? "",
            Role = Role.Image,
            Attributes = { ["data-name"] = Name ?? "" },
            OnContentBoxChanged = (box, _) => Viewport?.SetView(box.Size),
            OnDoubleTap = e =>
            {
                Viewport?.ToggleDoubleTap(Local(e, e.Position));
                e.PreventDefault();
            },
            OnPinch = e =>
            {
                _pinching = e.Phase is GesturePhase.Started or GesturePhase.Changed;
                // Scale is relative to the whole gesture. DeltaScale is an additive change, not a zoom multiplier.
                if (e.Phase == GesturePhase.Started) _pinchStartScale = Viewport?.Scale ?? 1;
                if (_pinching) Viewport?.SetScale(_pinchStartScale * e.Scale, Local(e, e.Focus));
                e.PreventDefault();
            },
            OnWheel = e =>
            {
                Viewport?.ZoomByWheel(-e.DeltaY / 100, Local(e, e.Position));
                e.PreventDefault();
            },
            OnPointerDown = e =>
            {
                if (!e.IsPrimary) return;
                _lastPan = e.Position;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
            },
            OnPointerMove = e =>
            {
                if (!e.IsPrimary || _lastPan is not { } last) return;
                _lastPan = e.Position;
                if (!_pinching) Viewport?.Pan(new Vector2(e.Position.X - last.X, e.Position.Y - last.Y));
            },
            OnPointerUp = e => EndPan(e),
            OnPointerCancel = e => EndPan(e),
        };
    }

    private void EndPan(PointerEvent e)
    {
        if (!e.IsPrimary) return;
        _lastPan = null;
        _pinching = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    private static Point Local(Event e, Point window) =>
        e.CurrentTarget is { BoundingRect: var box } ? new Point(window.X - box.X, window.Y - box.Y) : window;

    private void Draw(DrawingSurfacePaintContext context)
    {
        var box = context.ContentBox;
        if (Source is not { } image || Viewport is not { } viewport || box.Width <= 0 || box.Height <= 0) return;
        if (viewport.View != box.Size) viewport.SetView(box.Size);
        var drawing = context.DrawingContext;
        var rect = viewport.ImageRect;
        var target = Snap(new Rect(rect.X + box.X, rect.Y + box.Y, rect.Width, rect.Height), context.Scale);

        drawing.Save();
        drawing.ClipRect(box);
        DrawChecker(drawing, target, box);
        // Far zoomed in, single pixels are what one wants to see.
        var ratio = target.Width / Math.Max(1, image.Width);
        drawing.DrawImage(image, target, ratio >= 2.5 ? ImageSampling.Nearest : ImageSampling.Linear);
        drawing.Restore();
    }

    private static void DrawChecker(DrawingContext drawing, Rect target, Rect view)
    {
        drawing.FillRect(target, CheckerLight);
        var left = Math.Max(target.Left, view.Left);
        var top = Math.Max(target.Top, view.Top);
        var right = Math.Min(target.Right, view.Right);
        var bottom = Math.Min(target.Bottom, view.Bottom);
        for (var row = (int)((top - target.Top) / CheckerSize); target.Top + row * CheckerSize < bottom; row++)
        {
            var column = (int)((left - target.Left) / CheckerSize);
            if ((row + column) % 2 != 0) column++;
            for (; target.Left + column * CheckerSize < right; column += 2)
            {
                var x = target.Left + column * CheckerSize;
                var y = target.Top + row * CheckerSize;
                drawing.FillRect(
                    Rect.FromLTRB(x, y, Math.Min(x + CheckerSize, target.Right), Math.Min(y + CheckerSize, target.Bottom)),
                    CheckerDark);
            }
        }
    }

    private static Rect Snap(Rect rect, float scale)
    {
        if (scale <= 0) return rect;
        return Rect.FromLTRB(
            MathF.Round(rect.Left * scale) / scale,
            MathF.Round(rect.Top * scale) / scale,
            MathF.Round(rect.Right * scale) / scale,
            MathF.Round(rect.Bottom * scale) / scale);
    }

    private void Watch(MobileImageViewport? viewport)
    {
        if (ReferenceEquals(_watched, viewport)) return;
        _watched?.Changed -= OnViewportChanged;
        _watched = viewport;
        _watched?.Changed += OnViewportChanged;
    }

    private void OnViewportChanged()
    {
        _version++;
        if (IsMounted) Invalidate();
    }
}
