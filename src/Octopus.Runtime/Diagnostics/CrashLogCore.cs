using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Octopus.App.Services;
using Octopus.Platform;

namespace Octopus.Runtime.Diagnostics;

/// <summary>
/// Pure .NET crash and unhandled-exception logger shared by Desktop (<c>CrashLog</c>) and headless
/// <c>Octopus.Host</c> without any Avalonia/UI dependency.
/// </summary>
public static class CrashLogCore
{
    private const int MaxCrashFiles = 20;
    private const long MaxUnobservedLogBytes = 2 * 1024 * 1024;
    private const string CrashPrefix = "crash-";
    private const string CrashExtension = ".log";
    private const string UnobservedFileName = "unobserved.log";
    private const string UnobservedPreviousFileName = "unobserved.prev.log";
    private const string StderrFileName = "stderr.log";
    private const string StderrPreviousFileName = "stderr.prev.log";
    private const long MaxStderrLogBytes = 2 * 1024 * 1024;

    private const int RecoverLogBurstLimit = 20;
    private const long RecoverLogBurstWindowMs = 10_000;

    private static readonly Lock Gate = new();
    private static readonly Queue<long> RecoveredLoggedAt = new();
    private static int s_installed;
    private static int s_wroteTerminatingCrash;
    private static int s_recoveredSuppressed;
    private static string? s_directory;
    private static Exception? s_lastCrashException;
    private static TextWriter? s_originalStderr;
    private static StderrLogMirrorWriter? s_stderrMirror;

    public static bool IsInstalled => Volatile.Read(ref s_installed) != 0;

    public static bool HasWrittenTerminatingCrash => Volatile.Read(ref s_wroteTerminatingCrash) != 0;

    public static string AppVersion { get; } =
        (Assembly.GetEntryAssembly() ?? typeof(CrashLogCore).Assembly)
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? (Assembly.GetEntryAssembly() ?? typeof(CrashLogCore).Assembly).GetName().Version?.ToString()
        ?? "unknown";

