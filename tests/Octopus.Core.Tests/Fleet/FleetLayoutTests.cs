using System.Numerics;
using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetLayoutTests
{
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
    public void Settings_NormalizeRepairsADamagedFile()
    {
        var settings = FleetSettings.Normalize(new FleetSettings
        {
            Devices = new() { ["a"] = null!, ["b"] = new() { X = double.NaN, Y = 1, Zone = "moon", Look = new() { AssetId = null!, Colors = null! } } },
        });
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
    public void Wire_ConnectsCardsHorizontallyAndVertically()
    {
        FleetRect left = new(0, 0, 100, 80), right = new(300, 200, 100, 80);
        var wire = FleetWire.Between(left, right);
        Assert.Equal(new Vector2(100, 28), wire.At(0).Point);
        Assert.Equal(new Vector2(300, 228), wire.At(1).Point);
        Assert.Equal(new Vector2(0, 100), FleetWire.Between(left with { X = -50 }, new FleetRect(-50, 100, 100, 80)).At(1).Point);

        Assert.True(wire.Length > 0);
        var touching = FleetWire.Between(left, left with { Y = left.Bottom });
        Assert.True(float.IsFinite(touching.At(.5).Point.X));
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
