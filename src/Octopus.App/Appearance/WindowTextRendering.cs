using Avalonia;
using Avalonia.Media;

namespace Octopus.App.Appearance;

/// <summary>
/// Resolves platform-appropriate Avalonia <see cref="TextOptions"/> so 100% DPI (96 DPI) Windows LCD displays render
/// crisp ClearType subpixel text with full hinting and pixel-snapped baselines on opaque windows, while falling back
/// to grayscale antialiasing on native transparent/glass surfaces and leaving macOS/Linux native rendering untouched.
/// </summary>
public static class WindowTextRendering
{
    public static TextOptions Resolve(bool isWindows, bool hasNativeTransparency)
    {
        if (!isWindows)
        {
            return default;
        }

        return new TextOptions
        {
            TextRenderingMode = hasNativeTransparency ? TextRenderingMode.Antialias : TextRenderingMode.SubpixelAntialias,
            TextHintingMode = TextHintingMode.Strong,
            BaselinePixelAlignment = BaselinePixelAlignment.Aligned,
        };
    }

    public static void Apply(Visual target, bool hasNativeTransparency)
    {
        var desired = Resolve(OperatingSystem.IsWindows(), hasNativeTransparency);
        if (TextOptions.GetTextOptions(target) != desired)
        {
            TextOptions.SetTextOptions(target, desired);
        }
    }
}
