using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Terminal;
using AwAUI.Platform;
using Octopus.Core.Terminals;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class KeymapAndInputTests
{
    private sealed class Recorder : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        public List<byte> Written { get; } = [];
        private readonly TaskCompletionSource<TerminalExit> _exit = new();
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public void Feed(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return chunk;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            lock (Written) Written.AddRange(input.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
        public string Text() { lock (Written) return Encoding.UTF8.GetString(Written.ToArray()); }
    }

    private static async Task<string> PressAsync(TerminalKey key, KeyMods mods, bool viaSendKey = false)
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            () => false);
        session.Start();
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });
        if (viaSendKey) router.SendKey(key, mods);
        else router.HandleKey(new TerminalKeyEventArgs(new KeyInput(key, KeyAction.Press, mods), KeyModifiers.None));

        for (var i = 0; i < 50 && rec.Written.Count == 0; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        return rec.Text().Replace("\x1b", "ESC").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\x7f", "DEL");
    }

    [Theory]
    [InlineData(TerminalKey.Escape, KeyMods.None, "ESC")]
    [InlineData(TerminalKey.Tab, KeyMods.None, "\t")]
    [InlineData(TerminalKey.ArrowUp, KeyMods.None, "ESC[A")]
    [InlineData(TerminalKey.C, KeyMods.Ctrl, "\u0003")]
    [InlineData(TerminalKey.J, KeyMods.Ctrl, "\\n")]
    public async Task SendKey_EncodesExpectedSequences(TerminalKey key, KeyMods mods, string expected) =>
        Assert.Equal(expected, await PressAsync(key, mods, viaSendKey: true));

    [Theory]
    [InlineData(TerminalKey.J, KeyMods.Ctrl, "\\n")]
    [InlineData(TerminalKey.Enter, KeyMods.None, "\\r")]
    [InlineData(TerminalKey.Enter, KeyMods.Shift, "\\n")]
    [InlineData(TerminalKey.Enter, KeyMods.Alt, "ESC\\r")]
    [InlineData(TerminalKey.ArrowLeft, KeyMods.Super, "\u0001")]
    [InlineData(TerminalKey.ArrowRight, KeyMods.Super, "\u0005")]
    [InlineData(TerminalKey.Backspace, KeyMods.Super, "\u0015")]
    [InlineData(TerminalKey.ArrowLeft, KeyMods.Alt, "ESCb")]
    [InlineData(TerminalKey.ArrowRight, KeyMods.Alt, "ESCf")]
    [InlineData(TerminalKey.Backspace, KeyMods.Alt, "ESCDEL")]
    public async Task HandleKey_SendsExpectedSequences(TerminalKey key, KeyMods mods, string expected) =>
        Assert.Equal(expected, await PressAsync(key, mods));

    [Theory]
    [InlineData(TerminalKey.ControlLeft, 0)]
    [InlineData(TerminalKey.MetaLeft, 0)]
    [InlineData(TerminalKey.ShiftRight, 0)]
    [InlineData(TerminalKey.AltLeft, 0)]
    [InlineData(TerminalKey.ControlLeft, 31)]
    public async Task ModifierAlone_DoesNotScrollToBottom(TerminalKey modifier, byte kittyFlags)
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            300,
            () => false);
        session.Start();
        session.Use(c =>
        {
            for (var i = 0; i < 120; i++) c.Write(Encoding.UTF8.GetBytes($"line {i}\r\n"));
            if (kittyFlags != 0) c.Write(Encoding.UTF8.GetBytes($"\u001b[>{kittyFlags}u"));
        });
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });
        var bottom = session.Read(c => c.CaptureFrame(force: true)!.Scrollbar.Offset);
        session.Use(c => c.ScrollViewport(ViewportScroll.Lines(-40)));
        var reading = session.Read(c => c.CaptureFrame(force: true)!.Scrollbar.Offset);
        Assert.NotEqual(bottom, reading);

        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(modifier, KeyAction.Press, KeyMods.None), KeyModifiers.None));
        Assert.Equal(reading, session.Read(c => c.CaptureFrame(force: true)!.Scrollbar.Offset));

        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(TerminalKey.ArrowDown, KeyAction.Press, KeyMods.None), KeyModifiers.None));
        Assert.Equal(bottom, session.Read(c => c.CaptureFrame(force: true)!.Scrollbar.Offset));
    }

    [Theory]
    [InlineData(0, "03")]
    [InlineData(1, "1B-5B-39-39-3B-35-75")]
    [InlineData(31, "1B-5B-39-39-3B-35-75")]
    public void CtrlC_EncodesWithAndWithoutKittyProtocol(byte kittyFlags, string expected)
    {
        using var encoder = new InputEncoder();
        encoder.Apply(InputModes.Defaults with { KittyFlags = kittyFlags });
        var buffer = new byte[64];
        var key = TerminalInputRouter.WithCodepoint(new KeyInput(TerminalKey.C, KeyAction.Press, KeyMods.Ctrl));
        var n = encoder.EncodeKey(key, buffer);
        Assert.Equal(expected, BitConverter.ToString(buffer, 0, n));
    }

    [Fact]
    public void Translate_LeavesAlternateScreenAndKittyAloneExceptCtrlJ()
    {
        var shiftEnter = new KeyInput(TerminalKey.Enter, KeyAction.Press, KeyMods.Shift);
        var cmdLeft = new KeyInput(TerminalKey.ArrowLeft, KeyAction.Press, KeyMods.Super);
        Assert.Null(TerminalInputRouter.Translate(cmdLeft, InputModes.Defaults with { AlternateScreen = true }));
        Assert.Null(TerminalInputRouter.Translate(shiftEnter, InputModes.Defaults with { KittyFlags = 1 }));
        var ctrlJ = new KeyInput(TerminalKey.J, KeyAction.Press, KeyMods.Ctrl);
        Assert.Equal("\n", TerminalInputRouter.Translate(ctrlJ, InputModes.Defaults with { AlternateScreen = true }));
    }

    [Theory]
    [InlineData("/tmp/octopus-paste/paste-1.png", true)]
    [InlineData(null, true)]
    public async Task ImageOnlyClipboard_PastesSavedPathWrappedInBracketedPaste(string? saved, bool bracketed)
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            () => false);
        session.Start();
        if (bracketed) session.Use(c => c.Write("\u001b[?2004h"u8));
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult(saved),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });
        await router.PasteAsync();
        await Task.Delay(150, TestContext.Current.CancellationToken);
        var sent = rec.Text().Replace("\x1b", "ESC");
        if (saved is null) Assert.Equal("", sent);
        else Assert.Equal($"ESC[200~{saved}ESC[201~", sent);
    }

    [Fact]
    public void DefaultAndMacKeymaps_MatchPlatformShortcuts()
    {
        ITerminalKeymap windows = new DefaultTerminalKeymap(pasteWithoutShift: true);
        ITerminalKeymap linux = new DefaultTerminalKeymap(pasteWithoutShift: false);
        ITerminalKeymap mac = new MacTerminalKeymap();

        var ctrlC = new KeyInput(TerminalKey.C, KeyAction.Press, KeyMods.Ctrl);
        var ctrlV = new KeyInput(TerminalKey.V, KeyAction.Press, KeyMods.Ctrl);
        var ctrlShiftV = new KeyInput(TerminalKey.V, KeyAction.Press, KeyMods.Ctrl | KeyMods.Shift);
        var shiftInsert = new KeyInput(TerminalKey.Insert, KeyAction.Press, KeyMods.Shift);
        var cmdR = new KeyInput(TerminalKey.R, KeyAction.Press, KeyMods.Super);
        var ctrlShiftR = new KeyInput(TerminalKey.R, KeyAction.Press, KeyMods.Ctrl | KeyMods.Shift);

        Assert.True(windows.CopyWithoutShift);
        Assert.True(linux.CopyWithoutShift);
        Assert.False(mac.CopyWithoutShift);

        Assert.Equal(TerminalShortcut.Copy, windows.Match(ctrlC));
        Assert.Equal(TerminalShortcut.None, mac.Match(ctrlC));
        Assert.Equal(TerminalShortcut.Paste, windows.Match(ctrlV));
        Assert.Equal(TerminalShortcut.None, linux.Match(ctrlV));
        Assert.Equal(TerminalShortcut.Paste, linux.Match(ctrlShiftV));
        Assert.Equal(TerminalShortcut.Paste, linux.Match(shiftInsert));
        Assert.Equal(TerminalShortcut.FocusRecovery, mac.Match(cmdR));
        Assert.Equal(TerminalShortcut.FocusRecovery, linux.Match(ctrlShiftR));
        Assert.Equal("⌘R", mac.FormatShortcut(TerminalShortcut.FocusRecovery));
        Assert.Equal("Ctrl+Shift+R", linux.FormatShortcut(TerminalShortcut.FocusRecovery));
        Assert.Equal(TerminalShortcut.PreviousPrompt, mac.Match(new KeyInput(TerminalKey.ArrowUp, KeyAction.Press, KeyMods.Super)));
        Assert.Equal(TerminalShortcut.PreviousFailedCommand, mac.Match(new KeyInput(TerminalKey.ArrowUp, KeyAction.Press, KeyMods.Super | KeyMods.Shift)));
    }

    [Fact]
    public async Task RightClick_CopiesSelectionOrPastesOnDefaultKeymap()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            () => false);
        session.Start();
        session.Use(c => c.Write("hello world\r\n"u8));

        string? copied = null;
        ITerminalKeymap keymap = new DefaultTerminalKeymap(pasteWithoutShift: true);
        using var router = new TerminalInputRouter(
            session,
            () => keymap,
            () => Task.FromResult<string?>("pasted text"),
            () => Task.FromResult<string?>(null),
            text => { copied = text; return Task.CompletedTask; },
            (_, _) => Task.FromResult(true),
            () => { });

        var geometry = new MouseGeometry(800, 480, 10, 20, 0, 0, 0, 0);
        TerminalPointerEventArgs RightRelease() => new(
            TerminalPointerKind.Release,
            new ViewportPoint(0, 0),
            new MouseInput(MouseAction.Release, MouseButton.Right, KeyMods.None, 0, 0),
            geometry,
            0);

        session.Use(c => c.Select(SelectionRequest.Range(new ViewportPoint(0, 0), new ViewportPoint(4, 0))));
        var copyArgs = RightRelease();
        router.HandlePointer(copyArgs);
        Assert.True(copyArgs.Handled);
        Assert.Equal("hello", copied);
        Assert.False(session.Read(c => c.HasSelection));

        var pasteArgs = RightRelease();
        router.HandlePointer(pasteArgs);
        Assert.True(pasteArgs.Handled);
        for (var i = 0; i < 50 && rec.Written.Count == 0; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal("pasted text", rec.Text());
    }

    [Fact]
    public async Task DragSelectionOutsideGrid_ClampsSafely()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            () => false);
        session.Start();
        session.Use(c => c.Write("hello world\r\n"u8));
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });

        var geometry = new MouseGeometry(800, 480, 10, 20, 0, 0, 0, 0);
        TerminalPointerEventArgs Left(TerminalPointerKind kind, MouseAction action, int col, int row) => new(
            kind, new ViewportPoint(col, row), new MouseInput(action, MouseButton.Left, KeyMods.None, 0, 0), geometry, 0);

        router.HandlePointer(Left(TerminalPointerKind.Press, MouseAction.Press, 0, 0));
        router.HandlePointer(Left(TerminalPointerKind.Move, MouseAction.Motion, 500, 300));
        router.HandlePointer(Left(TerminalPointerKind.Move, MouseAction.Motion, -5, -5));
        router.HandlePointer(Left(TerminalPointerKind.Move, MouseAction.Motion, 200, 0));
        router.HandlePointer(Left(TerminalPointerKind.Release, MouseAction.Release, 200, 0));

        Assert.StartsWith("hello world", session.Read(c => c.GetSelectionText()));
        Assert.Equal(new ViewportPoint(79, 23), TerminalInputRouter.ClampToGrid(new ViewportPoint(500, 300), new TerminalSize(80, 24)));
        Assert.Equal(new ViewportPoint(0, 0), TerminalInputRouter.ClampToGrid(new ViewportPoint(-3, -1), new TerminalSize(80, 24)));
    }

    [Theory]
    [InlineData(TerminalKey.Digit2, KeyMods.Shift, 1)]
    [InlineData(TerminalKey.Digit3, KeyMods.Shift, 1)]
    [InlineData(TerminalKey.Digit4, KeyMods.Shift, 1)]
    [InlineData(TerminalKey.Digit8, KeyMods.Shift, 1)]
    [InlineData(TerminalKey.A, KeyMods.Shift, 1)]
    [InlineData(TerminalKey.Minus, KeyMods.Shift, 1)]
    [InlineData(TerminalKey.Digit2, KeyMods.Shift, 3)]
    public void KittyDisambiguate_DoesNotEncodeShiftPrintableKeys_536(TerminalKey key, KeyMods mods, byte kittyFlags)
    {
        using var encoder = new InputEncoder();
        encoder.Apply(InputModes.Defaults with { KittyFlags = kittyFlags });
        var buffer = new byte[64];
        var input = TerminalInputRouter.WithCodepoint(new KeyInput(key, KeyAction.Press, mods));
        var n = encoder.EncodeKey(input, buffer);
        Assert.Equal(0, n);
    }

    [Fact]
    public void KittyDisambiguate_PreservesModifiedFunctionalAndControlKeys_AndFlag8ReportsAll_536()
    {
        using var encoder = new InputEncoder();
        var buffer = new byte[64];

        // Flag 1 (disambiguate): Shift+Enter -> CSI 13;2u, Escape -> CSI 27u, plain Enter -> legacy \r
        encoder.Apply(InputModes.Defaults with { KittyFlags = 1 });

        var shiftEnter = TerminalInputRouter.WithCodepoint(new KeyInput(TerminalKey.Enter, KeyAction.Press, KeyMods.Shift));
        Assert.Equal("\x1b[13;2u", Encoding.ASCII.GetString(buffer, 0, encoder.EncodeKey(shiftEnter, buffer)));

        var escape = TerminalInputRouter.WithCodepoint(new KeyInput(TerminalKey.Escape, KeyAction.Press, KeyMods.None));
        Assert.Equal("\x1b[27u", Encoding.ASCII.GetString(buffer, 0, encoder.EncodeKey(escape, buffer)));

        var plainEnter = TerminalInputRouter.WithCodepoint(new KeyInput(TerminalKey.Enter, KeyAction.Press, KeyMods.None));
        Assert.Equal("\r", Encoding.ASCII.GetString(buffer, 0, encoder.EncodeKey(plainEnter, buffer)));

        // Flag 8 (report all keys): Shift+2 IS encoded as CSI 50;2u
        encoder.Apply(InputModes.Defaults with { KittyFlags = 8 });
        var shift2 = TerminalInputRouter.WithCodepoint(new KeyInput(TerminalKey.Digit2, KeyAction.Press, KeyMods.Shift));
        Assert.Equal("\x1b[50;2u", Encoding.ASCII.GetString(buffer, 0, encoder.EncodeKey(shift2, buffer)));
    }

    [Fact]
    public void TerminalControl_DuplicateCommitGuard_TargetsOnlyPrintableHandledKeys_536()
    {
        Assert.True(TerminalControl.CanEmitDuplicateCommit(TerminalKey.Space, KeyMods.None));
        Assert.True(TerminalControl.CanEmitDuplicateCommit(TerminalKey.Digit2, KeyMods.Shift));
        Assert.True(TerminalControl.CanEmitDuplicateCommit(TerminalKey.A, KeyMods.Alt));
        Assert.False(TerminalControl.CanEmitDuplicateCommit(TerminalKey.Enter, KeyMods.None));
        Assert.False(TerminalControl.CanEmitDuplicateCommit(TerminalKey.Backspace, KeyMods.None));
        Assert.False(TerminalControl.CanEmitDuplicateCommit(TerminalKey.C, KeyMods.Ctrl));
        Assert.False(TerminalControl.CanEmitDuplicateCommit(TerminalKey.V, KeyMods.Super));
    }

    [Fact]
    public async Task HandleText_WrapsBulkVoiceCommitInBracketedPaste_WhenEnabled_545()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            () => false);
        session.Start();
        session.Use(c => c.Write("\u001b[?2004h"u8));

        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });

        // Simulate a TUI erasing and repainting an OSC 8 link while Chinese commits arrive mid-codepoint.
        var voiceBurst = new string('测', 150) + "输入";
        var output = Encoding.UTF8.GetBytes("\u001b[H\u001b[2K\u001b]8;;file:///tmp/result\u0007路径/result\u001b]8;;\u0007");
        var split = Array.IndexOf(output, (byte)7) + 2;
        for (var pass = 0; pass < 12; pass++)
        {
            session.Use(core => core.Write(output.AsSpan(0, split)));
            if (pass == 0) router.HandleText("你");
            if (pass == 6) router.HandleText(voiceBurst);
            session.Use(core => core.Write(output.AsSpan(split)));
            var linked = session.Read(core => core.CaptureFrame(force: true));
            Assert.NotNull(linked);
            Assert.True(TCell.Hyperlink(linked.Rows[0].Cells[0]));

            session.Use(core => core.Write("\u001b[H\u001b[2K完成"u8));
            var cleared = session.Read(core => core.CaptureFrame(force: true));
            Assert.NotNull(cleared);
            Assert.Equal("完成", cleared.Rows[0].GetPlainText());
            Assert.DoesNotContain(cleared.Rows[0].Cells.ToArray(), TCell.Hyperlink);
            Assert.Equal("路径/result", linked.Rows[0].GetPlainText());
        }

        for (var i = 0; i < 50 && !rec.Text().Contains(voiceBurst, StringComparison.Ordinal); i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        var sent = rec.Text().Replace("\x1b", "ESC");
        Assert.Equal($"你ESC[200~{voiceBurst}ESC[201~", sent);
    }

    [Fact]
    public void SyntheticUnicodeKeyEvent_And_ReplaceRangeDeduplication_PreventGhostAndDuplicateChars_545()
    {
        Assert.True(TerminalControl.IsSyntheticUnicodeTextKeyEvent(TerminalKey.A, KeyMods.None, "中"));
        Assert.True(TerminalControl.IsSyntheticUnicodeTextKeyEvent(TerminalKey.A, KeyMods.Alt, "测试语音输入"));
        Assert.False(TerminalControl.IsSyntheticUnicodeTextKeyEvent(TerminalKey.A, KeyMods.Alt, "å"));
        Assert.False(TerminalControl.IsSyntheticUnicodeTextKeyEvent(TerminalKey.A, KeyMods.Ctrl, "测试"));

        var control = new TerminalControl();
        control.RecordCommittedText("打开开关");
        Assert.Equal("掉再重新", control.DeduplicateReplacementText("开关掉再重新"));
        Assert.Equal("", control.DeduplicateReplacementText("开关"));
        Assert.Equal("新内容", control.DeduplicateReplacementText("新内容"));
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan delta) => _timestamp += delta.Ticks;
    }

    private static TerminalPointerEventArgs CreateWheelArgs(
        double wheelDelta,
        bool isPrecise,
        WheelDeltaMode mode = WheelDeltaMode.Pixel,
        ScrollPhase scrollPhase = ScrollPhase.None,
        ScrollPhase momentumPhase = ScrollPhase.None,
        double cellHeight = 20.0,
        KeyMods mods = KeyMods.None)
    {
        var geometry = new MouseGeometry(800, 480, 10, cellHeight, 0, 0, 0, 0);
        var button = wheelDelta >= 0 ? MouseButton.WheelUp : MouseButton.WheelDown;
        return new TerminalPointerEventArgs(
            TerminalPointerKind.Wheel,
            new ViewportPoint(5, 5),
            new MouseInput(MouseAction.Motion, button, mods, 50, 100),
            geometry,
            wheelDelta,
            isPrecise,
            mode,
            scrollPhase,
            momentumPhase);
    }

    private static long ReadScrollOffset(TerminalSession session)
    {
        var frame = session.Read(static c => c.CaptureFrame(force: true));
        Assert.NotNull(frame);
        return frame.Scrollbar.Offset;
    }

    private static void WriteScrollbackLines(TerminalSession session, int lineCount)
    {
        var sb = new StringBuilder(lineCount * 16);
        for (var i = 0; i < lineCount; i++) sb.Append("line-").Append(i).Append("\r\n");
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        session.Use(c => c.Write(bytes));
    }

    [Fact]
    public async Task PreciseWheel_AccumulatesSubLineDeltasAndScrollsLinearly_630()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            500,
            () => false);
        session.Start();
        WriteScrollbackLines(session, 200);

        var clock = new FakeClock();
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { },
            timeProvider: clock);

        var bottomOffset = ReadScrollOffset(session);
        Assert.True(bottomOffset > 100);

        // Three micro trackpad events of 6px each = 18px (< 20px cell height): must NOT jump 3 lines per event.
        for (var i = 0; i < 3; i++)
        {
            var micro = CreateWheelArgs(6.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed);
            router.HandlePointer(micro);
            Assert.True(micro.Handled);
            Assert.Equal(bottomOffset, ReadScrollOffset(session));
        }

        // Adding 4px crosses 20px (total 22px = 1.1 lines) -> scrolls up exactly 1 line, keeps 0.1 remainder.
        var cross = CreateWheelArgs(4.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed);
        router.HandlePointer(cross);
        Assert.True(cross.Handled);
        Assert.Equal(bottomOffset - 1, ReadScrollOffset(session));

        // Adding 18px (0.9 + 0.1 remainder = 1.0) -> scrolls up exactly 1 more line.
        router.HandlePointer(CreateWheelArgs(18.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed));
        Assert.Equal(bottomOffset - 2, ReadScrollOffset(session));

        // Fast flick of 120px = exact 6 lines at 20px cell height (not 9).
        router.HandlePointer(CreateWheelArgs(120.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed));
        Assert.Equal(bottomOffset - 8, ReadScrollOffset(session));

        // Reversing direction clears positive remainder immediately and tracks downward linearly.
        router.HandlePointer(CreateWheelArgs(14.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed));
        Assert.Equal(bottomOffset - 8, ReadScrollOffset(session));
        router.HandlePointer(CreateWheelArgs(-6.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed));
        Assert.Equal(bottomOffset - 8, ReadScrollOffset(session));
        router.HandlePointer(CreateWheelArgs(-14.0, isPrecise: true, WheelDeltaMode.Pixel, ScrollPhase.Changed));
        Assert.Equal(bottomOffset - 7, ReadScrollOffset(session));
    }

    [Fact]
    public async Task PreciseWheel_ResetsRemainderOnPhaseBoundaryAndTimeout_630()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            500,
            () => false);
        session.Start();
        WriteScrollbackLines(session, 200);

        var clock = new FakeClock();
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { },
            timeProvider: clock);

        var offset = ReadScrollOffset(session);

        // Idle timeout clears stale remainder.
        router.HandlePointer(CreateWheelArgs(15.0, isPrecise: true));
        Assert.Equal(offset, ReadScrollOffset(session));
        clock.Advance(TimeSpan.FromMilliseconds(600));
        router.HandlePointer(CreateWheelArgs(10.0, isPrecise: true));
        Assert.Equal(offset, ReadScrollOffset(session));

        // Zero-delta MayBegin phase boundary clears remainder without marking Handled.
        router.HandlePointer(CreateWheelArgs(6.0, isPrecise: true)); // remainder = 0.8
        var mayBegin = CreateWheelArgs(0.0, isPrecise: true, scrollPhase: ScrollPhase.MayBegin);
        router.HandlePointer(mayBegin);
        Assert.False(mayBegin.Handled);
        router.HandlePointer(CreateWheelArgs(10.0, isPrecise: true, scrollPhase: ScrollPhase.Changed));
        Assert.Equal(offset, ReadScrollOffset(session));

        // Finger-to-momentum handoff preserves sub-line remainder across MomentumPhase.Began.
        router.HandlePointer(CreateWheelArgs(15.0, isPrecise: true, scrollPhase: ScrollPhase.Began));
        Assert.Equal(offset, ReadScrollOffset(session));
        router.HandlePointer(CreateWheelArgs(10.0, isPrecise: true, scrollPhase: ScrollPhase.None, momentumPhase: ScrollPhase.Began));
        Assert.Equal(offset - 1, ReadScrollOffset(session));

        // MomentumPhase.Ended clears trailing remainder.
        router.HandlePointer(CreateWheelArgs(10.0, isPrecise: true, scrollPhase: ScrollPhase.None, momentumPhase: ScrollPhase.Changed));
        var momentumEnd = CreateWheelArgs(0.0, isPrecise: true, scrollPhase: ScrollPhase.None, momentumPhase: ScrollPhase.Ended);
        router.HandlePointer(momentumEnd);
        Assert.False(momentumEnd.Handled);
        router.HandlePointer(CreateWheelArgs(10.0, isPrecise: true));
        Assert.Equal(offset - 1, ReadScrollOffset(session));
    }

    [Fact]
    public async Task PreciseWheel_AlternateScrollAndMouseTracking_RespectSubLineAccumulator_630()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            500,
            () => false);
        session.Start();

        var clock = new FakeClock();
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { },
            timeProvider: clock);

        // Alternate screen + alternate scroll: sub-line micro deltas must not burst 3 arrow keys each.
        rec.Feed("\u001b[?1049h\u001b[?1007h");
        for (var i = 0; i < 50 && !session.CachedInputModes.AlternateScreen; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(session.CachedInputModes.AlternateScreen);
        Assert.True(session.CachedInputModes.AlternateScroll);

        for (var i = 0; i < 3; i++)
        {
            router.HandlePointer(CreateWheelArgs(6.0, isPrecise: true));
        }
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, rec.Text());

        router.HandlePointer(CreateWheelArgs(4.0, isPrecise: true));
        for (var i = 0; i < 40 && rec.Text().Length == 0; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal("\u001b[A", rec.Text());

        // Enable SGR mouse tracking: 1 event per accumulated cell height.
        rec.Feed("\u001b[?1000h\u001b[?1006h");
        for (var i = 0; i < 50 && session.CachedInputModes.MouseTracking == MouseTracking.None; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.NotEqual(MouseTracking.None, session.CachedInputModes.MouseTracking);
        lock (rec.Written) rec.Written.Clear();
        router.HandlePointer(CreateWheelArgs(0.0, isPrecise: true, scrollPhase: ScrollPhase.Began));

        for (var i = 0; i < 3; i++)
        {
            router.HandlePointer(CreateWheelArgs(6.0, isPrecise: true));
        }
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, rec.Text());

        router.HandlePointer(CreateWheelArgs(4.0, isPrecise: true));
        for (var i = 0; i < 40 && rec.Text().Length == 0; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal("\u001b[<64;6;6M", rec.Text());

        lock (rec.Written) rec.Written.Clear();
        router.HandlePointer(CreateWheelArgs(-40.0, isPrecise: true));
        for (var i = 0; i < 40 && rec.Text().Length < 20; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal("\u001b[<65;6;6M\u001b[<65;6;6M", rec.Text());
    }

    [Fact]
    public async Task DiscreteWheel_PreservesLinesPerNotchAndPageMode_630()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            500,
            () => false);
        session.Start();
        WriteScrollbackLines(session, 200);

        using var router = new TerminalInputRouter(
            session,
            () => new DefaultTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });

        var offset = ReadScrollOffset(session);

        // Windows/Linux standard 1 notch (3 lines * 100/3 px = 100px) -> exact 3 lines.
        var oneNotchPx = WheelDeltas.NotchesToPixels(1f, WheelDeltas.DefaultLinesPerNotch);
        router.HandlePointer(CreateWheelArgs(oneNotchPx, isPrecise: false, WheelDeltaMode.Line));
        Assert.Equal(offset - 3, ReadScrollOffset(session));

        // Slow macOS discrete mouse click (0.1 * 40px = 4px) -> still scrolls at least 1 line.
        router.HandlePointer(CreateWheelArgs(4.0, isPrecise: false, WheelDeltaMode.Line));
        Assert.Equal(offset - 4, ReadScrollOffset(session));

        // Page wheel mode -> scrolls rows - 1 lines (23 on 24-row terminal).
        router.HandlePointer(CreateWheelArgs(480.0, isPrecise: false, WheelDeltaMode.Page));
        Assert.Equal(offset - 27, ReadScrollOffset(session));

        // Discrete 1 notch in Alternate Scroll -> 3 arrow keys.
        rec.Feed("\u001b[?1049h\u001b[?1007h");
        for (var i = 0; i < 50 && !session.CachedInputModes.AlternateScreen; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(session.CachedInputModes.AlternateScreen);
        router.HandlePointer(CreateWheelArgs(oneNotchPx, isPrecise: false, WheelDeltaMode.Line));
        for (var i = 0; i < 40 && rec.Text().Length < 9; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal("\u001b[A\u001b[A\u001b[A", rec.Text());

        // Discrete 1 notch in SGR Mouse Tracking -> 1 mouse wheel report.
        rec.Feed("\u001b[?1000h\u001b[?1006h");
        for (var i = 0; i < 50 && session.CachedInputModes.MouseTracking == MouseTracking.None; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.NotEqual(MouseTracking.None, session.CachedInputModes.MouseTracking);
        lock (rec.Written) rec.Written.Clear();
        router.HandlePointer(CreateWheelArgs(oneNotchPx, isPrecise: false, WheelDeltaMode.Line));
        for (var i = 0; i < 40 && rec.Text().Length == 0; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal("\u001b[<64;6;6M", rec.Text());
    }

    [Fact]
    public async Task ScrollOnInputDisabled_PreservesScrollOffsetAcrossTextKeyPasteAndSendKey_629()
    {
        var rec = new Recorder();
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()),
            rec,
            new TerminalSize(80, 24),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            500,
            () => false);
        session.Start();
        WriteScrollbackLines(session, 160);
        session.Use(c => c.Write("\u001b[?2004h"u8));

        var scrollOnInput = false;
        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>("clipboard-text"),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { },
            scrollOnInput: () => scrollOnInput);

        var bottom = ReadScrollOffset(session);
        session.Use(c => c.ScrollViewport(ViewportScroll.Lines(-40)));
        var reading = ReadScrollOffset(session);
        Assert.NotEqual(bottom, reading);

        session.Use(c => c.Select(SelectionRequest.Range(new ViewportPoint(0, 0), new ViewportPoint(5, 0))));
        Assert.True(session.Read(static c => c.HasSelection));

        // Plain IME/dictation text and bulk bracketed-paste dictation text preserve viewport and history selection.
        var voiceBurst = "这是一段超过十六个字符的长语音听写文本用于验证视口位置保持";
        router.HandleText("语音");
        router.HandleText(voiceBurst);
        Assert.Equal(reading, ReadScrollOffset(session));
        Assert.True(session.Read(static c => c.HasSelection));

        // Regular keys, translated keys, touch-bar SendKey, clipboard paste, and dropped-text paste all preserve viewport.
        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(TerminalKey.Enter, KeyAction.Press, KeyMods.None), KeyModifiers.None));
        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(TerminalKey.Enter, KeyAction.Press, KeyMods.Shift), KeyModifiers.Shift));
        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(TerminalKey.ArrowDown, KeyAction.Press, KeyMods.None), KeyModifiers.None));
        router.SendKey(TerminalKey.Tab);
        await router.PasteAsync();
        router.PasteText("dropped.txt");
        Assert.Equal(reading, ReadScrollOffset(session));
        Assert.True(session.Read(static c => c.HasSelection));

        // All input still reached the PTY.
        for (var i = 0; i < 50 && !rec.Text().Contains("dropped.txt", StringComparison.Ordinal); i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        var sent = rec.Text();
        Assert.Contains("语音", sent, StringComparison.Ordinal);
        Assert.Contains(voiceBurst, sent, StringComparison.Ordinal);
        Assert.Contains("clipboard-text", sent, StringComparison.Ordinal);
        Assert.Contains("dropped.txt", sent, StringComparison.Ordinal);

        // Explicit viewport scroll shortcut (Shift+End) still jumps to bottom.
        var shiftEnd = new TerminalKeyEventArgs(new KeyInput(TerminalKey.End, KeyAction.Press, KeyMods.Shift), KeyModifiers.Shift);
        router.HandleKey(shiftEnd);
        Assert.True(shiftEnd.Handled);
        Assert.Equal(bottom, ReadScrollOffset(session));

        // Toggling ScrollOnInput back on takes effect immediately without recreating the router.
        session.Use(c => c.ScrollViewport(ViewportScroll.Lines(-30)));
        Assert.NotEqual(bottom, ReadScrollOffset(session));
        scrollOnInput = true;
        router.HandleText("x");
        Assert.Equal(bottom, ReadScrollOffset(session));
        Assert.False(session.Read(static c => c.HasSelection));
    }
}
