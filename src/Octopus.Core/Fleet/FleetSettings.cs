using System.Text.Json.Serialization;
using Octopus.Core.Agents;

namespace Octopus.Core.Fleet;

/// <summary>What the user decided about a machine's risk. The dispatch code enforces it, not only the workbench.</summary>
public enum FleetZone
{
    /// <summary>No zone: the permission chosen for each dispatch applies.</summary>
    Standard,

    /// <summary>Every dispatch from this computer waits for the user's confirmation.</summary>
    Production,

    /// <summary>For machines that can be reinstalled at any time: work sent there runs without asking.</summary>
    Lab,
}

/// <summary>Visual border styles supported by canvas zones.</summary>
public static class FleetZoneBorder
{
    public const string Solid = "solid";
    public const string Dashed = "dashed";
    public const string Hazard = "hazard";

    public static IReadOnlyList<string> All { get; } = [Solid, Dashed, Hazard];
}

/// <summary>Built-in policy presets when creating or configuring a zone.</summary>
public static class FleetZonePreset
{
    public const string Standard = "standard";
    public const string Lab = "lab";
    public const string Production = "production";
    public const string ReadOnly = "readonly";
    public const string Maintenance = "maintenance";

    public static IReadOnlyList<string> All { get; } = [Standard, Lab, Production, ReadOnly, Maintenance];
}

/// <summary>Icon keys available for canvas zones.</summary>
public static class FleetZoneIcons
{
    public const string Zap = "zap";
    public const string Shield = "shield";
    public const string Eye = "eye";
    public const string Pause = "pause";
    public const string Folder = "folder";
    public const string Server = "server";
    public const string Cloud = "cloud";
    public const string Cpu = "cpu";
    public const string Wrench = "wrench";
    public const string Sparkles = "sparkles";

    public static IReadOnlyList<string> All { get; } = [Folder, Zap, Shield, Eye, Pause, Server, Cloud, Cpu, Wrench, Sparkles];
}

/// <summary>Curated accent colors for canvas zones.</summary>
public static class FleetZoneColors
{
    public static IReadOnlyList<string> Swatches { get; } =
    [
        "#3b82f6",
        "#10b981",
        "#f59e0b",
        "#ef4444",
        "#8b5cf6",
        "#06b6d4",
        "#ec4899",
    ];

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 7 && trimmed[0] == '#' && trimmed[1..].All(Uri.IsHexDigit))
        {
            return trimmed.ToLowerInvariant();
        }

        return null;
    }
}

