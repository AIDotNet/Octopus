using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// A conversation with an agent. The timeline follows its end until the person scrolls up; its lower margin follows the
/// height of the composer that floats above it.
/// </summary>
public partial class ConversationPage
{
    private const double MinBottomClearance = 136;
    private const double DockMargin = 8;
    private const double DockWhitespace = 32;
    // The ref points to the inner editor, not the surrounding field with its 6px top and bottom padding.
    private const double PromptMultilineHeight = 68 - (2 * 6);
    private const double TargetRise = 72;
    internal const double CenterDeadZoneHalfWidth = 44;

    private static double s_lastMeasuredDockHeight;

    private readonly Ref<Element> _timelineScroll = new();
    private readonly Ref<Element> _timeline = new();
    private readonly Ref<Element> _dock = new();
    private readonly Ref<Element> _prompt = new();
    private readonly Ref<Element> _expandedPrompt = new();
    private readonly PinnedScroll _pin = new();
    private readonly HoldArea _hold;

    private UIRoot? _root;
    private double _measuredDockHeight = s_lastMeasuredDockHeight;
    private double _bottomClearance = ComputeBottomClearance(s_lastMeasuredDockHeight, externalBottomInset: 0);
    private double _externalBottomInset;
    private bool _isCovered;
    private Point _holdOrigin;
    private long? _holdPointer;
    private Ref<Element>? _suggestionEditor;
    private Element? _anchorEntry;
    private double _anchorEntryTop;
    private int _anchorEntryCount;
    private bool _updatingCaretFromInput;

    private bool _isOptionSheetOpen;
    private string _optionSheetTitle = "";
    private IReadOnlyList<SheetRow> _optionRows = [];
    private bool _isSelectTextOpen;
    private string _selectText = "";
    private (int Start, int End) _selectedRange;

    public ConversationPage()
    {
        _hold = new HoldArea(OnTimelineHeld, TimeSpan.FromMilliseconds(650), ignoreControls: true, edgeGuard: 16);
        _pin.Changed += Refresh;
        _pin.Scrolled += OnTimelineScrolled;
    }

    private sealed record SheetRow(string Label, bool IsChecked, Action Run);

    /// <summary>
    /// Inside Bot Home: no header and safe area of its own, and room at the top for the floating name of the Bot.
    /// </summary>
    public bool IsEmbedded { get; set; }

    internal bool IsOptionSheetOpen => _isOptionSheetOpen;
    internal bool IsSelectTextSheetOpen => _isSelectTextOpen;
    internal IReadOnlyList<string> OptionSheetLabels => [.. _optionRows.Select(row => row.Label)];
    internal IReadOnlyList<string> OptionSheetCheckedLabels => [.. _optionRows.Where(row => row.IsChecked).Select(row => row.Label)];
    internal double TimelineBottomClearance => _bottomClearance;
    internal bool IsPinnedToBottom => _pin.IsPinned;
    internal bool IsCovered => _isCovered;
    internal bool IsClosed { get; private set; }
    internal int CoveredCount { get; private set; }
    internal int RevealedCount { get; private set; }

    internal static void ResetCachedDockHeightForTests() => s_lastMeasuredDockHeight = 0;

    protected override bool ShouldDeferRefresh => IsEmbedded && _isCovered;

    private static double ComputeBottomClearance(double dockHeight, double externalBottomInset)
    {
        var dockClearance = dockHeight > 0
            ? Math.Max(MinBottomClearance, Math.Ceiling(dockHeight) + DockMargin + DockWhitespace)
            : MinBottomClearance;
        return dockClearance + externalBottomInset;
    }

    private double TopClearance => IsEmbedded ? 84 : 10;

    private double TimelineBottomMargin => Vm.IsTaskListExpanded ? DockWhitespace : _bottomClearance;

    private string TimelineMargin =>
        FormattableString.Invariant($"margin: {TopClearance}px 14px {TimelineBottomMargin:0.#}px; gap: 12px;");

