using System.Numerics;

namespace Octopus.Core.Fleet;

/// <param name="Height">Height of the machine's card on the canvas.</param>
/// <param name="ZoneId">Optional explicit zone id; falls back to <paramref name="Zone"/> when null.</param>
public sealed record FleetPlacedDevice(string Key, bool IsLocal, FleetZone Zone, double Height, FleetDeviceState? State, string? ZoneId = null)
{
    public string? EffectiveZoneId => ZoneId ?? Zone switch
    {
        FleetZone.Production => FleetDeviceState.ProductionZone,
        FleetZone.Lab => FleetDeviceState.LabZone,
        _ => null,
    };
}

public readonly record struct FleetRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public double CenterX => X + (Width / 2);

    public double CenterY => Y + (Height / 2);

    public bool Contains(double x, double y) => x >= X && x < Right && y >= Y && y < Bottom;

    public bool Intersects(FleetRect other) => X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;
}

/// <summary>Computed rectangle and grid metrics for one visible zone on the canvas.</summary>
public sealed record FleetCanvasZone(string Id, FleetRect Rect, bool IsCollapsed, int Columns, int DeviceCount);

/// <summary>An alignment guide line shown while dragging or resizing a zone on the canvas.</summary>
public readonly record struct FleetSnapGuide(bool IsVertical, double Position, double From, double To);

/// <summary>Positions of the cards (center of the top edge) and the zones around them.</summary>
public sealed record FleetCanvasLayout(
    IReadOnlyDictionary<string, Vector2> Cards,
    IReadOnlyList<FleetCanvasZone> Zones,
    FleetRect Bounds)
{
    public FleetRect Lab => FindZone(FleetDeviceState.LabZone)?.Rect ?? default;

    public FleetRect Production => FindZone(FleetDeviceState.ProductionZone)?.Rect ?? default;

    public FleetCanvasZone? FindZone(string? zoneId) =>
        string.IsNullOrEmpty(zoneId) ? null : Zones.FirstOrDefault(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));

    /// <summary>The id of the top-most visible zone a card dropped with its top edge at this point belongs to.</summary>
    public string? ZoneIdAt(double x, double y) => ZoneIdAtPoint(x, y + (FleetLayout.HeaderHeight / 2));

    /// <summary>The id of the top-most visible zone covering an exact scene point.</summary>
    public string? ZoneIdAtPoint(double x, double y)
    {
        for (var i = Zones.Count - 1; i >= 0; i--)
        {
            if (Zones[i].Rect.Contains(x, y))
            {
                return Zones[i].Id;
            }
        }

        return null;
    }

    /// <summary>The built-in zone kind a card dropped with its top edge at this point belongs to.</summary>
    public FleetZone ZoneAt(double x, double y) => ZoneIdAt(x, y) switch
    {
        FleetDeviceState.ProductionZone => FleetZone.Production,
        FleetDeviceState.LabZone => FleetZone.Lab,
        _ => FleetZone.Standard,
    };

    public Vector2 OriginOfZone(string? zoneId) => FindZone(zoneId) is { } zone
        ? new Vector2((float)zone.Rect.X, (float)zone.Rect.Y)
        : Vector2.Zero;

    public Vector2 OriginOf(FleetZone zone) => zone switch
    {
        FleetZone.Production => OriginOfZone(FleetDeviceState.ProductionZone),
        FleetZone.Lab => OriginOfZone(FleetDeviceState.LabZone),
        _ => Vector2.Zero,
    };

    /// <summary>Snaps a moving zone rectangle to nearby edges or centers of other visible zones and returns alignment guides.</summary>
    public (double X, double Y, IReadOnlyList<FleetSnapGuide> Guides) SnapZone(FleetRect moving, string? excludeZoneId, double threshold = 10)
    {
        double bestDx = double.MaxValue, bestDy = double.MaxValue;
        double snappedX = moving.X, snappedY = moving.Y;
        FleetSnapGuide? verticalGuide = null, horizontalGuide = null;

        foreach (var other in Zones)
        {
            if (string.Equals(other.Id, excludeZoneId, StringComparison.Ordinal))
            {
                continue;
            }

            var target = other.Rect;
            // Candidate X alignments: left-left, right-right, center-center, left-right+gap, right-left-gap.
            (double NewX, double GuideX)[] xCandidates =
            [
                (target.X, target.X),
                (target.Right - moving.Width, target.Right),
                (target.CenterX - (moving.Width / 2), target.CenterX),
                (target.Right + FleetLayout.ZoneGap, target.Right),
                (target.X - FleetLayout.ZoneGap - moving.Width, target.X),
            ];
            foreach (var (newX, guideX) in xCandidates)
            {
                var diff = Math.Abs(newX - moving.X);
                if (diff <= threshold && diff < bestDx)
                {
                    bestDx = diff;
                    snappedX = newX;
                    verticalGuide = new FleetSnapGuide(true, guideX, Math.Min(moving.Y, target.Y) - 16, Math.Max(moving.Bottom, target.Bottom) + 16);
                }
            }

            (double NewY, double GuideY)[] yCandidates =
            [
                (target.Y, target.Y),
                (target.Bottom - moving.Height, target.Bottom),
                (target.CenterY - (moving.Height / 2), target.CenterY),
                (target.Bottom + FleetLayout.ZoneGap, target.Bottom),
                (target.Y - FleetLayout.ZoneGap - moving.Height, target.Y),
            ];
            foreach (var (newY, guideY) in yCandidates)
            {
                var diff = Math.Abs(newY - moving.Y);
                if (diff <= threshold && diff < bestDy)
                {
                    bestDy = diff;
                    snappedY = newY;
                    horizontalGuide = new FleetSnapGuide(false, guideY, Math.Min(moving.X, target.X) - 16, Math.Max(moving.Right, target.Right) + 16);
                }
            }
        }

        List<FleetSnapGuide> guides = [];
        if (verticalGuide is { } vg) guides.Add(vg);
        if (horizontalGuide is { } hg) guides.Add(hg);
        return (snappedX, snappedY, guides);
    }
}

