using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Bots;

public sealed partial class BotGroupThreadTabViewModel(
    string? threadId,
    string label,
    bool isSelected,
    Func<string?, Task> select) : ObservableObject
{
    public string? ThreadId { get; } = threadId;
    public string Label { get; } = label;
    public bool IsSelected { get; } = isSelected;

    [RelayCommand]
    private Task SelectAsync() => select(ThreadId);
}

public sealed partial class BotGroupTargetChipViewModel(
    string botId,
    string botName,
    string botColor,
    bool isSelected,
    Func<string, Task> select,
    string? botIcon = null,
    RemoteBot? bot = null) : ObservableObject
{
    public string BotId { get; } = botId;
    public string BotName { get; } = botName;
    public string BotColor { get; } = botColor;
    public string? BotIcon { get; } = botIcon;
    public RemoteBot? Bot { get; } = bot;
    public string Initial { get; } = botName.Length > 0 ? botName[..1].ToUpperInvariant() : "B";
    public UiBrush AvatarBrush { get; } = BotUiHelpers.ParseBrush(botColor, "#5B5BD6");
    public bool IsSelected { get; } = isSelected;

    [RelayCommand]
    private Task SelectAsync() => select(BotId);
}

public sealed partial class BotGroupMentionCandidateViewModel(
    string botId,
    string botName,
    string botColor,
    Action<string> select,
    string? botIcon = null,
    RemoteBot? bot = null) : ObservableObject
{
    public string BotId { get; } = botId;
    public string BotName { get; } = botName;
    public string BotColor { get; } = botColor;
    public string? BotIcon { get; } = botIcon;
    public RemoteBot? Bot { get; } = bot;
    public string Initial { get; } = botName.Length > 0 ? botName[..1].ToUpperInvariant() : "B";
    public UiBrush AvatarBrush { get; } = BotUiHelpers.ParseBrush(botColor, "#5B5BD6");

    [RelayCommand]
    private void Select() => select(BotName);
}

public sealed partial class BotGroupTurnCardViewModel : ObservableObject
{
    private readonly Action<string> _replyAt;
    private string _botColor = "";

    public BotGroupTurnCardViewModel(RemoteBotGroupTurn turn, Action<string> replyAt)
    {
        Turn = turn;
        _replyAt = replyAt;
        AvatarBrush = BotUiHelpers.ParseBrush(turn.BotColor, "#5B5BD6");
        _botColor = turn.BotColor;
        Apply(turn);
    }

    public RemoteBotGroupTurn Turn { get; private set; }
    [ObservableProperty] public partial string BotId { get; private set; } = "";
    [ObservableProperty] public partial string BotName { get; private set; } = "";
    [ObservableProperty] public partial string BotColor { get; private set; } = "#5B5BD6";
    [ObservableProperty] public partial string? BotIcon { get; private set; }
    [ObservableProperty] public partial string Initial { get; private set; } = "B";
    [ObservableProperty] public partial UiBrush AvatarBrush { get; private set; }
    [ObservableProperty] public partial bool IsQueued { get; private set; }
    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial bool IsCompleted { get; private set; }
    [ObservableProperty] public partial bool IsStopped { get; private set; }
    [ObservableProperty] public partial bool IsFailed { get; private set; }
    [ObservableProperty] public partial bool HasStatusPill { get; private set; }
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string BodyText { get; private set; } = "";
    [ObservableProperty] public partial bool HasBody { get; private set; }
    [ObservableProperty] public partial string ErrorText { get; private set; } = "";
    [ObservableProperty] public partial bool HasError { get; private set; }
    [ObservableProperty] public partial string TimeText { get; private set; } = "";

    /// <summary>Updates this turn card in-place so streaming refreshes do not tear down or rebuild the Markdown view.</summary>
    public bool Update(RemoteBotGroupTurn turn)
    {
        if (Equals(Turn, turn))
        {
            Turn = turn;
            return false;
        }
        Apply(turn);
        return true;
    }

    private void Apply(RemoteBotGroupTurn turn)
    {
        Turn = turn;
        BotId = turn.BotId;
        BotName = turn.BotName;
        BotColor = string.IsNullOrWhiteSpace(turn.BotColor) ? "#5B5BD6" : turn.BotColor;
        BotIcon = turn.BotIcon;
        Initial = turn.BotName.Length > 0 ? turn.BotName[..1].ToUpperInvariant() : "B";
        if (!string.Equals(_botColor, turn.BotColor, StringComparison.Ordinal))
        {
            _botColor = turn.BotColor;
            AvatarBrush = BotUiHelpers.ParseBrush(turn.BotColor, "#5B5BD6");
        }
        IsQueued = turn.IsQueued;
        IsRunning = turn.IsRunning;
        IsCompleted = turn.IsCompleted;
        IsStopped = turn.IsStopped;
        IsFailed = turn.IsFailed;
        HasStatusPill = !IsCompleted;
        StatusText = turn.Status.ToLowerInvariant() switch
        {
            "running" => MobileLangResources.Get(MobileLangResourceKind.BotGroupsTurnRunning),
            "queued" => MobileLangResources.Get(MobileLangResourceKind.BotGroupsTurnQueued),
            "stopped" => MobileLangResources.Get(MobileLangResourceKind.BotGroupsTurnStopped),
            "failed" => MobileLangResources.Get(MobileLangResourceKind.BotGroupsTurnFailed),
            _ => "",
        };
        var body = !string.IsNullOrWhiteSpace(turn.Reply)
            ? turn.Reply!
            : !string.IsNullOrWhiteSpace(turn.StreamingPreview)
                ? turn.StreamingPreview!
                : "";
        BodyText = body;
        HasBody = body.Length > 0;
        ErrorText = turn.Error ?? "";
        HasError = !string.IsNullOrWhiteSpace(turn.Error);
        TimeText = BotUiHelpers.FormatRelativeTime(turn.CompletedAt ?? turn.CreatedAt);
    }

