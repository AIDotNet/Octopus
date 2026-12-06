using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Terminal.Core;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Terminals;

/// <summary>
/// One session's terminal (design/ui/移动端布局方案.html, A ③ and "终端页"). The terminal is the same control the
/// desktop uses; what feeds it is the session on the host.
/// </summary>
/// <remarks>
/// While only looking the terminal keeps the host's size (it is a mirror, design/12-远程操作.md §4.4). Single-finger
/// vertical drag scrolls scrollback (or sends arrow keys on the alternate screen), and long-press opens a selectable
/// text sheet for copying terminal output.
/// </remarks>
public partial class TerminalPage : Page, ITerminalSurface, IClosablePage
{
    /// <summary>How often the screen is read for an agent's choices while the page is showing.</summary>
    private static readonly TimeSpan ReplyRefresh = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan ReadyMaxWait = TimeSpan.FromMilliseconds(1200);
    private const double TouchScrollSlop = 10;

    private readonly TerminalViewModel _viewModel;
    private readonly DispatcherTimer _replies;
    private readonly LongPress _terminalLongPress;
    private DispatcherTimer? _readyPoll;
    private DateTime _startedAtUtc;
    private bool _attached;
    private bool _started;
    private bool _closed;

    // Single-finger touch vertical scroll tracking on the terminal surface.
    private int? _touchScrollPointerId;
    private Point _touchScrollStart;
    private double _touchScrollLastY;
    private double _touchScrollRemainder;
    private bool _touchScrolling;

    public TerminalPage(TerminalViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _replies = new DispatcherTimer { Interval = ReplyRefresh };
        _replies.Tick += OnReplyRefreshTick;
        // Before the terminal sees it: text typed while Ctrl/Alt is armed becomes a control/meta sequence,
        // ONLY when focus & input target are inside the terminal itself (never Overlay/Sheet/Dialog/Composer).
        AddHandler(TextInputEvent, OnTextTyped, RoutingStrategies.Tunnel);
        Composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);

        Terminal.IsMirror = viewModel.IsMirror;
        Terminal.ConfirmMultilinePaste = MobilePreferences.Current.TerminalPasteConfirm;
        Terminal.PasteConfirmer = (text, preview) => _viewModel.ConfirmDirectPasteAsync(text, preview);
        Terminal.FrameUpdated += OnTerminalFrameUpdated;
        Terminal.StartFailed += OnTerminalStartFailed;
        Terminal.Exited += OnTerminalExited;
        Terminal.AddHandler(PointerPressedEvent, OnTerminalPointerPressed, RoutingStrategies.Tunnel);
        Terminal.AddHandler(PointerMovedEvent, OnTerminalPointerMoved, RoutingStrategies.Tunnel);
        Terminal.AddHandler(PointerReleasedEvent, OnTerminalPointerReleased, RoutingStrategies.Tunnel);
        Terminal.AddHandler(PointerCaptureLostEvent, OnTerminalPointerCaptureLost, RoutingStrategies.Tunnel);
        _terminalLongPress = new LongPress(
            Terminal,
            _ =>
            {
                if (_touchScrolling) return false;
                OpenSelectText();
                return true;
            },
            delay: TimeSpan.FromMilliseconds(650),
            ignoreInteractiveControls: false,
            edgeGuard: 16);

