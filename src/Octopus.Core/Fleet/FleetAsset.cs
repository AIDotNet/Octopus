using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Core.Fleet;

/// <summary>
/// One look for the fleet workbench: a device model or a room. An asset is pure data (numbers, colors and SVG path
/// strings), so assets shared by other people can never run code.
/// </summary>
public sealed record FleetAsset
{
    public const string DeviceKind = "device";
    public const string RoomKind = "room";

    public int Format { get; init; }

    public string Kind { get; init; } = "";

    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary>Translations of <see cref="Name"/> and of the color names by culture, e.g. <c>zh-CN</c>.</summary>
    public Dictionary<string, FleetAssetText>? Locales { get; init; }

    /// <summary>Named colors people can change. Shapes refer to them by key.</summary>
    public Dictionary<string, FleetColorSlot> Colors { get; init; } = [];

    /// <summary>Device only: height in pixels at 100%, which decides where the nameplate goes.</summary>
    public double? Height { get; init; }

    /// <summary>Device only: what to draw, back to front.</summary>
    public IReadOnlyList<FleetShape>? Shapes { get; init; }

    /// <summary>Device only: a picture instead of, or in front of, the shapes.</summary>
    public FleetAssetImage? Image { get; init; }

    /// <summary>Room only: the color around the room.</summary>
    public FleetColor? Outside { get; init; }

    /// <summary>Room only: the color of desks whose device leaves it on <c>auto</c>.</summary>
    public FleetColor? Desk { get; init; }

    /// <summary>Room only: the color of the cables on the floor.</summary>
    public FleetColor? Cable { get; init; }

    /// <summary>Room only: <c>plank</c> or <c>tile</c>.</summary>
    public string? Floor { get; init; }

    /// <summary>Room only: where the production and lab zones are. The host draws the markings and enforces the rules.</summary>
    public FleetRoomZones? Zones { get; init; }

    /// <summary>Room only: cells a machine cannot stand on, as <c>[column, row]</c>.</summary>
    public IReadOnlyList<int[]>? Blocked { get; init; }

    /// <summary>Room only: drawn before the floor.</summary>
    public IReadOnlyList<FleetShape>? Walls { get; init; }

    /// <summary>Room only: drawn on the floor, under the zone markings.</summary>
    public IReadOnlyList<FleetShape>? Ground { get; init; }

    /// <summary>Room only: standing objects, sorted by depth together with the machines.</summary>
    public IReadOnlyList<FleetShape>? Props { get; init; }

    /// <summary>Where the file was read from; its pictures lie beside it. Null for built-in assets.</summary>
    [JsonIgnore]
    public string? Folder { get; init; }

    /// <summary>Room only: a file always describes the smallest room, see <see cref="FleetRoomPlan"/>.</summary>
    [JsonIgnore]
    public FleetRoomSize Size { get; init; } = FleetRoomSize.Smallest;

    [JsonIgnore]
    public bool IsRoom => Kind == RoomKind;

    [JsonIgnore]
    public bool HasScreen => Shapes?.Any(static s => s.Type == FleetShape.Screen) == true;

    public string DisplayName(string culture) => Text(culture)?.Name is { Length: > 0 } name ? name : Name;

    public string ColorName(string key, string culture) =>
        Text(culture)?.Colors is { } names && names.TryGetValue(key, out var name) && name.Length > 0
            ? name
            : Colors.TryGetValue(key, out var slot) ? slot.Name : key;

    /// <summary>The same asset with one name in every language.</summary>
    public FleetAsset Renamed(string name) => this with
    {
        Name = name,
        Locales = Locales?.ToDictionary(static p => p.Key, static p => p.Value with { Name = null }),
    };

    private FleetAssetText? Text(string culture) => Locales is not null && Locales.TryGetValue(culture, out var text) ? text : null;
}

public sealed record FleetAssetImage
{
    public const double DefaultWidth = 120;

    /// <summary>A PNG file in the asset's own folder.</summary>
    public string File { get; init; } = "";

    /// <summary>Shown while the machine is not reachable; without it the first picture is.</summary>
    public string? Offline { get; init; }

    /// <summary>Width in the scene; a cell is 120 wide.</summary>
    public double? Width { get; init; }

