using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Voice;

/// <summary>The loudness of the last moments as bars, newest at the right. It only repaints when a level comes in.</summary>
public sealed partial class VoiceWaveform() : PaintedView(TimeSpan.FromSeconds(1))
{
    private const float BarWidth = 3;
    private const float Gap = 2.5f;
    private const float MinBar = 3;
    private readonly double[] _history = new double[64];
    private double _shown = double.NaN;
    private int _newest;

    /// <summary>The loudness now, 0 to 1.</summary>
    public double Level { get; set; }

    /// <summary>Letting go now would throw the recording away.</summary>
    public bool IsCancelling { get; set; }

    protected override bool IsAnimated => false;

    protected override AwAUI.UI.Node Build()
    {
        if (!Level.Equals(_shown))
        {
            _shown = Level;
            // A little smoothing against the bars jumping on every chunk.
            var previous = _history[_newest];
            _newest = (_newest + 1) % _history.Length;
            _history[_newest] = Math.Clamp(0.65 * Level + 0.35 * previous, 0, 1);
        }
        return base.Build();
    }

    protected override int PaintKey => HashCode.Combine(_newest, _shown, IsCancelling);

    protected override void Paint(DrawingContext drawing, float width, float height)
    {
        var tokens = ArcThemeManager.PeekTokens();
        var color = IsCancelling ? tokens.Danger : tokens.Accent;
        var count = Math.Min(_history.Length, (int)((width + Gap) / (BarWidth + Gap)));
        // Centered: the bars fill from the middle when there are fewer than the width holds.
        var x = (width - (count * (BarWidth + Gap) - Gap)) / 2;
        for (var i = count - 1; i >= 0; i--)
        {
            var bar = Math.Max(MinBar, (float)_history[(_newest - i + _history.Length) % _history.Length] * height);
            drawing.FillRoundRect(new RoundRect(new Rect(x, (height - bar) / 2, BarWidth, bar), BarWidth / 2), color);
            x += BarWidth + Gap;
        }
    }
}