/// <summary>Effective execution and scheduling policy resolved for a machine from its zone.</summary>
public readonly record struct FleetZonePolicy(
    string? PermissionOverride,
    bool RequireConfirmation,
    bool AllowAgentDelegate,
    bool ExcludeFromRecommendation,
    bool DispatchPaused,
    string? DefaultAgentId)
{
    public static FleetZonePolicy Default => new(null, false, true, false, false, null);

    public static FleetZonePolicy Lab => new(PermissionModes.Full, false, true, false, false, null);

    public static FleetZonePolicy Production => new(null, true, true, true, false, null);

    public static FleetZonePolicy ReadOnly => new(PermissionModes.Plan, false, true, false, false, null);

    public static FleetZonePolicy Maintenance => new(null, true, false, true, true, null);

    public bool IsReadOnly => string.Equals(PermissionOverride, PermissionModes.Plan, StringComparison.OrdinalIgnoreCase);

    public bool IsAutoApprove => string.Equals(PermissionOverride, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
        && !RequireConfirmation && !DispatchPaused;
}

/// <summary>A configurable zone on the fleet canvas carrying both spatial layout and execution policy.</summary>
public sealed class FleetZoneConfig
{
    public const int MaxNameLength = 32;
    public const int MaxDescriptionLength = 80;

    public string Id { get; set; } = "";

    /// <summary>Custom display name; null on built-in zones uses the localized default.</summary>
    public string? Name { get; set; }

    /// <summary>Custom short description; null uses an automatic summary of the zone's active policy.</summary>
    public string? Description { get; set; }

    /// <summary>Accent color in <c>#rrggbb</c> format; null uses the neutral theme border.</summary>
    public string? Color { get; set; }

    /// <summary><see cref="FleetZoneBorder"/> value.</summary>
    public string Border { get; set; } = FleetZoneBorder.Solid;

    /// <summary>Optional <see cref="FleetZoneIcons"/> key.</summary>
    public string? Icon { get; set; }

    /// <summary>Position on the canvas; null while positioned automatically.</summary>
    public double? X { get; set; }

    public double? Y { get; set; }

    /// <summary>User-resized minimum width/height on the canvas; null uses the automatic size.</summary>
    public double? Width { get; set; }

    public double? Height { get; set; }

    /// <summary>Automatically arranges devices inside this zone into neat columns.</summary>
    public bool AutoArrange { get; set; } = true;

    public bool IsCollapsed { get; set; }

    public bool IsHidden { get; set; }

    public bool IsLocked { get; set; }

    /// <summary>Optional <see cref="PermissionModes"/> override (e.g. <c>full</c> or <c>plan</c>).</summary>
    public string? PermissionOverride { get; set; }

    public bool RequireConfirmation { get; set; }

    public bool AllowAgentDelegate { get; set; } = true;

    public bool ExcludeFromRecommendation { get; set; }

    public bool DispatchPaused { get; set; }

    /// <summary>Fallback default agent for devices inside this zone when the device has no own default.</summary>
    public string? DefaultAgentId { get; set; }

    [JsonIgnore]
    public bool IsBuiltIn => Id is FleetDeviceState.LabZone or FleetDeviceState.ProductionZone;

    public FleetZonePolicy EffectivePolicy() => new(
        PermissionOverride,
        RequireConfirmation,
        AllowAgentDelegate,
        ExcludeFromRecommendation,
        DispatchPaused,
        DefaultAgentId);

    public void ApplyPreset(string preset)
    {
        switch (preset)
        {
            case FleetZonePreset.Lab:
                PermissionOverride = PermissionModes.Full;
                RequireConfirmation = false;
                AllowAgentDelegate = true;
                ExcludeFromRecommendation = false;
                DispatchPaused = false;
                Border = FleetZoneBorder.Dashed;
                if (!IsBuiltIn)
                {
                    Color ??= "#10b981";
                    Icon ??= FleetZoneIcons.Zap;
                }
                break;
            case FleetZonePreset.Production:
                PermissionOverride = null;
                RequireConfirmation = true;
                AllowAgentDelegate = true;
                ExcludeFromRecommendation = true;
                DispatchPaused = false;
                Border = FleetZoneBorder.Hazard;
                if (!IsBuiltIn)
                {
                    Color ??= "#f59e0b";
                    Icon ??= FleetZoneIcons.Shield;
                }
                break;
            case FleetZonePreset.ReadOnly:
                PermissionOverride = PermissionModes.Plan;
                RequireConfirmation = false;
                AllowAgentDelegate = true;
                ExcludeFromRecommendation = false;
                DispatchPaused = false;
                Border = FleetZoneBorder.Solid;
                Color ??= "#06b6d4";
                Icon ??= FleetZoneIcons.Eye;
                break;
            case FleetZonePreset.Maintenance:
                PermissionOverride = null;
                RequireConfirmation = true;
                AllowAgentDelegate = false;
                ExcludeFromRecommendation = true;
                DispatchPaused = true;
                Border = FleetZoneBorder.Dashed;
                Color ??= "#ef4444";
                Icon ??= FleetZoneIcons.Pause;
                break;
            default:
                PermissionOverride = null;
                RequireConfirmation = false;
                AllowAgentDelegate = true;
                ExcludeFromRecommendation = false;
                DispatchPaused = false;
                Border = FleetZoneBorder.Solid;
                break;
        }
    }

    public FleetZoneConfig CloneWith(string newId, string? newName) => new()
    {
        Id = newId,
        Name = newName,
        Description = Description,
        Color = Color,
        Border = Border,
        Icon = Icon,
        Width = Width,
        Height = Height,
        AutoArrange = AutoArrange,
        IsCollapsed = false,
        IsHidden = false,
        IsLocked = false,
        PermissionOverride = PermissionOverride,
        RequireConfirmation = RequireConfirmation,
        AllowAgentDelegate = AllowAgentDelegate,
        ExcludeFromRecommendation = ExcludeFromRecommendation,
        DispatchPaused = DispatchPaused,
        DefaultAgentId = DefaultAgentId,
    };

    public static FleetZoneConfig CreateBuiltIn(string id) => id switch
    {
        FleetDeviceState.ProductionZone => new FleetZoneConfig
        {
            Id = FleetDeviceState.ProductionZone,
            Border = FleetZoneBorder.Hazard,
            RequireConfirmation = true,
            AllowAgentDelegate = true,
            ExcludeFromRecommendation = true,
        },
        _ => new FleetZoneConfig
        {
            Id = FleetDeviceState.LabZone,
            Border = FleetZoneBorder.Dashed,
            PermissionOverride = PermissionModes.Full,
            AllowAgentDelegate = true,
        },
    };

    public static FleetZoneConfig CreatePreset(string id, string? name, string preset)
    {
        var zone = new FleetZoneConfig
        {
            Id = id,
            Name = name,
            Border = FleetZoneBorder.Solid,
            Icon = preset switch
            {
                FleetZonePreset.Lab => FleetZoneIcons.Zap,
                FleetZonePreset.Production => FleetZoneIcons.Shield,
                FleetZonePreset.ReadOnly => FleetZoneIcons.Eye,
                FleetZonePreset.Maintenance => FleetZoneIcons.Pause,
                _ => FleetZoneIcons.Folder,
            },
            Color = preset switch
            {
                FleetZonePreset.Lab => "#10b981",
                FleetZonePreset.Production => "#f59e0b",
                FleetZonePreset.ReadOnly => "#06b6d4",
                FleetZonePreset.Maintenance => "#ef4444",
                _ => "#3b82f6",
            },
        };
        zone.ApplyPreset(preset);
        return zone;
    }

    public static FleetZoneConfig Normalize(FleetZoneConfig zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        zone.Id = zone.Id?.Trim() ?? "";
        zone.Name = TrimOrNull(zone.Name, MaxNameLength);
        zone.Description = TrimOrNull(zone.Description, MaxDescriptionLength);
        zone.Color = FleetZoneColors.Normalize(zone.Color);
        zone.Border = FleetZoneBorder.All.Contains(zone.Border, StringComparer.Ordinal) ? zone.Border : FleetZoneBorder.Solid;
        zone.Icon = zone.Icon is not null && FleetZoneIcons.All.Contains(zone.Icon, StringComparer.Ordinal) ? zone.Icon : null;
        zone.PermissionOverride = zone.PermissionOverride is { Length: > 0 } p
            ? PermissionModes.All.FirstOrDefault(m => string.Equals(m, p, StringComparison.OrdinalIgnoreCase))
            : null;
        zone.DefaultAgentId = string.IsNullOrWhiteSpace(zone.DefaultAgentId) ? null : zone.DefaultAgentId.Trim();
        if (zone.X is { } x && zone.Y is { } y)
        {
            if (!(double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) < 20000 && Math.Abs(y) < 20000))
            {
                zone.X = zone.Y = null;
            }
        }
        else
        {
            zone.X = zone.Y = null;
        }

        zone.Width = zone.Width is { } w && double.IsFinite(w) ? Math.Clamp(w, FleetLayout.ZoneMinWidth, FleetLayout.ZoneMaxWidth) : null;
        zone.Height = zone.Height is { } h && double.IsFinite(h) ? Math.Clamp(h, FleetLayout.ZoneMinHeight, FleetLayout.ZoneMaxHeight) : null;
        return zone;

        static string? TrimOrNull(string? text, int max)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var trimmed = text.Trim();
            return trimmed.Length > max ? trimmed[..max] : trimmed;
        }
    }
}

