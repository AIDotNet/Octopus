using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal.AwAUI;

namespace Octopus.Mobile.Terminals;

/// <summary>
/// One session's terminal: the control of the desktop, fed by the session on the host. While only looking it keeps the
/// host's size. Dragging a finger scrolls (or sends arrow keys on the alternate screen), holding it opens the text as a
/// sheet to copy from.
/// </summary>
public partial class TerminalPage : ITerminalSurface
{
    /// <summary>How often the screen is read for an agent's choices while it changes.</summary>
    private static readonly TimeSpan ReplyRefresh = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan ReadyMaxWait = TimeSpan.FromMilliseconds(1200);
    private const double TouchScrollSlop = 10;
    private const int MaxArrowKeys = 12;

    private readonly TerminalControl _terminal = new();
    private readonly Ref<Element> _surface = new();
    private readonly HoldArea _hold;
    private readonly UiTimer _replies;
    private readonly UiTimer _readyPoll;
    private readonly PageRefresh _shown;
    private long _startedAt;
    private bool _started;
    private bool _closed;

    private long? _touch;
    private Point _touchStart;
    private double _touchY;
    private double _touchRest;
    private bool _touchScrolls;

    private double _externalBottomInset;
    private bool _isSelectTextOpen;
    private string _selectText = "";

    public TerminalPage()
    {
        _terminal.Key = "terminal-control";
        _hold = new HoldArea(_ => OnHeld(), TimeSpan.FromMilliseconds(650), edgeGuard: 16);
        _replies = new UiTimer(ReplyRefresh, OnReplyRefresh);
        _readyPoll = new UiTimer(ReadyPollInterval, OnReadyPoll);
        // Nothing to repeat: it says whether the page is seen, and notices when it is again.
        _shown = new PageRefresh(TimeSpan.FromDays(1), () => { });
    }

    /// <summary>Room for what floats above the terminal inside Bot Home, where it has no header and safe area of its own.</summary>
    public double? EmbeddedTop { get; set; }

    private bool IsEmbedded => EmbeddedTop is not null;

    private string EmbeddedPadding => EmbeddedTop is { } top
        ? FormattableString.Invariant($"box-sizing: border-box; padding: {top:0.#}px 0 {_externalBottomInset:0.#}px;")
        : "";

    internal TerminalControl Terminal => _terminal;

    internal bool IsSelectTextSheetOpen => _isSelectTextOpen;

    /// <summary>The height of what covers the lower edge from outside (the dock of Bot Home).</summary>
    internal void SetExternalBottomInset(double inset)
    {
        if (Math.Abs(_externalBottomInset - inset) < 0.5) return;
        _externalBottomInset = inset;
        Refresh();
    }

    protected override void OnOpened()
    {
        _terminal.IsMirror = Vm.IsMirror;
        _terminal.ConfirmMultilinePaste = MobilePreferences.Current.TerminalPasteConfirm;
        _terminal.PasteConfirmer = (text, preview) => Vm.ConfirmDirectPasteAsync(text, preview);
        _terminal.TypedTextInterceptor = text => Vm.IsDirect && Vm.TryTakeTyped(text);
        _terminal.FrameUpdated += OnFrameUpdated;
        _terminal.StartFailed += OnStartFailed;
        _terminal.Exited += OnExited;
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        MobileHost.Foregrounded += OnForegrounded;
        _shown.Open();
        Vm.Attach(this);
        // After the first frame, so that the page slides in smoothly with its loading view.
        UiDispatcher.Post(() =>
        {
            if (!_closed && !_started) StartTerminal();
        });
    }

    protected override void OnUnmount()
    {
        _hold.Attach(null);
        base.OnUnmount();
    }

    /// <summary>The connection to the session ends; the program on the host keeps running.</summary>
    protected override void Close()
    {
        _closed = true;
        _shown.Close();
        MobileHost.Foregrounded -= OnForegrounded;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        _terminal.FrameUpdated -= OnFrameUpdated;
        _terminal.StartFailed -= OnStartFailed;
        _terminal.Exited -= OnExited;
        _terminal.PasteConfirmer = null;
        _terminal.TypedTextInterceptor = null;
        _replies.Dispose();
        _readyPoll.Dispose();
        if (_started) _terminal.CloseAsync().SafeFireAndForget("TERMINAL");
    }

