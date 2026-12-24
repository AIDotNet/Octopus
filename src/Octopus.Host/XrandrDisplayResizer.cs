using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Octopus.Host;

/// <summary>
/// Resizes the Xvnc display by switching its output to a mode of the wanted size. <c>xrandr --fb</c> is not an option:
/// when shrinking below the current mode it turns the output off, which leaves the desktop without any monitor, so the
/// panel and windows keep their old layout and get cut off.
/// </summary>
internal sealed class XrandrDisplayResizer(string displayName) : IDisposable
{
    private const string DefaultOutput = "VNC-0";
    private const string ModePrefix = "octopus-";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _latestRequest;

    /// <summary>Applies the size unless a newer request arrives first. Returns false when the display did not take it.</summary>
    public async Task<bool> ResizeAsync(int width, int height, CancellationToken cancellationToken)
    {
        var request = Interlocked.Increment(ref _latestRequest);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // While the user drags the pane, only the newest size is worth a relayout.
            if (request != Volatile.Read(ref _latestRequest)) return true;

            var (queryExit, state) = await RunAsync(["--query"], cancellationToken).ConfigureAwait(false);
            if (queryExit != 0) return false;

            var output = FindOutput(state);
            var mode = string.Create(CultureInfo.InvariantCulture, $"{ModePrefix}{width}x{height}");
            var w = width.ToString(CultureInfo.InvariantCulture);
            var h = height.ToString(CultureInfo.InvariantCulture);

            // Both fail harmlessly when the mode already exists; switching to it below is the step that decides.
            // Xvnc has no real scan-out, so the timings only have to be well-formed.
            _ = await RunAsync(["--newmode", mode, "60", w, w, w, w, h, h, h, h], cancellationToken).ConfigureAwait(false);
            _ = await RunAsync(["--addmode", output, mode], cancellationToken).ConfigureAwait(false);
            var (switchExit, _) = await RunAsync(["--output", output, "--mode", mode], cancellationToken).ConfigureAwait(false);
            if (switchExit != 0) return false;

            foreach (var stale in FindOwnModes(state))
            {
                if (stale == mode) continue;
                _ = await RunAsync(["--delmode", output, stale], cancellationToken).ConfigureAwait(false);
                _ = await RunAsync(["--rmmode", stale], cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>The first output in <c>xrandr --query</c>, for example <c>VNC-0 connected 1280x800+0+0 …</c>.</summary>
    private static string FindOutput(string query)
    {
        foreach (var line in query.Split('\n'))
        {
            var parts = line.Split(' ', 3);
            if (parts.Length >= 2 && parts[0].Length > 0 && parts[1] is "connected" or "disconnected") return parts[0];
        }

        return DefaultOutput;
    }

    /// <summary>Modes this class added earlier; removed after a switch so that they do not pile up in Xvnc.</summary>
    private static List<string> FindOwnModes(string query)
    {
        var modes = new List<string>();
        foreach (var line in query.Split('\n'))
        {
            var name = line.Trim().Split(' ', 2)[0];
            if (name.StartsWith(ModePrefix, StringComparison.Ordinal) && !modes.Contains(name)) modes.Add(name);
        }

        return modes;
    }

    private async Task<(int ExitCode, string Output)> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "xrandr",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["DISPLAY"] = displayName;
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return (-1, "");
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            return (-1, "");
        }
    }
}
