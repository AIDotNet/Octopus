using System.Numerics;
using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetHiveLayoutTests
{
    [Fact]
    public void CellsStayWithinTheDeviceAndLeaveSpaceForTheCaption()
    {
        for (var count = 0; count <= FleetHiveLayout.Capacity + 1; count++)
        {
            var cells = FleetHiveLayout.Centers(count).ToList();
            Assert.Equal(Math.Clamp(count, 1, FleetHiveLayout.Capacity), cells.Count);
            for (var i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                Assert.InRange(cell.X, FleetHiveLayout.Pitch / 2, FleetLayout.CardWidth - (FleetHiveLayout.Pitch / 2));
                Assert.InRange(cell.Y, FleetHiveLayout.Radius, FleetHiveLayout.Height(count) - FleetHiveLayout.Caption - FleetHiveLayout.Radius);
                Assert.All(cells.Skip(i + 1), other => Assert.True(Vector2.Distance(cell, other) > FleetHiveLayout.Pitch - 1));
            }
        }
    }

    [Fact]
    public void NewHivesAvoidOccupiedDevicesAndZonesAndUseTheirOwnSavedPositions()
    {
        var saved = new FleetDeviceState { X = -80, Y = 55, HiveX = -290, HiveY = -100 };
        var devices = Enumerable.Range(0, 15).Select(i =>
            new FleetPlacedDevice($"d{i}", i == 0, FleetZone.Standard, FleetHiveLayout.Height(i), i == 1 ? saved : null)).ToList();
        var canvas = FleetLayout.Canvas(devices, hive: true);
        Assert.Equal(new Vector2(-290, -100), canvas.Cards["d1"]);
        Assert.Equal(new Vector2(-80, 55), FleetLayout.Canvas(devices).Cards["d1"]);
        var occupied = canvas.Zones.Select(z => z.Rect).ToList();
        foreach (var device in devices)
        {
            var at = canvas.Cards[device.Key];
            var box = new FleetRect(at.X - (FleetLayout.CardWidth / 2), at.Y, FleetLayout.CardWidth, device.Height);
            Assert.DoesNotContain(occupied, box.Intersects);
            occupied.Add(box);
        }
    }
}
