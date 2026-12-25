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

    [System.Text.Json.Serialization.JsonIgnore]
    public FleetRoomSize RoomSize
    {
        get => new FleetRoomSize(RoomColumns ?? 0, RoomRows ?? 0).Valid();
        set => (RoomColumns, RoomRows) = value == FleetRoomSize.Smallest ? ((int?)null, (int?)null) : (value.Columns, value.Rows);
    }

    public bool IsLocked { get; set; }

    public Dictionary<string, FleetDeviceState> Devices { get; set; } = [];

    /// <summary>
    /// Sessions started from the workbench, oldest first. A session that has its own worktree on another machine is known by
    /// that; any other one would look like a session the user opened, and vanish from its machine when it is done.
    /// </summary>
    public List<string> SentTasks { get; set; } = [];

    /// <summary>Room asset key to the colors changed in it (slot key to <c>#rrggbb</c>).</summary>
    public Dictionary<string, Dictionary<string, string>> RoomColors { get; set; } = [];

    public FleetZone ZoneOf(string deviceKey) =>
        Devices is not null && Devices.TryGetValue(deviceKey, out var state) && state is not null ? state.ZoneValue : FleetZone.Standard;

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

    /// <summary><c>production</c>, <c>lab</c> or null. A string, so a file from a newer version still loads.</summary>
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

    [System.Text.Json.Serialization.JsonIgnore]
    public FleetZone ZoneValue
    {
        get => Zone switch { ProductionZone => FleetZone.Production, LabZone => FleetZone.Lab, _ => FleetZone.Standard };
        set => Zone = value switch { FleetZone.Production => ProductionZone, FleetZone.Lab => LabZone, _ => null };
    }
}
