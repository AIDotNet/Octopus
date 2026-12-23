using System.Text;
using Octopus.App.Remote;
using Octopus.Core.Terminals;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ReconnectingTerminalConnectionTests
{
    [Fact]
    public async Task Connects_after_the_host_was_unreachable_without_ending_the_terminal()
    {
        var calls = 0;
        var fake = new FakeTerminal("hello");
        var lost = new TaskCompletionSource();
        await using var terminal = new AwReconnectingTerminalConnection(
            (_, _, _) => ++calls < 2 ? throw new IOException("offline") : Task.FromResult(new AwTerminalLink(fake, lost.Task)),
            80, 24, "connecting", "reconnecting", new ImmediateTimeProvider());

        var text = await ReadAllAsync(terminal);

        Assert.Equal(2, calls);
        Assert.Contains("connecting", text, StringComparison.Ordinal);
        Assert.EndsWith("hello", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attaches_again_when_the_connection_drops_but_the_program_is_still_running()
    {
        var calls = 0;
        var first = new FakeTerminal("one");
        var second = new FakeTerminal("two");
        var firstLost = Task.CompletedTask;
        var secondLost = new TaskCompletionSource();
        await using var terminal = new AwReconnectingTerminalConnection(
            (_, _, _) => Task.FromResult(++calls == 1 ? new AwTerminalLink(first, firstLost) : new AwTerminalLink(second, secondLost.Task)),
            80, 24, "connecting", "reconnecting", new ImmediateTimeProvider());

        var text = await ReadAllAsync(terminal);

        Assert.Equal(2, calls);
        Assert.Contains("one", text, StringComparison.Ordinal);
        Assert.Contains("reconnecting", text, StringComparison.Ordinal);
        Assert.EndsWith("two", text, StringComparison.Ordinal);
        Assert.Equal(TerminalMirrorEventKind.Reset, terminal.TakeEvent()?.Kind);
    }

    [Fact]
    public async Task Ends_when_the_program_exits_on_a_healthy_connection()
    {
        var calls = 0;
        var lost = new TaskCompletionSource();
        await using var terminal = new AwReconnectingTerminalConnection(
            (_, _, _) => { calls++; return Task.FromResult(new AwTerminalLink(new FakeTerminal("bye"), lost.Task)); },
            80, 24, "connecting", "reconnecting", new ImmediateTimeProvider());

        var text = await ReadAllAsync(terminal);

        Assert.Equal(1, calls);
        Assert.Equal("bye", text);
        Assert.True(terminal.Exited.IsCompleted);
    }

    [Fact]
    public async Task Gives_up_with_the_reason_after_every_retry_failed()
    {
        var calls = 0;
        await using var terminal = new AwReconnectingTerminalConnection(
            (_, _, _) => { calls++; throw new IOException("no route"); },
            80, 24, "connecting", "reconnecting", new ImmediateTimeProvider());

        var text = await ReadAllAsync(terminal);

        Assert.True(calls > 1);
        Assert.Contains("no route", text, StringComparison.Ordinal);
        Assert.True(terminal.Exited.IsCompleted);
    }

    private static async Task<string> ReadAllAsync(ITerminalConnection terminal)
    {
        var text = new StringBuilder();
        await foreach (var chunk in terminal.ReadOutputAsync(TestContext.Current.CancellationToken))
        {
            text.Append(Encoding.UTF8.GetString(chunk.Span));
        }

        // Strip the colour codes the terminal wraps its own notices in.
        return System.Text.RegularExpressions.Regex.Replace(text.ToString(), "\u001b\\[[0-9;]*m", string.Empty);
    }

    private sealed class FakeTerminal(string output) : ITerminalMirrorConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 0;

        public Task<TerminalExit> Exited => _exit.Task;

        public TerminalMirrorEvent? TakeEvent() => null;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return Encoding.UTF8.GetBytes(output);
            _exit.TrySetResult(new TerminalExit(0, null));
            await Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;

        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;

        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Timers fire at once, so the retry back-off does not make the test wait.</summary>
    private sealed class ImmediateTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }
}
