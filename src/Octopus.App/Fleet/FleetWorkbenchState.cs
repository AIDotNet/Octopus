using System.Numerics;
using Octopus.App.Common.Abstractions;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Fleet;

public enum FleetDeviceTab
{
    Overview,
    Agents,
    Projects,
    Look,
}

public enum FleetZoneTab
{
    Settings,
    Devices,
}

/// <summary>The one floating panel of the page. <see cref="Back"/> is where its back button leads.</summary>
public abstract record FleetPanel
{
    public FleetPanel? Back { get; init; }
}

public sealed record FleetDevicePanel(string Key, FleetDeviceTab Tab) : FleetPanel;

public sealed record FleetTaskPanel(string TaskId) : FleetPanel;

public sealed record FleetTaskListPanel : FleetPanel;

/// <param name="DeviceKey">Null while the machine is still to be chosen.</param>
/// <param name="ShowsDevices">Lists the machines. Left out when the user came from one of them.</param>
public sealed record FleetDispatchPanel(string? DeviceKey, string? SessionId, string? ProjectId, string? AgentId = null, bool ShowsDevices = false) : FleetPanel;

/// <param name="Draft">The file being edited.</param>
public sealed record FleetLibraryPanel(string Kind, string Pick, string? Draft = null) : FleetPanel;

public sealed record FleetZonePanel(string ZoneId, FleetZoneTab Tab = FleetZoneTab.Settings) : FleetPanel;

public sealed record FleetZoneListPanel : FleetPanel;

public enum FleetZoneDragKind
{
    Move,
    Resize,
}

/// <summary>Active drag or resize preview for a canvas zone, together with snap alignment guides.</summary>
public sealed record FleetZoneDrag(
    string ZoneId,
    FleetZoneDragKind Kind,
    FleetRect StartRect,
    FleetRect CurrentRect,
    IReadOnlyList<FleetSnapGuide> Guides);

/// <summary>Marquee rectangle dragged on the canvas background to select devices and group them into a new zone.</summary>
public sealed record FleetMarquee(Vector2 Start, Vector2 Current)
{
    public FleetRect Rect => new(
        Math.Min(Start.X, Current.X),
        Math.Min(Start.Y, Current.Y),
        Math.Abs(Current.X - Start.X),
        Math.Abs(Current.Y - Start.Y));
}

/// <summary>Pan and zoom: a point of the scene is shown at <c>point * Zoom + (X, Y)</c>.</summary>
public readonly record struct FleetViewport(double X, double Y, double Zoom)
{
    public const double MinZoom = 0.35;
    public const double MaxZoom = 2;

    public Vector2 ToScreen(Vector2 point) => new((float)((point.X * Zoom) + X), (float)((point.Y * Zoom) + Y));

    public Vector2 ToScene(double x, double y) => new((float)((x - X) / Zoom), (float)((y - Y) / Zoom));

    public FleetViewport ZoomAt(double x, double y, double factor)
    {
        var zoom = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);
        return new FleetViewport(x - ((x - X) * zoom / Zoom), y - ((y - Y) * zoom / Zoom), zoom);
    }
}

/// <summary>What is being dragged: a machine, or work on its way to one.</summary>
/// <param name="TaskId">Work that is already on a machine; it can be brought to this computer.</param>
public sealed record FleetDrag(string? DeviceKey, string? SessionId, Vector2 At, string? OverKey = null, string? TaskId = null)
{
    public bool IsWork => DeviceKey is null;
}

/// <summary>The workbench page: what is shown, what is open and where things stand. Lives on the UI thread.</summary>
public sealed class FleetWorkbenchState : IDisposable
{
    public const double CardHeader = 56;
    public const double CardPadding = 8;
    public const double TaskRow = 58;
    public const double SessionRow = 32;
    public const double HintRow = 26;
    public const double RowGap = 6;
    public const int MaxTaskRows = 3;
    public const int MaxSessionRows = 3;
    public const int MaxProjectRows = 2;
    private const int MaxLabelLength = 24;
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMilliseconds(200);

    private readonly IFleetHost _host;
    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private readonly IUiTimer _refresh;
    private readonly Dictionary<string, FleetCommandRun> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _commandStops = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fresh = new(StringComparer.Ordinal);
    private int _refreshQueued;
    private int _waiting;
    private bool _disposed;

