using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Octopus.Core.Fleet;

/// <summary>One problem in an asset file: where it is, and what to do about it (in English, for agents and logs).</summary>
public sealed record FleetAssetError(string Path, string Message)
{
    public override string ToString() => Path.Length == 0 ? Message : $"{Path}: {Message}";
}

public sealed record FleetAssetReadResult(FleetAsset? Asset, IReadOnlyList<FleetAssetError> Errors)
{
    public bool IsValid => Asset is not null && Errors.Count == 0;
}

/// <summary>Parses and checks asset files. Nothing is drawn unless it passed here, so drawing code can trust the numbers.</summary>
public static partial class FleetAssetReader
{
    public const int CurrentFormat = 1;
    public const int MaxFileBytes = 512 * 1024;
    public const int MaxShapes = 400;
    public const int MaxColors = 12;
    private const int MaxErrors = 40;
    private const double MaxCoordinate = 400;

    private static readonly string[] DeviceLists = ["shapes"];
    private static readonly string[] RoomLists = ["walls", "ground", "props"];

    /// <param name="json">The text of the file.</param>
    /// <param name="folder">Where its pictures lie; without it they are not checked.</param>
    public static FleetAssetReadResult Parse(string json, string? folder = null)
    {
        FleetAsset? asset;
        try
        {
            asset = JsonSerializer.Deserialize(json, FleetAssetJsonContext.Default.FleetAsset);
        }
        catch (JsonException e)
        {
            return new FleetAssetReadResult(null, [new FleetAssetError(e.Path ?? "", e.Message)]);
        }

        return asset is null
            ? new FleetAssetReadResult(null, [new FleetAssetError("", "The file must contain one JSON object.")])
            : Check(asset with { Folder = folder });
    }

