using System.Numerics;
using System.Runtime.InteropServices;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;

namespace Octopus.App.Fleet;

/// <summary>
/// Paints what lies behind the cards and nameplates: the dots, zones and lines of the canvas, or the room. It stands still; what
/// moves is a small element of <see cref="AwFleetMotionView"/>, so that a moving dot does not repaint the whole view.
/// </summary>
internal sealed class AwFleetSceneSurface : Component
{
    private const float DotStep = 24;
    private const float OfflineOpacity = .42f;

    private static readonly Color HazardDark = Color.FromRgba(0x14, 0x17, 0x1a, 0xff);
    private static readonly Color HazardYellow = Color.FromRgba(0xff, 0xb9, 0x0f, 0xff);
    private static readonly Color ParcelLight = Color.FromRgba(0xd9, 0xa8, 0x5f, 0xff);
    private static readonly Color ParcelMiddle = Color.FromRgba(0xc0, 0x8c, 0x47, 0xff);
    private static readonly Color ParcelDark = Color.FromRgba(0x9c, 0x6d, 0x33, 0xff);

    private readonly Ref<Element> _surface = new();
    private readonly List<Point> _dots = [];
    private FleetRoomImage? _room;
    private object?[] _canvasContent = [];
    private DisplayList? _canvas;
    private FleetCamera? _followed;
    private string _themeVersion = ThemeOf();
    private int _version;

    public FleetWorkbenchState? State { get; set; }

    public FleetCamera? Camera { get; set; }

    public FleetGlide? Glide { get; set; }

    /// <summary>Changes with the state.</summary>
    public int Revision { get; set; }

    /// <summary>Gets what moves in the room, together with every new picture of it.</summary>
    public FleetAmbience? Ambience { get; set; }

