using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using TKCode.Arc.Mobile;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Conversations;

/// <summary>One GUI conversation on a host (design/ui/移动端功能扩展方案.html, G-A).</summary>
public partial class ConversationPage : Page, IClosablePage
{
    private const double BottomPinTolerance = 36;
    private const double MinTimelineBottomClearance = 136;
    private const double TimelineBottomDockMargin = 8;
    private const double TimelineBottomExtraWhitespace = 32;
    private const double PromptMultilineHeightThreshold = 68;
    /// <summary>How far above the bar the finger must go to be over "cancel" or "send" (the targets sit about this high).</summary>
    private const double TargetRise = 72;
    /// <summary>Half-width of the neutral vertical corridor around the screen midline so straight upward drags stay in <see cref="VoiceZone.Fill"/>.</summary>
    internal const double CenterDeadZoneHalfWidth = 44;

    private readonly ConversationViewModel _viewModel;
    private readonly double _timelineTopClearance;
    private double _externalBottomInset;
    private readonly Control[] _overlayOrder;
    private readonly LongPress _timelineLongPress;
    private bool _pinnedToBottom = true;
    private bool _scrollQueued;
    private bool _pointerPressedInTimeline;
    private bool _adjustingScroll;
    private bool _syncingPromptCaret;
    private (string Id, double Y)? _loadEarlierAnchor;
    private double _loadEarlierExtentHeight;
    private double _loadEarlierOffsetY;
    private bool _pendingLoadEarlierAnchor;
    private Point _holdOrigin;
    private bool _holding;
    private Control? _suggestionTapEditor;

