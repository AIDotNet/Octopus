using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Octopus.Remote.Desktop.Odp;

namespace Octopus.Host;

/// <summary>
/// Zero-latency H.264 encoder backed by a long-lived <c>ffmpeg</c> (<c>libx264 -preset ultrafast -tune zerolatency</c>)
/// child process. Every frame that goes in returns its own Annex-B access unit, compatible with Apple VideoToolbox,
/// Windows Media Foundation, Android MediaCodec, HarmonyOS AVCodec and FFmpeg decoders. Not thread-safe except for
/// <see cref="Dispose"/>: owned by the capture loop.
/// </summary>
internal sealed class FfmpegH264Encoder(TimeProvider? timeProvider = null) : IDisposable
{
    // Covers starting ffmpeg on a busy sandbox; a running encoder answers within milliseconds.
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(2);
    private const int MaxConsecutiveFailures = 3;

    private readonly Lock _gate = new();
    private readonly OdpStableLevel _quality = new(timeProvider ?? TimeProvider.System);

    private Process? _process;
    private FlvH264Reader? _reader;
    private int _width;
    private int _height;
    private int _crf;
    private int _failures;
    private bool _disposed;

    public static string? FindFfmpegBinary()
    {
        if (File.Exists("/usr/bin/ffmpeg")) return "/usr/bin/ffmpeg";
        if (File.Exists("/usr/local/bin/ffmpeg")) return "/usr/local/bin/ffmpeg";
        if (File.Exists("/opt/homebrew/bin/ffmpeg")) return "/opt/homebrew/bin/ffmpeg";
        return null;
    }

    public static bool IsAvailable => FindFfmpegBinary() is not null;

    /// <summary>
    /// Encodes one RGBA8888 frame and returns its access unit, or <c>null</c> when the encoder does not work; the caller
    /// then sends tiles instead. Restarts <c>ffmpeg</c> when the dimensions or the settled quality level change.
    /// </summary>
    public async ValueTask<(byte[] AnnexB, bool IsKeyFrame)?> EncodeFrameAsync(
        ReadOnlyMemory<byte> rgbaFrame,
        int width,
        int height,
        int qualityTier,
        CancellationToken cancellationToken)
    {
        if (width <= 0 || height <= 0 || rgbaFrame.Length < width * height * 4) return null;
        if (_failures >= MaxConsecutiveFailures) return null;

        // Bind CRF and the VBV ceiling to the same debounced level so jitter cannot restart ffmpeg per ACK.
        var (crf, maxKbps) = _quality.Update(ToQualityLevel(qualityTier)) switch
        {
            0 => (30, 750),
            1 => (26, 1800),
            2 => (23, 3500),
            _ => (20, 6000),
        };

        if (EnsureProcess(width, height, crf, maxKbps) is not { } encoder)
        {
            _failures++;
            return null;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(FrameTimeout);
        try
        {
            // Reading starts first, so that a full output pipe can never block the write.
            var picture = encoder.Reader.ReadAsync(limit.Token);
            await encoder.Input.WriteAsync(rgbaFrame[..(width * height * 4)], limit.Token).ConfigureAwait(false);
            await encoder.Input.FlushAsync(limit.Token).ConfigureAwait(false);
            if (await picture.ConfigureAwait(false) is { } unit)
            {
                _failures = 0;
                return unit;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Too slow. The late picture must not be taken for the next frame, so the process goes away below.
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ObjectDisposedException)
        {
        }

        _failures++;
        Reset();
        return null;
    }

    public void Reset()
    {
        lock (_gate) StopProcessLocked();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopProcessLocked();
        }
    }

    private static int ToQualityLevel(int qualityTier) => qualityTier switch
    {
        <= 3 => 0,
        <= 5 => 1,
        <= 7 => 2,
        _ => 3,
    };

    private (Stream Input, FlvH264Reader Reader)? EnsureProcess(int width, int height, int crf, int maxKbps)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (_process is { HasExited: false } running && _reader is not null
                && _width == width && _height == height && _crf == crf)
            {
                return (running.StandardInput.BaseStream, _reader);
            }

            StopProcessLocked();
            if (FindFfmpegBinary() is not { } binary) return null;

            try
            {
                if (Process.Start(CreateStartInfo(binary, width, height, crf, maxKbps)) is not { } process) return null;
                _process = process;
                _reader = new FlvH264Reader(process.StandardOutput.BaseStream);
                _width = width;
                _height = height;
                _crf = crf;
                _ = process.StandardError.ReadToEndAsync();
                return (process.StandardInput.BaseStream, _reader);
            }
            catch (Exception ex) when (ex is IOException or Win32Exception)
            {
                return null;
            }
        }
    }

    private static ProcessStartInfo CreateStartInfo(string binary, int width, int height, int crf, int maxKbps)
    {
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo",
            "-pix_fmt", "rgba",
            "-s", string.Create(CultureInfo.InvariantCulture, $"{width}x{height}"),
            "-r", "60",
            "-i", "pipe:0",
            "-c:v", "libx264",
            "-preset", "ultrafast",
            "-tune", "zerolatency",
            "-profile:v", "baseline",
            "-level", "4.1",
            "-pix_fmt", "yuv420p",
            "-g", "120",
            "-keyint_min", "60",
            "-bf", "0",
            "-crf", crf.ToString(CultureInfo.InvariantCulture),
            "-maxrate", maxKbps.ToString(CultureInfo.InvariantCulture) + "k",
            "-bufsize", (maxKbps / 2).ToString(CultureInfo.InvariantCulture) + "k",
            "-x264-params", "repeat-headers=1:aud=1",
            // One picture out for every frame in, written at once. FlvH264Reader says why it is FLV.
            "-fps_mode", "passthrough",
            "-flush_packets", "1",
            "-flvflags", "no_duration_filesize",
            "-f", "flv",
            "pipe:1",
        ];

        var startInfo = new ProcessStartInfo
        {
            FileName = binary,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private void StopProcessLocked()
    {
        var process = _process;
        _process = null;
        _reader = null;
        if (process is null) return;

        try
        {
            // Not waiting for the exit: this runs between two frames, and the runtime reaps the child on its own.
            process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already gone.
        }
        finally
        {
            process.Dispose();
        }
    }
}
