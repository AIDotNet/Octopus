using System.Numerics;

namespace Octopus.Core.Fleet;

public enum FleetScreenContent
{
    Code,
    Chart,
    Status,
    Off,
}

/// <summary>The most urgent thing going on on a machine; decides the color of a screen set to show the status.</summary>
public enum FleetActivity
{
    Idle,
    Running,
    NeedsApproval,
    Failed,
}

/// <summary>What one machine looks like: an asset plus the changes made for this machine only.</summary>
public sealed class FleetDeviceLook
{
    public const int MinSize = 70;
    public const int MaxSize = 130;

    public string AssetId { get; set; } = "";

    /// <summary>Color slot key to <c>#rrggbb</c>.</summary>
    public Dictionary<string, string> Colors { get; set; } = [];

    /// <summary><c>code</c>, <c>chart</c>, <c>status</c> or <c>off</c>.</summary>
    public string? Screen { get; set; }

    /// <summary>Percent.</summary>
    public int? Size { get; set; }

    public double Scale => Math.Clamp(Size ?? 100, MinSize, MaxSize) / 100.0;

    public FleetScreenContent ScreenContent => Screen switch
    {
        "chart" => FleetScreenContent.Chart,
        "status" => FleetScreenContent.Status,
        "off" => FleetScreenContent.Off,
        _ => FleetScreenContent.Code,
    };
}

public sealed record FleetDrawState(bool Dark, bool Online = true, FleetActivity Activity = FleetActivity.Idle, FleetColor? RoomDesk = null);

/// <summary>Projects validated assets into flat polygons, back to front. The app, the CLI preview and the thumbnails share it.</summary>
public static class FleetScene
{
    private static readonly FleetColor DefaultDesk = new("#b98452", "#7f5835");
    private static readonly FleetRgba OffGray = new(0x5a, 0x5f, 0x63);
    private static readonly FleetRgba ScreenBlack = new(0x0d, 0x12, 0x16);
    private static readonly FleetRgba Pot = new(0xb5, 0x65, 0x4a);
    private static readonly FleetRgba[] CodeColors = [new(0xd9, 0x77, 0x57), new(0x7f, 0xb8, 0xe8), new(0x8f, 0xcf, 0x9f), new(0x9a, 0xa3, 0xaa)];
    private static readonly (double U0, double U1, double V)[] CodeLines = [(.12, .5, .8), (.12, .72, .62), (.22, .6, .44), (.22, .86, .26)];
    private static readonly double[] ChartBars = [.35, .6, .45, .8, .68];

