using System.Numerics;

namespace Octopus.Core.Fleet;

/// <summary>A picture of an asset, so whoever made it (a person or an agent) can look at the result without the app.</summary>
public static class FleetPreview
{
    private const int DeviceScale = 2;
    private static readonly Vector2 DeviceFrame = new(180, 270);
    private static readonly Vector2 RoomFrame = new(980, 660);

    /// <summary>Devices: light and dark, each online and offline. Rooms: light and dark, with the zones marked.</summary>
    public static byte[] Png(FleetAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        FleetDrawState[] states = asset.IsRoom
            ? [new(Dark: false), new(Dark: true)]
            : [new(Dark: false), new(Dark: false, Online: false), new(Dark: true), new(Dark: true, Online: false)];
        var frame = asset.IsRoom ? RoomFrame : DeviceFrame;
        var scale = asset.IsRoom ? 1 : DeviceScale;
        var picture = new FleetRaster((int)frame.X * states.Length * scale, (int)frame.Y * scale, default);
        for (var i = 0; i < states.Length; i++)
        {
            var state = states[i];
            var corner = new Vector2(i * frame.X, 0);
            var back = asset.IsRoom ? FleetRgba.Parse(asset.Outside!.For(state.Dark)) : FleetRgba.Parse(state.Dark ? "#241c15" : "#e6d5bd");
            picture.Draw([Area(corner, frame, back)], default, scale);
            if (asset.IsRoom) DrawRoom(picture, asset, state, corner + new Vector2(430, 195));
            else DrawDevice(picture, asset, state, corner + new Vector2(90, 190));
        }

        return picture.ToPng();
    }

    private static void DrawDevice(FleetRaster picture, FleetAsset asset, FleetDrawState state, Vector2 at)
    {
        picture.Draw([new FleetFill([FleetGrid.Cells(0, 0, 1, 1)], new FleetRgba(128, 128, 128, 40))], at, DeviceScale);
        var opacity = state.Online ? 1 : .42;
        picture.Draw(FleetScene.Device(asset, null, 0, 0, state), at, DeviceScale, opacity);
        if (asset is { Folder: { } folder, Image: { } image }
            && FleetImage.Read(Path.Combine(folder, state.Online ? image.File : image.Offline ?? image.File)).Image is { } pixels)
        {
            var (corner, size) = FleetScene.ImagePlace(asset, pixels);
            picture.Draw(pixels, (corner + at) * DeviceScale, size * DeviceScale, opacity);
        }
    }

    private static void DrawRoom(FleetRaster picture, FleetAsset asset, FleetDrawState state, Vector2 at)
    {
        picture.Draw(FleetScene.Room(asset, null, state), at, 1);
        picture.Draw(Outline(asset.Zones!.Prod, FleetRgba.Parse("#ffb90f")), at, 1);
        picture.Draw(Outline(asset.Zones.Lab, FleetRgba.Parse(state.Dark ? "#b4b4b4" : "#585858")), at, 1);
        foreach (var prop in (asset.Props ?? []).OrderBy(FleetScene.PropDepth))
        {
            picture.Draw(FleetScene.Prop(asset, prop, null, state), at, 1);
        }
    }

    private static FleetFill Area(Vector2 corner, Vector2 size, FleetRgba color) => new(
        [[corner, new(corner.X + size.X, corner.Y), corner + size, new(corner.X, corner.Y + size.Y)]], color);

    private static List<FleetFill> Outline(int[] zone, FleetRgba color)
    {
        const double thick = .06;
        double x0 = zone[0], y0 = zone[1], x1 = zone[2], y1 = zone[3];
        Vector2[][] sides =
        [
            FleetGrid.Cells(x0, y0, x1, y0 + thick), FleetGrid.Cells(x0, y1 - thick, x1, y1),
            FleetGrid.Cells(x0, y0, x0 + thick, y1), FleetGrid.Cells(x1 - thick, y0, x1, y1),
        ];
        return [.. sides.Select(s => new FleetFill([s], color))];
    }
}
