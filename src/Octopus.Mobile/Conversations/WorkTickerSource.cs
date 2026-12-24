namespace Octopus.Mobile.Conversations;

/// <summary>What the live ticker shows: up to five lines and the lines that just left at the top.</summary>
internal interface IWorkTickerSource
{
    const int MaxVisibleRows = 5;

    int VisibleCount { get; }
    object GetLine(int index);
    object GetExit(int index);

    /// <summary>Clears exiting ghost snapshots once the upward slide has settled.</summary>
    void ClearExiting();

    /// <summary>Raised after a sync with the upward row shift (0..5) and current visible row count (0..5).</summary>
    event Action<int, int>? Updated;
}

/// <summary>
/// Upward-shift detector of the ticker, the same as on the desktop, so batch updates,
/// in-place updates, growth (1 -> 2 -> 3 -> 4 -> 5), and out-of-order completions behave identically.
/// </summary>
internal static class WorkTickerShift
{
    public static int Compute(ReadOnlySpan<object?> prev, int prevCount, ReadOnlySpan<object?> next, int nextCount)
    {
        if (prevCount <= 0 || nextCount <= 0) return 0;

        // 1. Exact suffix-of-prev == prefix-of-next match (handles 0..prevCount-1 row upward shifts cleanly).
        for (var shift = 0; shift < prevCount; shift++)
        {
            var overlap = Math.Min(prevCount - shift, nextCount);
            var match = true;
            for (var i = 0; i < overlap; i++)
            {
                if (!ReferenceEquals(prev[shift + i], next[i]))
                {
                    match = false;
                    break;
                }
            }
            if (match) return shift;
        }

        // 2. Fallback when steps reorder while older top steps drop off (or every slot is replaced at once):
        // count leading items from prev that are no longer present in next.
        var dropped = 0;
        for (var i = 0; i < prevCount; i++)
        {
            if (Contains(prev[i], next, nextCount)) break;
            dropped++;
        }
        return dropped;
    }

    private static bool Contains(object? key, ReadOnlySpan<object?> items, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (ReferenceEquals(key, items[i])) return true;
        }
        return false;
    }
}

/// <summary>How strongly a ticker row shows: the newest at the bottom fully, older ones fading towards the top.</summary>
internal static class WorkTickerOpacity
{
    private static readonly double[] ByDistance = [1.00, 0.76, 0.56, 0.40, 0.28];

    /// <summary>
    /// Continuous over <paramref name="visualRow"/>, so a sliding row fades out past the top edge and in from below.
    /// </summary>
    public static double Compute(double visualRow, double visibleRows)
    {
        var rows = Math.Clamp(visibleRows, 0.0, IWorkTickerSource.MaxVisibleRows);
        if (rows <= 0.001) return 0.0;
        var bottom = Math.Max(0.0, rows - 1.0);
        if (visualRow < 0.0) return visualRow <= -1.0 ? 0.0 : AtDistance(bottom) * (1.0 + visualRow);
        if (visualRow > bottom) return Math.Max(0.0, 1.0 - (visualRow - bottom));
        return AtDistance(bottom - visualRow);
    }

    private static double AtDistance(double distance)
    {
        var clamped = Math.Clamp(distance, 0.0, ByDistance.Length - 1);
        var low = (int)clamped;
        return low >= ByDistance.Length - 1 ? ByDistance[^1] : ByDistance[low] + (ByDistance[low + 1] - ByDistance[low]) * (clamped - low);
    }
}
