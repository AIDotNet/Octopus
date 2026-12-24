namespace Octopus.Core.Fleet;

/// <summary>Keeps the name plates in the room readable where machines stand close together.</summary>
public static class FleetPlates
{
    private const double Gap = 4;

    /// <summary>
    /// Moves plates sideways or up, as little as possible, until none covers another. The ones in front keep their place.
    /// </summary>
    public static IReadOnlyList<FleetRect> Separate(IReadOnlyList<FleetRect> plates)
    {
        ArgumentNullException.ThrowIfNull(plates);
        var result = plates.ToArray();
        var placed = new List<FleetRect>(plates.Count);
        foreach (var index in Enumerable.Range(0, plates.Count).OrderByDescending(i => plates[i].Bottom))
        {
            result[index] = Place(plates[index], placed);
            placed.Add(result[index]);
        }

        return result;
    }

    private static FleetRect Place(FleetRect plate, List<FleetRect> placed)
    {
        if (!placed.Any(p => Touches(plate, p)))
        {
            return plate;
        }

        // Half its width is as far as a plate can go and still stand over its machine; there is always room further up.
        var columns = placed.SelectMany(p => new[] { p.Right + Gap, p.X - Gap - plate.Width })
            .Where(x => Math.Abs(x - plate.X) <= plate.Width / 2).Append(plate.X);
        var rows = placed.Select(p => p.Y - Gap - plate.Height).Where(y => y < plate.Y).Append(plate.Y).ToArray();
        return columns.SelectMany(x => rows.Select(y => plate with { X = x, Y = y }))
            .OrderBy(c => Math.Abs(c.X - plate.X) + Math.Abs(c.Y - plate.Y))
            .First(c => !placed.Any(p => Touches(c, p)));
    }

    // A little less than the gap, so that rounding does not count as touching.
    private static bool Touches(FleetRect a, FleetRect b) =>
        a.X < b.Right + Gap - .01 && b.X < a.Right + Gap - .01 && a.Y < b.Bottom + Gap - .01 && b.Y < a.Bottom + Gap - .01;
}