    public ConversationPage(ConversationViewModel viewModel, bool embeddedInBotHome = false)
    {
        _viewModel = viewModel;
        _timelineTopClearance = embeddedInBotHome ? 84 : 10;
        InitializeComponent();
        if (embeddedInBotHome)
        {
            Header = null;
            UsePlatformSafeArea = false;
            AvoidKeyboard = false;
            SafeArea = default;
            // Clear the floating centered Bot avatar header so messages & error banners never sit underneath it.
            ErrorBanner.Margin = new Thickness(14, _timelineTopClearance, 14, 0);
            TimelineContentStack.Margin = new Thickness(14, _timelineTopClearance, 14, 136);
        }
        // Detach hidden overlay sheets (preserving XAML NameScope for FindControl/tests) before DataContext
        // propagates so entering a conversation pays zero template/layout cost for closed sheets.
        // ComposerSettingsSheet and OptionSheet must stack above ExpandedComposerSheet so pickers opened
        // from inside the expanded multiline editor appear in front of it.
        _overlayOrder = [VoiceOverlay, SelectTextSheet, ExpandedComposerSheet, ComposerSettingsSheet, OptionSheet, ClearQueueConfirmDialog];
        OverlayStagingHost.Children.Clear();
        // Every Markdown image in the conversation (replies and tool images) shows as a thumbnail, decoded at that size;
        // tapping one opens StreamMark's viewer with the full picture.
        StreamMark.Avalonia.Extensions.MarkdownServices.SetImageMaxSize(this, new Size(ConversationImageSegment.ThumbnailMaxWidth, ConversationImageSegment.ThumbnailMaxHeight));
        DataContext = viewModel;
        viewModel.SetPickers(
            () => MobileHost.PickImage(Avalonia.Controls.TopLevel.GetTopLevel(this)),
            () => MobileHost.PickFile(Avalonia.Controls.TopLevel.GetTopLevel(this)));
        viewModel.OptionPickerRequested += OnOptionPickerRequested;
        viewModel.AttachPickerRequested += OnAttachPickerRequested;
        viewModel.ComposerFocusRequested += OnComposerFocusRequested;
        viewModel.TimelineChanged += OnTimelineChanged;
        viewModel.ScrollToBottomRequested += ScrollToBottomOnEntry;
        viewModel.LoadingEarlierVisible += OnLoadingEarlierVisible;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Voice.PropertyChanged += OnVoicePropertyChanged;
        SyncLazyOverlays();
        ScrollToBottomButton.Click += OnScrollToBottomClick;
        SelectTextCopyAllButton.Click += OnSelectTextCopyAllClick;
        SelectTextQuoteButton.Click += OnSelectTextQuoteClick;
        TimelineScroll.ScrollChanged += OnTimelineScrollChanged;
        TimelineScroll.AddHandler(PointerPressedEvent, OnTimelinePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineScroll.AddHandler(PointerReleasedEvent, OnTimelinePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineScroll.AddHandler(PointerCaptureLostEvent, OnTimelinePointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        _timelineLongPress = new LongPress(
            TimelineScroll,
            OnTimelineLongPress,
            delay: TimeSpan.FromMilliseconds(650),
            ignoreInteractiveControls: true,
            edgeGuard: 16,
            scrollViewer: TimelineScroll);
        PromptField.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        PromptField.GotFocus += OnPromptGotFocus;
        PromptField.SizeChanged += OnPromptFieldSizeChanged;
        PromptField.PropertyChanged += OnPromptFieldPropertyChanged;
        ExpandedPromptField.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        ExpandedPromptField.PropertyChanged += OnPromptFieldPropertyChanged;
        CommandStrip.AddHandler(PointerPressedEvent, OnSuggestionStripPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        ExpandedCommandStrip.AddHandler(PointerPressedEvent, OnSuggestionStripPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        MentionPanel.AddHandler(PointerPressedEvent, OnSuggestionStripPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        ExpandedMentionPanel.AddHandler(PointerPressedEvent, OnSuggestionStripPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        BottomDockContent.SizeChanged += OnBottomDockSizeChanged;
        HoldToTalkBar.PointerPressed += OnHoldPressed;
        HoldToTalkBar.PointerMoved += OnHoldMoved;
        HoldToTalkBar.PointerReleased += OnHoldReleased;
        HoldToTalkBar.PointerCaptureLost += OnHoldCaptureLost;
        if (viewModel.IsLoaded) ScrollToBottomOnEntry();
    }

    internal ConversationViewModel ViewModel => _viewModel;

    private void OnComposerFocusRequested()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var field = ActivePromptField;
            field.Focus();
            SyncActivePromptCaretFromViewModel();
        }, DispatcherPriority.Input);
    }

    /// <summary>True while the model/mode/effort picker sheet is open, for tests.</summary>
    public bool IsOptionSheetOpen => OptionSheet.IsOpen;

    /// <summary>True while the unified model &amp; Codex effort slider sheet is open, for tests.</summary>
    public bool IsComposerSettingsOpen => ComposerSettingsSheet.IsOpen;

    /// <summary>True while the free text selection sheet is open, for tests.</summary>
    public bool IsSelectTextSheetOpen => SelectTextSheet.IsOpen;

    /// <summary>True while the WeChat-style expanded multiline composer sheet is open, for tests.</summary>
    public bool IsExpandedComposerOpen => ExpandedComposerSheet.IsOpen;

    /// <summary>Current bottom margin applied to the timeline content stack to clear the floating bottom dock, for tests.</summary>
    internal double TimelineBottomClearance => TimelineContentStack.Margin.Bottom;

    /// <summary>The option labels last shown in the picker sheet, for tests.</summary>
    public IReadOnlyList<string> OptionSheetLabels => [.. OptionSheet.Actions.Select(action => action.Content?.ToString() ?? "")];

    /// <summary>The option labels currently marked checked in the picker sheet, for tests.</summary>
    public IReadOnlyList<string> OptionSheetCheckedLabels =>
        [.. OptionSheet.Actions.Where(action => action.IsChecked).Select(action => action.Content?.ToString() ?? "")];

    public void OnClosed()
    {
        _timelineLongPress.Dispose();
        _viewModel.OptionPickerRequested -= OnOptionPickerRequested;
        _viewModel.AttachPickerRequested -= OnAttachPickerRequested;
        _viewModel.ComposerFocusRequested -= OnComposerFocusRequested;
        _viewModel.TimelineChanged -= OnTimelineChanged;
        _viewModel.ScrollToBottomRequested -= ScrollToBottomOnEntry;
        _viewModel.LoadingEarlierVisible -= OnLoadingEarlierVisible;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Voice.PropertyChanged -= OnVoicePropertyChanged;
        ScrollToBottomButton.Click -= OnScrollToBottomClick;
        SelectTextCopyAllButton.Click -= OnSelectTextCopyAllClick;
        SelectTextQuoteButton.Click -= OnSelectTextQuoteClick;
        TimelineScroll.ScrollChanged -= OnTimelineScrollChanged;
        TimelineScroll.LayoutUpdated -= OnLoadEarlierLayoutUpdated;
        TimelineScroll.RemoveHandler(PointerPressedEvent, OnTimelinePointerPressed);
        TimelineScroll.RemoveHandler(PointerReleasedEvent, OnTimelinePointerReleased);
        TimelineScroll.RemoveHandler(PointerCaptureLostEvent, OnTimelinePointerCaptureLost);
        PromptField.RemoveHandler(KeyDownEvent, OnPromptKeyDown);
        PromptField.GotFocus -= OnPromptGotFocus;
        PromptField.SizeChanged -= OnPromptFieldSizeChanged;
        PromptField.PropertyChanged -= OnPromptFieldPropertyChanged;
        ExpandedPromptField.RemoveHandler(KeyDownEvent, OnPromptKeyDown);
        ExpandedPromptField.PropertyChanged -= OnPromptFieldPropertyChanged;
        CommandStrip.RemoveHandler(PointerPressedEvent, OnSuggestionStripPointerPressed);
        ExpandedCommandStrip.RemoveHandler(PointerPressedEvent, OnSuggestionStripPointerPressed);
        MentionPanel.RemoveHandler(PointerPressedEvent, OnSuggestionStripPointerPressed);
        ExpandedMentionPanel.RemoveHandler(PointerPressedEvent, OnSuggestionStripPointerPressed);
        BottomDockContent.SizeChanged -= OnBottomDockSizeChanged;
        HoldToTalkBar.PointerPressed -= OnHoldPressed;
        HoldToTalkBar.PointerMoved -= OnHoldMoved;
        HoldToTalkBar.PointerReleased -= OnHoldReleased;
        HoldToTalkBar.PointerCaptureLost -= OnHoldCaptureLost;
        _viewModel.Dispose();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimelineBottomClearance();
        ScrollToBottomOnEntry();
    }

    /// <summary>Pins and scrolls the conversation timeline to the bottom whenever the user enters this page.</summary>
    internal void ScrollToBottomOnEntry()
    {
        _pinnedToBottom = true;
        UpdateScrollToBottomVisibility();
        UpdateTimelineBottomClearance();
        PostScrollToBottom();
    }

    /// <summary>Lifts the floating composer above an external host bottom dock (e.g. BotHomePage's 5-tab glass dock).</summary>
    internal void SetExternalBottomInset(double inset)
    {
        var clamped = Math.Max(0, inset);
        if (Math.Abs(_externalBottomInset - clamped) < 0.5) return;
        _externalBottomInset = clamped;
        BottomDockWrapper.Margin = new Thickness(10, 0, 10, 8 + clamped);
        UpdateTimelineBottomClearance();
    }

    /// <summary>Prefills the prompt box (e.g. from a Bot task template) and focuses it.</summary>
    internal void PrefillPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        _viewModel.PromptText = prompt;
        OnComposerFocusRequested();
    }

    private void OnBottomDockSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateTimelineBottomClearance();

    private void UpdateTimelineBottomClearance()
    {
        var dockHeight = BottomDockContent.Bounds.Height;
        var baseClearance = dockHeight > 0
            ? Math.Max(MinTimelineBottomClearance, Math.Ceiling(dockHeight) + TimelineBottomDockMargin + TimelineBottomExtraWhitespace)
            : MinTimelineBottomClearance;
        var clearance = baseClearance + _externalBottomInset;
        if (Math.Abs(TimelineContentStack.Margin.Bottom - clearance) > 0.5)
        {
            TimelineContentStack.Margin = new Thickness(14, _timelineTopClearance, 14, clearance);
            if (_pinnedToBottom && !_pointerPressedInTimeline) PostScrollToBottom();
        }
    }

    private void OnPromptFieldSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var wrapped = !string.IsNullOrEmpty(_viewModel.PromptText) && e.NewSize.Height > PromptMultilineHeightThreshold;
        if (_viewModel.IsPromptWrappedMultiline != wrapped) _viewModel.IsPromptWrappedMultiline = wrapped;
    }

    private void SyncLazyOverlays()
    {
        if (_viewModel.Voice.IsRecording) LazyOverlay.EnsureMounted(ActiveOverlayHost, VoiceOverlay, _overlayOrder);
        if (_viewModel.IsComposerSettingsOpen) MountComposerSettingsSheet();
        if (_viewModel.IsExpandedComposerOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, ExpandedComposerSheet, _overlayOrder);
        if (_viewModel.IsClearQueueConfirmOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, ClearQueueConfirmDialog, _overlayOrder);
    }

    private void MountComposerSettingsSheet() =>
        LazyOverlay.EnsureMounted(ActiveOverlayHost, ComposerSettingsSheet, _overlayOrder);

    private void OnVoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VoiceComposerViewModel.IsRecording) && _viewModel.Voice.IsRecording)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, VoiceOverlay, _overlayOrder);
        }
    }

    private TextArea ActivePromptField => _viewModel.IsExpandedComposerOpen ? ExpandedPromptField : PromptField;

    private void OnPromptFieldPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_syncingPromptCaret || e.Property != TextBox.CaretIndexProperty) return;
        if (!ReferenceEquals(sender, ActivePromptField)) return;
        if (e.NewValue is int caret && _viewModel.PromptCaretIndex != caret)
        {
            _syncingPromptCaret = true;
            try { _viewModel.PromptCaretIndex = caret; }
            finally { _syncingPromptCaret = false; }
        }
    }

    private void SyncActivePromptCaretFromViewModel()
    {
        if (_syncingPromptCaret) return;
        var editor = ActivePromptField;
        var length = editor.Text?.Length ?? 0;
        var target = Math.Clamp(_viewModel.PromptCaretIndex, 0, length);
        if (editor.CaretIndex == target) return;
        _syncingPromptCaret = true;
        try { editor.CaretIndex = target; }
        finally { _syncingPromptCaret = false; }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationViewModel.IsClearQueueConfirmOpen) && _viewModel.IsClearQueueConfirmOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, ClearQueueConfirmDialog, _overlayOrder);
            return;
        }
        if (e.PropertyName == nameof(ConversationViewModel.IsComposerSettingsOpen) && _viewModel.IsComposerSettingsOpen)
        {
            MountComposerSettingsSheet();
            return;
        }
        if (e.PropertyName == nameof(ConversationViewModel.PromptCaretIndex))
        {
            SyncActivePromptCaretFromViewModel();
            return;
        }
        if (e.PropertyName != nameof(ConversationViewModel.IsExpandedComposerOpen)) return;

        if (!_viewModel.IsExpandedComposerOpen)
        {
            var expandedText = ExpandedPromptField.Text ?? _viewModel.PromptText;
            if (!string.Equals(_viewModel.PromptText, expandedText, StringComparison.Ordinal))
            {
                _viewModel.PromptText = expandedText;
            }
            if (ExpandedPromptField.IsFocused)
            {
                _syncingPromptCaret = true;
                try { _viewModel.PromptCaretIndex = Math.Clamp(ExpandedPromptField.CaretIndex, 0, expandedText.Length); }
                finally { _syncingPromptCaret = false; }
            }
            SyncActivePromptCaretFromViewModel();
            return;
        }

        // Flush any uncommitted text and caret from the inline composer before mounting and focusing the expanded sheet.
        var currentText = PromptField.Text ?? _viewModel.PromptText;
        if (!string.Equals(_viewModel.PromptText, currentText, StringComparison.Ordinal))
        {
            _viewModel.PromptText = currentText;
        }
        if (PromptField.IsFocused)
        {
            _syncingPromptCaret = true;
            try { _viewModel.PromptCaretIndex = Math.Clamp(PromptField.CaretIndex, 0, currentText.Length); }
            finally { _syncingPromptCaret = false; }
        }
        LazyOverlay.EnsureMounted(ActiveOverlayHost, ExpandedComposerSheet, _overlayOrder);
        if (!string.Equals(ExpandedPromptField.Text, _viewModel.PromptText, StringComparison.Ordinal))
        {
            ExpandedPromptField.Text = _viewModel.PromptText;
        }
        SyncActivePromptCaretFromViewModel();

        Dispatcher.UIThread.Post(() =>
        {
            if (!_viewModel.IsExpandedComposerOpen) return;
            ExpandedPromptField.Focus();
            SyncActivePromptCaretFromViewModel();
        }, DispatcherPriority.Loaded);
    }

    private void OnSuggestionStripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var editor = ReferenceEquals(sender, ExpandedCommandStrip) || ReferenceEquals(sender, ExpandedMentionPanel)
            ? ExpandedPromptField
            : PromptField;
        _suggestionTapEditor = editor.IsFocused ? editor : null;
    }

    private void OnSlashCommandChipClick(object? sender, RoutedEventArgs e) => RestoreSuggestionChipFocus();

    private void OnMentionChipClick(object? sender, RoutedEventArgs e) => RestoreSuggestionChipFocus();

    private void RestoreSuggestionChipFocus()
    {
        var editor = _suggestionTapEditor;
        _suggestionTapEditor = null;
        if (editor is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(editor, ExpandedPromptField))
            {
                if (_viewModel.IsExpandedComposerOpen && ExpandedComposerSheet.IsOpen) editor.Focus();
            }
            else if (!_viewModel.IsExpandedComposerOpen)
            {
                editor.Focus();
            }
            SyncActivePromptCaretFromViewModel();
        }, DispatcherPriority.Input);
    }

    private void OnScrollToBottomClick(object? sender, RoutedEventArgs e) => ScrollToBottomOnEntry();

    private void UpdateScrollToBottomVisibility() => ScrollToBottomButton.IsVisible = !_pinnedToBottom;

    // ActionSheets take their rows as controls, not from an ItemsSource.
    private void OnOptionPickerRequested(ConversationOptionKind kind, string title, IReadOnlyList<ConversationOption> options, string? current)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, OptionSheet, _overlayOrder);
        OptionSheet.Title = title;
        OptionSheet.Actions.Clear();
        foreach (var option in options)
        {
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = option.Label,
                IsChecked = option.Id == current,
                Command = _viewModel.SelectOptionCommand,
                CommandParameter = new ConversationOptionChoice(kind, option.Id),
            });
        }
        OptionSheet.IsOpen = true;
    }

    private void OnAttachPickerRequested()
    {
        OptionSheet.Title = MobileLangResources.Get(
            _viewModel.Voice.IsSupported
                ? MobileLangResourceKind.ConversationPlusMenu
                : MobileLangResourceKind.ConversationAttach);
        OptionSheet.Actions.Clear();
        if (_viewModel.CanAttach && !_viewModel.IsUploading)
        {
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = MobileLangResources.Get(MobileLangResourceKind.ConversationAttachImage),
                Command = _viewModel.AttachImageCommand,
            });
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = MobileLangResources.Get(MobileLangResourceKind.ConversationAttachFile),
                Command = _viewModel.AttachFileCommand,
            });
        }
        if (_viewModel.Voice.IsSupported)
        {
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToVoice),
                Command = _viewModel.Voice.ToggleVoiceModeCommand,
            });
        }
        if (OptionSheet.Actions.Count > 0)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, OptionSheet, _overlayOrder);
            OptionSheet.IsOpen = true;
        }
    }

    private void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e) => _pointerPressedInTimeline = true;

    private void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e) => _pointerPressedInTimeline = false;

    private void OnTimelinePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _pointerPressedInTimeline = false;

    private bool OnTimelineLongPress(StyledElement pressed)
    {
        var text = ExtractCopyableText(pressed);
        if (string.IsNullOrWhiteSpace(text)) return false;
        ShowMessageActionsPopup(text);
        return true;
    }

    internal void ShowMessageActionsPopup(string text)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, OptionSheet, _overlayOrder);
        MobileHost.Haptic(Voice.HapticKind.Light);
        OptionSheet.Title = MobileLangResources.Get(MobileLangResourceKind.ConversationMessageActions);
        OptionSheet.Actions.Clear();
        OptionSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationCopyMessage),
            Command = new RelayCommand(() => _ = CopyTextAsync(text)),
        });
        OptionSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationQuote),
            Command = new RelayCommand(() => QuoteIntoComposer(text)),
        });
        OptionSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationSelectText),
            Command = new RelayCommand(() => OpenSelectTextSheet(text)),
        });
        OptionSheet.IsOpen = true;
    }

    private void QuoteIntoComposer(string? text)
    {
        _viewModel.AddQuote(text);
        SelectTextSheet.IsOpen = false;
    }

    private void OpenSelectTextSheet(string text)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, SelectTextSheet, _overlayOrder);
        SelectTextField.Text = text;
        SelectTextSheet.IsOpen = true;
    }

    /// <summary>Quotes what is selected in the sheet, or the whole text when nothing is.</summary>
    private void OnSelectTextQuoteClick(object? sender, RoutedEventArgs e)
    {
        var selected = SelectTextField.SelectedText;
        QuoteIntoComposer(string.IsNullOrWhiteSpace(selected) ? SelectTextField.Text : selected);
    }

    private void OnSelectTextCopyAllClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(SelectTextField.Text)) return;
        SelectTextSheet.IsOpen = false;
        _ = CopyTextAsync(SelectTextField.Text);
    }

    internal string? ExtractCopyableText(StyledElement pressed)
    {
        for (var element = pressed; element is not null && !ReferenceEquals(element, TimelineScroll); element = element.Parent)
        {
            if (ExtractCopyableTextFromDataContext(element.DataContext) is { Length: > 0 } text)
            {
                return text;
            }
        }
        return null;
    }

    internal static string? ExtractCopyableTextFromDataContext(object? dataContext) => dataContext switch
    {
        ConversationMarkdownSegment segment when !string.IsNullOrWhiteSpace(segment.Text) => segment.Text,
        ConversationNoticeSegment notice when !string.IsNullOrWhiteSpace(notice.Text) => notice.Text,
        ConversationWorkStep step => ExtractWorkStepText(step),
        ConversationPermissionEntry permission => ExtractPermissionText(permission),
        ConversationQuestionEntry question => ExtractQuestionText(question),
        ConversationAgentSwitchEntry agentSwitch => agentSwitch.CopyableText,
        ConversationUserEntry user when !string.IsNullOrWhiteSpace(user.DisplayText) => user.DisplayText,
        ConversationAssistantEntry assistant => ExtractAssistantText(assistant),
        _ => null,
    };

    private static string? ExtractAssistantText(ConversationAssistantEntry assistant)
    {
        if (assistant.UsesInterleavedSegments)
        {
            var parts = assistant.Segments
                .OfType<ConversationMarkdownSegment>()
                .Select(s => s.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            if (parts.Count > 0) return string.Join("\n\n", parts);
        }
        if (!string.IsNullOrWhiteSpace(assistant.Text)) return assistant.Text;
        if (!string.IsNullOrWhiteSpace(assistant.ErrorText)) return assistant.ErrorText;
        return null;
    }

    private static string? ExtractWorkStepText(ConversationWorkStep step)
    {
        switch (step.StepKind)
        {
            case ConversationWorkStepKind.Thought:
                return !string.IsNullOrWhiteSpace(step.ThoughtText) ? step.ThoughtText : null;
            case ConversationWorkStepKind.Text:
                return !string.IsNullOrWhiteSpace(step.NoteText) ? step.NoteText : null;
            case ConversationWorkStepKind.Plan:
            {
                var lines = step.PlanItems
                    .Select(static item => item.Content)
                    .Where(static content => !string.IsNullOrWhiteSpace(content))
                    .ToList();
                return lines.Count > 0 ? string.Join("\n", lines) : null;
            }
            case ConversationWorkStepKind.Tool when step.Tool is { } tool:
            {
                List<string> parts = [];
                var hasCommand = !string.IsNullOrWhiteSpace(tool.Command);
                var diffText = tool.HasDiff ? string.Join("\n", tool.Diff.Select(static line => line.Text)) : null;
                var hasDiff = !string.IsNullOrWhiteSpace(diffText);
                var hasOutput = !string.IsNullOrWhiteSpace(tool.Output);
                if (hasCommand)
                {
                    parts.Add(hasDiff || hasOutput ? $"$ {tool.Command}" : tool.Command!);
                }
                if (hasDiff) parts.Add(diffText!);
                if (hasOutput) parts.Add(tool.Output!);
                if (parts.Count > 0) return string.Join("\n", parts);
                if (!string.IsNullOrWhiteSpace(tool.Path)) return tool.Path;
                if (!string.IsNullOrWhiteSpace(tool.Title)) return tool.Title;
                return null;
            }
            default:
                return null;
        }
    }

    private static string? ExtractPermissionText(ConversationPermissionEntry permission)
    {
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(permission.Title)) parts.Add(permission.Title);
        if (!string.IsNullOrWhiteSpace(permission.Detail)) parts.Add(permission.Detail);
        if (!string.IsNullOrWhiteSpace(permission.Warning)) parts.Add(permission.Warning);
        if (permission.IsResolved && !string.IsNullOrWhiteSpace(permission.ResolvedSummary)) parts.Add(permission.ResolvedSummary);
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static string? ExtractQuestionText(ConversationQuestionEntry question)
    {
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(question.Title)) parts.Add(question.Title);
        foreach (var field in question.Fields)
        {
            if (!string.IsNullOrWhiteSpace(field.Prompt)) parts.Add(field.Prompt);
            foreach (var choice in field.Choices)
            {
                if (string.IsNullOrWhiteSpace(choice.Label)) continue;
                parts.Add(string.IsNullOrWhiteSpace(choice.Detail) ? choice.Label : $"{choice.Label}: {choice.Detail}");
            }
            if (field.AllowFreeText && !string.IsNullOrWhiteSpace(field.FreeText)) parts.Add(field.FreeText.Trim());
        }
        if (question.IsResolved && !string.IsNullOrWhiteSpace(question.ResolvedSummary)) parts.Add(question.ResolvedSummary);
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private async Task CopyTextAsync(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
                CopyToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopiedShort));
                return;
            }
        }
        catch
        {
            // Clipboard may be unavailable on headless or restricted environments.
        }
        CopyToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopyUnavailable));
    }

    private void OnLoadingEarlierVisible()
    {
        _pinnedToBottom = false;
        UpdateScrollToBottomVisibility();
        _loadEarlierAnchor = null;
        _loadEarlierExtentHeight = TimelineScroll.Extent.Height;
        _loadEarlierOffsetY = TimelineScroll.Offset.Y;
        foreach (var row in Timeline.GetRealizedContainers())
        {
            if (row.DataContext is ConversationEntry entry &&
                row.TranslatePoint(default, TimelineScroll) is { } p &&
                p.Y + row.Bounds.Height > 0 && p.Y < TimelineScroll.Viewport.Height)
            {
                _loadEarlierAnchor = (entry.Id, p.Y);
                break;
            }
        }
        if (!_pendingLoadEarlierAnchor)
        {
            _pendingLoadEarlierAnchor = true;
            TimelineScroll.LayoutUpdated += OnLoadEarlierLayoutUpdated;
        }
    }

    private void OnLoadEarlierLayoutUpdated(object? sender, EventArgs e)
    {
        TimelineScroll.LayoutUpdated -= OnLoadEarlierLayoutUpdated;
        _pendingLoadEarlierAnchor = false;
        var anchor = _loadEarlierAnchor;
        _loadEarlierAnchor = null;
        _adjustingScroll = true;
        try
        {
            var maxOffset = Math.Max(0.0, TimelineScroll.Extent.Height - TimelineScroll.Viewport.Height);
            if (anchor is { } target
                && _viewModel.DisplayedEntries.FirstOrDefault(entry => entry.Id == target.Id) is { } item
                && Timeline.ContainerFromItem(item)?.TranslatePoint(default, TimelineScroll) is { } p)
            {
                var deltaY = p.Y - target.Y;
                if (Math.Abs(deltaY) > 0.5)
                {
                    var nextY = Math.Clamp(TimelineScroll.Offset.Y + deltaY, 0.0, maxOffset);
                    TimelineScroll.Offset = new Vector(TimelineScroll.Offset.X, nextY);
                    return;
                }
            }
            var extentDelta = TimelineScroll.Extent.Height - _loadEarlierExtentHeight;
            if (extentDelta > 0.5)
            {
                var nextY = Math.Clamp(_loadEarlierOffsetY + extentDelta, 0.0, maxOffset);
                TimelineScroll.Offset = new Vector(TimelineScroll.Offset.X, nextY);
            }
        }
        finally
        {
            _adjustingScroll = false;
        }
    }

    private void OnTimelineChanged()
    {
        if (_pinnedToBottom && !_pointerPressedInTimeline) PostScrollToBottom();
    }

    private void OnTimelineScrollChanged(object? sender, Avalonia.Controls.ScrollChangedEventArgs e)
    {
        if (_adjustingScroll || _pendingLoadEarlierAnchor) return;
        var extentY = TimelineScroll.Extent.Height;
        var viewportY = TimelineScroll.Viewport.Height;
        if (extentY <= viewportY + 1)
        {
            _pinnedToBottom = true;
            UpdateScrollToBottomVisibility();
            return;
        }

        var distanceFromBottom = extentY - viewportY - TimelineScroll.Offset.Y;
        // When Viewport grows (e.g. multi-line composer clears on send or keyboard hides) or Extent shrinks,
        // Avalonia's CoerceOffset can clamp Offset.Y down before the new Extent is applied.
        var maxLayoutClampDrop = Math.Max(0.0, e.ViewportDelta.Y) + Math.Max(0.0, -e.ExtentDelta.Y);

        if (e.OffsetDelta.Y < -(maxLayoutClampDrop + 1.0) && distanceFromBottom > 1.0)
        {
            _pinnedToBottom = false;
            UpdateScrollToBottomVisibility();
            return;
        }

        if (!_pinnedToBottom && e.OffsetDelta.Y > 0.5 && distanceFromBottom <= BottomPinTolerance)
        {
            _pinnedToBottom = true;
            UpdateScrollToBottomVisibility();
            return;
        }

        if (Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5)
        {
            if (_pinnedToBottom && !_pointerPressedInTimeline && distanceFromBottom > 0.5)
            {
                _adjustingScroll = true;
                try { TimelineScroll.ScrollToEnd(); }
                finally { _adjustingScroll = false; }
            }
            UpdateScrollToBottomVisibility();
            return;
        }

        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            _pinnedToBottom = distanceFromBottom <= BottomPinTolerance;
            UpdateScrollToBottomVisibility();
        }
    }

    private void PostScrollToBottom()
    {
        if (_scrollQueued || _pointerPressedInTimeline) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (!_pinnedToBottom || _pointerPressedInTimeline) return;
            _adjustingScroll = true;
            try { TimelineScroll.ScrollToEnd(); }
            finally { _adjustingScroll = false; }
        }, DispatcherPriority.Background);
    }

    // Hold to talk: the bar captures the finger, so it keeps getting moves while the overlay is drawn over everything.
    private void OnHoldPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_holding || !e.GetCurrentPoint(HoldToTalkBar).Properties.IsLeftButtonPressed) return;
        _holding = true;
        _holdOrigin = e.GetPosition(this);
        e.Pointer.Capture(HoldToTalkBar);
        e.Handled = true;
        _viewModel.Voice.Press();
    }

    private void OnHoldMoved(object? sender, PointerEventArgs e)
    {
        if (!_holding) return;
        var at = e.GetPosition(this);
        _viewModel.Voice.Move(ZoneAt(at, _holdOrigin, Bounds.Width));
    }

    private void OnHoldReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_holding) return;
        _holding = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        _viewModel.Voice.Release();
    }

    // The system took the finger away (a call, a gesture of the OS): nothing half-heard goes anywhere.
    private void OnHoldCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_holding) return;
        _holding = false;
        _viewModel.Voice.Abort();
    }

    /// <summary>Over the bar or inside the center dead-zone corridor: fill the field. Dragged up and clearly left/right: "cancel" or "send".</summary>
    internal static VoiceZone ZoneAt(Point at, Point origin, double width)
    {
        if (origin.Y - at.Y < TargetRise || width <= 0) return VoiceZone.Fill;
        var center = width / 2;
        var deadHalf = Math.Min(CenterDeadZoneHalfWidth, width * 0.14);
        if (at.X <= center - deadHalf) return VoiceZone.Cancel;
        if (at.X >= center + deadHalf) return VoiceZone.Send;
        return VoiceZone.Fill;
    }

    private void OnPromptGotFocus(object? sender, FocusChangedEventArgs e) => _viewModel.CollapseTaskList();

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None && _viewModel.TryAcceptPromptSuggestion())
        {
            e.Handled = true;
            var editor = ActivePromptField;
            editor.Focus();
            editor.CaretIndex = editor.Text?.Length ?? 0;
            return;
        }
        // Enter inserts a newline for multi-line prompts; Ctrl+Enter / Cmd+Enter sends on hardware keyboards.
        if (e.Key != Key.Enter) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;
        if (_viewModel.CanSend)
        {
            _viewModel.SendCommand.Execute(null);
            e.Handled = true;
        }
    }
}

