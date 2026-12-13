using Avalonia;
using Avalonia.Controls;

namespace Octopus.App.Files.Videos;

/// <summary>
/// Fits an aspect-ratio-driven child (such as Arc's <c>VideoPlayer</c>) inside both width and height constraints
/// without scaling down its UI controls or clipping the bottom control bar on portrait or short viewports.
/// </summary>
public sealed class VideoFitBox : Decorator
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;

        child.Measure(availableSize);
        var desired = child.DesiredSize;
        if (!double.IsInfinity(availableSize.Height) && desired.Height > availableSize.Height + 0.5)
        {
            // VideoPlayerFrame computes width from height when width is unbounded, preserving its aspect ratio.
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            desired = child.DesiredSize;
            if (!double.IsInfinity(availableSize.Width) && desired.Width > availableSize.Width + 0.5)
            {
                child.Measure(new Size(availableSize.Width, availableSize.Height));
                desired = child.DesiredSize;
            }
        }

        var width = double.IsInfinity(availableSize.Width) ? desired.Width : Math.Min(availableSize.Width, desired.Width);
        var height = double.IsInfinity(availableSize.Height) ? desired.Height : Math.Min(availableSize.Height, desired.Height);
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;

        var desired = child.DesiredSize;
        var width = Math.Min(finalSize.Width, desired.Width > 0 ? desired.Width : finalSize.Width);
        var height = Math.Min(finalSize.Height, desired.Height > 0 ? desired.Height : finalSize.Height);
        var x = Math.Max(0, (finalSize.Width - width) / 2);
        var y = Math.Max(0, (finalSize.Height - height) / 2);
        child.Arrange(new Rect(x, y, width, height));
        return finalSize;
    }
}
