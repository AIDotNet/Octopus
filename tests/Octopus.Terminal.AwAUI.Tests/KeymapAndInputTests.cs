using System.Runtime.CompilerServices;
using System.Text;
using AwA.Arc.Terminal;
using AwAUI.Platform;
using Octopus.Core.Terminals;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class KeymapAndInputTests
{
    private sealed class Recorder : ITerminalConnection, ITerminalConnectionFactory
    {
        public List<byte> Written { get; } = [];
        private readonly TaskCompletionSource<TerminalExit> _exit = new();
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            yield break;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            lock (Written) Written.AddRange(input.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
}
