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

    public static TheoryData<string> Rooms() => [.. FleetAssetCatalog.Builtin.Where(static e => e.Asset is { IsRoom: true }).Select(static e => e.Key)];

    [Theory]
    [MemberData(nameof(Rooms))]
    public void Plan_EveryRoomGrowsWithItsZonesAndKeepsWhatWasBlocked(string key)
    {
        var room = FleetAssetCatalog.Builtin.Single(e => e.Key == key).Asset!;
        Assert.Same(room, FleetRoomPlan.Grow(room, FleetRoomSize.Smallest));
        foreach (var size in new[] { new FleetRoomSize(10, 6), new FleetRoomSize(8, 8), FleetRoomSize.Largest })
        {
            var grown = FleetRoomPlan.Grow(room, size);
            Assert.Same(grown, FleetRoomPlan.Grow(room, size));
            Assert.Equal(size, grown.Size);
            Assert.True(CellsOf(grown).Count > CellsOf(room).Count);
            Assert.Equal(room.Blocked?.Count ?? 0, grown.Blocked?.Count ?? 0);
            Assert.All(grown.Blocked ?? [], b => Assert.True(size.Contains(b[0], b[1])));
            foreach (var zone in new[] { FleetZone.Production, FleetZone.Lab })
            {
                Assert.True(CellsOf(grown).Count(c => FleetLayout.ZoneAt(grown, c.Column, c.Row) == zone) >= CellsOf(room).Count(c => FleetLayout.ZoneAt(room, c.Column, c.Row) == zone));
            }
        }

        static List<(int Column, int Row)> CellsOf(FleetAsset asset) =>
        [
            .. from column in Enumerable.Range(0, asset.Size.Columns)
               from row in Enumerable.Range(0, asset.Size.Rows)
               where FleetLayout.CanStandOn(asset, column, row)
               select (column, row),
        ];
    }

    [Theory]
    [MemberData(nameof(Rooms))]
    public void Plan_NoMachineIsHiddenWhileTheRoomCanGrow(string key)
    {
        var room = FleetAssetCatalog.Builtin.Single(e => e.Key == key).Asset!;
        foreach (var count in new[] { 3, 24, 40 })
        {
            var devices = Enumerable.Range(0, count).Select(static i => Machine("m" + i, (FleetZone)(i % 3))).Prepend(Machine("local")).ToList();
            var (grown, cells) = FleetRoomPlan.Fit(devices, room, FleetRoomSize.Smallest);
            Assert.Equal(devices.Count, cells.Count);
            Assert.Equal(cells.Count, cells.Values.Distinct().Count());
            Assert.All(cells.Values, c => Assert.True(FleetLayout.CanStandOn(grown, c.Column, c.Row)));
            if (count == 3) Assert.Same(room, grown);
        }

        // More than there are cells: as many as possible, and no error.
        var (full, shown) = FleetRoomPlan.Fit([.. Enumerable.Range(0, 200).Select(static i => Machine("m" + i))], room, FleetRoomSize.Smallest);
        Assert.InRange(shown.Count, 40, 199);
        Assert.True(full.Size.Columns * full.Size.Rows > 48);
    }

    [Fact]
    public void Plan_KeepsACellInThePartThatWasAdded()
    {
        var far = Machine("far", state: new FleetDeviceState { Column = 9, Row = 3 });
        var (room, cells) = FleetRoomPlan.Fit([Machine("local"), far], Studio, FleetRoomSize.Smallest);
        Assert.Equal(new FleetRoomSize(10, 6), room.Size);
        Assert.Equal((9, 3), cells["far"]);
        // A damaged file asks for a cell no room has.
        Assert.Equal(FleetRoomSize.Smallest, FleetRoomPlan.Fit([Machine("local"), Machine("x", state: new FleetDeviceState { Column = 900, Row = -4 })], Studio, new FleetRoomSize(-1, 0)).Room.Size);
        Assert.Equal(FleetRoomSize.Largest, new FleetRoomSize(int.MaxValue, 99).Valid());
        Assert.Equal(new FleetRoomSize(10, 8), new FleetRoomSize(9, 7).Valid());
    }

    [Fact]
    public void Settings_RememberSentTasksUpToALimit()
    {
        var settings = new FleetSettings();
        for (var i = 0; i < 230; i++) settings.AddSentTask("t" + i);
        settings.AddSentTask("t100");
        Assert.Equal(200, settings.SentTasks.Count);
        Assert.Equal("t100", settings.SentTasks[^1]);
        Assert.Equal(settings.SentTasks.Count, settings.SentTasks.Distinct().Count());
        Assert.Equal(["a"], FleetSettings.Normalize(new FleetSettings { SentTasks = [null!, "", "a"] }).SentTasks);
        Assert.Empty(FleetSettings.Normalize(new FleetSettings { SentTasks = null! }).SentTasks);
    }

    [Fact]
    public void Canvas_CustomZonesMoveResizeMultiColumnCollapseAndHide()
    {
        var gpu = FleetZoneConfig.CreatePreset("zone-gpu", "GPU Pool", FleetZonePreset.ReadOnly);
        gpu.X = -420;
        gpu.Y = -200;
        gpu.Width = FleetLayout.WidthForColumns(2);

        var maint = FleetZoneConfig.CreatePreset("zone-maint", "Maintenance", FleetZonePreset.Maintenance);
        maint.X = 560;
        maint.Y = -100;
        maint.IsCollapsed = true;

        var hidden = FleetZoneConfig.CreatePreset("zone-hidden", "Hidden", FleetZonePreset.Standard);
        hidden.IsHidden = true;

        var devices = new List<FleetPlacedDevice>
        {
            Machine("local"),
            new("g1", false, FleetZone.Standard, 120, null, "zone-gpu"),
            new("g2", false, FleetZone.Standard, 120, null, "zone-gpu"),
            new("g3", false, FleetZone.Standard, 120, null, "zone-gpu"),
            new("m1", false, FleetZone.Standard, 120, null, "zone-maint"),
            new("h1", false, FleetZone.Standard, 120, null, "zone-hidden"),
        };

        var layout = FleetLayout.Canvas(devices, [gpu, maint, hidden]);
        Assert.Equal(2, layout.Zones.Count);
        var gpuZone = layout.FindZone("zone-gpu")!;
        Assert.Equal(2, gpuZone.Columns);
        Assert.Equal(-420, gpuZone.Rect.X);
        Assert.Equal(-200, gpuZone.Rect.Y);
        // Two cards sit side by side in row 1 without overlapping.
        Assert.NotEqual(layout.Cards["g1"].X, layout.Cards["g2"].X);
        Assert.False(Overlap(CardOf(layout, "g1"), CardOf(layout, "g2")));
        Assert.False(Overlap(CardOf(layout, "g1"), CardOf(layout, "g3")));
        Assert.Equal("zone-gpu", layout.ZoneIdAt(layout.Cards["g1"].X, layout.Cards["g1"].Y));

        var maintZone = layout.FindZone("zone-maint")!;
        Assert.True(maintZone.IsCollapsed);
        Assert.Equal(FleetLayout.CollapsedZoneHeight, maintZone.Rect.Height);
        // Dropping on a collapsed zone bar still resolves to that zone.
        Assert.Equal("zone-maint", layout.ZoneIdAtPoint(maintZone.Rect.CenterX, maintZone.Rect.CenterY));

        // Hidden zone is omitted, while its member device stays placed on the free canvas.
        Assert.Null(layout.FindZone("zone-hidden"));
        Assert.True(layout.Cards.ContainsKey("h1"));
    }

    [Fact]
    public void Canvas_SnapZoneAlignsEdgesAndProducesGuides()
    {
        var layout = FleetLayout.Canvas([Machine("local")]);
        var lab = layout.Lab;
        var moving = new FleetRect(lab.X + 5, lab.Y + 300, lab.Width, 240);
        var (sx, sy, guides) = layout.SnapZone(moving, excludeZoneId: "custom");
        Assert.Equal(lab.X, sx);
        Assert.Equal(lab.Y + 300, sy);
        Assert.Contains(guides, g => g.IsVertical && Math.Abs(g.Position - lab.X) < .01);
    }

    [Fact]
    public void Settings_CustomZonesNormalizeAndResolvePolicies()
    {
        var settings = FleetSettings.Normalize(new FleetSettings
        {
            Zones =
            [
                null!,
                new FleetZoneConfig { Id = "  ", Name = "Empty" },
                new FleetZoneConfig
                {
                    Id = "zone-ro",
                    Name = "  Inspect  ",
                    Color = "#06B6D4",
                    Border = "invalid",
                    PermissionOverride = "plan",
                    X = double.PositiveInfinity,
                    Y = 10,
                    Width = 50,
                    Height = 99999,
                },
                new FleetZoneConfig { Id = "zone-ro", Name = "Duplicate" },
            ],
            Devices = new()
            {
                ["d1"] = new FleetDeviceState { Zone = "zone-ro" },
                ["d2"] = new FleetDeviceState { Zone = "unknown-future" },
            },
        });

        var zone = Assert.Single(settings.Zones);
        Assert.Equal("zone-ro", zone.Id);
        Assert.Equal("Inspect", zone.Name);
        Assert.Equal("#06b6d4", zone.Color);
        Assert.Equal(FleetZoneBorder.Solid, zone.Border);
        Assert.Null(zone.X);
        Assert.Equal(FleetLayout.ZoneMinWidth, zone.Width);
        Assert.Equal(FleetLayout.ZoneMaxHeight, zone.Height);
        Assert.True(settings.PolicyOf("d1").IsReadOnly);
        Assert.Equal(FleetZonePolicy.Default, settings.PolicyOf("d2"));
        Assert.Null(settings.ZoneIdOf("d2"));
    }

    [Fact]
    public void Fit_RespectsPausedAndExcludeFromRecommendationPolicies()
    {
        var paused = FleetZonePolicy.Maintenance;
        var excluded = FleetZonePolicy.Default with { ExcludeFromRecommendation = true };
        var fits = FleetMatcher.Rank(
        [
            new("paused", true, true, true, FleetZone.Standard, ["claude"], null, 1, 0, true, paused),
            new("excl", true, true, true, FleetZone.Standard, ["claude"], null, 2, 0, true, excluded),
            new("ok", true, true, true, FleetZone.Standard, ["claude"], null, 40, 0, true, FleetZonePolicy.Default),
        ], "claude", "local").ToDictionary(static f => f.Key);

        Assert.False(fits["paused"].CanTake);
        Assert.Equal(FleetFitReason.ZonePaused, fits["paused"].Reason);
        Assert.True(fits["excl"].CanTake);
        Assert.False(fits["excl"].IsRecommended);
        Assert.True(fits["ok"].IsRecommended);
    }
}
