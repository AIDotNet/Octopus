using System.Diagnostics;
using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SingleInstanceGuardTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-single-instance-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void TryAcquireOrForward_acquires_lock_and_blocks_second_attempt_until_disposed()
    {
        var dataDir = Path.Combine(_root, "data");
        var pipe = "oct-t-" + Guid.NewGuid().ToString("N")[..8];

        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var first, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.Zero));
        Assert.NotNull(first);
        Assert.True(File.Exists(first!.LockFilePath));

        Assert.False(SingleInstanceGuard.TryAcquireOrForward([], out var second, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.Zero));
        Assert.Null(second);

        first.Dispose();

        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var third, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.Zero));
        Assert.NotNull(third);
        third!.Dispose();
    }

    [Fact]
    public void TryAcquireOrForward_allows_distinct_data_directories_side_by_side()
    {
        var dataDirA = Path.Combine(_root, "data-a");
        var dataDirB = Path.Combine(_root, "data-b");
        var pipeA = "oct-t-" + Guid.NewGuid().ToString("N")[..8];
        var pipeB = "oct-t-" + Guid.NewGuid().ToString("N")[..8];

        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var guardA, dataDirOverride: dataDirA, pipeNameOverride: pipeA, retryDuration: TimeSpan.Zero));
        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var guardB, dataDirOverride: dataDirB, pipeNameOverride: pipeB, retryDuration: TimeSpan.Zero));
        Assert.NotNull(guardA);
        Assert.NotNull(guardB);

        guardA!.Dispose();
        guardB!.Dispose();
    }

    [Fact]
    public async Task TryAcquireOrForward_activates_running_instance_when_second_launch_has_no_uri()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(_root, "data");
        var pipe = "oct-t-" + Guid.NewGuid().ToString("N")[..8];
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var guard, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.Zero));
        using var _ = guard;
        using var server = ProtocolActivation.StartServer(_ => { }, () => activated.TrySetResult(), pipe);

        Assert.False(SingleInstanceGuard.TryAcquireOrForward([], out var second, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.FromSeconds(1)));
        Assert.Null(second);

        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task TryAcquireOrForward_forwards_protocol_uri_to_running_instance()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(_root, "data");
        var pipe = "oct-t-" + Guid.NewGuid().ToString("N")[..8];
        var received = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activatedCount = 0;

        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var guard, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.Zero));
        using var _ = guard;
        using var server = ProtocolActivation.StartServer(
            uri => received.TrySetResult(uri),
            () => Interlocked.Increment(ref activatedCount),
            pipe);

        Assert.False(SingleInstanceGuard.TryAcquireOrForward(["octopus://auth-done"], out var second, dataDirOverride: dataDir, pipeNameOverride: pipe, retryDuration: TimeSpan.FromSeconds(1)));
        Assert.Null(second);

        var uri = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("octopus", uri.Scheme);
        Assert.Equal("auth-done", uri.Host);
        Assert.Equal(0, Volatile.Read(ref activatedCount));
    }

    [Fact]
    public void ResolvePipeName_uses_default_for_default_data_dir_and_distinct_name_for_isolated_dir()
    {
        var home = Path.Combine(_root, "home");
        var defaultPipe = ProtocolActivation.ResolvePipeName(dataDirOverride: "", homeOverride: home);
        var explicitDefaultPipe = ProtocolActivation.ResolvePipeName(dataDirOverride: Path.Combine(home, ".octopus"), homeOverride: home);
        var isolatedA = ProtocolActivation.ResolvePipeName(dataDirOverride: Path.Combine(_root, "iso-a"), homeOverride: home);
        var isolatedB = ProtocolActivation.ResolvePipeName(dataDirOverride: Path.Combine(_root, "iso-b"), homeOverride: home);

        Assert.Equal(ProtocolActivation.DefaultPipeName, defaultPipe);
        Assert.Equal(ProtocolActivation.DefaultPipeName, explicitDefaultPipe);
        Assert.NotEqual(ProtocolActivation.DefaultPipeName, isolatedA);
        Assert.NotEqual(isolatedA, isolatedB);
        Assert.Equal(isolatedA, ProtocolActivation.ResolvePipeName(dataDirOverride: Path.Combine(_root, "iso-a") + Path.DirectorySeparatorChar, homeOverride: home));
    }

    [Fact]
    public async Task Second_app_process_detects_lock_activates_primary_and_exits_zero()
    {
        var ct = TestContext.Current.CancellationToken;
        var home = Directory.CreateDirectory(Path.Combine(_root, "proc-home")).FullName;
        var dataDir = Path.Combine(_root, "proc-data");
        var pipeName = ProtocolActivation.ResolvePipeName(dataDirOverride: dataDir, homeOverride: home);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.True(SingleInstanceGuard.TryAcquireOrForward([], out var guard, dataDirOverride: dataDir, homeOverride: home, pipeNameOverride: pipeName, retryDuration: TimeSpan.Zero));
        using var _ = guard;
        using var server = ProtocolActivation.StartServer(_ => { }, () => activated.TrySetResult(), pipeName);

        var appDll = typeof(Program).Assembly.Location;
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { appDll },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        start.Environment["OCTOPUS_DATA_DIR"] = dataDir;

        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.Equal(0, process.ExitCode);
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public void TryAcquireOrForward_detects_cli_daemon_role_and_honors_takeover_decision()
    {
        var dataDir = Directory.CreateDirectory(Path.Combine(_root, "daemon-data")).FullName;
        var lockPath = Path.Combine(dataDir, SingleInstanceGuard.LockFileName);
        var pipe = "oct-t-" + Guid.NewGuid().ToString("N")[..8];

        // Simulate a running CLI daemon holding .lock and writing .lock.info with role=cli-daemon.
        var daemonLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var infoBytes = System.Text.Encoding.UTF8.GetBytes("pid=99999\nrole=cli-daemon\n");
        daemonLock.Write(infoBytes);
        daemonLock.Flush();
        File.WriteAllBytes(lockPath + ".info", infoBytes);

        try
        {
            CliDaemonTakeoverPrompt? seenPrompt = null;

            // User declines takeover -> desktop exits cleanly without stealing the lock.
            Assert.False(SingleInstanceGuard.TryAcquireOrForward(
                [],
                out var declinedGuard,
                dataDirOverride: dataDir,
                pipeNameOverride: pipe,
                retryDuration: TimeSpan.Zero,
                confirmDaemonTakeover: prompt =>
                {
                    seenPrompt = prompt;
                    return false;
                }));
            Assert.Null(declinedGuard);
            Assert.NotNull(seenPrompt);
            Assert.Equal(99999, seenPrompt!.Pid);

            // User confirms takeover -> release simulated daemon lock asynchronously and verify desktop acquires it.
            Assert.True(SingleInstanceGuard.TryAcquireOrForward(
                [],
                out var acquiredGuard,
                dataDirOverride: dataDir,
                pipeNameOverride: pipe,
                retryDuration: TimeSpan.Zero,
                confirmDaemonTakeover: prompt =>
                {
                    Assert.Equal(99999, prompt.Pid);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(100);
                        daemonLock.Dispose();
                    });
                    return true;
                }));
            Assert.NotNull(acquiredGuard);
            acquiredGuard!.Dispose();
        }
        finally
        {
            daemonLock.Dispose();
        }
    }
}
