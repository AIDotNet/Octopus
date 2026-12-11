using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Octopus.Mobile.Common;

/// <summary>
/// Thread-safe cache of <see cref="ImmutableSolidColorBrush"/> instances keyed by packed ARGB.
/// Avoids per-row mutable <see cref="SolidColorBrush"/> allocations, eliminates Avalonia brush-change listener overhead
/// during 120Hz scrolling, and stays safe when ViewModels are constructed off the UI thread.
/// </summary>
public static class MobileBrushCache
{
    private static readonly ConcurrentDictionary<uint, ImmutableSolidColorBrush> ByArgb = new();

    public static ImmutableSolidColorBrush FromColor(Color color)
    {
        var key = color.ToUInt32();
        return ByArgb.GetOrAdd(key, static argb => new ImmutableSolidColorBrush(Color.FromUInt32(argb)));
    }

    public static ImmutableSolidColorBrush FromArgb(byte a, byte r, byte g, byte b) =>
        FromColor(Color.FromArgb(a, r, g, b));

    public static ImmutableSolidColorBrush? TryParse(string? hex) =>
        !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var color)
            ? FromColor(color)
            : null;

    public static ImmutableSolidColorBrush ParseOrDefault(string? hex, Color fallback) =>
        !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var color)
            ? FromColor(color)
            : FromColor(fallback);
}