    private string BannerMargin => FormattableString.Invariant($"grid-column: 1; grid-row: 1; margin: {TopClearance}px 14px 0;");

    private string DockMarginStyle =>
        FormattableString.Invariant(
            $"grid-row: {(Vm.IsTaskListExpanded ? 2 : 1)}; align-self: end; margin: 0 10px {DockMargin + _externalBottomInset:0.#}px; gap: 6px;");

    protected override void OnOpened()
    {
        Vm.SetPickers(
            () => MobileHost.PickImage(Root?.Platform.Files),
            () => MobileHost.PickFile(Root?.Platform.Files));
        Vm.OptionPickerRequested += OnOptionPickerRequested;
        Vm.AttachPickerRequested += OnAttachPickerRequested;
        Vm.ComposerFocusRequested += OnComposerFocusRequested;
        Vm.ScrollToBottomRequested += ScrollToBottomOnEntry;
        Vm.LoadingEarlierVisible += OnLoadingEarlierVisible;
        ScrollToBottomOnEntry();
    }

    public override void OnCovered()
    {
        if (_isCovered) return;
        _isCovered = true;
        CoveredCount++;
        if (HasModel) Vm.OnCovered();
    }

    public override void OnRevealed()
    {
        if (!_isCovered) return;
        _isCovered = false;
        RevealedCount++;
        if (HasModel) Vm.OnRevealed();
        FlushDeferredRefresh();
    }

    protected override void Close()
    {
        IsClosed = true;
        Vm.OptionPickerRequested -= OnOptionPickerRequested;
        Vm.AttachPickerRequested -= OnAttachPickerRequested;
        Vm.ComposerFocusRequested -= OnComposerFocusRequested;
        Vm.ScrollToBottomRequested -= ScrollToBottomOnEntry;
        Vm.LoadingEarlierVisible -= OnLoadingEarlierVisible;
        _anchorEntry = null;
    }

    protected override void OnMount()
    {
        base.OnMount();
        _root = Root;
        _root?.LayoutCompleted += OnLayoutCompleted;
    }

    protected override void OnUnmount()
    {
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _root = null;
        _anchorEntry = null;
        _pin.Detach();
        _hold.Attach(null);
        base.OnUnmount();
    }

    /// <summary>Called after every build.</summary>
    private Action? Attach()
    {
        _pin.Attach(_timelineScroll.Current);
        _hold.Attach(_timelineScroll.Current);
        return null;
    }

    private void OnTimelinePressed(PointerEvent e)
    {
        _pin.OnPointerDownCapture(e);
        _hold.OnPointerDownCapture(e);
    }

    internal void ScrollToBottomOnEntry()
    {
        _anchorEntry = null;
        _pin.ToEnd();
    }

    private void OnTimelineScrolled()
    {
        _hold.Scrolled();
        if (_anchorEntry is not null && Vm.DisplayedEntries.Count == _anchorEntryCount) _anchorEntry = null;
    }

    private void OnLoadingEarlierVisible()
    {
        _pin.Release();
        CaptureEarlierAnchor();
    }

    private void CaptureEarlierAnchor()
    {
        _anchorEntry = null;
        if (_timelineScroll.Current is not { } scroller || _timeline.Current is not { Children.Count: > 0 } timeline) return;
        var viewportTop = scroller.BoundingRect.Top;
        var candidate = timeline.Children.FirstOrDefault(child => child.BoundingRect.Bottom > viewportTop) ?? timeline.Children[0];
        _anchorEntry = candidate;
        _anchorEntryTop = candidate.BoundingRect.Top - viewportTop;
        _anchorEntryCount = Vm.DisplayedEntries.Count;
    }