    public override void OnCovered()
    {
        _shown.Cover();
        _replies.Stop();
    }

    public override void OnRevealed()
    {
        _shown.Reveal();
        ScheduleReplies();
    }

    // ---- what the view model asks of the terminal

    public void SendText(string text) => _terminal.SendText(text);

    public void SendKey(TerminalKey key, KeyMods mods) => _terminal.SendKey(key, mods);

    public string ReadScreenText() => _terminal.ReadScreenText();

    public string ReadTailText(int maxLines = 16) => _terminal.ReadVisibleTailText(maxLines);

    // What fits this phone, not what the terminal has: while only looking the two differ.
    public (int Columns, int Rows)? GridSize => _terminal.ViewGridSize ?? _terminal.GridSize;

    public void FocusTerminal()
    {
        if (Vm.IsDirect && Root?.FocusManager.FocusedElement is { CustomTextInputClient: not null } focused
            && _surface.Current?.IsInclusiveAncestorOf(focused) == true)
        {
            Root.Input.TextInputMethod?.Show();
            return;
        }

        _terminal.FocusTerminal();
    }

    public Task<PickedImage?> PickImageAsync() => MobileHost.PickImage(Root?.Platform.Files);

    public Task<string?> ReadClipboardTextAsync() => this.ReadClipboardAsync();

    public Task<bool> WriteClipboardTextAsync(string text) => this.CopyTextAsync(text);

    public void Reconnect()
    {
        if (!_closed) StartTerminal();
    }

    public void OpenSelectText()
    {
        if (_closed) return;
        var text = _terminal.ReadVisibleTailText(80);
        _selectText = string.IsNullOrWhiteSpace(text) ? _terminal.ReadScreenText() : text;
        SetSelectTextOpen(open: true);
    }

    // ---- starting, and noticing that something is on the screen

    private bool HasOutput => _terminal.ReadVisibleTailText(4).Trim().Length > 0;

    private void StartTerminal()
    {
        _readyPoll.Stop();
        _started = true;
        _startedAt = Environment.TickCount64;
        _terminal.Start(Vm.Spec, Vm.Factory);
        if (HasOutput) Vm.MarkTerminalReady();
        else _readyPoll.Start();
    }

    private void OnReadyPoll()
    {
        if (HasOutput)
        {
            _readyPoll.Stop();
            Vm.MarkTerminalReady();
            return;
        }
        if (Environment.TickCount64 - _startedAt < ReadyMaxWait.TotalMilliseconds) return;
        _readyPoll.Stop();
        if (!_terminal.IsRunning || Vm.Session.Project.Host.Link == HostLink.Offline) Vm.ReportLoadTimeout();
        else Vm.MarkTerminalReady();
    }

    private void OnFrameUpdated(object? sender, EventArgs e) => UiDispatcher.Run(() =>
    {
        if (_closed) return;
        if ((Vm.IsInitialLoading || Vm.HasConnectionBanner) && Vm.Session.Project.Host.Link != HostLink.Offline)
        {
            _readyPoll.Stop();
            Vm.MarkTerminalReady();
        }
        ScheduleReplies();
    });

    private void OnStartFailed(object? sender, Exception error) => ReportIssue(error.Message);

    private void OnExited(object? sender, int? exitCode)
    {
        var offline = L(MobileLangResourceKind.LinkOffline);
        ReportIssue(exitCode is { } code ? $"{offline} ({code})" : offline);
    }

    private void ReportIssue(string message) => UiDispatcher.Post(() =>
    {
        if (_closed) return;
        _readyPoll.Stop();
        Vm.ReportConnectionIssue(message);
    });