    [RelayCommand]
    private void ReplyAt() => _replyAt(BotName);
}

public sealed partial class BotGroupEntryItemViewModel : ObservableObject
{
    private readonly Func<string, Task> _continueHandoff;

    public BotGroupEntryItemViewModel(
        RemoteBotGroupEntry entry,
        Action<string> replyAt,
        Func<string, Task> continueHandoff)
    {
        Entry = entry;
        _continueHandoff = continueHandoff;
        Apply(entry, replyAt);
    }

    public RemoteBotGroupEntry Entry { get; private set; }
    [ObservableProperty] public partial bool IsOwner { get; private set; }
    [ObservableProperty] public partial bool IsMentionHandoff { get; private set; }
    [ObservableProperty] public partial bool IsHopLimitPause { get; private set; }
    [ObservableProperty] public partial string AuthorLabel { get; private set; } = "";
    [ObservableProperty] public partial string Text { get; private set; } = "";
    [ObservableProperty] public partial string TimeText { get; private set; } = "";
    public ObservableCollection<BotGroupTurnCardViewModel> Turns { get; } = [];
    [ObservableProperty] public partial bool HasTurns { get; private set; }

    /// <summary>Updates this entry and its turn cards in-place so streaming deltas preserve existing visual instances.</summary>
    public bool Update(RemoteBotGroupEntry entry, Action<string> replyAt)
    {
        if (Entry.HasSameContent(entry))
        {
            Entry = entry;
            return false;
        }
        Apply(entry, replyAt);
        return true;
    }

    private void Apply(RemoteBotGroupEntry entry, Action<string> replyAt)
    {
        Entry = entry;
        IsOwner = entry.IsOwner;
        IsMentionHandoff = !entry.IsOwner && entry.IsMentionHandoff && !entry.PausedByHopLimit;
        IsHopLimitPause = entry.PausedByHopLimit;
        AuthorLabel = entry.IsOwner
            ? MobileLangResources.Get(MobileLangResourceKind.BotGroupsYou)
            : (entry.AuthorBotName ?? entry.RequesterBotName ?? MobileLangResources.Get(MobileLangResourceKind.BotFallbackName));
        Text = entry.Text;
        TimeText = BotUiHelpers.FormatRelativeTime(entry.CreatedAt);

        var existingByOpId = new Dictionary<string, BotGroupTurnCardViewModel>(StringComparer.Ordinal);
        var existingByBot = new Dictionary<string, Queue<BotGroupTurnCardViewModel>>(StringComparer.Ordinal);
        foreach (var existing in Turns)
        {
            if (!string.IsNullOrWhiteSpace(existing.Turn.OperationId))
            {
                existingByOpId.TryAdd(existing.Turn.OperationId, existing);
            }
            if (!existingByBot.TryGetValue(existing.Turn.BotId, out var queue))
            {
                queue = new Queue<BotGroupTurnCardViewModel>();
                existingByBot[existing.Turn.BotId] = queue;
            }
            queue.Enqueue(existing);
        }

        var used = new HashSet<BotGroupTurnCardViewModel>();
        var nextTurns = new List<BotGroupTurnCardViewModel>(entry.Turns.Count);
        foreach (var turn in entry.Turns)
        {
            BotGroupTurnCardViewModel? card = null;
            if (!string.IsNullOrWhiteSpace(turn.OperationId)
                && existingByOpId.TryGetValue(turn.OperationId, out var byOp)
                && used.Add(byOp))
            {
                card = byOp;
            }
            else if (existingByBot.TryGetValue(turn.BotId, out var queue))
            {
                while (queue.Count > 0)
                {
                    var candidate = queue.Dequeue();
                    if (used.Add(candidate))
                    {
                        card = candidate;
                        break;
                    }
                }
            }

            if (card is not null)
            {
                card.Update(turn);
            }
            else
            {
                card = new BotGroupTurnCardViewModel(turn, replyAt);
            }
            nextTurns.Add(card);
        }

        MobileCollectionSync.SyncByReference(Turns, nextTurns);
        HasTurns = Turns.Count > 0;
    }

