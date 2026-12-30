using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.Svg;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common.Icons;
using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Core.Common;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Terminal.AwAUI;

namespace Octopus.Mobile.Conversations;

/// <summary>One choice in a composer option sheet (model, permission mode, or effort).</summary>
public sealed record ConversationOptionChoice(ConversationOptionKind Kind, string Value);

/// <summary>One model row rendered inside the unified mobile model &amp; reasoning settings sheet.</summary>
public sealed record ComposerModelRowViewModel(
    string Id,
    string Label,
    string? Detail,
    string? IconKey,
    bool IsSelected)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>One selectable agent tab inside the unified mobile composer settings sheet.</summary>
public sealed record ComposerAgentTabViewModel(
    string Id,
    string Name,
    bool IsRunning,
    bool IsSelected);

/// <summary>One uploaded image or file staged in the mobile composer before sending.</summary>
public sealed record ConversationAttachmentItem(string Name, string RemotePath, bool IsImage)
{
    public SvgDocument Icon => IsImage ? ArcIcons.Image : ArcIcons.FileText;
}

/// <summary>Text quoted from a message, staged as a card above the composer until the prompt goes out.</summary>
public sealed record ConversationQuoteItem(string Text)
{
    /// <summary>One collapsed line of the quote for the card; the card clips it to two lines.</summary>
    public string Preview { get; } = QuoteText.Preview(Text, 240);

    /// <summary>Line-preserving compact excerpt shown inside the composer quote card.</summary>
    public string CollapsedText { get; } = QuoteText.Excerpt(Text, maxLines: 2, maxChars: 200);

    public int LineCount { get; } = QuoteText.CountLines(Text);
    public bool HasLineCount => LineCount > 1;
    public string LineCountLabel => LineCount > 1
        ? MobileLangResources.Format(MobileLangResourceKind.ConversationQuoteLineCount, LineCount)
        : "";
}