    /// <summary>Draws a machine standing on the cell at (<paramref name="column"/>, <paramref name="row"/>).</summary>
    public static IReadOnlyList<FleetFill> Device(FleetAsset asset, FleetDeviceLook? look, double column, double row, FleetDrawState state)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(state);
        var scale = look?.Scale ?? 1;
        var pen = new Pen(asset, look?.Colors, state, look?.ScreenContent ?? FleetScreenContent.Code, scale,
            (x, y, z) => FleetGrid.Project(column + .5 + ((x - .5) * scale), row + .5 + ((y - .5) * scale), z * scale));
        pen.Draw(asset.Shapes ?? []);
        return pen.Fills;
    }

    /// <summary>Walls, floor and what lies on it. Props come from <see cref="Prop"/>, because machines can stand in front of them.</summary>
    public static IReadOnlyList<FleetFill> Room(FleetAsset room, IReadOnlyDictionary<string, string>? colors, FleetDrawState state)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(state);
        var pen = RoomPen(room, colors, state);
        pen.Draw(room.Walls ?? []);
        var floor = pen.Resolve(new FleetColor("floor"));
        var edge = floor.Shade(-28);
        const int columns = FleetGrid.Columns, rows = FleetGrid.Rows;
        pen.Fill([Map(0, rows, 0), Map(columns, rows, 0), Map(columns, rows, -12), Map(0, rows, -12)], edge);
        pen.Fill([Map(columns, rows, 0), Map(columns, 0, 0), Map(columns, 0, -12), Map(columns, rows, -12)], edge.Shade(-24));
        var second = floor.Shade(-6);
        for (var i = 0; i < columns; i++)
        {
            for (var j = 0; j < rows; j++)
            {
                pen.Fill(FleetGrid.Cells(i, j, i + 1, j + 1), (room.Floor == "plank" ? j : i + j) % 2 != 0 ? floor : second);
            }
        }

        pen.Draw(room.Ground ?? []);
        return pen.Fills;
    }

    public static IReadOnlyList<FleetFill> Prop(FleetAsset room, FleetShape prop, IReadOnlyDictionary<string, string>? colors, FleetDrawState state)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(prop);
        var pen = RoomPen(room, colors, state);
        pen.Draw([prop]);
        return pen.Fills;
    }

    /// <summary>The cell a prop stands on, for sorting it between the machines.</summary>
    public static double PropDepth(FleetShape prop)
    {
        ArgumentNullException.ThrowIfNull(prop);
        var at = prop.At ?? prop.Points?[0];
        return at is [var x, var y, ..] ? Math.Floor(x) + Math.Floor(y) : 0;
    }

    /// <summary>The color a slot has right now: the person's choice, or the asset's own color for the theme.</summary>
    public static FleetRgba SlotColor(FleetAsset asset, string key, IReadOnlyDictionary<string, string>? colors, bool dark, FleetColor? roomDesk = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (colors is not null && colors.TryGetValue(key, out var chosen) && FleetColor.IsHex(chosen))
        {
            return FleetRgba.Parse(chosen);
        }

        var value = asset.Colors.TryGetValue(key, out var slot) ? slot.Value : FleetColor.Auto;
        return FleetRgba.Parse((value.IsAuto ? roomDesk ?? DefaultDesk : value).For(dark));
    }

    /// <summary>The box around a device picture, in the coordinates of <see cref="Device"/> at cell (0, 0).</summary>
    public static (Vector2 Min, Vector2 Max) Bounds(IReadOnlyList<FleetFill> fills)
    {
        ArgumentNullException.ThrowIfNull(fills);
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var point in fills.SelectMany(static f => f.Contours).SelectMany(static c => c))
        {
            min = Vector2.Min(min, point);
            max = Vector2.Max(max, point);
        }

        return fills.Count == 0 ? (Vector2.Zero, Vector2.Zero) : (min, max);
    }

    /// <summary>Where the picture of an asset with an image stands: its lower edge touches the front corner of the cell.</summary>
    public static (Vector2 Corner, Vector2 Size) ImagePlace(FleetAsset asset, FleetImage image, double scale = 1)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(image);
        var width = (float)((asset.Image?.Width ?? FleetAssetImage.DefaultWidth) * scale);
        var size = new Vector2(width, width * image.Height / image.Width);
        var foot = FleetGrid.Project(.5 + (.5 * scale), .5 + (.5 * scale));
        return (new Vector2(foot.X - (size.X / 2), foot.Y - size.Y), size);
    }

    private static Vector2 Map(double x, double y, double z) => FleetGrid.Project(x, y, z);

    private static Pen RoomPen(FleetAsset room, IReadOnlyDictionary<string, string>? colors, FleetDrawState state) =>
        new(room, colors, state with { Online = true, RoomDesk = room.Desk }, FleetScreenContent.Chart, 1, Map);

    private sealed class Pen(
        FleetAsset asset,
        IReadOnlyDictionary<string, string>? colors,
        FleetDrawState state,
        FleetScreenContent screen,
        double scale,
        Func<double, double, double, Vector2> map)
    {
        // A circle of radius 1 cell lying on the floor projects to an ellipse this many pixels wide (half axis).
        private const double FloorRadius = 84.853;
        private const int RoundSteps = 28;

        public List<FleetFill> Fills { get; } = [];

        public void Fill(Vector2[] points, FleetRgba color, FleetMotion motion = FleetMotion.None) => Fills.Add(new FleetFill([points], color, motion));

        public FleetRgba Resolve(FleetColor color) =>
            color.IsLiteral ? FleetRgba.Parse(color.For(state.Dark)) : SlotColor(asset, color.Light, colors, state.Dark, state.RoomDesk);

        public void Draw(IReadOnlyList<FleetShape> shapes)
        {
            foreach (var shape in shapes)
            {
                Draw(shape);
            }
        }

        private void Draw(FleetShape shape)
        {
            if (shape.Beam == true && !state.Online)
            {
                return;
            }

            var motion = !state.Online
                ? FleetMotion.None
                : (shape.Blink == true ? FleetMotion.Blink : FleetMotion.None) | (shape.Float == true ? FleetMotion.Float : FleetMotion.None);
            if (shape.Type == FleetShape.Use)
            {
                Use(shape);
                return;
            }

            double x = 0, y = 0, z = 0;
            if (shape.At is [var ax, var ay, var az])
            {
                (x, y, z) = (ax, ay, az);
            }

            if (shape.Type == FleetShape.Screen)
            {
                Screen(shape, x, y, z);
                return;
            }

            var color = shape.Glow == true && !state.Online ? OffGray : Resolve(shape.Color!).Shade(shape.Shade ?? 0);
            color = color.WithOpacity(shape.Opacity ?? 1);
            switch (shape.Type)
            {
                case FleetShape.Box:
                    Box(x, y, z, shape.Size![0], shape.Size[1], shape.Size[2], color, motion);
                    break;
                case FleetShape.Face:
                    Face(shape.Side!, x, y, z, shape.Size![0], shape.Size[1], color, motion);
                    break;
                case FleetShape.Poly:
                    Fill([.. shape.Points!.Select(p => map(p[0], p[1], p[2]))], color, motion);
                    break;
                case FleetShape.Disc:
                    Disc(shape.Side ?? "right", x, y, z, shape.R!.Value, color, motion);
                    break;
                case FleetShape.Cylinder:
                    Cylinder(x, y, z, shape.R!.Value, shape.R2 ?? shape.R.Value, shape.H!.Value, color, motion);
                    break;
                case FleetShape.Path when FleetPathParser.TryFlatten(shape.D, out var contours):
                    var center = map(x, y, z);
                    var size = (float)((shape.Scale ?? 1) * scale);
                    Fills.Add(new FleetFill([.. contours.Select(c => c.Select(p => center + ((p - new Vector2(12)) * size)).ToArray())], color, motion));
                    break;
            }
        }

        private void Box(double x, double y, double z, double w, double d, double h, FleetRgba color, FleetMotion motion = FleetMotion.None)
        {
            Face("left", x, y + d, z, w, h, color, motion);
            Face("right", x + w, y, z, d, h, color.Shade(-24), motion);
            Face("top", x, y, z + h, w, d, color.Shade(14), motion);
        }

        private void Face(string side, double x, double y, double z, double w, double h, FleetRgba color, FleetMotion motion) => Fill(
            side switch
            {
                "left" => [map(x, y, z + h), map(x + w, y, z + h), map(x + w, y, z), map(x, y, z)],
                "right" => [map(x, y + w, z + h), map(x, y, z + h), map(x, y, z), map(x, y + w, z)],
                _ => [map(x, y, z), map(x + w, y, z), map(x + w, y + h, z), map(x, y + h, z)],
            },
            color,
            motion);

        // A radius on a wall is in pixels, and a cell is 67 px along each wall.
        private void Disc(string side, double x, double y, double z, double r, FleetRgba color, FleetMotion motion)
        {
            var points = new Vector2[RoundSteps];
            for (var k = 0; k < RoundSteps; k++)
            {
                var (sin, cos) = Math.SinCos(k * Math.Tau / RoundSteps);
                points[k] = side switch
                {
                    "left" => map(x + (cos * r / 67), y, z + (sin * r)),
                    "top" => map(x + (cos * r / 67), y + (sin * r / 67), z),
                    _ => map(x, y + (cos * r / 67), z + (sin * r)),
                };
            }

            Fill(points, color, motion);
        }

        private void Cylinder(double x, double y, double z, double r, double r2, double h, FleetRgba color, FleetMotion motion)
        {
            Vector2 bottom = map(x, y, z), top = map(x, y, z + h);
            float a = (float)(r * FloorRadius * scale), b = (float)(r2 * FloorRadius * scale);
            if (h > 0)
            {
                Fill(Side(0, 1), color, motion);
                Fill(Side(0, .4), color.Shade(-18), motion);
            }

            Fill([.. Enumerable.Range(0, RoundSteps).Select(k => On(top, b, k * MathF.Tau / RoundSteps))], color.Shade(14), motion);

            // The visible half of the side, from the right end (0) to the left end (1).
            Vector2[] Side(double from, double to)
            {
                const int steps = RoundSteps / 2;
                var points = new Vector2[(steps + 1) * 2];
                for (var k = 0; k <= steps; k++)
                {
                    var angle = (float)((from + ((to - from) * k / steps)) * Math.PI);
                    points[k] = On(bottom, a, angle);
                    points[^(k + 1)] = On(top, b, angle);
                }

                return points;
            }

            static Vector2 On(Vector2 center, float radius, float angle) =>
                new(center.X + (radius * MathF.Cos(angle)), center.Y + (radius / 2 * MathF.Sin(angle)));
        }

        private void Screen(FleetShape shape, double x, double y, double z)
        {
            double w = shape.Size![0], h = shape.Size[1], tilt = shape.Tilt ?? 0;
            Part(0, 1, 0, 1, ScreenBlack);
            if (!state.Online || screen == FleetScreenContent.Off)
            {
                return;
            }

            // A machine at work writes on its screen.
            var writes = state.Activity == FleetActivity.Running ? FleetMotion.Type : FleetMotion.None;
            switch (screen)
            {
                case FleetScreenContent.Chart:
                    for (var k = 0; k < ChartBars.Length; k++)
                    {
                        Part(.12 + (k * .16), .23 + (k * .16), .12, ChartBars[k], CodeColors[k == 3 ? 2 : 1], writes);
                    }

                    break;
                case FleetScreenContent.Status:
                    var color = state.Activity switch
                    {
                        FleetActivity.Failed => new FleetRgba(0xff, 0x81, 0x7a),
                        FleetActivity.NeedsApproval => new FleetRgba(0xff, 0xb9, 0x0f),
                        FleetActivity.Running => new FleetRgba(0x55, 0xad, 0xff),
                        _ => new FleetRgba(0x4c, 0xd6, 0x76),
                    };
                    Part(.06, .94, .1, .9, color.Shade(-55));
                    Part(.3, .7, .36, .64, color);
                    break;
                default:
                    for (var k = 0; k < CodeLines.Length; k++)
                    {
                        var (u0, u1, v) = CodeLines[k];
                        Part(u0, u1, v, v + (2.4 / Math.Max(1, h)), CodeColors[k], writes);
                    }

                    break;
            }

            void Part(double u0, double u1, double v0, double v1, FleetRgba color, FleetMotion motion = FleetMotion.None) =>
                Fill([On(u0, v1), On(u1, v1), On(u1, v0), On(u0, v0)], color, motion);

            Vector2 On(double u, double v) => shape.Side == "right"
                ? map(x + (v * tilt), y + ((1 - u) * w), z + (v * h))
                : map(x + (u * w), y + (v * tilt), z + (v * h));
        }

        private void Use(FleetShape shape)
        {
            var (x, y) = shape.At is [var ax, var ay] ? (ax, ay) : (0, 0);
            if (shape.Prop == "desk")
            {
                var wood = Resolve(new FleetColor("desk"));
                foreach (var (u, v) in new[] { (.1, .2), (.84, .2), (.1, .76), (.84, .76) })
                {
                    Box(x + u, y + v, 0, .06, .06, 32, wood.Shade(-12));
                }

                Box(x + .04, y + .14, 32, .92, .74, 5, wood);
                return;
            }

            var leaf = Resolve(new FleetColor("leaf"));
            Box(x + .34, y + .34, 0, .32, .32, 24, Pot);
            var root = map(x + .5, y + .5, 24);
            var size = (float)scale;
            foreach (var (angle, dark) in new[] { (-38, true), (-18, false), (0, true), (20, false), (40, true) })
            {
                var turn = Matrix3x2.CreateRotation(angle * MathF.PI / 180, root);
                var blade = Enumerable.Range(0, RoundSteps).Select(k =>
                {
                    var (sin, cos) = MathF.SinCos(k * MathF.Tau / RoundSteps);
                    return Vector2.Transform(root + (new Vector2(7 * cos, -26 + (28 * sin)) * size), turn);
                });
                Fill([.. blade], dark ? leaf.Shade(-14) : leaf);
            }
        }
    }
}