    [JsonIgnore]
    public IEnumerable<string> Files => Offline is null ? [File] : [File, Offline];

    /// <summary>The name of a file next to asset.json, never a path that leaves the folder.</summary>
    public static bool IsFileName(string? name) =>
        name is { Length: > 4 and <= 80 } && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && name[0] != '.'
        && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}

public sealed record FleetAssetText
{
    public string? Name { get; init; }

    public Dictionary<string, string>? Colors { get; init; }
}

public sealed record FleetColorSlot
{
    public string Name { get; init; } = "";

    public FleetColor Value { get; init; } = FleetColor.Auto;
}

public sealed record FleetRoomZones
{
    /// <summary><c>[left, top, right, bottom]</c> in cells; right and bottom are exclusive.</summary>
    public int[] Prod { get; init; } = [];

    public int[] Lab { get; init; } = [];
}

/// <summary>One drawn thing. Which properties apply depends on <see cref="Type"/>; see the skill's format reference.</summary>
public sealed record FleetShape
{
    public const string Box = "box";
    public const string Face = "face";
    public const string Poly = "poly";
    public const string Disc = "disc";
    public const string Cylinder = "cylinder";
    public const string Path = "path";
    public const string Screen = "screen";
    public const string Use = "use";

    public string Type { get; init; } = "";

    public double[]? At { get; init; }

    public double[]? Size { get; init; }

    /// <summary>A key of <see cref="FleetAsset.Colors"/>, or a literal color.</summary>
    public FleetColor? Color { get; init; }

    public string? Side { get; init; }

    public IReadOnlyList<double[]>? Points { get; init; }

    public double? R { get; init; }

    public double? R2 { get; init; }

    public double? H { get; init; }

    public double? Scale { get; init; }

    public string? D { get; init; }

    public double? Tilt { get; init; }

    public double? Opacity { get; init; }

    /// <summary>-100 (black) to 100 (white).</summary>
    public double? Shade { get; init; }

    /// <summary>Lit while the machine is online, gray while it is not.</summary>
    public bool? Glow { get; init; }

    public bool? Blink { get; init; }

    public bool? Float { get; init; }

    /// <summary>Only drawn while the machine is online, for light beams.</summary>
    public bool? Beam { get; init; }

    public string? Prop { get; init; }
}

/// <summary>A color for both themes (<c>"#rrggbb"</c>), one per theme (<c>["#light", "#dark"]</c>), a slot key or <c>auto</c>.</summary>
[JsonConverter(typeof(FleetColorConverter))]
public sealed record FleetColor(string Light, string? Dark = null)
{
    public static FleetColor Auto { get; } = new("auto");

    [JsonIgnore]
    public bool IsAuto => Dark is null && Light == "auto";

    [JsonIgnore]
    public bool IsLiteral => IsHex(Light) && (Dark is null || IsHex(Dark));

    public string For(bool dark) => dark ? Dark ?? Light : Light;

    public static bool IsHex(string? value)
    {
        if (value is not { Length: 7 } || value[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < 7; i++)
        {
            if (!char.IsAsciiHexDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class FleetColorConverter : JsonConverter<FleetColor>
{
    public override FleetColor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return new FleetColor(reader.GetString()!);
        }

        if (reader.TokenType == JsonTokenType.StartArray
            && reader.Read() && reader.TokenType == JsonTokenType.String && reader.GetString() is { } light
            && reader.Read() && reader.TokenType == JsonTokenType.String && reader.GetString() is { } dark
            && reader.Read() && reader.TokenType == JsonTokenType.EndArray)
        {
            return new FleetColor(light, dark);
        }

        throw new JsonException("""A color is "#rrggbb" or ["#light", "#dark"].""");
    }

    public override void Write(Utf8JsonWriter writer, FleetColor value, JsonSerializerOptions options)
    {
        if (value.Dark is null)
        {
            writer.WriteStringValue(value.Light);
            return;
        }

        writer.WriteStartArray();
        writer.WriteStringValue(value.Light);
        writer.WriteStringValue(value.Dark);
        writer.WriteEndArray();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    // A misspelled property would otherwise be ignored and leave whoever wrote it guessing.
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(FleetAsset))]
public sealed partial class FleetAssetJsonContext : JsonSerializerContext;
