using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class ComposerIdleCaretTests
{
    private static readonly TimeSpan TestIdleDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan BlinkObservationTimeout = TimeSpan.FromMilliseconds(1500);
    // Keep the caret awake through the full observation window even when bitmap polling starts late.
    private static readonly TimeSpan BlinkObservationIdleDelay = BlinkObservationTimeout + TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TestBlinkInterval = TimeSpan.FromMilliseconds(120);
    private const int MinimumCaretRunPixels = 8;

    [AvaloniaFact]
    public void Empty_composer_stops_blinking_after_inactivity_and_resumes_on_text_input()
    {
        // Exercise the real idle timeout independently of shorter deterministic checks.
        if (Environment.GetEnvironmentVariable("OCTOPUS_IDLE_CARET_REPLAY") != "1") return;
        var root = Directory.CreateTempSubdirectory();
        var window = new Window { Width = 1000, Height = 720 };
        AgentGuiTabViewModel? model = null;
        try
        {
            var project = AppHost.Get<IProjectService>().AddProject(root.FullName, "idle");
            var item = Assert.IsType<ProjectItem>(AppHost.Get<IItemOpener>().OpenAgent("codex", new AgentLaunchOptions { Surface = AgentSurface.Gui }));
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window.Content = view;
            window.Show();
            Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready));
            var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("ComposerInput"));
            Assert.True(input.Focus());
            Frames.Pump();
            var presenter = Assert.Single(input.GetVisualDescendants().OfType<TextPresenter>(), p => p.Name == "PART_TextPresenter");
            var interval = presenter.CaretBlinkInterval;
            Assert.True(interval > TimeSpan.Zero);
            Assert.True(string.IsNullOrEmpty(input.Text));
            WaitForIdle(presenter, milliseconds: 35000);
            Assert.True(input.IsFocused);
            window.KeyTextInput("x");
            Frames.Pump();
            Assert.Equal("x", input.Text);
            Assert.Equal("x", model.InputText);
            Assert.Equal(interval, presenter.CaretBlinkInterval);
            Assert.True(input.IsFocused);
        }
        finally
        {
            window.Close();
            model?.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public void Ordinary_draft_edits_leave_caret_visibility_to_the_presenter()
    {
        using var harness = new ComposerHarness(text: "a");
        harness.Input.CaretIndex = 1;
        // A deliberately hidden caret makes an unsolicited ShowCaret observable without racing a blink tick.
        harness.Presenter.HideCaret();
        AssertCaretVisible(harness, visible: false);
        harness.Window.KeyPress(Key.B, RawInputModifiers.None, PhysicalKey.B, null);
        harness.Window.KeyRelease(Key.B, RawInputModifiers.None, PhysicalKey.B, null);
        AssertCaretVisible(harness, visible: false);

        harness.Window.KeyTextInput("b");
        Assert.Equal("ab", harness.Input.Text);
        AssertCaretVisible(harness, visible: false);
    }

    [AvaloniaFact]
    public void Returning_to_a_still_focused_idle_host_restarts_blinking_before_idle_can_recur()
    {
        using var harness = new ComposerHarness(idleDelay: BlinkObservationIdleDelay);
        WaitForIdle(harness.Presenter);
        harness.IdleCaret.SetHostVisible(false);
        Frames.Pump();
        Assert.True(harness.Input.IsFocused);
        harness.IdleCaret.SetHostVisible(true);
        AssertCaretVisible(harness, visible: true);
        AssertCaretBlinks(harness);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Keyboard_activity_restores_blinking_and_rearms_the_empty_idle_timeout()
    {
        using var harness = new ComposerHarness(idleDelay: BlinkObservationIdleDelay);
        WaitForIdle(harness.Presenter);
        AssertCaretVisible(harness, visible: true);

        harness.Window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        harness.Window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        AssertCaretVisible(harness, visible: true);
        AssertCaretBlinks(harness);
        Assert.True(string.IsNullOrEmpty(harness.Input.Text));

        WaitForIdle(harness.Presenter);
        harness.Window.KeyTextInput("x");
        Frames.Pump();
        Assert.Equal("x", harness.Input.Text);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Mouse_press_restores_blinking_and_rearms_the_empty_idle_timeout()
    {
        using var harness = new ComposerHarness(idleDelay: BlinkObservationIdleDelay);
        WaitForIdle(harness.Presenter);
        var center = harness.Input.TranslatePoint(new Point(harness.Input.Bounds.Width / 2, harness.Input.Bounds.Height / 2), harness.Window);
        Assert.True(center.HasValue);

        harness.Window.MouseDown(center.Value, MouseButton.Left);
        harness.Window.MouseUp(center.Value, MouseButton.Left);
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        AssertCaretVisible(harness, visible: true);
        AssertCaretBlinks(harness);

        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Nonempty_composer_keeps_blinking_and_clearing_text_rearms_the_idle_timeout()
    {
        using var harness = new ComposerHarness("draft");
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        harness.Input.Text = "";
        Frames.Pump();
        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Interval_changes_during_idle_use_the_latest_binding_after_wake()
    {
        AssertLatestIntervalAfterWake(TimeSpan.FromMilliseconds(240));
        AssertLatestIntervalAfterWake(TimeSpan.Zero);
    }

    [AvaloniaFact]
    public void Ime_preedit_blocks_idle_and_starting_preedit_restores_blinking()
    {
        using var harness = new ComposerHarness();
        harness.Presenter.PreeditText = "ime";
        Frames.Pump();
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        harness.Presenter.PreeditText = null;
        Frames.Pump();
        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);

        harness.Presenter.PreeditText = "ime";
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Blur_restores_blinking_hides_the_steady_caret_and_focus_rearms_the_idle_timeout()
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);

        Assert.True(harness.OtherFocus.Focus());
        Frames.Pump();
        Assert.False(harness.Input.IsFocused);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        AssertCaretVisible(harness, visible: false);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        Assert.True(harness.Input.Focus());
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        WaitForIdle(harness.Presenter);
        AssertCaretVisible(harness, visible: true);
    }

    [AvaloniaFact]
    public void Detach_restores_blinking_cancels_stale_idle_work_and_reattachment_rearms()
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);

        harness.Window.Content = null;
        Frames.Pump();
        Assert.False(harness.Input.IsAttachedToVisualTree());
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        harness.Window.Content = harness.ContentRoot;
        Frames.Pump();
        Assert.True(harness.Input.Focus());
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Hidden_host_restores_blinking_and_visible_host_rearms_the_idle_timeout()
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);

        harness.IdleCaret.SetHostVisible(false);
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        Assert.True(harness.Input.IsFocused);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        harness.IdleCaret.SetHostVisible(true);
        Frames.Pump();
        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Hidden_visual_restores_blinking_and_visible_focused_input_rearms()
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);

        harness.ContentRoot.IsVisible = false;
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        harness.ContentRoot.IsVisible = true;
        Frames.Pump();
        if (!harness.Input.IsFocused)
        {
            Assert.True(harness.Input.Focus());
            Frames.Pump();
        }
        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Readonly_input_restores_blinking_and_editable_input_rearms()
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);

        harness.Input.IsReadOnly = true;
        Frames.Pump();
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
        PumpFor(TestIdleDelay * 3);
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);

        harness.Input.IsReadOnly = false;
        Frames.Pump();
        WaitForIdle(harness.Presenter);
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);
    }

    [AvaloniaFact]
    public void Retemplate_restores_blinking_and_the_new_presenter_rearms()
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);
        var template = harness.Input.Template;
        Assert.NotNull(template);

        harness.Input.Template = null;
        Frames.Pump();
        harness.Input.Template = template;
        Frames.Pump();

        var presenter = Assert.Single(harness.Input.GetVisualDescendants().OfType<TextPresenter>(), p => p.Name == "PART_TextPresenter");
        Assert.NotSame(harness.Presenter, presenter);
        Assert.Equal(TestBlinkInterval, presenter.CaretBlinkInterval);
        Assert.True(harness.Input.IsFocused);
        WaitForIdle(presenter);
        Assert.Equal(TimeSpan.Zero, presenter.CaretBlinkInterval);
    }

    private static void AssertLatestIntervalAfterWake(TimeSpan interval)
    {
        using var harness = new ComposerHarness();
        WaitForIdle(harness.Presenter);
        harness.Input.CaretBlinkInterval = interval;
        Frames.Pump();
        Assert.Equal(TimeSpan.Zero, harness.Presenter.CaretBlinkInterval);

        harness.Window.KeyTextInput("x");
        Frames.Pump();
        Assert.Equal(interval, harness.Presenter.CaretBlinkInterval);
    }

    private static void WaitForIdle(TextPresenter presenter, int milliseconds = 3000)
    {
        var timer = Stopwatch.StartNew();
        while (presenter.CaretBlinkInterval != TimeSpan.Zero && timer.ElapsedMilliseconds < milliseconds)
        {
            Thread.Sleep(16);
            Frames.Pump();
        }
        Assert.Equal(TimeSpan.Zero, presenter.CaretBlinkInterval);
    }

    private static void PumpFor(TimeSpan duration)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < duration)
        {
            Thread.Sleep(8);
            Frames.Pump();
        }
    }

    private static void AssertCaretBlinks(ComposerHarness harness)
    {
        var timer = Stopwatch.StartNew();
        var sawOff = false;
        var sawOnAfterOff = false;
        while (timer.Elapsed < BlinkObservationTimeout && !sawOnAfterOff)
        {
            Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
            var visible = HasCaretPixels(harness.Window);
            if (!visible)
            {
                sawOff = true;
            }
            else if (sawOff)
            {
                sawOnAfterOff = true;
            }
            Thread.Sleep(8);
        }
        Assert.True(sawOff, "The restored caret did not enter its OFF blink phase before idle could recur.");
        Assert.True(sawOnAfterOff, "The restored caret did not return to its ON blink phase before idle could recur.");
        Assert.Equal(TestBlinkInterval, harness.Presenter.CaretBlinkInterval);
    }

    private static void AssertCaretVisible(ComposerHarness harness, bool visible)
    {
        Assert.Equal(visible, HasCaretPixels(harness.Window));
    }

    private static bool HasCaretPixels(Window window)
    {
        Frames.Pump();
        var width = Math.Max(1, (int)Math.Ceiling(window.Width));
        var height = Math.Max(1, (int)Math.Ceiling(window.Height));
        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(window);
        var pixelSize = bitmap.PixelSize;
        var stride = pixelSize.Width * 4;
        var buffer = new byte[stride * pixelSize.Height];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(buffer, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, pixelSize.Width, pixelSize.Height), handle.AddrOfPinnedObject(), buffer.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        for (var x = 0; x < pixelSize.Width; x++)
        {
            var contiguousCaretPixels = 0;
            for (var y = 0; y < pixelSize.Height; y++)
            {
                var index = y * stride + x * 4;
                if (!IsSaturatedGreenPixel(buffer, index))
                {
                    contiguousCaretPixels = 0;
                    continue;
                }
                contiguousCaretPixels++;
                if (contiguousCaretPixels >= MinimumCaretRunPixels) return true;
            }
        }
        return false;
    }

    private static bool IsSaturatedGreenPixel(byte[] buffer, int index)
    {
        return buffer[index + 3] >= 224
            && buffer[index] <= 32
            && buffer[index + 1] >= 224
            && buffer[index + 2] <= 32;
    }

    private sealed class ComposerHarness : IDisposable
    {
        public ComposerHarness(string? text = null, TimeSpan? idleDelay = null)
        {
            Input = new TextBox
            {
                Width = 360,
                Height = 72,
                AcceptsReturn = true,
                Background = Brushes.White,
                Foreground = Brushes.Black,
                CaretBrush = Brushes.Lime,
                CaretBlinkInterval = TestBlinkInterval,
                Text = text,
            };
            Input.Classes.Add("inline-name");
            OtherFocus = new TextBox { Width = 240, Height = 32, Text = "other" };
            OtherFocus.Classes.Add("inline-name");
            ContentRoot = new StackPanel
            {
                Background = Brushes.White,
                Children = { Input, OtherFocus },
            };
            Window = new Window
            {
                Width = 420,
                Height = 150,
                Background = Brushes.White,
                Content = ContentRoot,
            };
            Window.Show();
            Frames.Pump();
            Assert.True(Input.Focus());
            Frames.Pump();
            Presenter = Assert.Single(Input.GetVisualDescendants().OfType<TextPresenter>(), p => p.Name == "PART_TextPresenter");
            // Initial focus and layout can take longer than the shortened test idle delay.
            IdleCaret = new ComposerIdleCaret(Input, idleDelay ?? TestIdleDelay);
            Assert.Equal(TestBlinkInterval, Presenter.CaretBlinkInterval);
        }

        public Window Window { get; }
        public StackPanel ContentRoot { get; }
        public TextBox Input { get; }
        public TextBox OtherFocus { get; }
        public TextPresenter Presenter { get; }
        public ComposerIdleCaret IdleCaret { get; }

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
