using AwAUI.UI;

namespace Octopus.Mobile.Common;

/// <summary>Pictures embedded in the app.</summary>
public static class MobileAssets
{
    private static readonly Lazy<ImageSource> LogoSource = new(() =>
    {
        using var stream = typeof(MobileAssets).Assembly.GetManifestResourceStream("Octopus.Mobile.Assets.logo.png")
            ?? throw new InvalidOperationException("The logo is not embedded in the app.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return ImageSource.FromBytes(bytes.ToArray(), "octopus-logo");
    });

    /// <summary>The app's transparent logo, the desktop's file.</summary>
    public static ImageSource Logo => LogoSource.Value;
}
