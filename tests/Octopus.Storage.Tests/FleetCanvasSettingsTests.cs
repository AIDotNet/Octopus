using Xunit;

namespace Octopus.Storage.Tests;

public sealed class FleetCanvasSettingsTests
{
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