    /// <summary>The height of what covers the lower edge from outside (the dock of Bot Home).</summary>
    internal void SetExternalBottomInset(double inset)
    {
        var next = Math.Max(0, inset);
        var nextClearance = ComputeBottomClearance(_measuredDockHeight, next);
        if (Math.Abs(_externalBottomInset - next) < 0.5 && Math.Abs(_bottomClearance - nextClearance) < 0.5)
        {
            return;
        }
        _externalBottomInset = next;
        _bottomClearance = nextClearance;
        Refresh();
    }

    internal void PrefillPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        Vm.PromptText = prompt;
        OnComposerFocusRequested();
    }

    private void OnLayoutCompleted(UIRoot root)
    {
        if (_isCovered) return;
        if (_anchorEntry is { } anchor && Vm.DisplayedEntries.Count > _anchorEntryCount)
        {
            _anchorEntry = null;
            if (anchor.IsAttached && _timelineScroll.Current is { } scroller)
            {
                var shift = (anchor.BoundingRect.Top - scroller.BoundingRect.Top) - _anchorEntryTop;
                if (shift > 0.5) _pin.AdjustOffset(shift);
            }
        }

        var dockHeight = _dock.Current?.BoundingRect.Height ?? 0;
        if (dockHeight > 0 && !Vm.IsTaskListExpanded)
        {
            _measuredDockHeight = dockHeight;
            if (!Vm.IsQueueExpanded && !Vm.IsMentionStripOpen && !Vm.IsCommandStripOpen)
            {
                s_lastMeasuredDockHeight = dockHeight;
            }
        }
        var clearance = ComputeBottomClearance(_measuredDockHeight, _externalBottomInset);
        if (Math.Abs(_bottomClearance - clearance) > 0.5)
        {
            _bottomClearance = clearance;
            Refresh();
        }

        var promptHeight = _prompt.Current?.BoundingRect.Height ?? 0;
        var wrapped = !string.IsNullOrEmpty(Vm.PromptText) && promptHeight > PromptMultilineHeight;
        if (promptHeight > 0 && Vm.IsPromptWrappedMultiline != wrapped) Vm.IsPromptWrappedMultiline = wrapped;
    }

    // ---- the prompt: its caret decides what "@" and "/" complete, and completing moves it

    private Ref<Element> ActivePrompt => Vm.IsExpandedComposerOpen ? _expandedPrompt : _prompt;

    private void OnPromptCaret(Ref<Element> field, int caret)
    {
        if (!ReferenceEquals(field, ActivePrompt) || Vm.PromptCaretIndex == caret) return;
        // The field reports its caret at the end when its text is set from outside, before the wanted caret is set.
        if (field.Current is not InputElement { IsFocused: true } input || input.Value != Vm.PromptText) return;
        _updatingCaretFromInput = true;
        try
        {
            Vm.PromptCaretIndex = caret;
        }
        finally
        {
            _updatingCaretFromInput = false;
        }
    }

    protected override void OnModelChanged(object? sender, string? propertyName)
    {
        base.OnModelChanged(sender, propertyName);
        // Only push the caret back into the field for programmatic VM changes (mentions, slash commands, dictation);
        // echoing a user-driven selection change back into SetSelectionRange collapses Select All and word selections.
        if (propertyName == nameof(ConversationViewModel.PromptCaretIndex) && !_updatingCaretFromInput)
        {
            UiDispatcher.Post(SyncCaret);
        }
        else if (propertyName == nameof(ConversationViewModel.IsExpandedComposerOpen))
        {
            UiDispatcher.Post(() => FocusPrompt(Vm.IsExpandedComposerOpen));
        }
    }

    private void SyncCaret() => SyncCaret(retry: true);

    private void SyncCaret(bool retry)
    {
        if (ActivePrompt.Current is not InputElement input || input.IsComposing) return;
        if (input.Value != Vm.PromptText)
        {
            // The new text reaches the field with the next build.
            if (retry && IsMounted) UiTimer.RunOnce(() => SyncCaret(retry: false), TimeSpan.FromMilliseconds(32));
            return;
        }
        var caret = Math.Clamp(Vm.PromptCaretIndex, 0, input.Value.Length);
        if (input.SelectionStart != caret || input.SelectionEnd != caret) input.SetSelectionRange(caret, caret);
    }

    private void OnComposerFocusRequested() => UiDispatcher.Post(() => FocusPrompt(focus: true));

    private void FocusPrompt(bool focus)
    {
        if (!IsMounted) return;
        if (focus)
        {
            if (ActivePrompt.Current is null)
            {
                // The sheet with the field is built when it opens.
                UiTimer.RunOnce(() => MobileInput.Focus(ActivePrompt.Current), TimeSpan.FromMilliseconds(64));
            }
            else
            {
                MobileInput.Focus(ActivePrompt.Current);
            }
        }
        SyncCaret();
    }

    private void OnPromptKeyDown(KeyEvent e)
    {
        if (e.Key == "Tab" && e.Modifiers == KeyModifiers.None && Vm.TryAcceptPromptSuggestion())
        {
            e.PreventDefault();
            OnComposerFocusRequested();
            return;
        }
        // Enter is a new line; with Ctrl or Command a hardware keyboard sends.
        if (e.Key != "Enter" || (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 || !Vm.CanSend) return;
        e.PreventDefault();
        Vm.SendCommand.Execute(null);
    }

    private void OnPromptFocus(bool focused)
    {
        if (focused) Vm.CollapseTaskList();
    }

    /// <summary>A tap on a suggestion takes the focus: remembered here, given back after inserting.</summary>
    private void OnSuggestionPressed(PointerEvent e) =>
        _suggestionEditor = ActivePrompt.Current is { IsFocused: true } ? ActivePrompt : null;

    private void InsertThenFocus(System.Windows.Input.ICommand command, object? item)
    {
        Execute(command, item);
        var editor = _suggestionEditor;
        _suggestionEditor = null;
        if (editor is not null) OnComposerFocusRequested();
    }

    private IReadOnlyList<InputHighlightSpan>? MentionHighlights
    {
        get
        {
            if (Vm.MentionSpans.Count == 0) return null;
            var background = ArcThemeManager.Tokens.AccentSubtle;
            var foreground = ArcThemeManager.Tokens.Accent;
            return [.. Vm.MentionSpans.Select(span => new InputHighlightSpan(span.Start, span.Start + span.Length, background, foreground))];
        }
    }

    // ---- choices

    private void OnOptionPickerRequested(ConversationOptionKind kind, string title, IReadOnlyList<ConversationOption> options, string? current) =>
        ShowOptions(title, [.. options.Select(option => new SheetRow(
            option.Label,
            option.Id == current,
            () => Execute(Vm.SelectOptionCommand, new ConversationOptionChoice(kind, option.Id))))]);

    private void OnAttachPickerRequested()
    {
        List<SheetRow> rows = [];
        if (Vm.CanAttach && !Vm.IsUploading)
        {
            rows.Add(new SheetRow(L(MobileLangResourceKind.ConversationAttachImage), false, () => Execute(Vm.AttachImageCommand)));
            rows.Add(new SheetRow(L(MobileLangResourceKind.ConversationAttachFile), false, () => Execute(Vm.AttachFileCommand)));
        }
        if (Vm.Voice.IsSupported)
        {
            rows.Add(new SheetRow(L(MobileLangResourceKind.VoiceSwitchToVoice), false, () => Execute(Vm.Voice.ToggleVoiceModeCommand)));
        }
        if (rows.Count == 0) return;
        ShowOptions(L(Vm.Voice.IsSupported ? MobileLangResourceKind.ConversationPlusMenu : MobileLangResourceKind.ConversationAttach), rows);
    }

    private void SetOptionsOpen(bool open)
    {
        _isOptionSheetOpen = open;
        Refresh();
    }

    private void ShowOptions(string title, IReadOnlyList<SheetRow> rows)
    {
        _optionSheetTitle = title;
        _optionRows = rows;
        _isOptionSheetOpen = true;
        Refresh();
    }

    // ---- what holding a finger on a message offers

    private void OnTimelineHeld(string key)
    {
        if (ConversationCopyText.Find(Vm.DisplayedEntries, key) is { } text) ShowMessageActions(text);
    }

    internal void ShowMessageActions(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        MobileHost.Haptic(Voice.HapticKind.Light);
        ShowOptions(L(MobileLangResourceKind.ConversationMessageActions),
        [
            new SheetRow(L(MobileLangResourceKind.ConversationCopyMessage), false, () => Copy(text)),
            new SheetRow(L(MobileLangResourceKind.ConversationQuote), false, () => Vm.AddQuote(text)),
            new SheetRow(L(MobileLangResourceKind.ConversationSelectText), false, () => OpenSelectText(text)),
        ]);
    }

    private void OpenSelectText(string text)
    {
        _selectText = text;
        _selectedRange = default;
        _isSelectTextOpen = true;
        Refresh();
    }

    private void QuoteSelection()
    {
        var (start, end) = _selectedRange;
        var selected = end > start && end <= _selectText.Length ? _selectText[start..end] : "";
        Vm.AddQuote(string.IsNullOrWhiteSpace(selected) ? _selectText : selected);
        CloseSelectText();
    }

    private void CopySelectText()
    {
        if (_selectText.Length == 0) return;
        CloseSelectText();
        Copy(_selectText);
    }

    private void CloseSelectText() => SetSelectTextOpen(open: false);

    private void SetSelectTextOpen(bool open)
    {
        _isSelectTextOpen = open;
        Refresh();
    }

    private void Copy(string text) => CopyAsync(text).SafeFireAndForget("CLIPBOARD");

    private async Task CopyAsync(string text) => Toasts.Show(L(await this.CopyTextAsync(text)
        ? MobileLangResourceKind.DiagnosticsCopiedShort
        : MobileLangResourceKind.DiagnosticsCopyUnavailable));

    // ---- hold to talk: the bar has the pointer, where the finger goes decides what releasing does

    private void OnTalkPressed(PointerEvent e)
    {
        if (_holdPointer is not null || !e.IsPrimary || e.Button != PointerButtons.Left) return;
        _holdPointer = e.PointerId;
        _holdOrigin = e.Position;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        e.PreventDefault();
        Vm.Voice.Press();
    }

    private void OnTalkMoved(PointerEvent e)
    {
        if (_holdPointer != e.PointerId) return;
        var page = _timelineScroll.Current?.BoundingRect ?? default;
        Vm.Voice.Move(ZoneAt(new Point(e.Position.X - page.Left, e.Position.Y), new Point(_holdOrigin.X - page.Left, _holdOrigin.Y), page.Width));
    }

    private void OnTalkReleased(PointerEvent e)
    {
        if (_holdPointer != e.PointerId) return;
        _holdPointer = null;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        Vm.Voice.Release();
    }

    private void OnTalkCancelled(PointerEvent e)
    {
        if (_holdPointer != e.PointerId) return;
        _holdPointer = null;
        Vm.Voice.Abort();
    }

    /// <summary>
    /// Near the bar releasing fills the text in; further up the left half cancels and the right half sends, with a strip
    /// between them that still fills in.
    /// </summary>
    internal static VoiceZone ZoneAt(Point at, Point origin, double width)
    {
        if (origin.Y - at.Y < TargetRise || width <= 0) return VoiceZone.Fill;
        var center = width / 2;
        var deadHalf = Math.Min(CenterDeadZoneHalfWidth, width * 0.14);
        if (at.X <= center - deadHalf) return VoiceZone.Cancel;
        return at.X >= center + deadHalf ? VoiceZone.Send : VoiceZone.Fill;
    }
}
