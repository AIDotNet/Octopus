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

    public FleetZone ZoneOf(string key) => Settings.ZoneOf(key);

    public FleetDeviceLook LookOf(string key) =>
        Settings.Devices.GetValueOrDefault(key)?.Look is { AssetId.Length: > 0 } look ? look : new FleetDeviceLook { AssetId = DefaultAsset(Device(key)) };

    public FleetAsset AssetOf(string key) => Assets.Device(LookOf(key).AssetId);

    public string? DefaultAgentOf(FleetDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var chosen = Settings.Devices.GetValueOrDefault(device.Key)?.AgentId;
        return device.Agents.Any(a => a.Id == chosen) ? chosen
            : device.Agents.FirstOrDefault(a => a.Id == _settings.Current.Agents.DefaultAgentId)?.Id ?? device.Agents.FirstOrDefault()?.Id;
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
        _ => panel,
    };

    private void Relayout()
    {
        var placed = Placed();
        Canvas = FleetLayout.Canvas(placed);
        (Room, Cells) = FleetRoomPlan.Fit(placed, Assets.Room(RoomKey), Settings.RoomSize);
    }

    private List<FleetPlacedDevice> Placed() =>
        [.. Snapshot.Devices.Select(d => new FleetPlacedDevice(d.Key, d.IsLocal, ZoneOf(d.Key), CardHeight(d), Settings.Devices.GetValueOrDefault(d.Key)))];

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

    /// <summary>Forgets where machines were put. Zones stay: they are rules, not decoration.</summary>
    public void Tidy() => Update(f =>
    {
        foreach (var device in f.Devices.Values)
        {
            if (f.Scene == FleetSettings.RoomScene) device.Column = device.Row = null;
            else device.X = device.Y = null;
        }
    });

    public void SetZone(string key, FleetZone zone)
    {
        if (ZoneOf(key) == zone)
        {
            return;
        }

        Update(f =>
        {
            KeepOthersWhereTheyAre(f, key);
            var device = f.For(key);
            device.ZoneValue = zone;
            device.X = device.Y = null;
            device.Column = device.Row = null;
        });
        ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneChanged, NameOf(key), AppLangResources.Get(zone switch
        {
            FleetZone.Production => AppLangResourceKind.FleetZoneProductionRule,
            FleetZone.Lab => AppLangResourceKind.FleetZoneLabRule,
            _ => AppLangResourceKind.FleetZoneStandardRule,
        })));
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
        var before = ZoneOf(key);
        FleetZone zone;
        if (IsRoom)
        {
            var (column, row) = FleetGrid.CellAt(at);
            if (!FleetLayout.CanStandOn(Room, column, row) || Cells.Any(c => c.Key != key && c.Value == (column, row)))
            {
                ShowNotice(AppLangResources.Get(AppLangResourceKind.FleetCellTaken), isError: true);
                return;
            }

            zone = FleetLayout.ZoneAt(Room, column, row);
            Update(f =>
            {
                KeepOthersWhereTheyAre(f, key);
                var device = f.For(key);
                if (device.ZoneValue != zone)
                {
                    device.X = device.Y = null;
                }

                device.ZoneValue = zone;
                (device.Column, device.Row) = (column, row);
            });
        }
        else
        {
            zone = Canvas.ZoneAt(at.X, at.Y);
            var origin = Canvas.OriginOf(zone);
            Update(f =>
            {
                KeepOthersWhereTheyAre(f, key);
                var device = f.For(key);
                if (device.ZoneValue != zone)
                {
                    device.Column = device.Row = null;
                }

                device.ZoneValue = zone;
                (device.X, device.Y) = (at.X - origin.X, at.Y - origin.Y);
            });
        }

        if (zone != before)
        {
            ShowNotice(AppLangResources.Format(AppLangResourceKind.FleetZoneChanged, NameOf(key), AppLangResources.Get(zone switch
            {
                FleetZone.Production => AppLangResourceKind.FleetZoneProductionRule,
                FleetZone.Lab => AppLangResourceKind.FleetZoneLabRule,
                _ => AppLangResourceKind.FleetZoneStandardRule,
            })));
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
                var origin = Canvas.OriginOf(ZoneOf(device.Key));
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

        return Snapshot.Devices.Where(d => BoxOf(d.Key).Contains(at.X, at.Y)).Select(static d => d.Key).LastOrDefault();
    }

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

        return Canvas.Cards.TryGetValue(key, out var card) && Device(key) is { } device
            ? new FleetRect(card.X - (FleetLayout.CardWidth / 2), card.Y, FleetLayout.CardWidth, CardHeight(device))
            : default;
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
        var machines = Snapshot.Devices.Where(d => !isSession || !d.IsLocal).Select(d => new FleetMachineFacts(
            d.Key,
            d.IsOnline,
            CanRunAgents: !d.IsSsh,
            d.IsAllowed || !isSession,
            ZoneOf(d.Key),
            d.Agents.Count == 0 ? null : [.. d.Agents.Select(static a => a.Id)],
            d.Agents.Where(static a => a.QuotaLeft is not null).ToDictionary(static a => a.Id, static a => a.QuotaLeft!.Value),
            d.Cpu,
            Snapshot.Tasks.Count(t => t.DeviceKey == d.Key && t.State == FleetTaskState.Running),
            localProjectId is not null && d.Projects.Any(p => (d.IsLocal ? p.Id : p.LocalProjectId) == localProjectId)));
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
