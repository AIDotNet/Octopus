using System.Buffers.Binary;
using System.IO.Compression;
using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetImageTests
{
    [Fact]
    public void Decode_ReadsWhatThePreviewWrites()
    {
        var png = FleetPreview.Png(FleetAssetCatalog.Builtin.Single(static e => e.Key == "rack").Asset!);
        var (image, error) = FleetImage.Decode(png);
        Assert.Null(error);
        // Reduced to the size it is ever shown in.
        Assert.InRange(Math.Max(image!.Width, image.Height), 200, 640);
        Assert.Equal(image.Width * image.Height * 4, image.Pixels.Length);
        Assert.True(image.Pixels.Distinct().Count() > 20);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Decode_UndoesEveryRowFilter(int filter)
    {
        const int width = 5, height = 4;
        var pixels = Enumerable.Range(0, width * height * 4).Select(static i => (byte)(i * 37)).ToArray();
        var (image, error) = FleetImage.Decode(Png(width, height, 6, Filtered(pixels, width * 4, 4, filter)));
        Assert.Null(error);
        Assert.Equal(pixels, image!.Pixels);
    }

    [Fact]
    public void Decode_ReadsPalettesWithTransparentColors()
    {
        var (image, error) = FleetImage.Decode(Png(2, 1, 3, [0, 0, 1], ("PLTE", [10, 20, 30, 40, 50, 60]), ("tRNS", [128])));
        Assert.Null(error);
        Assert.Equal([10, 20, 30, 128, 40, 50, 60, 255], image!.Pixels);
        Assert.NotNull(FleetImage.Decode(Png(1, 1, 3, [0, 7], ("PLTE", [1, 2, 3]))).Error);
    }

    [Fact]
    public void Decode_RefusesOtherFilesAndDamagedOnes()
    {
        var good = Png(3, 3, 6, new byte[39]);
        Assert.Null(FleetImage.Decode(good).Error);
        Assert.NotNull(FleetImage.Decode("not a picture at all, but long enough to be one"u8).Error);
        Assert.NotNull(FleetImage.Decode(Png(3000, 1, 6, [])).Error);
        Assert.NotNull(FleetImage.Decode(Png(3, 3, 6, new byte[10])).Error);
        for (var length = 0; length < good.Length; length++) _ = FleetImage.Decode(good.AsSpan(0, length));
    }

    [Fact]
    public async Task Device_MayBeAPictureThatIsCopiedAndReloadedWithIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-fleet-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "boat")).FullName;
            const string json = """{"format":1,"kind":"device","id":"boat","name":"Boat","colors":{},"height":60,"image":{"file":"boat.png","width":100}}""";
            await File.WriteAllTextAsync(Path.Combine(folder, "asset.json"), json, ct);
            var catalog = new FleetAssetCatalog(root);
            await catalog.ReloadAsync(ct);
            Assert.Equal("image", Assert.Single(Assert.Single(catalog.User).Errors).Path);

            await File.WriteAllBytesAsync(Path.Combine(folder, "boat.png"), Png(3, 3, 6, new byte[39]), ct);
            Assert.True(await catalog.ReloadIfChangedAsync(ct));
            var boat = Assert.Single(catalog.User).Asset!;
            Assert.NotEmpty(FleetPreview.Png(boat));

            var copy = catalog.Device(await catalog.SaveCopyAsync(boat, ct));
            Assert.Equal("boat-2", copy.Id);
            Assert.True(File.Exists(Path.Combine(root, "boat-2", "boat.png")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("../boat.png")]
    [InlineData("/tmp/boat.png")]
    [InlineData("a\\\\boat.png")]
    [InlineData("boat.jpg")]
    [InlineData("")]
    public void Picture_StaysInTheFolderOfItsLook(string file) => Assert.Contains(
        FleetAssetReader.Parse($$$"""{"format":1,"kind":"device","id":"boat","name":"Boat","colors":{},"height":60,"image":{"file":"{{{file}}}"}}""").Errors,
        static e => e.Path == "image.file");

    [Fact]
    public async Task Catalog_ShowsLooksOfPluginsWithoutLettingThemBeEdited()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("octopus-fleet-").FullName;
        try
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "plugin", "pier")).FullName, "asset.json");
            await File.WriteAllTextAsync(file, FleetAssetReader.Write(FleetAssetCatalog.Builtin.Single(static e => e.Key == "rack").Asset! with { Id = "pier" }), ct);
            var plugins = new List<FleetPluginAsset> { new("acme.harbor", "Harbor", file) };
            var catalog = new FleetAssetCatalog(Path.Combine(root, "mine"), () => plugins);
            await catalog.ReloadAsync(ct);

            var entry = Assert.Single(catalog.Plugins);
            Assert.Equal(("plugin:acme.harbor/pier", "Harbor", false), (entry.Key, entry.PluginName, entry.IsEditable));
            Assert.Equal("pier", catalog.Device(entry.Key).Id);
            await catalog.DeleteAsync(entry, ct);
            Assert.True(File.Exists(file));

            plugins.Clear();
            Assert.True(await catalog.ReloadIfChangedAsync(ct));
            Assert.Empty(catalog.Plugins);
            Assert.Equal(FleetAssetCatalog.DefaultDevice, catalog.Device(entry.Key).Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] Filtered(byte[] pixels, int stride, int channels, int filter)
    {
        var rows = new List<byte>();
        for (var at = 0; at < pixels.Length; at += stride)
        {
            rows.Add((byte)filter);
            for (var i = 0; i < stride; i++)
            {
                var left = i >= channels ? pixels[at + i - channels] : (byte)0;
                var up = at > 0 ? pixels[at + i - stride] : (byte)0;
                var corner = at > 0 && i >= channels ? pixels[at + i - stride - channels] : (byte)0;
                var guess = left + up - corner;
                var nearest = new int[] { left, up, corner }.MinBy(v => Math.Abs(guess - v));
                rows.Add((byte)(pixels[at + i] - (filter switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, _ => nearest })));
            }
        }

        return [.. rows];
    }

    private static byte[] Png(int width, int height, byte colors, byte[] rows, params (string Type, byte[] Content)[] chunks)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, colors);
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(rows);
        var file = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        foreach (var (type, content) in chunks.Prepend(("IHDR", header)).Append(("IDAT", packed.ToArray())).Append(("IEND", [])))
        {
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, content.Length);
            file.AddRange([.. length, .. System.Text.Encoding.ASCII.GetBytes(type), .. content, 0, 0, 0, 0]);
        }

        return [.. file];
    }
}
