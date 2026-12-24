using System.Numerics;
using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetLayoutTests
{
    private static readonly FleetAsset Studio = FleetAssetCatalog.Builtin.Single(static e => e.Key == "studio").Asset!;

    private static FleetPlacedDevice Machine(string key, FleetZone zone = FleetZone.Standard, FleetDeviceState? state = null) =>
        new(key, key == "local", zone, 120, state);

    private static FleetRect CardOf(FleetCanvasLayout layout, string key) =>
        new(layout.Cards[key].X - (FleetLayout.CardWidth / 2), layout.Cards[key].Y, FleetLayout.CardWidth, 120);

    private static bool Overlap(FleetRect a, FleetRect b) => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    [Fact]
    public void Canvas_NewMachinesDoNotCoverEachOther()
    {
        var devices = Enumerable.Range(0, 14).Select(static i => Machine("m" + i, (FleetZone)(i % 3))).Prepend(Machine("local")).ToList();
        var layout = FleetLayout.Canvas(devices);
        Assert.Equal(15, layout.Cards.Count);
        var cards = devices.Select(d => CardOf(layout, d.Key)).ToList();
        for (var i = 0; i < cards.Count; i++)
        {
            Assert.DoesNotContain(cards.Skip(i + 1), other => Overlap(cards[i], other));
        }
    }

    [Fact]
    public void Canvas_MachineIsInTheBoxOfItsZone()
    {
        var layout = FleetLayout.Canvas([Machine("local"), Machine("p", FleetZone.Production), Machine("l", FleetZone.Lab)]);
        Assert.Equal(FleetZone.Production, layout.ZoneAt(layout.Cards["p"].X, layout.Cards["p"].Y));
        Assert.Equal(FleetZone.Lab, layout.ZoneAt(layout.Cards["l"].X, layout.Cards["l"].Y));
        Assert.Equal(FleetZone.Standard, layout.ZoneAt(layout.Cards["local"].X, layout.Cards["local"].Y));
    }

    [Fact]
    public void Canvas_KeepsWhereTheUserPutAMachine()
    {
        var layout = FleetLayout.Canvas([Machine("local"), Machine("a", state: new FleetDeviceState { X = -700, Y = 90 })]);
        Assert.Equal(new Vector2(-700, 90), layout.Cards["a"]);
    }

    [Fact]
    public void Room_EveryMachineHasItsOwnFreeCellInItsZone()
    {
        var devices = Enumerable.Range(0, 9).Select(static i => Machine("m" + i, (FleetZone)(i % 3))).Prepend(Machine("local")).ToList();
        var cells = FleetLayout.Room(devices, Studio);
        Assert.Equal(devices.Count, cells.Count);
        Assert.Equal(cells.Count, cells.Values.Distinct().Count());
        Assert.All(devices, d =>
        {
            var (column, row) = cells[d.Key];
            Assert.True(FleetLayout.CanStandOn(Studio, column, row));
            Assert.Equal(d.Zone, FleetLayout.ZoneAt(Studio, column, row));
        });
    }

    [Fact]
    public void Room_IgnoresASavedCellThatIsNotInTheZoneOfTheMachine()
    {
        var lab = Studio.Zones!.Lab;
        var state = new FleetDeviceState { Column = lab[0], Row = lab[1] };
        var cell = FleetLayout.Room([Machine("p", FleetZone.Production, state)], Studio)["p"];
        Assert.Equal(FleetZone.Production, FleetLayout.ZoneAt(Studio, cell.Column, cell.Row));
    }

    [Fact]
    public void Plates_AreMovedApartAndFreeOnesStay()
    {
        FleetRect[] plates = [new(0, 100, 100, 50), new(80, 110, 100, 50), new(-80, 105, 100, 50), new(400, 0, 60, 30), new(0, 100, 100, 50)];
        var result = FleetPlates.Separate(plates);
        for (var i = 0; i < result.Count; i++)
        {
            Assert.DoesNotContain(result.Skip(i + 1), other => Overlap(result[i], other));
            Assert.True(Math.Abs(result[i].X - plates[i].X) <= plates[i].Width / 2);
            Assert.True(result[i].Y <= plates[i].Y);
        }

        Assert.Equal(plates[1], result[1]);
        Assert.Equal(plates[3], result[3]);
    }

    [Fact]
    public void Settings_NormalizeRepairsADamagedFile()
    {
        var settings = FleetSettings.Normalize(new FleetSettings
        {
            Scene = "3d",
            Devices = new() { ["a"] = null!, ["b"] = new() { X = double.NaN, Y = 1, Zone = "moon", Look = new() { AssetId = null!, Colors = null! } } },
            RoomColors = new() { ["studio"] = null! },
        });
        Assert.Equal(FleetSettings.CanvasScene, settings.Scene);
        Assert.Empty(settings.RoomColors);
        var (key, device) = Assert.Single(settings.Devices);
        Assert.Equal(("b", FleetZone.Standard), (key, device.ZoneValue));
        Assert.Null(device.X);
        Assert.Empty(device.Look!.Colors);
        Assert.Equal(FleetZone.Standard, settings.ZoneOf("unknown"));
        Assert.Empty(FleetSettings.Normalize(null).Devices);
    }

    [Fact]
    public void Fit_ExplainsWhyAndNeverSuggestsProduction()
    {
        var fits = FleetMatcher.Rank(
        [
            Facts("prod") with { Zone = FleetZone.Production, CpuPercent = 0 },
            Facts("busy") with { CpuPercent = 90 },
            Facts("free") with { CpuPercent = 5 },
            Facts("ssh") with { CanRunAgents = false },
            Facts("off") with { IsOnline = false },
            Facts("empty") with { QuotaLeft = new Dictionary<string, double> { ["claude"] = 4 } },
            Facts("other") with { Agents = ["codex"] },
            Facts("closed") with { IsAllowed = false },
        ], "claude", "local").ToDictionary(static f => f.Key);
        Assert.Equal("free", Assert.Single(fits.Values, static f => f.IsRecommended).Key);
        Assert.True(fits["prod"].CanTake);
        Assert.Equal(FleetFitReason.CannotRunAgents, fits["ssh"].Reason);
        Assert.Equal(FleetFitReason.Offline, fits["off"].Reason);
        Assert.Equal(FleetFitReason.QuotaUsedUp, fits["empty"].Reason);
        Assert.Equal(FleetFitReason.AgentMissing, fits["other"].Reason);
        Assert.Equal(FleetFitReason.NotAllowed, fits["closed"].Reason);

        static FleetMachineFacts Facts(string key) => new(key, true, true, true, FleetZone.Standard, ["claude"], null, 50, 0, true);
    }

    [Fact]
    public void Wire_RunsFromSideToSideAndAlongTheFloor()
    {
        FleetRect left = new(0, 0, 100, 80), right = new(300, 200, 100, 80);
        var wire = FleetWire.Between(left, right);
        Assert.Equal(new Vector2(100, 28), wire.At(0).Point);
        Assert.Equal(new Vector2(300, 228), wire.At(1).Point);
        Assert.Equal(new Vector2(0, 100), FleetWire.Between(left with { X = -50 }, new FleetRect(-50, 100, 100, 80)).At(1).Point);

        var cable = FleetWire.OnFloor((1, 1), (4, 3));
        Assert.Equal(FleetGrid.Project(1.5, 1.5), cable.At(0).Point);
        Assert.Equal(FleetGrid.Project(4.5, 3.5), cable.At(1).Point);
        Assert.True(cable.Length > 0);
        // A machine sent work to itself, or two on one cell: no length, and still a point to draw at.
        Assert.True(float.IsFinite(FleetWire.OnFloor((2, 2), (2, 2)).At(.5).Point.X));
    }
}