/// <summary>Everything the fleet workbench remembers. Devices use the canonical keys of <see cref="Projects.DeviceKeys"/>.</summary>
public sealed class FleetSettings
{
    public const string CanvasScene = "canvas";
    public const string RoomScene = "room";
    private const int MaxSentTasks = 200;

    public string Scene { get; set; } = CanvasScene;

    /// <summary>Key of the room asset; null uses the default room.</summary>
    public string? Room { get; set; }

    /// <summary>Cells of the room, when the user made it larger than its file says. It can be larger still when the machines need it.</summary>
    public int? RoomColumns { get; set; }

    public int? RoomRows { get; set; }

    [JsonIgnore]
    public FleetRoomSize RoomSize
    {
        get => new FleetRoomSize(RoomColumns ?? 0, RoomRows ?? 0).Valid();
        set => (RoomColumns, RoomRows) = value == FleetRoomSize.Smallest ? ((int?)null, (int?)null) : (value.Columns, value.Rows);
    }

    public bool IsLocked { get; set; }

    public Dictionary<string, FleetDeviceState> Devices { get; set; } = [];

    /// <summary>Configurable canvas zones. When empty and <see cref="ZonesInitialized"/> is false, the built-in lab and production zones apply.</summary>
    public List<FleetZoneConfig> Zones { get; set; } = [];

    /// <summary>True once the user has customized, hidden, or removed zones so an empty list is respected.</summary>
    public bool ZonesInitialized { get; set; }

    /// <summary>
    /// Sessions started from the workbench, oldest first. A session that has its own worktree on another machine is known by
    /// that; any other one would look like a session the user opened, and vanish from its machine when it is done.
    /// </summary>
    public List<string> SentTasks { get; set; } = [];

    /// <summary>Room asset key to the colors changed in it (slot key to <c>#rrggbb</c>).</summary>
    public Dictionary<string, Dictionary<string, string>> RoomColors { get; set; } = [];

