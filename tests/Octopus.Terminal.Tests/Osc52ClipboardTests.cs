using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

[Collection(TerminalSessionCollection.Name)]
public class Osc52ClipboardTests
{
    private static readonly LaunchSpec Spec = new("sh", [], null, new Dictionary<string, string>());

    private sealed class PipeWire : ITerminalMirrorConnection, ITerminalConnectionFactory
    {
        private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<byte[]> WrittenToPty { get; } = new();

        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public void Feed(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public void FeedBytes(byte[] bytes) => _output.Writer.TryWrite(bytes);

        public TerminalMirrorEvent? TakeEvent() => null;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct)) yield return chunk;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            WrittenToPty.Enqueue(input.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }

        public string AllWrittenText() => string.Concat(WrittenToPty.Select(b => Encoding.UTF8.GetString(b)));
    }

    private static TerminalSession CreateSession(PipeWire wire, bool mirror = false, bool advertiseOsc52 = false) =>
        new(Spec, wire, new TerminalSize(80, 24, 0, 0), TerminalPalettes.Dark, ColorScheme.Dark, 1000, () => false)
        {
            IsMirror = mirror,
            AdvertiseOsc52 = advertiseOsc52,
            ClipboardWriteDispatcher = static action => action(),
        };

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for terminal session state.");
            await Task.Delay(10);
        }
    }

    private static string EncodeOsc52(string target, string text, string terminator = "\u0007")
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        return $"\u001b]52;{target};{b64}{terminator}";
    }

    [Fact]
    public async Task DA1_does_not_advertise_osc52_when_write_channel_is_disabled()
    {
        var wire = new PipeWire();
        await using var session = CreateSession(wire, mirror: false, advertiseOsc52: false);
        session.Start();

        wire.Feed("\u001b[c");
        await Until(() => wire.AllWrittenText().Contains('c'));

        var reply = wire.AllWrittenText();
        Assert.Contains("\u001b[?", reply);
        Assert.DoesNotContain(";52", reply);
    }

    [Fact]
    public async Task DA1_advertises_osc52_when_write_channel_is_enabled()
    {
        var wire = new PipeWire();
        await using var session = CreateSession(wire, mirror: false, advertiseOsc52: true);
        session.Start();

        wire.Feed("\u001b[c");
        await Until(() => wire.AllWrittenText().Contains('c'));

        var reply = wire.AllWrittenText();
        Assert.Contains("\u001b[?", reply);
        Assert.Contains(";52", reply);
    }

    [Fact]
    public async Task Local_session_osc52_write_delivers_utf8_text_across_bel_st_and_targets()
    {
        var wire = new PipeWire();
        await using var session = CreateSession(wire, mirror: false, advertiseOsc52: true);
        var captured = new ConcurrentQueue<string>();
        session.ClipboardWriteRequested += captured.Enqueue;
        session.Start();

        wire.Feed(EncodeOsc52("c", "hello from TUI", "\u0007"));
        await Until(() => captured.Count == 1);

        wire.Feed(EncodeOsc52("", "你好 Octopus 🐙", "\u001b\\"));
        await Until(() => captured.Count == 2);

        wire.Feed(EncodeOsc52("p", "primary selection", "\u0007"));
        await Until(() => captured.Count == 3);

        // Empty payload (clear) is handled safely without crashing; subsequent writes continue working.
        wire.Feed("\u001b]52;c;\u0007");
        wire.Feed(EncodeOsc52("c", "after clear", "\u0007"));
        await Until(() => captured.Count == 4);

        Assert.Equal(["hello from TUI", "你好 Octopus 🐙", "primary selection", "after clear"], captured.ToArray());
    }

    [Fact]
    public async Task Osc52_rejects_oversized_and_invalid_utf8_payloads()
    {
        var wire = new PipeWire();
        await using var session = CreateSession(wire, mirror: false, advertiseOsc52: true);
        var captured = new ConcurrentQueue<string>();
        session.ClipboardWriteRequested += captured.Enqueue;
        session.Start();

        // 1. Invalid UTF-8 bytes (0xFF, 0xFE)
        var invalidB64 = Convert.ToBase64String([0xFF, 0xFE, 0xFD]);
        wire.Feed($"\u001b]52;c;{invalidB64}\u0007");

        // 2. Oversized payload (> 1 MiB decoded)
        var oversized = new byte[TerminalSession.MaxOsc52ClipboardBytes + 64];
        Array.Fill(oversized, (byte)'A');
        var oversizedB64 = Convert.ToBase64String(oversized);
        wire.Feed($"\u001b]52;c;{oversizedB64}\u0007");

        // 3. Valid sentinel right after to confirm parser kept working cleanly
        wire.Feed(EncodeOsc52("c", "after-rejected", "\u0007"));
        await Until(() => captured.Count == 1);

        Assert.Equal(["after-rejected"], captured.ToArray());
    }

    [Fact]
    public async Task Osc52_clipboard_read_is_denied_and_writes_nothing_to_pty()
    {
        var wire = new PipeWire();
        await using var session = CreateSession(wire, mirror: false, advertiseOsc52: true);
        session.ClipboardWriteRequested += _ => { };
        session.Start();

        wire.Feed("\u001b]52;c;?\u0007");
        wire.Feed("\u001b]52;c;?\u001b\\");
        wire.Feed("visible-sentinel");
        await Until(() => session.ReadText().Contains("visible-sentinel"));

        // Denied reads never expose local clipboard contents; libghostty only emits an empty terminator-matched reply
        // (or nothing) so TUIs waiting on a read response do not hang.
        var written = wire.AllWrittenText();
        Assert.Equal("\u001b]52;c;\u0007\u001b]52;c;\u001b\\", written);
    }

    [Fact]
    public async Task Mirror_session_parses_raw_osc52_from_remote_stream_without_replying_to_pty()
    {
        var wire = new PipeWire();
        await using var mirror = CreateSession(wire, mirror: true, advertiseOsc52: true);
        var captured = new ConcurrentQueue<string>();
        mirror.ClipboardWriteRequested += captured.Enqueue;
        mirror.Start();

        // Mirror receives DA1 query + raw OSC 52 write (split across two chunks) + OSC 52 read query.
        var full = EncodeOsc52("c", "copied on cloud host", "\u001b\\");
        var mid = full.Length / 2;
        wire.Feed("\u001b[c");
        wire.Feed(full[..mid]);
        wire.Feed(full[mid..]);
        wire.Feed("\u001b]52;c;?\u0007");

        await Until(() => captured.Count == 1);

        Assert.Equal(["copied on cloud host"], captured.ToArray());
        // Mirror must never write DA1 or clipboard read replies back to the host PTY.
        Assert.Empty(wire.WrittenToPty);
    }
}
