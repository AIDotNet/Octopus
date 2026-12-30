using System.Text.Json.Nodes;
using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetAssetTests
{
    public static TheoryData<string> BuiltinKeys => [.. FleetAssetCatalog.Builtin.Select(static e => e.Key)];

    [Theory]
    [MemberData(nameof(BuiltinKeys))]
    public void Builtin_IsValidAndDrawsInBothThemes(string key)
    {
        var entry = FleetAssetCatalog.Builtin.Single(e => e.Key == key);
        Assert.Empty(entry.Errors);
        var asset = entry.Asset!;
        Assert.Equal(key, asset.Id);
        Assert.NotEqual(asset.Name, asset.DisplayName("zh-CN"));
        Assert.All(asset.Colors.Keys, slot => Assert.True(asset.Locales!["zh-CN"].Colors!.ContainsKey(slot), slot));
        foreach (var dark in new[] { true, false })
        {
            var state = new FleetDrawState(dark);
            var fills = FleetScene.Device(asset, null, 0, 0, state);
            Assert.NotEmpty(fills);
            Assert.All(fills, static f => Assert.All(f.Contours, static c => Assert.All(c, static p => Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y)))));
        }
    }

    [Theory]
    [MemberData(nameof(BuiltinKeys))]
    public void Builtin_StaysInsideItsCell(string key)
    {
        var asset = FleetAssetCatalog.Builtin.Single(e => e.Key == key).Asset!;
        Assert.Equal(FleetAsset.DeviceKind, asset.Kind);

        var (min, max) = FleetScene.Bounds(FleetScene.Device(asset, null, 0, 0, new FleetDrawState(false)));
        Assert.InRange(min.X, -62, 0);
        Assert.InRange(max.X, 0, 62);
        Assert.InRange(max.Y, 0, 62);
        Assert.InRange(min.Y, FleetGrid.TileY - asset.Height!.Value - 26, 0);
    }

    [Fact]
    public void Parse_RoundTripsWhatItWrites()
    {
        foreach (var entry in FleetAssetCatalog.Builtin)
        {
            var again = FleetAssetReader.Parse(FleetAssetReader.Write(entry.Asset!));
            Assert.True(again.IsValid, string.Join("; ", again.Errors));
        }
    }

    [Theory]
    [InlineData("""{"color":"red;}</style>"}""", "shapes[0].color")]
    [InlineData("""{"color":"constructor"}""", "shapes[0].color")]
    [InlineData("""{"size":[1,2]}""", "shapes[0].size")]
    [InlineData("""{"size":[1,-2,3]}""", "shapes[0].size")]
    [InlineData("""{"at":[1e9,0,0]}""", "shapes[0].at")]
    [InlineData("""{"type":"script"}""", "shapes[0].type")]
    [InlineData("""{"type":"path","d":"M0 0\"/><script>"}""", "shapes[0].d")]
    [InlineData("""{"type":"cylinder"}""", "shapes[0].r")]
    [InlineData("""{"type":"use","prop":"plant"}""", "shapes[0]")]
    public void Validate_NamesTheBrokenProperty(string change, string path)
    {
        var json = Laptop();
        var shape = new JsonObject { ["type"] = "box", ["at"] = new JsonArray(0, 0, 0), ["size"] = new JsonArray(1, 1, 1), ["color"] = "body" };
        foreach (var (key, value) in JsonNode.Parse(change)!.AsObject())
        {
            shape[key] = value?.DeepClone();
        }

        json["shapes"]!.AsArray()[0] = shape;
        var result = FleetAssetReader.Parse(json.ToJsonString());
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Path == path);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"format":1,"colour":"x"}""")]
    [InlineData("""{"format":1,"kind":null,"id":null,"name":null,"colors":null,"shapes":[null]}""")]
    [InlineData("""{"format":1,"kind":"room","zones":{"prod":null,"lab":[1]},"blocked":[null],"walls":[{"type":"poly","points":[null]}]}""")]
    public void Parse_ReportsDamagedFilesWithoutThrowing(string json) => Assert.False(FleetAssetReader.Parse(json).IsValid);

    [Fact]
    public void Validate_RejectsOverlappingAndTooSmallZones()
    {
        var room = new FleetAsset { Kind = FleetAsset.RoomKind, Blocked = [] };
        Assert.Contains(FleetAssetReader.Validate(room with { Zones = new FleetRoomZones { Prod = [0, 0, 3, 3], Lab = [1, 1, 4, 4] } }), static e => e.Path == "zones");
        Assert.Contains(FleetAssetReader.Validate(room with { Zones = new FleetRoomZones { Prod = [5, 0, 6, 2], Lab = [0, 1, 2, 4] } }), static e => e.Path == "zones.prod");
    }

    [Fact]
    public void Device_OfflineHidesBeamsAndMotion()
    {
        var cloud = FleetAssetCatalog.Builtin.Single(static e => e.Key == "cloud").Asset!;
        var online = FleetScene.Device(cloud, null, 0, 0, new FleetDrawState(false));
        var offline = FleetScene.Device(cloud, null, 0, 0, new FleetDrawState(false, Online: false));
        Assert.True(offline.Count < online.Count);
        Assert.Contains(online, static f => f.Motion != FleetMotion.None);
        Assert.DoesNotContain(offline, static f => f.Motion != FleetMotion.None);
    }

    [Fact]
    public void Device_UsesTheColorsAndSizeChosenForThisMachine()
    {
        var laptop = FleetAssetCatalog.Builtin.Single(static e => e.Key == "laptop").Asset!;
        var state = new FleetDrawState(false);
        var look = new FleetDeviceLook { Colors = { ["body"] = "#112233" }, Size = 130 };
        var plain = FleetScene.Device(laptop, null, 0, 0, state);
        var changed = FleetScene.Device(laptop, look, 0, 0, state);
        Assert.Contains(changed, static f => f.Color == new FleetRgba(0x11, 0x22, 0x33));
        Assert.True(FleetScene.Bounds(changed).Max.X > FleetScene.Bounds(plain).Max.X);
    }

    [Fact]
    public void CellAt_IsTheInverseOfProject()
    {
        for (var i = 0; i < FleetGrid.Columns; i++)
        {
            for (var j = 0; j < FleetGrid.Rows; j++)
            {
                Assert.Equal((i, j), FleetGrid.CellAt(FleetGrid.Project(i + .5, j + .5)));
            }
        }
    }

    [Fact]
    public async Task Catalog_SkipsLegacyRoomsFromUsersAndPluginsWithoutDeletingThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-fleet-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "studio"));
            var path = Path.Combine(folder.FullName, FleetAssetCatalog.FileName);
            const string legacy = """{"format":1,"kind":"room","id":"studio","name":"Studio"}""";
            await File.WriteAllTextAsync(path, legacy, ct);
            var catalog = new FleetAssetCatalog(root, () => [new FleetPluginAsset("studio", "Studio", path)]);
            await catalog.ReloadAsync(ct);
            Assert.Empty(catalog.User);
            Assert.Empty(catalog.Plugins);
            Assert.Equal(legacy, await File.ReadAllTextAsync(path, ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Catalog_SavesCopiesAndReportsBrokenFolders()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-fleet-").FullName;
        try
        {
            var catalog = new FleetAssetCatalog(root);
            await catalog.ReloadAsync(ct);
            Assert.Empty(catalog.User);
            var first = await catalog.SaveCopyAsync(catalog.Device("tower"), ct);
            var second = await catalog.SaveCopyAsync(catalog.Device("tower"), ct);
            Assert.Equal(("user:tower-2", "user:tower-3"), (first, second));
            Assert.Equal("tower-3", catalog.Device(second).Id);

            Directory.CreateDirectory(Path.Combine(root, "broken"));
            await File.WriteAllTextAsync(Path.Combine(root, "broken", "asset.json"), "{", ct);
            await catalog.ReloadAsync(ct);
            var broken = catalog.User.Single(static e => e.FolderName == "broken");
            Assert.Null(broken.Asset);
            Assert.NotEmpty(broken.Errors);
            Assert.Equal("laptop", catalog.Device(broken.Key).Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Catalog_EditsAndDeletesOwnFilesAndNoticesChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-fleet-").FullName;
        try
        {
            var catalog = new FleetAssetCatalog(root);
            _ = await catalog.ReloadIfChangedAsync(ct);
            Assert.False(await catalog.ReloadIfChangedAsync(ct));

            // What an agent does: a new folder with a file.
            var folder = Directory.CreateDirectory(Path.Combine(root, "mine")).FullName;
            var mine = catalog.Device("mini") with { Id = "mine" };
            await File.WriteAllTextAsync(Path.Combine(folder, "asset.json"), FleetAssetReader.Write(mine), ct);
            Assert.True(await catalog.ReloadIfChangedAsync(ct));
            Assert.False(await catalog.ReloadIfChangedAsync(ct));

            var entry = Assert.Single(catalog.User);
            Assert.NotEmpty(FleetAssetCatalog.Check(entry, "{", out var broken));
            Assert.Null(broken);
            Assert.Equal("id", Assert.Single(FleetAssetCatalog.Check(entry, FleetAssetReader.Write(mine with { Id = "else" }), out _)).Path);
            var text = FleetAssetReader.Write(mine with { Height = 60 });
            Assert.Empty(FleetAssetCatalog.Check(entry, text, out _));
            await catalog.SaveFileAsync(entry, text, ct);
            Assert.Equal(60, catalog.Device("user:mine").Height);

            // A built-in look has no file to change.
            await catalog.DeleteAsync(FleetAssetCatalog.Builtin[0], ct);
            await catalog.DeleteAsync(catalog.User[0], ct);
            Assert.Empty(catalog.User);
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static JsonObject Laptop() =>
        JsonNode.Parse(FleetAssetReader.Write(FleetAssetCatalog.Builtin.Single(static e => e.Key == "laptop").Asset!))!.AsObject();
}
