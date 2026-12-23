using System.Diagnostics;

namespace Octopus.Platform.Tests;

// Counts thread pool work, so it cannot share the process with other running tests.
[CollectionDefinition(nameof(OwnedProcessThreadPoolTests), DisableParallelization = true)]
[Collection(nameof(OwnedProcessThreadPoolTests))]
public class OwnedProcessThreadPoolTests
{
    [Fact]
    public async Task Idle_output_reads_do_not_occupy_thread_pool_threads()
    {
        if (OperatingSystem.IsWindows()) return;

        // Two idle reads per process, four times as many as the pool starts with.
        ThreadPool.GetMinThreads(out var minWorkers, out _);
        var processes = new List<OwnedProcess>();
        var reads = new List<Task<int>>();
        try
        {
            for (var i = 0; i < minWorkers * 2; i++)
            {
                var process = OwnedProcess.Start(new ProcessStartInfo("/bin/cat")
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                });
                processes.Add(process);
                reads.Add(process.StandardOutput.ReadAsync(new byte[16]).AsTask());
                reads.Add(process.StandardError.ReadAsync(new byte[16]).AsTask());
            }

            // A blocking read is either parked on a pool thread or still queued for one.
            Assert.InRange(ThreadPool.ThreadCount + ThreadPool.PendingWorkItemCount, 0, reads.Count - 1);
            Assert.All(reads, static read => Assert.False(read.IsCompleted));
        }
        finally
        {
            foreach (var process in processes)
            {
                process.CloseStandardInput();
            }

            await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(30));
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }
}