/// <summary>
/// Keeps an <see cref="ConversationQuestionEntry"/> submit button enabled only while the card is open and
/// at least one choice is selected or non-empty free text is provided.
/// </summary>
public static class QuestionSubmitGuard
{
    public static readonly AttachedProperty<ConversationQuestionEntry?> QuestionProperty =
        AvaloniaProperty.RegisterAttached<Control, ConversationQuestionEntry?>("Question", typeof(QuestionSubmitGuard));

    private static readonly AttachedProperty<Subscription?> StateProperty =
        AvaloniaProperty.RegisterAttached<Control, Subscription?>("State", typeof(QuestionSubmitGuard));

    static QuestionSubmitGuard()
    {
        QuestionProperty.Changed.AddClassHandler<Control>(static (control, e) =>
        {
            control.GetValue(StateProperty)?.Dispose();
            if (e.NewValue is ConversationQuestionEntry card)
            {
                control.SetValue(StateProperty, new Subscription(control, card));
            }
            else
            {
                control.SetValue(StateProperty, null);
            }
        });
    }

    public static ConversationQuestionEntry? GetQuestion(Control control) => control.GetValue(QuestionProperty);

    public static void SetQuestion(Control control, ConversationQuestionEntry? value) => control.SetValue(QuestionProperty, value);

