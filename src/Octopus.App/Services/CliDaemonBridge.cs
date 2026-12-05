using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Octopus.App.Services;

/// <summary>Summary of a running <c>octopus daemon</c> instance holding the shared data directory lock.</summary>
public sealed record CliDaemonTakeoverPrompt(int? Pid, int ActiveSessions, int TotalSessions);

/// <summary>
/// Minimal client for talking to a running <c>octopus daemon</c> over its per-user local control channel
/// (<c>octopus.sock</c> on Unix, <c>octopus-ctl-&lt;hash&gt;</c> Named Pipe on Windows) before Avalonia starts,
/// so Octopus Desktop can offer to stop the daemon cleanly and take over <c>~/.octopus/.lock</c>.
/// </summary>
internal static class CliDaemonBridge
{
    public const string DaemonRole = "cli-daemon";
    public const string DesktopRole = "desktop";

    public static CliDaemonTakeoverPrompt? TryQueryStatus(string dataDirectory, int timeoutMs = 800)
    {
        var reply = TryExchange(dataDirectory, "{\"method\":\"status\"}", timeoutMs);
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            {
                return null;
            }
            if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            int? pid = status.TryGetProperty("pid", out var pidProp) && pidProp.ValueKind == JsonValueKind.Number
                ? pidProp.GetInt32()
                : null;
            var active = status.TryGetProperty("activeSessionCount", out var activeProp) && activeProp.ValueKind == JsonValueKind.Number
                ? activeProp.GetInt32()
                : 0;
            var total = status.TryGetProperty("sessionCount", out var totalProp) && totalProp.ValueKind == JsonValueKind.Number
                ? totalProp.GetInt32()
                : 0;
            return new CliDaemonTakeoverPrompt(pid, active, total);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryRequestStop(string dataDirectory, int timeoutMs = 1500)
    {
        var reply = TryExchange(dataDirectory, "{\"method\":\"stop\"}", timeoutMs);
        if (string.IsNullOrWhiteSpace(reply))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Prompts the user natively (before Avalonia initializes) to confirm stopping the background CLI daemon
    /// and all of its running sessions so Octopus Desktop can take over the shared data directory.
    /// </summary>
    public static bool PromptNativeTakeover(CliDaemonTakeoverPrompt info)
    {
        var sessionSummary = info.ActiveSessions > 0
            ? $"There are {info.ActiveSessions} active terminal/agent session(s) running in the background CLI daemon (PID {info.Pid?.ToString() ?? "unknown"})."
            : $"The Octopus CLI background daemon (PID {info.Pid?.ToString() ?? "unknown"}) is currently running.";
        var message = $"{sessionSummary}\n\nStop the background daemon (this will end its active sessions) and open Octopus Desktop?";

        if (OperatingSystem.IsWindows())
        {
            const uint mbYesNo = 0x00000004;
            const uint mbIconWarning = 0x00000030;
            const int idYes = 6;
            return MessageBoxW(0, message, "Octopus", mbYesNo | mbIconWarning) == idYes;
        }

        if (OperatingSystem.IsMacOS())
        {
            var escaped = message.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
            var script = $"button returned of (display dialog \"{escaped}\" with title \"Octopus\" buttons {{\"Cancel\", \"Stop Daemon & Open\"}} default button \"Stop Daemon & Open\" with icon caution)";
            return TryRunDialog("osascript", ["-e", script], out var output)
                && output.Contains("Stop Daemon & Open", StringComparison.Ordinal);
        }

        if (OperatingSystem.IsLinux())
        {
            if (TryRunDialog("zenity", ["--question", "--title=Octopus", $"--text={message}", "--ok-label=Stop Daemon & Open", "--cancel-label=Cancel"], out _))
            {
                return true;
            }
            if (TryRunDialog("kdialog", ["--title", "Octopus", "--yesno", message], out _))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryExchange(string dataDirectory, string jsonLine, int timeoutMs)
    {
        try
        {
            var fullDir = Path.GetFullPath(dataDirectory);
            if (OperatingSystem.IsWindows())
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullDir.ToLowerInvariant()));
                var pipeName = "octopus-ctl-" + Convert.ToHexStringLower(hash.AsSpan(0, 8));
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                pipe.Connect(timeoutMs);
                return ExchangeLine(pipe, jsonLine);
            }

            var socketPath = Path.Combine(fullDir, "octopus.sock");
            if (!File.Exists(socketPath))
            {
                return null;
            }

            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.ReceiveTimeout = timeoutMs;
            socket.SendTimeout = timeoutMs;
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            using var stream = new NetworkStream(socket, ownsSocket: false);
            return ExchangeLine(stream, jsonLine);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ExchangeLine(Stream stream, string jsonLine)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        writer.WriteLine(jsonLine);
        writer.Flush();
        return reader.ReadLine();
    }

    private static bool TryRunDialog(string tool, IReadOnlyList<string> args, out string stdout)
    {
        stdout = "";
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }
            stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(60_000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
}