        MobilePreferences.Current.Changed += OnPreferencesChanged;
        viewModel.Attach(this);
        // Defer PTY attach past frame 1 so NavigationStack.Push starts smoothly with the terminal skeleton visible.
        Dispatcher.UIThread.Post(StartTerminalIfOpen, DispatcherPriority.Loaded);
    }

    public void SendText(string text) => Terminal.SendText(text);

    public void SendKey(TerminalKey key, KeyMods mods) => Terminal.SendKey(key, mods);

    public string ReadScreenText() => Terminal.ReadScreenText();

    public string ReadTailText(int maxLines = 16) => Terminal.ReadVisibleTailText(maxLines);

    // What fits this phone, not what the terminal has: while only looking the two differ.
    public (int Columns, int Rows)? GridSize => Terminal.ViewGridSize ?? Terminal.GridSize;

    public void FocusTerminal() => Terminal.FocusTerminal();

    public Task<PickedImage?> PickImageAsync() => MobileHost.PickImage(TopLevel.GetTopLevel(this));

    public async Task<string?> ReadClipboardTextAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return null;
        try
        {
            return await clipboard.TryGetTextAsync();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<bool> WriteClipboardTextAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return false;
        try
        {
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Reconnect()
    {
        if (_closed) return;
        StopReadyPoll();
        _started = true;
        _startedAtUtc = DateTime.UtcNow;
        Terminal.Start(_viewModel.Spec, _viewModel.Factory);
        if (Terminal.ReadVisibleTailText(4).Trim().Length > 0)
        {
            _viewModel.MarkTerminalReady();
            return;
        }
        StartReadyPoll();
    }

    public void OpenSelectText()
    {
        if (_closed) return;
        var text = Terminal.ReadVisibleTailText(80);
        if (string.IsNullOrWhiteSpace(text)) text = Terminal.ReadScreenText();
        SelectTextField.Text = text ?? "";
        SelectTextSheet.IsOpen = true;
    }

    /// <summary>
    /// Scrolls the terminal scrollback by <paramref name="lineDelta"/> lines (negative = up into history, positive = down
    /// toward latest), or sends arrow keys when no scrollback bar is active (e.g. alternate screen apps).
    /// </summary>
    internal bool ScrollTerminalByLines(int lineDelta)
    {
        if (lineDelta == 0 || _closed) return false;
        var scrollBar = Terminal.GetVisualDescendants().OfType<ScrollBar>().FirstOrDefault();
        if (scrollBar is not null && scrollBar.Maximum > scrollBar.Minimum)
        {
            var next = Math.Clamp(scrollBar.Value + lineDelta, scrollBar.Minimum, scrollBar.Maximum);
            if (Math.Abs(next - scrollBar.Value) > 0.001)
            {
                scrollBar.Value = next;
                return true;
            }
            return false;
        }

        var key = lineDelta < 0 ? TerminalKey.ArrowUp : TerminalKey.ArrowDown;
        var steps = Math.Min(Math.Abs(lineDelta), 12);
        for (var i = 0; i < steps; i++)
        {
            Terminal.SendKey(key, KeyMods.None);
        }
        return steps > 0;
    }

    /// <summary>The page left the stack: the connection to the session ends (the program on the host keeps running).</summary>
    public void OnClosed()
    {
        _closed = true;
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        RemoveHandler(TextInputEvent, OnTextTyped);
        Composer.RemoveHandler(KeyDownEvent, OnComposerKeyDown);
        Terminal.RemoveHandler(PointerPressedEvent, OnTerminalPointerPressed);
        Terminal.RemoveHandler(PointerMovedEvent, OnTerminalPointerMoved);
        Terminal.RemoveHandler(PointerReleasedEvent, OnTerminalPointerReleased);
        Terminal.RemoveHandler(PointerCaptureLostEvent, OnTerminalPointerCaptureLost);
        _terminalLongPress.Dispose();
        Terminal.FrameUpdated -= OnTerminalFrameUpdated;
        Terminal.StartFailed -= OnTerminalStartFailed;
        Terminal.Exited -= OnTerminalExited;
        Terminal.PasteConfirmer = null;
        _replies.Stop();
        _replies.Tick -= OnReplyRefreshTick;
        StopReadyPoll();
        _viewModel.Dispose();
        if (_started) _ = Terminal.CloseAsync();
    }

    private void OnPreferencesChanged()
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed) Terminal.ConfirmMultilinePaste = MobilePreferences.Current.TerminalPasteConfirm;
        });
    }

    private void OnTerminalFrameUpdated(object? sender, EventArgs e)
    {
        if (!_closed && (_viewModel.IsInitialLoading || _viewModel.HasConnectionBanner)
            && _viewModel.Session.Project.Host.Link != HostLink.Offline)
        {
            StopReadyPoll();
            _viewModel.MarkTerminalReady();
        }
        ScheduleReplyRefresh();
    }

    private void OnTerminalStartFailed(object? sender, Exception error)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            StopReadyPoll();
            _viewModel.ReportConnectionIssue(error.Message);
        });
    }

    private void OnTerminalExited(object? sender, int? exitCode)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            StopReadyPoll();
            var offline = MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
            var message = exitCode is { } code ? $"{offline} ({code})" : offline;
            _viewModel.ReportConnectionIssue(message);
        });
    }

    private void ScheduleReplyRefresh()
    {
        if (_closed || !_attached || !IsVisible || MobileHost.IsBackgrounded) return;
        if (!_replies.IsEnabled)
        {
            _replies.Start();
        }
    }

    private void OnReplyRefreshTick(object? sender, EventArgs e)
    {
        _replies.Stop();
        if (!_closed && _attached && IsVisible && !MobileHost.IsBackgrounded)
        {
            _viewModel.RefreshQuickReplies();
        }
    }

    private void StartTerminalIfOpen()
    {
        if (_closed || _started) return;
        _started = true;
        _startedAtUtc = DateTime.UtcNow;
        Terminal.Start(_viewModel.Spec, _viewModel.Factory);
        if (Terminal.ReadVisibleTailText(4).Trim().Length > 0)
        {
            _viewModel.MarkTerminalReady();
            return;
        }
        StartReadyPoll();
    }

    private void StartReadyPoll()
    {
        StopReadyPoll();
        _readyPoll = new DispatcherTimer { Interval = ReadyPollInterval };
        _readyPoll.Tick += OnReadyPollTick;
        _readyPoll.Start();
    }

    private void OnReadyPollTick(object? sender, EventArgs e)
    {
        if (_closed)
        {
            StopReadyPoll();
            return;
        }
        if (Terminal.ReadVisibleTailText(4).Trim().Length > 0)
        {
            StopReadyPoll();
            _viewModel.MarkTerminalReady();
            return;
        }
        if (DateTime.UtcNow - _startedAtUtc >= ReadyMaxWait)
        {
            StopReadyPoll();
            if (!Terminal.IsRunning || _viewModel.Session.Project.Host.Link == HostLink.Offline)
            {
                _viewModel.ReportLoadTimeout();
            }
            else
            {
                _viewModel.MarkTerminalReady();
            }
        }
    }

    private void StopReadyPoll()
    {
        if (_readyPoll is null) return;
        _readyPoll.Stop();
        _readyPoll.Tick -= OnReadyPollTick;
        _readyPoll = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        ScheduleReplyRefresh();
    }

    // A page that another one covers is taken out of the tree: nothing to read until it is back.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _replies.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty || !_attached) return;
        if (IsVisible && !MobileHost.IsBackgrounded) ScheduleReplyRefresh();
        else _replies.Stop();
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(_replies.Stop);

    private void OnForegrounded() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || MobileHost.IsBackgrounded) return;
        _viewModel.RefreshQuickReplies();
    });

    private void OnTextTyped(object? sender, TextInputEventArgs e)
    {
        if (!_viewModel.IsDirect || e.Text is not { Length: > 0 } text) return;
        if (!IsTargetInsideTerminal(e.Source)) return;
        if (_viewModel.TryTakeTyped(text)) e.Handled = true;
    }

    private bool IsTargetInsideTerminal(object? source)
    {
        if (!IsDescendantOrSelf(source as Visual, Terminal)) return false;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is Visual focusedVisual && !IsDescendantOrSelf(focusedVisual, Terminal))
        {
            return false;
        }
        return true;
    }

    private static bool IsDescendantOrSelf(Visual? candidate, Visual ancestor)
    {
        for (var current = candidate; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_viewModel.IsComposing) return;
        if (e.Key is Key.Enter or Key.Return && e.KeyModifiers == KeyModifiers.None)
        {
            _viewModel.SendCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnSelectTextCopyAllClick(object? sender, RoutedEventArgs e)
    {
        var text = SelectTextField.Text;
        SelectTextSheet.IsOpen = false;
        if (string.IsNullOrEmpty(text)) return;
        var ok = await WriteClipboardTextAsync(text);
        if (_closed) return;
        _viewModel.Actions.ShowNotice(MobileLangResources.Get(ok
            ? MobileLangResourceKind.DiagnosticsCopiedShort
            : MobileLangResourceKind.DiagnosticsCopyUnavailable));
    }

    private void OnTerminalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch) return;
        if (_touchScrollPointerId is not null)
        {
            ResetTouchScroll();
            return;
        }
        var point = e.GetPosition(Terminal);
        _touchScrollPointerId = e.Pointer.Id;
        _touchScrollStart = point;
        _touchScrollLastY = point.Y;
        _touchScrollRemainder = 0;
        _touchScrolling = false;
    }

    private void OnTerminalPointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || _touchScrollPointerId != e.Pointer.Id) return;
        var point = e.GetPosition(Terminal);
        if (!_touchScrolling)
        {
            var dx = point.X - _touchScrollStart.X;
            var dy = point.Y - _touchScrollStart.Y;
            if (Math.Abs(dy) < TouchScrollSlop || Math.Abs(dy) <= Math.Abs(dx)) return;
            _touchScrolling = true;
            _touchScrollLastY = point.Y;
            _touchScrollRemainder = 0;
        }

        var lineHeight = Math.Max(14.0, _viewModel.FontSize * 1.35);
        var deltaY = point.Y - _touchScrollLastY;
        _touchScrollLastY = point.Y;
        _touchScrollRemainder += deltaY;
        var wholeLines = (int)(_touchScrollRemainder / lineHeight);
        if (wholeLines != 0)
        {
            _touchScrollRemainder -= wholeLines * lineHeight;
            // Swiping finger down (deltaY > 0) pulls earlier scrollback lines into view (negative lineDelta).
            ScrollTerminalByLines(-wholeLines);
        }
        e.Handled = true;
    }

    private void OnTerminalPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_touchScrollPointerId != e.Pointer.Id) return;
        if (_touchScrolling) e.Handled = true;
        ResetTouchScroll();
    }

    private void OnTerminalPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_touchScrollPointerId == e.Pointer.Id) ResetTouchScroll();
    }

    private void ResetTouchScroll()
    {
        _touchScrollPointerId = null;
        _touchScrolling = false;
        _touchScrollRemainder = 0;
    }
}
