using System.Numerics;

namespace Octopus.Core.Fleet;

/// <summary>Hive geometry uses the same top-center anchor and column width as a machine card, including inside zones.</summary>
public static class FleetHiveLayout
{
    public const int Capacity = 12;
    public const int Pitch = 58;
    public const int Rise = 50;
    public const int Radius = 34;
    public const int Caption = 34;

    // Neighbouring rows differ by one cell or are staggered by half a cell.
    private static readonly int[][] Rows =
    [
        [1], [1], [2], [1, 2], [2, 2], [3, 2], [3, 3], [2, 3, 2], [3, 2, 3], [2, 3, 4], [3, 4, 3], [4, 3, 4], [3, 4, 3, 2],
    ];

    public static int Height(int count) => (Rows[Math.Clamp(count, 0, Capacity)].Length - 1) * Rise + (Radius * 2) + Caption;

    /// <summary>Cell centers within the machine. An empty device still has a target; excess work shares the last cell.</summary>
    public static IEnumerable<Vector2> Centers(int count)
    {
        var rows = Rows[Math.Clamp(count, 0, Capacity)];
        for (var row = 0; row < rows.Length; row++)
        {
            var shift = rows.Length == 2 && rows[0] == rows[1] ? (row == 0 ? .25 : -.25) : 0;
            var left = (FleetLayout.CardWidth / 2) + ((shift - ((rows[row] - 1) / 2.0)) * Pitch);
            for (var col = 0; col < rows[row]; col++)
            {
                yield return new Vector2((float)(left + (col * Pitch)), Radius + (row * Rise));
            }
        }
    }

    internal static void PlaceFree(List<FleetPlacedDevice> devices, List<FleetCanvasZone> zones, Dictionary<string, Vector2> places)
    {
        var occupied = zones.Select(static z => z.Rect).ToList();
        foreach (var device in devices)
        {
            if (places.TryGetValue(device.Key, out var at)) occupied.Add(Box(at, device.Height));
        }

        var waiting = devices.Where(d => !places.ContainsKey(d.Key)).OrderByDescending(static d => d.IsLocal).ToList();
        if (waiting.Count == 0) return;
        var remoteCount = waiting.Count(static d => !d.IsLocal);
        var rows = Math.Clamp((remoteCount + 1) / 2, 1, 3);
        var spacing = Math.Max(240, waiting.Max(static d => d.Height) + FleetLayout.ZoneGap);
        var slot = 0;
        foreach (var device in waiting)
        {
            var top = (float)((Caption - device.Height) / 2);
            var at = new Vector2(0, top);
            // Grow outwards from the local machine. Skip occupied slots when devices join a hand-arranged canvas.
            if (!device.IsLocal || occupied.Any(Box(at, device.Height).Intersects))
            {
                do
                {
                    var column = (slot / (2 * rows)) + 1;
                    var side = slot % 2 == 0 ? -1 : 1;
                    var stagger = side > 0 && remoteCount is 3 or 5 ? .5f : 0;
                    var row = ((slot / 2) % rows) - ((rows - 1) / 2f) + stagger;
                    var y = remoteCount == 2 ? side * 86 : row * spacing;
                    at = new Vector2(side * column * 5 * Pitch, top + (float)y);
                    slot++;
                }
                while (occupied.Any(Box(at, device.Height).Intersects));
            }

            places[device.Key] = at;
            occupied.Add(Box(at, device.Height));
        }

        static FleetRect Box(Vector2 at, double height) => new(at.X - (FleetLayout.CardWidth / 2), at.Y, FleetLayout.CardWidth, height);
    }
}
