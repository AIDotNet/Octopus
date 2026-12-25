using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;

namespace Octopus.App.Platform;

/// <summary>
/// Decodes and caches the embedded Octopus app icon for desktop window (<c>WM_SETICON</c> / taskbar / Alt+Tab)
/// and system tray use.
/// </summary>
internal static class AwAppIconLoader
{
    public const string AppIconResourceName = "Octopus.App.Assets.Icon.octopus.png";

    /// <summary>
    /// Standard small-icon size for Windows <c>Shell_NotifyIconW</c> (covers 100%–200% DPI cleanly without
    /// exceeding 32×32, avoiding Win11 XAML tray issues with oversized 256×256 DIB HICONs).
    /// </summary>
    public const int WindowsTrayIconSize = 32;

    private static readonly Lock CacheGate = new();
    private static Bitmap? s_fullIcon;
    private static Bitmap? s_windowsTrayIcon;

    /// <summary>
    /// Returns the window icon for <see cref="AwAUI.Platform.WindowOptions.Icon"/>.
    /// Returns <see langword="null"/> on macOS because <c>AwAUI.MacOS</c> forwards window icons to
    /// <c>NSApplication.setApplicationIconImage:</c>, which would overwrite the padded Dock icon.
    /// </summary>
    public static Bitmap? LoadWindowIcon() => LoadWindowIcon(OperatingSystem.IsMacOS());

    internal static Bitmap? LoadWindowIcon(bool isMacOs) => isMacOs ? null : GetFullIcon();

    /// <summary>
    /// Returns the tray icon bitmap, downsampled to <see cref="WindowsTrayIconSize"/> on Windows so
    /// <c>Win32TrayIcon</c> hands <c>Shell_NotifyIconW</c> a compact 32×32 HICON instead of a 256×256 HICON.
    /// </summary>
    public static Bitmap? LoadTrayIcon() => LoadTrayIcon(OperatingSystem.IsWindows());

    internal static Bitmap? LoadTrayIcon(bool isWindows)
    {
        var full = GetFullIcon();
        if (full is null || !isWindows)
        {
            return full;
        }

        lock (CacheGate)
        {
            if (s_windowsTrayIcon is { IsDisposed: false })
            {
                return s_windowsTrayIcon;
            }

            s_windowsTrayIcon = Downscale(full, WindowsTrayIconSize, WindowsTrayIconSize);
            return s_windowsTrayIcon;
        }
    }

    internal static Bitmap Downscale(Bitmap source, int targetWidth, int targetHeight)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetHeight, 0);

        var srcW = source.Width;
        var srcH = source.Height;
        var dest = new Bitmap(new PixelSize(targetWidth, targetHeight), source.Format);

        // AwAUI.Graphics.Bitmap stores premultiplied 4-byte pixels, so box-averaging all four channels
        // preserves clean anti-aliased alpha edges without haloing.
        for (var dy = 0; dy < targetHeight; dy++)
        {
            var y0 = (int)((long)dy * srcH / targetHeight);
            var y1 = Math.Max(y0 + 1, (int)((long)(dy + 1) * srcH / targetHeight));
            var dstRow = dest.GetRow(dy);

            for (var dx = 0; dx < targetWidth; dx++)
            {
                var x0 = (int)((long)dx * srcW / targetWidth);
                var x1 = Math.Max(x0 + 1, (int)((long)(dx + 1) * srcW / targetWidth));

                long c0 = 0;
                long c1 = 0;
                long c2 = 0;
                long c3 = 0;
                var count = 0;

                for (var sy = y0; sy < y1; sy++)
                {
                    var srcRow = source.GetRow(sy);
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var sp = sx * 4;
                        c0 += srcRow[sp];
                        c1 += srcRow[sp + 1];
                        c2 += srcRow[sp + 2];
                        c3 += srcRow[sp + 3];
                        count++;
                    }
                }

                var dp = dx * 4;
                var half = count / 2;
                dstRow[dp] = (byte)((c0 + half) / count);
                dstRow[dp + 1] = (byte)((c1 + half) / count);
                dstRow[dp + 2] = (byte)((c2 + half) / count);
                dstRow[dp + 3] = (byte)((c3 + half) / count);
            }
        }

        dest.Invalidate();
        return dest;
    }

    private static Bitmap? GetFullIcon()
    {
        lock (CacheGate)
        {
            if (s_fullIcon is { IsDisposed: false })
            {
                return s_fullIcon;
            }

            s_fullIcon = DecodeEmbeddedIcon();
            return s_fullIcon;
        }
    }

    private static Bitmap? DecodeEmbeddedIcon()
    {
        try
        {
            using var stream = typeof(AwAppIconLoader).Assembly.GetManifestResourceStream(AppIconResourceName);
            if (stream is null)
            {
                return null;
            }

            using var buffer = new MemoryStream(stream.CanSeek ? (int)stream.Length : 4096);
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            return bytes.Length > 0 ? PngCodec.Decode(bytes) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }
}