/// <summary>Places machines the user has not placed, around the ones the user has.</summary>
public static class FleetLayout
{
    public const double CardWidth = 236;
    public const double HeaderHeight = 48;
    public const double ZoneGap = 28;
    public const double ZoneWidth = 300;
    public const double ZoneMinWidth = 280;
    public const double ZoneMaxWidth = 1400;
    public const double ZoneMinHeight = 240;
    public const double ZoneMaxHeight = 2400;
    public const double CollapsedZoneHeight = 46;
    private const double Gap = 28;
    private const double ColumnStep = CardWidth + 104;
    private const double ColumnHeight = 640;
    private const double ZoneTop = 48;
    private const double ZonePadX = 24;
    private const double ZoneCardGapX = 16;
    private const double ZoneCardGapY = 16;
    private const double ZoneX = 212;

    // The first machines of a new layout, spread so that nameplates and cables stay readable.
    private static readonly (int Column, int Row)[] FirstCells = [(3, 0), (5, 3), (3, 5), (1, 5), (6, 4), (2, 2)];
    private static readonly (int Column, int Row) LocalCell = (3, 3);

    public static int ColumnsForWidth(double width) =>
        width < (ZonePadX * 2) + (CardWidth * 2) + ZoneCardGapX
            ? 1
            : Math.Max(1, (int)Math.Floor((width - (ZonePadX * 2) + ZoneCardGapX) / (CardWidth + ZoneCardGapX)));

    public static double WidthForColumns(int columns) => columns <= 1
        ? ZoneWidth
        : (ZonePadX * 2) + (columns * CardWidth) + ((columns - 1) * ZoneCardGapX);