    [RelayCommand]
    private Task ContinueHandoffAsync() => _continueHandoff(Entry.Id);
}

public sealed partial class BotGroupApprovalOptionViewModel : ObservableObject
{
    private readonly Func<string?, Task> _choose;

    public BotGroupApprovalOptionViewModel(
        string optionId,
        string label,
        string? kind,
        Func<string?, Task> choose,
        bool isActionBusy = false)
    {
        OptionId = optionId;
        Label = label;
        IsAllow = string.Equals(kind, "allow_once", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "allow_always", StringComparison.OrdinalIgnoreCase);
        IsReject = string.Equals(kind, "reject_once", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "reject_always", StringComparison.OrdinalIgnoreCase);
        _choose = choose;
        IsActionBusy = isActionBusy;
    }

    public string OptionId { get; }
    public string Label { get; }
    public bool IsAllow { get; }
    public bool IsReject { get; }
    [ObservableProperty] public partial bool IsActionBusy { get; set; }

    [RelayCommand]
    private Task ChooseAsync() => IsActionBusy ? Task.CompletedTask : _choose(OptionId);
}

public sealed class BotGroupApprovalCardViewModel
{
    public BotGroupApprovalCardViewModel(
        RemoteBotGroupApproval approval,
        Func<string, string?, Task> respond,
        bool isActionBusy = false)
    {
        Approval = approval;
        BotName = approval.BotName;
        Title = approval.Title;
        Detail = approval.Detail ?? "";
        HasDetail = !string.IsNullOrWhiteSpace(approval.Detail);
        WarningMessage = approval.WarningMessage ?? "";
        HasWarning = !string.IsNullOrWhiteSpace(approval.WarningMessage);
        Options = [.. approval.Options.Select(opt => new BotGroupApprovalOptionViewModel(
            opt.Id,
            opt.Label,
            opt.Kind,
            chosen => respond(approval.ApprovalId, chosen),
            isActionBusy))];
    }

    public RemoteBotGroupApproval Approval { get; }
    public string BotName { get; }
    public string Title { get; }
    public string Detail { get; }
    public bool HasDetail { get; }
    public string WarningMessage { get; }
    public bool HasWarning { get; }
    public IReadOnlyList<BotGroupApprovalOptionViewModel> Options { get; }

    public void SetActionBusy(bool busy)
    {
        foreach (var option in Options)
        {
            option.IsActionBusy = busy;
        }
    }
}

public sealed partial class BotGroupMemberToggleViewModel : ObservableObject
{
    public BotGroupMemberToggleViewModel(
        string botId,
        string botName,
        string botColor,
        string agentId,
        bool isSelected,
        string? botIcon = null,
        RemoteBot? bot = null)
    {
        BotId = botId;
        BotName = botName;
        BotColor = botColor;
        BotIcon = botIcon;
        Bot = bot;
        Initial = botName.Length > 0 ? botName[..1].ToUpperInvariant() : "B";
        AvatarBrush = BotUiHelpers.ParseBrush(botColor, "#5B5BD6");
        AgentLabel = agentId;
        IsSelected = isSelected;
    }

