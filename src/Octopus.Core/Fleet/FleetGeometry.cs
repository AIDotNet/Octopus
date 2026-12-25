using System.Globalization;
using System.Numerics;

namespace Octopus.Core.Fleet;

/// <summary>The room grid and its isometric projection. X runs to the lower right, Y to the lower left, Z up in pixels.</summary>
public static class FleetGrid
{
    /// <summary>The cells of a room as its file describes it. The user can extend it, see <see cref="FleetAsset.Size"/>.</summary>
    public const int Columns = 8;
    public const int Rows = 6;
    public const float TileX = 60;
    public const float TileY = 30;

    public static Vector2 Project(double x, double y, double z = 0) =>
        new((float)((x - y) * TileX), (float)(((x + y) * TileY) - z));

    /// <summary>The cell under a projected point.</summary>
    public static (int Column, int Row) CellAt(Vector2 point) => (
        (int)MathF.Floor(((point.X / TileX) + (point.Y / TileY)) / 2),
        (int)MathF.Floor(((point.Y / TileY) - (point.X / TileX)) / 2));

    public static Vector2[] Cells(double x0, double y0, double x1, double y1) =>
        [Project(x0, y0), Project(x1, y0), Project(x1, y1), Project(x0, y1)];
}

public readonly record struct FleetRgba(byte R, byte G, byte B, byte A = 255)
{
    public static FleetRgba Parse(string hex) => new(
        byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
        byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
        byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));

    public string ToHex() => $"#{R:x2}{G:x2}{B:x2}";

    /// <summary>Mixes toward white (positive percent) or black (negative) in Oklab, which keeps the hue.</summary>
    public FleetRgba Shade(double percent)
    {
        if (percent == 0)
        {
            return this;
        }

        var amount = Math.Min(1, Math.Abs(percent) / 100);
        var (l, a, b) = ToOklab(this);
        return FromOklab(l + (((percent > 0 ? 1 : 0) - l) * amount), a * (1 - amount), b * (1 - amount), A);
    }

    public FleetRgba WithOpacity(double opacity) => this with { A = (byte)Math.Round(A * Math.Clamp(opacity, 0, 1)) };

    private static double Linear(byte value)
    {
        var v = value / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static byte Encode(double v)
    {
        v = Math.Clamp(v, 0, 1);
        return (byte)Math.Round(255 * (v <= 0.0031308 ? v * 12.92 : (1.055 * Math.Pow(v, 1 / 2.4)) - 0.055));
    }

    private static (double L, double A, double B) ToOklab(FleetRgba c)
    {
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        var l = Math.Cbrt((0.4122214708 * r) + (0.5363325363 * g) + (0.0514459929 * b));
        var m = Math.Cbrt((0.2119034982 * r) + (0.6806995451 * g) + (0.1073969566 * b));
        var s = Math.Cbrt((0.0883024619 * r) + (0.2817188376 * g) + (0.6299787005 * b));
        return ((0.2104542553 * l) + (0.7936177850 * m) - (0.0040720468 * s),
            (1.9779984951 * l) - (2.4285922050 * m) + (0.4505937099 * s),
            (0.0259040371 * l) + (0.7827717662 * m) - (0.8086757660 * s));
    }

    private static FleetRgba FromOklab(double lightness, double a, double b, byte alpha)
    {
        var l = Math.Pow(lightness + (0.3963377774 * a) + (0.2158037573 * b), 3);
        var m = Math.Pow(lightness - (0.1055613458 * a) - (0.0638541728 * b), 3);
        var s = Math.Pow(lightness - (0.0894841775 * a) - (1.2914855480 * b), 3);
        return new FleetRgba(
            Encode((4.0767416621 * l) - (3.3077115913 * m) + (0.2309699292 * s)),
            Encode((-1.2684380046 * l) + (2.6097574011 * m) - (0.3413193965 * s)),
            Encode((-0.0041960863 * l) - (0.7034186147 * m) + (1.7076147010 * s)),
            alpha);
    }
}

[Flags]
public enum FleetMotion
{
    None = 0,
    Blink = 1,
    Float = 2,

    /// <summary>Appears line by line while an agent works on the machine.</summary>
    Type = 4,
}

/// <summary>One filled polygon (nonzero rule) in projected pixels.</summary>
public sealed record FleetFill(Vector2[][] Contours, FleetRgba Color, FleetMotion Motion = FleetMotion.None);
