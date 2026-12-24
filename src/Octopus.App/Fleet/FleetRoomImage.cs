using AwAUI;
using AwAUI.Graphics;
using Octopus.App.Common.Abstractions;
using Octopus.App.Services;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

/// <summary>A part of the room that moves by itself, before it is painted.</summary>
/// <param name="Bounds">In the scene.</param>
/// <param name="Draw">Draws a floating part alone. Null for lights: they are cut out of a room in which this one is out.</param>
internal sealed record FleetRoomPart(string Key, string Machine, FleetMotion Motion, int Order, double Ahead, FleetRect Bounds, Action<DrawingContext>? Draw = null);

/// <summary>The same, painted: a piece of <paramref name="Sheet"/>.</summary>
/// <param name="Place">In the scene; exactly on the pixels of the room's picture.</param>
internal sealed record FleetRoomSprite(FleetRoomPart Part, Bitmap Sheet, Rect Source, FleetRect Place, int Version);

/// <summary>
/// The room as one picture. Its few hundred large polygons do not fit into the renderer's shape cache, so drawing them directly
/// means filling all of them again for every frame. Here that happens once per change and away from the UI thread.
/// </summary>
/// <param name="ready">Called on the UI thread when there is a newer picture to draw.</param>
internal sealed class FleetRoomImage(IUiDispatcher ui, Action ready) : IDisposable
{
    // Painted beyond the visible part when the room is too large to be painted as a whole.
    private const int Margin = 256;
    private const double RoomToView = 1.15;

    // All moving parts together; a room that needs more stands still instead of using more memory.
    private const int MaxSheetPixels = 1_500_000;
    private const int SheetWidth = 768;
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(140);

    // A frame that was handed over earlier may still read the old picture.
    private static readonly TimeSpan RetireTime = TimeSpan.FromMilliseconds(400);

    private Shot? _shot;
    private IUiTimer? _settle;
    private double _waitingFor;
    private int _paintings;
    private bool _isPainting;
    private bool _isDisposed;

    /// <param name="Content">Everything the picture depends on.</param>
    /// <param name="Without">The machine that is being dragged and therefore left out.</param>
    /// <param name="Density">Device pixels per unit of the scene.</param>
    /// <param name="Bitmap">Null when it could not be painted.</param>
    /// <param name="Sheet">The moving parts, side by side.</param>
    private sealed record Shot(object?[] Content, string? Without, double Density, PixelRect Area, Bitmap? Bitmap, Bitmap? Sheet, IReadOnlyList<FleetRoomSprite> Sprites);

    /// <summary>The machine that the picture shown at the moment leaves out.</summary>
    public string? Without => _shot?.Without;

    public bool HasFailed => _shot is { Bitmap: null };

    /// <summary>What moves in the picture shown at the moment.</summary>
    public IReadOnlyList<FleetRoomSprite> Sprites => _shot?.Sprites ?? [];

    public void Draw(DrawingContext dc, Rect box, FleetViewport viewport)
    {
        if (_shot is not { Bitmap: { } bitmap } shot)
        {
            return;
        }

        var size = viewport.Zoom / shot.Density;
        dc.DrawImage(bitmap, new Rect(
            (float)(box.Left + viewport.X + (shot.Area.X * size)),
            (float)(box.Top + viewport.Y + (shot.Area.Y * size)),
            (float)(shot.Area.Width * size),
            (float)(shot.Area.Height * size)));
    }

    /// <summary>Starts painting when the picture is out of date. The current one stays until the new one is done.</summary>
    /// <param name="bounds">The whole room, in the scene.</param>
    /// <param name="parts">What moves; asked only when a new picture is needed.</param>
    /// <param name="record">Records the scene without what floats; the context is already set up. With a light, only what is around it, and that light is out.</param>
    public void Update(
        object?[] content, string? without, FleetRect bounds, FleetViewport viewport, Size view, float scale, Color background,
        Func<IReadOnlyList<FleetRoomPart>> parts, Action<DrawingContext, IReadOnlyList<FleetRoomPart>, FleetRoomPart?> record)
    {
        if (_isDisposed || _isPainting)
        {
            return;
        }

        var density = viewport.Zoom * scale;
        var all = Outside(bounds.X * density, bounds.Y * density, bounds.Right * density, bounds.Bottom * density);
        double left = -viewport.X * scale, top = -viewport.Y * scale, width = view.Width * scale, height = view.Height * scale;
        var needed = all.Intersect(Outside(left, top, left + width, top + height));
        var isSame = _shot is { } shot && shot.Without == without && shot.Content.SequenceEqual(content);
        if (isSame && Covers(_shot!, needed, density))
        {
            if (_shot!.Density == density || needed.IsEmpty)
            {
                _settle?.Stop();
                return;
            }

            // While zooming the old picture is only made larger or smaller.
            if (_waitingFor != density || _settle is { IsEnabled: true })
            {
                _waitingFor = density;
                _settle ??= ui.CreateTimer(SettleTime, OnSettled);
                _settle.Stop();
                _settle.Start();
                return;
            }
        }

        var area = (double)all.Width * all.Height <= width * height * RoomToView
            ? all
            : all.Intersect(Outside(left - Margin, top - Margin, left + width + Margin, top + height + Margin));
        if (area.IsEmpty)
        {
            return;
        }

        _paintings++;
        var moving = parts();
        var places = Pack(moving, density, area, out var sheetSize);
        var room = Record(null);
        var sheet = places.Count == 0 ? null : RecordSheet();
        _isPainting = true;
        _ = PaintAsync(new Shot(content, without, density, area, null, null, []), room, sheet, sheetSize, background, places);

        DisplayList Record(FleetRoomPart? dark)
        {
            using var dc = new DrawingContext();
            dc.Transform(System.Numerics.Matrix3x2.CreateScale((float)density) * System.Numerics.Matrix3x2.CreateTranslation(-area.X, -area.Y));
            record(dc, moving, dark);
            return dc.Finish();
        }

        DisplayList RecordSheet()
        {
            using var dc = new DrawingContext();
            foreach (var (part, source, from) in places)
            {
                dc.Save();
                dc.ClipRect(source);
                // The piece of the room that lies at `from` comes to lie at `source`.
                dc.Translate(source.Left - from.X, source.Top - from.Y);
                if (part.Draw is null)
                {
                    dc.FillRect(new Rect(from.X, from.Y, source.Width, source.Height), background);
                    dc.DrawDisplayList(Record(part));
                }
                else
                {
                    dc.Transform(System.Numerics.Matrix3x2.CreateScale((float)density) * System.Numerics.Matrix3x2.CreateTranslation(-area.X, -area.Y));
                    part.Draw(dc);
                }

                dc.Restore();
            }

            return dc.Finish();
        }
    }

