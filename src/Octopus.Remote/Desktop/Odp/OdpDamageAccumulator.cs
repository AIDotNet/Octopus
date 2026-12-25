namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Screen damage that still has to reach the client. X11 reports each damaged area only once, so an area stays here
/// until <see cref="Clear"/> confirms it was sent; a throttled frame or a failed capture must not lose it.
/// Not thread-safe: owned by the capture loop.
/// </summary>
public sealed class OdpDamageAccumulator
{
    /// <summary>Beyond this many rectangles they collapse into their bounding box, so a slow client cannot grow the list.</summary>
    public const int MaxRects = 256;

    private readonly (int X, int Y, int W, int H)[] _rects = new (int, int, int, int)[MaxRects];
    private int _count;

    /// <summary>True when the whole screen has to be sent, whatever the individual rectangles are.</summary>
    public bool IsFullFrame { get; private set; }

    public bool HasDamage => IsFullFrame || _count > 0;

    /// <summary>The pending rectangles; empty for a full frame, which is how <see cref="OdpEncoder"/> expects one.</summary>
    public ReadOnlyMemory<(int X, int Y, int W, int H)> Rects => _rects.AsMemory(0, _count);

    public void Add(int x, int y, int width, int height)
    {
        if (IsFullFrame || width <= 0 || height <= 0) return;
        // Animation and scrolling repeatedly damage the same strip while ACKs are pending. Merge consecutive
        // overlapping regions only when the bounding box is cheaper than walking both rectangles separately.
        if (_count > 0)
        {
            ref var last = ref _rects[_count - 1];
            var left = Math.Min(last.X, x);
            var top = Math.Min(last.Y, y);
            var right = Math.Max(last.X + last.W, x + width);
            var bottom = Math.Max(last.Y + last.H, y + height);
            var w = right - left;
            var h = bottom - top;
            if (w <= last.W + width && h <= last.H + height && (long)w * h <= ((long)last.W * last.H) + ((long)width * height))
            {
                last = (left, top, w, h);
                return;
            }
        }

        if (_count == MaxRects)
        {
            _rects[0] = Union(_rects.AsSpan());
            _count = 1;
        }

        _rects[_count++] = (x, y, width, height);
    }

    public void MarkFullFrame()
    {
        IsFullFrame = true;
        _count = 0;
    }

    /// <summary>Call only after the pending damage was handed to the client.</summary>
    public void Clear()
    {
        IsFullFrame = false;
        _count = 0;
    }

    /// <summary>The on-screen area that covers all pending damage; false when nothing visible is pending.</summary>
    public bool TryGetBounds(int screenWidth, int screenHeight, out (int X, int Y, int W, int H) bounds)
    {
        bounds = default;
        if (!HasDamage || screenWidth <= 0 || screenHeight <= 0) return false;
        if (IsFullFrame)
        {
            bounds = (0, 0, screenWidth, screenHeight);
            return true;
        }

        var union = Union(_rects.AsSpan(0, _count));
        var x0 = Math.Clamp(union.X, 0, screenWidth);
        var y0 = Math.Clamp(union.Y, 0, screenHeight);
        var x1 = Math.Clamp(union.X + union.W, 0, screenWidth);
        var y1 = Math.Clamp(union.Y + union.H, 0, screenHeight);
        if (x0 >= x1 || y0 >= y1) return false;

        bounds = (x0, y0, x1 - x0, y1 - y0);
        return true;
    }

    private static (int X, int Y, int W, int H) Union(ReadOnlySpan<(int X, int Y, int W, int H)> rects)
    {
        var (x0, y0) = (int.MaxValue, int.MaxValue);
        var (x1, y1) = (int.MinValue, int.MinValue);
        foreach (var (x, y, w, h) in rects)
        {
            x0 = Math.Min(x0, x);
            y0 = Math.Min(y0, y);
            x1 = Math.Max(x1, x + w);
            y1 = Math.Max(y1, y + h);
        }

        return (x0, y0, x1 - x0, y1 - y0);
    }
}
