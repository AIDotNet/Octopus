using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using Octopus.App.Platform;
using Octopus.App.Services;
using Octopus.Runtime.Diagnostics;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class CrashLoggingTests
{
    [Fact]
    public void AttachRoot_writes_recovered_crash_log_for_component_build_exception_and_is_idempotent()
    {
        using var logDir = new TempLogDir();
        AwCrashLog.ResetDeduplicationForTests();
        CrashBreadcrumbs.ResetForTests();
        AwCrashLog.RecordBreadcrumb("test:ui-build", "starting");

        using var session = AwTestApp.Fresh();
        var window = (HeadlessWindow)session.Platform.CreateWindow(new WindowOptions
        {
            Title = "CrashLog Test",
            Size = new Size(400, 300),
        });
        using var host = new UIHost(window, session.Renderer, session.TextEngine, session.Platform.Dispatcher, session.Platform.HeadlessSettings);

        Assert.True(AwCrashLog.AttachRoot(host.Root, logDir.Path));
        Assert.False(AwCrashLog.AttachRoot(host.Root, logDir.Path));

        host.Mount(new ThrowingBuildComponent());
        window.Show();
        host.RequestFrame();
        session.PumpFrames(2);

        var crashFiles = Directory.GetFiles(logDir.Path, "crash-*.log");
        Assert.Single(crashFiles);

        var content = File.ReadAllText(crashFiles[0]);
        Assert.Contains("Source: UIRoot.Build (ThrowingBuildComponent) (recovered)", content, StringComparison.Ordinal);
        Assert.Contains("IsTerminating: False", content, StringComparison.Ordinal);
        Assert.Contains("Simulated build failure", content, StringComparison.Ordinal);
        Assert.Contains("test:ui-build: starting", content, StringComparison.Ordinal);
    }

    [Fact]
    public void HandleUiError_writes_terminating_crash_and_rethrows_fatal_exception()
    {
        using var logDir = new TempLogDir();
        AwCrashLog.ResetDeduplicationForTests();

        var fatal = new OutOfMemoryException("Simulated fatal OOM");
        var thrown = Assert.Throws<OutOfMemoryException>(() =>
            AwCrashLog.HandleUiError(new UIError(fatal, component: null, ErrorPhase.EventHandler), logDir.Path));

        Assert.Same(fatal, thrown);
        var crashFiles = Directory.GetFiles(logDir.Path, "crash-*.log");
        Assert.Single(crashFiles);

        var content = File.ReadAllText(crashFiles[0]);
        Assert.Contains("Source: UIRoot.EventHandler", content, StringComparison.Ordinal);
        Assert.Contains("IsTerminating: True", content, StringComparison.Ordinal);
        Assert.Contains("Simulated fatal OOM", content, StringComparison.Ordinal);
    }

    [Fact]
    public void AwUiDispatcher_Post_writes_crash_log_instead_of_escaping_into_platform_drain()
    {
        using var logDir = new TempLogDir();
        AwCrashLog.ResetDeduplicationForTests();

        var manual = new ManualQueueDispatcher();
        var dispatcher = new AwUiDispatcher(
            manual,
            onPostException: ex => AwCrashLog.HandleDispatcherException("Dispatcher.Post", ex, logDir.Path));

        var secondRan = false;
        dispatcher.Post(() => throw new InvalidOperationException("Posted callback failed"));
        dispatcher.Post(() => secondRan = true);

        manual.DrainAll();

        Assert.True(secondRan);
        var crashFiles = Directory.GetFiles(logDir.Path, "crash-*.log");
        Assert.Single(crashFiles);

        var content = File.ReadAllText(crashFiles[0]);
        Assert.Contains("Source: Dispatcher.Post (recovered)", content, StringComparison.Ordinal);
        Assert.Contains("Posted callback failed", content, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteUnobserved_uses_custom_source_and_includes_breadcrumbs()
    {
        using var logDir = new TempLogDir();
        CrashBreadcrumbs.ResetForTests();
        AwCrashLog.RecordBreadcrumb("window:created", "main");

        var path = AwCrashLog.WriteUnobserved(
            new IOException("Disk full during shutdown"),
            directory: logDir.Path,
            source: "OctopusAwApplication.OnExit");

        Assert.NotNull(path);
        var content = File.ReadAllText(path!);
        Assert.Contains("Source: OctopusAwApplication.OnExit", content, StringComparison.Ordinal);
        Assert.Contains("Disk full during shutdown", content, StringComparison.Ordinal);
        Assert.Contains("window:created: main", content, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallStderrMirror_persists_stderr_lines_without_duplicating_WriteCrash()
    {
        using var logDir = new TempLogDir();
        AwCrashLog.ResetDeduplicationForTests();

        var previousError = Console.Error;
        using var capturedInner = new StringWriter();
        Console.SetError(capturedInner);
        try
        {
            Assert.True(CrashLogCore.InstallStderrMirror(logDir.Path));
            Assert.False(CrashLogCore.InstallStderrMirror(logDir.Path));

            Console.Error.WriteLine("[AwAUI.MacOS] Unhandled exception in native callback: boom");
            Console.Error.Write("partial-line");
            CrashLogCore.FlushStderrMirror();

            var crashPath = CrashLogCore.WriteCrash("UnitTest", new InvalidOperationException("Crash report"), isTerminating: false, logDir.Path);
            Assert.NotNull(crashPath);
            CrashLogCore.FlushStderrMirror();

            var stderrPath = Path.Combine(logDir.Path, "stderr.log");
            Assert.True(File.Exists(stderrPath));
            var stderrLog = File.ReadAllText(stderrPath);
            Assert.Contains("[AwAUI.MacOS] Unhandled exception in native callback: boom", stderrLog, StringComparison.Ordinal);
            Assert.Contains("partial-line", stderrLog, StringComparison.Ordinal);
            Assert.DoesNotContain("[Octopus] Crash log written to", stderrLog, StringComparison.Ordinal);

            var innerText = capturedInner.ToString();
            Assert.Contains("[AwAUI.MacOS] Unhandled exception in native callback: boom", innerText, StringComparison.Ordinal);
            Assert.Contains("[Octopus] Crash log written to", innerText, StringComparison.Ordinal);
        }
        finally
        {
            CrashLogCore.UninstallStderrMirror();
            Console.SetError(previousError);
        }
    }

    private sealed partial class ThrowingBuildComponent : Component
    {
        protected override Node Build() => throw new InvalidOperationException("Simulated build failure");
    }

    private sealed class ManualQueueDispatcher : IDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public bool CheckAccess() => true;

        public void Post(Action action) => _queue.Enqueue(action);

        public void DrainAll()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class TempLogDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "octopus-crashlog-tests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
