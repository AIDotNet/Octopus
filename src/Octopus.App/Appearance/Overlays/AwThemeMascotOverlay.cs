using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance.Overlays;

/// <summary>
/// Non-interactive vector mascot perched on the composer's upper edge (<see cref="MascotEffect"/>).
/// Replaces the SkiaSharp.Skottie renderer with a lightweight, Skia-free <see cref="DrawingSurface"/> +
/// vector mascot whose bobbing and tentacle cadence smoothly accelerate when an agent is working.
/// Does zero work when no mascot effect is active. 1:1 AwAUI counterpart of <c>ThemeMascotOverlay</c>.
/// </summary>
public sealed class AwThemeMascotOverlay : Component
{
    private double _cycle;
    private double _workingBlend;
    private readonly Action<DrawingSurfacePaintContext> _draw;
    private readonly AwOverlayTicker _ticker;
    private int _version;

    public AwThemeMascotOverlay()
    {
        _draw = DrawCore;
        _ticker = new AwOverlayTicker(Advance);
    }

    public bool IsAgentWorking { get; set; }

    /// <summary>False while the host tab is in the background: the overlay then stays mounted but runs no animation.</summary>
    public bool IsHostVisible { get; set; } = true;

    public AwThemeEffectsState? EffectsState { get; set; }

    public ClassValue Class { get; set; }

    private AwThemeEffectsState State => EffectsState ?? AwThemeEffectsState.Current;

    protected override void OnMount()
    {
        State.EffectsChanged += OnEffectsChanged;
        UpdateMotionState();
    }

    protected override void OnUnmount()
    {
        State.EffectsChanged -= OnEffectsChanged;
        _ticker.Stop();
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        _version++;
        UpdateMotionState();
        Invalidate();
    }

    private MascotEffect? ResolveEffect()
    {
        var mascot = State.Effects?.Mascot;
        return mascot is not null && mascot.Opacity > 0.005 ? mascot : null;
    }

    // The head floats above the card and its working glow reaches 1.08 sizes up from the edge, plus the bob.
    private static AwOverlayBleed ResolveBleed(MascotEffect effect) =>
        new(Top: ((float)Math.Clamp(effect.Size, 20.0, 96.0) * 1.08f) + 5f, Side: 4f);

    private bool NeedsAnimation()
    {
        var state = State;
        if (!IsMounted || !IsHostVisible || !state.IsWindowActive || state.IsReduceMotionEnabled)
        {
            return false;
        }

        var mascot = ResolveEffect();
        if (mascot is null)
        {
            return false;
        }

        var speed = IsAgentWorking ? mascot.WorkingSpeed : mascot.IdleSpeed;
        return speed > 0.005;
    }

    private void UpdateMotionState() => _ticker.Sync(Root, NeedsAnimation());

    private void Advance(double seconds)
    {
        if (ResolveEffect() is not { } mascot)
        {
            return;
        }

        var speed = Math.Clamp(IsAgentWorking ? mascot.WorkingSpeed : mascot.IdleSpeed, 0.0, 4.0);

        // The eyes run at half the cycle, so the phase may only wrap after two turns.
        _cycle = (_cycle + (seconds * speed / 2.4)) % 2.0;
        _workingBlend += ((IsAgentWorking ? 1.0 : 0.0) - _workingBlend) * (1.0 - Math.Exp(-seconds * 6.0));
    }

