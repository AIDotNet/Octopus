using System.Numerics;
using AwAUI;

namespace Octopus.Mobile.Files;

/// <summary>
/// Pure-geometry zoom and pan state for a mobile image preview.
/// <see cref="Scale"/> is relative to fit-to-screen: <c>1.0</c> fits the entire image inside the viewport with
/// <see cref="FitMargin"/> padding, and values up to <see cref="MaxScale"/> zoom smoothly about any focal point
/// (two-finger pinch midpoint, double-tap point, or wheel cursor) with edge-clamped panning.
/// </summary>
public sealed class MobileImageViewport
{
    public const double FitMargin = 12;
    public const double MinScale = 1.0;
    public const double MaxScale = 6.0;
    public const double DoubleTapScale = 2.5;
    public static readonly double[] Steps = [1.0, 1.5, 2.0, 3.0, 4.0, 6.0];

    public MobileImageViewport(double imageWidth, double imageHeight)
    {
        ImageWidth = Math.Max(1, imageWidth);
        ImageHeight = Math.Max(1, imageHeight);
    }

    public double ImageWidth { get; }
    public double ImageHeight { get; }
    public Size View { get; private set; }
    public double Scale { get; private set; } = MinScale;
    public Vector2 PanOffset { get; private set; }

    /// <summary>Raised whenever <see cref="Scale"/>, <see cref="PanOffset"/>, or <see cref="View"/> changes.</summary>
    public event Action? Changed;

    public bool IsFit => Scale <= MinScale + 0.001;
    public bool CanZoomIn => Scale < MaxScale - 0.01;
    public bool CanZoomOut => Scale > MinScale + 0.01;
    public bool CanPan => RenderedWidth > View.Width + 0.5 || RenderedHeight > View.Height + 0.5;

    /// <summary>Scale multiplier that fits the image uniformly inside <see cref="View"/>.</summary>
    public double FitScale
    {
        get
        {
            if (View.Width <= 0 || View.Height <= 0) return 1.0;
            var availableWidth = Math.Max(1, View.Width - 2 * FitMargin);
            var availableHeight = Math.Max(1, View.Height - 2 * FitMargin);
            return Math.Min(availableWidth / ImageWidth, availableHeight / ImageHeight);
        }
    }

    public double RenderedWidth => ImageWidth * FitScale * Scale;
    public double RenderedHeight => ImageHeight * FitScale * Scale;

    /// <summary>Where the image is drawn inside the canvas in device-independent pixels.</summary>
    public Rect ImageRect
    {
        get
        {
            var w = RenderedWidth;
            var h = RenderedHeight;
            return new Rect((float)((View.Width - w) / 2 + PanOffset.X), (float)((View.Height - h) / 2 + PanOffset.Y), (float)w, (float)h);
        }
    }

    public void SetView(Size view)
    {
        if (View == view) return;
        View = view;
        if (IsFit) PanOffset = default;
        else Clamp();
        Changed?.Invoke();
    }

    /// <summary>
    /// Sets the fit-relative zoom level, keeping the image point under <paramref name="anchor"/> (in viewport coordinates)
    /// anchored in place when supplied.
    /// </summary>
    public void SetScale(double scale, Point? anchor = null)
    {
        if (!double.IsFinite(scale)) return;
        var next = Math.Clamp(scale, MinScale, MaxScale);
        if (next <= MinScale + 0.001)
        {
            var changed = !IsFit || PanOffset != default;
            Scale = MinScale;
            PanOffset = default;
            if (changed) Changed?.Invoke();
            return;
        }

        if (anchor is { } point && View.Width > 0 && View.Height > 0 && Scale > 0)
        {
            var ratio = next / Scale;
            var dx = point.X - (View.Width / 2 + PanOffset.X);
            var dy = point.Y - (View.Height / 2 + PanOffset.Y);
            PanOffset = new Vector2((float)(PanOffset.X + dx * (1 - ratio)), (float)(PanOffset.Y + dy * (1 - ratio)));
        }

        Scale = next;
        Clamp();
        Changed?.Invoke();
    }

    /// <summary>Multiplies current zoom by <paramref name="factor"/> about <paramref name="anchor"/>.</summary>
    public void ZoomByFactor(double factor, Point anchor)
    {
        if (factor <= 0 || !double.IsFinite(factor)) return;
        SetScale(Scale * factor, anchor);
    }

    /// <summary>Zooms smoothly from a mouse wheel delta about <paramref name="anchor"/>.</summary>
    public void ZoomByWheel(double delta, Point anchor) => ZoomByFactor(Math.Pow(1.15, delta), anchor);

    public void ZoomIn() => SetScale(NextStep(Scale, +1));

    public void ZoomOut() => SetScale(NextStep(Scale, -1));

    public void ResetToFit() => SetScale(MinScale);

    /// <summary>Button toggle: Fit -> 200%, any zoomed level -> Fit.</summary>
    public void ToggleFitZoom()
    {
        if (IsFit) SetScale(2.0);
        else ResetToFit();
    }

    /// <summary>Double-tap toggle: Fit -> 250% centered on the tap point, any zoomed level -> Fit.</summary>
    public void ToggleDoubleTap(Point anchor)
    {
        if (IsFit) SetScale(DoubleTapScale, anchor);
        else ResetToFit();
    }

    /// <summary>Pans the zoomed image by <paramref name="delta"/> viewport pixels, clamped to image bounds.</summary>
    public void Pan(Vector2 delta)
    {
        if (!CanPan) return;
        var next = ClampOffset(PanOffset + delta);
        if (next == PanOffset) return;
        PanOffset = next;
        Changed?.Invoke();
    }

    public static double NextStep(double scale, int direction)
    {
        const double tolerance = 0.01;
        if (direction > 0)
        {
            foreach (var step in Steps)
            {
                if (step > scale + tolerance) return step;
            }
            return Steps[^1];
        }
        for (var i = Steps.Length - 1; i >= 0; i--)
        {
            if (Steps[i] < scale - tolerance) return Steps[i];
        }
        return Steps[0];
    }

    private void Clamp() => PanOffset = ClampOffset(PanOffset);

    private Vector2 ClampOffset(Vector2 offset)
    {
        if (View.Width <= 0 || View.Height <= 0) return default;
        var maxX = Math.Max(0, (RenderedWidth - View.Width) / 2);
        var maxY = Math.Max(0, (RenderedHeight - View.Height) / 2);
        return new Vector2((float)Math.Clamp(offset.X, -maxX, maxX), (float)Math.Clamp(offset.Y, -maxY, maxY));
    }
}