    public string BotId { get; }
    public string BotName { get; }
    public string BotColor { get; }
    public string? BotIcon { get; }
    public RemoteBot? Bot { get; }
    public string Initial { get; }
    public UiBrush AvatarBrush { get; }
    public string AgentLabel { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>
/// Full mobile Group Room view model: thread switcher, transcript (owner posts, bot handoffs, hop-limit pause card,
/// bot turn cards with @Reply), pending approvals dock, ReplyMode switcher, composer with @mention autocomplete,
/// Send &amp; Stop, and member management sheet.
/// </summary>
public sealed partial class BotGroupDetailViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 30;
    private readonly RemoteBotGroup _group;
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private bool _disposed;
    private CancellationTokenSource _roomLifetime = new();
    private TaskCompletionSource? _reading;
    private bool _refreshPending;
    private long? _pendingBefore;
    private long? _readingBefore;
    private string? _readError;
    private readonly UiTimer _streamTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long? _expandedFloor;
    private MobileMarkdownImageContext? _markdownImageContext;

    internal event Action? TranscriptChanging;
    internal event Action? ScrollToBottomRequested;

    public BotGroupDetailViewModel(
        RemoteBotGroup group,
        IRemoteWorkspace workspace,
        INavigator navigator,
        string? initialThreadId = null,
        Action<Uri>? openBrowser = null)
    {
        _group = group;
        _workspace = workspace;
        _navigator = navigator;
        _openBrowser = openBrowser ?? MobileHost.OpenBrowser;
        CurrentThreadId = initialThreadId;

        _group.PropertyChanged += OnGroupChanged;
        _group.RoomInvalidated += OnRoomInvalidated;
        _group.Members.CollectionChanged += OnGroupStructureChanged;
        _group.Threads.CollectionChanged += OnGroupStructureChanged;
        _streamTimer.Tick += OnStreamTick;
        MobileHost.Backgrounded += OnAppBackgrounded;
        MobileHost.Foregrounded += OnAppForegrounded;

        SyncHeaderAndModes();
        RebuildThreadTabs();
        _ = RefreshAsync();
    }

    public RemoteBotGroup Group => _group;

    /// <summary>Host/project context enabling <see cref="MobileMarkdownView"/> to load host-side images referenced in group replies.</summary>
    public MobileMarkdownImageContext MarkdownImageContext => _markdownImageContext ??= BuildMarkdownImageContext();

    internal void KeepVisibleHistory()
    {
        if (Entries.Count > 0) _expandedFloor = Entries[0].Entry.Sequence;
    }

    public ObservableCollection<BotGroupThreadTabViewModel> ThreadTabs { get; } = [];
    public ObservableCollection<BotGroupEntryItemViewModel> Entries { get; } = [];
    public ObservableCollection<BotGroupApprovalCardViewModel> PendingApprovals { get; } = [];
    public ObservableCollection<BotGroupTargetChipViewModel> TargetBotChoices { get; } = [];
    public ObservableCollection<BotGroupMemberToggleViewModel> MemberChoices { get; } = [];
    public ObservableCollection<BotGroupMentionCandidateViewModel> MentionSuggestions { get; } = [];

    [ObservableProperty] public partial string GroupName { get; private set; } = "";
    [ObservableProperty] public partial string GroupSubtitle { get; private set; } = "";
    [ObservableProperty] public partial string? CurrentThreadId { get; private set; }
    [ObservableProperty] public partial string ReplyModeKind { get; private set; } = "mentions";
    [ObservableProperty] public partial string? ReplyModeBotId { get; private set; }

    [ObservableProperty] public partial string ComposerText { get; set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool IsSending { get; private set; }
    [ObservableProperty] public partial bool IsActionBusy { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    [ObservableProperty] public partial bool HasEntries { get; private set; }
    [ObservableProperty] public partial bool HasPendingApprovals { get; private set; }
    [ObservableProperty] public partial bool IsApprovalsCollapsed { get; set; }
    [ObservableProperty] public partial string PendingApprovalsHeader { get; private set; } = "";
    [ObservableProperty] public partial bool CanStop { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }

    // Member management & group settings sheet
    [ObservableProperty] public partial bool IsMembersSheetOpen { get; set; }
    [ObservableProperty] public partial string EditGroupName { get; set; } = "";
    [ObservableProperty] public partial bool IsDeleteConfirmOpen { get; set; }

    public bool IsReplyModeBot => string.Equals(ReplyModeKind, "bot", StringComparison.OrdinalIgnoreCase);
    public bool IsReplyModeAll => string.Equals(ReplyModeKind, "all", StringComparison.OrdinalIgnoreCase);
    public bool IsReplyModeMentions => !IsReplyModeBot && !IsReplyModeAll;
    public bool ShowTargetBotBar => IsReplyModeBot && TargetBotChoices.Count > 0;
    public bool ShowInitialLoading => IsLoading && !HasEntries;
    public bool IsTranscriptEmpty => !IsLoading && !HasEntries;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool CanSend => !IsSending && !string.IsNullOrWhiteSpace(ComposerText);
    public bool HasMentionSuggestions => MentionSuggestions.Count > 0;
    public string DeleteConfirmTitle => MobileLangResources.Format(MobileLangResourceKind.BotGroupsDeleteConfirm, GroupName);

    partial void OnComposerTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        UpdateMentionSuggestions();
    }

    partial void OnIsSendingChanged(bool value) => OnPropertyChanged(nameof(CanSend));
    partial void OnIsActionBusyChanged(bool value) => SyncApprovalBusyState();
    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInitialLoading));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }
    partial void OnHasEntriesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInitialLoading));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
    }
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnCurrentThreadIdChanged(string? value)
    {
        _roomLifetime.Cancel();
        _roomLifetime.Dispose();
        _roomLifetime = new();
        _reading = null;
        _refreshPending = false;
        _pendingBefore = _readingBefore = null;
        _streamTimer.Stop();
        _expandedFloor = null;
        HasEarlier = false;
        Entries.Clear();
        HasEntries = false;
        PendingApprovals.Clear();
        HasPendingApprovals = false;
        IsApprovalsCollapsed = false;
        ErrorMessage = null;
    }
    partial void OnReplyModeKindChanged(string value)
    {
        OnPropertyChanged(nameof(IsReplyModeBot));
        OnPropertyChanged(nameof(IsReplyModeAll));
        OnPropertyChanged(nameof(IsReplyModeMentions));
        OnPropertyChanged(nameof(ShowTargetBotBar));
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void ToggleApprovalsCollapsed() => IsApprovalsCollapsed = !IsApprovalsCollapsed;

    /// <summary>Opens a Markdown link target: web URLs in the system browser, host/project file paths in the in-app preview.</summary>
    [RelayCommand]
    private void OpenLink(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        if (MobileFileLinks.IsWebUrl(target) && Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
            return;
        }
        var context = MarkdownImageContext;
        if (MobileFileLinks.ResolveRemotePath(target, context.BaseDirectory) is { } resolved)
        {
            _navigator.ShowFile(context.Project, resolved);
        }
    }

    /// <summary>Opens an HTTP(S) <see cref="Uri"/> link from Markdown.</summary>
    [RelayCommand]
    private void OpenExternalLink(Uri? uri)
    {
        if (uri is null) return;
        _openBrowser(uri);
    }

    [RelayCommand]
    public Task RefreshAsync() => RequestReadAsync(before: null);

    [RelayCommand]
    private Task LoadEarlierAsync()
    {
        if (!HasEarlier || Entries.Count == 0) return Task.CompletedTask;
        KeepVisibleHistory();
        return RequestReadAsync(Entries[0].Entry.Sequence);
    }

    private void OnRoomInvalidated()
    {
        if (!_disposed && _group.Host.IsOnline && !MobileHost.IsBackgrounded) _ = RefreshAsync();
    }

    private void OnStreamTick()
    {
        if (!_group.Host.IsOnline || MobileHost.IsBackgrounded) _streamTimer.Stop();
        else if (_reading is null) OnRoomInvalidated();
    }

    private void OnAppBackgrounded() => UiDispatcher.Post(_streamTimer.Stop);
    private void OnAppForegrounded() => UiDispatcher.Post(OnRoomInvalidated);

    private Task RequestReadAsync(long? before)
    {
        if (_disposed) return Task.CompletedTask;
        if (_reading is { } active)
        {
            if (before is null) _refreshPending = true;
            else if (before != _readingBefore) _pendingBefore = before;
            return active.Task;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _reading = completion;
        _ = RunReadsAsync(before, CurrentThreadId, _roomLifetime.Token, completion);
        return completion.Task;
    }

    private async Task RunReadsAsync(long? before, string? thread, CancellationToken token, TaskCompletionSource completion)
    {
        try
        {
            IsLoading = true;
            do
            {
                _readingBefore = before;
                if (before is null) _refreshPending = false;
                try
                {
                    var snapshot = await ReadWindowAsync(thread, before, token);
                    token.ThrowIfCancellationRequested();
                    ApplySnapshot(snapshot, prepend: before.HasValue);
                    if (_readError is not null && ErrorMessage == _readError) ErrorMessage = null;
                    _readError = null;
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    if (!token.IsCancellationRequested) ErrorMessage = _readError = e.Message;
                }
                if (token.IsCancellationRequested) break;
                before = _pendingBefore;
                _pendingBefore = null;
            } while (_refreshPending || before.HasValue);
            completion.TrySetResult();
        }
        catch (Exception e)
        {
            completion.TrySetException(e);
        }
        finally
        {
            if (ReferenceEquals(_reading, completion))
            {
                _reading = null;
                _readingBefore = null;
                IsLoading = false;
                if (!_disposed && !MobileHost.IsBackgrounded && _group.Host.IsOnline && Entries.Any(e => e.Entry.Turns.Any(t => t.IsActive)))
                    _streamTimer.Start();
                else
                    _streamTimer.Stop();
            }
        }
    }

    private async Task<RemoteBotGroupRoomSnapshot> ReadWindowAsync(string? thread, long? before, CancellationToken token)
    {
        var latest = await _workspace.ReadBotGroupRoomAsync(_group, thread, before, PageSize, token);
        token.ThrowIfCancellationRequested();
        if (before.HasValue || _expandedFloor is not { } floor || Entries.Count == 0) return latest;

        // Catch up through a disconnect, including older unfinished turns, without fetching every settled page again.
        var overlap = Entries.FirstOrDefault(e => e.IsHopLimitPause || e.Entry.Turns.Any(t => t.IsActive)) ?? Entries[^1];
        var messages = latest.Messages.ToList();
        var page = latest;
        while (page.HasEarlier && page.Messages.Count > 0 && page.Messages[0].Sequence > overlap.Entry.Sequence)
        {
            var cursor = page.Messages[0].Sequence;
            page = await _workspace.ReadBotGroupRoomAsync(_group, thread, cursor, PageSize, token);
            token.ThrowIfCancellationRequested();
            if (page.Messages.Count == 0 || page.Messages[0].Sequence >= cursor) break;
            messages.AddRange(page.Messages);
        }
        if (messages.Count == 0) return latest;
        var oldestRead = messages.Min(m => m.Sequence);
        var hasEarlier = oldestRead > floor ? HasEarlier : page.HasEarlier || oldestRead < floor;
        messages.RemoveAll(m => m.Sequence < floor);
        messages.AddRange(Entries.Select(e => e.Entry).Where(e => e.Sequence < oldestRead));
        return latest with { Messages = [.. messages.OrderBy(m => m.Sequence)], HasEarlier = hasEarlier };
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        var text = ComposerText.Trim();
        if (text.Length == 0 || IsSending)
        {
            return;
        }
        ErrorMessage = null;
        IsSending = true;
        try
        {
            await _workspace.SendBotGroupMessageAsync(_group, text, CurrentThreadId);
            ComposerText = "";
            ScrollToBottomRequested?.Invoke();
            await RefreshAsync();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
        finally
        {
            IsSending = false;
        }
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (IsActionBusy) return;
        IsActionBusy = true;
        ErrorMessage = null;
        try
        {
            await _workspace.StopBotGroupAsync(_group, CurrentThreadId);
            await RefreshAsync();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
        finally
        {
            IsActionBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateThreadAsync()
    {
        if (IsActionBusy) return;
        IsActionBusy = true;
        ErrorMessage = null;
        try
        {
            var thread = await _workspace.CreateBotGroupThreadAsync(_group);
            CurrentThreadId = thread.Id;
            RebuildThreadTabs();
            await RefreshAsync();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
        finally
        {
            IsActionBusy = false;
        }
    }

    [RelayCommand]
    private Task SetReplyModeBotAsync() => SetReplyModeAsync("bot", _group.ReplyModeBotId ?? _group.Members.FirstOrDefault()?.BotId);

    [RelayCommand]
    private Task SetReplyModeAllAsync() => SetReplyModeAsync("all", null);

    [RelayCommand]
    private Task SetReplyModeMentionsAsync() => SetReplyModeAsync("mentions", null);

    [RelayCommand]
    private void OpenMembersSheet()
    {
        ErrorMessage = null;
        EditGroupName = _group.Name;
        RebuildMemberChoices();
        IsMembersSheetOpen = true;
    }

    [RelayCommand]
    private async Task SaveMembersAsync()
    {
        if (IsActionBusy) return;
        var selectedIds = MemberChoices.Where(m => m.IsSelected).Select(m => m.BotId).ToList();
        if (selectedIds.Count == 0)
        {
            ErrorMessage = MobileLangResources.Get(MobileLangResourceKind.BotGroupsNewMembersRequired);
            return;
        }
        var nextName = string.IsNullOrWhiteSpace(EditGroupName) ? _group.Name : EditGroupName.Trim();
        IsActionBusy = true;
        ErrorMessage = null;
        try
        {
            await _workspace.UpdateBotGroupAsync(_group, new UpdateRemoteBotGroupRequest(
                _group.Id,
                _group.Revision,
                Name: nextName,
                BotIds: selectedIds));
            IsMembersSheetOpen = false;
            SyncHeaderAndModes();
            await RefreshAsync();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
        finally
        {
            IsActionBusy = false;
        }
    }

    [RelayCommand]
    private void AskDeleteGroup()
    {
        IsMembersSheetOpen = false;
        IsDeleteConfirmOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmDeleteGroupAsync()
    {
        IsDeleteConfirmOpen = false;
        ErrorMessage = null;
        try
        {
            await _workspace.DeleteBotGroupAsync(_group);
            _navigator.Back();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
    }

    public void InsertMention(string botName)
    {
        var token = $"@{botName} ";
        if (string.IsNullOrWhiteSpace(ComposerText))
        {
            ComposerText = token;
        }
        else if (ComposerText.EndsWith(' '))
        {
            ComposerText += token;
        }
        else
        {
            ComposerText += " " + token;
        }
    }

    /// <summary>Replaces the trailing <c>@query</c> token in <see cref="ComposerText"/> with <c>@botName </c>.</summary>
    public void ApplyMentionSuggestion(string botName)
    {
        if (TryFindActiveMentionQuery(ComposerText, out var atIndex, out _))
        {
            ComposerText = $"{ComposerText[..atIndex]}@{botName} ";
            return;
        }
        InsertMention(botName);
    }

    internal static bool TryFindActiveMentionQuery(string? text, out int atIndex, out string query)
    {
        atIndex = -1;
        query = "";
        if (string.IsNullOrEmpty(text)) return false;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch)) return false;
            if (ch == '@')
            {
                if (i == 0 || char.IsWhiteSpace(text[i - 1]))
                {
                    atIndex = i;
                    query = text[(i + 1)..];
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    private void UpdateMentionSuggestions()
    {
        if (!TryFindActiveMentionQuery(ComposerText, out _, out var query) || _group.Members.Count == 0)
        {
            if (MentionSuggestions.Count > 0)
            {
                MentionSuggestions.Clear();
                OnPropertyChanged(nameof(HasMentionSuggestions));
            }
            return;
        }

        var matched = _group.Members
            .Where(m => string.IsNullOrEmpty(query)
                || m.BotName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => string.IsNullOrEmpty(query) || m.BotName.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        MentionSuggestions.Clear();
        foreach (var member in matched)
        {
            var matchedBot = _group.Host.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            MentionSuggestions.Add(new BotGroupMentionCandidateViewModel(
                member.BotId,
                member.BotName,
                matchedBot?.Color ?? member.BotColor,
                ApplyMentionSuggestion,
                botIcon: matchedBot?.Icon ?? member.BotIcon,
                bot: matchedBot));
        }
        OnPropertyChanged(nameof(HasMentionSuggestions));
    }

    private async Task SelectThreadAsync(string? threadId)
    {
        if (string.Equals(CurrentThreadId ?? "", threadId ?? "", StringComparison.Ordinal))
        {
            return;
        }
        CurrentThreadId = threadId;
        RebuildThreadTabs();
        await RefreshAsync();
    }

    private async Task SetReplyModeAsync(string kind, string? botId)
    {
        ErrorMessage = null;
        try
        {
            await _workspace.UpdateBotGroupAsync(_group, new UpdateRemoteBotGroupRequest(
                _group.Id,
                _group.Revision,
                ReplyModeKind: kind,
                ReplyModeBotId: botId));
            SyncHeaderAndModes();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
    }

    private async Task ContinueHandoffAsync(string messageId)
    {
        if (IsActionBusy) return;
        IsActionBusy = true;
        ErrorMessage = null;
        try
        {
            await _workspace.ContinueBotGroupHandoffAsync(_group, messageId, extraHops: 3);
            await RefreshAsync();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
        finally
        {
            IsActionBusy = false;
        }
    }

    private async Task RespondApprovalAsync(string approvalId, string? optionId)
    {
        if (IsActionBusy) return;
        IsActionBusy = true;
        ErrorMessage = null;
        try
        {
            await _workspace.RespondBotGroupApprovalAsync(_group, approvalId, optionId);
            await RefreshAsync();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
        finally
        {
            IsActionBusy = false;
        }
    }

    private void ApplySnapshot(RemoteBotGroupRoomSnapshot snapshot, bool prepend)
    {
        HasEarlier = snapshot.HasEarlier;
        if (!prepend)
        {
            var previous = Entries.ToDictionary(e => e.Entry.Id, StringComparer.Ordinal);
            var listWillChange = Entries.Count != snapshot.Messages.Count;
            var anyContentWillChange = false;
            for (var i = 0; i < snapshot.Messages.Count; i++)
            {
                var incoming = snapshot.Messages[i];
                if (!listWillChange && !string.Equals(Entries[i].Entry.Id, incoming.Id, StringComparison.Ordinal))
                {
                    listWillChange = true;
                }
                if (previous.TryGetValue(incoming.Id, out var existing))
                {
                    if (!existing.Entry.HasSameContent(incoming)) anyContentWillChange = true;
                }
                else
                {
                    listWillChange = true;
                }
            }

            if (listWillChange || anyContentWillChange)
            {
                TranscriptChanging?.Invoke();
            }

            var visible = new List<BotGroupEntryItemViewModel>(snapshot.Messages.Count);
            foreach (var entry in snapshot.Messages)
            {
                if (previous.TryGetValue(entry.Id, out var existing))
                {
                    existing.Update(entry, InsertMention);
                    visible.Add(existing);
                }
                else
                {
                    visible.Add(new BotGroupEntryItemViewModel(entry, InsertMention, ContinueHandoffAsync));
                }
            }

            if (listWillChange)
            {
                MobileCollectionSync.SyncByReference(Entries, visible);
            }
        }
        else
        {
            var existingIds = Entries.Select(e => e.Entry.Id).ToHashSet(StringComparer.Ordinal);
            var index = 0;
            foreach (var entry in snapshot.Messages)
            {
                if (existingIds.Add(entry.Id))
                {
                    if (index == 0) TranscriptChanging?.Invoke();
                    Entries.Insert(index++, new BotGroupEntryItemViewModel(entry, InsertMention, ContinueHandoffAsync));
                }
            }
        }

        if (prepend) KeepVisibleHistory();
        HasEntries = Entries.Count > 0;

        var approvals = snapshot.Approvals.Select(approval =>
            PendingApprovals.FirstOrDefault(card => card.Approval.HasSameContent(approval))
            ?? new BotGroupApprovalCardViewModel(approval, RespondApprovalAsync, IsActionBusy)).ToList();
        MobileCollectionSync.SyncByReference(PendingApprovals, approvals);
        SyncApprovalBusyState();
        HasPendingApprovals = PendingApprovals.Count > 0;
        if (!HasPendingApprovals) IsApprovalsCollapsed = false;
        PendingApprovalsHeader = MobileLangResources.Format(MobileLangResourceKind.BotGroupsApprovalsHeader, PendingApprovals.Count);

        CanStop = _group.IsWorking || Entries.Any(e => e.Entry.Turns.Any(t => t.IsActive));
        RebuildThreadTabs();
    }

    private void SyncApprovalBusyState()
    {
        foreach (var card in PendingApprovals)
        {
            card.SetActionBusy(IsActionBusy);
        }
    }

    private MobileMarkdownImageContext BuildMarkdownImageContext()
    {
        RemoteProject? project = null;
        foreach (var member in _group.Members)
        {
            var bot = _group.Host.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            if (bot?.BackingProject is not null)
            {
                project = bot.BackingProject;
                break;
            }
        }
        project ??= _group.Host.Bots.FirstOrDefault()?.BackingProject
            ?? _group.Host.Projects.FirstOrDefault()
            ?? new RemoteProject(_group.Host, $"botgroup:{_group.Id}", _group.Name, "/");
        return new MobileMarkdownImageContext(_workspace, project, project.Path);
    }

    private void SyncHeaderAndModes()
    {
        GroupName = _group.Name;
        GroupSubtitle = MobileLangResources.Format(MobileLangResourceKind.BotGroupsMembersCount, _group.Host.Name, _group.Members.Count);
        ReplyModeKind = _group.ReplyModeKind;
        ReplyModeBotId = _group.ReplyModeBotId;
        OnPropertyChanged(nameof(DeleteConfirmTitle));

        var nextContext = BuildMarkdownImageContext();
        if (_markdownImageContext is null
            || !ReferenceEquals(_markdownImageContext.Project, nextContext.Project)
            || !string.Equals(_markdownImageContext.BaseDirectory, nextContext.BaseDirectory, StringComparison.Ordinal))
        {
            _markdownImageContext = nextContext;
            OnPropertyChanged(nameof(MarkdownImageContext));
        }

        TargetBotChoices.Clear();
        var effectiveBotId = string.IsNullOrWhiteSpace(_group.ReplyModeBotId)
            ? _group.Members.FirstOrDefault()?.BotId
            : _group.ReplyModeBotId;
        foreach (var member in _group.Members)
        {
            var isSelected = string.Equals(member.BotId, effectiveBotId, StringComparison.Ordinal);
            var matchedBot = _group.Host.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            TargetBotChoices.Add(new BotGroupTargetChipViewModel(
                member.BotId,
                member.BotName,
                matchedBot?.Color ?? member.BotColor,
                isSelected,
                botId => SetReplyModeAsync("bot", botId),
                botIcon: matchedBot?.Icon ?? member.BotIcon,
                bot: matchedBot));
        }
        OnPropertyChanged(nameof(ShowTargetBotBar));
        UpdateMentionSuggestions();
    }

    private void RebuildThreadTabs()
    {
        BotGroupThreadTabViewModel Tab(string? id, string label) =>
            ThreadTabs.FirstOrDefault(tab => tab.ThreadId == id && tab.Label == label && tab.IsSelected == (CurrentThreadId == id))
            ?? new BotGroupThreadTabViewModel(id, label, CurrentThreadId == id, SelectThreadAsync);

        var tabs = new List<BotGroupThreadTabViewModel> { Tab(null, MobileLangResources.Get(MobileLangResourceKind.BotGroupsMainRoom)) };
        foreach (var thread in _group.Threads)
        {
            var title = string.IsNullOrWhiteSpace(thread.Title) ? MobileLangResources.Get(MobileLangResourceKind.BotGroupsUntitledThread) : thread.Title;
            tabs.Add(Tab(thread.Id, title));
        }
        MobileCollectionSync.SyncByReference(ThreadTabs, tabs);
    }

    private void RebuildMemberChoices()
    {
        MemberChoices.Clear();
        var activeIds = _group.Members.Select(m => m.BotId).ToHashSet(StringComparer.Ordinal);
        HashSet<string> added = [with(StringComparer.Ordinal)];

        foreach (var bot in _group.Host.Bots)
        {
            added.Add(bot.Id);
            MemberChoices.Add(new BotGroupMemberToggleViewModel(
                bot.Id,
                bot.Name,
                bot.Color,
                BotUiHelpers.ResolveAgentDisplayName(_group.Host, bot.AgentId),
                activeIds.Contains(bot.Id),
                botIcon: bot.Icon,
                bot: bot));
        }

        foreach (var member in _group.Members)
        {
            if (added.Add(member.BotId))
            {
                MemberChoices.Add(new BotGroupMemberToggleViewModel(
                    member.BotId,
                    member.BotName,
                    member.BotColor,
                    BotUiHelpers.ResolveAgentDisplayName(_group.Host, member.AgentId),
                    isSelected: true,
                    botIcon: member.BotIcon));
            }
        }
    }

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs e)
    {
        SyncHeaderAndModes();
        if (e.PropertyName is nameof(RemoteBotGroup.IsWorking) or nameof(RemoteBotGroup.PendingApprovalCount))
        {
            CanStop = _group.IsWorking || Entries.Any(item => item.Entry.Turns.Any(t => t.IsActive));
        }
    }

    private void OnGroupStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncHeaderAndModes();
        RebuildThreadTabs();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _roomLifetime.Cancel();
        _roomLifetime.Dispose();
        _streamTimer.Stop();
        _streamTimer.Tick -= OnStreamTick;
        MobileHost.Backgrounded -= OnAppBackgrounded;
        MobileHost.Foregrounded -= OnAppForegrounded;
        _group.PropertyChanged -= OnGroupChanged;
        _group.RoomInvalidated -= OnRoomInvalidated;
        _group.Members.CollectionChanged -= OnGroupStructureChanged;
        _group.Threads.CollectionChanged -= OnGroupStructureChanged;
    }
}
