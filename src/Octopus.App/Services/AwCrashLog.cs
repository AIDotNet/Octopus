using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using AwAUI.UI;
using Octopus.Runtime.Diagnostics;

namespace Octopus.App.Services;

/// <summary>
/// Desktop crash and unhandled-exception logger for the AwAUI host.
/// Delegates file writing, rotation, deduplication, and burst-limiting to <see cref="CrashLogCore"/>,
/// and bridges AwAUI <see cref="UIRoot.UnhandledError"/> and <c>Dispatcher.Post</c> exceptions into the log directory.
/// </summary>
public static class AwCrashLog
{
    private static readonly ConditionalWeakTable<UIRoot, object> AttachedRoots = new();

    public static bool IsInstalled => CrashLogCore.IsInstalled;

    public static bool HasWrittenTerminatingCrash => CrashLogCore.HasWrittenTerminatingCrash;

    public static string ResolveLogDirectory(string? dataDirOverride = null, string? homeOverride = null) =>
        CrashLogCore.ResolveLogDirectory(dataDirOverride, homeOverride);

    public static bool Install(string? directory = null) =>
        CrashLogCore.Install(directory, out _);

    public static bool InstallStderrMirror(string? directory = null) =>
        CrashLogCore.InstallStderrMirror(directory);

    public static void FlushStderrMirror() =>
        CrashLogCore.FlushStderrMirror();

    public static void RecordBreadcrumb(string category, string? detail = null) =>
        CrashLogCore.RecordBreadcrumb(category, detail);

    /// <summary>
    /// Subscribes to <see cref="UIRoot.UnhandledError"/> once per root instance so component build, lifecycle,
    /// effect, and UI event exceptions are persisted to crash logs instead of being swallowed by platform callbacks.
    /// </summary>
    public static bool AttachRoot(UIRoot root, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!AttachedRoots.TryAdd(root, new object()))
        {
            return false;
        }

        root.UnhandledError += error => HandleUiError(error, directory);
        return true;
    }

    public static void HandleUiError(UIError error, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        var componentName = error.Component?.GetType().Name;
        var source = string.IsNullOrEmpty(componentName)
            ? $"UIRoot.{error.Phase}"
            : $"UIRoot.{error.Phase} ({componentName})";

        HandleDispatcherException(source, error.Exception, directory);
    }

    public static void HandleDispatcherException(string source, Exception exception, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!ShouldRecover(exception))
        {
            _ = WriteCrash(source, exception, isTerminating: true, directory: directory);
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        _ = WriteRecovered(source, exception, directory: directory);
    }

    public static string? WriteCrash(
        string source,
        object? exceptionObject,
        bool isTerminating,
        string? directory = null,
        DateTimeOffset? now = null,
        bool writeStderr = true) =>
        CrashLogCore.WriteCrash(source, exceptionObject, isTerminating, directory, now, writeStderr);

    public static string? WriteUnobserved(
        Exception exception,
        string? directory = null,
        DateTimeOffset? now = null,
        string? source = null) =>
        CrashLogCore.WriteUnobserved(exception, directory, now, source);

    public static bool ShouldRecover(Exception exception) =>
        CrashLogCore.ShouldRecover(exception);

    public static string? WriteRecovered(string source, Exception exception, string? directory = null) =>
        CrashLogCore.WriteRecovered(source, exception, directory);

    public static int RunGuardedMainLoop(
        Action<CancellationToken> runLoop,
        CancellationToken cancellationToken,
        string source = "Dispatcher.MainLoop",
        string? directory = null,
        Func<Exception, bool>? shouldRecover = null) =>
        CrashLogCore.RunGuardedMainLoop(runLoop, cancellationToken, source, directory, shouldRecover);

    internal static void ResetDeduplicationForTests() => CrashLogCore.ResetDeduplicationForTests();

    internal static bool TryTakeRecoveredLogSlot(long nowMs, out int suppressed) =>
        CrashLogCore.TryTakeRecoveredLogSlot(nowMs, out suppressed);
}
