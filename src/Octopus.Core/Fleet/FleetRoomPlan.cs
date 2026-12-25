using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Octopus.Core.Fleet;

/// <summary>How many cells a room has. Room files describe the smallest one; larger ones are made from it.</summary>
public readonly record struct FleetRoomSize(int Columns, int Rows)
{
    /// <summary>Rooms grow by two cells, so that a machine in the new part does not stand against the old one.</summary>
    public const int Step = 2;

    public static FleetRoomSize Smallest => new(FleetGrid.Columns, FleetGrid.Rows);

    public static FleetRoomSize Largest => new(FleetGrid.Columns + (Step * 2), FleetGrid.Rows + (Step * 2));

    public bool Contains(int column, int row) => column >= 0 && column < Columns && row >= 0 && row < Rows;

    /// <summary>The nearest size a room can have that is not smaller.</summary>
    public FleetRoomSize Valid()
    {
        return new(Up(Columns, Smallest.Columns, Largest.Columns), Up(Rows, Smallest.Rows, Largest.Rows));

        static int Up(int value, int min, int max)
        {
            value = Math.Clamp(value, min, max);
            return value + ((value - min) % Step);
        }
    }
}

/// <summary>Extends a room beyond what its file describes, and finds the size its machines need.</summary>
public static class FleetRoomPlan
{
    // What lies this close to the edge of the room belongs to the edge.
    private const double EdgeWidth = .15;

    // What ends this close to the edge touches it.
    private const double Touch = .05;

    // Lines and lamps are narrower; they may lie on the cut.
    private const double Narrow = .3;

    // Discs and paths are measured in pixels; a cell is this long along a wall.
    private const double CellPixels = 67;
    private const double PathRadius = 12;

    private static readonly ConditionalWeakTable<FleetAsset, ConcurrentDictionary<FleetRoomSize, FleetAsset>> Grown = [];

    private static readonly FleetRoomSize[] Sizes =
    [
        .. from columns in Steps(FleetRoomSize.Smallest.Columns, FleetRoomSize.Largest.Columns)
           from rows in Steps(FleetRoomSize.Smallest.Rows, FleetRoomSize.Largest.Rows)
           orderby columns * rows, columns descending
           select new FleetRoomSize(columns, rows),
    ];

    /// <summary>
    /// The room with more cells: it is cut near its two outer edges and the parts are moved apart. Walls get longer, what stands
    /// at the edge stays at the edge, and the floor pattern goes on. The same size always gives the same object.
    /// </summary>
    public static FleetAsset Grow(FleetAsset room, FleetRoomSize size)
    {
        ArgumentNullException.ThrowIfNull(room);
        size = size.Valid();
        return size == room.Size ? room : Grown.GetValue(room, static _ => []).GetOrAdd(size, s => Make(room, s));
    }

    /// <summary>The smallest room, not smaller than <paramref name="wanted"/>, in which every machine has a place. When even the largest is too small, the one with the most places.</summary>
    public static (FleetAsset Room, IReadOnlyDictionary<string, (int Column, int Row)> Cells) Fit(IReadOnlyList<FleetPlacedDevice> devices, FleetAsset room, FleetRoomSize wanted)
    {
        ArgumentNullException.ThrowIfNull(devices);
        // A machine the user put somewhere keeps its place, also when the room had grown by itself at that time.
        foreach (var state in devices.Select(static d => d.State))
        {
            if (state is { Column: { } column, Row: { } row } && FleetRoomSize.Largest.Contains(column, row))
            {
                wanted = new FleetRoomSize(Math.Max(wanted.Columns, column + 1), Math.Max(wanted.Rows, row + 1));
            }
        }

        wanted = wanted.Valid();
        var best = Try(wanted);
        foreach (var size in Sizes.Where(s => s != wanted && s.Columns >= wanted.Columns && s.Rows >= wanted.Rows))
        {
            if (best.Cells.Count == devices.Count) break;
            var next = Try(size);
            if (next.Cells.Count > best.Cells.Count) best = next;
        }

        return best;

        (FleetAsset Room, IReadOnlyDictionary<string, (int Column, int Row)> Cells) Try(FleetRoomSize size)
        {
            var grown = Grow(room, size);
            return (grown, FleetLayout.Room(devices, grown));
        }
    }

