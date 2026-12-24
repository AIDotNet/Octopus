using System.Numerics;

namespace Octopus.Core.Fleet;

/// <param name="Height">Height of the machine's card on the canvas.</param>
public sealed record FleetPlacedDevice(string Key, bool IsLocal, FleetZone Zone, double Height, FleetDeviceState? State);

public readonly record struct FleetRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public bool Contains(double x, double y) => x >= X && x < Right && y >= Y && y < Bottom;
}

/// <summary>Positions of the cards (center of the top edge) and the zones around them.</summary>
public sealed record FleetCanvasLayout(IReadOnlyDictionary<string, Vector2> Cards, FleetRect Lab, FleetRect Production, FleetRect Bounds)
{
    /// <summary>The zone a card dropped with its top edge at this point belongs to.</summary>
    public FleetZone ZoneAt(double x, double y) =>
        Production.Contains(x, y + FleetLayout.HeaderHeight / 2) ? FleetZone.Production
        : Lab.Contains(x, y + FleetLayout.HeaderHeight / 2) ? FleetZone.Lab
        : FleetZone.Standard;

    public Vector2 OriginOf(FleetZone zone) => zone switch
    {
        FleetZone.Production => new Vector2((float)Production.X, (float)Production.Y),
        FleetZone.Lab => new Vector2((float)Lab.X, (float)Lab.Y),
        _ => Vector2.Zero,
    };
}

/// <summary>Places machines the user has not placed, around the ones the user has.</summary>
public static class FleetLayout
{
    public const double CardWidth = 236;
    public const double HeaderHeight = 48;
    private const double Gap = 28;
    private const double ColumnStep = CardWidth + 104;
    private const double ColumnHeight = 640;
    private const double ZoneWidth = 300;
    private const double ZoneMinHeight = 240;
    private const double ZoneTop = 48;
    private const double ZoneX = 212;

    // The first machines of a new layout, spread so that nameplates and cables stay readable.
    private static readonly (int Column, int Row)[] FirstCells = [(3, 0), (5, 3), (3, 5), (1, 5), (6, 4), (2, 2)];
    private static readonly (int Column, int Row) LocalCell = (3, 3);

    public static FleetCanvasLayout Canvas(IReadOnlyList<FleetPlacedDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var labHeight = ZoneHeight(FleetZone.Lab);
        var productionHeight = ZoneHeight(FleetZone.Production);
        var top = -(labHeight + Gap + productionHeight) / 2;
        var lab = new FleetRect(ZoneX, top, ZoneWidth, labHeight);
        var production = new FleetRect(ZoneX, lab.Bottom + Gap, ZoneWidth, productionHeight);
        var cards = new Dictionary<string, Vector2>(StringComparer.Ordinal);

        Stack(FleetZone.Lab, lab);
        Stack(FleetZone.Production, production);
        foreach (var device in devices.Where(static d => d.Zone == FleetZone.Standard && IsPlaced(d)))
        {
            cards[device.Key] = new Vector2((float)device.State!.X!.Value, (float)device.State.Y!.Value);
        }

        // This computer in the middle, the others in columns to its left.
        foreach (var local in devices.Where(static d => d.IsLocal && d.Zone == FleetZone.Standard && !IsPlaced(d)))
        {
            cards[local.Key] = new Vector2(0, (float)(-local.Height / 2));
        }

        var waiting = devices.Where(d => !cards.ContainsKey(d.Key)).ToList();
        for (var column = 1; waiting.Count > 0; column++)
        {
            var taken = new List<FleetPlacedDevice>();
            var height = 0.0;
            foreach (var device in waiting)
            {
                if (taken.Count > 0 && height + Gap + device.Height > ColumnHeight)
                {
                    break;
                }

                height += (taken.Count > 0 ? Gap : 0) + device.Height;
                taken.Add(device);
            }

            var y = -height / 2;
            foreach (var device in taken)
            {
                cards[device.Key] = new Vector2((float)(-column * ColumnStep), (float)y);
                y += device.Height + Gap;
            }

            waiting.RemoveRange(0, taken.Count);
        }

        double left = lab.X, right = lab.Right, upper = lab.Y, lower = production.Bottom;
        foreach (var device in devices)
        {
            var at = cards[device.Key];
            left = Math.Min(left, at.X - (CardWidth / 2));
            right = Math.Max(right, at.X + (CardWidth / 2));
            upper = Math.Min(upper, at.Y);
            lower = Math.Max(lower, at.Y + device.Height);
        }

        return new FleetCanvasLayout(cards, lab, production, new FleetRect(left, upper, right - left, lower - upper));

        double ZoneHeight(FleetZone zone) => Math.Max(
            ZoneMinHeight,
            ZoneTop + devices.Where(d => d.Zone == zone).Sum(static d => d.Height + 16));

        void Stack(FleetZone zone, FleetRect rect)
        {
            var y = rect.Y + ZoneTop;
            foreach (var device in devices.Where(d => d.Zone == zone).OrderBy(static d => !IsPlaced(d)))
            {
                if (IsPlaced(device))
                {
                    // Stay inside the zone, whose size follows its content.
                    cards[device.Key] = new Vector2(
                        (float)(rect.X + Math.Clamp(device.State!.X!.Value, 1, rect.Width - 1)),
                        (float)(rect.Y + Math.Clamp(device.State.Y!.Value, 0, rect.Height - HeaderHeight)));
                    y = Math.Max(y, cards[device.Key].Y + device.Height + 16);
                    continue;
                }

                cards[device.Key] = new Vector2((float)(rect.X + (rect.Width / 2)), (float)y);
                y += device.Height + 16;
            }
        }
    }