    private sealed class Subscription : IDisposable
    {
        private readonly Control _control;
        private readonly ConversationQuestionEntry _card;
        private readonly List<ConversationQuestionField> _fields = [];
        private readonly List<ConversationChoice> _choices = [];
        private bool _attached;
        private bool _disposed;

        public Subscription(Control control, ConversationQuestionEntry card)
        {
            _control = control;
            _card = card;
            _control.AttachedToVisualTree += OnAttached;
            _control.DetachedFromVisualTree += OnDetached;
            Attach();
            UpdateEnabled();
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            if (_disposed) return;
            Attach();
            UpdateEnabled();
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Detach();

        private void Attach()
        {
            if (_attached) return;
            _attached = true;
            _card.PropertyChanged += OnCardChanged;
            HookFields();
        }

        private void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _card.PropertyChanged -= OnCardChanged;
            UnhookFields();
        }

        private void HookFields()
        {
            UnhookFields();
            foreach (var field in _card.Fields)
            {
                field.PropertyChanged += OnFieldOrChoiceChanged;
                _fields.Add(field);
                foreach (var choice in field.Choices)
                {
                    choice.PropertyChanged += OnFieldOrChoiceChanged;
                    _choices.Add(choice);
                }
            }
        }

        private void UnhookFields()
        {
            foreach (var field in _fields) field.PropertyChanged -= OnFieldOrChoiceChanged;
            foreach (var choice in _choices) choice.PropertyChanged -= OnFieldOrChoiceChanged;
            _fields.Clear();
            _choices.Clear();
        }

        private void OnCardChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or nameof(ConversationQuestionEntry.Fields)) HookFields();
            UpdateEnabled();
        }

        private void OnFieldOrChoiceChanged(object? sender, PropertyChangedEventArgs e) => UpdateEnabled();

        private void UpdateEnabled()
        {
            _control.IsEnabled = _card.IsOpen && ConversationViewModel.HasQuestionAnswer(_card);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _control.AttachedToVisualTree -= OnAttached;
            _control.DetachedFromVisualTree -= OnDetached;
            Detach();
        }
    }
}
