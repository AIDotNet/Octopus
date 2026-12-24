using System.Numerics;
using System.Runtime.CompilerServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

/// <summary>A part of a machine that does not stand still, and where it is.</summary>
/// <param name="Order">Counts the parts with the same motion.</param>
internal sealed record FleetPart(FleetMotion Motion, int Order, Vector2 Min, Vector2 Max);

/// <summary>An asset recorded once and replayed whenever it is needed. The parts that move are kept apart from the still ones.</summary>
internal sealed class FleetPicture
{
    private readonly List<(DisplayList List, FleetMotion Motion, int Order)> _runs = [];
    private readonly (Bitmap Pixels, Rect Place)? _image;

    public FleetPicture(IReadOnlyList<FleetFill> fills, (Bitmap Pixels, Rect Place)? image = null)
    {
        _image = image;
        (Min, Max) = FleetScene.Bounds(fills);
        if (image is { Place: var place })
        {
            (Min, Max) = fills.Count == 0
                ? (new Vector2(place.Left, place.Top), new Vector2(place.Right, place.Bottom))
                : (Vector2.Min(Min, new Vector2(place.Left, place.Top)), Vector2.Max(Max, new Vector2(place.Right, place.Bottom)));
        }

        var parts = new List<FleetPart>();
        for (var i = 0; i < fills.Count;)
        {
            var (first, motion) = (i, fills[i].Motion);
            using var recorder = new DrawingContext();
            do
            {
                recorder.FillPath(ToPath(fills[i]), FleetPainter.ToColor(fills[i].Color));
                i++;
            }
            // Every line on a screen appears by itself.
            while (i < fills.Count && fills[i].Motion == motion && motion != FleetMotion.Type);

            var order = parts.Count(p => p.Motion == motion);
            _runs.Add((recorder.Finish(), motion, order));
            if (motion != FleetMotion.None)
            {
                var (min, max) = FleetScene.Bounds([.. fills.Skip(first).Take(i - first)]);
                parts.Add(new FleetPart(motion, order, min, max));
            }
        }

        // Everything that floats moves together, on top. A still part in front of it would be covered, so then it stays where it is.
        var floating = parts.Where(static p => p.Motion.HasFlag(FleetMotion.Float)).ToList();
        _ = parts.RemoveAll(static p => p.Motion.HasFlag(FleetMotion.Float));
        var lastStill = _runs.FindLastIndex(static r => !r.Motion.HasFlag(FleetMotion.Float));
        var firstFloating = _runs.FindIndex(static r => r.Motion.HasFlag(FleetMotion.Float));
        if (floating.Count > 0 && firstFloating > lastStill && image is null)
        {
            parts.Add(new FleetPart(
                FleetMotion.Float, 0, floating.Select(static p => p.Min).Aggregate(Vector2.Min), floating.Select(static p => p.Max).Aggregate(Vector2.Max)));
        }

        Parts = parts;
    }

    public Vector2 Min { get; }

    public Vector2 Max { get; }

    public IReadOnlyList<FleetPart> Parts { get; }

    public FleetPart? Floating => Parts.FirstOrDefault(static p => p.Motion == FleetMotion.Float);

    /// <summary>All of it as it stands still: every light is on.</summary>
    public void Draw(DrawingContext dc) => Draw(dc, static (_, _) => true);

    /// <summary>What a floating part is laid over, and what is seen while a light is out.</summary>
    /// <param name="dark">The light that is out. Of lines that are written one after the other, the later ones are missing too.</param>
    public void DrawBase(DrawingContext dc, bool hasFloating, (FleetMotion Motion, int Order)? dark = null) => Draw(dc, (motion, order) =>
        motion.HasFlag(FleetMotion.Float) ? hasFloating
        : dark is not { } light || motion != light.Motion || (motion.HasFlag(FleetMotion.Type) ? order < light.Order : order != light.Order));

    public void DrawFloating(DrawingContext dc) => Draw(dc, static (motion, _) => motion.HasFlag(FleetMotion.Float));

    private void Draw(DrawingContext dc, Func<FleetMotion, int, bool> isDrawn)
    {
        foreach (var (list, motion, order) in _runs)
        {
            if (isDrawn(motion, order)) dc.DrawDisplayList(list);
        }

        if (_image is { } image && isDrawn(FleetMotion.None, 0)) dc.DrawImage(image.Pixels, image.Place);
    }

    private static VectorPath ToPath(FleetFill fill)
    {
        var path = new PathBuilder { FillRule = FillRule.NonZero };
        foreach (var contour in fill.Contours)
        {
            for (var i = 0; i < contour.Length; i++)
            {
                _ = i == 0 ? path.MoveTo(contour[i].X, contour[i].Y) : path.LineTo(contour[i].X, contour[i].Y);
            }

            _ = path.Close();
        }

        return path.ToPath();
    }
}

/// <summary>A room without its machines: the still part, and the objects that machines can stand behind or in front of.</summary>
internal sealed record FleetRoomPicture(FleetPicture Floor, IReadOnlyList<(double Depth, FleetPicture Picture)> Props);

/// <summary>Keeps the recorded pictures. Used on the UI thread only.</summary>
internal static class FleetPainter
{
    private const int MaxLooksPerAsset = 24;

    // One picture has several, one for each light.
    private const int MaxSpritesPerAsset = 160;