    /// <summary>Cells of the machines in a room. A machine without a free cell in its zone is left out.</summary>
    public static IReadOnlyDictionary<string, (int Column, int Row)> Room(IReadOnlyList<FleetPlacedDevice> devices, FleetAsset room)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(room);
        var cells = new Dictionary<string, (int Column, int Row)>(StringComparer.Ordinal);
        var used = (room.Blocked ?? []).Select(static b => (b[0], b[1])).ToHashSet();
        foreach (var device in devices)
        {
            if (device.State is { Column: { } column, Row: { } row } && ZoneAt(room, column, row) == device.Zone && used.Add((column, row)))
            {
                cells[device.Key] = (column, row);
            }
        }

        foreach (var device in devices.Where(d => !cells.ContainsKey(d.Key)).OrderBy(static d => !d.IsLocal))
        {
            var wanted = device.Zone != FleetZone.Standard ? [] : device.IsLocal ? [LocalCell, .. FirstCells] : FirstCells;
            var cell = wanted.Cast<(int Column, int Row)?>().FirstOrDefault(c => IsFree(c!.Value, device.Zone)) ?? Roomiest(device.Zone);
            if (cell is { } found)
            {
                used.Add(found);
                cells[device.Key] = found;
            }
        }

        return cells;

        bool IsFree((int Column, int Row) cell, FleetZone zone) => !used.Contains(cell) && ZoneAt(room, cell.Column, cell.Row) == zone;

        (int Column, int Row)? Roomiest(FleetZone zone)
        {
            (int Column, int Row)? best = null;
            var bestDistance = double.MinValue;
            for (var row = 0; row < FleetGrid.Rows; row++)
            {
                for (var column = 0; column < FleetGrid.Columns; column++)
                {
                    if (!IsFree((column, row), zone))
                    {
                        continue;
                    }

                    var at = FleetGrid.Project(column, row);
                    var distance = cells.Values.Select(c => FleetGrid.Project(c.Column, c.Row) - at)
                        .Select(static d => Math.Sqrt((d.X * d.X) + (d.Y * d.Y * 2.5))).DefaultIfEmpty(0).Min();
                    if (distance > bestDistance)
                    {
                        bestDistance = distance;
                        best = (column, row);
                    }
                }
            }

            return best;
        }
    }

    /// <summary>Whether a machine can be put on a cell nobody else stands on.</summary>
    public static bool CanStandOn(FleetAsset room, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(room);
        return column is >= 0 and < FleetGrid.Columns && row is >= 0 and < FleetGrid.Rows
            && room.Blocked?.Any(b => b[0] == column && b[1] == row) != true;
    }

    public static FleetZone ZoneAt(FleetAsset room, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(room);
        return In(room.Zones?.Prod) ? FleetZone.Production : In(room.Zones?.Lab) ? FleetZone.Lab : FleetZone.Standard;

        bool In(int[]? zone) => zone is [var x0, var y0, var x1, var y1] && column >= x0 && column < x1 && row >= y0 && row < y1;
    }

    private static bool IsPlaced(FleetPlacedDevice device) => device.State is { X: not null, Y: not null };
}
