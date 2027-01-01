using Xunit;

namespace Octopus.Storage.Tests;

public sealed class FleetCanvasSettingsTests
{
    [Fact]
    public void HivePreferencesRoundTripWithoutChangingSavedCardCoordinates()
    {
        using var paths = new TempPaths();
        using (var store = new JsonSettingsStore(paths))
        {
            store.Load();
            Assert.False(store.Current.Fleet.ShowCards);
            Assert.True(store.Current.Fleet.ShowHiveLinks);
            store.Update(s =>
            {
                var fleet = s.Fleet;
                fleet.ShowCards = true;
                fleet.ShowHiveGrid = fleet.ShowHiveLinks = fleet.AnimateHive = false;
                var device = fleet.For("local");
                device.SetPosition(false, 100, 120);
                device.SetPosition(true, -36, 25);
            });
            store.Flush();
            Assert.Null(store.LastError);
        }

        using var reloaded = new JsonSettingsStore(paths);
        reloaded.Load();
        var saved = reloaded.Current.Fleet;
        Assert.True(saved.ShowCards);
        Assert.False(saved.ShowHiveGrid);
        Assert.False(saved.ShowHiveLinks);
        Assert.False(saved.AnimateHive);
        var local = saved.Devices["local"];
        Assert.Equal(100, local.X);
        Assert.Equal(120, local.Y);
        Assert.Equal(-36, local.HiveX);
        Assert.Equal(25, local.HiveY);
    }

    [Fact]
    public void LegacyRoomSettingsPreserveCanvasLayoutAndDispatchPolicy()
    {
        using var paths = new TempPaths();
        Directory.CreateDirectory(paths.DataDirectory);
        File.WriteAllText(paths.SettingsFile, """
            {
              "fleet": {
                "scene": "room",
                "room": "studio",
                "officeEnabled": true,
                "office": { "items": [] },
                "isLocked": true,
                "devices": {
                  "remote:gpu-1": { "x": -128, "y": 240, "zone": "production", "column": 3, "row": 2 }
                }
              }
            }
            """);

        using (var store = new JsonSettingsStore(paths))
        {
            store.Load();
            Assert.True(store.Current.Fleet.IsLocked);
            store.Update(s => s.Fleet.IsLocked = false);
            store.Flush();
            Assert.Null(store.LastError);
        }

        using var reloaded = new JsonSettingsStore(paths);
        reloaded.Load();
        var fleet = reloaded.Current.Fleet;
        Assert.False(fleet.IsLocked);
        var device = Assert.Single(fleet.Devices);
        Assert.Equal("remote:gpu-1", device.Key);
        Assert.Equal(-128d, device.Value.X);
        Assert.Equal(240d, device.Value.Y);
        Assert.True(fleet.PolicyOf(device.Key).RequireConfirmation);
    }
}
