using System.Diagnostics;
using System.Text;
using Octopus.Core.Common;
using Octopus.Platform;

namespace Octopus.App.Services;

/// <summary>
/// Prevents launching two Octopus desktop instances against the same data directory.
/// Holds an OS-level exclusive file lock (<c>&lt;DataDirectory&gt;/.lock</c>) for the lifetime of the primary process,
/// automatically released by the kernel on normal exit or crash. Secondary launches forward any <c>octopus://</c>
/// URI or an activation ping to the running instance and exit immediately.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string LockFileName = ".lock";
    private static readonly TimeSpan DefaultRetryDuration = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(50);

    private FileStream? _stream;

    private SingleInstanceGuard(FileStream stream, string lockFilePath)
    {
        _stream = stream;
        LockFilePath = lockFilePath;
    }

    public string LockFilePath { get; }

    /// <summary>
    /// Resolves the active data directory (<c>OCTOPUS_DATA_DIR</c> when set, otherwise <c>&lt;home&gt;/.octopus</c>).
    /// </summary>
    public static string ResolveDataDirectory(string? dataDirOverride = null, string? homeOverride = null)
    {
        var isolated = dataDirOverride ?? Environment.GetEnvironmentVariable(FixedAppPaths.Variable);
        if (!string.IsNullOrWhiteSpace(isolated))
        {
            return Path.GetFullPath(isolated);
        }
        return ResolveDefaultDataDirectory(homeOverride);
    }

    /// <summary>Resolves the default per-user data directory (<c>&lt;home&gt;/.octopus</c>).</summary>
    public static string ResolveDefaultDataDirectory(string? homeOverride = null)
    {
        var home = ResolveHome(homeOverride);
        return Path.GetFullPath(Path.Combine(home, ".octopus"));
    }

    /// <summary>
    /// Attempts to claim single-instance ownership for the resolved data directory.
    /// Returns <c>true</c> when this process is the primary instance (with <paramref name="guard"/> to keep alive
    /// until process exit, or <c>null</c> if locking failed open due to an inaccessible path).
    /// Returns <c>false</c> when another instance is already running, after forwarding any <c>octopus://</c> URI or
    /// window activation signal to it.
    /// </summary>
    public static bool TryAcquireOrForward(
        string[] args,
        out SingleInstanceGuard? guard,
        string? dataDirOverride = null,
        string? homeOverride = null,
        string? pipeNameOverride = null,
        TimeSpan? retryDuration = null,
        Func<CliDaemonTakeoverPrompt, bool>? confirmDaemonTakeover = null)
    {
        var dataDir = ResolveDataDirectory(dataDirOverride, homeOverride);
        var lockPath = Path.Combine(dataDir, LockFileName);
        var pipeName = pipeNameOverride ?? ProtocolActivation.ResolvePipeName(dataDirOverride, homeOverride);
        var uri = ProtocolActivation.TryParseProtocolUri(args);

        var attempt = TryAcquireLock(lockPath);
        if (attempt.Outcome == LockOutcome.Acquired)
        {
            guard = attempt.Guard;
            StartupTrace.Log("single-instance:acquired", lockPath);
            return true;
        }
        if (attempt.Outcome == LockOutcome.Unavailable)
        {
            guard = null;
            return true;
        }

        // If the CLI daemon owns this data directory, prompt to stop it and take over cleanly instead of
        // trying to forward a desktop activation ping that the daemon does not listen to (design/cli/01 §3.3).
        if (TryHandleCliDaemonHolder(args, dataDir, lockPath, confirmDaemonTakeover, out guard))
        {
            return guard is not null;
        }

        if (TryNotifyRunningInstance(uri, pipeName, timeoutMs: 400))
        {
            guard = null;
            return false;
        }

        // Another instance is either still booting up (pipe not listening yet) or shutting down (about to release lock).
        var budget = retryDuration ?? DefaultRetryDuration;
        if (budget > TimeSpan.Zero)
        {
            var deadline = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
            while (Stopwatch.GetTimestamp() < deadline)
            {
                Thread.Sleep(RetryInterval);

                attempt = TryAcquireLock(lockPath);
                if (attempt.Outcome == LockOutcome.Acquired)
                {
                    guard = attempt.Guard;
                    StartupTrace.Log("single-instance:acquired-after-wait", lockPath);
                    return true;
                }
                if (attempt.Outcome == LockOutcome.Unavailable)
                {
                    guard = null;
                    return true;
                }

                if (TryNotifyRunningInstance(uri, pipeName, timeoutMs: 150))
                {
                    guard = null;
                    return false;
                }
            }
        }

        StartupTrace.Log("main:already-running-no-ipc", lockPath);
        guard = null;
        return false;
    }

    public void Dispose()
    {
        // Release the OS file lock by closing the handle; intentionally leave .lock in place to avoid Unix flock unlink races.
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is null)
        {
            return;
        }
        try
        {
            var infoPath = LockFilePath + ".info";
            if (File.Exists(infoPath))
            {
                File.Delete(infoPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        stream.Dispose();
    }

    internal static (int? Pid, string Role)? ReadLockHolder(string lockPath)
    {
        foreach (var candidate in new[] { lockPath + ".info", lockPath })
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var text = reader.ReadToEnd();
                int? pid = null;
                var role = CliDaemonBridge.DesktopRole;
                foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (rawLine.StartsWith("pid=", StringComparison.OrdinalIgnoreCase) && int.TryParse(rawLine[4..], out var parsedPid))
                    {
                        pid = parsedPid;
                    }
                    else if (rawLine.StartsWith("role=", StringComparison.OrdinalIgnoreCase))
                    {
                        role = rawLine[5..].Trim();
                    }
                    else if (pid is null && int.TryParse(rawLine, out var legacyPid))
                    {
                        pid = legacyPid;
                    }
                }
                return (pid, role);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    private static bool TryHandleCliDaemonHolder(
        string[] args,
        string dataDir,
        string lockPath,
        Func<CliDaemonTakeoverPrompt, bool>? confirmDaemonTakeover,
        out SingleInstanceGuard? guard)
    {
        guard = null;
        var holder = ReadLockHolder(lockPath);
        if (holder is null || !string.Equals(holder.Value.Role, CliDaemonBridge.DaemonRole, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var status = CliDaemonBridge.TryQueryStatus(dataDir) ?? new CliDaemonTakeoverPrompt(holder.Value.Pid, 0, 0);
        var autoTakeover = args.Any(static a => string.Equals(a, "--takeover", StringComparison.Ordinal));
        var confirmed = autoTakeover || (confirmDaemonTakeover ?? CliDaemonBridge.PromptNativeTakeover)(status);
        if (!confirmed)
        {
            StartupTrace.Log("single-instance:daemon-takeover-cancelled", status.Pid?.ToString() ?? "unknown");
            return true;
        }

        StartupTrace.Log("single-instance:daemon-takeover-requested", status.Pid?.ToString() ?? "unknown");
        _ = CliDaemonBridge.TryRequestStop(dataDir);

        var deadline = Stopwatch.GetTimestamp() + (long)(5.0 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            Thread.Sleep(RetryInterval);
            var retry = TryAcquireLock(lockPath);
            if (retry.Outcome == LockOutcome.Acquired)
            {
                guard = retry.Guard;
                StartupTrace.Log("single-instance:daemon-takeover-acquired", lockPath);
                return true;
            }
        }

        StartupTrace.Log("single-instance:daemon-takeover-timeout", lockPath);
        return true;
    }

    private static bool TryNotifyRunningInstance(Uri? uri, string pipeName, int timeoutMs)
    {
        if (uri is not null && ProtocolActivation.TryForwardToRunningInstance(uri, pipeName, timeoutMs))
        {
            StartupTrace.Log("main:forwarded-protocol", DeepLinkRedactor.RedactUri(uri));
            return true;
        }
        if (uri is null && ProtocolActivation.TryActivateRunningInstance(pipeName, timeoutMs))
        {
            StartupTrace.Log("main:activated-running-instance");
            return true;
        }
        return false;
    }

    private static LockAttempt TryAcquireLock(string lockPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                stream.SetLength(0);
                var pidBytes = Encoding.UTF8.GetBytes($"pid={Environment.ProcessId}\nrole={CliDaemonBridge.DesktopRole}\n");
                stream.Write(pidBytes, 0, pidBytes.Length);
                stream.Flush();
                try
                {
                    File.WriteAllBytes(lockPath + ".info", pidBytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                return new LockAttempt(LockOutcome.Acquired, new SingleInstanceGuard(stream, lockPath));
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or PathTooLongException or NotSupportedException or ArgumentException)
        {
            StartupTrace.LogException("single-instance:lock-unavailable", ex);
            return new LockAttempt(LockOutcome.Unavailable, null);
        }
        catch (IOException)
        {
            return new LockAttempt(LockOutcome.LockedByOther, null);
        }
    }

    private static string ResolveHome(string? homeOverride)
    {
        if (!string.IsNullOrWhiteSpace(homeOverride))
        {
            return homeOverride;
        }
        if (OperatingSystem.IsWindows())
        {
            var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            return !string.IsNullOrWhiteSpace(userProfile)
                ? userProfile
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        return Environment.GetEnvironmentVariable("HOME")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private enum LockOutcome
    {
        Acquired,
        LockedByOther,
        Unavailable,
    }

    private readonly record struct LockAttempt(LockOutcome Outcome, SingleInstanceGuard? Guard);
}