    public static FleetCanvasLayout Canvas(IReadOnlyList<FleetPlacedDevice> devices, IReadOnlyList<FleetZoneConfig>? zoneConfigs = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var configs = (zoneConfigs ?? FleetSettings.DefaultZones()).Where(static z => !z.IsHidden).ToList();
        var visibleIds = configs.Select(static z => z.Id).ToHashSet(StringComparer.Ordinal);
        var membersByZone = configs.ToDictionary(
            static z => z.Id,
            z => devices.Where(d => string.Equals(d.EffectiveZoneId, z.Id, StringComparison.Ordinal)).ToList(),
            StringComparer.Ordinal);

        // Compute sizes for every visible zone first so unplaced zones can be stacked vertically around y = 0.
        var measured = new Dictionary<string, (double Width, double Height, int Columns)>(StringComparer.Ordinal);
        foreach (var zone in configs)
        {
            var members = membersByZone[zone.Id];
            var width = zone.Width ?? ZoneWidth;
            var columns = ColumnsForWidth(width);
            double height;
            if (zone.IsCollapsed)
            {
                height = CollapsedZoneHeight;
            }
            else
            {
                var contentHeight = ComputeZoneContentHeight(zone, members, width, columns);
                height = Math.Max(zone.Height ?? ZoneMinHeight, contentHeight);
            }

            measured[zone.Id] = (width, height, columns);
        }

        // Auto-placed zones stack vertically in the right column, centered around y = 0 (matching the original Lab + Production layout).
        var autoZones = configs.Where(static z => z.X is null || z.Y is null).ToList();
        var autoTotalHeight = autoZones.Count == 0
            ? 0
            : autoZones.Sum(z => measured[z.Id].Height) + ((autoZones.Count - 1) * Gap);
        var autoY = -autoTotalHeight / 2;

        var zoneLayouts = new List<FleetCanvasZone>(configs.Count);
        var cards = new Dictionary<string, Vector2>(StringComparer.Ordinal);

        foreach (var zone in configs)
        {
            var (width, height, columns) = measured[zone.Id];
            double x, y;
            if (zone.X is { } zx && zone.Y is { } zy)
            {
                (x, y) = (zx, zy);
            }
            else
            {
                (x, y) = (ZoneX, autoY);
                autoY += height + Gap;
            }

            var rect = new FleetRect(x, y, width, height);
            var members = membersByZone[zone.Id];
            zoneLayouts.Add(new FleetCanvasZone(zone.Id, rect, zone.IsCollapsed, columns, members.Count));
            PlaceZoneMembers(zone, rect, columns, members, cards);
        }

        // Devices outside visible zones (free canvas devices, or devices whose zone is currently hidden).
        var freeDevices = devices.Where(d => d.EffectiveZoneId is not { } zid || !visibleIds.Contains(zid)).ToList();
        foreach (var device in freeDevices.Where(IsPlaced))
        {
            cards[device.Key] = new Vector2((float)device.State!.X!.Value, (float)device.State.Y!.Value);
        }

        // This computer in the middle, the others in columns to its left.
        foreach (var local in freeDevices.Where(d => d.IsLocal && !cards.ContainsKey(d.Key)))
        {
            cards[local.Key] = new Vector2(0, (float)(-local.Height / 2));
        }

        var waiting = freeDevices.Where(d => !cards.ContainsKey(d.Key)).ToList();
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

        var hasBounds = false;
        double left = 0, right = 0, upper = 0, lower = 0;
        void Include(double x0, double y0, double x1, double y1)
        {
            if (!hasBounds)
            {
                (left, upper, right, lower) = (x0, y0, x1, y1);
                hasBounds = true;
                return;
            }

            left = Math.Min(left, x0);
            upper = Math.Min(upper, y0);
            right = Math.Max(right, x1);
            lower = Math.Max(lower, y1);
        }

        foreach (var z in zoneLayouts)
        {
            Include(z.Rect.X, z.Rect.Y, z.Rect.Right, z.Rect.Bottom);
        }

        foreach (var device in devices)
        {
            if (device.EffectiveZoneId is { } zid && zoneLayouts.FirstOrDefault(z => z.Id == zid) is { IsCollapsed: true })
            {
                continue;
            }

            var at = cards[device.Key];
            Include(at.X - (CardWidth / 2), at.Y, at.X + (CardWidth / 2), at.Y + device.Height);
        }

        if (!hasBounds)
        {
            Include(-CardWidth, -ZoneMinHeight / 2, CardWidth, ZoneMinHeight / 2);
        }

        return new FleetCanvasLayout(cards, zoneLayouts, new FleetRect(left, upper, right - left, lower - upper));
    }

    private static double ComputeZoneContentHeight(FleetZoneConfig zone, List<FleetPlacedDevice> members, double width, int columns)
    {
        if (members.Count == 0)
        {
            return ZoneMinHeight;
        }

        if (!zone.AutoArrange)
        {
            var freeBottom = ZoneTop;
            var stackY = ZoneTop;
            foreach (var device in members.OrderBy(static d => !IsPlaced(d)))
            {
                if (IsPlaced(device))
                {
                    var relY = Math.Max(ZoneTop - 8, device.State!.Y!.Value);
                    freeBottom = Math.Max(freeBottom, relY + device.Height + ZoneCardGapY);
                    stackY = Math.Max(stackY, relY + device.Height + ZoneCardGapY);
                }
                else
                {
                    stackY += device.Height + ZoneCardGapY;
                    freeBottom = Math.Max(freeBottom, stackY);
                }
            }

            return Math.Max(ZoneMinHeight, freeBottom);
        }

        if (columns <= 1)
        {
            return Math.Max(ZoneMinHeight, ZoneTop + members.Sum(static d => d.Height + ZoneCardGapY));
        }

        var colHeights = new double[columns];
        Array.Fill(colHeights, ZoneTop);
        foreach (var device in OrderedMembers(members))
        {
            var col = ShortestColumn(colHeights);
            colHeights[col] += device.Height + ZoneCardGapY;
        }

        return Math.Max(ZoneMinHeight, colHeights.Max());
    }