    /// <summary>Finds a place on the sheet for every part that is in the picture: rows of parts, high ones first.</summary>
    private static List<(FleetRoomPart Part, Rect Source, PixelRect From)> Pack(IReadOnlyList<FleetRoomPart> parts, double density, PixelRect area, out PixelSize size)
    {
        var placed = new List<(FleetRoomPart, Rect, PixelRect)>();
        int x = 0, y = 0, row = 0, wide = 0;
        foreach (var (part, piece) in parts
            .Select(p => (Part: p, Piece: Outside(p.Bounds.X * density, p.Bounds.Y * density, p.Bounds.Right * density, p.Bounds.Bottom * density)))
            // A part cut off by the edge of a cropped picture would float into view without its rest.
            .Where(p => !p.Piece.IsEmpty && p.Piece.Intersect(area) == p.Piece)
            .OrderByDescending(static p => p.Piece.Height))
        {
            if (x > 0 && x + piece.Width > SheetWidth) (x, y, row) = (0, y + row + 1, 0);
            placed.Add((part, new Rect(x, y, piece.Width, piece.Height), PixelRect.FromLTRB(piece.X - area.X, piece.Y - area.Y, piece.Right - area.X, piece.Bottom - area.Y)));
            x += piece.Width + 1;
            row = Math.Max(row, piece.Height);
            wide = Math.Max(wide, x);
        }

        size = new PixelSize(Math.Max(1, wide), Math.Max(1, y + row));
        if ((long)size.Width * size.Height > MaxSheetPixels) return [];
        // Back in the order they were given in, which says what lies on top of what.
        var order = parts.Select(static (p, i) => (p.Key, i)).ToDictionary(static p => p.Key, static p => p.i, StringComparer.Ordinal);
        return [.. placed.OrderBy(p => order[p.Item1.Key])];
    }

    private void OnSettled()
    {
        _settle?.Stop();
        if (!_isDisposed) ready();
    }

    private async Task PaintAsync(
        Shot next, DisplayList room, DisplayList? parts, PixelSize sheetSize, Color background, List<(FleetRoomPart Part, Rect Source, PixelRect From)> places)
    {
        (Bitmap Room, Bitmap? Sheet)? painted = null;
        try
        {
            painted = await Task.Run(() => (FleetPixels.Render(room, next.Area.Size, background), parts is null ? null : FleetPixels.Render(parts, sheetSize, default))).ConfigureAwait(false);
        }
        catch (Exception e) when (AwCrashLog.ShouldRecover(e))
        {
            // The page draws the room directly then: slower, but complete.
            _ = AwCrashLog.WriteRecovered(nameof(FleetRoomImage), e);
        }

        ui.Post(() =>
        {
            _isPainting = false;
            if (_isDisposed)
            {
                FleetPixels.Release(painted?.Room);
                FleetPixels.Release(painted?.Sheet);
                return;
            }

            var old = _shot;
            var version = _paintings;
            _shot = next with
            {
                Bitmap = painted?.Room,
                Sheet = painted?.Sheet,
                Sprites = painted?.Sheet is not { } sheet ? [] :
                [
                    .. places.Select(p => new FleetRoomSprite(p.Part, sheet, p.Source, new FleetRect(
                        (p.From.X + next.Area.X) / next.Density, (p.From.Y + next.Area.Y) / next.Density, p.From.Width / next.Density, p.From.Height / next.Density), version)),
                ],
            };
            Retire(old);
            ready();
        });
    }

    private void Retire(Shot? shot)
    {
        if (shot?.Bitmap is { } bitmap) _ = RetireAsync(bitmap);
        if (shot?.Sheet is { } sheet) _ = RetireAsync(sheet);
    }

    private async Task RetireAsync(Bitmap bitmap)
    {
        await Task.Delay(RetireTime).ConfigureAwait(false);
        ui.Post(() => FleetPixels.Release(bitmap));
    }

    public void Dispose()
    {
        _isDisposed = true;
        _settle?.Dispose();
        Retire(_shot);
        _shot = null;
    }

    private static bool Covers(Shot shot, PixelRect needed, double density)
    {
        var size = density / shot.Density;
        // Rounding outwards at another size may ask for one more pixel.
        const double slack = 1.5;
        return needed.IsEmpty
            || (shot.Area.X * size <= needed.X + slack && shot.Area.Y * size <= needed.Y + slack
                && shot.Area.Right * size >= needed.Right - slack && shot.Area.Bottom * size >= needed.Bottom - slack);
    }

    private static PixelRect Outside(double left, double top, double right, double bottom) =>
        PixelRect.FromLTRB((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(right), (int)Math.Ceiling(bottom));
}
