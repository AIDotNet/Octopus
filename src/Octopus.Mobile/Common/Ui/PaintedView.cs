using System.Diagnostics;
using AwA.Arc;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// Something drawn by hand that moves: it repaints at its own (low) rate while it is shown, and stands still in the
/// background and with reduced motion.
/// </summary>
public abstract partial class PaintedView : Component
{
    private readonly Action<DrawingSurfacePaintContext> _draw;
    private readonly Stopwatch _clock = new();
    private readonly UiTimer _timer;
    private readonly Ref<Element> _surface = new();
    private UIRoot? _root;
    private int _frame;

    protected PaintedView(TimeSpan frameInterval)
    {
        _draw = context =>
        {
            var box = context.ContentBox;
            if (box.Width <= 4 || box.Height <= 4) return;
            var drawing = context.DrawingContext;
            drawing.Save();
            drawing.Translate(box.X, box.Y);
            Paint(drawing, box.Width, box.Height);
            drawing.Restore();
        };
        _timer = new UiTimer(frameInterval, NextFrame);
    }

    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected static bool IsDark => ArcThemeManager.Appearance == ArcAppearance.Dark;

    protected static bool IsStill => MobileHost.PreferReducedMotion || ArcThemeManager.MotionLevel == ArcMotionLevel.Off;

    /// <summary>Seconds this view has been moving.</summary>
    protected double Elapsed => _clock.Elapsed.TotalSeconds;

    /// <summary>Whether it moves at all; false for a view that only repaints when it is told to.</summary>
    protected virtual bool IsAnimated => true;

    /// <summary>What else the picture depends on; it is painted again when this changes.</summary>
    protected virtual int PaintKey => 0;

    internal bool IsRunning => _timer.IsEnabled;

    protected abstract void Paint(DrawingContext drawing, float width, float height);

    protected override void OnMount()
    {
        base.OnMount();
        MobileHost.Backgrounded += OnBackgroundChanged;
        MobileHost.Foregrounded += OnBackgroundChanged;
        // What hides or shows this view (a tab, a page on top) goes through a layout.
        _root = Root;
        _root?.LayoutCompleted += OnLayoutCompleted;
        SyncTimer();
    }

    protected override void OnUnmount()
    {
        MobileHost.Backgrounded -= OnBackgroundChanged;
        MobileHost.Foregrounded -= OnBackgroundChanged;
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _root = null;
        _timer.Stop();
        _clock.Stop();
        base.OnUnmount();
    }

    protected override Node Build() => new DrawingSurface(_draw)
    {
        PaintVersion = HashCode.Combine(_frame, IsDark, PaintKey),
        Style = Style ?? "",
        Class = Class ?? "",
        Ref = _surface,
        Attributes = { ["data-name"] = Name ?? GetType().Name, ["aria-hidden"] = "true" },
    };

    /// <summary>Paints again with what has changed.</summary>
    protected void NextFrame()
    {
        _frame++;
        if (IsMounted) Invalidate();
    }

    private bool IsShown => _surface.Current?.BoundingRect is { Width: > 0, Height: > 0 };

    private void OnLayoutCompleted(UIRoot root)
    {
        if (IsShown != _timer.IsEnabled) SyncTimer();
    }

    private void OnBackgroundChanged() => UiDispatcher.Post(SyncTimer);

    private void SyncTimer()
    {
        if (IsMounted && IsShown && IsAnimated && !MobileHost.IsBackgrounded && !IsStill)
        {
            _clock.Start();
            _timer.Start();
        }
        else
        {
            _clock.Stop();
            _timer.Stop();
        }
    }
}