    public static async Task<FleetAssetReadResult> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return new FleetAssetReadResult(null, [new FleetAssetError("", $"The file is larger than {MaxFileBytes / 1024} KB.")]);
            }

            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return Parse(json, Path.GetDirectoryName(Path.GetFullPath(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new FleetAssetReadResult(null, [new FleetAssetError("", e.Message)]);
        }
    }

    private static FleetAssetReadResult Check(FleetAsset asset)
    {
        var errors = Validate(asset);
        if (errors.Count == 0 && asset is { Folder: { } folder, Image: { } image })
        {
            errors = [.. image.Files.Distinct().Select(name => (name, FleetImage.Read(Path.Combine(folder, name)).Error))
                .Where(static f => f.Error is not null).Select(static f => new FleetAssetError("image", $"{f.name}: {f.Error}"))];
        }

        return new FleetAssetReadResult(asset, errors);
    }

    public static string Write(FleetAsset asset) => JsonSerializer.Serialize(asset, FleetAssetJsonContext.Default.FleetAsset);

    public static IReadOnlyList<FleetAssetError> Validate(FleetAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var check = new Checker(asset);
        check.Run();
        return check.Errors;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{0,23}$")]
    private static partial Regex ColorKeyPattern();

    private sealed class Checker(FleetAsset asset)
    {
        public List<FleetAssetError> Errors { get; } = [];

        public void Run()
        {
            Require(asset.Format == CurrentFormat, "format", $"must be {CurrentFormat}");
            Require(asset.Kind is FleetAsset.DeviceKind or FleetAsset.RoomKind, "kind", "must be \"device\" or \"room\"");
            Require(IdPattern().IsMatch(asset.Id ?? ""), "id", "use 1 to 40 lowercase letters, digits and hyphens");
            Require(IsLabel(asset.Name), "name", "use 1 to 24 characters");
            Colors();
            if (asset.IsRoom)
            {
                Room();
            }
            else
            {
                Require(asset.Height is >= 20 and <= 200, "height", "must be between 20 and 200");
            }

            Image();
            foreach (var list in asset.IsRoom ? RoomLists : DeviceLists)
            {
                Shapes(list, list switch { "shapes" => asset.Shapes, "walls" => asset.Walls, "ground" => asset.Ground, _ => asset.Props });
            }
        }

        private void Image()
        {
            if (asset.Image is not { } image)
            {
                return;
            }

            Require(!asset.IsRoom, "image", "is only for devices");
            Require(FleetAssetImage.IsFileName(image.File), "image.file", "must be the name of a .png file next to asset.json");
            Require(image.Offline is null || FleetAssetImage.IsFileName(image.Offline), "image.offline", "must be the name of a .png file next to asset.json");
            Require(image.Width is null or (>= 20 and <= 160), "image.width", "must be between 20 and 160");
        }

        private void Colors()
        {
            if (asset.Colors is null)
            {
                Fail("colors", "is required");
                return;
            }

            Require(asset.Colors.Count <= MaxColors, "colors", $"use at most {MaxColors}");
            foreach (var (key, slot) in asset.Colors)
            {
                var path = "colors." + key;
                Require(ColorKeyPattern().IsMatch(key) && key != "auto", path, "a key is 1 to 24 letters or digits, starts with a letter and is not \"auto\"");
                Require(IsLabel(slot?.Name), path + ".name", "use 1 to 24 characters");
                Require(slot?.Value is { } value && (value.IsLiteral || (value.IsAuto && !asset.IsRoom)), path + ".value",
                    "use \"#rrggbb\" or [\"#light\", \"#dark\"]");
            }
        }

        private void Room()
        {
            foreach (var (name, color) in new[] { ("outside", asset.Outside), ("desk", asset.Desk), ("cable", asset.Cable) })
            {
                Require(color?.IsLiteral == true, name, "use \"#rrggbb\" or [\"#light\", \"#dark\"]");
            }

            Require(asset.Colors?.ContainsKey("floor") == true, "colors.floor", "is required for a room");
            Require(asset.Floor is "plank" or "tile", "floor", "must be \"plank\" or \"tile\"");
            Zone("zones.prod", asset.Zones?.Prod);
            Zone("zones.lab", asset.Zones?.Lab);
            if (asset.Zones is { Prod: { Length: 4 } p, Lab: { Length: 4 } l })
            {
                Require(p[2] <= l[0] || l[2] <= p[0] || p[3] <= l[1] || l[3] <= p[1], "zones", "prod and lab must not overlap");
            }

            if (asset.Blocked is null)
            {
                Fail("blocked", "is required; use [] for none");
                return;
            }

            Require(asset.Blocked.Count <= 16, "blocked", "use at most 16 cells");
            for (var i = 0; i < asset.Blocked.Count; i++)
            {
                Require(asset.Blocked[i] is [>= 0 and < FleetGrid.Columns, >= 0 and < FleetGrid.Rows], $"blocked[{i}]",
                    $"must be [column, row] inside {FleetGrid.Columns} x {FleetGrid.Rows}");
            }

            foreach (var (name, zone) in new[] { ("zones.prod", asset.Zones?.Prod), ("zones.lab", asset.Zones?.Lab) })
            {
                if (zone is [var x0, var y0, var x1, var y1])
                {
                    var blocked = asset.Blocked.Where(b => b is [var x, var y] && x >= x0 && x < x1 && y >= y0 && y < y1)
                        .Select(static b => (b[0], b[1])).Distinct().Count();
                    Require((x1 - x0) * (y1 - y0) - blocked >= 2, name, "keep at least 2 cells free of blocked ones");
                }
            }
        }

        private void Zone(string path, int[]? zone) => Require(
            zone is [>= 0, >= 0, <= FleetGrid.Columns, <= FleetGrid.Rows] && zone[2] - zone[0] >= 2 && zone[3] - zone[1] >= 2,
            path,
            $"must be [left, top, right, bottom], at least 2 x 2 cells, inside {FleetGrid.Columns} x {FleetGrid.Rows}");

        private void Shapes(string name, IReadOnlyList<FleetShape>? list)
        {
            if (list is null)
            {
                if (!asset.IsRoom && asset.Image is not null) return;
                Fail(name, "is required; use [] for none");
                return;
            }

            Require(list.Count <= MaxShapes, name, $"use at most {MaxShapes} shapes");
            for (var i = 0; i < list.Count && Errors.Count < MaxErrors; i++)
            {
                if (list[i] is { } shape)
                {
                    Shape($"{name}[{i.ToString(CultureInfo.InvariantCulture)}]", shape);
                }
                else
                {
                    Fail($"{name}[{i}]", "must be an object");
                }
            }
        }

        private void Shape(string path, FleetShape shape)
        {
            if (shape.Type is not (FleetShape.Box or FleetShape.Face or FleetShape.Poly or FleetShape.Disc or FleetShape.Cylinder
                or FleetShape.Path or FleetShape.Screen or FleetShape.Use))
            {
                Fail(path + ".type", "must be box, face, poly, disc, cylinder, path, screen or use");
                return;
            }

            if (shape.Type == FleetShape.Use)
            {
                Require(shape.Prop is "desk" or "plant", path + ".prop", "must be \"desk\" or \"plant\"");
                Require(shape.At is null || Finite(shape.At, 2), path + ".at", "must be 2 numbers");
                var needed = shape.Prop == "desk" ? "desk" : "leaf";
                Require(asset.Colors?.ContainsKey(needed) == true, path, $"needs the color \"{needed}\" in colors");
                return;
            }

            if (shape.Type != FleetShape.Screen)
            {
                Require(shape.Color is { } color && (color.IsLiteral || (color.Dark is null && asset.Colors?.ContainsKey(color.Light) == true)),
                    path + ".color", $"\"{shape.Color?.Light}\" is neither a key of colors nor \"#rrggbb\"");
            }

            if (shape.Type == FleetShape.Poly)
            {
                Require(shape.Points is { Count: >= 3 and <= 40 } points && points.All(static p => Finite(p, 3)), path + ".points", "must be 3 to 40 [x, y, z] points");
            }
            else
            {
                Require(Finite(shape.At, 3), path + ".at", "must be 3 numbers");
            }

            if (shape.Type is FleetShape.Box or FleetShape.Face or FleetShape.Screen)
            {
                var count = shape.Type == FleetShape.Box ? 3 : 2;
                Require(Finite(shape.Size, count) && shape.Size!.All(static v => v >= 0), path + ".size", $"must be {count} numbers, none negative");
            }

            if (shape.Type is FleetShape.Face)
            {
                Require(shape.Side is "left" or "right" or "top", path + ".side", "must be left, right or top");
            }

            if (shape.Type is FleetShape.Screen)
            {
                Require(shape.Side is "left" or "right", path + ".side", "must be left or right");
            }

            if (shape.Type is FleetShape.Disc)
            {
                Require(shape.Side is null or "left" or "right" or "top", path + ".side", "must be left, right or top");
            }

            if (shape.Type is FleetShape.Disc or FleetShape.Cylinder)
            {
                Require(shape.R is > 0 and <= MaxCoordinate, path + ".r", "must be a positive number");
            }

            if (shape.Type is FleetShape.Cylinder)
            {
                Require(shape.H is >= 0 and <= MaxCoordinate, path + ".h", "must be a number, 0 or more");
                Require(shape.R2 is null or (>= 0 and <= MaxCoordinate), path + ".r2", "must be a number, 0 or more");
            }

            if (shape.Type is FleetShape.Path)
            {
                Require(FleetPathParser.TryFlatten(shape.D, out _), path + ".d", "must be SVG path data, at most 4000 characters");
                Require(shape.Scale is null or (> 0 and <= 40), path + ".scale", "must be above 0 and at most 40");
            }

            Require(shape.Tilt is null or (>= -2 and <= 2), path + ".tilt", "must be between -2 and 2");
            Require(shape.Opacity is null or (>= 0 and <= 1), path + ".opacity", "must be between 0 and 1");
            Require(shape.Shade is null or (>= -100 and <= 100), path + ".shade", "must be between -100 and 100");
        }

        private static bool Finite(double[]? values, int count) =>
            values is not null && values.Length == count && values.All(static v => double.IsFinite(v) && Math.Abs(v) <= MaxCoordinate);

        private static bool IsLabel(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 24 && !text.Any(char.IsControl);

        private void Require(bool ok, string path, string message)
        {
            if (!ok)
            {
                Fail(path, message);
            }
        }

        private void Fail(string path, string message)
        {
            if (Errors.Count < MaxErrors)
            {
                Errors.Add(new FleetAssetError(path, message));
            }
        }
    }
}
