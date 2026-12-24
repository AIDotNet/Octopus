using System.Collections.Concurrent;
using System.Globalization;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// An sRGB color with byte channels. Hosts and settings store <c>#AARRGGBB</c> for eight digits (alpha first), while CSS
/// reads <c>#RRGGBBAA</c>, so such a string must go through <see cref="Parse"/> and <see cref="ToCss"/> and never
/// straight into a style.
/// </summary>
public readonly record struct UiColor(byte A, byte R, byte G, byte B)
{
    public static UiColor FromRgb(byte r, byte g, byte b) => new(255, r, g, b);

    public static UiColor FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);

    public static UiColor Parse(string hex) =>
        TryParse(hex, out var color) ? color : throw new FormatException($"Invalid color '{hex}'.");

    public static bool TryParse(string? hex, out UiColor color)
    {
        color = default;
        var text = hex.AsSpan().Trim();
        if (text.Length < 4 || text[0] != '#') return false;
        text = text[1..];
        if (text.Length is 3 or 4)
        {
            Span<char> wide = stackalloc char[text.Length * 2];
            for (var i = 0; i < text.Length; i++) wide[i * 2] = wide[i * 2 + 1] = text[i];
            return TryParseWide(wide, out color);
        }
        return TryParseWide(text, out color);
    }

    public UiColor WithAlpha(byte alpha) => this with { A = alpha };

    public string ToCss() => A == 255
        ? string.Create(CultureInfo.InvariantCulture, $"#{R:x2}{G:x2}{B:x2}")
        : string.Create(CultureInfo.InvariantCulture, $"#{R:x2}{G:x2}{B:x2}{A:x2}");

    public override string ToString() => ToCss();

    private static bool TryParseWide(ReadOnlySpan<char> digits, out UiColor color)
    {
        color = default;
        if (digits.Length is not (6 or 8)
            || !uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        var alpha = digits.Length == 6 ? (byte)255 : (byte)(value >> 24);
        color = new UiColor(alpha, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
        return true;
    }
}

/// <summary>A solid fill a view model hands to a view. Instances are shared, so a list row costs no allocation.</summary>
public sealed class UiBrush : IEquatable<UiBrush>
{
    private static readonly ConcurrentDictionary<UiColor, UiBrush> ByColor = new();

    private UiBrush(UiColor color)
    {
        Color = color;
        Css = color.ToCss();
    }

    public static UiBrush Transparent { get; } = FromColor(default);

    public UiColor Color { get; }

    /// <summary>The value to put in a style, e.g. <c>background-color</c>.</summary>
    public string Css { get; }

    public static UiBrush FromColor(UiColor color) => ByColor.GetOrAdd(color, static c => new UiBrush(c));

    public static UiBrush FromArgb(byte a, byte r, byte g, byte b) => FromColor(new UiColor(a, r, g, b));

    public static UiBrush Parse(string hex) => FromColor(UiColor.Parse(hex));

    public static UiBrush? TryParse(string? hex) => UiColor.TryParse(hex, out var color) ? FromColor(color) : null;

    public static UiBrush ParseOrDefault(string? hex, UiColor fallback) =>
        FromColor(UiColor.TryParse(hex, out var color) ? color : fallback);

    public bool Equals(UiBrush? other) => other is not null && other.Color == Color;

    public override bool Equals(object? obj) => Equals(obj as UiBrush);

    public override int GetHashCode() => Color.GetHashCode();

    public override string ToString() => Css;
}
