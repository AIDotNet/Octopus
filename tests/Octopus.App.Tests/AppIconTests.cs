using System.Buffers.Binary;
using Octopus.App.Platform;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AppIconTests
{
    [Fact]
    public void Window_icon_loads_on_windows_and_linux_and_is_omitted_on_macos()
    {
        var nonMacIcon = AwAppIconLoader.LoadWindowIcon(isMacOs: false);
        Assert.NotNull(nonMacIcon);
        Assert.Equal(512, nonMacIcon.Width);
        Assert.Equal(512, nonMacIcon.Height);

        Assert.Null(AwAppIconLoader.LoadWindowIcon(isMacOs: true));
    }

    [Fact]
    public void Tray_icon_is_downscaled_to_32px_on_windows_with_intact_alpha()
    {
        var winTray = AwAppIconLoader.LoadTrayIcon(isWindows: true);
        Assert.NotNull(winTray);
        Assert.Equal(AwAppIconLoader.WindowsTrayIconSize, winTray.Width);
        Assert.Equal(AwAppIconLoader.WindowsTrayIconSize, winTray.Height);

        // Rounded corner at (0, 0) stays transparent while the center pixel remains opaque.
        Assert.Equal(0f, winTray.GetPixel(0, 0).A, 0.01f);
        Assert.True(winTray.GetPixel(winTray.Width / 2, winTray.Height / 2).A > 0.9f);

        var nonWinTray = AwAppIconLoader.LoadTrayIcon(isWindows: false);
        Assert.NotNull(nonWinTray);
        Assert.Equal(512, nonWinTray.Width);
        Assert.Equal(512, nonWinTray.Height);
    }

    [Fact]
    public void Windows_ico_uses_32bit_dib_for_small_frames_and_rgba_png_for_256px()
    {
        var icoPath = FindRepoFile("src/Octopus.App/Assets/Icon/octopus.ico");
        var data = File.ReadAllBytes(icoPath);

        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2, 2)));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4, 2));

        var sizes = new List<int>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = data.AsSpan(6 + (i * 16), 16);
            var width = entry[0] == 0 ? 256 : entry[0];
            var height = entry[1] == 0 ? 256 : entry[1];
            var bpp = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(6, 2));
            var frameSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4));
            var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(12, 4));
            var frame = data.AsSpan(offset, frameSize);

            Assert.Equal(width, height);
            Assert.Equal(32, bpp);
            sizes.Add(width);

            if (width == 256)
            {
                // 256x256 must be an unquantized 32-bit TrueColor RGBA PNG (color_type = 6), not palette-indexed.
                Assert.True(frame.Length >= 26);
                Assert.Equal((byte)0x89, frame[0]);
                Assert.Equal((byte)'P', frame[1]);
                Assert.Equal((byte)'N', frame[2]);
                Assert.Equal((byte)'G', frame[3]);
                Assert.Equal(256u, BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(16, 4)));
                Assert.Equal(256u, BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(20, 4)));
                Assert.Equal((byte)8, frame[24]);
                Assert.Equal((byte)6, frame[25]);
            }
            else
            {
                // All frames below 256px must be uncompressed 32-bit BGRA BMP/DIB with doubled biHeight (XOR + AND).
                Assert.True(frame.Length >= 40);
                Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(0, 4)));
                Assert.Equal(width, BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(4, 4)));
                Assert.Equal(height * 2, BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(8, 4)));
                Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(12, 2)));
                Assert.Equal((ushort)32, BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(14, 2)));
                Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(16, 4)));
            }
        }

        Assert.Equal([16, 20, 24, 32, 40, 48, 64, 128, 256], sizes);
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate repo file '{relativePath}' above '{AppContext.BaseDirectory}'.");
    }
}
