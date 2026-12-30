using Octopus.Core.SystemMetrics;
using Octopus.Platform.SystemMetrics;

namespace Octopus.Platform.Tests;

public sealed class LocalSystemMetricsCollectorTests
{
    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> handler) : IProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments)> Invocations { get; } = [];

        public Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            lock (Invocations)
            {
                Invocations.Add((fileName, args));
            }

            return Task.FromResult(handler(fileName, args));
        }

        public Task<ProcessResult> RunWithInputAsync(
            string fileName,
            IEnumerable<string> arguments,
            ReadOnlyMemory<byte> input,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, "", "", false));
    }

    [Fact]
    public void ParsePsCommOutput_extracts_untruncated_names_including_paths_with_spaces()
    {
        const string commOutput = """
                1 /sbin/launchd
              217 /Users/token/.dotnet/dotnet
              542 /System/Library/Frameworks/CoreServices.framework/Versions/A/Frameworks/FSEvents.framework/Versions/A/Support/fseventsd
              890 /Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Helper (Renderer).app/Contents/MacOS/Google Chrome Helper (Renderer)
              999 (kernel_task)
             1001 -zsh
            """;

        var map = LocalSystemMetricsCollector.ParsePsCommOutput(commOutput);

        Assert.Equal("launchd", map[1]);
        Assert.Equal("dotnet", map[217]);
        Assert.Equal("fseventsd", map[542]);
        Assert.Equal("Google Chrome Helper (Renderer)", map[890]);
        Assert.Equal("(kernel_task)", map[999]);
        Assert.Equal("-zsh", map[1001]);
    }

    [Fact]
    public void ParsePsOutput_merges_full_comm_by_pid_when_macos_ps_truncates_comm()
    {
        // Simulates macOS ps where non-final comm= is truncated to 16 chars (e.g. "/Users/token/.do", "/System/Library/", "Mo").
        const string procOutput = """
              217     1 token            S     42.5  3.2  69600 /Users/token/.do /Users/token/.dotnet/dotnet build
              542     1 root             Ss    15.0  0.5  10240 /System/Library/ /System/Library/Frameworks/CoreServices.framework/Versions/A/Frameworks/FSEvents.framework/Versions/A/Support/fseventsd
              890     1 token            S     68.1  8.4 512000 /Applications/Go /Applications/Google Chrome.app/Contents/MacOS/Google Chrome Helper (Renderer) --type=renderer
              910     1 token            S      5.0  1.0  20480 /opt/tools/Ha    /opt/tools/HarmonyHelper --serve
              950     1 token            S      1.2  0.2   4096 /usr/bin/short   /usr/bin/short --flag
            """;
        const string commOutput = """
              217 /Users/token/.dotnet/dotnet
              542 /System/Library/Frameworks/CoreServices.framework/Versions/A/Frameworks/FSEvents.framework/Versions/A/Support/fseventsd
              890 /Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Helper (Renderer).app/Contents/MacOS/Google Chrome Helper (Renderer)
              910 /opt/tools/HarmonyHelper
            """;

        var commByPid = LocalSystemMetricsCollector.ParsePsCommOutput(commOutput);
        var processes = LocalSystemMetricsCollector.ParsePsOutput(procOutput, commByPid);

        Assert.Equal(5, processes.Count);
        Assert.Equal("dotnet", processes.Single(static p => p.Pid == 217).Name);
        Assert.Equal("fseventsd", processes.Single(static p => p.Pid == 542).Name);
        Assert.Equal("Google Chrome Helper (Renderer)", processes.Single(static p => p.Pid == 890).Name);
        Assert.Equal("HarmonyHelper", processes.Single(static p => p.Pid == 910).Name);
        // PID absent from comm map gracefully falls back to the main ps output.
        Assert.Equal("short", processes.Single(static p => p.Pid == 950).Name);
    }

    [Fact]
    public async Task CollectAsync_merges_macos_pid_comm_query_for_local_processes()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var runner = new FakeProcessRunner((fileName, args) =>
        {
            if (fileName == "ps" && args is ["-axo", "pid=,comm="])
            {
                return new ProcessResult(
                    0,
                    "217 /Users/token/.dotnet/dotnet\n542 /System/Library/Frameworks/CoreServices.framework/Support/fseventsd\n",
                    "",
                    false);
            }

            if (fileName == "ps" && args is ["-axo", "pid=,ppid=,user=,state=,%cpu=,%mem=,rss=,comm=,args="])
            {
                return new ProcessResult(
                    0,
                    "  217     1 token S 55.2 2.1 102400 /Users/token/.do /Users/token/.dotnet/dotnet run\n"
                    + "  542     1 root  Ss 12.0 0.4  20480 /System/Library/ /System/Library/Frameworks/CoreServices.framework/Support/fseventsd\n",
                    "",
                    false);
            }

            return new ProcessResult(0, "", "", false);
        });

        var collector = new LocalSystemMetricsCollector(runner);
        var snapshot = await collector.CollectAsync(
            new SystemMetricsRequest
            {
                IncludeCpu = false,
                IncludeMemory = false,
                IncludeDisk = false,
                IncludeNetwork = false,
                IncludeProcesses = true,
                ProcessLimit = 20,
            },
            ct);

        Assert.Contains(runner.Invocations, static i => i.FileName == "ps" && i.Arguments.SequenceEqual(["-axo", "pid=,comm="]));
        Assert.Contains(runner.Invocations, static i => i.FileName == "ps" && i.Arguments.SequenceEqual(["-axo", "pid=,ppid=,user=,state=,%cpu=,%mem=,rss=,comm=,args="]));
        Assert.NotNull(snapshot.Processes);
        Assert.Equal("dotnet", snapshot.Processes!.Single(static p => p.Pid == 217).Name);
        Assert.Equal("fseventsd", snapshot.Processes!.Single(static p => p.Pid == 542).Name);
    }
}