    private static void PlaceZoneMembers(
        FleetZoneConfig zone,
        FleetRect rect,
        int columns,
        List<FleetPlacedDevice> members,
        Dictionary<string, Vector2> cards)
    {
        if (zone.IsCollapsed)
        {
            var anchor = new Vector2((float)rect.CenterX, (float)rect.CenterY);
            foreach (var device in members)
            {
                cards[device.Key] = anchor;
            }

            return;
        }

        if (!zone.AutoArrange)
        {
            var y = rect.Y + ZoneTop;
            foreach (var device in members.OrderBy(static d => !IsPlaced(d)))
            {
                if (IsPlaced(device))
                {
                    var minX = Math.Min(rect.Width / 2, (CardWidth / 2) + 8);
                    var maxX = Math.Max(minX, rect.Width - minX);
                    cards[device.Key] = new Vector2(
                        (float)(rect.X + Math.Clamp(device.State!.X!.Value, minX, maxX)),
                        (float)(rect.Y + Math.Clamp(device.State.Y!.Value, ZoneTop - 8, Math.Max(ZoneTop - 8, rect.Height - HeaderHeight))));
                    y = Math.Max(y, cards[device.Key].Y + device.Height + ZoneCardGapY);
                    continue;
                }

                cards[device.Key] = new Vector2((float)(rect.X + (rect.Width / 2)), (float)y);
                y += device.Height + ZoneCardGapY;
            }

            return;
        }

        if (columns <= 1)
        {
            var y = rect.Y + ZoneTop;
            foreach (var device in OrderedMembers(members))
            {
                cards[device.Key] = new Vector2((float)(rect.X + (rect.Width / 2)), (float)y);
                y += device.Height + ZoneCardGapY;
            }

            return;
        }

        var totalWidth = (columns * CardWidth) + ((columns - 1) * ZoneCardGapX);
        var startX = rect.X + ((rect.Width - totalWidth) / 2) + (CardWidth / 2);
        var colY = new double[columns];
        Array.Fill(colY, rect.Y + ZoneTop);
        foreach (var device in OrderedMembers(members))
        {
            var col = ShortestColumn(colY);
            var cx = startX + (col * (CardWidth + ZoneCardGapX));
            cards[device.Key] = new Vector2((float)cx, (float)colY[col]);
            colY[col] += device.Height + ZoneCardGapY;
        }
    }

    private static IEnumerable<FleetPlacedDevice> OrderedMembers(List<FleetPlacedDevice> members) =>
        members.OrderBy(static d => !IsPlaced(d))
            .ThenBy(static d => d.State?.Y ?? double.MaxValue)
            .ThenBy(static d => d.State?.X ?? double.MaxValue);

    private static int ShortestColumn(double[] heights)
    {
        var best = 0;
        for (var i = 1; i < heights.Length; i++)
        {
            if (heights[i] < heights[best]) best = i;
        }

        return best;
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
            for (var row = 0; row < room.Size.Rows; row++)
            {
                for (var column = 0; column < room.Size.Columns; column++)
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
        return room.Size.Contains(column, row) && room.Blocked?.Any(b => b[0] == column && b[1] == row) != true;
    }

    public static FleetZone ZoneAt(FleetAsset room, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(room);
        return In(room.Zones?.Prod) ? FleetZone.Production : In(room.Zones?.Lab) ? FleetZone.Lab : FleetZone.Standard;

        bool In(int[]? zone) => zone is [var x0, var y0, var x1, var y1] && column >= x0 && column < x1 && row >= y0 && row < y1;
    }

    private static bool IsPlaced(FleetPlacedDevice device) => device.State is { X: not null, Y: not null };
}