    protected override Node Build()
    {
        var effect = ResolveEffect();
        if (effect is null)
        {
            var placeholder = new Div { Style = "display: none;" };
            placeholder.Attributes["data-overlay"] = "mascot";
            placeholder.Attributes["aria-hidden"] = "true";
            return placeholder;
        }

        var paintVersion = HashCode.Combine(
            _version,
            IsAgentWorking,
            effect,
            State.IsDark,
            State.AccentHex);

        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            Ref = _ticker.Surface,
            ClipToBounds = false,
            Style = ResolveBleed(effect).Style,
            Class = Class.IsEmpty ? (ClassValue)"octopus-overlay-layer" : (ClassValue)("octopus-overlay-layer " + Class),
        };
        surface.Attributes["data-overlay"] = "mascot";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwThemeMascotOverlay o
        && o.IsAgentWorking == IsAgentWorking
        && o.IsHostVisible == IsHostVisible
        && ReferenceEquals(o.EffectsState, EffectsState)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AwThemeMascotOverlay)other;
        if (!ReferenceEquals(EffectsState, o.EffectsState) && IsMounted)
        {
            State.EffectsChanged -= OnEffectsChanged;
            EffectsState = o.EffectsState;
            State.EffectsChanged += OnEffectsChanged;
        }
        else
        {
            EffectsState = o.EffectsState;
        }

        IsAgentWorking = o.IsAgentWorking;
        IsHostVisible = o.IsHostVisible;
        Class = o.Class;
        if (IsMounted)
        {
            UpdateMotionState();
        }
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var effect = ResolveEffect();
        if (effect is null)
        {
            return;
        }

        var box = ResolveBleed(effect).HostRect(ctx.ContentBox);
        if (box.Width < 24f || box.Height < 12f)
        {
            return;
        }

        var size = (float)Math.Clamp(effect.Size, 20.0, 96.0);
        var opacity = (float)Math.Clamp(effect.Opacity, 0.0, 1.0);
        var phase = (float)_cycle * MathF.PI * 2f;
        var blend = Math.Clamp((float)_workingBlend, 0f, 1f);
        var bob = MathF.Sin(phase) * (1.8f + 1.4f * blend);

        var cx = string.Equals(effect.Placement, "composer-top-left", StringComparison.OrdinalIgnoreCase)
            ? box.Left + size * 0.7f
            : box.Right - size * 0.7f;
        var cy = box.Top - size * 0.36f + bob;

        var tint = ResolveTint(effect.Tint, State.AccentHex);
        var bodyColor = tint.WithAlpha(opacity);
        var highlightColor = Color.White.WithAlpha(opacity * 0.35f);
        var eyeColor = Color.White.WithAlpha(opacity * 0.95f);
        var pupilColor = Color.FromRgb(0x18, 0x18, 0x1B).WithAlpha(opacity);

        var dc = ctx.DrawingContext;
        var headRadius = size * 0.34f;

        // Soft ambient glow when working.
        if (blend > 0.05f)
        {
            ReadOnlySpan<GradientStop> glowStops =
            [
                new GradientStop(0f, tint.WithAlpha(opacity * 0.32f * blend)),
                new GradientStop(1f, tint.WithAlpha(0f)),
            ];
            var glowBrush = new RadialGradientBrush(new Point(cx, cy), headRadius * 2.1f, glowStops, SpreadMode.Pad, null);
            dc.FillCircle(new Point(cx, cy), headRadius * 2.1f, new Paint(glowBrush));
        }

        // Four stylized tentacles swaying gently on the composer rim.
        var tentacleStroke = new Stroke(MathF.Max(2f, size * 0.085f), StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);
        for (var i = 0; i < 4; i++)
        {
            var tOffset = (i - 1.5f) * (headRadius * 0.48f);
            var sway = MathF.Sin(phase + i * 0.9f) * (2.2f + 1.8f * blend);
            var start = new Point(cx + tOffset, cy + headRadius * 0.65f);
            var end = new Point(cx + tOffset + sway, cy + headRadius * 1.25f);
            dc.DrawLine(start, end, bodyColor, tentacleStroke);
        }

        // Octopus head dome + specular highlight.
        dc.FillCircle(new Point(cx, cy), headRadius, bodyColor);
        dc.FillCircle(new Point(cx - headRadius * 0.28f, cy - headRadius * 0.28f), headRadius * 0.28f, highlightColor);

        // Expressive eyes.
        var eyeOffsetX = headRadius * 0.34f;
        var eyeY = cy + headRadius * 0.04f;
        var eyeR = MathF.Max(2.2f, headRadius * 0.23f);
        var pupilR = eyeR * 0.52f;
        var lookX = MathF.Cos(phase * 0.5f) * (eyeR * 0.22f);

        dc.FillCircle(new Point(cx - eyeOffsetX, eyeY), eyeR, eyeColor);
        dc.FillCircle(new Point(cx + eyeOffsetX, eyeY), eyeR, eyeColor);
        dc.FillCircle(new Point(cx - eyeOffsetX + lookX, eyeY), pupilR, pupilColor);
        dc.FillCircle(new Point(cx + eyeOffsetX + lookX, eyeY), pupilR, pupilColor);
    }

    private static Color ResolveTint(string? tintHex, string? accentHex)
    {
        if (ThemeColor.TryParse(tintHex, out var tc))
        {
            return Color.FromRgb(tc.R, tc.G, tc.B);
        }

        if (ThemeColor.TryParse(accentHex, out var acc))
        {
            return Color.FromRgb(acc.R, acc.G, acc.B);
        }

        return Color.FromRgb(0xFF, 0x7A, 0x38);
    }
}