    private void OnPreferencesChanged() => UiDispatcher.Post(() =>
    {
        if (!_closed) _terminal.ConfirmMultilinePaste = MobilePreferences.Current.TerminalPasteConfirm;
    });

    // ---- the choices of an agent's question, read off the screen

    private void ScheduleReplies()
    {
        if (!_closed && _shown.IsShown) _replies.Start();
    }

    private void OnReplyRefresh()
    {
        _replies.Stop();
        if (_shown.IsShown) Vm.RefreshQuickReplies();
    }

    private void OnForegrounded() => UiDispatcher.Post(() =>
    {
        if (!_closed && _shown.IsShown) Vm.RefreshQuickReplies();
    });

    // ---- a finger on the terminal

    private Action? AttachHold()
    {
        _hold.Attach(_surface.Current);
        return null;
    }

    private void OnHeld()
    {
        if (!_touchScrolls) OpenSelectText();
    }

    private void OnTerminalPressed(PointerEvent e)
    {
        _hold.OnPointerDownCapture(e);
        if (e.PointerType != PointerType.Touch) return;
        if (_touch is not null)
        {
            // A second finger: not a scroll.
            ResetTouch();
            return;
        }
        _touch = e.PointerId;
        _touchStart = e.Position;
        _touchY = e.Position.Y;
        _touchRest = 0;
        _touchScrolls = false;
    }

    private void OnTerminalMoved(PointerEvent e)
    {
        if (_touch != e.PointerId) return;
        if (!_touchScrolls)
        {
            var dx = e.Position.X - _touchStart.X;
            var dy = e.Position.Y - _touchStart.Y;
            if (Math.Abs(dy) < TouchScrollSlop || Math.Abs(dy) <= Math.Abs(dx)) return;
            _touchScrolls = true;
            _touchY = e.Position.Y;
            _touchRest = 0;
        }

        var lineHeight = Math.Max(14.0, Vm.FontSize * 1.35);
        _touchRest += e.Position.Y - _touchY;
        _touchY = e.Position.Y;
        var lines = (int)(_touchRest / lineHeight);
        if (lines != 0)
        {
            _touchRest -= lines * lineHeight;
            // The finger going down pulls earlier lines into view.
            ScrollTerminalByLines(-lines);
        }
        e.StopPropagation();
        e.PreventDefault();
    }

    private void OnTerminalReleased(PointerEvent e)
    {
        if (_touch != e.PointerId) return;
        if (_touchScrolls)
        {
            e.PreventDefault();
        }
        else if (Vm.IsDirect && !_isSelectTextOpen && Math.Abs(e.Position.X - _touchStart.X) < TouchScrollSlop
            && Math.Abs(e.Position.Y - _touchStart.Y) < TouchScrollSlop)
        {
            FocusTerminal();
        }
        ResetTouch();
    }

    private void ResetTouch()
    {
        _touch = null;
        _touchScrolls = false;
        _touchRest = 0;
    }

    /// <summary>Through the scrollback, or with arrow keys where the program scrolls by itself (negative: back).</summary>
    internal bool ScrollTerminalByLines(int lines)
    {
        if (lines == 0 || _closed) return false;
        if (_terminal.ScrollByLines(lines)) return true;
        var key = lines < 0 ? TerminalKey.ArrowUp : TerminalKey.ArrowDown;
        for (var i = 0; i < Math.Min(Math.Abs(lines), MaxArrowKeys); i++) _terminal.SendKey(key, KeyMods.None);
        return true;
    }

    // ---- the text to copy from

    private void SetSelectTextOpen(bool open)
    {
        _isSelectTextOpen = open;
        Refresh();
    }

    private async Task CopySelectTextAsync()
    {
        SetSelectTextOpen(open: false);
        if (_selectText.Length == 0) return;
        var copied = await this.CopyTextAsync(_selectText);
        if (_closed) return;
        Vm.Actions.ShowNotice(L(copied ? MobileLangResourceKind.DiagnosticsCopiedShort : MobileLangResourceKind.DiagnosticsCopyUnavailable));
    }
}