    public Action<Rect, float>? OnSized { get; set; }

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetSceneSurface)other;
        return ReferenceEquals(State, next.State) && ReferenceEquals(Camera, next.Camera) && Revision == next.Revision && _themeVersion == ThemeOf();
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetSceneSurface)other;
        (State, Camera, Glide, Revision, Ambience, OnSized) = (next.State, next.Camera, next.Glide, next.Revision, next.Ambience, next.OnSized);
        _themeVersion = ThemeOf();
        _version++;
        Follow(Camera);
    }

    protected override void OnMount()
    {
        Follow(Camera);
        Glide?.Moved += Repaint;
    }

    protected override void OnUnmount()
    {
        Follow(null);
        Glide?.Moved -= Repaint;
        _room?.Dispose();
        _room = null;
    }

    private void Follow(FleetCamera? camera)
    {
        _followed?.Moved -= Repaint;
        _followed = camera;
        _followed?.Moved += Repaint;
    }

    private void Repaint() => (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();

    private static bool IsDark => ArcThemeManager.Appearance == ArcAppearance.Dark;

    /// <summary>Everything outside the state that changes colors or texts.</summary>
    public static string ThemeOf()
    {
        var tokens = ArcThemeManager.PeekTokens();
        return $"{IsDark}|{ArcThemeManager.MotionLevel}|{tokens.Border}|{tokens.BorderStrong}|{tokens.Warning}|{tokens.Danger}|{tokens.Success}|{AppLangResources.CurrentLanguage}";
    }

    protected override Node Build() => new DrawingSurface(Paint)
    {
        Ref = _surface,
        PaintVersion = _version,
        OnContentBoxChanged = OnSized,
        Style = "position:absolute;left:0;top:0;width:100%;height:100%;pointer-events:none;",
    };

    public static Color ColorOf(FleetTaskState state, ArcDesignTokens tokens) => state switch
    {
        FleetTaskState.NeedsApproval => tokens.Warning,
        FleetTaskState.Failed => tokens.Danger,
        FleetTaskState.Running or FleetTaskState.Fetching => IsDark ? Color.FromRgba(0x55, 0xad, 0xff, 0xff) : Color.FromRgba(0x1f, 0x7d, 0xcf, 0xff),
        _ => tokens.Success,
    };

    private void Paint(DrawingSurfacePaintContext context)
    {
        if (State is not { } state || Camera is not { } camera)
        {
            return;
        }

        var (dc, box, viewport) = (context.DrawingContext, context.ContentBox, camera.Viewport);
        var tokens = ArcThemeManager.PeekTokens();
        dc.Save();
        dc.ClipRect(box);
        if (state.IsRoom)
        {
            PaintRoom(context, state, viewport, tokens);
        }
        else
        {
            // The canvas needs no picture of the room, which is the largest thing the page keeps.
            _room?.Dispose();
            _room = null;

            PaintDots(dc, box, viewport, tokens.Border);
            Look(dc, box, viewport);
            dc.DrawDisplayList(CanvasOf(state, tokens));
        }

        dc.Restore();
    }

    private static void Look(DrawingContext dc, Rect box, FleetViewport viewport) =>
        dc.Transform(Matrix3x2.CreateScale((float)viewport.Zoom) * Matrix3x2.CreateTranslation(box.Left + (float)viewport.X, box.Top + (float)viewport.Y));

    private void PaintDots(DrawingContext dc, Rect box, FleetViewport viewport, Color color)
    {
        var step = DotStep * (float)viewport.Zoom;
        // Zoomed out, every second dot is enough.
        while (step < 16) step *= 2;
        float left = Mod((float)viewport.X, step), top = Mod((float)viewport.Y, step);
        _dots.Clear();
        for (var y = top; y < box.Height; y += step)
        {
            for (var x = left; x < box.Width; x += step)
            {
                _dots.Add(new Point(box.Left + x, box.Top + y));
            }
        }

        dc.FillCircles(CollectionsMarshal.AsSpan(_dots), .9f, color);

        static float Mod(float value, float by) => ((value % by) + by) % by;
    }

    // ---- Canvas ----

    private DisplayList CanvasOf(FleetWorkbenchState state, ArcDesignTokens tokens)
    {
        object?[] content =
        [
            state.Snapshot,
            string.Join(';', state.Lines()),
            state.Canvas,
            state.Drag is { DeviceKey: not null } ? state.Drag : null,
            state.ZoneDrag,
            state.Marquee,
            state.AnchorZoneId,
            Revision,
            _themeVersion,
            Glide?.Version,
        ];
        if (_canvas is null || !content.SequenceEqual(_canvasContent))
        {
            using var dc = new DrawingContext();
            PaintCanvas(dc, state, tokens, Glide);
            (_canvas, _canvasContent) = (dc.Finish(), content);
        }

        return _canvas;
    }

    // Straight strokes with round ends and circles are drawn by the graphics card alone. Paths are not: they are filled on the
    // processor, and one as wide as the view does not even stay cached. Hence the dashes made by hand.
    private static void PaintCanvas(DrawingContext dc, FleetWorkbenchState state, ArcDesignTokens tokens, FleetGlide? glide)
    {
        var overZoneId = state.Drag is { DeviceKey: not null } drag ? state.Canvas.ZoneIdAt(drag.At.X, drag.At.Y) : null;
        var blue = ColorOf(FleetTaskState.Running, tokens);

        foreach (var cz in state.Canvas.Zones)
        {
            var cfg = state.FindZone(cz.Id);
            var rect = state.ZoneRectOf(cz.Id);
            var isTarget = string.Equals(overZoneId, cz.Id, StringComparison.Ordinal);
            var isSelected = string.Equals(state.AnchorZoneId, cz.Id, StringComparison.Ordinal)
                || string.Equals(state.ZoneDrag?.ZoneId, cz.Id, StringComparison.Ordinal);
            var border = cfg?.Border ?? FleetZoneBorder.Solid;
            Color? accent = cfg?.Color is { Length: > 0 } hex ? FleetPainter.ToColor(FleetRgba.Parse(hex)) : null;

            PaintZone(rect, isTarget, isSelected, border == FleetZoneBorder.Dashed, accent, cz.IsCollapsed);

            if (border == FleetZoneBorder.Hazard)
            {
                dc.Save();
                var badgeY = cz.IsCollapsed ? (float)rect.Y + 15.5f : (float)rect.Y + 14;
                var badge = new Rect((float)rect.X + 14, badgeY, 26, 15);
                dc.ClipRoundRect(new RoundRect(badge, 3));
                dc.FillRect(badge, HazardDark);
                for (var x = badge.Left - 12; x < badge.Right; x += 13)
                {
                    dc.FillPath(Polygon([new(x, badge.Bottom), new(x + 12, badge.Top), new(x + 18.5f, badge.Top), new(x + 6.5f, badge.Bottom)]), HazardYellow);
                }

                dc.Restore();
            }
        }

        if (state.ZoneDrag is { Guides.Count: > 0 } zdrag)
        {
            var guideColor = blue.WithAlpha(.8f);
            foreach (var guide in zdrag.Guides)
            {
                var p1 = guide.IsVertical ? new Vector2((float)guide.Position, (float)guide.From) : new Vector2((float)guide.From, (float)guide.Position);
                var p2 = guide.IsVertical ? new Vector2((float)guide.Position, (float)guide.To) : new Vector2((float)guide.To, (float)guide.Position);
                PaintLine(dc, [p1, p2], guideColor, 1.25f);
            }
        }

        var lines = state.Lines();
        foreach (var (device, isBusy) in Idle(state, lines))
        {
            if (!isBusy) PaintLink(dc, FleetWire.Between(BoxOf(state, DeviceKeys.Local, glide), BoxOf(state, device.Key, glide)), device, tokens.BorderStrong);
        }

        foreach (var (wire, status) in Wires(state, lines, glide))
        {
            var color = ColorOf(status, tokens);
            PaintLine(dc, wire.Points, color, 1.75f);
            PaintMark(dc, wire, status, color, isRoom: false);
        }

        if (state.Marquee is { } marquee)
        {
            var r = marquee.Rect;
            if (r.Width >= 2 || r.Height >= 2)
            {
                var mbox = new Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                var mshape = new RoundRect(mbox, 6);
                dc.FillRoundRect(mshape, blue.WithAlpha(.10f));
                dc.StrokeRoundRect(mshape, blue.WithAlpha(.85f), new Stroke(1.25f));
            }
        }

        void PaintZone(FleetRect zone, bool isTarget, bool isSelected, bool isDashed, Color? accent, bool isCollapsed)
        {
            var box = new Rect((float)zone.X, (float)zone.Y, (float)zone.Width, (float)zone.Height);
            var shape = new RoundRect(box, 8);
            if (isTarget)
            {
                dc.FillRoundRect(shape, blue.WithAlpha(.09f));
            }
            else if (accent is { } c)
            {
                dc.FillRoundRect(shape, c.WithAlpha(isSelected ? .10f : isCollapsed ? .08f : .045f));
            }
            else if (isCollapsed || isSelected)
            {
                dc.FillRoundRect(shape, tokens.BorderStrong.WithAlpha(isSelected ? .12f : .08f));
            }

            var strokeColor = isTarget ? blue
                : isSelected ? accent ?? blue
                : accent is { } ac ? ac.WithAlpha(.72f)
                : tokens.BorderStrong;
            if (isTarget || isSelected || !isDashed)
            {
                dc.StrokeRoundRect(shape, strokeColor, new Stroke(isTarget || isSelected ? 1.5f : 1));
                return;
            }

            var dashes = new List<Rect>();
            for (var x = box.Left + 6; x < box.Right - 9; x += 11)
            {
                dashes.Add(new Rect(x, box.Top - .5f, 6, 1));
                dashes.Add(new Rect(x, box.Bottom - .5f, 6, 1));
            }

            for (var y = box.Top + 6; y < box.Bottom - 9; y += 11)
            {
                dashes.Add(new Rect(box.Left - .5f, y, 1, 6));
                dashes.Add(new Rect(box.Right - .5f, y, 1, 6));
            }

            dc.FillRects(CollectionsMarshal.AsSpan(dashes), strokeColor);
        }
    }

    /// <summary>The lines with work on them; in the room they follow the floor.</summary>
    public static IEnumerable<(FleetWire Wire, FleetTaskState State)> Wires(FleetWorkbenchState state, IReadOnlyList<(string From, string To, FleetTaskState State)>? lines = null, FleetGlide? glide = null)
    {
        foreach (var (from, to, status) in lines ?? state.Lines())
        {
            if (state.IsRoom)
            {
                if (state.Cells.TryGetValue(from, out var start) && state.Cells.TryGetValue(to, out var end)) yield return (FleetWire.OnFloor(start, end), status);
            }
            else if (state.Device(from) is not null && state.Device(to) is not null)
            {
                yield return (FleetWire.Between(BoxOf(state, from, glide), BoxOf(state, to, glide)), status);
            }
        }
    }

    private static FleetRect BoxOf(FleetWorkbenchState state, string key, FleetGlide? glide)
    {
        var box = state.BoxOf(key);
        if (glide?.Of(key) is { } away) box = box with { X = box.X + away.X, Y = box.Y + away.Y };
        // The line follows a card while it is dragged.
        return state.Drag is { DeviceKey: { } dragged } drag && dragged == key
            ? box with { X = drag.At.X - (box.Width / 2), Y = drag.At.Y }
            : box;
    }

    private static IEnumerable<(FleetDevice Device, bool IsBusy)> Idle(FleetWorkbenchState state, IReadOnlyList<(string From, string To, FleetTaskState State)> lines) =>
        state.Device(DeviceKeys.Local) is null
            ? []
            : state.Snapshot.Devices.Where(static d => !d.IsLocal)
                .Select(d => (d, lines.Any(l => (l.From, l.To) == (DeviceKeys.Local, d.Key) || (l.To, l.From) == (DeviceKeys.Local, d.Key))));

    private static void PaintLink(DrawingContext dc, FleetWire wire, FleetDevice device, Color color)
    {
        if (device.IsSsh)
        {
            var dots = new List<Point>();
            for (var at = 0f; at < wire.Length; at += 5) dots.Add(ToPoint(wire.At(at / wire.Length).Point));
            dc.FillCircles(CollectionsMarshal.AsSpan(dots), .8f, color);
        }
        else if (device.IsOnline)
        {
            PaintLine(dc, wire.Points, color, 1.25f);
        }
        else
        {
            for (var at = 0f; at + 4 < wire.Length; at += 10)
            {
                dc.DrawLine(ToPoint(wire.At(at / wire.Length).Point), ToPoint(wire.At((at + 4) / wire.Length).Point), color.WithAlpha(.55f), new Stroke(1.25f, StrokeCap.Round));
            }
        }
    }

    private static void PaintLine(DrawingContext dc, IReadOnlyList<Vector2> points, Color color, float width) =>
        dc.StrokePath(Polyline(points), color, new Stroke(width, StrokeCap.Round, StrokeJoin.Round));

    /// <summary>What the line says besides its color, so that it can be told apart without seeing colors. What moves is not painted here.</summary>
    private static void PaintMark(DrawingContext dc, FleetWire wire, FleetTaskState state, Color color, bool isRoom)
    {
        switch (state)
        {
            case FleetTaskState.Running or FleetTaskState.Fetching:
                break;
            case FleetTaskState.NeedsApproval:
            case FleetTaskState.Failed:
                var (at, direction) = wire.At(state == FleetTaskState.Failed ? .72 : .3);
                var across = new Vector2(-direction.Y, direction.X);
                var stroke = new Stroke(3, StrokeCap.Round);
                if (state == FleetTaskState.NeedsApproval)
                {
                    foreach (var side in (ReadOnlySpan<float>)[-3.5f, 3.5f])
                    {
                        var middle = at + (direction * side);
                        dc.DrawLine(ToPoint(middle - (across * 8)), ToPoint(middle + (across * 8)), color, stroke);
                    }

                    break;
                }

                dc.DrawLine(new Point(at.X - 7, at.Y - 7), new Point(at.X + 7, at.Y + 7), color, stroke);
                dc.DrawLine(new Point(at.X + 7, at.Y - 7), new Point(at.X - 7, at.Y + 7), color, stroke);
                break;
            default:
                var (parcel, _) = wire.At(.22);
                if (isRoom) PaintParcel(dc, parcel);
                else dc.FillRoundRect(new RoundRect(new Rect(parcel.X - 6, parcel.Y - 6, 12, 12), 2.5f), color);
                break;
        }
    }

    public static void PaintParcel(DrawingContext dc, Vector2 at)
    {
        const float w = 13, h = 6.5f, up = 14;
        dc.FillPath(Polygon([new(at.X - w, at.Y - up), new(at.X, at.Y + h - up), new(at.X, at.Y + h), new(at.X - w, at.Y)]), ParcelMiddle);
        dc.FillPath(Polygon([new(at.X, at.Y + h - up), new(at.X + w, at.Y - up), new(at.X + w, at.Y), new(at.X, at.Y + h)]), ParcelDark);
        dc.FillPath(Polygon([new(at.X - w, at.Y - up), new(at.X, at.Y - h - up), new(at.X + w, at.Y - up), new(at.X, at.Y + h - up)]), ParcelLight);
    }

    // ---- Room ----

    private void PaintRoom(DrawingSurfacePaintContext context, FleetWorkbenchState state, FleetViewport viewport, ArcDesignTokens tokens)
    {
        var (dc, box, text) = (context.DrawingContext, context.ContentBox, context.TextEngine);
        var outside = FleetPainter.ToColor(FleetRgba.Parse(state.Room.Outside!.For(IsDark)));
        var dragged = state.Drag?.DeviceKey;
        // A machine that glides to its cell is not in the picture yet either.
        var without = dragged ?? state.Cells.Keys.FirstOrDefault(k => Glide?.Has(k) == true);
        _room ??= new FleetRoomImage(state.Ui, OnRoomPainted);
        _room.Update(
            ContentOf(state), without, BoundsOf(state), viewport, box.Size, context.Scale, outside,
            () => FleetMotionPolicy.IsFull ? PartsOf(state, without) : [],
            (picture, parts, dark) => PaintRoom(picture, state, tokens, text, without, parts, dark));
        dc.FillRect(box, outside);
        _room.Draw(dc, box, viewport);
        Look(dc, box, viewport);
        if (_room.HasFailed)
        {
            PaintRoom(dc, state, tokens, text, without, []);
        }

        if (dragged is not null) PaintTargetCell(dc, state, tokens);

        // Also after it was put down, until there is a picture with it in its new place.
        if ((without ?? _room.Without) is { } key && state.Cells.TryGetValue(key, out var cell))
        {
            if (dragged is not null) PaintMachine(dc, state, key, state.Drag!.At - new Vector2(0, FleetGrid.TileY), .8f);
            else PaintMachine(dc, state, key, FleetGrid.Project(cell.Column, cell.Row) + (Glide?.Of(key) ?? default), 1);
        }
    }

    private void OnRoomPainted()
    {
        Repaint();
        Ambience?.Show(_room?.Sprites ?? []);
    }

    /// <summary>The lights, screens and floating parts of the machines, as far as they can move without covering what is in front of them.</summary>
    private static List<FleetRoomPart> PartsOf(FleetWorkbenchState state, string? without)
    {
        var parts = new List<FleetRoomPart>();
        var machines = state.Cells.Where(c => c.Key != without && state.Device(c.Key) is { IsOnline: true }).Select(c =>
        {
            var scale = (float)state.LookOf(c.Key).Scale;
            var picture = FleetPainter.Device(state.AssetOf(c.Key), state.LookOf(c.Key), state.DrawStateOf(c.Key, IsDark));
            return (c.Key, Depth: (double)(c.Value.Column + c.Value.Row), Corner: FleetGrid.Project(c.Value.Column, c.Value.Row), Scale: scale, Picture: picture);
        }).ToList();
        // Close enough for the ones that are not connected: they have the same shape.
        var objects = state.Cells.Where(c => c.Key != without).Select(c => (Depth: (double)(c.Value.Column + c.Value.Row), Box: Around(state, c.Key)))
            .Concat(FleetPainter.Room(state.Room, state.RoomColors, IsDark).Props.Select(static p => (p.Depth, Box: InScene(p.Picture.Min, p.Picture.Max, default, 1)))).ToList();
        foreach (var machine in machines)
        {
            // By name, so that a machine keeps its rhythm.
            var ahead = machine.Key.Sum(static c => c) % 20 * FleetTimeline.StepSeconds;
            foreach (var part in machine.Picture.Parts)
            {
                var box = InScene(part.Min, part.Max, machine.Corner, machine.Scale);
                Action<DrawingContext>? draw = null;
                if (part.Motion == FleetMotion.Float)
                {
                    if (objects.Any(o => o.Depth > machine.Depth && Overlap(o.Box, box))) continue;
                    draw = dc => InPlace(dc, machine.Corner, machine.Scale, () => machine.Picture.DrawFloating(dc));
                }

                parts.Add(new FleetRoomPart($"{machine.Key}|{part.Motion}{part.Order}", machine.Key, part.Motion, part.Order, ahead, box, draw));
            }
        }

        // The patch of the first missing line of a screen lies on top of the others, and what floats above all.
        return [.. parts.OrderBy(static p => p.Motion == FleetMotion.Float).ThenByDescending(static p => p.Order)];
    }

    private static FleetRect InScene(Vector2 min, Vector2 max, Vector2 corner, float scale)
    {
        var foot = new Vector2(0, FleetGrid.TileY);
        var (from, to) = (corner + foot + ((min - foot) * scale), corner + foot + ((max - foot) * scale));
        return new FleetRect(from.X - 1, from.Y - 1, to.X - from.X + 2, to.Y - from.Y + 2);
    }

    private static FleetRect Around(FleetWorkbenchState state, string key)
    {
        var (cell, look) = (state.Cells[key], state.LookOf(key));
        var picture = FleetPainter.Device(state.AssetOf(key), look, state.DrawStateOf(key, IsDark));
        return InScene(picture.Min, picture.Max, FleetGrid.Project(cell.Column, cell.Row), (float)look.Scale);
    }

    private static bool Overlap(FleetRect a, FleetRect b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    private static void InPlace(DrawingContext dc, Vector2 corner, float scale, Action draw)
    {
        var foot = new Vector2(0, FleetGrid.TileY);
        dc.Save();
        // Machines grow from the middle of their cell.
        dc.Transform(Matrix3x2.CreateTranslation(-foot) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(corner + foot));
        draw();
        dc.Restore();
    }

    private object?[] ContentOf(FleetWorkbenchState state)
    {
        var machines = string.Join(';', state.Cells.Select(c =>
            $"{c.Key}@{c.Value.Column},{c.Value.Row}:{state.LookOf(c.Key).Scale}:{FleetPainter.KeyOf(state.LookOf(c.Key), state.DrawStateOf(c.Key, IsDark))}"));
        var lines = string.Join(';', state.Lines());
        var target = state.Drag is { DeviceKey: null } ? state.Drag.OverKey : state.Drag is null ? state.AnchorKey : null;
        return [state.Room, FleetPainter.Signature(state.RoomColors), machines, lines, target, _themeVersion, .. state.Cells.Keys.Select(state.AssetOf)];
    }

    private static FleetRect BoundsOf(FleetWorkbenchState state)
    {
        var floor = FleetPainter.Room(state.Room, state.RoomColors, IsDark).Floor;
        var (min, max) = (floor.Min, floor.Max);
        var foot = new Vector2(0, FleetGrid.TileY);
        foreach (var (key, cell) in state.Cells)
        {
            var look = state.LookOf(key);
            var machine = FleetPainter.Device(state.AssetOf(key), look, state.DrawStateOf(key, IsDark));
            var corner = FleetGrid.Project(cell.Column, cell.Row) + foot;
            min = Vector2.Min(min, corner + ((machine.Min - foot) * (float)look.Scale));
            max = Vector2.Max(max, corner + ((machine.Max - foot) * (float)look.Scale));
        }

        // The border of the production zone is wider than the floor.
        const double edge = 6;
        return new FleetRect(min.X - edge, min.Y - edge, max.X - min.X + (edge * 2), max.Y - min.Y + (edge * 2));
    }

    /// <param name="dark">Only the surroundings of this light are painted, and it is out.</param>
    private static void PaintRoom(
        DrawingContext dc, FleetWorkbenchState state, ArcDesignTokens tokens, TextEngine text, string? without, IReadOnlyList<FleetRoomPart> parts, FleetRoomPart? dark = null)
    {
        var floating = parts.Where(static p => p.Draw is not null).Select(static p => p.Key).ToHashSet();
        var room = state.Room;
        var picture = FleetPainter.Room(room, state.RoomColors, IsDark);
        picture.Floor.Draw(dc);
        var labZone = state.FindZone(FleetDeviceState.LabZone);
        var prodZone = state.FindZone(FleetDeviceState.ProductionZone);
        PaintFloorZone(dc, text, room.Zones!.Lab, FleetText.ZoneName(labZone), null, isHazard: false);
        PaintFloorZone(dc, text, room.Zones.Prod, FleetText.ZoneName(prodZone), prodZone is not null ? FleetText.ZoneShortRule(prodZone) : AppLangResources.Get(AppLangResourceKind.FleetZoneProductionShort), isHazard: true);
        if (without is null) PaintTargetCell(dc, state, tokens);

        var cable = FleetPainter.ToColor(FleetRgba.Parse((room.Cable ?? new FleetColor("#6d4c35")).For(IsDark)));
        if (state.Cells.TryGetValue(DeviceKeys.Local, out var home))
        {
            foreach (var cell in state.Cells.Where(static c => c.Key != DeviceKeys.Local).Select(static c => c.Value))
            {
                PaintLine(dc, FleetWire.OnFloor(home, cell).Points, cable, 4);
            }
        }

        var wires = Wires(state).ToList();
        foreach (var (wire, status) in wires)
        {
            PaintLine(dc, wire.Points, ColorOf(status, tokens), 2);
        }

        var objects = state.Cells.Select(c => (Depth: (double)(c.Value.Column + c.Value.Row), Key: (string?)c.Key, Prop: (FleetPicture?)null))
            .Concat(picture.Props.Select(static p => (p.Depth, (string?)null, (FleetPicture?)p.Picture)))
            .OrderBy(static o => o.Depth);
        foreach (var (_, key, prop) in objects)
        {
            if (key is null)
            {
                if (dark is null || Overlap(InScene(prop!.Min, prop.Max, default, 1), dark.Bounds)) prop!.Draw(dc);
            }
            else if (key != without && (dark is null || Overlap(Around(state, key), dark.Bounds)))
            {
                var corner = FleetGrid.Project(state.Cells[key].Column, state.Cells[key].Row);
                PaintMachine(dc, state, key, corner, 1, !floating.Contains($"{key}|{FleetMotion.Float}0"), dark?.Machine == key ? (dark.Motion, dark.Order) : null);
            }
        }

        foreach (var (wire, status) in wires)
        {
            PaintMark(dc, wire, status, ColorOf(status, tokens), isRoom: true);
        }
    }

    private static void PaintMachine(
        DrawingContext dc, FleetWorkbenchState state, string key, Vector2 corner, float opacity, bool hasFloating = true, (FleetMotion Motion, int Order)? dark = null)
    {
        var look = state.LookOf(key);
        var draw = state.DrawStateOf(key, IsDark);
        if (!draw.Online) opacity *= OfflineOpacity;
        InPlace(dc, corner, (float)look.Scale, () =>
        {
            if (opacity < 1) dc.PushLayer(new LayerOptions(opacity));
            FleetPainter.Device(state.AssetOf(key), look, draw).DrawBase(dc, hasFloating, dark);
            if (opacity < 1) dc.PopLayer();
        });
    }

    private static void PaintTargetCell(DrawingContext dc, FleetWorkbenchState state, ArcDesignTokens tokens)
    {
        var (cell, isFine) = state.Drag switch
        {
            { DeviceKey: { } key } drag => (FleetGrid.CellAt(drag.At), IsFree(FleetGrid.CellAt(drag.At), key)),
            { OverKey: { } over } when state.Cells.TryGetValue(over, out var at) => (at, true),
            null when state.AnchorKey is { } anchor && state.Cells.TryGetValue(anchor, out var at) => (at, true),
            _ => ((-1, -1), false),
        };
        if (!state.Room.Size.Contains(cell.Item1, cell.Item2))
        {
            return;
        }

        var color = isFine ? ColorOf(FleetTaskState.Running, tokens) : tokens.Danger;
        var outline = Polygon([.. FleetGrid.Cells(cell.Item1, cell.Item2, cell.Item1 + 1, cell.Item2 + 1).Select(ToPoint)]);
        dc.FillPath(outline, color.WithAlpha(.22f));
        dc.StrokePath(outline, color, new Stroke(2));

        bool IsFree((int Column, int Row) at, string key) =>
            FleetLayout.CanStandOn(state.Room, at.Column, at.Row) && !state.Cells.Any(c => c.Key != key && c.Value == at);
    }

    private static void PaintFloorZone(DrawingContext dc, TextEngine text, int[] zone, string name, string? rule, bool isHazard)
    {
        var outline = Polygon([.. FleetGrid.Cells(zone[0], zone[1], zone[2], zone[3]).Select(ToPoint)]);
        if (isHazard)
        {
            dc.FillPath(outline, HazardYellow.WithAlpha(.09f));
            dc.StrokePath(outline, HazardDark, new Stroke(8, join: StrokeJoin.Round));
            dc.StrokePath(outline, HazardYellow, new Stroke(8, join: StrokeJoin.Bevel, dashes: [9, 9]));
        }
        else
        {
            dc.StrokePath(outline, FloorInk.WithAlpha(.85f), new Stroke(2.5f, dashes: [5, 5]));
        }

        // Written on the floor along the front edge of the zone.
        dc.Save();
        var origin = FleetGrid.Project(zone[0] + .16, zone[3] - .46);
        dc.Transform(new Matrix3x2(.894f, .447f, -.894f, .447f, origin.X, origin.Y));
        var title = Write(name, 19, FontWeight.Bold);
        title.Paint(dc, new Point(0, 0));
        if (rule is { Length: > 0 })
        {
            // The rule is also in the panel of every machine in the zone; in a small zone it would run over the edge.
            var note = Write(rule, 13, FontWeight.Normal);
            var room = (FleetGrid.Project(zone[2], 0) - FleetGrid.Project(zone[0] + .3, 0)).Length();
            if (title.Width + 9 + note.Width <= room) note.Paint(dc, new Point(title.Width + 9, 5));
        }

        dc.Restore();

        TextLayout Write(string content, float size, FontWeight weight) => text.CreateLayout(content, new ParagraphStyle
        {
            TextStyle = new TextStyle { FontSize = size, FontWeight = weight, Color = FloorInk },
            MaxLines = 1,
        });
    }

    private static Color FloorInk => IsDark ? Color.FromRgba(0xff, 0xff, 0xff, 0xe0) : Color.FromRgba(0x2b, 0x22, 0x1a, 0xd8);

    private static Point ToPoint(Vector2 v) => new(v.X, v.Y);

    private static VectorPath Polyline(IReadOnlyList<Vector2> points)
    {
        var path = new PathBuilder().MoveTo(points[0].X, points[0].Y);
        for (var i = 1; i < points.Count; i++)
        {
            path.LineTo(points[i].X, points[i].Y);
        }

        return path.ToPath();
    }

    private static VectorPath Polygon(ReadOnlySpan<Point> points) => new PathBuilder().AddPolyline(points).Close().ToPath();
}