    private static IEnumerable<int> Steps(int from, int to)
    {
        for (var value = from; value <= to; value += FleetRoomSize.Step) yield return value;
    }

    private static FleetAsset Make(FleetAsset room, FleetRoomSize size)
    {
        var shapes = (room.Walls ?? []).Concat((room.Ground ?? []).Where(static s => !IsFloorLine(s))).Concat(room.Props ?? []).ToList();
        Axis[] axes =
        [
            new(0, FleetGrid.Columns, size.Columns - FleetGrid.Columns, shapes),
            new(1, FleetGrid.Rows, size.Rows - FleetGrid.Rows, shapes),
        ];
        return room with
        {
            Size = size,
            Walls = Apart(room.Walls, isPattern: true),
            Ground = Apart(room.Ground, isPattern: true),
            Props = Apart(room.Props, isPattern: false),
            Zones = room.Zones is { Prod.Length: 4, Lab.Length: 4 } zones ? Widen(zones, axes[0].Extra, axes[1].Extra) : room.Zones,
            Blocked = room.Blocked?.Select(b => new[] { axes[0].Cell(b[0]), axes[1].Cell(b[1]) }).ToList(),
        };

        List<FleetShape>? Apart(IReadOnlyList<FleetShape>? list, bool isPattern)
        {
            var result = list?.ToList();
            foreach (var axis in axes.Where(static a => a.Extra > 0))
            {
                // Copies follow their original, because the list says what lies on top of what.
                var before = result;
                result = before?.SelectMany(s => isPattern && (IsFloorLine(s) || before.Any(o => axis.IsNext(s, o))) ? axis.Repeat(s) : [axis.Move(s)]).ToList();
            }

            return result;
        }
    }

    /// <summary>The gaps between planks and tiles have the color of the floor.</summary>
    private static bool IsFloorLine(FleetShape shape) => shape is { Type: FleetShape.Face, Side: "top", Color.Light: "floor", Size: [var w, var h, ..] } && Math.Min(w, h) < Narrow;

    /// <summary>In each direction the zone nearest to the new part gets it. Neither zone may be left out, or it could never take more machines.</summary>
    private static FleetRoomZones Widen(FleetRoomZones zones, int columns, int rows)
    {
        int[] prod = [.. zones.Prod], lab = [.. zones.Lab];
        // The far ends are at 2 (columns) and 3 (rows).
        bool prodWide = prod[2] >= lab[2], labWide = lab[2] >= prod[2], prodDeep = prod[3] >= lab[3], labDeep = lab[3] >= prod[3];
        if (prodWide) prod[2] += columns;
        if (labWide) lab[2] += columns;
        if (prodDeep) prod[3] += rows;
        if (labDeep) lab[3] += rows;
        if (!labWide && !labDeep) lab = Reach(lab, prod);
        else if (!prodWide && !prodDeep) prod = Reach(prod, lab);
        return new FleetRoomZones { Prod = prod, Lab = lab };

        int[] Reach(int[] zone, int[] other)
        {
            int[] deeper = [zone[0], zone[1], zone[2], zone[3] + rows], wider = [zone[0], zone[1], zone[2] + columns, zone[3]];
            return rows > 0 && !Overlap(deeper, other) ? deeper : !Overlap(wider, other) ? wider : zone;
        }

        static bool Overlap(int[] a, int[] b) => a[0] < b[2] && b[0] < a[2] && a[1] < b[3] && b[1] < a[3];
    }

    /// <summary>One direction in which the room gets longer.</summary>
    private sealed class Axis
    {
        private readonly int _index;
        private readonly int _length;
        private readonly double _cut;

        public Axis(int index, int length, int extra, IReadOnlyList<FleetShape> shapes)
        {
            (_index, _length, Extra) = (index, length, extra);
            // Everything beyond the cut moves out with the edge. No object may be cut through: its parts would drift apart.
            var cuts = new[] { length - 1, length - 2, length - 3 };
            _cut = Array.Find(cuts, cut => !shapes.Any(s => IsCutBy(s, cut))) is > 0 and var free ? free : length - EdgeWidth;
        }

        public int Extra { get; }

        public int Cell(int cell) => cell + .5 >= _cut ? cell + Extra : cell;