    /// <summary>
    /// Directory where crash and unobserved-task logs are written.
    /// Uses <c>&lt;OCTOPUS_DATA_DIR&gt;/logs</c> when isolated, otherwise <c>~/.octopus/logs</c>.
    /// </summary>
    public static string ResolveLogDirectory(string? dataDirOverride = null, string? homeOverride = null)
    {
        var isolated = dataDirOverride ?? Environment.GetEnvironmentVariable(FixedAppPaths.Variable);
        if (!string.IsNullOrWhiteSpace(isolated))
        {
            return Path.Combine(Path.GetFullPath(isolated), "logs");
        }

        var home = homeOverride
            ?? (OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return Path.Combine(home, ".octopus", "logs");
    }

    /// <summary>
    /// Registers process-wide handlers for <see cref="AppDomain.UnhandledException"/> and
    /// <see cref="TaskScheduler.UnobservedTaskException"/>. Returns true on first install.
    /// </summary>
    public static bool Install(string? directory, out string resolvedDirectory)
    {
        resolvedDirectory = directory ?? ResolveLogDirectory();
        if (Interlocked.Exchange(ref s_installed, 1) != 0)
        {
            resolvedDirectory = s_directory ?? resolvedDirectory;
            return false;
        }
        s_directory = resolvedDirectory;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        return true;
    }

    /// <summary>
    /// Writes a standalone crash log file for <paramref name="exceptionObject"/> and returns its path, or null when
    /// the same exception instance was already recorded or writing failed. Never throws.
    /// </summary>
    public static string? WriteCrash(
        string source,
        object? exceptionObject,
        bool isTerminating,
        string? directory = null,
        DateTimeOffset? now = null,
        bool writeStderr = true)
    {
        try
        {
            var exception = exceptionObject as Exception;
            var timestamp = now ?? DateTimeOffset.Now;
            var targetDir = directory ?? s_directory ?? ResolveLogDirectory();

            lock (Gate)
            {
                if (exception is not null && ReferenceEquals(exception, s_lastCrashException))
                {
                    return null;
                }

                Directory.CreateDirectory(targetDir);
                var path = AllocateCrashPath(targetDir, timestamp);
                var report = FormatReport(source, exceptionObject, isTerminating, timestamp);
                File.WriteAllText(path, report, Encoding.UTF8);

                if (exception is not null)
                {
                    s_lastCrashException = exception;
                }
                if (isTerminating)
                {
                    Volatile.Write(ref s_wroteTerminatingCrash, 1);
                }

                PruneOldCrashFiles(targetDir);
                if (writeStderr)
                {
                    TryWriteStderr($"[Octopus] Crash log written to {path}{Environment.NewLine}{report}");
                }
                return path;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Appends an unobserved or background exception to <c>unobserved.log</c> (rotating when over 2 MB). Never throws.</summary>
    public static string? WriteUnobserved(
        Exception exception,
        string? directory = null,
        DateTimeOffset? now = null,
        string? source = null)
    {
        try
        {
            var timestamp = now ?? DateTimeOffset.Now;
            var targetDir = directory ?? s_directory ?? ResolveLogDirectory();
            var label = string.IsNullOrWhiteSpace(source) ? "TaskScheduler.UnobservedTaskException" : source;

            lock (Gate)
            {
                Directory.CreateDirectory(targetDir);
                var path = Path.Combine(targetDir, UnobservedFileName);
                RotateIfOversized(path, Path.Combine(targetDir, UnobservedPreviousFileName), MaxUnobservedLogBytes);
                var entry = FormatReport(label, exception, isTerminating: false, timestamp)
                    + Environment.NewLine + new string('-', 72) + Environment.NewLine;
                File.AppendAllText(path, entry, Encoding.UTF8);
                return path;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Records a single-line runtime breadcrumb in the lock-free ring buffer included in crash reports.</summary>
    public static void RecordBreadcrumb(string category, string? detail = null) =>
        CrashBreadcrumbs.Record(category, detail);

    /// <summary>
    /// Installs a tee on <see cref="Console.Error"/> so platform/native-callback stderr diagnostics (for example
    /// macOS AppKit callbacks or Win32 WndProc handlers) are persisted to <c>stderr.log</c> even when a GUI app
    /// runs without an attached terminal. Returns true on first install.
    /// </summary>
    public static bool InstallStderrMirror(string? directory = null)
    {
        try
        {
            lock (Gate)
            {
                if (s_stderrMirror is not null)
                {
                    return false;
                }

                var targetDir = directory ?? s_directory ?? ResolveLogDirectory();
                var original = Console.Error;
                var mirror = new StderrLogMirrorWriter(original, targetDir);
                s_originalStderr = original;
                s_stderrMirror = mirror;
                Console.SetError(mirror);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Flushes any buffered stderr line to <c>stderr.log</c>. Never throws.</summary>
    public static void FlushStderrMirror()
    {
        try
        {
            StderrLogMirrorWriter? mirror;
            lock (Gate)
            {
                mirror = s_stderrMirror;
            }

            mirror?.Flush();
        }
        catch
        {
        }
    }

    /// <summary>Restores <see cref="Console.Error"/> and flushes pending buffered stderr output. Intended for shutdown/tests.</summary>
    internal static void UninstallStderrMirror()
    {
        try
        {
            StderrLogMirrorWriter? mirror;
            TextWriter? original;
            lock (Gate)
            {
                mirror = s_stderrMirror;
                original = s_originalStderr;
                s_stderrMirror = null;
                s_originalStderr = null;
            }

            if (mirror is not null)
            {
                mirror.Flush();
                if (original is not null && ReferenceEquals(Console.Error, mirror))
                {
                    Console.SetError(original);
                }
            }
        }
        catch
        {
        }
    }

    public static void ResetDeduplicationForTests()
    {
        lock (Gate)
        {
            s_lastCrashException = null;
            Volatile.Write(ref s_wroteTerminatingCrash, 0);
            RecoveredLoggedAt.Clear();
            s_recoveredSuppressed = 0;
        }
    }

    public static bool ShouldRecover(Exception exception) =>
        exception is not (OutOfMemoryException or AccessViolationException or InvalidProgramException or BadImageFormatException);

    public static string? WriteRecovered(string source, Exception exception, string? directory = null)
    {
        if (!TryTakeRecoveredLogSlot(Environment.TickCount64, out var suppressed))
        {
            return null;
        }
        var label = suppressed > 0
            ? $"{source} (recovered; {suppressed} more suppressed before this)"
            : $"{source} (recovered)";
        return WriteCrash(label, exception, isTerminating: false, directory: directory);
    }

    public static int RunGuardedMainLoop(
        Action<CancellationToken> runLoop,
        CancellationToken cancellationToken,
        string source = "Dispatcher.MainLoop",
        string? directory = null,
        Func<Exception, bool>? shouldRecover = null)
    {
        var recover = shouldRecover ?? ShouldRecover;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                runLoop(cancellationToken);
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception ex) when (recover(ex))
            {
                WriteRecovered(source, ex, directory);
            }
            catch (Exception ex)
            {
                WriteCrash(source, ex, isTerminating: true, directory: directory);
                return 1;
            }
        }

        return 0;
    }

    public static bool TryTakeRecoveredLogSlot(long nowMs, out int suppressed)
    {
        lock (Gate)
        {
            while (RecoveredLoggedAt.Count > 0 && nowMs - RecoveredLoggedAt.Peek() > RecoverLogBurstWindowMs)
            {
                RecoveredLoggedAt.Dequeue();
            }
            if (RecoveredLoggedAt.Count >= RecoverLogBurstLimit)
            {
                s_recoveredSuppressed++;
                suppressed = 0;
                return false;
            }
            RecoveredLoggedAt.Enqueue(nowMs);
            suppressed = s_recoveredSuppressed;
            s_recoveredSuppressed = 0;
            return true;
        }
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        WriteCrash("AppDomain.UnhandledException", e.ExceptionObject, e.IsTerminating);

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteUnobserved(e.Exception);
        e.SetObserved();
    }

    private static string AllocateCrashPath(string directory, DateTimeOffset timestamp)
    {
        var stamp = timestamp.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var pid = Environment.ProcessId;
        var baseName = $"{CrashPrefix}{stamp}-{pid}";
        var candidate = Path.Combine(directory, baseName + CrashExtension);
        for (var i = 1; File.Exists(candidate); i++)
        {
            candidate = Path.Combine(directory, $"{baseName}-{i}{CrashExtension}");
        }
        return candidate;
    }

    private static string FormatReport(string source, object? exceptionObject, bool isTerminating, DateTimeOffset timestamp)
    {
        var thread = Thread.CurrentThread;
        var sb = new StringBuilder(1024);
        sb.AppendLine("Octopus Crash Report");
        sb.Append("Timestamp: ")
          .Append(timestamp.ToString("O", CultureInfo.InvariantCulture))
          .Append(" (UTC: ")
          .Append(timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
          .AppendLine(")");
        sb.Append("Source: ").AppendLine(source);
        sb.Append("IsTerminating: ").AppendLine(isTerminating ? "True" : "False");
        sb.Append("Version: ").AppendLine(AppVersion);
        sb.Append("PID: ").AppendLine(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        sb.Append("Thread: #").Append(thread.ManagedThreadId.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(thread.Name))
        {
            sb.Append(" (").Append(thread.Name).Append(')');
        }
        sb.Append(" [ThreadPool=").Append(thread.IsThreadPoolThread ? "True" : "False").AppendLine("]");
        sb.Append("OS: ")
          .Append(RuntimeInformation.OSDescription)
          .Append(" (")
          .Append(RuntimeInformation.ProcessArchitecture)
          .AppendLine(")");
        sb.Append("Runtime: ").AppendLine(RuntimeInformation.FrameworkDescription);

        if (exceptionObject is Exception ex)
        {
            sb.Append("ExceptionType: ").AppendLine(ex.GetType().FullName ?? ex.GetType().Name);
            sb.Append("HResult: 0x").AppendLine(ex.HResult.ToString("X8", CultureInfo.InvariantCulture));
            sb.Append("Message: ").AppendLine(ex.Message);
            sb.AppendLine();
            sb.AppendLine("StackTrace / Details:");
            sb.AppendLine(ex.ToString());
        }
        else
        {
            sb.Append("ExceptionObject: ").AppendLine(exceptionObject?.ToString() ?? "<null>");
        }

        sb.AppendLine();
        sb.AppendLine("Recent Breadcrumbs:");
        sb.AppendLine(CrashBreadcrumbs.FormatRecent());

        return sb.ToString();
    }

    private static void PruneOldCrashFiles(string directory)
    {
        try
        {
            var files = Directory.GetFiles(directory, CrashPrefix + "*" + CrashExtension);
            if (files.Length <= MaxCrashFiles) return;
            Array.Sort(files, StringComparer.Ordinal);
            var excess = files.Length - MaxCrashFiles;
            for (var i = 0; i < excess; i++)
            {
                try { File.Delete(files[i]); }
                catch { }
            }
        }
        catch { }
    }

    private static void RotateIfOversized(string path, string previousPath, long maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length >= maxBytes)
            {
                File.Move(path, previousPath, overwrite: true);
            }
        }
        catch { }
    }

    private static void TryWriteStderr(string text)
    {
        try
        {
            // Write to the underlying stderr so reports already persisted to crash-*.log are not duplicated into stderr.log.
            (s_originalStderr ?? Console.Error).WriteLine(text);
        }
        catch { }
    }

    internal sealed class StderrLogMirrorWriter : TextWriter
    {
        private const int MaxBufferedChars = 4096;

        private readonly Lock _gate = new();
        private readonly TextWriter _inner;
        private readonly string _directory;
        private readonly StringBuilder _lineBuffer = new(256);

        public StderrLogMirrorWriter(TextWriter inner, string directory)
        {
            _inner = inner;
            _directory = directory;
        }

        public override Encoding Encoding => _inner.Encoding;

        public override void Write(char value)
        {
            try { _inner.Write(value); }
            catch { }

            lock (_gate)
            {
                if (value == '\r')
                {
                    return;
                }

                if (value == '\n')
                {
                    FlushBufferLocked();
                    return;
                }

                _lineBuffer.Append(value);
                if (_lineBuffer.Length >= MaxBufferedChars)
                {
                    FlushBufferLocked();
                }
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            try { _inner.Write(buffer, index, count); }
            catch { }

            if (count <= 0)
            {
                return;
            }

            AppendSpan(buffer.AsSpan(index, count));
        }

        public override void Write(string? value)
        {
            try { _inner.Write(value); }
            catch { }

            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            AppendSpan(value.AsSpan());
        }

        public override void WriteLine()
        {
            try { _inner.WriteLine(); }
            catch { }

            lock (_gate)
            {
                FlushBufferLocked();
            }
        }

        public override void WriteLine(string? value)
        {
            try { _inner.WriteLine(value); }
            catch { }

            lock (_gate)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    AppendSpanLocked(value.AsSpan());
                }

                FlushBufferLocked();
            }
        }

        public override void Flush()
        {
            try { _inner.Flush(); }
            catch { }

            lock (_gate)
            {
                FlushBufferLocked();
            }
        }

        private void AppendSpan(ReadOnlySpan<char> span)
        {
            lock (_gate)
            {
                AppendSpanLocked(span);
            }
        }

        private void AppendSpanLocked(ReadOnlySpan<char> span)
        {
            var start = 0;
            for (var i = 0; i < span.Length; i++)
            {
                var ch = span[i];
                if (ch is '\r' or '\n')
                {
                    if (i > start)
                    {
                        _lineBuffer.Append(span[start..i]);
                    }

                    if (ch == '\n')
                    {
                        FlushBufferLocked();
                    }

                    start = i + 1;
                }
            }

            if (start < span.Length)
            {
                _lineBuffer.Append(span[start..]);
            }

            if (_lineBuffer.Length >= MaxBufferedChars)
            {
                FlushBufferLocked();
            }
        }

        private void FlushBufferLocked()
        {
            if (_lineBuffer.Length == 0)
            {
                return;
            }

            var line = _lineBuffer.ToString();
            _lineBuffer.Clear();
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_directory);
                var path = Path.Combine(_directory, StderrFileName);
                RotateIfOversized(path, Path.Combine(_directory, StderrPreviousFileName), MaxStderrLogBytes);
                var timestamp = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
                var entry = $"[{timestamp} pid={Environment.ProcessId}] {line}{Environment.NewLine}";
                File.AppendAllText(path, entry, Encoding.UTF8);
            }
            catch
            {
            }
        }
    }
}
