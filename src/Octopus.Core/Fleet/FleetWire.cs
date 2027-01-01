using System.Numerics;

namespace Octopus.Core.Fleet;

/// <summary>The line between two machines, as short straight pieces with a known length.</summary>
public sealed class FleetWire
{
    private const int CurveSteps = 24;
    private const double HeaderMiddle = 28;
    private const double MinSideGap = 24;

    private readonly float[] _lengths;

    private FleetWire(Vector2[] points)
    {
        Points = points;
        _lengths = new float[points.Length];
        for (var i = 1; i < points.Length; i++)
        {
            _lengths[i] = _lengths[i - 1] + Vector2.Distance(points[i - 1], points[i]);
        }
    }

    public IReadOnlyList<Vector2> Points { get; }

    public float Length => _lengths[^1];

    /// <summary>Two soft bends connect cell centers. The mark and the travelling dots use the same sampled curve.</summary>
    public static FleetWire BetweenHives(Vector2 from, Vector2 to)
    {
        var delta = to - from;
        var across = Math.Abs(delta.X) >= Math.Abs(delta.Y);
        var points = new Vector2[CurveSteps + 1];
        for (var i = 0; i <= CurveSteps; i++)
        {
            var t = i / (float)CurveSteps;
            var bend = t - (MathF.Sin(t * MathF.Tau * 2) * .065f);
            points[i] = from + (delta * (across ? new Vector2(t, bend) : new Vector2(bend, t)));
        }

        return new FleetWire(points);
    }

    /// <summary>The curve between two cards: from side to side, or from edge to edge when they stand above each other.</summary>
    public static FleetWire Between(FleetRect from, FleetRect to)
    {
        double leftGap = to.X - from.Right, rightGap = from.X - to.Right;
        if (Math.Max(leftGap, rightGap) >= MinSideGap)
        {
            var isRightward = leftGap >= rightGap;
            var start = new Vector2((float)(isRightward ? from.Right : from.X), Middle(from));
            var end = new Vector2((float)(isRightward ? to.X : to.Right), Middle(to));
            var pull = new Vector2(Math.Max(30, Math.Abs(end.X - start.X) / 2) * (isRightward ? 1 : -1), 0);
            return Curve(start, start + pull, end - pull, end);
        }

        // One above the other: leave through the middle of the part both cards cover.
        var x = (float)((Math.Max(from.X, to.X) + Math.Min(from.Right, to.Right)) / 2);
        var isDownward = from.Y <= to.Y;
        Vector2 a = new(x, (float)(isDownward ? from.Bottom : from.Y)), b = new(x, (float)(isDownward ? to.Y : to.Bottom));
        return new FleetWire([a, b]);

        static float Middle(FleetRect rect) => (float)(rect.Y + Math.Min(HeaderMiddle, rect.Height / 2));
    }

    /// <summary>The point after <paramref name="fraction"/> of the way, and the direction there.</summary>
    public (Vector2 Point, Vector2 Direction) At(double fraction)
    {
        var distance = (float)Math.Clamp(fraction, 0, 1) * Length;
        for (var i = 1; i < Points.Count; i++)
        {
            var piece = _lengths[i] - _lengths[i - 1];
            if (_lengths[i] >= distance && piece > 0)
            {
                return (Vector2.Lerp(Points[i - 1], Points[i], (distance - _lengths[i - 1]) / piece), (Points[i] - Points[i - 1]) / piece);
            }
        }

        return (Points[^1], Vector2.UnitX);
    }

    private static FleetWire Curve(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        var points = new Vector2[CurveSteps + 1];
        for (var i = 0; i <= CurveSteps; i++)
        {
            float t = i / (float)CurveSteps, u = 1 - t;
            points[i] = (a * (u * u * u)) + (b * (3 * u * u * t)) + (c * (3 * u * t * t)) + (d * (t * t * t));
        }

        return new FleetWire(points);
    }
}
