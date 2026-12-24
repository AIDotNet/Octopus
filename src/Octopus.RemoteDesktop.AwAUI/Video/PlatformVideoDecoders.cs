using Octopus.Remote.Desktop.Odp;

namespace Octopus.RemoteDesktop.AwAUI.Video;

/// <summary>
/// Resolves the best hardware-accelerated <see cref="IOdpVideoDecoder"/> for the current platform:
/// registered mobile decoder (Android <c>MediaCodec</c> / HarmonyOS <c>AVCodec</c>) → Apple <c>VideoToolbox</c>
/// (macOS/iOS) → Windows <c>MediaFoundation</c> → <c>null</c> (graceful tile-cache fallback).
/// </summary>
public static class PlatformVideoDecoders
{
    public static IOdpVideoDecoder? CreateDefault()
    {
        if (OdpVideoDecoderRegistry.TryCreateRegistered() is { } registered)
        {
            return registered;
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            return new AppleVideoToolboxH264Decoder();
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsMediaFoundationH264Decoder();
        }

        // Linux: without a decoder the host sends tiles. Piping through the ffmpeg command line does not work here, because
        // it holds back several pictures while IOdpVideoDecoder has to return each one before the next arrives.
        return null;
    }
}