    public static IReadOnlyList<FleetZoneConfig> DefaultZones() =>
    [
        FleetZoneConfig.CreateBuiltIn(FleetDeviceState.LabZone),
        FleetZoneConfig.CreateBuiltIn(FleetDeviceState.ProductionZone),
    ];

    public IReadOnlyList<FleetZoneConfig> EffectiveZones() =>
        ZonesInitialized || (Zones is { Count: > 0 }) ? Zones ?? [] : DefaultZones();

    public List<FleetZoneConfig> EnsureMutableZones()
    {
        Zones ??= [];
        if (!ZonesInitialized && Zones.Count == 0)
        {
            Zones.AddRange(DefaultZones());
        }

        ZonesInitialized = true;
        return Zones;
    }

    public FleetZoneConfig? FindZone(string? zoneId) =>
        string.IsNullOrEmpty(zoneId) ? null : EffectiveZones().FirstOrDefault(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));

    public string? ZoneIdOf(string deviceKey) =>
        Devices is not null && Devices.TryGetValue(deviceKey, out var state) && state?.Zone is { Length: > 0 } id && FindZone(id) is not null
            ? id
            : null;

    public FleetZone ZoneOf(string deviceKey) =>
        Devices is not null && Devices.TryGetValue(deviceKey, out var state) && state is not null ? state.ZoneValue : FleetZone.Standard;

    public FleetZonePolicy PolicyOf(string deviceKey) =>
        FindZone(ZoneIdOf(deviceKey)) is { } zone ? zone.EffectivePolicy() : FleetZonePolicy.Default;

    public void AddSentTask(string itemId)
    {
        _ = SentTasks.Remove(itemId);
        SentTasks.Add(itemId);
        // Sessions can be deleted anywhere, also on another machine, so old entries go by number.
        if (SentTasks.Count > MaxSentTasks) SentTasks.RemoveRange(0, SentTasks.Count - MaxSentTasks);
    }

    public FleetDeviceState For(string deviceKey)
    {
        if (!Devices.TryGetValue(deviceKey, out var state) || state is null)
        {
            Devices[deviceKey] = state = new FleetDeviceState();
        }

        return state;
    }

    /// <summary>Repairs values a hand-edited or damaged file can hold.</summary>
    public static FleetSettings Normalize(FleetSettings? settings)
    {
        settings ??= new FleetSettings();
        settings.Scene = settings.Scene == RoomScene ? RoomScene : CanvasScene;
        settings.Devices = settings.Devices?.Where(static p => p.Value is not null).ToDictionary() ?? [];
        settings.SentTasks = settings.SentTasks?.Where(static t => !string.IsNullOrEmpty(t)).ToList() ?? [];
        settings.RoomColors = settings.RoomColors?.Where(static p => p.Value is not null).ToDictionary() ?? [];
        var seenZones = new HashSet<string>(StringComparer.Ordinal);
        settings.Zones = (settings.Zones ?? [])
            .Where(static z => z is not null)
            .Select(FleetZoneConfig.Normalize)
            .Where(z => z.Id.Length > 0 && seenZones.Add(z.Id))
            .ToList();
        if (settings.Zones.Count > 0)
        {
            settings.ZonesInitialized = true;
        }

        foreach (var state in settings.Devices.Values)
        {
            if (state.Look is { } look)
            {
                look.AssetId ??= "";
                look.Colors ??= [];
            }

            if (state.X is { } x && state.Y is { } y && !(double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) < 20000 && Math.Abs(y) < 20000))
            {
                state.X = state.Y = null;
            }
        }

        return settings;
    }
}

public sealed class FleetDeviceState
{
    public const string ProductionZone = "production";
    public const string LabZone = "lab";

    /// <summary>Zone id (<c>production</c>, <c>lab</c>, a custom zone id, or null). A string, so a file from a newer version still loads.</summary>
    public string? Zone { get; set; }

    /// <summary>Place on the canvas, relative to the corner of its zone; null while it is placed automatically.</summary>
    public double? X { get; set; }

    public double? Y { get; set; }

    /// <summary>Cell in the room; null while it is placed automatically.</summary>
    public int? Column { get; set; }

    public int? Row { get; set; }

    /// <summary>A name used only in the workbench; null shows the device's own name.</summary>
    public string? Label { get; set; }

    public FleetDeviceLook? Look { get; set; }

    /// <summary>The agent preselected for new work on this machine.</summary>
    public string? AgentId { get; set; }

    [JsonIgnore]
    public FleetZone ZoneValue
    {
        get => Zone switch { ProductionZone => FleetZone.Production, LabZone => FleetZone.Lab, _ => FleetZone.Standard };
        set => Zone = value switch { FleetZone.Production => ProductionZone, FleetZone.Lab => LabZone, _ => null };
    }
}
