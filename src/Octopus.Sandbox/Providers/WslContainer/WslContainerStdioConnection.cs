using System.Diagnostics;

namespace Octopus.Sandbox.Providers.WslContainer;

/// <summary>
/// Non-TTY stdio stream wrapping a <c>wslc exec -i</c> process so agents can execute commands or ACP JSON-RPC
/// inside a WSL Container and receive exact stdout, stderr, and child exit codes.
/// </summary>
internal sealed class WslContainerStdioConnection : ISandboxStdioConnection
{
    private readonly Process _process;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource<int?> _exitCode = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public WslContainerStdioConnection(Process process)
    {
        _process = process;
    }

    public async Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || data.IsEmpty)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await _process.StandardInput.BaseStream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await _process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ReadLoopAsync(
        Action<ReadOnlyMemory<byte>> onStdout,
        Action<ReadOnlyMemory<byte>> onStderr,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var stdoutTask = PumpStreamAsync(_process.StandardOutput.BaseStream, onStdout, cancellationToken);
            var stderrTask = PumpStreamAsync(_process.StandardError.BaseStream, onStderr, cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            if (!cancellationToken.IsCancellationRequested)
            {
                await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                _exitCode.TrySetResult(_process.ExitCode);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (_process.HasExited)
            {
                _exitCode.TrySetResult(_process.ExitCode);
            }
            else
            {
                _exitCode.TrySetResult(null);
            }
        }
    }

    public Task<int?> WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _exitCode.Task.WaitAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }

        int? finalCode = null;
        try
        {
            if (_process.HasExited)
            {
                finalCode = _process.ExitCode;
            }
        }
        catch (InvalidOperationException)
        {
        }

        _process.Dispose();
        _writeLock.Dispose();
        _exitCode.TrySetResult(finalCode);
        return ValueTask.CompletedTask;
    }

    private static async Task PumpStreamAsync(Stream stream, Action<ReadOnlyMemory<byte>> sink, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (!ct.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            sink(buffer.AsMemory(0, read));
        }
    }
}
