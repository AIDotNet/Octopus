using System.Runtime.CompilerServices;
using System.Text;
using Octopus.Core.Terminals;
using Octopus.Terminal;

namespace Octopus.App.Remote;

/// <summary>One live terminal on a host, and the task that completes when the connection carrying it is gone.</summary>
internal readonly record struct AwTerminalLink(ITerminalConnection Terminal, Task Lost);

/// <summary>
/// A terminal of a host that connects when it is started and connects again when the connection drops, so that
/// opening a cloud or paired-host terminal never ends in "press Enter to restart" just because the host was not
/// reachable yet. It stops only when the program on the host ended, when it was disposed, or when the host stayed
/// unreachable through every retry.
/// </summary>
internal sealed class AwReconnectingTerminalConnection : ITerminalMirrorConnection
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15),
    ];

    private readonly Func<int, int, CancellationToken, Task<AwTerminalLink>> _open;
    private readonly string _connectingText;
    private readonly string _reconnectingText;
    private readonly TimeProvider _time;
    private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _disposed = new();
    private readonly Queue<TerminalMirrorEvent> _events = new();
    private readonly Lock _gate = new();
    private ITerminalConnection? _current;
    private int _columns, _rows;
    private int _disposeState;

    /// <param name="open">Connects to the host if needed and opens the terminal on it; throws <see cref="IOException"/> when the host cannot be reached.</param>
    public AwReconnectingTerminalConnection(
        Func<int, int, CancellationToken, Task<AwTerminalLink>> open,
        int columns,
        int rows,
        string connectingText,
        string reconnectingText,
        TimeProvider? time = null)
    {
        _open = open;
        (_columns, _rows) = (columns, rows);
        _connectingText = connectingText;
        _reconnectingText = reconnectingText;
        _time = time ?? TimeProvider.System;
    }

    public int ProcessId => 0;

    public Task<TerminalExit> Exited => _exit.Task;

    public TerminalMirrorEvent? TakeEvent()
    {
        lock (_gate) return _events.Count > 0 ? _events.Dequeue() : null;
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);
        var token = linked.Token;
        var attempt = 0;
        var reconnecting = false;
        var announced = false;
        TerminalExit exit = new(null, null);

        while (!token.IsCancellationRequested)
        {
            var (link, failure) = await TryOpenAsync(token).ConfigureAwait(false);
            if (link is not { } opened)
            {
                if (token.IsCancellationRequested) break;
                if (attempt >= RetryDelays.Length)
                {
                    // Out of retries: say why and end, so the terminal offers a manual restart.
                    yield return Encoding.UTF8.GetBytes("\u001b[31m" + failure + "\u001b[0m\r\n");
                    break;
                }

                if (!announced)
                {
                    announced = true;
                    yield return Encoding.UTF8.GetBytes("\u001b[2m" + (reconnecting ? _reconnectingText : _connectingText) + "\u001b[0m\r\n");
                }

                try
                {
                    await Task.Delay(RetryDelays[attempt++], _time, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            attempt = 0;
            announced = false;
            var terminal = opened.Terminal;
            lock (_gate) _current = terminal;
            if (reconnecting)
            {
                // What the host shows now replaces what the dropped connection left on the screen.
                lock (_gate) _events.Enqueue(new TerminalMirrorEvent(TerminalMirrorEventKind.Reset));
                yield return ReadOnlyMemory<byte>.Empty;
            }

            await foreach (var chunk in terminal.ReadOutputAsync(token).ConfigureAwait(false))
            {
                if (chunk.IsEmpty && terminal is ITerminalMirrorConnection mirror && mirror.TakeEvent() is { } change)
                {
                    lock (_gate) _events.Enqueue(change);
                }

                yield return chunk;
            }

            lock (_gate) _current = null;
            if (token.IsCancellationRequested) break;

            exit = await terminal.Exited.ConfigureAwait(false);
            if (!opened.Lost.IsCompleted) break;

            // The connection went, not the program: connect again and attach to what is still running on the host.
            reconnecting = true;
            _ = terminal.DisposeAsync().AsTask();
            yield return Encoding.UTF8.GetBytes("\r\n\u001b[2m" + _reconnectingText + "\u001b[0m\r\n");
        }

        _exit.TrySetResult(exit);
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
    {
        ITerminalConnection? terminal;
        lock (_gate) terminal = _current;
        if (terminal is not null) await terminal.WriteAsync(input, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        ITerminalConnection? terminal;
        lock (_gate)
        {
            (_columns, _rows) = (columns, rows);
            terminal = _current;
        }

        return terminal?.ResizeAsync(columns, rows, pixelWidth, pixelHeight) ?? ValueTask.CompletedTask;
    }

    public ValueTask SignalAsync(TerminalSignal signal)
    {
        ITerminalConnection? terminal;
        lock (_gate) terminal = _current;
        return terminal?.SignalAsync(signal) ?? ValueTask.CompletedTask;
    }

    public ValueTask<string?> GetForegroundProcessNameAsync()
    {
        ITerminalConnection? terminal;
        lock (_gate) terminal = _current;
        return terminal?.GetForegroundProcessNameAsync() ?? ValueTask.FromResult<string?>(null);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        _disposed.Cancel();
        ITerminalConnection? terminal;
        lock (_gate)
        {
            terminal = _current;
            _current = null;
        }

        if (terminal is not null) await terminal.DisposeAsync().ConfigureAwait(false);
        _exit.TrySetResult(new TerminalExit(null, null));
    }

    private async Task<(AwTerminalLink? Link, string Failure)> TryOpenAsync(CancellationToken cancellationToken)
    {
        int columns, rows;
        lock (_gate) (columns, rows) = (_columns, _rows);
        try
        {
            return (await _open(columns, rows, cancellationToken).ConfigureAwait(false), string.Empty);
        }
        catch (IOException e)
        {
            return (null, e.Message);
        }
    }
}