        public FleetShape Move(FleetShape shape)
        {
            var (from, to) = SpanOf(shape);
            if (IsBeyond(from, to)) return Shift(shape);
            // A line that crosses the cut, like a string of lamps, gets longer there.
            if (shape.Points is { } points) return to - from < Narrow ? shape : shape with { Points = [.. points.Select(p => p[_index] >= _cut ? Shifted(p) : p)] };
            return to > _cut && IsAlongTheRoom(from, to) && SizeIndexOf(shape) is { } side
                ? shape with { Size = With(shape.Size!, side, shape.Size![side] + Extra) }
                : shape;
        }

        /// <summary>A piece of a pattern, together with its copy in the new part.</summary>
        public IEnumerable<FleetShape> Repeat(FleetShape shape)
        {
            var (from, to) = SpanOf(shape);
            if (to - from >= _length - 1)
            {
                yield return Move(shape);
                yield break;
            }

            // The pattern in front of the cut goes on behind it, up to what moved out with the edge.
            var middle = (from + to) / 2;
            yield return middle >= _cut ? Shift(shape) : shape;
            if (middle < _cut && middle >= _cut - Extra) yield return Shift(shape);
        }

        /// <summary>Whether two shapes are the same one step apart. What comes again after a step is a pattern, like panels on a wall.</summary>
        public bool IsNext(FleetShape shape, FleetShape other)
        {
            if (shape.At is not { } a || other.At is not { } b || a.Length != b.Length || (shape.Type, shape.Side, shape.Color, shape.Shade, shape.R, shape.H, shape.D) != (other.Type, other.Side, other.Color, other.Shade, other.R, other.H, other.D)
                || !(shape.Size ?? []).SequenceEqual(other.Size ?? []))
            {
                return false;
            }

            const double close = .01;
            return Math.Abs(Math.Abs(a[_index] - b[_index]) - FleetRoomSize.Step) < close && !a.Where((v, i) => i != _index && Math.Abs(v - b[i]) >= close).Any();
        }

        private bool IsBeyond(double from, double to) => from >= _cut || (to - from < Narrow && (from + to) / 2 >= _cut);

        private bool IsAlongTheRoom(double from, double to) => to - from >= _length - 1 || to >= _length - Touch;

        private bool IsCutBy(FleetShape shape, double cut)
        {
            var (from, to) = SpanOf(shape);
            return shape.Points is null && to - from >= Narrow && from < cut && to > cut && !IsAlongTheRoom(from, to);
        }

        private FleetShape Shift(FleetShape shape) => shape with { At = shape.At is { } at ? Shifted(at) : null, Points = shape.Points?.Select(Shifted).ToList() };

        private double[] Shifted(double[] at) => With(at, _index, at[_index] + Extra);

        private static double[] With(double[] values, int index, double value)
        {
            var copy = (double[])values.Clone();
            copy[index] = value;
            return copy;
        }

        private (double From, double To) SpanOf(FleetShape shape)
        {
            if (shape.Points is { Count: > 0 } points) return (points.Min(p => p[_index]), points.Max(p => p[_index]));
            if (shape.At is not { } at || at.Length <= _index) return (0, 0);
            var start = at[_index];
            return shape.Type switch
            {
                FleetShape.Use => (start, start + 1),
                FleetShape.Cylinder => Around(Math.Max(shape.R ?? 0, shape.R2 ?? 0)),
                FleetShape.Disc => Around(shape.Side == "top" || shape.Side == "left" == (_index == 0) ? (shape.R ?? 0) / CellPixels : 0),
                FleetShape.Path => Around(PathRadius * (shape.Scale ?? 1) / CellPixels),
                _ => (start, start + (SizeIndexOf(shape) is { } side ? shape.Size![side] : 0)),
            };

            (double, double) Around(double radius) => (start - radius, start + radius);
        }

        /// <summary>Which number of the shape's size runs in this direction; null when it has no width here.</summary>
        private int? SizeIndexOf(FleetShape shape) => (shape.Type, shape.Side) switch
        {
            (FleetShape.Box, _) or (FleetShape.Face, "top") => _index,
            (FleetShape.Face or FleetShape.Screen, "right") => _index == 1 ? 0 : null,
            (FleetShape.Face or FleetShape.Screen, _) => _index == 0 ? 0 : null,
            _ => null,
        };
    }
}
