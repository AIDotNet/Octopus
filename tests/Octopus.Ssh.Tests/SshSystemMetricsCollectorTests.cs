using Octopus.Core.SystemMetrics;
using Octopus.Platform;

namespace Octopus.Ssh.Tests;

public sealed class SshSystemMetricsCollectorTests
{
    private sealed class ScriptedRunner(string output) : IProcessRunner
    {
        public List<string> Scripts { get; } = [];

        public Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            Scripts.Add(arguments.Last());
            return Task.FromResult(new ProcessResult(0, output, "", false));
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
    public async Task CollectAsync_darwin_host_emits_proc_comm_section_and_merges_untruncated_process_names()
    {
        var ct = TestContext.Current.CancellationToken;
        const string sshOutput = """
            ===HOST===
            os=Darwin
            host=mac-mini
            arch=arm64
            kernel=24.3.0
            cores=10
            ===PROC===
              217     1 token            S     64.3  4.1 204800 /Users/token/.do /Users/token/.dotnet/dotnet test
              542     1 root             Ss    18.2  0.5  10240 /System/Library/ /System/Library/Frameworks/CoreServices.framework/Versions/A/Frameworks/FSEvents.framework/Versions/A/Support/fseventsd
              890     1 token            S     11.7  9.0 614400 /Applications/Mo /Applications/Monitor Studio.app/Contents/MacOS/Monitor Studio Helper
            ===PROC_COMM===
              217 /Users/token/.dotnet/dotnet
              542 /System/Library/Frameworks/CoreServices.framework/Versions/A/Frameworks/FSEvents.framework/Versions/A/Support/fseventsd
              890 /Applications/Monitor Studio.app/Contents/MacOS/Monitor Studio Helper
            """;

        var runner = new ScriptedRunner(sshOutput);
        var collector = new SshSystemMetricsCollector(runner, static () => []);

        var snapshot = await collector.CollectAsync(
            "mac-mini",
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

        var script = Assert.Single(runner.Scripts);
        var linuxIdx = script.IndexOf("if [ \"$OS\" = Linux ]; then", StringComparison.Ordinal);
        var darwinIdx = script.IndexOf("elif [ \"$OS\" = Darwin ]; then", StringComparison.Ordinal);
        Assert.True(linuxIdx >= 0 && darwinIdx > linuxIdx);

        var linuxBranch = script[linuxIdx..darwinIdx];
        var darwinBranch = script[darwinIdx..];

        // Linux branch must remain unchanged and must not emit PROC_COMM.
        Assert.Contains("ps -eo pid=,ppid=,user:20=,stat=,%cpu=,%mem=,rss=,comm=,args=", linuxBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("PROC_COMM", linuxBranch, StringComparison.Ordinal);

        // Darwin branch must emit both PROC and PROC_COMM using ps -axo pid=,comm=.
        Assert.Contains("ps -axo pid=,ppid=,user=,state=,%cpu=,%mem=,rss=,comm=,args=", darwinBranch, StringComparison.Ordinal);
        Assert.Contains("echo '===PROC_COMM==='; ps -axo pid=,comm=", darwinBranch, StringComparison.Ordinal);

        Assert.Equal("macos", snapshot.Host.Os);
        Assert.NotNull(snapshot.Processes);
        Assert.Equal(3, snapshot.Processes!.Count);
        Assert.Equal("dotnet", snapshot.Processes.Single(static p => p.Pid == 217).Name);
        Assert.Equal("fseventsd", snapshot.Processes.Single(static p => p.Pid == 542).Name);
        Assert.Equal("Monitor Studio Helper", snapshot.Processes.Single(static p => p.Pid == 890).Name);
    }

    [Fact]
    public async Task CollectAsync_linux_host_parses_processes_without_proc_comm_section()
    {
        var ct = TestContext.Current.CancellationToken;
        const string sshOutput = """
            ===HOST===
            os=Linux
            host=prod-01
            arch=x86_64
            kernel=6.8.0
            cores=8
            ===PROC===
             1201     1 nginx            S     14.5  1.2  32768 nginx            nginx: worker process
             1202     1 postgres         S      9.1  5.4 131072 postgres         postgres: writer
            """;

        var runner = new ScriptedRunner(sshOutput);
        var collector = new SshSystemMetricsCollector(runner, static () => []);

        var snapshot = await collector.CollectAsync(
            "prod-01",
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

        Assert.Equal("linux", snapshot.Host.Os);
        Assert.NotNull(snapshot.Processes);
        Assert.Equal("nginx", snapshot.Processes!.Single(static p => p.Pid == 1201).Name);
        Assert.Equal("postgres", snapshot.Processes!.Single(static p => p.Pid == 1202).Name);
    }
}
