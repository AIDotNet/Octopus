using System.Buffers.Binary;
using System.Numerics;
using Octopus.Core.Fleet;
using Xunit;

namespace Octopus.Core.Tests.Fleet;

public sealed class FleetPreviewTests
{
    [Fact]
    public void Raster_FillsInsideAndLeavesOutsideAlone()
    {
        var raster = new FleetRaster(10, 10, new FleetRgba(255, 255, 255));
        raster.Draw([new FleetFill([[new(1, 1), new(4, 1), new(4, 4), new(1, 4)]], new FleetRgba(200, 0, 0))], new Vector2(.5f, 0), 2);
        Assert.Equal((200, 0, 0), raster[5, 5]);
        Assert.Equal((255, 255, 255), raster[1, 1]);
        Assert.Equal((255, 255, 255), raster[9, 9]);
    }

    [Fact]
    public void Raster_MixesTransparentColorsAndHalfCoveredPixels()
    {
        var raster = new FleetRaster(4, 4, new FleetRgba(0, 0, 0));
        raster.Draw([new FleetFill([[new(0, 0), new(4, 0), new(4, 4), new(0, 4)]], new FleetRgba(200, 200, 200, 128))], default, 1);
        Assert.InRange(raster[2, 2].R, 99, 102);
        raster.Draw([new FleetFill([[new(0, 0), new(1.5f, 0), new(1.5f, 4), new(0, 4)]], new FleetRgba(255, 255, 255))], default, 1);
        Assert.Equal(255, raster[0, 0].R);
        Assert.InRange(raster[1, 0].R, 170, 185);
    }

    [Fact]
    public void Png_IsAFileOtherProgramsCanRead()
    {
        foreach (var key in new[] { "rack", "studio" })
        {
            var png = FleetPreview.Png(FleetAssetCatalog.Builtin.Single(e => e.Key == key).Asset!);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
            Assert.True(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) > 500);
            // The well-known checksum of the empty last chunk shows that the checksums are computed as PNG wants them.
            Assert.Equal([0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82], png[^8..]);
        }
    }
}
