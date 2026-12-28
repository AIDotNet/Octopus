using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Octopus.Platform;

namespace Octopus.App.Services;

/// <summary>
/// Intercepts <c>SIGHUP</c> on Unix desktop hosts (macOS/Linux) so stray hangup signals from auxiliary
/// processes or launcher transitions do not terminate the GUI process with exit code 129.
/// Logs each received signal alongside recent sanitized helper launches from <see cref="ProcessLaunchLog"/>.
/// </summary>
public sealed class AwUnixSignalGuard : IDisposable
{
    private const string SignalLogFileName = "signals.log";
    private const long MaxSignalLogBytes = 1024 * 1024;

    private static readonly Lock FileGate = new();
    private readonly PosixSignalRegistration? _registration;
    private readonly string? _logDirectory;
    private int _sighupCount;
    private int _disposed;

    private AwUnixSignalGuard(string? logDirectory, bool registerSignal)
    {
        _logDirectory = logDirectory;
        if (registerSignal && !OperatingSystem.IsWindows())
        {
            try
            {
                _registration = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
                {
                    context.Cancel = true;
                    RecordSignal(context.Signal);
                });
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
            {
                _registration = null;
            }
        }
    }

    /// <summary>Number of <c>SIGHUP</c> signals intercepted by this guard instance.</summary>
    public int SighupCount => Volatile.Read(ref _sighupCount);

    public static AwUnixSignalGuard Install(string? logDirectory = null) =>
        new(logDirectory, registerSignal: true);

    internal void RecordSignal(PosixSignal signal, DateTimeOffset? now = null)
    {
        var count = Interlocked.Increment(ref _sighupCount);
        var timestamp = now ?? DateTimeOffset.Now;
        AwCrashLog.RecordBreadcrumb("signal", $"{signal} #{count}");

        var recent = ProcessLaunchLog.FormatRecentLaunches();
        var entry = FormatSignalEntry(signal, count, Environment.ProcessId, timestamp, recent);

        WriteSignalEntry(entry, _logDirectory);
        try
        {
            Console.Error.WriteLine($"[Octopus] Ignored {signal} (#{count}, pid={Environment.ProcessId}); desktop process continues running.");
        }
        catch
        {
            // Never throw from a POSIX signal callback.
        }
    }

    internal static string FormatSignalEntry(
        PosixSignal signal,
        int count,
        int pid,
        DateTimeOffset timestamp,
        string recentHelperLaunches)
    {
        var sb = new StringBuilder(256);
        sb.Append('[').Append(timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)).Append("] ")
            .Append("Ignored ").Append(signal)
            .Append(" (#").Append(count.ToString(CultureInfo.InvariantCulture))
            .Append(", pid=").Append(pid.ToString(CultureInfo.InvariantCulture)).AppendLine(")")
            .AppendLine("Recent helper commands:")
            .AppendLine(recentHelperLaunches)
            .AppendLine(new string('-', 72));
        return sb.ToString();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _registration?.Dispose();
    }

    private static void WriteSignalEntry(string entry, string? directory)
    {
        try
        {
            var targetDir = directory ?? AwCrashLog.ResolveLogDirectory();
            lock (FileGate)
            {
                Directory.CreateDirectory(targetDir);
                var path = Path.Combine(targetDir, SignalLogFileName);
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxSignalLogBytes)
                {
                    var prev = Path.Combine(targetDir, "signals.prev.log");
                    if (File.Exists(prev))
                    {
                        File.Delete(prev);
                    }
                    File.Move(path, prev);
                }
                File.AppendAllText(path, entry, Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never disrupt signal handling.
        }
    }
}