/// <summary>
/// One GUI conversation on a host (design/ui/移动端功能扩展方案.html, G-A): attaches to the host's timeline, renders its
/// entries, sends prompts and answers back, and shares the session's "⋯" actions with the other session pages.
/// </summary>
public sealed partial class ConversationViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private Func<Task<PickedImage?>> _pickImage = () => MobileHost.PickImage(null);
    private Func<Task<PickedImage?>> _pickFile = () => MobileHost.PickFile(null);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<ConversationWorkflowTask> _watchedTasks = [];
    private RemoteConversation? _conversation;
    private UiTimer? _statusPhraseTimer;
    private string? _openError;
    // The computer is using the conversation: the page waits and opens it by itself.
    private string? _busyText;
    private UiTimer? _busyRetryTimer;
    private bool _isOpening;
    private bool _isCovered;
    private bool _disposed;
    private int _visibleTailLimit = InitialVisibleEntries;
    // Inline @mentions of the draft (the same rules as the desktop composer: Octopus.App/Common/Mentions).
    private readonly List<MentionToken> _draftMentions = [];
    private IReadOnlyList<MentionSpan> _mentionSpans = [];
    private IReadOnlyList<ConversationMentionTarget> _mentionTargets = [];
    private DateTime _mentionTargetsAt;
    private Task? _mentionFetch;
    private int _mentionCaret;
    private int _lastPromptLength;
    private readonly Dictionary<string, ConversationAttachmentItem> _recentQueuedAttachments = new(StringComparer.Ordinal);
    private readonly bool _preferFullAccessDefault;
    private bool _appliedFullAccessDefault;
    private static readonly TimeSpan MentionTargetsLifetime = TimeSpan.FromSeconds(20);

    public ConversationViewModel(
        RemoteSession session,
        IRemoteWorkspace workspace,
        INavigator navigator,
        Action<Uri>? openBrowser = null,
        bool preferFullAccessDefault = false)
    {
        Session = session;
        _workspace = workspace;
        _navigator = navigator;
        _openBrowser = openBrowser ?? MobileHost.OpenBrowser;
        _preferFullAccessDefault = preferFullAccessDefault;
        // Closed from its own menu: the page leaves (the session on the host has ended).
        Actions = new SessionActionsViewModel(workspace, navigator, session, _ => navigator.Back());
        WorkspaceMenu = new SessionWorkspaceViewModel(session, workspace, navigator, Actions, BackCommand)
        {
            PrimaryActionLabel = Text(MobileLangResourceKind.ConversationReconnect),
            PrimaryActionCommand = ReloadCommand,
        };
        Voice = new VoiceComposerViewModel(MobileHost.Voice, InsertDictation, SendDictationAsync, navigator.ShowVoiceSettings, Actions.ShowNotice, CollectHotwords);
        Voice.PropertyChanged += OnVoicePropertyChanged;
        PendingAttachments.CollectionChanged += OnPendingAttachmentsChanged;
        Quotes.CollectionChanged += OnQuotesChanged;
        InitializeMentionCategories();
        session.PropertyChanged += OnSessionChanged;
        _workspace.ResumingChanged += OnWorkspaceResumingChanged;
        IsResuming = _workspace.IsResuming;
        MobileHost.Backgrounded += OnAppBackgrounded;
        MobileHost.Foregrounded += OnAppForegrounded;
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        if (UiDispatcher.IsAttached)
        {
            // Defer RPC attach past the first frame so NavigationStack.Push starts sliding immediately with the skeleton visible.
            UiDispatcher.Post(() => OpenAsync().SafeFireAndForget("CONV"));
        }
        else
        {
            _ = OpenAsync();
        }
    }

    /// <summary>Initial number of latest timeline entries mounted on entry so long histories open without frame drops.</summary>
    public const int InitialVisibleEntries = 18;

    /// <summary>Additional earlier entries revealed each time the person taps the expand pill.</summary>
    public const int LoadMoreBatchSize = 24;

    public RemoteSession Session { get; }

    /// <summary>True while the workspace is reconnecting / resyncing snapshots after returning from background.</summary>
    [ObservableProperty] public partial bool IsResuming { get; private set; }

    /// <summary>The rename sheet, close confirmation, and toast notices.</summary>
    public SessionActionsViewModel Actions { get; }

    /// <summary>The Scheme B capsule top bar and Scheme C top-right popover menu (files, changes, branches, sessions, actions).</summary>
    public SessionWorkspaceViewModel WorkspaceMenu { get; }

    /// <summary>The live conversation once attached; null while opening or if opening failed.</summary>
    public RemoteConversation? Conversation => _conversation;

    /// <summary>"Hold to talk" of the composer: the microphone switch, the bar, and the overlay.</summary>
    public VoiceComposerViewModel Voice { get; }

    /// <summary>The full timeline entries in chronological order.</summary>
    [ObservableProperty] public partial ObservableCollection<ConversationEntry> Entries { get; private set; } = [];

    /// <summary>
    /// Windowed tail of <see cref="Entries"/> actually mounted in the visual tree, keeping initial conversation entry
    /// fast even on 100+ turn histories while letting the user expand earlier turns on demand.
    /// </summary>
    public ObservableCollection<ConversationEntry> DisplayedEntries { get; } = [];

    /// <summary>The session-level workflow task list shown in the docked tray above the composer.</summary>
    [ObservableProperty] public partial ObservableCollection<ConversationWorkflowTask> Tasks { get; private set; } = [];

    /// <summary>Queued follow-up prompts waiting on the host, shown in the collapsible queue tray above the composer.</summary>
    [ObservableProperty] public partial ObservableCollection<ConversationQueuedPrompt> QueuedPrompts { get; private set; } = [];

    /// <summary>Whether the docked task list tray above the composer is expanded (collapsed by default on mobile).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TaskTrayHeadline))]
    public partial bool IsTaskListExpanded { get; set; }

    /// <summary>Whether the docked queued prompts management tray above the composer is expanded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedQueuePreview))]
    public partial bool IsQueueExpanded { get; set; }

    /// <summary>The model, mode, and effort choices offered by the host.</summary>
    [ObservableProperty] public partial ConversationComposer Composer { get; private set; } = new();

    /// <summary>What the person is typing in the composer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerInput))]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(ShowComposerStop))]
    [NotifyPropertyChangedFor(nameof(ShowComposerReconnect))]
    [NotifyPropertyChangedFor(nameof(ShowComposerSend))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    [NotifyPropertyChangedFor(nameof(ShowActiveTurnDraftActions))]
    [NotifyPropertyChangedFor(nameof(IsPromptMultiline))]
    [NotifyPropertyChangedFor(nameof(ShowPromptSuggestion))]
    [NotifyPropertyChangedFor(nameof(EffectiveComposerPlaceholder))]
    public partial string PromptText { get; set; } = "";

    /// <summary>True when the inline prompt field has soft-wrapped onto more than one visual line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPromptMultiline))]
    public partial bool IsPromptWrappedMultiline { get; set; }

    /// <summary>True while the WeChat-style expanded multiline editor sheet is open.</summary>
    [ObservableProperty] public partial bool IsExpandedComposerOpen { get; set; }

    private bool _syncingComposerSheet;

    /// <summary>True while the unified model, Codex-style effort slider, and mode sheet is open.</summary>
    [ObservableProperty] public partial bool IsComposerSettingsOpen { get; set; }

    /// <summary>Search filter inside the unified model &amp; reasoning sheet.</summary>
    [ObservableProperty] public partial string ModelSearchQuery { get; set; } = "";

    /// <summary>Discrete stop index for the reasoning effort <see cref="Octopus.App.Common.SteppedPillSlider"/>.</summary>
    [ObservableProperty] public partial int EffortSliderIndex { get; set; }

    /// <summary>Selected index for the collaboration/permission mode <c>arcm:Segmented</c>.</summary>
    [ObservableProperty] public partial int SelectedModeIndex { get; set; } = -1;

    /// <summary>Agent currently previewed inside the composer settings sheet (defaults to the active agent).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPreviewingOtherAgent), nameof(PreviewingAgentName), nameof(SwitchToPreviewAgentLabel), nameof(ShowEffortAndModeInSheet), nameof(HasViewingModels), nameof(ShowModelSearch))]
    public partial string? ViewingAgentId { get; set; }

    /// <summary>True while an in-session agent switch request is in flight.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SwitchToPreviewAgentLabel))]
    public partial bool IsSwitchingAgent { get; private set; }

    private IReadOnlyList<string> _effortStepLabels = [];

    private readonly BatchObservableCollection<ComposerAgentTabViewModel> _switchableAgentTabs = [];
    private readonly BatchObservableCollection<ComposerModelRowViewModel> _filteredModelItems = [];

    /// <summary>Selectable agents displayed at the top of the unified composer settings sheet.</summary>
    public ObservableCollection<ComposerAgentTabViewModel> SwitchableAgentTabs => _switchableAgentTabs;

    /// <summary>Filtered models displayed inside the unified composer settings sheet.</summary>
    public ObservableCollection<ComposerModelRowViewModel> FilteredModelItems => _filteredModelItems;

    partial void OnIsComposerSettingsOpenChanged(bool value)
    {
        if (value)
        {
            ViewingAgentId = EffectiveAgentId;
            RebuildAgentTabs();
            RebuildFilteredModels();
        }
    }

    partial void OnModelSearchQueryChanged(string value)
    {
        if (IsComposerSettingsOpen) RebuildFilteredModels();
    }

    partial void OnEffortSliderIndexChanged(int value)
    {
        if (_syncingComposerSheet || Composer.Efforts.Count == 0) return;
        var idx = Math.Clamp(value, 0, Composer.Efforts.Count - 1);
        var chosen = Composer.Efforts[idx];
        if (!string.Equals(Composer.Effort, chosen.Id, StringComparison.Ordinal))
        {
            _ = SelectOptionAsync(new ConversationOptionChoice(ConversationOptionKind.Effort, chosen.Id));
        }
    }

    partial void OnSelectedModeIndexChanged(int value)
    {
        var options = EffectivePermissionOptions;
        if (_syncingComposerSheet || value < 0 || value >= options.Count) return;
        var chosen = options[value];
        if (!string.Equals(EffectivePermissionValue, chosen.Id, StringComparison.Ordinal))
        {
            _ = SelectOptionAsync(new ConversationOptionChoice(EffectivePermissionOptionKind, chosen.Id));
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    [NotifyPropertyChangedFor(nameof(ShowPromptSuggestion))]
    [NotifyPropertyChangedFor(nameof(EffectiveComposerPlaceholder))]
    public partial bool IsSending { get; private set; }

    /// <summary>Images and files already uploaded to the host, staged to go out with the next prompt.</summary>
    public ObservableCollection<ConversationAttachmentItem> PendingAttachments { get; } = [];

    /// <summary>Quoted message text staged above the composer; goes out as quote blocks ahead of the typed prompt.</summary>
    public ObservableCollection<ConversationQuoteItem> Quotes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    [NotifyPropertyChangedFor(nameof(IsPlusButtonEnabled))]
    public partial bool IsUploading { get; private set; }

    [ObservableProperty] public partial string UploadText { get; private set; } = "";

    /// <summary>The prompt field's caret, two-way bound: an <c>@</c> query is the word before it.</summary>
    [ObservableProperty] public partial int PromptCaretIndex { get; set; }

    public IReadOnlyList<MentionToken> MentionTokens { get; private set; } = [];
    public IReadOnlyList<MentionSpan> MentionSpans => _mentionSpans;

    private readonly BatchObservableCollection<ConversationMentionTarget> _mentionSuggestions = [];

    /// <summary>What the suggestion strip above the keyboard offers for the <c>@</c> query being typed.</summary>
    public ObservableCollection<ConversationMentionTarget> MentionSuggestions => _mentionSuggestions;

    /// <summary>What the suggestion strip above the keyboard offers for the slash command or skill query being typed.</summary>
    private readonly BatchObservableCollection<ConversationSlashCommand> _commandSuggestions = [];
    public ObservableCollection<ConversationSlashCommand> CommandSuggestions => _commandSuggestions;

    /// <summary>The suggestion strip shows: an <c>@</c> query is being typed and something matches it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPromptSuggestion))]
    [NotifyPropertyChangedFor(nameof(EffectiveComposerPlaceholder))]
    public partial bool IsMentionStripOpen { get; private set; }

    /// <summary>The slash command strip shows: a slash command or skill query is being typed and something matches it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPromptSuggestion))]
    [NotifyPropertyChangedFor(nameof(EffectiveComposerPlaceholder))]
    public partial bool IsCommandStripOpen { get; private set; }
    public event Action? ComposerFocusRequested;

    public string Title => Session.Title;

    /// <summary>Project (with branch when in a worktree), host, and how the host is reached.</summary>
    public string Location => string.Join(" · ",
        Session.WorkspaceBranch is { Length: > 0 } branch
            ? $"{Session.Project.Name} ({branch})"
            : Session.Project.Name,
        Session.Project.Host.Name,
        LinkName(Session.Project.Host.Link));

    public bool IsLoaded => _conversation is not null;
    public ConversationState State => _conversation?.State ?? (_openError is not null ? ConversationState.Error : ConversationState.Connecting);
    public bool IsConnecting => State == ConversationState.Connecting;
    public bool IsWorking => State == ConversationState.Working;
    public bool IsWaiting => State == ConversationState.Waiting;
    public bool IsError => State == ConversationState.Error;
    /// <summary>The composer offers a refresh/reconnect entry while the conversation is broken, so a long thread never
    /// hides the way to reconnect (#316).</summary>
    public bool ShowComposerReconnect => (IsError || HasError) && !ShowComposerStop;
    public bool ShowSpinner => IsConnecting || IsWorking;
    public bool IsWaitingForComputer => _conversation is null && !string.IsNullOrEmpty(_busyText);
    public string? StatusDetail => _conversation is { } open ? open.StatusDetail : _busyText;
    public bool HasStatusPill => State != ConversationState.Ready || !string.IsNullOrEmpty(StatusDetail);

    public string StatusText => State switch
    {
        ConversationState.Connecting => StatusDetail ?? Text(MobileLangResourceKind.ConversationConnecting),
        ConversationState.Working => StatusDetail ?? Text(MobileLangResourceKind.ConversationWorking),
        ConversationState.Waiting => StatusDetail ?? Text(MobileLangResourceKind.ConversationWaiting),
        ConversationState.Error => Text(MobileLangResourceKind.ConversationFailed),
        _ => StatusDetail ?? "",
    };

    public string? ErrorText => _conversation?.ErrorText ?? _openError;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasEarlier => _conversation?.HasEarlier == true;
    public int HiddenEarlierCount => Math.Max(0, Entries.Count - DisplayedEntries.Count);
    public bool HasHiddenEarlier => HiddenEarlierCount > 0;
    public bool ShowEarlierServerNotice => HasEarlier && !HasHiddenEarlier && _conversation?.SupportsHistory != true;
    /// <summary>Everything the phone has is shown and the computer has more.</summary>
    public bool ShowLoadEarlier => HasEarlier && !HasHiddenEarlier && _conversation?.SupportsHistory == true;
    public string LoadEarlierVisibleText => HasHiddenEarlier
        ? MobileLangResources.Format(MobileLangResourceKind.ConversationLoadEarlierVisible, HiddenEarlierCount)
        : "";
    public string LoadingHeadline => string.IsNullOrWhiteSpace(StatusDetail)
        ? Text(MobileLangResourceKind.SessionLoadingConversationHint)
        : StatusDetail!;
    public bool ShowInitialLoading => !IsLoaded && !HasError;
    public bool IsEmpty => IsLoaded && Entries.Count == 0 && !IsConnecting && !HasError;
    public int QueuedCount => QueuedPrompts.Count > 0 ? QueuedPrompts.Count : (_conversation?.QueuedCount ?? 0);
    public bool HasQueued => QueuedCount > 0;
    public bool HasQueuedDetails => QueuedPrompts.Count > 0;
    public bool ShowQueueLegacyHint => HasQueued && !HasQueuedDetails;
    public string FirstQueuedPreview => QueuedPrompts.Count > 0 ? QueuedPrompts[0].PreviewText : "";
    public bool ShowCollapsedQueuePreview => !IsQueueExpanded && HasQueuedDetails;
    public string QueuedText => HasQueued ? string.Format(Text(MobileLangResourceKind.ConversationQueued), QueuedCount) : "";
    public string? EffectiveAgentId => !string.IsNullOrWhiteSpace(_conversation?.AgentId) ? _conversation.AgentId : Session.AgentId;
    public string EffectiveAgentName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_conversation?.AgentName)) return _conversation.AgentName;
            if (!string.IsNullOrWhiteSpace(EffectiveAgentId))
            {
                var found = Session.Project.Host.Agents.FirstOrDefault(a => string.Equals(a.Id, EffectiveAgentId, StringComparison.OrdinalIgnoreCase));
                if (found is not null) return found.Name;
                return EffectiveAgentId!;
            }
            return "";
        }
    }
    public bool CanSwitchAgent => _conversation?.SupportsAgentSwitch == true && ResolveAvailableSwitchableAgents().Count > 1;
    public bool IsPreviewingOtherAgent =>
        CanSwitchAgent
        && !string.IsNullOrWhiteSpace(ViewingAgentId)
        && !string.Equals(ViewingAgentId, EffectiveAgentId, StringComparison.OrdinalIgnoreCase);
    public string PreviewingAgentName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ViewingAgentId)) return EffectiveAgentName;
            var match = ResolveAvailableSwitchableAgents().FirstOrDefault(a => string.Equals(a.Id, ViewingAgentId, StringComparison.OrdinalIgnoreCase));
            return match?.Name ?? ViewingAgentId!;
        }
    }
    public string SwitchToPreviewAgentLabel => IsSwitchingAgent
        ? MobileLangResources.Format(MobileLangResourceKind.ConversationSwitchingAgent, PreviewingAgentName)
        : MobileLangResources.Format(MobileLangResourceKind.ConversationSwitchAgentAction, PreviewingAgentName);
    public bool ShowEffortAndModeInSheet => !IsPreviewingOtherAgent;
    public bool HasViewingModels => ResolveViewingModels().Count > 0;
    private IReadOnlyList<ConversationOption> EffectivePermissionOptions =>
        Composer.HasPermissions ? Composer.Permissions : Composer.Modes;
    private string? EffectivePermissionValue =>
        Composer.HasPermissions ? Composer.Permission : Composer.Mode;
    private string EffectivePermissionLabel =>
        Composer.HasPermissions ? Composer.PermissionLabel : Composer.ModeLabel;
    private ConversationOptionKind EffectivePermissionOptionKind =>
        Composer.HasPermissions ? ConversationOptionKind.Permission : ConversationOptionKind.Mode;
    public bool HasEffectivePermissions => EffectivePermissionOptions.Count > 0;
    public bool ShowComposerTopRow => Composer.HasChoices || CanSwitchAgent;
    public string? SelectedModelIconKey => ModelIcons.KeyFor(Composer.Model, Composer.ModelLabel, null, EffectiveAgentId);
    public string CompactModelLabel => FormatCompactModelName(
        Composer.HasModels
            ? Composer.ModelLabel
            : (CanSwitchAgent && !string.IsNullOrWhiteSpace(EffectiveAgentName)
                ? EffectiveAgentName
                : (HasEffectivePermissions ? EffectivePermissionLabel : Composer.EffortLabel)));
    public string CompactEffortLabel => Composer.HasEfforts ? Composer.EffortLabel : "";
    public bool HasCompactEffortLabel => Composer.HasModels && !string.IsNullOrEmpty(CompactEffortLabel);
    public bool HasActiveModeBadge => EffectivePermissionOptions.Count > 1
        && !string.IsNullOrEmpty(EffectivePermissionValue)
        && !string.Equals(EffectivePermissionValue, EffectivePermissionOptions[0].Id, StringComparison.Ordinal);
    public bool ShowInlinePermissionTrigger => HasEffectivePermissions && !Voice.IsVoiceMode;
    public bool ShowExpandedPermissionTrigger => HasEffectivePermissions;
    public bool IsPermissionDanger => IsFullAccessModeId(EffectivePermissionValue);
    public SvgDocument PermissionModeIcon => ResolvePermissionModeIcon(EffectivePermissionValue);
    public string PermissionModeAccessibilityName => string.IsNullOrWhiteSpace(EffectivePermissionLabel)
        ? Text(MobileLangResourceKind.ConversationMode)
        : $"{Text(MobileLangResourceKind.ConversationMode)}: {EffectivePermissionLabel}";
    public bool ShowInlineModelTrigger => (Composer.HasChoices || CanSwitchAgent) && !Voice.IsVoiceMode;
    /// <summary>True when the prompt spans more than one line (explicit newline or soft wrap), showing the WeChat-style expand button.</summary>
    public bool IsPromptMultiline => !Voice.IsVoiceMode && (PromptText.Contains('\n') || IsPromptWrappedMultiline);
    /// <summary>Native follow-up prompt suggestion offered by the host agent (e.g. Codex, Claude Code), when any.</summary>
    public string? PromptSuggestion => Composer.PromptSuggestion;
    /// <summary>True when the composer should show the inline prompt suggestion and tap-to-fill control.</summary>
    public bool ShowPromptSuggestion =>
        !string.IsNullOrEmpty(PromptSuggestion)
        && string.IsNullOrEmpty(PromptText)
        && !IsCommandStripOpen
        && !IsMentionStripOpen
        && !Voice.IsVoiceMode
        && IsLoaded
        && State == ConversationState.Ready
        && !IsSending
        && !HasQueued;
    /// <summary>Composer placeholder text: shows the active follow-up prompt suggestion or falls back to the generic prompt hint.</summary>
    public string EffectiveComposerPlaceholder => ShowPromptSuggestion
        ? PromptSuggestion!
        : Text(MobileLangResourceKind.ConversationPlaceholder);
    public bool ShowModelSearch => ResolveViewingModels().Count > 5;
    public IReadOnlyList<string> EffortStepLabels => _effortStepLabels;
    public IReadOnlyList<string> ModeOptionLabels => [.. EffectivePermissionOptions.Select(m => m.Label)];
    public string EffortSliderHint
    {
        get
        {
            if (Composer.Efforts.Count == 0) return "";
            var current = Composer.Efforts.FirstOrDefault(e => string.Equals(e.Id, Composer.Effort, StringComparison.Ordinal))
                          ?? Composer.Efforts[0];
            return !string.IsNullOrWhiteSpace(current.Detail)
                   && !string.Equals(current.Detail, current.Label, StringComparison.OrdinalIgnoreCase)
                ? current.Detail!
                : "";
        }
    }
    public bool HasPendingAttachments => PendingAttachments.Count > 0;
    public bool HasQuotes => Quotes.Count > 0;
    public bool HasMultipleQuotes => Quotes.Count > 1;
    public string QuotesHeaderText => MobileLangResources.Format(MobileLangResourceKind.ConversationQuotesCount, Quotes.Count);
    public bool HasComposerInput => !string.IsNullOrWhiteSpace(PromptText) || HasPendingAttachments || HasQuotes;
    public bool CanAttach => IsLoaded && _workspace.SupportsUpload(Session.Project.Host);
    /// <summary>True when the '+' composer menu has at least one action (attachments and/or voice input).</summary>
    public bool CanOpenPlusMenu => CanAttach || Voice.IsSupported;
    public bool IsPlusButtonEnabled => (CanAttach && !IsUploading) || Voice.IsSupported;
    public bool CanStop => IsLoaded && (IsWorking || IsWaiting);
    public bool CanSend => IsLoaded && !IsSending && !IsUploading && !IsError && HasComposerInput;
    /// <summary>Merged right-side primary action: shows Stop when active and either in voice mode or with no draft input.</summary>
    public bool ShowComposerStop => CanStop && (Voice.IsVoiceMode || !HasComposerInput);
    /// <summary>Merged right-side primary action: shows Send whenever neither Stop nor Reconnect is shown.</summary>
    public bool ShowComposerSend => !ShowComposerStop && !ShowComposerReconnect;
    /// <summary>Shown alongside Send while a turn is active and the composer has input, to interrupt and send immediately.</summary>
    public bool CanSendNow => CanStop && CanSend;
    /// <summary>Shown above the text composer while a turn is active and a draft exists, so Stop and Send Now remain reachable.</summary>
    public bool ShowActiveTurnDraftActions => CanStop && HasComposerInput && !Voice.IsVoiceMode;
    public bool CanOpenFiles => _workspace.SupportsFiles(Session.Project.Host);
    public string WorkingDirectory => RemoteFolders.WorkspacePathOf(Session) ?? Session.Project.Path;
    public MobileMarkdownImageContext MarkdownImageContext => _markdownImageContext ??= new MobileMarkdownImageContext(_workspace, Session.Project, WorkingDirectory);
    private MobileMarkdownImageContext? _markdownImageContext;

    public bool HasTasks => Tasks.Count > 0;
    public bool HasRunningTasks => Tasks.Any(t => t.IsInProgress);
    public bool HasFailedTasks => !HasRunningTasks && Tasks.Any(t => t.IsFailed);
    public bool IsAllTasksCompleted => Tasks.Count > 0 && Tasks.All(t => t.IsCompleted);
    public bool IsTasksIdlePending => HasTasks && !HasRunningTasks && !HasFailedTasks && !IsAllTasksCompleted;
    public double TaskProgressPercent => Tasks.Count == 0 ? 0d : Tasks.Count(t => t.IsCompleted) * 100d / Tasks.Count;
    public string TaskRatioText => $"{Tasks.Count(t => t.IsCompleted)}/{Tasks.Count}";

    public string TaskTrayHeadline
    {
        get
        {
            if (IsTaskListExpanded || Tasks.Count == 0) return Text(MobileLangResourceKind.ConversationTaskList);
            if (Tasks.FirstOrDefault(t => t.IsInProgress) is { } active)
            {
                var label = string.IsNullOrWhiteSpace(active.ActiveForm) ? active.Title : active.ActiveForm!;
                return $"{active.DisplayId} {label}";
            }
            if (IsAllTasksCompleted) return Text(MobileLangResourceKind.ConversationTaskCompletedAll);
            if (Tasks.FirstOrDefault(t => t.IsFailed) is { } failed) return $"{failed.DisplayId} {failed.Title}";
            if (Tasks.FirstOrDefault(t => !t.IsCompleted) is { } next) return $"{next.DisplayId} {next.Title}";
            return Text(MobileLangResourceKind.ConversationTaskList);
        }
    }

    /// <summary>Raised when the person taps a model, mode, or effort chip; the page shows an <c>ActionSheet</c>.</summary>
    public event Action<ConversationOptionKind, string, IReadOnlyList<ConversationOption>, string?>? OptionPickerRequested;

    /// <summary>Raised when the person taps the attach button; the page shows a photo/file picker sheet.</summary>
    public event Action? AttachPickerRequested;

    /// <summary>Raised when entries change so the page can stay pinned to the bottom.</summary>
    public event Action? TimelineChanged;

    /// <summary>Raised when the view should force-pin and scroll to the very bottom (initial attach or sending a prompt).</summary>
    public event Action? ScrollToBottomRequested;

    /// <summary>Raised right before earlier entries are prepended to <see cref="DisplayedEntries"/> so the view can preserve scroll anchor.</summary>
    public event Action? LoadingEarlierVisible;

    /// <summary>Supplies the page-scoped photo and file pickers (using the page's <c>TopLevel</c>).</summary>
    internal void SetPickers(Func<Task<PickedImage?>> pickImage, Func<Task<PickedImage?>> pickFile)
    {
        _pickImage = pickImage;
        _pickFile = pickFile;
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    /// <summary>Opens the top-right workspace &amp; session popover menu.</summary>
    [RelayCommand]
    private void OpenMenu() => WorkspaceMenu.OpenMenuCommand.Execute(null);

    /// <summary>Opens a clicked Markdown link or image: web URLs in the system browser, project/file paths in the in-app preview.</summary>
    [RelayCommand]
    private void OpenLink(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        if (MobileFileLinks.IsWebUrl(target) && Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
            return;
        }
        OpenFile(target);
    }

    /// <summary>Opens a file or image path (from Markdown, tool steps, or attachments) in the mobile file/image preview page.</summary>
    /// <summary>The session of this computer that sent <paramref name="entry"/>; null when a person did or the session is gone.</summary>
    internal RemoteSession? PeerSessionOf(ConversationUserEntry entry)
    {
        if (entry.CollabSessionId is not { } id) return null;
        var host = Session.Project.Host;
        return host.Projects.SelectMany(static project => project.Sessions)
            .Concat(host.Bots.SelectMany(static bot => bot.BackingProject.Sessions))
            .FirstOrDefault(session => string.Equals(session.Id, id, StringComparison.Ordinal));
    }

    [RelayCommand]
    private void OpenPeerSession(ConversationUserEntry entry)
    {
        if (PeerSessionOf(entry) is { } session) _navigator.ShowSession(session);
    }

    [RelayCommand]
    private void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (MobileFileLinks.ResolveRemotePath(path, WorkingDirectory) is not { } resolved) return;
        _navigator.ShowFile(Session.Project, resolved);
    }

    [RelayCommand]
    private void LoadEarlierVisible()
    {
        if (!HasHiddenEarlier) return;
        LoadingEarlierVisible?.Invoke();
        _visibleTailLimit += LoadMoreBatchSize;
        SyncDisplayedEntries();
    }

    [RelayCommand]
    private async Task LoadEarlierAsync()
    {
        if (_conversation is not { } conversation || !ShowLoadEarlier) return;
        LoadingEarlierVisible?.Invoke();
        try
        {
            await conversation.LoadEarlierAsync(_lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        if (_conversation is null)
        {
            await OpenAsync();
            return;
        }
        try
        {
            await _conversation.ReloadAsync(_lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private Task SendAsync() => SendInternalAsync(immediate: false);

    [RelayCommand]
    private Task SendNowAsync() => SendInternalAsync(immediate: true);

    private async Task SendInternalAsync(bool immediate)
    {
        if (_conversation is null || IsSending || IsUploading) return;
        var text = PromptText.Trim();
        var staged = PendingAttachments.ToList();
        var quoted = Quotes.ToList();
        if (text.Length == 0 && staged.Count == 0 && quoted.Count == 0) return;
        var prompt = QuoteText.Compose(quoted.Select(static q => q.Text), text);
        var attachments = staged.Count > 0 ? staged.Select(a => a.RemotePath).ToList() : null;
        var activeMentions = MentionText.DistinctInOrder(MentionText.Scan(text, _draftMentions))
            .Where(static m => !MentionText.IsNonCollabKind(m.Kind)).ToList();
        var hostMentions = activeMentions.Where(static m => MobileMentionKinds.IsHostCollab(m.Kind)).ToList();
        var directMentions = activeMentions.Where(static m => MobileMentionKinds.IsDirectDispatch(m.Kind)).ToList();
        var sendToCurrentHost = directMentions.Count == 0 || hostMentions.Count > 0 || attachments is { Count: > 0 };

        IsSending = true;
        IsExpandedComposerOpen = false;
        IsPromptWrappedMultiline = false;
        CloseCommandStrip();
        CloseMentionStrip();
        PromptText = "";
        PendingAttachments.Clear();
        Quotes.Clear();
        try
        {
            if (directMentions.Count > 0)
            {
                await DispatchDirectMentionsAsync(directMentions, prompt, _lifetime.Token);
            }
            if (sendToCurrentHost)
            {
                if (immediate || hostMentions.Count > 0) await _conversation.SendAsync(prompt, attachments, hostMentions, immediate, _lifetime.Token);
                else await _conversation.SendAsync(prompt, attachments, _lifetime.Token);
                Composer.PromptSuggestion = null;
                if (!immediate && CanStop && staged.Count > 0)
                {
                    foreach (var item in staged)
                    {
                        _recentQueuedAttachments[item.RemotePath] = item;
                        var fileName = Path.GetFileName(item.RemotePath);
                        if (!string.IsNullOrEmpty(fileName)) _recentQueuedAttachments[fileName] = item;
                        if (!string.IsNullOrEmpty(item.Name)) _recentQueuedAttachments[item.Name] = item;
                    }
                }
            }
            // Kept until the prompt is out, so a failed send gives the text back with its tokens.
            if (PromptText.Length == 0) ClearMentions();
            if (sendToCurrentHost) ScrollToBottomRequested?.Invoke();
        }
        catch (IOException e)
        {
            // Keep what the person typed and staged when sending failed so they do not lose it.
            RestoreComposerDraft(text, staged, quoted);
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
            {
                RestoreComposerDraft(text, staged, quoted);
            }
        }
        finally
        {
            IsSending = false;
        }
    }

    private void RestoreComposerDraft(string text, List<ConversationAttachmentItem> staged, List<ConversationQuoteItem> quoted)
    {
        if (string.IsNullOrEmpty(PromptText) && !string.IsNullOrEmpty(text)) PromptText = text;
        RestoreAttachmentsAndQuotes(staged, quoted);
    }

    private void RestoreAttachmentsAndQuotes(List<ConversationAttachmentItem> staged, List<ConversationQuoteItem> quoted)
    {
        if (PendingAttachments.Count == 0 && staged.Count > 0)
        {
            foreach (var item in staged) PendingAttachments.Add(item);
        }
        if (Quotes.Count == 0 && quoted.Count > 0)
        {
            foreach (var item in quoted) Quotes.Add(item);
        }
    }

    [RelayCommand]
    private void OpenAttachPicker()
    {
        if (!IsPlusButtonEnabled) return;
        AttachPickerRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenExpandedComposer()
    {
        if (Voice.IsVoiceMode) return;
        CollapseTaskList();
        IsExpandedComposerOpen = true;
    }

    [RelayCommand]
    private void CloseExpandedComposer() => IsExpandedComposerOpen = false;

    /// <summary>Fills the composer with the current inline prompt suggestion if one is visibly offered.</summary>
    public bool TryAcceptPromptSuggestion()
    {
        if (!ShowPromptSuggestion || PromptSuggestion is not { } accepted) return false;
        PromptText = accepted;
        PromptCaretIndex = accepted.Length;
        NotifyPromptSuggestionPresentationChanged();
        return true;
    }

    [RelayCommand]
    private void AcceptPromptSuggestion()
    {
        if (!TryAcceptPromptSuggestion()) return;
        MobileHost.Haptic(HapticKind.Light);
        ComposerFocusRequested?.Invoke();
    }

    private void NotifyPromptSuggestionPresentationChanged()
    {
        OnPropertyChanged(nameof(PromptSuggestion));
        OnPropertyChanged(nameof(ShowPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    [RelayCommand]
    private Task AttachImageAsync() => PickAndUploadAttachmentAsync(_pickImage, forceImagePrepare: true);

    [RelayCommand]
    private Task AttachFileAsync() => PickAndUploadAttachmentAsync(_pickFile, forceImagePrepare: false);

    /// <summary>Quote reply: stages <paramref name="text"/> as a card above the composer (the same text is not staged twice).</summary>
    public void AddQuote(string? text)
    {
        var normalized = QuoteText.Normalize(text);
        if (normalized.Length == 0) return;
        if (Quotes.Any(q => q.Text == normalized)) return;
        Quotes.Add(new ConversationQuoteItem(normalized));
    }

    [RelayCommand]
    private void RemoveQuote(ConversationQuoteItem? item)
    {
        if (item is not null) Quotes.Remove(item);
    }

    [RelayCommand]
    private void ClearQuotes() => Quotes.Clear();

    [RelayCommand]
    private void RemoveAttachment(ConversationAttachmentItem? item)
    {
        if (item is null) return;
        PendingAttachments.Remove(item);
        RemoveImageToken(item);
    }

    /// <summary>
    /// A picked photo is named "图1", "图2"… and that name goes into the prompt at the caret as an inline <c>#图1</c> token,
    /// so the sentence can say which picture it means.
    /// </summary>
    private void AddImageAttachment(string remotePath)
    {
        var label = string.Format(Text(MobileLangResourceKind.UploadImageLabel), MentionText.NextImageNumber(_draftMentions));
        PendingAttachments.Add(new ConversationAttachmentItem(label, remotePath, IsImage: true));
        var token = MentionText.BuildImageToken(label);
        _draftMentions.Add(token);
        PublishMentions();
        var text = PromptText;
        var caret = Math.Clamp(PromptCaretIndex, 0, text.Length);
        var inserted = MentionText.InsertToken(text, caret, caret, token.Text);
        PromptText = inserted.Text;
        PromptCaretIndex = inserted.Caret;
    }

    /// <summary>Drops a removed image's <c>#图1</c> token from the draft, and from the prompt text with the space after it.</summary>
    private void RemoveImageToken(ConversationAttachmentItem item)
    {
        if (!item.IsImage) return;
        var token = _draftMentions.FirstOrDefault(t => t.Kind == MentionText.ImageKind && t.TargetId == item.Name);
        if (token is null) return;

        MentionSpan? found = null;
        foreach (var candidate in _mentionSpans)
        {
            if (candidate.Token == token) { found = candidate; break; }
        }
        _draftMentions.Remove(token);
        PublishMentions();
        if (found is not { } span) return;
        var text = PromptText;
        var end = span.End < text.Length && text[span.End] == ' ' ? span.End + 1 : span.End;
        PromptText = string.Concat(text.AsSpan(0, span.Start), text.AsSpan(end));
        PromptCaretIndex = span.Start;
    }

    private async Task PickAndUploadAttachmentAsync(Func<Task<PickedImage?>> pick, bool forceImagePrepare)
    {
        if (!CanAttach || IsUploading) return;
        try
        {
            var picked = await pick();
            if (picked is null) return;
            IsUploading = true;
            ShowUploadProgress(0);
            var isImage = forceImagePrepare || MobileFileLinks.IsImageExtension(picked.Name) || ClipboardImages.ImageExtension(picked.Name) is not null;
            PickedImage toUpload;
            if (isImage)
            {
                toUpload = await Task.Run(() => UploadImages.Prepare(picked), _lifetime.Token);
            }
            else
            {
                if (picked.Data.Length > RemoteMethods.UploadMaxBytes) throw new ImageTooLargeException();
                toUpload = picked;
            }
            var remotePath = await _workspace.UploadImageAsync(Session, toUpload.Name, toUpload.Data, new Progress<double>(ShowUploadProgress), _lifetime.Token);
            if (_disposed) return;
            if (isImage)
            {
                AddImageAttachment(remotePath);
                return;
            }
            var displayName = Path.GetFileName(picked.Name);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = Path.GetFileName(remotePath);
            PendingAttachments.Add(new ConversationAttachmentItem(displayName, remotePath, isImage));
        }
        catch (ImageTooLargeException)
        {
            Actions.ShowNotice(string.Format(Text(MobileLangResourceKind.UploadTooLarge), RemoteMethods.UploadMaxBytes / (1024 * 1024)));
        }
        catch (InvalidDataException)
        {
            Actions.ShowNotice(Text(MobileLangResourceKind.UploadUnreadable));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Actions.ShowNotice(string.Format(Text(MobileLangResourceKind.UploadFailed), e.Message));
        }
        finally
        {
            IsUploading = false;
        }
    }

    private void ShowUploadProgress(double share) =>
        UploadText = string.Format(Text(MobileLangResourceKind.UploadProgress), (int)Math.Round(share * 100));

    private void OnQuotesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasQuotes));
        OnPropertyChanged(nameof(HasMultipleQuotes));
        OnPropertyChanged(nameof(QuotesHeaderText));
        OnPropertyChanged(nameof(HasComposerInput));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerStop));
        OnPropertyChanged(nameof(ShowComposerReconnect));
        OnPropertyChanged(nameof(ShowComposerSend));
        OnPropertyChanged(nameof(CanSendNow));
        OnPropertyChanged(nameof(ShowActiveTurnDraftActions));
    }

    private void OnPendingAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(HasComposerInput));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerStop));
        OnPropertyChanged(nameof(ShowComposerReconnect));
        OnPropertyChanged(nameof(ShowComposerSend));
        OnPropertyChanged(nameof(CanSendNow));
        OnPropertyChanged(nameof(ShowActiveTurnDraftActions));
    }

    /// <summary>
    /// What this conversation talks about, for the recognizer to expect: the project, who can be @-mentioned, the files
    /// the agent touched lately, and the code-like words of the last messages.
    /// </summary>
    internal IReadOnlyList<string> CollectHotwords()
    {
        var recent = Entries.Reverse().Take(30).ToList();
        return VoiceHotwords.Collect(
            [Session.Project.Name, .. _mentionTargets.Select(target => target.Name)],
            recent.OfType<ConversationAssistantEntry>().SelectMany(entry => entry.Tools.Reverse()).Select(tool => tool.Path),
            recent.Select(entry => entry switch
            {
                ConversationUserEntry user => user.IsSystemTrigger ? null : user.Text,
                ConversationAssistantEntry assistant => assistant.Text,
                _ => null,
            }));
    }

    /// <summary>Dictated text into the prompt field at the caret, to be checked before it is sent.</summary>
    internal void InsertDictation(string text)
    {
        var current = PromptText;
        var caret = Math.Clamp(PromptCaretIndex, 0, current.Length);
        // Only words in Latin letters need a space between them; Chinese runs straight on.
        var lead = caret > 0 && IsWordChar(current[caret - 1]) && IsWordChar(text[0]) ? " " : "";
        var tail = caret < current.Length && IsWordChar(current[caret]) && IsWordChar(text[^1]) ? " " : "";
        var inserted = lead + text + tail;
        PromptText = string.Concat(current.AsSpan(0, caret), inserted, current.AsSpan(caret));
        PromptCaretIndex = caret + inserted.Length;

        static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c);
    }

    /// <summary>Dictated text released on "send": goes out together with any staged attachments and quotes.</summary>
    internal async Task SendDictationAsync(string text)
    {
        if (_conversation is null || IsSending || IsUploading)
        {
            InsertDictation(text);
            return;
        }
        var staged = PendingAttachments.ToList();
        var quoted = Quotes.ToList();
        var prompt = QuoteText.Compose(quoted.Select(static q => q.Text), text);
        var attachments = staged.Count > 0 ? staged.Select(a => a.RemotePath).ToList() : null;
        IsSending = true;
        PendingAttachments.Clear();
        Quotes.Clear();
        try
        {
            await _conversation.SendAsync(prompt, attachments, _lifetime.Token);
            Composer.PromptSuggestion = null;
            if (staged.Count > 0)
            {
                var removedAny = false;
                foreach (var item in staged)
                {
                    if (!item.IsImage) continue;
                    removedAny |= _draftMentions.RemoveAll(t => t.Kind == MentionText.ImageKind && t.TargetId == item.Name) > 0;
                }
                if (removedAny) PublishMentions();
            }
            ScrollToBottomRequested?.Invoke();
        }
        catch (IOException e)
        {
            // Not lost: it waits in the field along with any staged attachments and quotes.
            InsertDictation(text);
            RestoreAttachmentsAndQuotes(staged, quoted);
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
            {
                InsertDictation(text);
                RestoreAttachmentsAndQuotes(staged, quoted);
            }
        }
        finally
        {
            IsSending = false;
        }
    }

    // Only repair edits from the input field. Replacing the draft programmatically may intentionally reuse part of a token.
    internal void EditPrompt(string text)
    {
        if (MentionText.RepairEdit(PromptText, _mentionSpans, text) is { } repair)
        {
            PromptText = repair.Text;
            PromptCaretIndex = repair.Caret;
        }
        else
        {
            PromptText = text;
        }
    }

    partial void OnPromptTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value)) IsPromptWrappedMultiline = false;
        // The field moves its caret right after changing the text; until then assume the edit happened at the caret.
        var delta = value.Length - _lastPromptLength;
        _lastPromptLength = value.Length;
        _mentionCaret = Math.Clamp(PromptCaretIndex + delta, 0, value.Length);
        SyncSkillMentions(value);
        UpdateInlineStrips();
    }

    partial void OnPromptCaretIndexChanged(int value)
    {
        var caret = Math.Clamp(value, 0, PromptText.Length);
        if (_mentionCaret != caret)
        {
            _mentionCaret = caret;
            SyncSkillMentions(PromptText);
        }
        UpdateInlineStrips();
    }

    /// <summary>The <c>@</c> button: types an <c>@</c> at the caret (typing one on a phone keyboard takes a layer switch).</summary>
    [RelayCommand]
    private void StartMention()
    {
        if (!SupportsMentions) return;
        var text = PromptText;
        var caret = Math.Clamp(_mentionCaret, 0, text.Length);
        var lead = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
        PromptText = string.Concat(text.AsSpan(0, caret), lead + "@", text.AsSpan(caret));
        PromptCaretIndex = caret + lead.Length + 1;
        UpdateMentionStrip();
        ComposerFocusRequested?.Invoke();
    }

    /// <summary>Writes the chosen slash command or skill in place of the trigger query at the caret.</summary>
    [RelayCommand]
    private void InsertSlashCommand(ConversationSlashCommand? command)
    {
        if (command is null || !Composer.Commands.Contains(command)) return;
        var text = PromptText;
        var caret = Math.Clamp(_mentionCaret, 0, text.Length);
        var sigil = Composer.Commands.Any(c => c.Prefix == "$") ? '$' : (char?)null;
        if (SlashCommandText.FindQuery(text, caret, _mentionSpans, sigil) is not { } query) return;
        var inserted = SlashCommandText.ApplyInsertion(text, caret, query, command.InsertToken, [command.Name]);
        IsCommandStripOpen = false;
        PromptText = inserted.Text;
        PromptCaretIndex = inserted.Caret;
        ComposerFocusRequested?.Invoke();
    }

    private void UpdateInlineStrips()
    {
        if (Voice.IsVoiceMode)
        {
            CloseCommandStrip();
            CloseMentionStrip();
            return;
        }
        var sigil = Composer.Commands.Any(c => c.Prefix == "$") ? '$' : (char?)null;
        var slash = Composer.HasCommands ? SlashCommandText.FindQuery(PromptText, _mentionCaret, _mentionSpans, sigil) : null;
        var mentionQuery = MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans);
        if (slash is { } slashQuery && (mentionQuery is not { } mention || slashQuery.Start >= mention.Start))
        {
            CloseMentionStrip();
            FilterCommandSuggestions(slashQuery);
            return;
        }
        CloseCommandStrip();
        UpdateMentionStrip(mentionQuery);
    }

    private void FilterCommandSuggestions(SlashTriggerQuery query)
    {
        var q = query.Query.StartsWith("skill:", StringComparison.Ordinal) ? query.Query[6..] : query.Query;
        List<(int Rank, ConversationSlashCommand Command)> scored = [with(capacity: 12)];
        foreach (var command in Composer.Commands)
        {
            if (!query.IsLeading && !command.IsSkill) continue;
            var rank = q.Length == 0 ? 0
                : string.Equals(command.Name, q, StringComparison.OrdinalIgnoreCase) ? 0
                : command.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
                : command.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 2
                : command.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ? 3
                : -1;
            if (rank >= 0) scored.Add((rank, command));
        }
        _commandSuggestions.ReplaceAll(scored.OrderBy(static c => c.Rank).Take(12).Select(static c => c.Command).ToList());
        IsCommandStripOpen = CommandSuggestions.Count > 0;
    }

    private void CloseCommandStrip()
    {
        IsCommandStripOpen = false;
        if (CommandSuggestions.Count > 0) CommandSuggestions.Clear();
    }

    private void PublishMentions()
    {
        SyncSkillMentions(PromptText);
    }

    private void SyncSkillMentions(string text)
    {
        var known = Composer.Commands
            .Where(c => c.IsSkill)
            .Select(c => new MentionToken(MentionText.SkillKind, c.Name, c.InsertToken));
        var (synced, spans) = MentionText.SyncSkillTokens(text, _draftMentions, known, _mentionCaret, _mentionSpans);
        if (!_draftMentions.SequenceEqual(synced))
        {
            _draftMentions.Clear();
            foreach (var token in synced) _draftMentions.Add(token);
        }
        if (!MentionTokens.SequenceEqual(synced))
        {
            MentionTokens = synced;
            OnPropertyChanged(nameof(MentionTokens));
        }
        if (!_mentionSpans.SequenceEqual(spans)) SetProperty(ref _mentionSpans, spans, nameof(MentionSpans));
        UpdateDirectDispatchIndicator();
    }

    private void ClearMentions()
    {
        _draftMentionTargets.Clear();
        if (_draftMentions.Count == 0)
        {
            UpdateDirectDispatchIndicator();
            return;
        }
        _draftMentions.Clear();
        PublishMentions();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (_conversation is null) return;
        MobileHost.Haptic(HapticKind.Medium);
        try
        {
            await _conversation.CancelAsync(_lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task RespondAsync(ConversationPermissionOption? option)
    {
        if (_conversation is null || option is null || !option.Card.IsOpen) return;
        var card = option.Card;
        card.IsAnswering = true;
        try
        {
            await _conversation.RespondAsync(card, option.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            card.IsAnswering = false;
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
            card.IsAnswering = false;
        }
    }

    [RelayCommand]
    private static void ToggleChoice(ConversationChoice? choice)
    {
        choice?.IsSelected = !choice.IsSelected;
    }

    /// <summary>True when at least one choice is selected or non-empty free text is entered on <paramref name="card"/>.</summary>
    internal static bool HasQuestionAnswer(ConversationQuestionEntry? card)
    {
        if (card is null) return false;
        foreach (var field in card.Fields)
        {
            if (field.Choices.Any(static choice => choice.IsSelected)) return true;
            if (field.AllowFreeText && !string.IsNullOrWhiteSpace(field.FreeText)) return true;
        }
        return false;
    }

    [RelayCommand]
    private async Task SubmitQuestionAsync(ConversationQuestionEntry? card)
    {
        if (_conversation is null || card is null || !card.IsOpen) return;
        var answers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var freeText = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in card.Fields)
        {
            IReadOnlyList<string> picked = [.. field.Choices.Where(choice => choice.IsSelected).Select(choice => choice.Id)];
            if (picked.Count > 0) answers[field.Id] = picked;
            if (field.AllowFreeText && !string.IsNullOrWhiteSpace(field.FreeText)) freeText[field.Id] = field.FreeText.Trim();
        }
        if (answers.Count == 0 && freeText.Count == 0) return;
        card.IsAnswering = true;
        try
        {
            await _conversation.AnswerAsync(card, answers, freeText, _lifetime.Token);
        }
        catch (IOException e)
        {
            card.IsAnswering = false;
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
            card.IsAnswering = false;
        }
    }

    [RelayCommand]
    private static void ToggleWork(ConversationAssistantEntry? entry)
    {
        if (entry is { CanExpandWork: true }) entry.IsWorkExpanded = !entry.IsWorkExpanded;
    }

    [RelayCommand]
    private static void ToggleWorkStep(ConversationWorkStep? step)
    {
        if (step is { CanExpand: true }) step.IsExpanded = !step.IsExpanded;
    }

    [RelayCommand]
    private static void ToggleThought(ConversationAssistantEntry? entry)
    {
        entry?.IsThoughtExpanded = !entry.IsThoughtExpanded;
    }

    [RelayCommand]
    private static void ToggleTool(ConversationTool? tool)
    {
        if (tool is { HasDetails: true }) tool.IsExpanded = !tool.IsExpanded;
    }

    [RelayCommand]
    private void ToggleTaskList()
    {
        if (!HasTasks) return;
        IsTaskListExpanded = !IsTaskListExpanded;
        if (IsTaskListExpanded && IsQueueExpanded) IsQueueExpanded = false;
    }

    [RelayCommand]
    private void ToggleQueueExpanded()
    {
        if (!HasQueued) return;
        IsQueueExpanded = !IsQueueExpanded;
        if (IsQueueExpanded && IsTaskListExpanded) IsTaskListExpanded = false;
    }

    [RelayCommand]
    private async Task SendQueuedNowAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.SendNow, item.Id, _lifetime.Token);
            ScrollToBottomRequested?.Invoke();
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task MoveQueuedUpAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null || !item.CanMoveUp) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.MoveUp, item.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task MoveQueuedDownAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null || !item.CanMoveDown) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.MoveDown, item.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task EditQueuedAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null) return;
        var text = item.Text;
        var attachments = item.Attachments.ToList();
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.Remove, item.Id, _lifetime.Token);
            if (!string.IsNullOrWhiteSpace(text))
            {
                PromptText = string.IsNullOrWhiteSpace(PromptText) ? text : $"{PromptText.TrimEnd()}\n{text}";
                PromptCaretIndex = PromptText.Length;
            }
            foreach (var attachmentPath in attachments)
            {
                if (string.IsNullOrWhiteSpace(attachmentPath)) continue;
                var restored = _recentQueuedAttachments.GetValueOrDefault(attachmentPath);
                var remotePath = restored?.RemotePath ?? attachmentPath;
                if (PendingAttachments.Any(a => string.Equals(a.RemotePath, remotePath, StringComparison.Ordinal))) continue;
                if (restored is not null)
                {
                    PendingAttachments.Add(restored);
                    continue;
                }
                var name = Path.GetFileName(attachmentPath);
                if (string.IsNullOrWhiteSpace(name)) name = attachmentPath;
                var isImage = MobileFileLinks.IsImageExtension(name) || ClipboardImages.ImageExtension(name) is not null;
                PendingAttachments.Add(new ConversationAttachmentItem(name, remotePath, isImage));
            }
            IsQueueExpanded = false;
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task RemoveQueuedAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.Remove, item.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [ObservableProperty] public partial bool IsClearQueueConfirmOpen { get; set; }
    public string ClearQueueConfirmBody => MobileLangResources.Format(MobileLangResourceKind.ConversationQueueClearConfirmBody, QueuedPrompts.Count);

    [RelayCommand]
    private void RequestClearQueued()
    {
        if (_conversation is null || !HasQueued) return;
        OnPropertyChanged(nameof(ClearQueueConfirmBody));
        IsClearQueueConfirmOpen = true;
    }

    [RelayCommand]
    private async Task ClearQueuedAsync()
    {
        IsClearQueueConfirmOpen = false;
        if (_conversation is null || !HasQueued) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.Clear, null, _lifetime.Token);
            IsQueueExpanded = false;
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal void CollapseTaskList()
    {
        if (IsTaskListExpanded) IsTaskListExpanded = false;
    }

    [RelayCommand]
    private void OpenComposerSettings()
    {
        ModelSearchQuery = "";
        ViewingAgentId = EffectiveAgentId;
        SyncComposerSheetState();
        if (!IsComposerSettingsOpen)
        {
            IsComposerSettingsOpen = true;
        }
        else
        {
            RebuildAgentTabs();
            RebuildFilteredModels();
        }
    }

    [RelayCommand]
    private async Task SelectAgentTabAsync(ComposerAgentTabViewModel? tab)
    {
        if (tab is null || IsSwitchingAgent) return;
        ViewingAgentId = tab.Id;
        ModelSearchQuery = "";
        RebuildAgentTabs();
        RebuildFilteredModels();
        OnPropertyChanged(nameof(HasViewingModels));
        OnPropertyChanged(nameof(ShowModelSearch));
        if (IsPreviewingOtherAgent && !HasViewingModels)
        {
            await SwitchAgentCoreAsync(tab.Id, targetModelId: null);
        }
    }

    [RelayCommand]
    private async Task SwitchToViewingAgentAsync()
    {
        if (!IsPreviewingOtherAgent || IsSwitchingAgent || string.IsNullOrWhiteSpace(ViewingAgentId)) return;
        await SwitchAgentCoreAsync(ViewingAgentId!, targetModelId: null);
    }

    [RelayCommand]
    private async Task SelectModelRowAsync(ComposerModelRowViewModel? row)
    {
        if (row is null || IsSwitchingAgent) return;
        if (IsPreviewingOtherAgent && !string.IsNullOrWhiteSpace(ViewingAgentId))
        {
            await SwitchAgentCoreAsync(ViewingAgentId!, row.Id);
            return;
        }
        await SelectOptionAsync(new ConversationOptionChoice(ConversationOptionKind.Model, row.Id));
        SyncComposerSheetState();
    }

    private async Task SwitchAgentCoreAsync(string targetAgentId, string? targetModelId)
    {
        if (_conversation is null || !_conversation.SupportsAgentSwitch || string.IsNullOrWhiteSpace(targetAgentId)) return;
        IsSwitchingAgent = true;
        try
        {
            await _conversation.SwitchAgentAsync(targetAgentId, targetModelId, carryContext: true, _lifetime.Token);
            ViewingAgentId = targetAgentId;
            IsComposerSettingsOpen = false;
            SyncComposerSheetState();
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsSwitchingAgent = false;
        }
    }

    [RelayCommand]
    private async Task ResetModeAsync()
    {
        var options = EffectivePermissionOptions;
        if (options.Count == 0) return;
        await SelectOptionAsync(new ConversationOptionChoice(EffectivePermissionOptionKind, options[0].Id));
    }

    [RelayCommand]
    private void OpenModelPicker() => RequestPicker(ConversationOptionKind.Model, MobileLangResourceKind.ConversationModel);

    [RelayCommand]
    private void OpenModePicker() => RequestPicker(EffectivePermissionOptionKind, MobileLangResourceKind.ConversationMode);

    [RelayCommand]
    private void OpenEffortPicker() => RequestPicker(ConversationOptionKind.Effort, MobileLangResourceKind.ConversationEffort);

    [RelayCommand]
    private async Task SelectOptionAsync(ConversationOptionChoice? choice)
    {
        if (_conversation is null || choice is null) return;
        try
        {
            await _conversation.SetOptionAsync(choice.Kind, choice.Value, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MobileHost.Backgrounded -= OnAppBackgrounded;
        MobileHost.Foregrounded -= OnAppForegrounded;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        _workspace.ResumingChanged -= OnWorkspaceResumingChanged;
        Voice.PropertyChanged -= OnVoicePropertyChanged;
        Voice.Dispose();
        StopStatusPhraseTimer();
        StopBusyRetry();
        _lifetime.Cancel();
        _lifetime.Dispose();
        PendingAttachments.CollectionChanged -= OnPendingAttachmentsChanged;
        Quotes.CollectionChanged -= OnQuotesChanged;
        Session.PropertyChanged -= OnSessionChanged;
        WorkspaceMenu.Dispose();
        DetachConversation();
    }

    private async Task OpenAsync()
    {
        if (_isOpening || _disposed) return;
        _isOpening = true;
        _openError = null;
        NotifyState();
        try
        {
            var opened = await _workspace.OpenConversationAsync(Session, _lifetime.Token);
            if (_disposed)
            {
                opened.Dispose();
                return;
            }
            AttachConversation(opened);
        }
        catch (ConversationBusyException e)
        {
            if (!_disposed)
            {
                _busyText = e.Message;
                NotifyState();
                StartBusyRetry();
            }
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                StopBusyRetry();
                _openError = e.Message;
                Actions.ShowNotice(e.Message);
                NotifyState();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _isOpening = false;
        }
    }

    private void StartBusyRetry()
    {
        if (_busyRetryTimer is not null || !UiDispatcher.IsAttached || _isCovered || MobileHost.IsBackgrounded) return;
        _busyRetryTimer = new UiTimer(ConversationBusyException.RetryDelay, () => OpenAsync().SafeFireAndForget("CONV"));
        _busyRetryTimer.Start();
    }

    private void StopBusyRetry()
    {
        _busyText = null;
        PauseBusyRetry();
    }

    private void PauseBusyRetry()
    {
        _busyRetryTimer?.Dispose();
        _busyRetryTimer = null;
    }

    private void AttachConversation(RemoteConversation conversation)
    {
        DetachConversation();
        StopBusyRetry();
        _conversation = conversation;
        _openError = null;
        _visibleTailLimit = InitialVisibleEntries;
        Entries = conversation.Entries;
        Tasks = conversation.Tasks;
        QueuedPrompts = conversation.QueuedPrompts;
        Composer = conversation.Composer;
        SyncDisplayedEntries();
        conversation.PropertyChanged += OnConversationChanged;
        conversation.Entries.CollectionChanged += OnEntriesChanged;
        conversation.Tasks.CollectionChanged += OnTasksChanged;
        conversation.QueuedPrompts.CollectionChanged += OnQueuedPromptsChanged;
        conversation.Composer.PropertyChanged += OnComposerChanged;
        UpdateInlineStrips();
        WatchTasks();
        OnPropertyChanged(nameof(Conversation));
        NotifyState();
        SyncComposerSheetState();
        TryApplyPreferredFullAccessMode();
        NotifyTaskState();
        NotifyQueueState();
        ScrollToBottomRequested?.Invoke();
    }

    private void DetachConversation()
    {
        if (_conversation is null) return;
        _conversation.PropertyChanged -= OnConversationChanged;
        _conversation.Entries.CollectionChanged -= OnEntriesChanged;
        _conversation.Tasks.CollectionChanged -= OnTasksChanged;
        _conversation.QueuedPrompts.CollectionChanged -= OnQueuedPromptsChanged;
        _conversation.Composer.PropertyChanged -= OnComposerChanged;
        ClearWatchedTasks();
        _conversation.Dispose();
        _conversation = null;
        if (DisplayedEntries.Count > 0) DisplayedEntries.Clear();
        NotifyWindowState();
    }

    private void RequestPicker(ConversationOptionKind kind, MobileLangResourceKind title)
    {
        var (options, current) = Composer.Of(kind);
        if (options.Count == 0) return;
        OptionPickerRequested?.Invoke(kind, Text(title), options, current);
    }

    private void OnConversationChanged(object? sender, PropertyChangedEventArgs e)
    {
        NotifyState();
        if (e.PropertyName is nameof(RemoteConversation.AgentId) or nameof(RemoteConversation.AgentName))
        {
            if (!IsComposerSettingsOpen) ViewingAgentId = EffectiveAgentId;
            SyncComposerSheetState();
        }
        if (e.PropertyName is nameof(RemoteConversation.State) or nameof(RemoteConversation.ErrorText))
        {
            TimelineChanged?.Invoke();
        }
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 } && Entries.Count > _visibleTailLimit)
        {
            // Keep already-mounted earlier entries stable while new messages stream in at the tail.
            _visibleTailLimit += e.NewItems.Count;
        }
        SyncDisplayedEntries();
        OnPropertyChanged(nameof(IsEmpty));
        TimelineChanged?.Invoke();
    }

    private void SyncDisplayedEntries()
    {
        var total = Entries.Count;
        var limit = Math.Max(InitialVisibleEntries, _visibleTailLimit);
        var start = Math.Max(0, total - limit);
        var target = new List<ConversationEntry>(total - start);
        for (var i = start; i < total; i++)
        {
            target.Add(Entries[i]);
        }
        MobileCollectionSync.SyncByReference(DisplayedEntries, target);
        NotifyWindowState();
    }

    private void NotifyWindowState()
    {
        OnPropertyChanged(nameof(HiddenEarlierCount));
        OnPropertyChanged(nameof(HasHiddenEarlier));
        OnPropertyChanged(nameof(ShowEarlierServerNotice));
        OnPropertyChanged(nameof(ShowLoadEarlier));
        OnPropertyChanged(nameof(LoadEarlierVisibleText));
    }

    private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        WatchTasks();
        if (!HasTasks && IsTaskListExpanded) IsTaskListExpanded = false;
        NotifyTaskState();
    }

    private void OnQueuedPromptsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!HasQueued && IsQueueExpanded) IsQueueExpanded = false;
        NotifyQueueState();
    }

    private void NotifyQueueState()
    {
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(HasQueuedDetails));
        OnPropertyChanged(nameof(ShowQueueLegacyHint));
        OnPropertyChanged(nameof(FirstQueuedPreview));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
        OnPropertyChanged(nameof(QueuedText));
        NotifyPromptSuggestionPresentationChanged();
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e) => NotifyTaskState();

    private void WatchTasks()
    {
        var current = Tasks.ToHashSet();
        foreach (var gone in _watchedTasks.Where(t => !current.Contains(t)).ToList())
        {
            gone.PropertyChanged -= OnTaskPropertyChanged;
            _watchedTasks.Remove(gone);
        }
        foreach (var task in current)
        {
            if (_watchedTasks.Add(task)) task.PropertyChanged += OnTaskPropertyChanged;
        }
    }

    private void ClearWatchedTasks()
    {
        foreach (var task in _watchedTasks) task.PropertyChanged -= OnTaskPropertyChanged;
        _watchedTasks.Clear();
    }

    private void NotifyTaskState()
    {
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(HasRunningTasks));
        OnPropertyChanged(nameof(HasFailedTasks));
        OnPropertyChanged(nameof(IsAllTasksCompleted));
        OnPropertyChanged(nameof(IsTasksIdlePending));
        OnPropertyChanged(nameof(TaskProgressPercent));
        OnPropertyChanged(nameof(TaskRatioText));
        OnPropertyChanged(nameof(TaskTrayHeadline));
    }

    private void OnComposerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConversationComposer.PromptSuggestion) or nameof(ConversationComposer.HasPromptSuggestion))
        {
            NotifyPromptSuggestionPresentationChanged();
            return;
        }
        SyncComposerSheetState();
        TryApplyPreferredFullAccessMode();
        if (e.PropertyName is null)
        {
            NotifyPromptSuggestionPresentationChanged();
        }
        if (e.PropertyName is not (null or nameof(ConversationComposer.Commands) or nameof(ConversationComposer.HasCommands))) return;
        SyncSkillMentions(PromptText);
        UpdateInlineStrips();
    }

    private void TryApplyPreferredFullAccessMode()
    {
        var options = EffectivePermissionOptions;
        if (!_preferFullAccessDefault || _appliedFullAccessDefault || _conversation is null || options.Count == 0)
        {
            return;
        }

        ConversationOption? fullOption = null;
        foreach (var option in options)
        {
            if (IsFullAccessModeId(option.Id))
            {
                fullOption = option;
                break;
            }
        }
        if (fullOption is null) return;

        _appliedFullAccessDefault = true;
        if (!string.Equals(EffectivePermissionValue, fullOption.Id, StringComparison.OrdinalIgnoreCase))
        {
            _ = SelectOptionAsync(new ConversationOptionChoice(EffectivePermissionOptionKind, fullOption.Id));
        }
    }

    private static bool IsFullAccessModeId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Trim().ToLowerInvariant() switch
        {
            PermissionModes.Full or "bypasspermissions" or "bypass" or "full_access" or "full-access" or "yolo" or "dangerously-skip-permissions" => true,
            _ => false,
        };

    private static SvgDocument ResolvePermissionModeIcon(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return ArcIcons.Lock;
        return id.Trim().ToLowerInvariant() switch
        {
            PermissionModes.Default or "ask" or "confirm" or "safe" => ArcIcons.Lock,
            "acceptedits" or "accept-edits" or "accept_edits" or "auto-edit" or "auto_edit" or "autoedit" or "edit" => ArcIcons.Pencil,
            PermissionModes.Plan or "read-only" or "read_only" or "readonly" or "architect" => ArcIcons.FileText,
            PermissionModes.Auto or "auto-approve" or "auto_approve" => ArcIcons.ShieldCheck,
            "dontask" or "dont-ask" or "dont_ask" => ArcIcons.Shield,
            PermissionModes.Full or "bypasspermissions" or "bypass" or "full_access" or "full-access" or "yolo" or "dangerously-skip-permissions" => ArcIcons.EyeOff,
            _ => ArcIcons.Shield,
        };
    }

    private void OnVoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VoiceComposerViewModel.IsVoiceMode))
        {
            if (Voice.IsVoiceMode)
            {
                IsExpandedComposerOpen = false;
                CloseCommandStrip();
            }
            OnPropertyChanged(nameof(ShowInlineModelTrigger));
            OnPropertyChanged(nameof(ShowInlinePermissionTrigger));
            OnPropertyChanged(nameof(IsPromptMultiline));
            OnPropertyChanged(nameof(ShowComposerStop));
            OnPropertyChanged(nameof(ShowComposerSend));
            OnPropertyChanged(nameof(ShowActiveTurnDraftActions));
            NotifyPromptSuggestionPresentationChanged();
        }
        else if (e.PropertyName == nameof(VoiceComposerViewModel.IsSupported))
        {
            OnPropertyChanged(nameof(CanOpenPlusMenu));
            OnPropertyChanged(nameof(IsPlusButtonEnabled));
        }
    }

    private void SyncComposerSheetState()
    {
        var nextEffortLabels = Composer.Efforts.Select(e => e.Label).ToList();
        if (!_effortStepLabels.SequenceEqual(nextEffortLabels, StringComparer.Ordinal))
        {
            _effortStepLabels = nextEffortLabels;
            OnPropertyChanged(nameof(EffortStepLabels));
        }

        _syncingComposerSheet = true;
        try
        {
            if (Composer.Efforts.Count > 0)
            {
                var idx = 0;
                for (var i = 0; i < Composer.Efforts.Count; i++)
                {
                    if (string.Equals(Composer.Efforts[i].Id, Composer.Effort, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                EffortSliderIndex = idx;
            }
            else
            {
                EffortSliderIndex = 0;
            }

            var permOptions = EffectivePermissionOptions;
            var permValue = EffectivePermissionValue;
            if (permOptions.Count > 0)
            {
                var idx = 0;
                for (var i = 0; i < permOptions.Count; i++)
                {
                    if (string.Equals(permOptions[i].Id, permValue, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                SelectedModeIndex = idx;
            }
            else
            {
                SelectedModeIndex = -1;
            }
        }
        finally
        {
            _syncingComposerSheet = false;
        }

        if (IsComposerSettingsOpen)
        {
            RebuildAgentTabs();
            RebuildFilteredModels();
        }
        OnPropertyChanged(nameof(EffectiveAgentId));
        OnPropertyChanged(nameof(EffectiveAgentName));
        OnPropertyChanged(nameof(CanSwitchAgent));
        OnPropertyChanged(nameof(IsPreviewingOtherAgent));
        OnPropertyChanged(nameof(PreviewingAgentName));
        OnPropertyChanged(nameof(SwitchToPreviewAgentLabel));
        OnPropertyChanged(nameof(ShowEffortAndModeInSheet));
        OnPropertyChanged(nameof(HasViewingModels));
        OnPropertyChanged(nameof(ShowComposerTopRow));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(CompactModelLabel));
        OnPropertyChanged(nameof(CompactEffortLabel));
        OnPropertyChanged(nameof(HasCompactEffortLabel));
        OnPropertyChanged(nameof(HasActiveModeBadge));
        OnPropertyChanged(nameof(HasEffectivePermissions));
        OnPropertyChanged(nameof(ShowInlinePermissionTrigger));
        OnPropertyChanged(nameof(ShowExpandedPermissionTrigger));
        OnPropertyChanged(nameof(IsPermissionDanger));
        OnPropertyChanged(nameof(PermissionModeIcon));
        OnPropertyChanged(nameof(PermissionModeAccessibilityName));
        OnPropertyChanged(nameof(ShowInlineModelTrigger));
        OnPropertyChanged(nameof(ShowModelSearch));
        OnPropertyChanged(nameof(ModeOptionLabels));
        OnPropertyChanged(nameof(EffortSliderHint));
    }

    private IReadOnlyList<ConversationSwitchableAgent> ResolveAvailableSwitchableAgents()
    {
        if (_conversation?.SupportsAgentSwitch != true) return [];
        var currentId = EffectiveAgentId;
        if (Composer.SwitchableAgents.Count > 0)
        {
            List<ConversationSwitchableAgent> list = [.. Composer.SwitchableAgents];
            if (!string.IsNullOrWhiteSpace(currentId)
                && !list.Any(a => string.Equals(a.Id, currentId, StringComparison.OrdinalIgnoreCase)))
            {
                list.Insert(0, new ConversationSwitchableAgent(
                    Id: currentId!,
                    Name: string.IsNullOrWhiteSpace(EffectiveAgentName) ? currentId! : EffectiveAgentName,
                    Subtitle: null,
                    IsCurrent: true,
                    Models: Composer.Models,
                    Efforts: Composer.Efforts));
            }
            return list;
        }

        // Fallback to host's ACP-capable agent catalog when host supports acp.switchAgent without snapshot SwitchableAgents.
        List<ConversationSwitchableAgent> fromHost = [];
        foreach (var agent in Session.Project.Host.Agents)
        {
            if (!agent.SupportsAcp) continue;
            var isCurrent = string.Equals(agent.Id, currentId, StringComparison.OrdinalIgnoreCase);
            List<ConversationOption> models = [];
            HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var modelId in agent.Models)
            {
                if (!string.IsNullOrWhiteSpace(modelId) && seen.Add(modelId))
                {
                    models.Add(new ConversationOption(modelId, modelId));
                }
            }
            if (agent.Providers is not null)
            {
                foreach (var provider in agent.Providers)
                {
                    foreach (var providerModel in provider.Models)
                    {
                        if (!string.IsNullOrWhiteSpace(providerModel.Id) && seen.Add(providerModel.Id))
                        {
                            var label = string.IsNullOrWhiteSpace(providerModel.Label) ? providerModel.Id : providerModel.Label;
                            models.Add(new ConversationOption(providerModel.Id, label, provider.Name));
                        }
                    }
                }
            }
            fromHost.Add(new ConversationSwitchableAgent(
                Id: agent.Id,
                Name: agent.Name,
                Subtitle: null,
                IsCurrent: isCurrent,
                Models: isCurrent && Composer.Models.Count > 0 ? Composer.Models : models,
                Efforts: isCurrent && Composer.Efforts.Count > 0
                    ? Composer.Efforts
                    : [.. agent.Efforts.Select(static e => new ConversationOption(e, e))]));
        }
        return fromHost;
    }

    private IReadOnlyList<ConversationOption> ResolveViewingModels()
    {
        if (!IsPreviewingOtherAgent) return Composer.Models;
        var match = ResolveAvailableSwitchableAgents()
            .FirstOrDefault(a => string.Equals(a.Id, ViewingAgentId, StringComparison.OrdinalIgnoreCase));
        return match?.Models ?? [];
    }

    private void RebuildAgentTabs()
    {
        var agents = ResolveAvailableSwitchableAgents();
        if (agents.Count <= 1)
        {
            if (_switchableAgentTabs.Count > 0) _switchableAgentTabs.Clear();
            return;
        }

        var runningId = EffectiveAgentId;
        var selectedId = !string.IsNullOrWhiteSpace(ViewingAgentId)
            && agents.Any(a => string.Equals(a.Id, ViewingAgentId, StringComparison.OrdinalIgnoreCase))
            ? ViewingAgentId
            : runningId;
        List<ComposerAgentTabViewModel> tabs = [with(capacity: agents.Count)];
        foreach (var agent in agents)
        {
            var isRunning = string.Equals(agent.Id, runningId, StringComparison.OrdinalIgnoreCase);
            var isSelected = string.Equals(agent.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            tabs.Add(new ComposerAgentTabViewModel(agent.Id, agent.Name, isRunning, isSelected));
        }
        _switchableAgentTabs.ReplaceAll(tabs);
    }

    private void RebuildFilteredModels()
    {
        var query = ModelSearchQuery.Trim();
        var models = ResolveViewingModels();
        var previewingOther = IsPreviewingOtherAgent;
        var modelAgentId = previewingOther ? ViewingAgentId : EffectiveAgentId;
        var currentId = previewingOther ? null : (Composer.Model ?? Composer.Models.FirstOrDefault()?.Id);
        List<ComposerModelRowViewModel> next = [with(capacity: models.Count)];
        foreach (var option in models)
        {
            if (query.Length > 0
                && !option.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !option.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && (option.Detail is null || !option.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var iconKey = ModelIcons.KeyFor(option.Id, option.Label, option.Detail, modelAgentId);
            next.Add(new ComposerModelRowViewModel(
                option.Id,
                option.Label,
                option.Detail,
                iconKey,
                !previewingOther && string.Equals(option.Id, currentId, StringComparison.Ordinal)));
        }
        _filteredModelItems.ReplaceAll(next);
    }

    private static string FormatCompactModelName(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var trimmed = label.Trim();
        // Strip verbose vendor prefixes so narrow mobile inline pills read cleanly like "4 Neon" / "Opus 4.6".
        ReadOnlySpan<string> prefixes = ["Gemini ", "Claude ", "OpenAI ", "Anthropic ", "DeepSeek "];
        foreach (var prefix in prefixes)
        {
            if (trimmed.Length > prefix.Length + 2 && trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..].TrimStart();
                break;
            }
        }
        var paren = trimmed.IndexOf('(');
        if (paren > 3) trimmed = trimmed[..paren].TrimEnd();
        return trimmed;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RemoteSession.Title):
                OnPropertyChanged(nameof(Title));
                break;
            case nameof(RemoteSession.WorkspaceBranch):
                OnPropertyChanged(nameof(Location));
                break;
        }
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsLoaded));
        OnPropertyChanged(nameof(SupportsMentions));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(IsWaiting));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(IsWaitingForComputer));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(HasStatusPill));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(ShowEarlierServerNotice));
        OnPropertyChanged(nameof(ShowLoadEarlier));
        OnPropertyChanged(nameof(LoadingHeadline));
        OnPropertyChanged(nameof(ShowInitialLoading));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(HasQueuedDetails));
        OnPropertyChanged(nameof(ShowQueueLegacyHint));
        OnPropertyChanged(nameof(FirstQueuedPreview));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
        OnPropertyChanged(nameof(QueuedText));
        if (!HasQueued && IsQueueExpanded) IsQueueExpanded = false;
        OnPropertyChanged(nameof(CanAttach));
        OnPropertyChanged(nameof(CanOpenPlusMenu));
        OnPropertyChanged(nameof(IsPlusButtonEnabled));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerStop));
        OnPropertyChanged(nameof(ShowComposerReconnect));
        OnPropertyChanged(nameof(ShowComposerSend));
        OnPropertyChanged(nameof(CanSendNow));
        OnPropertyChanged(nameof(ShowActiveTurnDraftActions));
        NotifyPromptSuggestionPresentationChanged();
        WorkspaceMenu.UpdateLiveStatus(IsWorking, IsWaiting, IsError, ShowSpinner, HasStatusPill ? StatusText : null);
        EnsureStatusPhraseTimer();
    }

    internal void OnCovered()
    {
        if (_disposed || _isCovered) return;
        _isCovered = true;
        StopStatusPhraseTimer();
        PauseBusyRetry();
        Voice.Abort();
    }

    internal void OnRevealed()
    {
        if (_disposed || !_isCovered) return;
        _isCovered = false;
        EnsureStatusPhraseTimer();
        if (_conversation is null && _busyText is not null && !MobileHost.IsBackgrounded)
        {
            OpenAsync().SafeFireAndForget("CONV");
        }
    }

    private void OnAppBackgrounded() => UiDispatcher.Post(() =>
    {
        StopStatusPhraseTimer();
        PauseBusyRetry();
        // A call came in or the app was left mid-sentence: nothing half-heard goes anywhere.
        Voice.Abort();
    });

    private void OnAppForegrounded() => UiDispatcher.Post(() =>
    {
        EnsureStatusPhraseTimer();
        if (!_disposed && !_isCovered && _conversation is null && _busyText is not null) OpenAsync().SafeFireAndForget("CONV");
    });

    private void OnPreferencesChanged()
    {
        if (_disposed) return;
        if (UiDispatcher.CheckAccess())
        {
            OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
            return;
        }
        UiDispatcher.Post(() =>
        {
            if (!_disposed) OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
        });
    }

    private void OnWorkspaceResumingChanged(bool resuming) => UiDispatcher.Post(() =>
    {
        if (!_disposed) IsResuming = resuming;
    });

    private void EnsureStatusPhraseTimer()
    {
        if (_disposed || !UiDispatcher.IsAttached || !UiDispatcher.CheckAccess()) return;
        var need = IsWorking && !_isCovered && !MobileHost.IsBackgrounded;
        if (need && _statusPhraseTimer is null)
        {
            _statusPhraseTimer = new UiTimer { Interval = TimeSpan.FromSeconds(4) };
            _statusPhraseTimer.Tick += OnStatusPhraseTick;
            _statusPhraseTimer.Start();
        }
        else if (!need && _statusPhraseTimer is not null)
        {
            StopStatusPhraseTimer();
        }
    }

    private void StopStatusPhraseTimer()
    {
        if (_statusPhraseTimer is null) return;
        _statusPhraseTimer.Stop();
        _statusPhraseTimer.Tick -= OnStatusPhraseTick;
        _statusPhraseTimer = null;
    }

    private void OnStatusPhraseTick()
    {
        if (_disposed || !IsWorking)
        {
            StopStatusPhraseTimer();
            return;
        }
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (Entries[i] is ConversationAssistantEntry { IsStreaming: true } active)
            {
                active.AdvanceLiveStatus();
                break;
            }
        }
    }

    private static string LinkName(HostLink link) => Text(link switch
    {
        HostLink.Lan => MobileLangResourceKind.LinkLan,
        HostLink.Relay => MobileLangResourceKind.LinkRelay,
        _ => MobileLangResourceKind.LinkOffline,
    });

    private static string Text(MobileLangResourceKind kind) => MobileLangResources.Get(kind);
}
