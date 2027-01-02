using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.UI;
using Octopus.Core.Terminals;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class TerminalControlHeadlessTests
{
    private sealed class MockPty : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _written = new();

        public int ProcessId => 42;
        public Task<TerminalExit> Exited => _exit.Task;
        public string Written { get { lock (_written) return _written.ToString(); } }

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public void Feed(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return chunk;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            lock (_written) _written.Append(Encoding.UTF8.GetString(input.Span));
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
    }

    private static void PumpUntil(HeadlessPlatform platform, UIHost host, Func<bool> condition, int maxIterations = 80)
    {
        for (var i = 0; i < maxIterations && !condition(); i++)
        {
            platform.RunFrame();
            host.RunFrame();
            Thread.Sleep(10);
        }
        platform.RunFrame();
        host.RunFrame();
        Assert.True(condition());
    }

    [Fact]
    public async Task Dictation_ExtendingLongCommitDuringOsc8Redraw_SendsOnlyNewText_545()
    {
        var platform = new HeadlessPlatform { DefaultScale = 1 };
        using var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Terminal dictation",
            Size = new Size(800, 480),
        });
        using var backend = new SoftwareRenderBackend();
        using var host = new UIHost(window, backend, new TestTextEngine(), platform.Dispatcher);
        var pty = new MockPty();
        var control = new TerminalControl();
        host.Mount(control);
        platform.RunFrame();
        host.RunFrame();
        control.Start(new LaunchSpec("zsh", [], null, new Dictionary<string, string>()), pty);
        PumpUntil(platform, host, () => control.IsRunning);
        var ime = FindDrawingSurface(control)?.CustomTextInputClient;
        Assert.NotNull(ime);

        var initial = "开头" + new string('测', 150) + "结尾";
        ime.Commit(initial);
        var expected = initial;
        for (var i = 0; i < 12; i++)
        {
            pty.Feed("\u001b[H\u001b[2K\u001b]8;;https://example.org\a路径/result\u001b]8;;\a");
            // AppKit replacement ranges are clamped to the client document by AwAUI before dispatch.
            var range = new TextInputRange(0, expected.Length).Clamp(ime.Length);
            expected += "字";
            ime.ReplaceRange(range, expected);
            platform.RunFrame();
            host.RunFrame();
        }

        pty.Feed("\u001b[H\u001b[2K完成");
        ime.ReplaceRange(new TextInputRange(ime.Length - 1, ime.Length), "字字");
        ime.ReplaceRange(TextInputRange.Caret(ime.Length), "字");
        ime.Commit("结束");
        PumpUntil(platform, host, () => pty.Written.EndsWith("结束", StringComparison.Ordinal)
            && control.ReadVisibleTailText().Contains("完成", StringComparison.Ordinal));
        Assert.Equal(expected + "字字结束", pty.Written);
        Assert.DoesNotContain("路径/result", control.ReadVisibleTailText());
        Assert.DoesNotContain(initial, ime.GetText(new TextInputRange(0, ime.Length)));
        await control.CloseAsync();
    }

    [Fact]
    public async Task TerminalControl_MountsRendersAndUpdatesPaintWithoutVdomRebuild()
    {
        var platform = new HeadlessPlatform { DefaultScale = 1 };
        using var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Terminal Smoke",
            Size = new Size(800, 480),
        });
        using var backend = new SoftwareRenderBackend();
        var textEngine = new TestTextEngine();
        using var host = new UIHost(window, backend, textEngine, platform.Dispatcher);

        var pty = new MockPty();
        var control = new TerminalControl();
        var spec = new LaunchSpec("zsh", [], null, new Dictionary<string, string>());

        host.Mount(control);
        platform.RunFrame();
        host.RunFrame();

        Assert.True(control.IsMounted);
        Assert.NotNull(control.ViewGridSize);
        Assert.True(control.PaintCount >= 1);

        control.Start(spec, pty);
        PumpUntil(platform, host, () => control.IsRunning);

        // Snapshot build count after mount/start — high-frequency PTY output must NEVER rebuild VDOM!
        var buildsAfterStart = control.BuildCount;
        var paintsBeforeOutput = control.PaintCount;

        // Feed 24-bit color + U+23FA record circle + OSC 8 hyperlink + OSC 133 command block.
        pty.Feed("\u001b]133;A\a\u001b[38;2;99;179;237m⏺ Claude\u001b[0m \u001b]8;;https://octoterm.si\aOctopus\u001b]8;;\a\r\n");
        pty.Feed("\u001b]133;C\ahello awaui terminal\r\n\u001b]133;D;0\a");

        PumpUntil(platform, host, () => control.ReadScreenText().Contains("hello awaui terminal"));
        // The PTY buffer updates before the visible frame; a startup repaint can also increment PaintCount.
        PumpUntil(platform, host, () => control.PaintCount > paintsBeforeOutput && control.ReadVisibleTailText().Contains("hello awaui terminal"));

        Assert.Equal(buildsAfterStart, control.BuildCount);
        Assert.Contains("https://octoterm.si", control.ExtractVisibleWebUrls());
        Assert.Contains("hello awaui terminal", control.ReadVisibleTailText());

        // Keyboard input & file drop reach PTY
        control.SendKey(TerminalKey.ArrowUp);
        Assert.True(control.DropPaths(["/tmp/my file.txt"], isWindows: false));
        PumpUntil(platform, host, () => pty.Written.Contains("'/tmp/my file.txt'"));
        Assert.Contains("\u001b[A", pty.Written);

        // CJK IME composition & commit via DrawingSurface.TextInputClient (zero VDOM rebuild!)
        var surfaceEl = FindDrawingSurface(control);
        Assert.NotNull(surfaceEl);
        var ime = surfaceEl!.CustomTextInputClient;
        Assert.NotNull(ime);

        var paintsBeforeIme = control.PaintCount;
        ime!.SetComposition("nihao", new TextInputRange(0, 5));
        platform.RunFrame();
        host.RunFrame();
        Assert.True(control.PaintCount > paintsBeforeIme);
        Assert.Equal(buildsAfterStart, control.BuildCount);
        Assert.True(ime.GetCaretRect().Height > 0f);

        ime.Commit("你好世界");
        PumpUntil(platform, host, () => pty.Written.Contains("你好世界"));
        Assert.Equal(buildsAfterStart, control.BuildCount);

        // Capture real software-rendered bitmap snapshot to verify zero paint exceptions.
        using var snapshot = host.CaptureSnapshot();
        Assert.NotNull(snapshot);
        Assert.True(snapshot.Width > 0 && snapshot.Height > 0);

        await control.CloseAsync();
    }

    [Fact]
    public async Task TerminalControl_FollowsArcThemeChangesAndEmitsDecMode2031Notifications()
    {
        var previousTheme = ArcThemeManager.Peek();
        try
        {
            ArcThemeManager.Apply(b => b.Light());

            var platform = new HeadlessPlatform { DefaultScale = 1 };
            using var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions
            {
                Title = "Terminal Theme Sync",
                Size = new Size(800, 480),
            });
            using var backend = new SoftwareRenderBackend();
            var textEngine = new TestTextEngine();
            using var host = new UIHost(window, backend, textEngine, platform.Dispatcher);

            var pty = new MockPty();
            var control = new TerminalControl();
            var spec = new LaunchSpec("zsh", [], null, new Dictionary<string, string>());

            host.Mount(control);
            platform.RunFrame();
            host.RunFrame();

            Assert.False(control.IsDarkTheme);

            control.Start(spec, pty);
            PumpUntil(platform, host, () => control.IsRunning);

            // Enable DEC mode 2031 color scheme notifications and probe DECRQM + OSC 11 background.
            pty.Feed("\u001b[?2031h\u001b[?2031$p\u001b]11;?\a");
            PumpUntil(platform, host, () =>
                pty.Written.Contains("\u001b[?2031;1$y", StringComparison.Ordinal)
                && pty.Written.Contains("\u001b]11;rgb:fafa/fafa/fafa\u001b\\", StringComparison.Ordinal));

            var buildsBeforeSwitch = control.BuildCount;
            var paintsBeforeSwitch = control.PaintCount;

            // Switch app theme to Dark -> control, session palette, chrome, and DEC 2031 PTY notification must all follow.
            ArcThemeManager.Apply(b => b.Dark());
            PumpUntil(platform, host, () =>
                control.IsDarkTheme
                && control.BuildCount > buildsBeforeSwitch
                && control.PaintCount > paintsBeforeSwitch
                && pty.Written.Contains("\u001b[?997;1n", StringComparison.Ordinal));

            pty.Feed("\u001b]11;?\a");
            PumpUntil(platform, host, () =>
                pty.Written.Contains("\u001b]11;rgb:1616/1616/1717\u001b\\", StringComparison.Ordinal));

            // Install a custom plugin terminal palette override -> mounted terminal updates immediately.
            var customDark = TerminalPalettes.BuildCustom(dark: true, foreground: 0xC0CAF5, background: 0x1A1B26);
            TerminalPalettes.SetCustomOverrides(light: null, dark: customDark);
            platform.RunFrame();
            host.RunFrame();

            pty.Feed("\u001b]11;?\a");
            PumpUntil(platform, host, () =>
                pty.Written.Contains("\u001b]11;rgb:1a1a/1b1b/2626\u001b\\", StringComparison.Ordinal));

            // Switch back to Light -> control and PTY notification follow back to Light.
            ArcThemeManager.Apply(b => b.Light());
            PumpUntil(platform, host, () =>
                !control.IsDarkTheme
                && pty.Written.Contains("\u001b[?997;2n", StringComparison.Ordinal));

            await control.CloseAsync();
        }
        finally
        {
            TerminalPalettes.SetCustomOverrides(null, null);
            ArcThemeManager.Apply(previousTheme);
        }
    }

    [Fact]
    public async Task TerminalControl_PreciseTrackpadWheel_ScrollsLinearlyWithoutDoubleAmplification_630()
    {
        var platform = new HeadlessPlatform { DefaultScale = 1 };
        using var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Terminal Wheel",
            Size = new Size(800, 480),
        });
        using var backend = new SoftwareRenderBackend();
        using var host = new UIHost(window, backend, new TestTextEngine(), platform.Dispatcher);

        var pty = new MockPty();
        var registry = new TerminalSessionRegistry();
        var control = new TerminalControl();
        var spec = new LaunchSpec("zsh", [], null, new Dictionary<string, string>());

        host.Mount(control);
        platform.RunFrame();
        host.RunFrame();

        control.Start(spec, pty, registry, "wheel-test");
        PumpUntil(platform, host, () => control.IsRunning);

        var sb = new StringBuilder(200 * 16);
        for (var i = 0; i < 200; i++) sb.Append("line-").Append(i).Append("\r\n");
        pty.Feed(sb.ToString());
        PumpUntil(platform, host, () => control.ReadVisibleTailText().Contains("line-199", StringComparison.Ordinal));

        var session = registry.Find("wheel-test");
        Assert.NotNull(session);
        static long ReadOffset(TerminalSession s)
        {
            var frame = s.Read(static c => c.CaptureFrame(force: true));
            Assert.NotNull(frame);
            return frame.Scrollbar.Offset;
        }
        var bottomOffset = ReadOffset(session);
        Assert.True(bottomOffset > 100);

        var cellHeight = control.Metrics.CellHeight;
        Assert.True(cellHeight > 1f);
        var center = new Point(200f, 200f);

        // 10 micro trackpad events of 0.25 * cellHeight each (positive RawPointerEvent deltaY = scroll up)
        // = 2.5 lines total -> must scroll exactly 2 lines (not 30!).
        var ts = 100.0;
        for (var i = 0; i < 10; i++)
        {
            ts += 16.0;
            var phase = i == 0 ? ScrollPhase.Began : ScrollPhase.Changed;
            var raw = RawPointerEvent.CreateWheel(
                center,
                0f,
                cellHeight * 0.25f,
                WheelDeltaMode.Pixel,
                precise: true,
                phase,
                ScrollPhase.None,
                PointerButtons.None,
                KeyModifiers.None,
                TimeSpan.FromMilliseconds(ts));
            window.SendPointer(in raw);
            platform.RunFrame();
            host.RunFrame();
        }

        var afterTrackpad = ReadOffset(session);
        Assert.Equal(bottomOffset - 2, afterTrackpad);

        // End trackpad gesture, then send 1 standard discrete mouse wheel notch (100px = 3 lines).
        ts += 16.0;
        var discrete = RawPointerEvent.CreateWheel(
            center,
            0f,
            WheelDeltas.NotchesToPixels(1f, WheelDeltas.DefaultLinesPerNotch),
            WheelDeltaMode.Line,
            precise: false,
            ScrollPhase.None,
            ScrollPhase.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        window.SendPointer(in discrete);
        platform.RunFrame();
        host.RunFrame();

        var afterDiscrete = ReadOffset(session);
        Assert.Equal(afterTrackpad - 3, afterDiscrete);

        await registry.CloseAsync("wheel-test");
    }

    private static DrawingSurfaceElement? FindDrawingSurface(Component root)
    {
        foreach (var el in root.GetRootElements())
        {
            var found = Walk(el);
            if (found is not null) return found;
        }
        return null;
    }

    private static DrawingSurfaceElement? Walk(Element element)
    {
        if (element is DrawingSurfaceElement surface) return surface;
        foreach (var child in element.Children)
        {
            var found = Walk(child);
            if (found is not null) return found;
        }
        return null;
    }
}