    // By reference: a reloaded file is a new asset, and the pictures of the old one go away with it.
    private static readonly ConditionalWeakTable<FleetAsset, Dictionary<string, FleetPicture>> Devices = [];
    private static readonly ConditionalWeakTable<FleetAsset, Dictionary<string, FleetRoomPicture>> Rooms = [];
    private static readonly ConditionalWeakTable<FleetAsset, Dictionary<string, Bitmap>> Sprites = [];
    private static readonly ConditionalWeakTable<FleetAsset, Dictionary<string, Bitmap>> Images = [];

    public static Color ToColor(FleetRgba color) => Color.FromRgba(color.R, color.G, color.B, color.A);

    /// <summary>The machine on the cell (0, 0) at its natural size; the size chosen for one machine is a transform.</summary>
    public static FleetPicture Device(FleetAsset asset, FleetDeviceLook? look, FleetDrawState state)
    {
        return Find(Devices, asset, KeyOf(look, state), () => new FleetPicture(FleetScene.Device(
            asset, look is null ? null : new FleetDeviceLook { AssetId = look.AssetId, Colors = look.Colors, Screen = look.Screen }, 0, 0, state), ImageOf(asset, state)));
    }

    private static (Bitmap Pixels, Rect Place)? ImageOf(FleetAsset asset, FleetDrawState state)
    {
        if (asset is not { Folder: { } folder, Image: { } image })
        {
            return null;
        }

        var name = state.Online ? image.File : image.Offline ?? image.File;
        var pixels = Find(Images, asset, name, () => FleetImage.Read(Path.Combine(folder, name)).Image is { } read
            ? Bitmap.FromRgbaUnpremultiplied(read.Pixels, new PixelSize(read.Width, read.Height))
            // The file was there when the asset was checked. It is gone now, and the page goes on without it.
            : new Bitmap(new PixelSize(1, 1)));
        var (corner, size) = FleetScene.ImagePlace(asset, new FleetImage(pixels.Width, pixels.Height, []));
        return (pixels, new Rect(corner.X, corner.Y, size.X, size.Y));
    }

    /// <summary>Everything besides the asset that changes the picture of a machine.</summary>
    public static string KeyOf(FleetDeviceLook? look, FleetDrawState state)
    {
        var screen = look?.ScreenContent ?? FleetScreenContent.Code;
        // Another activity than work shows only on a status screen; elsewhere it would record the same picture again.
        var activity = screen == FleetScreenContent.Status || state.Activity == FleetActivity.Running ? state.Activity : FleetActivity.Idle;
        return $"{state.Dark}|{state.Online}|{activity}|{state.RoomDesk?.For(state.Dark)}|{screen}|{Signature(look?.Colors)}";
    }

    /// <summary>A small still picture. It is one image to draw, where the machine itself is a hundred shapes.</summary>
    public static Bitmap Sprite(FleetAsset asset, string key, PixelSize size, Action<DrawingContext> record) =>
        Find(Sprites, asset, $"{size.Width}x{size.Height}|{key}", () =>
        {
            using var dc = new DrawingContext();
            record(dc);
            return Render(dc.Finish(), size, default);
        }, MaxSpritesPerAsset);

    /// <summary>Fills the shapes on the calling thread.</summary>
    public static Bitmap Render(DisplayList list, PixelSize size, Color background)
    {
        using var backend = new SoftwareRenderBackend { RasterThreads = 2 };
        using var target = (BitmapRenderTarget)backend.CreateOffscreenTarget(size, 1);
        target.Render(list, new RenderOptions(background));
        // The target owns its bitmap, and more memory than that for layers and shapes. A copy lets go of all of it now.
        var bitmap = new Bitmap(size);
        target.Bitmap.CopyTo(bitmap);
        return bitmap;
    }

    /// <summary>Forgets all pictures; they are made again when the page is opened the next time.</summary>
    public static void Clear()
    {
        Devices.Clear();
        Rooms.Clear();
        Sprites.Clear();
        Images.Clear();
    }

    public static FleetRoomPicture Room(FleetAsset room, IReadOnlyDictionary<string, string>? colors, bool dark)
    {
        var state = new FleetDrawState(dark);
        return Find(Rooms, room, $"{dark}|{Signature(colors)}", () => new FleetRoomPicture(
            new FleetPicture(FleetScene.Room(room, colors, state)),
            [.. (room.Props ?? []).Select(p => (FleetScene.PropDepth(p), new FleetPicture(FleetScene.Prop(room, p, colors, state)))).OrderBy(static p => p.Item1)]));
    }

    public static string Signature(IReadOnlyDictionary<string, string>? colors) =>
        colors is null ? "" : string.Join(',', colors.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => $"{p.Key}={p.Value}"));

    private static T Find<T>(ConditionalWeakTable<FleetAsset, Dictionary<string, T>> cache, FleetAsset asset, string key, Func<T> make, int limit = MaxLooksPerAsset)
    {
        var looks = cache.GetValue(asset, static _ => new Dictionary<string, T>(StringComparer.Ordinal));
        if (!looks.TryGetValue(key, out var picture))
        {
            // Dragging in the color picker makes a new look for every step.
            if (looks.Count >= limit) looks.Clear();
            looks[key] = picture = make();
        }

        return picture;
    }
}
