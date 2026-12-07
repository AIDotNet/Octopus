using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Motion;

namespace Octopus.Mobile.Common;

/// <summary>
/// Bespoke non-circular Liquid Glass data-loading animation for <see cref="Octopus.Mobile.Bots.BotHomePage"/>:
/// combines organic drifting aurora light blobs, symmetric undulating optical-fiber data ribbons with
/// gliding light packets streaming into the Octopus Logo squircle, a 9-bar ocean-wave gradient spectrum,
/// and diagonal-shimmer conversation skeleton cards below.
/// Zero spinning circles; pauses automatically when hidden, detached, or backgrounded, and renders a calm
/// static composition when <see cref="ArcMotionLevel.Off"/> is active.
/// </summary>
public sealed class OctopusLaunchLoader : Control
{
    public static readonly StyledProperty<bool> ShowChatSkeletonProperty =
        AvaloniaProperty.Register<OctopusLaunchLoader, bool>(nameof(ShowChatSkeleton), true);

    public static readonly StyledProperty<double> EmblemCenterYProperty =
        AvaloniaProperty.Register<OctopusLaunchLoader, double>(nameof(EmblemCenterY), 88.0);

    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);
    private static readonly double[] SpectrumEnvelope = [0.42, 0.65, 0.85, 0.96, 1.0, 0.96, 0.85, 0.65, 0.42];
    private static readonly double[] FiberVerticalOffsets = [-22.0, 0.0, 22.0];
    private static readonly double[] FiberSpeeds = [0.44, 0.56, 0.38];
    private static readonly double[] FiberPhaseOffsets = [0.0, 0.37, 0.71];

    private readonly List<Visual> _watchedAncestors = [];
    private DispatcherTimer? _timer;
    private double _elapsedSeconds;
    private DateTime _lastTickUtc;
    private bool _attached;

    private global::Avalonia.Styling.ThemeVariant? _cachedThemeVariant;
    private Color _brandOrange;
    private Color _brandCoral;
    private Color _brandIndigo;
    private Color _surfaceColor;
    private Color _surfaceMutedColor;
    private Color _borderColor;
    private Color _shimmerHighlight;

    static OctopusLaunchLoader()
    {
        AffectsRender<OctopusLaunchLoader>(ShowChatSkeletonProperty, EmblemCenterYProperty);
        IsVisibleProperty.Changed.AddClassHandler<OctopusLaunchLoader>((view, _) => view.SyncAnimation());
    }

    public bool ShowChatSkeleton
    {
        get => GetValue(ShowChatSkeletonProperty);
        set => SetValue(ShowChatSkeletonProperty, value);
    }

    /// <summary>Vertical center (in DIPs) of the Octopus Logo tile so fibers &amp; aurora align pixel-perfectly.</summary>
    public double EmblemCenterY
    {
        get => GetValue(EmblemCenterYProperty);
        set => SetValue(EmblemCenterYProperty, value);
    }

    /// <summary>True while the animation timer is actively running (for tests).</summary>
    internal bool IsTimerRunning => _timer is { IsEnabled: true };

    /// <summary>Current accumulated animation phase in seconds (for tests).</summary>
    internal double ElapsedSeconds => _elapsedSeconds;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _cachedThemeVariant = null;
        HookAncestors();
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        SyncAnimation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        UnhookAncestors();
        EffectiveViewportChanged -= OnEffectiveViewportChanged;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    private void HookAncestors()
    {
        UnhookAncestors();
        var parent = this.GetVisualParent();
        while (parent is not null)
        {
            parent.PropertyChanged += OnAncestorPropertyChanged;
            _watchedAncestors.Add(parent);
            parent = parent.GetVisualParent();
        }
    }

    private void UnhookAncestors()
    {
        foreach (var ancestor in _watchedAncestors)
        {
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        }
        _watchedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            SyncAnimation();
        }
    }

    private void OnEffectiveViewportChanged(object? sender, global::Avalonia.Layout.EffectiveViewportChangedEventArgs e) =>
        SyncAnimation();

    private void OnPreferencesChanged() => Dispatcher.UIThread.Post(() =>
    {
        _cachedThemeVariant = null;
        InvalidateVisual();
    });

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 340 : availableSize.Width;
        var minHeight = ShowChatSkeleton ? 420 : 156;
        var height = double.IsInfinity(availableSize.Height) ? minHeight : Math.Max(minHeight, availableSize.Height);
        return new Size(width, height);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 8 || bounds.Height <= 8) return;

        EnsureThemePalette();

        var reduced = ArcMotion.GetLevel(this) == ArcMotionLevel.Off;
        if (_attached && IsVisible && IsEffectivelyVisible && !MobileHost.IsBackgrounded && !reduced && !IsTimerRunning)
        {
            Dispatcher.UIThread.Post(SyncAnimation, DispatcherPriority.Render);
        }
        var t = reduced ? 0.85 : _elapsedSeconds;

        var cx = bounds.Width / 2.0;
        var cy = EmblemCenterY;

        // 1. Soft organic Lissajous aurora clouds drifting gently behind the logo (no circular spin).
        DrawAuroraCloud(context, new Point(cx - 18 + Math.Sin(t * 1.1) * 14, cy - 6 + Math.Cos(t * 0.85) * 9), 74, _brandOrange, 54);
        DrawAuroraCloud(context, new Point(cx + 20 + Math.Cos(t * 0.95) * 14, cy + 8 + Math.Sin(t * 1.15) * 9), 70, _brandIndigo, 46);

        // 2. Symmetric undulating optical-fiber "tentacle" data streams flowing into both sides of the Octopus Logo.
        var edgeInset = Math.Max(18.0, bounds.Width * 0.06);
        var logoHalf = 38.0;
        if (cx - logoHalf - edgeInset > 26)
        {
            DrawDataFibers(context, edgeInset, cx - logoHalf, cy, t, mirrorRight: false);
            DrawDataFibers(context, bounds.Width - edgeInset, cx + logoHalf, cy, t, mirrorRight: true);
        }

        // 3. Soft squircle Liquid Glass halo frame around the 62x62 Logo with diagonal specular sheen.
        var frameSize = 76.0;
        var frameRect = new Rect(cx - frameSize / 2.0, cy - frameSize / 2.0, frameSize, frameSize);
        var sheenShift = (t * 0.55) % 1.0;
        var frameBorderBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(sheenShift - 0.35, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(sheenShift + 0.65, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(WithAlpha(_brandOrange, 130), 0.0),
                new GradientStop(WithAlpha(_shimmerHighlight, 210), 0.5),
                new GradientStop(WithAlpha(_brandIndigo, 125), 1.0),
            },
        };
        var frameFill = new ImmutableSolidColorBrush(WithAlpha(_surfaceColor, 95));
        context.DrawRectangle(frameFill, new Pen(frameBorderBrush, 1.4), frameRect, 24, 24);

        // 4. 9-Bar Ocean-Wave Gradient Spectrum directly below the Logo (organic breathing equalizer, zero circles).
        var spectrumY = cy + 56.0;
        DrawWaveSpectrum(context, cx, spectrumY, t);

        if (!ShowChatSkeleton) return;

        // 5. Liquid Glass chat-conversation shimmer preview cards below the stage caption.
        var skelTop = cy + 156.0;
        if (skelTop + 140 > bounds.Height) return;

        var padX = 18.0;
        var availW = Math.Max(140, bounds.Width - padX * 2);
        var sweep = (t * 0.68) % 1.5;

        // Right-aligned user bubble skeleton
        var userBubbleW = Math.Min(164, availW * 0.46);
        var userBubbleRect = new Rect(bounds.Width - padX - userBubbleW, skelTop, userBubbleW, 34);
        DrawShimmerCard(context, userBubbleRect, cornerRadius: 16, sweep, phaseOffset: 0.0, accentTint: true);
        DrawShimmerBar(context, new Rect(userBubbleRect.X + 14, userBubbleRect.Y + 12, userBubbleW - 28, 10), sweep, phaseOffset: 0.05);

        // Left-aligned assistant reply card #1 with glowing vertical accent bar
        var card1Y = userBubbleRect.Bottom + 16;
        var card1W = Math.Min(availW * 0.88, 326);
        var card1Rect = new Rect(padX, card1Y, card1W, 96);
        DrawShimmerCard(context, card1Rect, cornerRadius: 16, sweep, phaseOffset: 0.16, accentTint: false);
        var accentEdgeAlpha = (byte)(95 + ShimmerIntensity(sweep, 0.16) * 110);
        context.DrawRectangle(
            new ImmutableSolidColorBrush(WithAlpha(_brandOrange, accentEdgeAlpha)),
            null,
            new Rect(card1Rect.X + 12, card1Rect.Y + 14, 3, 18),
            2, 2);
        DrawShimmerBar(context, new Rect(card1Rect.X + 22, card1Rect.Y + 18, card1W * 0.38, 9), sweep, phaseOffset: 0.20);
        DrawShimmerBar(context, new Rect(card1Rect.X + 14, card1Rect.Y + 40, card1W - 28, 10), sweep, phaseOffset: 0.26);
        DrawShimmerBar(context, new Rect(card1Rect.X + 14, card1Rect.Y + 58, (card1W - 28) * 0.80, 10), sweep, phaseOffset: 0.32);
        DrawShimmerBar(context, new Rect(card1Rect.X + 14, card1Rect.Y + 76, (card1W - 28) * 0.52, 10), sweep, phaseOffset: 0.38);

        // Left-aligned assistant reply card #2
        var card2Y = card1Rect.Bottom + 12;
        if (card2Y + 58 <= bounds.Height - 16)
        {
            var card2W = Math.Min(availW * 0.72, 264);
            var card2Rect = new Rect(padX, card2Y, card2W, 56);
            DrawShimmerCard(context, card2Rect, cornerRadius: 14, sweep, phaseOffset: 0.44, accentTint: false);
            var edge2Alpha = (byte)(85 + ShimmerIntensity(sweep, 0.44) * 110);
            context.DrawRectangle(
                new ImmutableSolidColorBrush(WithAlpha(_brandIndigo, edge2Alpha)),
                null,
                new Rect(card2Rect.X + 12, card2Rect.Y + 13, 3, 14),
                2, 2);
            DrawShimmerBar(context, new Rect(card2Rect.X + 22, card2Rect.Y + 15, card2W * 0.46, 9), sweep, phaseOffset: 0.48);
            DrawShimmerBar(context, new Rect(card2Rect.X + 14, card2Rect.Y + 33, card2W - 34, 9), sweep, phaseOffset: 0.54);
        }
    }

    private static void DrawAuroraCloud(DrawingContext context, Point center, double radius, Color color, byte peakAlpha)
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(WithAlpha(color, peakAlpha), 0.0),
                new GradientStop(WithAlpha(color, (byte)(peakAlpha / 3)), 0.55),
                new GradientStop(WithAlpha(color, 0), 1.0),
            },
        };
        context.DrawEllipse(brush, null, center, radius, radius * 0.82);
    }

    private void DrawDataFibers(DrawingContext context, double startX, double endX, double centerY, double t, bool mirrorRight)
    {
        for (var i = 0; i < FiberVerticalOffsets.Length; i++)
        {
            var offset = FiberVerticalOffsets[i];
            var sway = Math.Sin(t * 1.9 + i * 1.15 + (mirrorRight ? 1.4 : 0.0)) * 5.5;
            var p0 = new Point(startX, centerY + offset * 1.15 + sway);
            var p3 = new Point(endX, centerY + offset * 0.42);
            var midX1 = startX + (endX - startX) * 0.36;
            var midX2 = startX + (endX - startX) * 0.72;
            var p1 = new Point(midX1, centerY + offset * 1.18 - sway * 0.7);
            var p2 = new Point(midX2, centerY + offset * 0.35 + sway * 0.5);

            var geo = new StreamGeometry();
            using (var gc = geo.Open())
            {
                gc.BeginFigure(p0, isFilled: false);
                gc.CubicBezierTo(p1, p2, p3);
                gc.EndFigure(isClosed: false);
            }

            var fiberColor = i == 1 ? _brandOrange : (i == 0 ? _brandCoral : _brandIndigo);
            var trackBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(mirrorRight ? 1 : 0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(mirrorRight ? 0 : 1, 0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(WithAlpha(fiberColor, 10), 0.0),
                    new GradientStop(WithAlpha(fiberColor, 68), 0.65),
                    new GradientStop(WithAlpha(fiberColor, 110), 1.0),
                },
            };
            context.DrawGeometry(null, new Pen(trackBrush, 1.35, lineCap: PenLineCap.Round), geo);

            // Gliding glowing data packet traveling smoothly inward along the cubic Bezier curve.
            var u = (t * FiberSpeeds[i] + FiberPhaseOffsets[i] + (mirrorRight ? 0.5 : 0.0)) % 1.0;
            var easedU = u * u * (3 - 2 * u); // smoothstep acceleration into the Octopus hub
            var head = EvalCubic(p0, p1, p2, p3, easedU);
            var tail = EvalCubic(p0, p1, p2, p3, Math.Max(0, easedU - 0.16));

            var envelope = Math.Sin(easedU * Math.PI); // fades gently in at outer edge and merges into logo
            var packetAlpha = (byte)Math.Clamp(envelope * 235, 0, 255);
            if (packetAlpha > 6)
            {
                var tailPen = new Pen(new ImmutableSolidColorBrush(WithAlpha(fiberColor, (byte)(packetAlpha * 0.55))), 2.6, lineCap: PenLineCap.Round);
                context.DrawLine(tailPen, tail, head);
                context.DrawEllipse(new ImmutableSolidColorBrush(WithAlpha(fiberColor, (byte)(packetAlpha * 0.35))), null, head, 5.2, 5.2);
                context.DrawEllipse(new ImmutableSolidColorBrush(WithAlpha(fiberColor, packetAlpha)), null, head, 2.5, 2.5);
            }
        }
    }

    private void DrawWaveSpectrum(DrawingContext context, double cx, double cy, double t)
    {
        const double barWidth = 4.0;
        const double gap = 5.5;
        var count = SpectrumEnvelope.Length;
        var totalWidth = count * barWidth + (count - 1) * gap;
        var startX = cx - totalWidth / 2.0;

        for (var i = 0; i < count; i++)
        {
            var normalizedX = count > 1 ? (double)i / (count - 1) : 0.5;
            var wave = 0.5 + 0.5 * Math.Sin(t * 4.2 - i * 0.62);
            var height = 5.5 + SpectrumEnvelope[i] * (4.0 + wave * 11.5);
            var x = startX + i * (barWidth + gap);
            var y = cy - height / 2.0;

            var color = normalizedX < 0.5
                ? Blend(_brandOrange, _brandCoral, normalizedX * 2.0)
                : Blend(_brandCoral, _brandIndigo, (normalizedX - 0.5) * 2.0);
            var alpha = (byte)Math.Clamp(115 + wave * 135, 0, 255);

            context.DrawRectangle(
                new ImmutableSolidColorBrush(WithAlpha(color, alpha)),
                null,
                new Rect(x, y, barWidth, height),
                2.0, 2.0);
        }
    }

    private static Point EvalCubic(Point p0, Point p1, Point p2, Point p3, double u)
    {
        var inv = 1.0 - u;
        var inv2 = inv * inv;
        var inv3 = inv2 * inv;
        var u2 = u * u;
        var u3 = u2 * u;
        return new Point(
            inv3 * p0.X + 3 * inv2 * u * p1.X + 3 * inv * u2 * p2.X + u3 * p3.X,
            inv3 * p0.Y + 3 * inv2 * u * p1.Y + 3 * inv * u2 * p2.Y + u3 * p3.Y);
    }

    private void DrawShimmerCard(DrawingContext context, Rect rect, double cornerRadius, double sweep, double phaseOffset, bool accentTint)
    {
        var wave = ShimmerIntensity(sweep, phaseOffset);
        var baseBg = accentTint
            ? WithAlpha(_brandOrange, (byte)(22 + wave * 16))
            : WithAlpha(_surfaceColor, (byte)(150 + wave * 38));
        var border = new Pen(new ImmutableSolidColorBrush(WithAlpha(_borderColor, (byte)(85 + wave * 48))), 1);
        context.DrawRectangle(new ImmutableSolidColorBrush(baseBg), border, rect, cornerRadius, cornerRadius);
    }

    private void DrawShimmerBar(DrawingContext context, Rect rect, double sweep, double phaseOffset)
    {
        if (rect.Width <= 4) return;
        var wave = ShimmerIntensity(sweep, phaseOffset);
        var color = Blend(_surfaceMutedColor, _shimmerHighlight, wave * 0.65);
        var alpha = (byte)Math.Clamp(112 + wave * 100, 0, 255);
        context.DrawRectangle(new ImmutableSolidColorBrush(WithAlpha(color, alpha)), null, rect, 5, 5);
    }

    private static double ShimmerIntensity(double sweep, double offset)
    {
        var dist = Math.Abs(sweep - offset - 0.35);
        return Math.Max(0, 1.0 - dist * 2.4);
    }

    private void EnsureThemePalette()
    {
        var variant = ActualThemeVariant;
        if (Equals(_cachedThemeVariant, variant)) return;
        _cachedThemeVariant = variant;

        var isDark = variant == global::Avalonia.Styling.ThemeVariant.Dark;
        _brandOrange = isDark ? Color.FromRgb(0xFB, 0x92, 0x3C) : Color.FromRgb(0xEA, 0x58, 0x0C);
        _brandCoral = isDark ? Color.FromRgb(0xF4, 0x72, 0xB6) : Color.FromRgb(0xDB, 0x27, 0x77);
        _brandIndigo = isDark ? Color.FromRgb(0x81, 0x8C, 0xF8) : Color.FromRgb(0x63, 0x66, 0xF1);
        _surfaceColor = ResolveColor(ArcDesignTokenKind.Surface, isDark ? Color.FromRgb(0x1C, 0x1E, 0x28) : Color.FromRgb(0xFF, 0xFF, 0xFF));
        _surfaceMutedColor = ResolveColor(ArcDesignTokenKind.SurfaceMuted, isDark ? Color.FromRgb(0x2B, 0x2E, 0x3C) : Color.FromRgb(0xE8, 0xEA, 0xF0));
        _borderColor = ResolveColor(ArcDesignTokenKind.Border, isDark ? Color.FromRgb(0x3B, 0x3E, 0x4E) : Color.FromRgb(0xD4, 0xD8, 0xE2));
        _shimmerHighlight = isDark ? Color.FromRgb(0x66, 0x6D, 0x8A) : Color.FromRgb(0xFF, 0xFF, 0xFF);
    }

    private Color ResolveColor(ArcDesignTokenKind token, Color fallback)
    {
        if (this.TryFindResource(token, ActualThemeVariant, out var value))
        {
            if (value is ISolidColorBrush solid) return solid.Color;
            if (value is Color c) return c;
        }
        return fallback;
    }

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static Color Blend(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * k),
            (byte)Math.Round(a.R + (b.R - a.R) * k),
            (byte)Math.Round(a.G + (b.G - a.G) * k),
            (byte)Math.Round(a.B + (b.B - a.B) * k));
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(StopTimer);
    private void OnForegrounded() => Dispatcher.UIThread.Post(SyncAnimation);

    private void SyncAnimation()
    {
        var shouldRun = _attached
            && IsVisible
            && IsEffectivelyVisible
            && !MobileHost.IsBackgrounded
            && ArcMotion.GetLevel(this) != ArcMotionLevel.Off;
        if (shouldRun) StartTimer();
        else StopTimer();
    }

    private void StartTimer()
    {
        if (_timer is { IsEnabled: true }) return;
        _lastTickUtc = DateTime.UtcNow;
        _timer ??= new DispatcherTimer(FrameInterval, DispatcherPriority.Render, OnTick);
        _timer.Start();
    }

    private void StopTimer()
    {
        _timer?.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_attached || !IsVisible || !IsEffectivelyVisible || MobileHost.IsBackgrounded || ArcMotion.GetLevel(this) == ArcMotionLevel.Off)
        {
            StopTimer();
            return;
        }
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.0, 0.1);
        _lastTickUtc = now;
        _elapsedSeconds += dt;
        InvalidateVisual();
    }
}