    public FleetWorkbenchState(IFleetHost host, ISettingsStore settings, FleetAssetCatalog assets, IUiDispatcher ui)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(ui);
        _host = host;
        _settings = settings;
        _ui = ui;
        Assets = assets;
        Pulse = new FleetPulse(ui);
        _refresh = ui.CreateTimer(RefreshEvery, OnRefreshDue);
        _host.FleetChanged += OnHostChanged;
        Snapshot = host.ReadFleet();
        _waiting = host.WaitingDispatches;
        Room = assets.Room(RoomKey);
        Relayout();
    }

    public event EventHandler? Changed;

    public FleetAssetCatalog Assets { get; }

    public IFleetHost Host => _host;

    internal IUiDispatcher Ui => _ui;

    /// <summary>The beat of the lights and screens on this page.</summary>
    internal FleetPulse Pulse { get; }

    public FleetSnapshot Snapshot { get; private set; }

    public FleetPanel? Panel { get; private set; }

    public FleetDrag? Drag { get; private set; }

    public FleetZoneDrag? ZoneDrag { get; private set; }

    public FleetMarquee? Marquee { get; private set; }

    public bool IsAnyDragging => Drag is not null || ZoneDrag is not null || Marquee is not null;

    /// <summary>A short message about the last action; the page shows it for a few seconds.</summary>
    public string? Notice { get; private set; }

    public bool IsNoticeError { get; private set; }

    public FleetCanvasLayout Canvas { get; private set; } = FleetLayout.Canvas([]);

    public IReadOnlyDictionary<string, (int Column, int Row)> Cells { get; private set; } = new Dictionary<string, (int, int)>();

    public FleetSettings Settings => _settings.Current.Fleet;

    public bool IsRoom => Settings.Scene == FleetSettings.RoomScene;

    public bool IsLocked => Settings.IsLocked;

    public string RoomKey => Settings.Room is { } key && Assets.Find(key, FleetAsset.RoomKind) is not null ? key : FleetAssetCatalog.DefaultRoom;

    /// <summary>The room as it is shown: as large as the user made it, or larger when the machines need that.</summary>
    public FleetAsset Room { get; private set; }

    /// <summary>Machines that find no place even in the largest room. The canvas shows them.</summary>
    public int HiddenCount => IsRoom ? Snapshot.Devices.Count - Cells.Count : 0;

    public IReadOnlyDictionary<string, string>? RoomColors => Settings.RoomColors.GetValueOrDefault(RoomKey);

    /// <summary>What waits for the user, for the badge on the rail.</summary>
    public int NeedsCount => CountOf(Snapshot, _host);

    public static int CountOf(FleetSnapshot snapshot, IFleetHost host)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(host);
        return snapshot.Tasks.Count(static t => t.NeedsUser) + host.WaitingDispatches;
    }

    public int Count(FleetTaskState state) =>
        Snapshot.Tasks.Count(t => t.State == state) + (state == FleetTaskState.NeedsApproval ? _host.WaitingDispatches : 0);

    public FleetDevice? Device(string? key) => Snapshot.Devices.FirstOrDefault(d => d.Key == key);

    public FleetTask? Task(string? id) => Snapshot.Tasks.FirstOrDefault(t => t.Id == id);

    public IReadOnlyList<FleetTask> TasksOn(string key) => [.. Snapshot.Tasks.Where(t => t.HomeKey == key)];

    /// <summary>Projects of a machine that take a task right on its card.</summary>
    public static IEnumerable<FleetProject> CardProjects(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device is { IsOnline: true, IsSsh: false, Agents.Count: > 0 } ? device.Projects.Take(MaxProjectRows) : [];
    }

    public string NameOf(string key) => Settings.Devices.GetValueOrDefault(key)?.Label is { Length: > 0 } label ? label : Device(key)?.Name ?? key;

    public IReadOnlyList<FleetZoneConfig> Zones => Settings.EffectiveZones();

    public FleetZoneConfig? FindZone(string? zoneId) => Settings.FindZone(zoneId);

    public string? ZoneIdOf(string key) => Settings.ZoneIdOf(key);

    public FleetZoneConfig? ZoneConfigOf(string key) => FindZone(ZoneIdOf(key));

    public FleetZone ZoneOf(string key) => Settings.ZoneOf(key);

    public FleetZonePolicy PolicyOf(string key) => Settings.PolicyOf(key);

    public string ZoneNameOf(string? zoneId) => FleetText.ZoneName(FindZone(zoneId));

    public bool IsInCollapsedZone(string key) =>
        !IsRoom && ZoneIdOf(key) is { } zid && Canvas.FindZone(zid) is { IsCollapsed: true };

    public IReadOnlyList<FleetDevice> DevicesInZone(string zoneId) =>
        [.. Snapshot.Devices.Where(d => string.Equals(ZoneIdOf(d.Key), zoneId, StringComparison.Ordinal))];

    public IReadOnlyList<FleetTask> TasksInZone(string zoneId)
    {
        var keys = DevicesInZone(zoneId).Select(static d => d.Key).ToHashSet(StringComparer.Ordinal);
        return keys.Count == 0 ? [] : [.. Snapshot.Tasks.Where(t => keys.Contains(t.HomeKey))];
    }

    public FleetDeviceLook LookOf(string key) =>
        Settings.Devices.GetValueOrDefault(key)?.Look is { AssetId.Length: > 0 } look ? look : new FleetDeviceLook { AssetId = DefaultAsset(Device(key)) };

    public FleetAsset AssetOf(string key) => Assets.Device(LookOf(key).AssetId);

    public string? DefaultAgentOf(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var chosen = Settings.Devices.GetValueOrDefault(device.Key)?.AgentId;
        if (device.Agents.Any(a => a.Id == chosen)) return chosen;
        var zoneAgent = PolicyOf(device.Key).DefaultAgentId;
        if (zoneAgent is not null && device.Agents.Any(a => a.Id == zoneAgent)) return zoneAgent;
        return device.Agents.FirstOrDefault(a => a.Id == _settings.Current.Agents.DefaultAgentId)?.Id ?? device.Agents.FirstOrDefault()?.Id;
    }

    public FleetDrawState DrawStateOf(string key, bool dark) => new(
        dark, Device(key)?.IsOnline == true, CommandOn(key) is { Result: null } ? FleetActivity.Running : FleetTasks.ActivityOf(TasksOn(key)), IsRoom ? Room.Desk : null);

    // ---- Refreshing ----

    /// <summary>Reads the machines again at once.</summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        var next = _host.ReadFleet();
        var waiting = _host.WaitingDispatches;
        if (!next.SameAs(Snapshot))
        {
            var known = Snapshot.Tasks.Select(static t => t.Id).ToHashSet(StringComparer.Ordinal);
            _fresh.UnionWith(next.Tasks.Select(static t => t.Id).Where(id => !known.Contains(id)));
            _fresh.IntersectWith(next.Tasks.Select(static t => t.Id));
            Snapshot = next;
            Panel = Surviving(Panel);
            Relayout();
        }
        else if (waiting == _waiting && Panel is not (FleetTaskPanel or FleetDispatchPanel))
        {
            // Agents report many times a second, and mostly nothing the page shows. Questions are read by the task panel itself.
            return;
        }

        _waiting = waiting;
        Notify();
    }

    /// <summary>True once for work that came up while the page was open.</summary>
    internal bool TakeFresh(string taskId) => _fresh.Remove(taskId);

    private void OnHostChanged(object? sender, EventArgs e)
    {
        // Agents report far more often than anybody can read.
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
        {
            _ui.Post(() =>
            {
                if (!_disposed) _refresh.Start();
            });
        }
    }

    private void OnRefreshDue()
    {
        _refresh.Stop();
        Volatile.Write(ref _refreshQueued, 0);
        Refresh();
    }

    private FleetPanel? Surviving(FleetPanel? panel) => panel switch
    {
        FleetDevicePanel p when Device(p.Key) is null => null,
        FleetTaskPanel p when Task(p.TaskId) is null => Surviving(p.Back),
        FleetDispatchPanel { DeviceKey: { } key } p when Device(key) is null => Surviving(p.Back),
        FleetZonePanel p when FindZone(p.ZoneId) is null => Surviving(p.Back),
        _ => panel,
    };

    private void Relayout()
    {
        var placed = Placed();
        Canvas = FleetLayout.Canvas(placed, Settings.EffectiveZones());
        (Room, Cells) = FleetRoomPlan.Fit(placed, Assets.Room(RoomKey), Settings.RoomSize);
    }

    private List<FleetPlacedDevice> Placed() =>
        [.. Snapshot.Devices.Select(d => new FleetPlacedDevice(
            d.Key, d.IsLocal, ZoneOf(d.Key), CardHeight(d), Settings.Devices.GetValueOrDefault(d.Key), ZoneIdOf(d.Key)))];

    /// <summary>The stylesheet gives the rows the same fixed heights.</summary>
    public double CardHeight(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var tasks = TasksOn(device.Key).Count;
        var rows = Math.Min(tasks, MaxTaskRows);
        var height = (rows * (TaskRow + RowGap)) + (tasks > MaxTaskRows ? HintRow + RowGap : 0);
        if (device.IsLocal)
        {
            var sessions = Math.Min(Snapshot.Sessions.Count, MaxSessionRows);
            height += (sessions + 1) * (SessionRow + RowGap);
        }
        else if (tasks == 0)
        {
            height += HintRow + RowGap;
        }

        height += CardProjects(device).Count() * (SessionRow + RowGap);
        return CardHeader + (CardPadding * 2) + height - RowGap;
    }

    // ---- Panels ----

    public void OpenDevice(string key, FleetDeviceTab tab = FleetDeviceTab.Overview) => Show(new FleetDevicePanel(key, tab));

    public void OpenTask(string id) => Show(new FleetTaskPanel(id) { Back = Panel is FleetDevicePanel or FleetTaskListPanel ? Panel : null });

    public void OpenDispatch(string? deviceKey, string? sessionId = null, string? projectId = null, string? agentId = null) =>
        Show(new FleetDispatchPanel(deviceKey, sessionId, projectId, agentId, ShowsDevices: deviceKey is null) { Back = Panel is FleetDevicePanel ? Panel : null });

    /// <summary>The list, or the task itself when it is the only one in that state.</summary>
    public void OpenNeed(FleetTaskState state)
    {
        if (Snapshot.Tasks.Where(t => t.State == state).Take(2).ToList() is [var only])
        {
            Show(new FleetTaskPanel(only.Id));
            return;
        }

        Show(new FleetTaskListPanel());
    }

    public void OpenLibrary(string kind = FleetAsset.DeviceKind) =>
        Show(new FleetLibraryPanel(kind, kind == FleetAsset.RoomKind ? RoomKey : FleetAssetCatalog.DefaultDevice));

    public void OpenZone(string zoneId, FleetZoneTab tab = FleetZoneTab.Settings)
    {
        if (FindZone(zoneId) is not null)
        {
            Show(new FleetZonePanel(zoneId, tab) { Back = Panel is FleetZoneListPanel ? Panel : Panel is FleetZonePanel z ? z.Back : null });
        }
    }

    public void OpenZoneList() => Show(new FleetZoneListPanel());

    public void Show(FleetPanel? panel)
    {
        Panel = panel;
        Notify();
    }

    public void ClosePanel() => Show(null);

    public void ShowNotice(string? text, bool isError = false)
    {
        Notice = text;
        IsNoticeError = isError;
        Notify();
    }

    /// <summary>The machine the open panel belongs to; the page puts the panel next to it.</summary>
    public string? AnchorKey => Panel switch
    {
        FleetDevicePanel p => p.Key,
        FleetTaskPanel p => Task(p.TaskId)?.HomeKey,
        FleetDispatchPanel p => p.DeviceKey ?? DeviceKeys.Local,
        _ => null,
    };

    /// <summary>The zone the open panel belongs to; the page puts the panel beside that zone.</summary>
    public string? AnchorZoneId => Panel is FleetZonePanel p ? p.ZoneId : null;

    // ---- Layout ----

    public void SetScene(string scene) => Update(f => f.Scene = scene);

    /// <summary>The room after one step in one direction; null when it cannot get larger, or when machines need the space.</summary>
    /// <param name="columns">Steps to the lower right: 1 or -1.</param>
    /// <param name="rows">Steps to the lower left.</param>
    public FleetRoomSize? RoomAfter(int columns, int rows)
    {
        var next = new FleetRoomSize(Room.Size.Columns + (columns * FleetRoomSize.Step), Room.Size.Rows + (rows * FleetRoomSize.Step));
        if (next.Valid() != next)
        {
            return null;
        }

        // A smaller room must hold all machines that this one holds.
        return columns + rows > 0 || FleetRoomPlan.Fit(Placed(), Assets.Room(RoomKey), next).Room.Size == next ? next : null;
    }

    public void ResizeRoom(int columns, int rows)
    {
        if (IsLocked || RoomAfter(columns, rows) is not { } size)
        {
            return;
        }

        // Machines nobody has placed follow the shape of the room. Building must not move them, so they are placed where they stand.
        var next = FleetRoomPlan.Grow(Assets.Room(RoomKey), size);
        var staying = Cells.Where(c => FleetLayout.CanStandOn(next, c.Value.Column, c.Value.Row)
            && FleetLayout.ZoneAt(next, c.Value.Column, c.Value.Row) == ZoneOf(c.Key)).ToArray();
        Update(f =>
        {
            f.RoomSize = size;
            foreach (var (key, cell) in staying)
            {
                var device = f.For(key);
                (device.Column, device.Row) = cell;
            }
        });
    }

    public void SetLocked(bool locked) => Update(f => f.IsLocked = locked);

    /// <summary>Forgets where machines and unlocked zones were put. Zones and their rules stay.</summary>
    public void Tidy() => Update(f =>
    {
        foreach (var device in f.Devices.Values)
        {
            if (f.Scene == FleetSettings.RoomScene) device.Column = device.Row = null;
            else device.X = device.Y = null;
        }

        if (f.Scene != FleetSettings.RoomScene && f.Zones is { Count: > 0 })
        {
            foreach (var zone in f.Zones.Where(static z => !z.IsLocked))
            {
                zone.X = zone.Y = null;
            }
        }
    });

    public void SetZone(string key, FleetZone zone) => SetDeviceZone(key, zone switch
    {
        FleetZone.Production => FleetDeviceState.ProductionZone,
        FleetZone.Lab => FleetDeviceState.LabZone,
        _ => null,
    });

    public void SetDeviceZone(string key, string? zoneId)
    {
        var normalized = string.IsNullOrEmpty(zoneId) || FindZone(zoneId) is null ? null : zoneId;
        if (string.Equals(ZoneIdOf(key), normalized, StringComparison.Ordinal))
        {
            return;
        }

        Update(f =>
        {
            KeepOthersWhereTheyAre(f, key);
            var device = f.For(key);
            device.Zone = normalized;
            device.X = device.Y = null;
            device.Column = device.Row = null;
        });
        ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneChanged, NameOf(key), FleetText.ZoneLongRule(FindZone(normalized))));
    }

    // ---- Zone Management ----

    public FleetZoneConfig CreateZone(
        string preset,
        string? name = null,
        double? x = null,
        double? y = null,
        double? width = null,
        double? height = null,
        IReadOnlyList<string>? deviceKeys = null,
        bool openPanel = true)
    {
        var id = "zone-" + Guid.NewGuid().ToString("N")[..8];
        var existingNames = Zones.Select(FleetText.ZoneName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseName = string.IsNullOrWhiteSpace(name) ? FleetText.PresetName(preset) : name.Trim();
        var finalName = baseName;
        for (var n = 2; existingNames.Contains(finalName); n++)
        {
            finalName = $"{baseName} {n}";
        }

        var zone = FleetZoneConfig.CreatePreset(id, finalName, preset);
        if (x is { } zx && y is { } zy)
        {
            (zone.X, zone.Y) = (zx, zy);
        }

        if (width is { } zw) zone.Width = Math.Clamp(zw, FleetLayout.ZoneMinWidth, FleetLayout.ZoneMaxWidth);
        if (height is { } zh) zone.Height = Math.Clamp(zh, FleetLayout.ZoneMinHeight, FleetLayout.ZoneMaxHeight);

        Update(f =>
        {
            var list = f.EnsureMutableZones();
            list.Add(zone);
            if (deviceKeys is { Count: > 0 })
            {
                foreach (var key in deviceKeys)
                {
                    if (Device(key) is null) continue;
                    var device = f.For(key);
                    device.Zone = id;
                    device.X = device.Y = null;
                }
            }
        });

        if (openPanel)
        {
            OpenZone(id);
        }

        return zone;
    }

    public void UpdateZone(string zoneId, Action<FleetZoneConfig> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Update(f =>
        {
            var zone = f.EnsureMutableZones().FirstOrDefault(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));
            if (zone is not null)
            {
                change(zone);
                _ = FleetZoneConfig.Normalize(zone);
            }
        });
    }

    public void ApplyZonePreset(string zoneId, string preset) => UpdateZone(zoneId, z => z.ApplyPreset(preset));

    public FleetZoneConfig? DuplicateZone(string zoneId)
    {
        if (FindZone(zoneId) is not { } source)
        {
            return null;
        }

        var id = "zone-" + Guid.NewGuid().ToString("N")[..8];
        var copyName = AppLangResources.Format(AppLangResourceKind.FleetCopyName, FleetText.ZoneName(source));
        var copy = source.CloneWith(id, copyName);
        if (Canvas.FindZone(zoneId) is { } rect && source.X is not null && source.Y is not null)
        {
            copy.X = rect.Rect.X + 40;
            copy.Y = rect.Rect.Y + 40;
        }

        Update(f => f.EnsureMutableZones().Add(copy));
        OpenZone(id);
        return copy;
    }

    public void DeleteZone(string zoneId)
    {
        if (FindZone(zoneId) is null)
        {
            return;
        }

        // Preserve each member's current canvas coordinates so cards stay put instead of jumping.
        var positions = DevicesInZone(zoneId)
            .Where(d => Canvas.Cards.ContainsKey(d.Key))
            .ToDictionary(d => d.Key, d => Canvas.Cards[d.Key], StringComparer.Ordinal);
        var removedName = ZoneNameOf(zoneId);
        Update(f =>
        {
            var list = f.EnsureMutableZones();
            _ = list.RemoveAll(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));
            foreach (var (key, device) in f.Devices)
            {
                if (!string.Equals(device.Zone, zoneId, StringComparison.Ordinal)) continue;
                device.Zone = null;
                if (positions.TryGetValue(key, out var at))
                {
                    (device.X, device.Y) = (at.X, at.Y);
                }
            }
        });
        Panel = Surviving(Panel);
        ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneDeleted, removedName));
    }

    public void ResetDefaultZones()
    {
        Update(f =>
        {
            var list = f.EnsureMutableZones();
            foreach (var id in new[] { FleetDeviceState.LabZone, FleetDeviceState.ProductionZone })
            {
                var fresh = FleetZoneConfig.CreateBuiltIn(id);
                var idx = list.FindIndex(z => string.Equals(z.Id, id, StringComparison.Ordinal));
                if (idx >= 0) list[idx] = fresh;
                else list.Insert(id == FleetDeviceState.LabZone ? 0 : Math.Min(1, list.Count), fresh);
            }
        });
        ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetZoneDefaultsRestored));
    }

    public void ToggleZoneCollapsed(string zoneId) => UpdateZone(zoneId, z => z.IsCollapsed = !z.IsCollapsed);

    public void ToggleZoneHidden(string zoneId) => UpdateZone(zoneId, z => z.IsHidden = !z.IsHidden);

    public void ToggleZoneLocked(string zoneId) => UpdateZone(zoneId, z => z.IsLocked = !z.IsLocked);

    public void ReorderZone(string zoneId, int delta)
    {
        if (delta == 0) return;
        Update(f =>
        {
            var list = f.EnsureMutableZones();
            var idx = list.FindIndex(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));
            var next = idx + delta;
            if (idx < 0 || next < 0 || next >= list.Count) return;
            (list[idx], list[next]) = (list[next], list[idx]);
        });
    }

    public void TidyZone(string zoneId) => Update(f =>
    {
        var zone = f.EnsureMutableZones().FirstOrDefault(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));
        if (zone is null) return;
        zone.Height = null;
        foreach (var device in f.Devices.Values.Where(d => string.Equals(d.Zone, zoneId, StringComparison.Ordinal)))
        {
            device.X = device.Y = null;
        }
    });

    public void FitZoneSize(string zoneId) => UpdateZone(zoneId, z => z.Width = z.Height = null);

    public void MoveZone(string zoneId, double x, double y)
    {
        if (IsLocked || FindZone(zoneId) is not { IsLocked: false }) return;
        Update(f =>
        {
            KeepOtherZonesWhereTheyAre(f, zoneId);
            var zone = f.EnsureMutableZones().FirstOrDefault(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));
            if (zone is not null)
            {
                (zone.X, zone.Y) = (x, y);
            }
        });
    }

    public void ResizeZone(string zoneId, double? width, double? height)
    {
        if (IsLocked || FindZone(zoneId) is not { IsLocked: false }) return;
        Update(f =>
        {
            var zone = f.EnsureMutableZones().FirstOrDefault(z => string.Equals(z.Id, zoneId, StringComparison.Ordinal));
            if (zone is null) return;
            if ((zone.X is null || zone.Y is null) && Canvas.FindZone(zoneId) is { } current)
            {
                KeepOtherZonesWhereTheyAre(f, zoneId);
                (zone.X, zone.Y) = (current.Rect.X, current.Rect.Y);
            }

            zone.Width = width is { } w ? Math.Clamp(w, FleetLayout.ZoneMinWidth, FleetLayout.ZoneMaxWidth) : null;
            zone.Height = height is { } h ? Math.Clamp(h, FleetLayout.ZoneMinHeight, FleetLayout.ZoneMaxHeight) : null;
        });
    }

    public void BeginZoneMove(string zoneId)
    {
        if (IsLocked || FindZone(zoneId) is not { IsLocked: false } || Canvas.FindZone(zoneId) is not { } layout)
        {
            return;
        }

        ZoneDrag = new FleetZoneDrag(zoneId, FleetZoneDragKind.Move, layout.Rect, layout.Rect, []);
        Notify();
    }

    public void MoveZoneDrag(double dx, double dy)
    {
        if (ZoneDrag is not { Kind: FleetZoneDragKind.Move } drag)
        {
            return;
        }

        var candidate = drag.StartRect with { X = drag.StartRect.X + dx, Y = drag.StartRect.Y + dy };
        var (sx, sy, guides) = Canvas.SnapZone(candidate, drag.ZoneId);
        ZoneDrag = drag with { CurrentRect = candidate with { X = sx, Y = sy }, Guides = guides };
        Notify();
    }

    public void BeginZoneResize(string zoneId)
    {
        if (IsLocked || FindZone(zoneId) is not { IsLocked: false, IsCollapsed: false } || Canvas.FindZone(zoneId) is not { } layout)
        {
            return;
        }

        ZoneDrag = new FleetZoneDrag(zoneId, FleetZoneDragKind.Resize, layout.Rect, layout.Rect, []);
        Notify();
    }

    public void ResizeZoneDrag(double dw, double dh)
    {
        if (ZoneDrag is not { Kind: FleetZoneDragKind.Resize } drag)
        {
            return;
        }

        var width = Math.Clamp(drag.StartRect.Width + dw, FleetLayout.ZoneMinWidth, FleetLayout.ZoneMaxWidth);
        var height = Math.Clamp(drag.StartRect.Height + dh, FleetLayout.ZoneMinHeight, FleetLayout.ZoneMaxHeight);
        // Snap right/bottom edges gently to other zones for crisp alignment.
        List<FleetSnapGuide> guides = [];
        const double threshold = 10;
        var right = drag.StartRect.X + width;
        var bottom = drag.StartRect.Y + height;
        foreach (var other in Canvas.Zones.Where(z => !string.Equals(z.Id, drag.ZoneId, StringComparison.Ordinal)))
        {
            if (Math.Abs(other.Rect.Right - right) <= threshold)
            {
                width = Math.Clamp(other.Rect.Right - drag.StartRect.X, FleetLayout.ZoneMinWidth, FleetLayout.ZoneMaxWidth);
                guides.Add(new FleetSnapGuide(true, other.Rect.Right, Math.Min(drag.StartRect.Y, other.Rect.Y) - 16, Math.Max(bottom, other.Rect.Bottom) + 16));
                break;
            }
        }

        foreach (var other in Canvas.Zones.Where(z => !string.Equals(z.Id, drag.ZoneId, StringComparison.Ordinal)))
        {
            if (Math.Abs(other.Rect.Bottom - bottom) <= threshold)
            {
                height = Math.Clamp(other.Rect.Bottom - drag.StartRect.Y, FleetLayout.ZoneMinHeight, FleetLayout.ZoneMaxHeight);
                guides.Add(new FleetSnapGuide(false, other.Rect.Bottom, Math.Min(drag.StartRect.X, other.Rect.X) - 16, Math.Max(drag.StartRect.X + width, other.Rect.Right) + 16));
                break;
            }
        }

        ZoneDrag = drag with { CurrentRect = drag.StartRect with { Width = width, Height = height }, Guides = guides };
        Notify();
    }

    public void CommitZoneDrag()
    {
        if (ZoneDrag is not { } drag)
        {
            return;
        }

        ZoneDrag = null;
        if (drag.Kind == FleetZoneDragKind.Move)
        {
            MoveZone(drag.ZoneId, drag.CurrentRect.X, drag.CurrentRect.Y);
        }
        else
        {
            ResizeZone(drag.ZoneId, drag.CurrentRect.Width, drag.CurrentRect.Height);
        }
    }

    public void BeginMarquee(Vector2 start)
    {
        if (IsRoom || IsLocked) return;
        Marquee = new FleetMarquee(start, start);
        Notify();
    }

    public void MoveMarquee(Vector2 current)
    {
        if (Marquee is not { } m) return;
        Marquee = m with { Current = current };
        Notify();
    }

    public void CommitMarquee()
    {
        if (Marquee is not { } m) return;
        var rect = m.Rect;
        Marquee = null;
        var picked = Snapshot.Devices
            .Where(d => !IsInCollapsedZone(d.Key) && BoxOf(d.Key) is { Width: > 0 } box && rect.Intersects(box))
            .Select(static d => d.Key)
            .ToList();
        if (picked.Count == 0 && (rect.Width < 80 || rect.Height < 80))
        {
            Notify();
            return;
        }

        var width = Math.Max(FleetLayout.ZoneWidth, Math.Min(FleetLayout.ZoneMaxWidth, rect.Width + 40));
        var height = Math.Max(FleetLayout.ZoneMinHeight, Math.Min(FleetLayout.ZoneMaxHeight, rect.Height + 56));
        _ = CreateZone(
            FleetZonePreset.Standard,
            x: rect.X - 20,
            y: rect.Y - 40,
            width: width,
            height: height,
            deviceKeys: picked);
    }

    private void KeepOtherZonesWhereTheyAre(FleetSettings settings, string movingZoneId)
    {
        var list = settings.EnsureMutableZones();
        foreach (var zone in list)
        {
            if (string.Equals(zone.Id, movingZoneId, StringComparison.Ordinal)) continue;
            if ((zone.X is null || zone.Y is null) && Canvas.FindZone(zone.Id) is { } layout)
            {
                (zone.X, zone.Y) = (layout.Rect.X, layout.Rect.Y);
            }
        }
    }

    // ---- Zone Batch Operations ----

    public async Task ReconnectZoneAsync(string zoneId)
    {
        var targets = DevicesInZone(zoneId)
            .Where(static d => d.HostId is not null && d.Status == AwDeviceConnectionStatus.Offline)
            .ToList();
        if (targets.Count == 0)
        {
            ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetZoneBatchNoneOffline));
            return;
        }

        await System.Threading.Tasks.Task.WhenAll(targets.Select(d => _host.ReconnectDeviceAsync(d))).ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneBatchReconnected, targets.Count, ZoneNameOf(zoneId)));
                Refresh();
            }
        }).ConfigureAwait(false);
    }

    public void SetZoneDevicesAllowed(string zoneId, bool allowed)
    {
        var targets = DevicesInZone(zoneId).Where(static d => d.HostId is not null).ToList();
        foreach (var device in targets)
        {
            _host.SetDeviceAllowed(device, allowed);
        }

        ShowNotice(AppLangResources.Format(
            allowed ? AppLangResourceKind.FleetZoneBatchAllowed : AppLangResourceKind.FleetZoneBatchDisallowed,
            targets.Count,
            ZoneNameOf(zoneId)));
    }

    public async Task<int> DispatchToZoneAsync(string zoneId, string projectId, string? agentId, string permission, string text, bool inPlace)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0 || FindZone(zoneId) is not { } zone)
        {
            return 0;
        }

        var policy = zone.EffectivePolicy();
        if (policy.DispatchPaused)
        {
            ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetReasonZonePaused), isError: true);
            return 0;
        }

        var effectivePerm = policy.IsReadOnly ? Core.Agents.PermissionModes.Plan
            : policy.PermissionOverride is { Length: > 0 } ov ? ov
            : permission;
        var targets = DevicesInZone(zoneId)
            .Where(static d => d is { IsOnline: true, IsSsh: false, Agents.Count: > 0 })
            .ToList();
        var sent = 0;
        string? lastError = null;
        foreach (var device in targets)
        {
            var chosenAgent = agentId is { Length: > 0 } && device.Agents.Any(a => a.Id == agentId)
                ? agentId
                : DefaultAgentOf(device);
            if (chosenAgent is null) continue;
            var resolvedProject = device.Projects.FirstOrDefault(p => p.Id == projectId || p.LocalProjectId == projectId)?.Id ?? projectId;
            var isAtHome = device.Projects.Any(p => p.Id == resolvedProject);
            var dispatch = new FleetDispatch(device.Key, resolvedProject, chosenAgent, effectivePerm, text, null, inPlace && isAtHome);
            var error = await _host.DispatchAsync(dispatch, CancellationToken.None).ConfigureAwait(false);
            if (error is null) sent++;
            else lastError = error;
        }

        await _ui.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (sent > 0)
            {
                ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneBatchDispatched, sent, ZoneNameOf(zoneId)));
            }
            else
            {
                ShowNotice(lastError ?? AppLangResources.Get(AppLangResourceKind.FleetZoneBatchNoTargets), isError: true);
            }

            Refresh();
        }).ConfigureAwait(false);
        return sent;
    }

    public async Task<int> BroadcastCommandToZoneAsync(string zoneId, string command)
    {
        command = command?.Trim() ?? "";
        if (command.Length == 0 || FindZone(zoneId) is not { } zone)
        {
            return 0;
        }

        if (zone.EffectivePolicy().DispatchPaused)
        {
            ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetReasonZonePaused), isError: true);
            return 0;
        }

        var targets = DevicesInZone(zoneId)
            .Where(d => d is { IsSsh: true, IsOnline: true } && CommandOn(d.Key) is not { Result: null })
            .ToList();
        if (targets.Count == 0)
        {
            ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetZoneBatchNoSsh), isError: true);
            return 0;
        }

        ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneBatchCommandSent, targets.Count, ZoneNameOf(zoneId)));
        await System.Threading.Tasks.Task.WhenAll(targets.Select(d => RunCommandAsync(d.Key, command))).ConfigureAwait(false);
        return targets.Count;
    }

    public void BeginDeviceDrag(string key, Vector2 at)
    {
        if (!IsLocked)
        {
            Drag = new FleetDrag(key, null, at);
            Notify();
        }
    }

    /// <param name="sessionId">Null drags the "new task" row.</param>
    public void BeginWorkDrag(string? sessionId, Vector2 at)
    {
        Drag = new FleetDrag(null, sessionId, at);
        Notify();
    }

    public void BeginTaskDrag(string taskId, Vector2 at)
    {
        Drag = new FleetDrag(null, null, at, TaskId: taskId);
        Notify();
    }

    /// <summary>Why work that is already on a machine cannot be dropped on another one; null when it can.</summary>
    public string? TaskDropProblem(string taskId, string targetKey) => Task(taskId)?.State switch
    {
        _ when targetKey != DeviceKeys.Local => AppLangResources.Get(AppLangResourceKind.FleetDropFetchFirst),
        FleetTaskState.ToFetch or FleetTaskState.ToMerge => null,
        FleetTaskState.Fetching => AppLangResources.Get(AppLangResourceKind.FleetStateFetching),
        FleetTaskState.Running or FleetTaskState.NeedsApproval => AppLangResources.Get(AppLangResourceKind.FleetDropStillWorking),
        _ => AppLangResources.Get(AppLangResourceKind.FleetDropNothing),
    };

    public void MoveDrag(Vector2 at)
    {
        if (Drag is { } drag)
        {
            Drag = drag with { At = at, OverKey = drag.IsWork ? DeviceAt(at) : null };
            Notify();
        }
    }

    public void CancelDrag()
    {
        Drag = null;
        ZoneDrag = null;
        Marquee = null;
        Notify();
    }

    public void Drop()
    {
        if (Drag is not { } drag)
        {
            return;
        }

        Drag = null;
        if (drag.DeviceKey is { } key)
        {
            Place(key, drag.At);
        }
        else if (drag.OverKey is { } target)
        {
            if (drag.TaskId is { } task) DropTask(target, task);
            else DropWork(target, drag.SessionId);
        }
        else
        {
            Notify();
        }
    }

    private void DropTask(string target, string taskId)
    {
        if (Task(taskId) is not { } task || task.HomeKey == target)
        {
            // Put back where it was; fetched work already lies on this computer.
            Notify();
            return;
        }

        if (TaskDropProblem(taskId, target) is { } problem)
        {
            ShowNotice($"{task.Title}: {problem}", isError: true);
            return;
        }

        Notify();
        _ = RunAsync(() => _host.FetchWorkAsync(task));
    }

    private void DropWork(string target, string? sessionId)
    {
        if (sessionId is not null && target == DeviceKeys.Local)
        {
            // Put back where it was.
            Notify();
            return;
        }

        var fit = Fits(AgentOf(sessionId), sessionId is not null).FirstOrDefault(f => f.Key == target);
        if (fit is { CanTake: true })
        {
            Show(new FleetDispatchPanel(target, sessionId, null));
            return;
        }

        ShowNotice($"{NameOf(target)}: {ReasonText(fit?.Reason ?? FleetFitReason.Offline)}", isError: true);
    }

    /// <summary>Puts a machine down. On the canvas the point is its card's anchor, in the room any point of the floor.</summary>
    public void Place(string key, Vector2 at)
    {
        var beforeId = ZoneIdOf(key);
        string? afterId;
        if (IsRoom)
        {
            var (column, row) = FleetGrid.CellAt(at);
            if (!FleetLayout.CanStandOn(Room, column, row) || Cells.Any(c => c.Key != key && c.Value == (column, row)))
            {
                ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetCellTaken), isError: true);
                return;
            }

            var roomZone = FleetLayout.ZoneAt(Room, column, row);
            afterId = roomZone switch
            {
                FleetZone.Production => FleetDeviceState.ProductionZone,
                FleetZone.Lab => FleetDeviceState.LabZone,
                _ => beforeId is not null and not (FleetDeviceState.ProductionZone or FleetDeviceState.LabZone) ? beforeId : null,
            };
            Update(f =>
            {
                KeepOthersWhereTheyAre(f, key);
                var device = f.For(key);
                if (!string.Equals(device.Zone, afterId, StringComparison.Ordinal))
                {
                    device.X = device.Y = null;
                }

                device.Zone = afterId;
                (device.Column, device.Row) = (column, row);
            });
        }
        else
        {
            afterId = Canvas.ZoneIdAt(at.X, at.Y);
            var origin = Canvas.OriginOfZone(afterId);
            Update(f =>
            {
                KeepOthersWhereTheyAre(f, key);
                var device = f.For(key);
                if (!string.Equals(device.Zone, afterId, StringComparison.Ordinal))
                {
                    device.Column = device.Row = null;
                }

                device.Zone = afterId;
                (device.X, device.Y) = (at.X - origin.X, at.Y - origin.Y);
            });
        }

        if (!string.Equals(afterId, beforeId, StringComparison.Ordinal))
        {
            ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneChanged, NameOf(key), FleetText.ZoneLongRule(FindZone(afterId))));
        }
    }

    /// <summary>
    /// Machines nobody placed are laid out around the placed ones, so taking one away would shift the others into its gap.
    /// Writing down where they stand now keeps them still. Only the scene on screen is touched: the other one is not affected.
    /// </summary>
    private void KeepOthersWhereTheyAre(FleetSettings settings, string moving)
    {
        foreach (var device in Snapshot.Devices.Where(d => d.Key != moving))
        {
            var state = settings.For(device.Key);
            if (IsRoom)
            {
                if (state.Column is null || state.Row is null)
                {
                    if (Cells.TryGetValue(device.Key, out var cell)) (state.Column, state.Row) = cell;
                }
            }
            else if ((state.X is null || state.Y is null) && Canvas.Cards.TryGetValue(device.Key, out var card))
            {
                var origin = Canvas.OriginOfZone(ZoneIdOf(device.Key));
                (state.X, state.Y) = (card.X - origin.X, card.Y - origin.Y);
            }
        }
    }

    /// <summary>The machine under a point of the scene.</summary>
    public string? DeviceAt(Vector2 at)
    {
        if (IsRoom)
        {
            // Front to back; a machine is taller than its cell.
            return Cells.OrderByDescending(static c => c.Value.Column + c.Value.Row)
                .Where(c => BoxOf(c.Key).Contains(at.X, at.Y)).Select(static c => c.Key).FirstOrDefault();
        }

        return Snapshot.Devices.Where(d => !IsInCollapsedZone(d.Key) && BoxOf(d.Key).Contains(at.X, at.Y)).Select(static d => d.Key).LastOrDefault();
    }

    /// <summary>Current rectangle of a visible canvas zone, including live move/resize preview.</summary>
    public FleetRect ZoneRectOf(string zoneId) =>
        ZoneDrag is { } zd && string.Equals(zd.ZoneId, zoneId, StringComparison.Ordinal)
            ? zd.CurrentRect
            : Canvas.FindZone(zoneId)?.Rect ?? default;

    /// <summary>The space a machine takes in the current scene.</summary>
    public FleetRect BoxOf(string key)
    {
        if (IsRoom)
        {
            if (!Cells.TryGetValue(key, out var cell))
            {
                return default;
            }

            var asset = AssetOf(key);
            var scale = LookOf(key).Scale;
            var floor = FleetGrid.Project(cell.Column + .5, cell.Row + .5);
            var height = (asset.Height ?? 90) * scale;
            return new FleetRect(floor.X - (FleetGrid.TileX * scale), floor.Y - height, FleetGrid.TileX * 2 * scale, height + (FleetGrid.TileY * scale));
        }

        if (ZoneIdOf(key) is { } zid && Canvas.FindZone(zid) is { IsCollapsed: true })
        {
            return ZoneRectOf(zid);
        }

        if (!Canvas.Cards.TryGetValue(key, out var card) || Device(key) is not { } device)
        {
            return default;
        }

        var box = new FleetRect(card.X - (FleetLayout.CardWidth / 2), card.Y, FleetLayout.CardWidth, CardHeight(device));
        if (ZoneDrag is { Kind: FleetZoneDragKind.Move } zd && string.Equals(ZoneIdOf(key), zd.ZoneId, StringComparison.Ordinal))
        {
            box = box with { X = box.X + (zd.CurrentRect.X - zd.StartRect.X), Y = box.Y + (zd.CurrentRect.Y - zd.StartRect.Y) };
        }

        return box;
    }

    // ---- Looks ----

    public void SetLook(string key, Action<FleetDeviceLook> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var fallback = DefaultAsset(Device(key));
        Update(f =>
        {
            var device = f.For(key);
            device.Look ??= new FleetDeviceLook();
            if (device.Look.AssetId.Length == 0) device.Look.AssetId = fallback;
            change(device.Look);
        });
    }

    public void ResetLook(string key) => Update(f => f.For(key).Look = null);

    public void SetLabel(string key, string? label)
    {
        label = label?.Trim() ?? "";
        if (label.Length > MaxLabelLength) label = label[..MaxLabelLength];
        Update(f => f.For(key).Label = label.Length == 0 || label == Device(key)?.Name ? null : label);
    }

    public async Task RenameAsync(string key)
    {
        var name = await _host.AskDeviceNameAsync(NameOf(key)).ConfigureAwait(false);
        if (name is not null) await _ui.InvokeAsync(() => SetLabel(key, name)).ConfigureAwait(false);
    }

    // ---- Connections ----

    public async Task ReconnectAsync(string key)
    {
        if (Device(key) is not { } device)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _host.ReconnectDeviceAsync(device).ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            // The attempt reports nothing itself.
            if (!_disposed && Device(key) is { Status: AwDeviceConnectionStatus.Offline }) ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetConnectFailed, NameOf(key)), isError: true);
        }).ConfigureAwait(false);
    }

    public Task DisconnectAsync(string key) => Device(key) is { } device ? RunAsync(() => _host.DisconnectDeviceAsync(device)) : System.Threading.Tasks.Task.CompletedTask;

    public Task RemoveAsync(string key) => Device(key) is { } device ? RunAsync(() => _host.RemoveDeviceAsync(device, NameOf(key))) : System.Threading.Tasks.Task.CompletedTask;

    public void SetDefaultAgent(string key, string agentId) => Update(f => f.For(key).AgentId = agentId);

    public void UseRoom(string roomKey) => Update(f =>
    {
        f.Room = roomKey;
        f.Scene = FleetSettings.RoomScene;
        foreach (var device in f.Devices.Values)
        {
            // Another room has its zones and walls elsewhere.
            device.Column = device.Row = null;
        }
    });

    public void SetRoomColor(string roomKey, string slot, string? color) => Update(f =>
    {
        if (!f.RoomColors.TryGetValue(roomKey, out var colors))
        {
            f.RoomColors[roomKey] = colors = [];
        }

        if (color is null) _ = colors.Remove(slot);
        else colors[slot] = color;
    });

    /// <summary>Saves the look with the changes made for one machine as an asset of its own.</summary>
    public async Task KeepLookAsync(string key, string copyName)
    {
        var asset = AssetOf(key);
        var look = LookOf(key);
        var colors = asset.Colors.ToDictionary(
            static p => p.Key,
            p => look.Colors.TryGetValue(p.Key, out var color) ? p.Value with { Value = new FleetColor(color) } : p.Value);
        var saved = await Assets.SaveCopyAsync(asset.Renamed(copyName) with { Colors = colors }).ConfigureAwait(false);
        await _ui.InvokeAsync(() => SetLook(key, l =>
        {
            l.AssetId = saved;
            l.Colors = [];
        })).ConfigureAwait(false);
    }

    /// <summary>Picks up what an agent or an editor wrote into the folder.</summary>
    public async Task CheckAssetsAsync(CancellationToken cancellationToken)
    {
        if (await Assets.ReloadIfChangedAsync(cancellationToken).ConfigureAwait(false)) await ShowAssetsAsync().ConfigureAwait(false);
    }

    public async Task ReloadAssetsAsync()
    {
        await Assets.ReloadAsync().ConfigureAwait(false);
        await ShowAssetsAsync().ConfigureAwait(false);
    }

    private async Task ShowAssetsAsync()
    {
        await _ui.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                Relayout();
                Notify();
            }
        }).ConfigureAwait(false);
    }

    // ---- Dispatching ----

    public string? AgentOf(string? sessionId) => Snapshot.Sessions.FirstOrDefault(s => s.Id == sessionId)?.AgentId;

    /// <summary>Projects a new task on a machine can be about: its own, and those of this computer, which it gets a copy of.</summary>
    public IReadOnlyList<FleetProject> ProjectsFor(string? deviceKey)
    {
        var here = Device(DeviceKeys.Local)?.Projects ?? [];
        // What both machines have is sent from here, so that the result can be fetched and merged.
        return deviceKey is null or DeviceKeys.Local ? here : [.. here, .. (Device(deviceKey)?.Projects ?? []).Where(static p => p.LocalProjectId is null)];
    }

    /// <summary>Machines the work can go to, the suggestion first. This computer takes new tasks, but not its own sessions.</summary>
    public IReadOnlyList<FleetFit> Fits(string? agentId, bool isSession, string? localProjectId = null)
    {
        var machines = Snapshot.Devices.Where(d => !isSession || !d.IsLocal).Select(d =>
        {
            var policy = PolicyOf(d.Key);
            return new FleetMachineFacts(
                d.Key,
                d.IsOnline,
                CanRunAgents: !d.IsSsh,
                (d.IsAllowed && policy.AllowAgentDelegate) || !isSession,
                ZoneOf(d.Key),
                d.Agents.Count == 0 ? null : [.. d.Agents.Select(static a => a.Id)],
                d.Agents.Where(static a => a.QuotaLeft is not null).ToDictionary(static a => a.Id, static a => a.QuotaLeft!.Value),
                d.Cpu,
                Snapshot.Tasks.Count(t => t.DeviceKey == d.Key && t.State == FleetTaskState.Running),
                localProjectId is not null && d.Projects.Any(p => (d.IsLocal ? p.Id : p.LocalProjectId) == localProjectId),
                policy);
        });
        return FleetMatcher.Rank(machines, agentId, isSession ? DeviceKeys.Local : null);
    }

    /// <summary>The lines with something on them: work between machines, and commands on SSH hosts.</summary>
    public IReadOnlyList<(string From, string To, FleetTaskState State)> Lines() =>
        [.. FleetTasks.Lines(Snapshot.Tasks), .. _commands.Values.Where(static c => c.Result is null).Select(static c => (DeviceKeys.Local, c.DeviceKey, FleetTaskState.Running))];

    public FleetCommandRun? CommandOn(string key) => _commands.GetValueOrDefault(key);

    /// <summary>Runs a command on an SSH host; its line shows it. One at a time for each host.</summary>
    public async Task RunCommandAsync(string key, string command)
    {
        command = command?.Trim() ?? "";
        if (_disposed || command.Length == 0 || Device(key) is not { IsSsh: true } device || CommandOn(key) is { Result: null })
        {
            return;
        }

        using var stop = new CancellationTokenSource();
        var run = new FleetCommandRun(key, command, DateTimeOffset.UtcNow);
        _commandStops[key] = stop;
        _commands[key] = run;
        Notify();
        FleetCommandResult result;
        try
        {
            result = await _host.RunCommandAsync(device, command, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new FleetCommandResult(null, "", AppLangResources.Get(AppLangResourceKind.FleetCommandStopped));
        }

        await _ui.InvokeAsync(() =>
        {
            _ = _commandStops.Remove(key);
            _commands[key] = run with { Result = result };
            if (!_disposed) Notify();
        }).ConfigureAwait(false);
    }

    public void StopCommand(string key)
    {
        if (_commandStops.TryGetValue(key, out var stop)) stop.Cancel();
    }

    public static string ReasonText(FleetFitReason reason) => reason == FleetFitReason.None
        ? ""
        : AppLangResources.Get(reason switch
        {
            FleetFitReason.CannotRunAgents => AppLangResourceKind.FleetReasonNoOctopus,
            FleetFitReason.AgentMissing => AppLangResourceKind.FleetReasonAgentMissing,
            FleetFitReason.QuotaUsedUp => AppLangResourceKind.FleetReasonQuota,
            FleetFitReason.NotAllowed => AppLangResourceKind.FleetReasonNotAllowed,
            FleetFitReason.SameMachine => AppLangResourceKind.FleetReasonSameMachine,
            FleetFitReason.ZonePaused => AppLangResourceKind.FleetReasonZonePaused,
            _ => AppLangResourceKind.FleetReasonOffline,
        });

    public async Task RunAsync(Func<Task<string?>> action, string? done = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var error = await action().ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (error is not null) ShowNotice(error, isError: true);
            else if (done is not null) ShowNotice(done);
            Refresh();
        }).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.FleetChanged -= OnHostChanged;
        foreach (var stop in _commandStops.Values) stop.Cancel();
        _refresh.Stop();
        _refresh.Dispose();
        Pulse.Dispose();
    }

    private static string DefaultAsset(FleetDevice? device) => device switch
    {
        null or { IsLocal: true } => FleetAssetCatalog.DefaultDevice,
        { Kind: AwDeviceKind.Cloud } => "cloud",
        { IsSsh: true } => "rack",
        { Os: "windows" } => "tower",
        { Os: "linux" } => "rack",
        _ => "mini",
    };

    private void Update(Action<FleetSettings> change)
    {
        _settings.Update(s => change(s.Fleet));
        Relayout();
        Notify();
    }

    private void Notify()
    {
        // Pages move elements when they hear this, and what follows a saved file or an answered question may run anywhere.
        if (_ui.CheckAccess()) Changed?.Invoke(this, EventArgs.Empty);
        else _ui.Post(Notify);
    }
}
