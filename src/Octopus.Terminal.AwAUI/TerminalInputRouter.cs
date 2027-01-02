using System.Buffers;
using AwA.Arc.Terminal;
using AwAUI.Platform;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Turns what the view reports (keys, text, pointer, focus) into bytes for the process or into selection and
/// scrolling on the core. Used from the UI thread only.
/// </summary>
public sealed class TerminalInputRouter(
    TerminalSession session,
    Func<ITerminalKeymap> keymap,
    Func<Task<string?>> getClipboardText,
    Func<Task<string?>> saveClipboardImage,
    Func<string, Task> setClipboardText,
    Func<string, bool, Task<bool>> allowPaste,
    Action openSearch,
    Func<bool>? focusRecovery = null,
    TimeProvider? timeProvider = null,
    Func<bool>? scrollOnInput = null) : IDisposable
{
    private const KeyMods Relevant = KeyMods.Shift | KeyMods.Ctrl | KeyMods.Alt | KeyMods.Super;
    private const int WheelLinesPerNotch = WheelDeltas.DefaultLinesPerNotch;
    private const int MaxWheelRepeatBatch = 256;
    private static readonly TimeSpan MultiClickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan WheelRemainderTimeout = TimeSpan.FromMilliseconds(500);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly InputEncoder _encoder = new() { OptionAsAlt = OptionAsAlt.Both };
    private ViewportPoint _lastClick;
    private long _lastClickAt;
    private int _clickCount;
    private ViewportPoint _dragStart;
    private bool _dragging;
    private bool _pasting;
    private double _wheelPixelRemainder;
    private long _lastWheelTimestamp;
    private bool _hasLastWheel;

    /// <summary>A non-text key. Sets <see cref="TerminalKeyEventArgs.Handled"/> when it was consumed.</summary>
    public void HandleKey(TerminalKeyEventArgs e)
    {
        var input = WithCodepoint(e.Input);
        if (input.Action == KeyAction.Press && (input.Mods & Relevant) == KeyMods.Shift)
        {
            ViewportScroll? scroll = input.Key switch
            {
                TerminalKey.PageUp => ViewportScroll.Lines(-Math.Max(1, session.Size.Rows - 1)),
                TerminalKey.PageDown => ViewportScroll.Lines(Math.Max(1, session.Size.Rows - 1)),
                TerminalKey.Home => ViewportScroll.Top,
                TerminalKey.End => ViewportScroll.Bottom,
                _ => null,
            };
            if (scroll is { } target && !session.CachedInputModes.AlternateScreen)
            {
                ResetWheelAccumulator();
                session.Use(c => c.ScrollViewport(target));
                e.Handled = true;
                return;
            }
        }
        var shortcut = keymap().Match(input);
        if (shortcut != TerminalShortcut.None && RunShortcut(shortcut))
        {
            if (shortcut == TerminalShortcut.Copy && (input.Mods & Relevant) == KeyMods.Ctrl) session.Use(c => c.ClearSelection());
            e.Handled = true;
            return;
        }

        var modes = session.CachedInputModes;
        if (input.Action == KeyAction.Press && Translate(input, modes) is { } text)
        {
            PrepareViewportForInput(clearSelection: false);
            session.Send(text);
            e.Handled = true;
            return;
        }

        if (input.Action != KeyAction.Release && !IsModifier(input.Key))
        {
            PrepareViewportForInput(clearSelection: false);
        }
        _encoder.Apply(modes);
        Span<byte> buffer = stackalloc byte[128];
        var n = _encoder.EncodeKey(input, buffer);
        if (n > 0)
        {
            session.Send(buffer[..n]);
            e.Handled = true;
        }
    }

    /// <summary>Shift, Control, Alt/Option, Meta/Command and Caps Lock.</summary>
    public static bool IsModifier(TerminalKey key) => key is
        TerminalKey.ShiftLeft or TerminalKey.ShiftRight
        or TerminalKey.ControlLeft or TerminalKey.ControlRight
        or TerminalKey.AltLeft or TerminalKey.AltRight
        or TerminalKey.MetaLeft or TerminalKey.MetaRight
        or TerminalKey.CapsLock;

    /// <summary>
    /// A key that did not come from the keyboard (a key of a touch key bar): sent as the same key press would be, in
    /// the terminal's current modes (arrow keys differ in a full-screen program). No app shortcut is matched.
    /// </summary>
    public void SendKey(TerminalKey key, KeyMods mods = KeyMods.None)
    {
        var input = WithCodepoint(new KeyInput(key, KeyAction.Press, mods));
        var modes = session.CachedInputModes;
        PrepareViewportForInput(clearSelection: false);
        if (Translate(input, modes) is { } text)
        {
            session.Send(text);
            return;
        }
        _encoder.Apply(modes);
        Span<byte> buffer = stackalloc byte[128];
        var n = _encoder.EncodeKey(input, buffer);
        if (n > 0) session.Send(buffer[..n]);
    }

    /// <summary>Fills the US-layout unshifted codepoint when only a physical key is reported.</summary>
    public static KeyInput WithCodepoint(in KeyInput input)
    {
        if (input.UnshiftedCodepoint != 0) return input;
        var key = input.Key;
        uint cp = key switch
        {
            >= TerminalKey.A and <= TerminalKey.Z => (uint)('a' + (key - TerminalKey.A)),
            >= TerminalKey.Digit0 and <= TerminalKey.Digit9 => (uint)('0' + (key - TerminalKey.Digit0)),
            TerminalKey.Backquote => '`',
            TerminalKey.Backslash => '\\',
            TerminalKey.BracketLeft => '[',
            TerminalKey.BracketRight => ']',
            TerminalKey.Comma => ',',
            TerminalKey.Equal => '=',
            TerminalKey.Minus => '-',
            TerminalKey.Period => '.',
            TerminalKey.Quote => '\'',
            TerminalKey.Semicolon => ';',
            TerminalKey.Slash => '/',
            TerminalKey.Space => ' ',
            _ => 0,
        };
        return cp == 0 ? input : input with { UnshiftedCodepoint = cp };
    }

    /// <summary>
    /// Keys that other terminals turn into the plain bytes shells and agent CLIs understand, where the encoder would
    /// send a CSI sequence they ignore. Null when the key goes through the encoder.
    /// </summary>
    public static string? Translate(in KeyInput input, in InputModes modes)
    {
        var mods = input.Mods & Relevant;
        if (input.Key == TerminalKey.J && mods == KeyMods.Ctrl) return "\n";

        if (modes.KittyFlags != 0 || modes.AlternateScreen) return null;
        return (input.Key, mods) switch
        {
            (TerminalKey.Enter, KeyMods.Shift) => "\n",
            (TerminalKey.ArrowLeft, KeyMods.Super) => "\u0001",
            (TerminalKey.ArrowRight, KeyMods.Super) => "\u0005",
            (TerminalKey.Backspace, KeyMods.Super) => "\u0015",
            (TerminalKey.ArrowLeft, KeyMods.Alt) => "\u001bb",
            (TerminalKey.ArrowRight, KeyMods.Alt) => "\u001bf",
            _ => null,
        };
    }

    private const int BulkTextBracketThreshold = 16;

    /// <summary>Printable text, including what an input method committed.</summary>
    public void HandleText(string text)
    {
        if (text.Length == 0) return;

        // Avoid contending for the VT core lock on every IME/voice commit while PTY output is streaming (#545, #629).
        PrepareViewportForInput(clearSelection: true);

        // Long or multiline voice/IME batch commits are wrapped in Bracketed Paste when the CLI enabled DEC 2004
        // so the TUI processes the batch as a single edit instead of interleaving hundreds of redraws with streaming (#545).
        if (IsBulkTextCommit(text))
        {
            var writer = new ArrayBufferWriter<byte>(text.Length * 3 + 16);
            var encoded = session.Read(c =>
                c.ReadInputModes().BracketedPaste
                && c.EncodePaste(text, allowUnsafe: true, writer) == PasteOutcome.Written);
            if (encoded && writer.WrittenCount > 0)
            {
                session.Send(writer.WrittenSpan);
                return;
            }
        }

        session.Send(text);
    }

    internal static bool IsBulkTextCommit(string text) =>
        text.Length >= BulkTextBracketThreshold || text.IndexOfAny(['\r', '\n']) >= 0;

    /// <summary>Focus in/out, reported to programs that asked for it (mode 1004).</summary>
    public void HandleFocus(bool focused)
    {
        if (!session.CachedInputModes.FocusEvents) return;
        Span<byte> buffer = stackalloc byte[16];
        var n = InputEncoder.EncodeFocus(focused, buffer);
        if (n > 0) session.Send(buffer[..n]);
    }

    /// <summary>Mouse and wheel.</summary>
    public void HandlePointer(TerminalPointerEventArgs e)
    {
        var modes = session.CachedInputModes;
        var reporting = modes.MouseTracking != MouseTracking.None && !e.Mouse.Mods.HasFlag(KeyMods.Shift);

        if (e.Kind == TerminalPointerKind.Wheel)
        {
            e.Handled = HandleWheel(e, modes);
            return;
        }
        if (reporting)
        {
            if (e.Kind == TerminalPointerKind.Press) _dragging = true;
            else if (e.Kind == TerminalPointerKind.Release) _dragging = false;
            _encoder.Apply(modes);
            Span<byte> buffer = stackalloc byte[64];
            var n = _encoder.EncodeMouse(e.Mouse, e.Geometry, anyButtonPressed: _dragging, buffer);
            if (n > 0) session.Send(buffer[..n]);
            return;
        }

        switch (e.Kind)
        {
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Left:
                var now = Environment.TickCount64;
                _clickCount = now - _lastClickAt < MultiClickInterval.TotalMilliseconds && _lastClick == e.Cell
                    ? Math.Min(_clickCount + 1, 3)
                    : 1;
                (_lastClick, _lastClickAt) = (e.Cell, now);
                _dragStart = e.Cell;
                _dragging = true;
                var cell = e.Cell;
                var count = _clickCount;
                session.Use(c =>
                {
                    switch (count)
                    {
                        case 2: TrySelect(c, SelectionRequest.Word(ClampToGrid(cell, c.Size))); break;
                        case 3: TrySelect(c, SelectionRequest.Line(ClampToGrid(cell, c.Size))); break;
                        default: c.ClearSelection(); break;
                    }
                });
                break;
            case TerminalPointerKind.Move when _dragging && _clickCount == 1:
                var (start, end) = (_dragStart, e.Cell);
                session.Use(c => TrySelect(c, SelectionRequest.Range(ClampToGrid(start, c.Size), ClampToGrid(end, c.Size))));
                break;
            case TerminalPointerKind.Release when e.Mouse.Button == MouseButton.Left:
                _dragging = false;
                break;
            case TerminalPointerKind.Release when e.Mouse.Button == MouseButton.Right && keymap().CopyWithoutShift:
                var selected = session.Read(c => c.GetSelectionText());
                if (!string.IsNullOrEmpty(selected))
                {
                    _ = setClipboardText(selected);
                    session.Use(c => c.ClearSelection());
                }
                else
                {
                    _ = PasteAsync();
                }
                e.Handled = true;
                break;
        }
    }

    private void ResetWheelAccumulator()
    {
        _wheelPixelRemainder = 0;
        _hasLastWheel = false;
    }

    private bool HandleWheel(TerminalPointerEventArgs e, InputModes modes)
    {
        if (e.WheelScrollPhase is ScrollPhase.MayBegin or ScrollPhase.Began or ScrollPhase.Cancelled)
        {
            ResetWheelAccumulator();
        }

        if (e.WheelDelta == 0 || !double.IsFinite(e.WheelDelta))
        {
            if (e.WheelMomentumPhase is ScrollPhase.Ended or ScrollPhase.Cancelled)
            {
                ResetWheelAccumulator();
            }
            return false;
        }

        ResolveWheelSteps(e, out var lineSteps, out var mouseSteps);

        if (e.WheelScrollPhase == ScrollPhase.Cancelled
            || e.WheelMomentumPhase is ScrollPhase.Ended or ScrollPhase.Cancelled)
        {
            ResetWheelAccumulator();
        }

        if (modes.MouseTracking != MouseTracking.None && !e.Mouse.Mods.HasFlag(KeyMods.Shift))
        {
            if (mouseSteps == 0) return true;
            var count = Math.Min(Math.Abs(mouseSteps), MaxWheelRepeatBatch);
            var button = mouseSteps > 0 ? MouseButton.WheelUp : MouseButton.WheelDown;
            _encoder.Apply(modes);
            var mouse = e.Mouse with { Action = MouseAction.Press, Button = button };
            Span<byte> single = stackalloc byte[64];
            var n = _encoder.EncodeMouse(mouse, e.Geometry, anyButtonPressed: false, single);
            if (n > 0)
            {
                if (count == 1)
                {
                    session.Send(single[..n]);
                }
                else
                {
                    var total = n * count;
                    var batch = total <= 512 ? stackalloc byte[total] : new byte[total];
                    for (var i = 0; i < count; i++) single[..n].CopyTo(batch.Slice(i * n, n));
                    session.Send(batch);
                }
            }
            return true;
        }

        if (modes.AlternateScreen && modes.AlternateScroll)
        {
            if (lineSteps == 0) return true;
            var count = Math.Min(Math.Abs(lineSteps), MaxWheelRepeatBatch);
            var key = lineSteps > 0 ? TerminalKey.ArrowUp : TerminalKey.ArrowDown;
            _encoder.Apply(modes);
            Span<byte> single = stackalloc byte[32];
            var n = _encoder.EncodeKey(new KeyInput(key, KeyAction.Press, KeyMods.None), single);
            if (n > 0)
            {
                var total = n * count;
                var batch = total <= 512 ? stackalloc byte[total] : new byte[total];
                for (var i = 0; i < count; i++) single[..n].CopyTo(batch.Slice(i * n, n));
                session.Send(batch);
            }
            return true;
        }

        if (lineSteps == 0) return true;
        session.Use(c => c.ScrollViewport(ViewportScroll.Lines(-lineSteps)));
        return true;
    }

    private void ResolveWheelSteps(TerminalPointerEventArgs e, out int lineSteps, out int mouseSteps)
    {
        if (e.WheelIsPrecise)
        {
            if (_hasLastWheel && _timeProvider.GetElapsedTime(_lastWheelTimestamp) > WheelRemainderTimeout)
            {
                _wheelPixelRemainder = 0;
            }
            _lastWheelTimestamp = _timeProvider.GetTimestamp();
            _hasLastWheel = true;

            var cellHeight = Math.Max(1.0, e.Geometry.CellHeight);
            if (_wheelPixelRemainder != 0 && Math.Sign(_wheelPixelRemainder) != Math.Sign(e.WheelDelta))
            {
                _wheelPixelRemainder = 0;
            }

            _wheelPixelRemainder += e.WheelDelta;
            var wholeLines = (int)Math.Truncate(_wheelPixelRemainder / cellHeight);
            _wheelPixelRemainder -= wholeLines * cellHeight;
            lineSteps = wholeLines;
            mouseSteps = wholeLines;
            return;
        }

        ResetWheelAccumulator();
        var sign = Math.Sign(e.WheelDelta);
        if (e.WheelDeltaMode == WheelDeltaMode.Page)
        {
            var pageLines = Math.Max(1, session.Size.Rows - 1);
            lineSteps = sign * pageLines;
            mouseSteps = sign * Math.Max(1, (int)Math.Round(pageLines / (double)WheelLinesPerNotch, MidpointRounding.AwayFromZero));
            return;
        }

        var lines = Math.Max(1, (int)Math.Round(Math.Abs(e.WheelDelta) / WheelDeltas.PixelsPerLine, MidpointRounding.AwayFromZero));
        var notches = Math.Max(1, (int)Math.Round(lines / (double)WheelLinesPerNotch, MidpointRounding.AwayFromZero));
        lineSteps = sign * lines;
        mouseSteps = sign * notches;
    }

    private bool RunShortcut(TerminalShortcut shortcut)
    {
        switch (shortcut)
        {
            case TerminalShortcut.Copy:
                var text = session.Read(c => c.GetSelectionText());
                if (string.IsNullOrEmpty(text)) return false;
                _ = setClipboardText(text);
                return true;
            case TerminalShortcut.Paste:
                _ = PasteAsync();
                return true;
            case TerminalShortcut.Clear:
                session.ClearScreen();
                return true;
            case TerminalShortcut.Find:
                openSearch();
                return true;
            case TerminalShortcut.FocusRecovery:
                return focusRecovery?.Invoke() == true;
            case TerminalShortcut.SelectAll:
                session.Use(c => c.Select(SelectionRequest.All()));
                return true;
            case TerminalShortcut.PreviousPrompt:
                return !session.CachedInputModes.AlternateScreen && session.JumpToPreviousPrompt();
            case TerminalShortcut.NextPrompt:
                return !session.CachedInputModes.AlternateScreen && session.JumpToNextPrompt();
            case TerminalShortcut.PreviousFailedCommand:
                return !session.CachedInputModes.AlternateScreen && session.JumpToPreviousFailedCommand();
            default:
                return false;
        }
    }

    /// <summary>Pastes the clipboard text, wrapped the way the program asked for.</summary>
    public async Task PasteAsync()
    {
        var text = await getClipboardText().ConfigureAwait(true);
        if (string.IsNullOrEmpty(text)) text = await saveClipboardImage().ConfigureAwait(true);
        if (string.IsNullOrEmpty(text)) return;
        if (_pasting) return;
        _pasting = true;
        try
        {
            if (!await allowPaste(text, session.ReadInputModes().BracketedPaste).ConfigureAwait(true)) return;
        }
        finally { _pasting = false; }
        var writer = new ArrayBufferWriter<byte>();
        var outcome = session.Read(c => c.EncodePaste(text, allowUnsafe: true, writer));
        if (outcome == PasteOutcome.Written)
        {
            PrepareViewportForInput(clearSelection: false);
            session.Send(writer.WrittenSpan);
        }
    }

    /// <summary>Pastes explicit text (such as dropped file paths), honoring bracketed paste without multiline confirmation.</summary>
    public void PasteText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var writer = new ArrayBufferWriter<byte>();
        var outcome = session.Read(c => c.EncodePaste(text, allowUnsafe: true, writer));
        if (outcome == PasteOutcome.Written)
        {
            PrepareViewportForInput(clearSelection: true);
            session.Send(writer.WrittenSpan);
        }
    }

    private void PrepareViewportForInput(bool clearSelection)
    {
        var shouldScroll = (scrollOnInput?.Invoke() ?? true) && !session.IsViewportAtBottomCached;
        var shouldClear = clearSelection
            && session.HasSelectionCached
            && (shouldScroll || session.IsViewportAtBottomCached);
        if (!shouldScroll && !shouldClear) return;

        if (shouldScroll) ResetWheelAccumulator();
        session.Use(c =>
        {
            if (shouldScroll) c.ScrollViewport(ViewportScroll.Bottom);
            if (shouldClear && c.HasSelection) c.ClearSelection();
        });
    }

    public void Dispose() => _encoder.Dispose();

    /// <summary>Brings a cell inside the grid.</summary>
    public static ViewportPoint ClampToGrid(ViewportPoint cell, TerminalSize size) =>
        size.Columns <= 0 || size.Rows <= 0
            ? cell
            : new ViewportPoint(Math.Clamp(cell.Column, 0, size.Columns - 1), Math.Clamp(cell.Row, 0, size.Rows - 1));

    private static void TrySelect(TerminalCore core, SelectionRequest request)
    {
        try { core.Select(request); }
        catch (ArgumentOutOfRangeException) { }
        catch (InvalidOperationException) { }
    }
}
