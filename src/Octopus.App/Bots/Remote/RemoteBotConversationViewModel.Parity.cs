using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Common.Mentions;
using Octopus.App.Localization;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

public sealed partial class RemoteBotConversationViewModel
{
    private readonly List<AcpPromptAttachment> _pendingAttachments = [];
    private readonly List<MentionToken> _draftMentions = [];
    private IReadOnlyList<MentionSpan> _mentionSpans = [];
    private MentionPickerViewModel? _mentionPicker;
    private CancellationTokenSource? _mentionCts;
    private string? _lastCommandFilterQuery;
    private bool _lastCommandFilterIsLeading;
    private string? _dismissedSlashTriggerKey;
    private string? _dismissedSlashTriggerText;
    private int _caretForPickers;
    private bool _parityInitialized;
    private bool _lastSupportsUpload;
    private bool _lastSupportsMentions;
    private bool _lastSupportsSlashCommands;
    private bool _lastCanForkSession;
    private bool _lastCanListSessions;
    private bool _lastCanExportSession;
    private bool _lastCanContinueInTerminal;
    private bool _lastHasAttachments;
    private bool _lastHasSessionMention;
    private AcpTelemetryMessage? _lastTelemetry;
    private string _lastSessionDetailModel = "";

    public ObservableCollection<SlashCommandSuggestion> FilteredCommands { get; } = [];
    public ObservableCollection<FileMentionSuggestion> MentionSuggestions { get; } = [];
    public ObservableCollection<AcpSessionSummaryMessage> HistorySessions { get; } = [];
    public MentionPickerViewModel MentionPicker => _mentionPicker ??= new MentionPickerViewModel(InsertMention);

    [ObservableProperty] public partial bool IsCommandPopupOpen { get; set; }
    [ObservableProperty] public partial bool IsMentionPopupOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend))] public partial bool IsUploading { get; private set; }
    [ObservableProperty] public partial bool IsForking { get; private set; }
    [ObservableProperty] public partial bool IsContinuingInTerminal { get; private set; }
    [ObservableProperty] public partial bool IsLoadingSessionHistory { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryError { get; private set; }
    [ObservableProperty] public partial string? SessionActionNotice { get; private set; }

    public event Action<AcpForkResponseMessage>? ForkedChatCreated;
    public event Action<BotChatMessage>? TerminalChatOpened;

    public bool SupportsUpload => IsConnected && _client?.SupportsUpload == true;
    public bool SupportsMentions => IsConnected
        && _client?.SupportsAcpGui == true
        && RemoteHello.Shared(_client.OwnHello, _client.HostHello).Contains(RemoteMethods.CapabilityAcpMentions);
    public bool SupportsSlashCommands => Composer.SupportsSlashCommands;

    public bool CanForkSession => IsConnected && _timeline.CanFork && !IsForking;
    public bool CanListSessions => IsConnected && _timeline.CanListSessions;
    public bool CanExportSession => HasConversation && Entries.Count > 0;
    public bool CanContinueInTerminal => IsConnected && !IsContinuingInTerminal && _botId is not null && _itemId is not null;
    public bool HasSessionHistoryError => !string.IsNullOrWhiteSpace(SessionHistoryError);
    public bool HasHistorySessions => HistorySessions.Count > 0;
    public bool ShowEmptyHistorySessions => !IsLoadingSessionHistory && !HasSessionHistoryError && HistorySessions.Count == 0;
    public bool HasSessionActionNotice => !string.IsNullOrWhiteSpace(SessionActionNotice);

    public AcpTelemetryMessage? Telemetry => _timeline.Telemetry;
    public bool HasSessionTelemetry => Telemetry is { } t && (t.ContextSize is > 0 || t.TotalTokens > 0 || t.CurrentTps is > 0 || t.AverageTps is > 0 || t.CostAmount is > 0);
    public bool HasStatusBarTelemetry => HasSessionTelemetry;

    public string ContextUsagePillText
    {
        get
        {
            if (Telemetry is not { ContextUsed: > 0 and var used, ContextSize: > 0 and var size }) return "";
            var pct = Math.Clamp(100.0 * used / size, 0, 100);
            return $"{FormatTokenCount(used)}/{FormatTokenCount(size)} ({pct:F0}%)";
        }
    }

    public bool HasContextUsagePill => !string.IsNullOrEmpty(ContextUsagePillText);

    public string SessionDetailsLabel => Text("会话详情", "Session Details");
    public string SessionDetailsContextLabel => Text("上下文长度", "Context Window");
    public string ExportSessionLabel => Text("导出会话", "Export Session");

    public string SessionDetailModel => Telemetry?.ModelId ?? Composer.SelectedModelLabel;
    public string SessionDetailContext => HasContextUsagePill
        ? ContextUsagePillText
        : Text("暂无上下文长度数据", "No context window data yet");
    public string SessionDetailTokens => Telemetry is { TotalTokens: > 0 } t
        ? Text(
            $"总计 {FormatTokenCount(t.TotalTokens)}（输入 {FormatTokenCount(t.InputTokens)} · 输出 {FormatTokenCount(t.OutputTokens)}{(t.CachedTokens > 0 ? $" · 缓存 {FormatTokenCount(t.CachedTokens)}" : "")}）",
            $"Total {FormatTokenCount(t.TotalTokens)} (in {FormatTokenCount(t.InputTokens)} · out {FormatTokenCount(t.OutputTokens)}{(t.CachedTokens > 0 ? $" · cached {FormatTokenCount(t.CachedTokens)}" : "")})")
        : Text("暂无 Token 统计", "No token usage yet");
    public string SessionDetailSpeed => Telemetry is { } t && (t.CurrentTps is > 0 || t.AverageTps is > 0)
        ? $"{(t.CurrentTps ?? t.AverageTps):F1} tok/s"
        : Text("暂无速率统计", "No speed data yet");
    public string SessionDetailCost => Telemetry is { CostAmount: > 0 and var cost }
        ? $"{(string.IsNullOrWhiteSpace(Telemetry.CostCurrency) ? "$" : Telemetry.CostCurrency)}{cost:F4}"
        : Text("未报告", "Not reported");

    public string StatusBarTelemetryText
    {
        get
        {
            if (Telemetry is not { } t) return "";
            var parts = new List<string>(4);
            var tps = t.IsStreaming ? (t.CurrentTps ?? t.AverageTps) : (t.AverageTps ?? t.CurrentTps);
            if (tps is > 0)
            {
                parts.Add($"{(t.IsTpsEstimated ? "~" : "")}{tps:F1} tok/s");
            }
            if (t.TotalTokens > 0)
            {
                parts.Add($"{FormatTokenCount(t.TotalTokens)} tok");
            }
            if (t.ContextUsed is > 0 and var used && t.ContextSize is > 0 and var size)
            {
                var pct = Math.Clamp(100.0 * used / size, 0, 100);
                parts.Add($"{Text("上下文", "Ctx")} {pct:F0}%");
            }
            if (t.CostAmount is > 0 and var cost)
            {
                parts.Add($"{(string.IsNullOrWhiteSpace(t.CostCurrency) ? "$" : t.CostCurrency)}{cost:F4}");
            }
            return string.Join(" · ", parts);
        }
    }

    public string StatusBarTooltip => HasSessionTelemetry
        ? $"{SessionDetailTokens}\n{Text("上下文", "Context")}: {SessionDetailContext}\n{Text("速度", "Speed")}: {SessionDetailSpeed}"
        : "";

    partial void OnIsUploadingChanged(bool value) => NotifyComposerState();
    partial void OnIsForkingChanged(bool value) => NotifyParityCapabilities();
    partial void OnIsContinuingInTerminalChanged(bool value) => NotifyParityCapabilities();
    partial void OnIsLoadingSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyHistorySessions));
    }
    partial void OnSessionHistoryErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionHistoryError));
        OnPropertyChanged(nameof(ShowEmptyHistorySessions));
    }
    partial void OnSessionActionNoticeChanged(string? value) => OnPropertyChanged(nameof(HasSessionActionNotice));

    private void NotifyParityCapabilities()
    {
        var force = !_parityInitialized;
        _parityInitialized = true;

        var supportsUpload = SupportsUpload;
        if (force || _lastSupportsUpload != supportsUpload)
        {
            _lastSupportsUpload = supportsUpload;
            OnPropertyChanged(nameof(SupportsUpload));
        }

        var supportsMentions = SupportsMentions;
        if (force || _lastSupportsMentions != supportsMentions)
        {
            _lastSupportsMentions = supportsMentions;
            OnPropertyChanged(nameof(SupportsMentions));
        }

        var supportsSlashCommands = SupportsSlashCommands;
        if (force || _lastSupportsSlashCommands != supportsSlashCommands)
        {
            _lastSupportsSlashCommands = supportsSlashCommands;
            OnPropertyChanged(nameof(SupportsSlashCommands));
        }

        var canFork = CanForkSession;
        if (force || _lastCanForkSession != canFork)
        {
            _lastCanForkSession = canFork;
            OnPropertyChanged(nameof(CanForkSession));
            ForkSessionCommand.NotifyCanExecuteChanged();
        }

        var canList = CanListSessions;
        if (force || _lastCanListSessions != canList)
        {
            _lastCanListSessions = canList;
            OnPropertyChanged(nameof(CanListSessions));
        }

        var canExport = CanExportSession;
        if (force || _lastCanExportSession != canExport)
        {
            _lastCanExportSession = canExport;
            OnPropertyChanged(nameof(CanExportSession));
        }

        var canContinue = CanContinueInTerminal;
        if (force || _lastCanContinueInTerminal != canContinue)
        {
            _lastCanContinueInTerminal = canContinue;
            OnPropertyChanged(nameof(CanContinueInTerminal));
            ContinueInTerminalCommand.NotifyCanExecuteChanged();
        }

        var telemetry = Telemetry;
        var telemetryChanged = force || !TelemetryEquals(_lastTelemetry, telemetry);
        var modelLabel = SessionDetailModel;
        var modelChanged = force || !string.Equals(_lastSessionDetailModel, modelLabel, StringComparison.Ordinal);
        if (telemetryChanged)
        {
            _lastTelemetry = telemetry;
            OnPropertyChanged(nameof(Telemetry));
            OnPropertyChanged(nameof(HasSessionTelemetry));
            OnPropertyChanged(nameof(HasStatusBarTelemetry));
            OnPropertyChanged(nameof(ContextUsagePillText));
            OnPropertyChanged(nameof(HasContextUsagePill));
            OnPropertyChanged(nameof(SessionDetailContext));
            OnPropertyChanged(nameof(SessionDetailTokens));
            OnPropertyChanged(nameof(SessionDetailSpeed));
            OnPropertyChanged(nameof(SessionDetailCost));
            OnPropertyChanged(nameof(StatusBarTelemetryText));
            OnPropertyChanged(nameof(StatusBarTooltip));
        }
        if (modelChanged || telemetryChanged)
        {
            _lastSessionDetailModel = modelLabel;
            OnPropertyChanged(nameof(SessionDetailModel));
        }

        var hasAttachments = HasAttachments;
        if (force || _lastHasAttachments != hasAttachments)
        {
            _lastHasAttachments = hasAttachments;
            OnPropertyChanged(nameof(HasAttachments));
        }

        var hasSessionMention = HasSessionMention;
        if (force || _lastHasSessionMention != hasSessionMention)
        {
            _lastHasSessionMention = hasSessionMention;
            OnPropertyChanged(nameof(HasSessionMention));
        }
    }

    private static bool TelemetryEquals(AcpTelemetryMessage? a, AcpTelemetryMessage? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.ModelId, b.ModelId, StringComparison.Ordinal)
            && a.ContextUsed == b.ContextUsed
            && a.ContextSize == b.ContextSize
            && a.TotalTokens == b.TotalTokens
            && a.InputTokens == b.InputTokens
            && a.OutputTokens == b.OutputTokens
            && a.CachedTokens == b.CachedTokens
            && a.CurrentTps == b.CurrentTps
            && a.AverageTps == b.AverageTps
            && a.IsStreaming == b.IsStreaming
            && a.IsTpsEstimated == b.IsTpsEstimated
            && a.CostAmount == b.CostAmount
            && string.Equals(a.CostCurrency, b.CostCurrency, StringComparison.Ordinal);
    }

    private void ResetParityState()
    {
        CloseInlinePickers();
        ClearPendingAttachments();
        _draftMentions.Clear();
        _mentionSpans = [];
        MentionTokens = [];
        FilteredCommands.Clear();
        MentionSuggestions.Clear();
        HistorySessions.Clear();
        SessionHistoryError = null;
        SessionActionNotice = null;
        IsUploading = false;
        IsForking = false;
        IsContinuingInTerminal = false;
        IsLoadingSessionHistory = false;
        _dismissedSlashTriggerKey = null;
        _dismissedSlashTriggerText = null;
        NotifyParityCapabilities();
    }

    // ---- Slash commands & @ mentions ----

    [RelayCommand]
    private void ToggleCommandPopup()
    {
        if (IsCommandPopupOpen)
        {
            DismissInlinePickers();
            return;
        }
        _dismissedSlashTriggerKey = null;
        var text = InputText;
        var caret = Math.Clamp(_caretForPickers, 0, text.Length);
        if (SlashCommandText.FindQuery(text, caret, _mentionSpans, Composer.SkillSigil) is null)
        {
            var lead = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
            var trail = caret < text.Length && !char.IsWhiteSpace(text[caret]) ? " " : "";
            InputText = string.Concat(text.AsSpan(0, caret), lead + "/" + trail, text.AsSpan(caret));
            ComposerCaretIndex = caret + lead.Length + 1;
        }
        UpdateInlinePickers();
        FocusComposerRequested?.Invoke();
    }

    [RelayCommand]
    private void ToggleFilePopup()
    {
        if (IsMentionPopupOpen)
        {
            DismissInlinePickers();
            return;
        }
        if (!SupportsMentions) return;
        var text = InputText;
        var caret = Math.Clamp(_caretForPickers, 0, text.Length);
        if (MentionText.FindQuery(text, caret, _mentionSpans) is null)
        {
            var lead = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
            var trail = caret < text.Length && !char.IsWhiteSpace(text[caret]) ? " " : "";
            InputText = string.Concat(text.AsSpan(0, caret), lead + "@" + trail, text.AsSpan(caret));
            ComposerCaretIndex = caret + lead.Length + 1;
        }
        UpdateInlinePickers();
        FocusComposerRequested?.Invoke();
    }

    [RelayCommand]
    public void InsertSlashCommand(SlashCommandSuggestion? command)
    {
        if (command is null || !Composer.AllCommands.Any(c => ReferenceEquals(c, command))) return;
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        if (SlashCommandText.FindQuery(InputText, caret, _mentionSpans, Composer.SkillSigil) is not { } query) return;
        var inserted = SlashCommandText.ApplyInsertion(InputText, caret, query, command.InsertToken, [command.Name]);
        _applyingHistory = true;
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
        _applyingHistory = false;
        RefreshMentions(inserted.Text);
        IsCommandPopupOpen = false;
        _dismissedSlashTriggerKey = null;
        _dismissedSlashTriggerText = null;
        FocusComposerRequested?.Invoke();
    }

    public void InsertMention(FileMentionSuggestion? suggestion)
    {
        if (suggestion is null) return;
        var text = InputText;
        var caret = Math.Clamp(_caretForPickers, 0, text.Length);
        var query = MentionText.FindQuery(text, caret, _mentionSpans);
        var start = query?.Start ?? caret;
        var tokenText = "@" + suggestion.RelativePath;
        var token = new MentionToken(suggestion.Kind, suggestion.TargetId, tokenText, suggestion.AgentId);
        if (!_draftMentions.Contains(token)) _draftMentions.Add(token);
        var inserted = MentionText.InsertToken(text, start, caret, tokenText);
        RefreshMentions(text);
        _applyingHistory = true;
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
        _applyingHistory = false;
        RefreshMentions(inserted.Text);
        IsMentionPopupOpen = false;
        FocusComposerRequested?.Invoke();
    }

    public void DismissInlinePickers()
    {
        if (IsCommandPopupOpen)
        {
            var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
            if (SlashCommandText.FindQuery(InputText, caret, _mentionSpans, Composer.SkillSigil) is { } query)
            {
                _dismissedSlashTriggerKey = query.TriggerKey;
                _dismissedSlashTriggerText = InputText;
            }
        }
        CloseInlinePickers();
    }

    internal void CloseInlinePickers()
    {
        if (!_disposed) _mentionCts?.Cancel();
        IsCommandPopupOpen = false;
        IsMentionPopupOpen = false;
    }

    public bool MovePickerSelection(int delta)
    {
        if (IsCommandPopupOpen && FilteredCommands.Count > 0)
        {
            var current = -1;
            for (var i = 0; i < FilteredCommands.Count; i++)
            {
                if (FilteredCommands[i].IsSelected) { current = i; break; }
            }
            var next = current < 0 ? 0 : (current + delta + FilteredCommands.Count) % FilteredCommands.Count;
            for (var i = 0; i < FilteredCommands.Count; i++) FilteredCommands[i].IsSelected = i == next;
            return true;
        }
        if (IsMentionPopupOpen)
        {
            return MentionPicker.MoveSelection(delta);
        }
        return false;
    }

    public bool TryDrillMentionCategory() => IsMentionPopupOpen && MentionPicker.TryDrillIntoSelected();
    public bool TryGoBackMentionCategory() => IsMentionPopupOpen && MentionPicker.TryGoBack();

    public bool CommitSelectedPickerItem()
    {
        if (IsCommandPopupOpen)
        {
            var selected = FilteredCommands.FirstOrDefault(static c => c.IsSelected) ?? FilteredCommands.FirstOrDefault();
            if (selected is not null)
            {
                InsertSlashCommand(selected);
                return true;
            }
        }
        if (IsMentionPopupOpen && MentionPicker.CommitSelected())
        {
            return true;
        }
        return false;
    }

    private void UpdateInlinePickers()
    {
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        var slash = Composer.AllCommands.Count > 0 ? SlashCommandText.FindQuery(InputText, caret, _mentionSpans, Composer.SkillSigil) : null;
        var mentionQuery = MentionText.FindQuery(InputText, caret, _mentionSpans);
        if (slash is { } slashQuery && (mentionQuery is not { } mention || slashQuery.Start >= mention.Start))
        {
            _mentionCts?.Cancel();
            IsMentionPopupOpen = false;
            if (_dismissedSlashTriggerKey != slashQuery.TriggerKey) FilterCommands(slashQuery.Query, slashQuery.IsLeading);
            else IsCommandPopupOpen = false;
            return;
        }
        if (slash is null && InputText != _dismissedSlashTriggerText) _dismissedSlashTriggerKey = null;
        IsCommandPopupOpen = false;
        UpdateMentionPopup();
    }

    private void FilterCommands(string query, bool isLeading)
    {
        if (IsCommandPopupOpen && _lastCommandFilterQuery == query && _lastCommandFilterIsLeading == isLeading) return;
        _lastCommandFilterQuery = query;
        _lastCommandFilterIsLeading = isLeading;
        var q = query.StartsWith("skill:", StringComparison.Ordinal) ? query[6..] : query;
        List<(int Rank, SlashCommandSuggestion Command)> scored = [with(capacity: 12)];
        foreach (var command in Composer.AllCommands)
        {
            if (!isLeading && !command.IsSkill) continue;
            var rank = q.Length == 0 ? 0
                : string.Equals(command.Name, q, StringComparison.OrdinalIgnoreCase) ? 0
                : command.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
                : command.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 2
                : command.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ? 3
                : -1;
            if (rank >= 0) scored.Add((rank, command));
        }
        FilteredCommands.Clear();
        foreach (var item in scored.OrderBy(static c => c.Rank).Take(12).Select(static c => c.Command))
        {
            item.IsSelected = FilteredCommands.Count == 0;
            FilteredCommands.Add(item);
        }
        IsCommandPopupOpen = FilteredCommands.Count > 0;
    }

    private void OnComposerCommandsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(SupportsSlashCommands));
        RefreshMentions(InputText);
        if (!IsCommandPopupOpen) return;
        _lastCommandFilterQuery = "\u0000";
        UpdateInlinePickers();
    }

    private void UpdateMentionPopup()
    {
        if (!SupportsMentions || _client is null || _itemId is null)
        {
            IsMentionPopupOpen = false;
            return;
        }
        var caret = Math.Clamp(_caretForPickers, 0, InputText.Length);
        var query = MentionText.FindQuery(InputText, caret, _mentionSpans);
        if (query is null)
        {
            _mentionCts?.Cancel();
            IsMentionPopupOpen = false;
            return;
        }
        _mentionCts?.Cancel();
        var cts = _mentionCts = new CancellationTokenSource();
        var client = _client;
        var itemId = _itemId;
        var q = query.Value.Query;
        _ = FetchMentionsAsync(client, itemId, q, cts.Token);
    }

    private async Task FetchMentionsAsync(RemoteHostClient client, string itemId, string query, CancellationToken ct)
    {
        try
        {
            var result = await client.ListMentionTargetsAsync(itemId, query, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            UiContext.Run(() =>
            {
                if (ct.IsCancellationRequested || _disposed || !ReferenceEquals(client, _client) || itemId != _itemId) return;
                var wasOpen = IsMentionPopupOpen;
                MentionSuggestions.Clear();
                for (var i = 0; i < result.Targets.Count; i++)
                {
                    var t = result.Targets[i];
                    var display = string.IsNullOrWhiteSpace(t.Detail) ? t.Name : $"{t.Name} ({t.Detail})";
                    var status = string.Equals(t.Kind, "session", StringComparison.Ordinal) ? t.Subtitle : null;
                    var item = new FileMentionSuggestion(t.Kind, t.TargetId, display, t.AgentId, t.Subtitle, status, t.Aliases)
                    {
                        IsSelected = i == 0,
                    };
                    MentionSuggestions.Add(item);
                }
                MentionPicker.Update(MentionSuggestions, query, preserveCategory: wasOpen);
                IsMentionPopupOpen = MentionSuggestions.Count > 0;
            });
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            UiContext.Run(() =>
            {
                if (!ct.IsCancellationRequested && !_disposed) IsMentionPopupOpen = false;
            });
        }
    }

    private void RefreshMentions(string text)
    {
        var knownSkills = Composer.AllCommands.Where(static c => c.IsSkill)
            .Select(static c => new MentionToken(MentionText.SkillKind, c.Name, c.InsertToken));
        var (synced, spans) = MentionText.SyncSkillTokens(text, _draftMentions, knownSkills, _caretForPickers, _mentionSpans);
        if (!_draftMentions.SequenceEqual(synced))
        {
            _draftMentions.Clear();
            foreach (var token in synced) _draftMentions.Add(token);
        }
        _mentionSpans = spans;
        MentionTokens = MentionText.DistinctInOrder(_mentionSpans);
        OnPropertyChanged(nameof(HasSessionMention));
    }

    // ---- Image / file upload attachments ----

    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (_pickers is null || !SupportsUpload) return;
        var path = await _pickers.PickImageAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await AttachFilePathsAsync([path]);
        }
    }

    public async Task AttachFilePathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || _disposed || !SupportsUpload || _client is not { } client || _itemId is not { } itemId) return;
        var generation = _generation;
        IsUploading = true;
        try
        {
            foreach (var localPath in paths)
            {
                if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) continue;
                var info = new FileInfo(localPath);
                if (info.Length > RemoteMethods.UploadMaxBytes)
                {
                    ErrorText = Text($"文件 {info.Name} 超过远程上传大小限制。", $"File {info.Name} exceeds the remote upload size limit.");
                    continue;
                }
                var fileName = info.Name;
                var ext = Path.GetExtension(fileName).ToLowerInvariant();
                var isImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";
                if (isImage)
                {
                    var bytes = await File.ReadAllBytesAsync(localPath, _lifetime.Token).ConfigureAwait(false);
                    var remotePath = await client.UploadAsync(itemId, fileName, bytes, cancellationToken: _lifetime.Token).ConfigureAwait(false);
                    UiContext.Run(() =>
                    {
                        if (!_disposed && generation == _generation) AddPendingAttachment(remotePath, fileName, "image", bytes);
                    });
                }
                else
                {
                    await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var remotePath = await client.UploadAsync(itemId, fileName, stream, stream.Length, cancellationToken: _lifetime.Token).ConfigureAwait(false);
                    UiContext.Run(() =>
                    {
                        if (!_disposed && generation == _generation) AddPendingAttachment(remotePath, fileName, "file", null);
                    });
                }
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            UiContext.Run(() =>
            {
                if (!_disposed && generation == _generation) ErrorText = e.Message;
            });
        }
        finally
        {
            UiContext.Run(() =>
            {
                if (!_disposed && generation == _generation) IsUploading = false;
            });
        }
    }

    public async Task AttachImageBytesAsync(byte[] pngBytes, string fileName)
    {
        if (pngBytes.Length == 0 || _disposed || !SupportsUpload || _client is not { } client || _itemId is not { } itemId) return;
        var generation = _generation;
        IsUploading = true;
        try
        {
            var remotePath = await client.UploadAsync(itemId, fileName, pngBytes, cancellationToken: _lifetime.Token).ConfigureAwait(false);
            UiContext.Run(() =>
            {
                if (!_disposed && generation == _generation) AddPastedImage(remotePath, pngBytes);
            });
        }
        catch (Exception e) when (e is IOException or RemoteException or InvalidDataException or OperationCanceledException)
        {
            UiContext.Run(() =>
            {
                if (!_disposed && generation == _generation) ErrorText = e.Message;
            });
        }
        finally
        {
            UiContext.Run(() =>
            {
                if (!_disposed && generation == _generation) IsUploading = false;
            });
        }
    }

    private void AddPastedImage(string remotePath, byte[] imageBytes)
    {
        var label = AppLangResources.Format(AppLangResourceKind.AgentGuiPastedImageLabel, MentionText.NextImageNumber(_draftMentions));
        AddPendingAttachment(remotePath, label, "image", imageBytes);
        var token = MentionText.BuildImageToken(label);
        _draftMentions.Add(token);
        var text = InputText;
        var caret = Math.Clamp(ComposerCaretIndex, 0, text.Length);
        var inserted = MentionText.InsertToken(text, caret, caret, token.Text);
        RefreshMentions(text);
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
    }

    private void AddPendingAttachment(string remotePath, string displayName, string kind, byte[]? imageBytes)
    {
        var attachment = new AcpPromptAttachment
        {
            Kind = kind,
            Path = remotePath,
            DisplayName = displayName,
            MimeType = kind == "image" ? "image/png" : null,
            Base64Data = imageBytes is { Length: > 0 } ? Convert.ToBase64String(imageBytes) : null,
        };
        _pendingAttachments.Add(attachment);
        Attachments.Add(new AttachmentChipViewModel(attachment, RemoveAttachment));
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanSend));
        NotifyComposerState();
    }

    private void RemoveAttachment(AttachmentChipViewModel chip)
    {
        Attachments.Remove(chip);
        _pendingAttachments.Remove(chip.Attachment);
        if (chip.Attachment.Kind == "image")
        {
            var token = _draftMentions.FirstOrDefault(t => t.Kind == MentionText.ImageKind && t.TargetId == chip.Attachment.DisplayName);
            if (token is not null)
            {
                MentionSpan? found = null;
                foreach (var candidate in _mentionSpans)
                {
                    if (candidate.Token == token) { found = candidate; break; }
                }
                _draftMentions.Remove(token);
                RefreshMentions(InputText);
                if (found is { } span)
                {
                    var text = InputText;
                    var end = span.End < text.Length && text[span.End] == ' ' ? span.End + 1 : span.End;
                    InputText = string.Concat(text.AsSpan(0, span.Start), text.AsSpan(end));
                    ComposerCaretIndex = span.Start;
                }
            }
        }
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanSend));
        NotifyComposerState();
    }

    private void ClearPendingAttachments()
    {
        _pendingAttachments.Clear();
        Attachments.Clear();
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanSend));
    }

    // ---- Session actions: Fork, History, Export, Continue in Terminal ----

    [RelayCommand(CanExecute = nameof(CanForkSession))]
    private async Task ForkSessionAsync()
    {
        if (!IsConnected || IsForking || _client is not { } client || _itemId is not { } itemId) return;
        if (!_timeline.CanFork)
        {
            SessionActionNotice = Text("当前 Agent 不支持分支（Fork）会话。", "This agent does not support forking sessions.");
            return;
        }
        var generation = _generation;
        IsForking = true;
        SessionActionNotice = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            var forked = await client.ForkConversationAsync(itemId, limit.Token);
            if (_disposed || generation != _generation) return;
            ForkedChatCreated?.Invoke(forked);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed && generation == _generation) ErrorText = e.Message;
        }
        finally
        {
            if (!_disposed && generation == _generation) IsForking = false;
        }
    }

    [RelayCommand]
    private async Task RefreshSessionHistoryAsync()
    {
        if (!IsConnected || IsLoadingSessionHistory || _client is not { } client || _itemId is not { } itemId) return;
        var generation = _generation;
        IsLoadingSessionHistory = true;
        SessionHistoryError = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var list = await client.ListConversationSessionsAsync(itemId, limit.Token);
            if (_disposed || generation != _generation) return;
            HistorySessions.Clear();
            if (!list.Supported)
            {
                SessionHistoryError = Text("当前远程主机或 Agent 不支持会话历史列表。", "This remote host or agent does not support session history.");
            }
            else
            {
                foreach (var s in list.Sessions) HistorySessions.Add(s);
            }
            OnPropertyChanged(nameof(HasHistorySessions));
            OnPropertyChanged(nameof(ShowEmptyHistorySessions));
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed && generation == _generation) SessionHistoryError = e.Message;
        }
        finally
        {
            if (!_disposed && generation == _generation) IsLoadingSessionHistory = false;
        }
    }

    [RelayCommand]
    private async Task LoadHistorySessionAsync(AcpSessionSummaryMessage? summary)
    {
        if (summary is null || string.IsNullOrWhiteSpace(summary.SessionId)) return;
        if (!IsConnected || _client is not { } client || _itemId is not { } itemId) return;
        var generation = _generation;
        SessionHistoryError = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            await client.LoadConversationSessionAsync(itemId, summary.SessionId, limit.Token);
            if (_disposed || generation != _generation) return;
            await AttachAsync(generation, reconnect: false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed && generation == _generation) SessionHistoryError = e.Message;
        }
    }

    [RelayCommand]
    private Task ExportSessionMarkdownAsync() => ExportSessionAsync(SessionExportFormat.Markdown);

    [RelayCommand]
    private Task ExportSessionJsonAsync() => ExportSessionAsync(SessionExportFormat.Json);

    [RelayCommand]
    private Task ExportSessionHtmlAsync() => ExportSessionAsync(SessionExportFormat.Html);

    private async Task ExportSessionAsync(SessionExportFormat format)
    {
        if (_pickers is null || !CanExportSession) return;
        var (ext, filterName, patterns) = format switch
        {
            SessionExportFormat.Json => ("json", "JSON", new[] { "*.json" }),
            SessionExportFormat.Html => ("html", "HTML", new[] { "*.html" }),
            _ => ("md", "Markdown", new[] { "*.md" }),
        };
        var safeTitle = string.IsNullOrWhiteSpace(Title) ? "remote-bot-session" : Title.Trim();
        foreach (var ch in Path.GetInvalidFileNameChars()) safeTitle = safeTitle.Replace(ch, '-');
        var destination = await _pickers.SaveFileAsync(
            $"{safeTitle}.{ext}",
            title: ExportSessionLabel,
            defaultExtension: ext,
            filters: [(filterName, patterns)]);
        if (string.IsNullOrWhiteSpace(destination)) return;

        try
        {
            var metadata = new SessionExportMetadata(
                Title: string.IsNullOrWhiteSpace(Title) ? AgentName : Title,
                SessionId: _itemId,
                Project: WorkingDirectoryName,
                WorkingDirectory: WorkingDirectory,
                AgentId: AgentId,
                AgentName: AgentName,
                Model: Telemetry?.ModelId ?? Composer.SelectedModelId,
                ContextUsedTokens: Telemetry?.ContextUsed,
                ContextSizeTokens: Telemetry?.ContextSize,
                CostAmount: Telemetry?.CostAmount is { } c ? (double)c : null,
                CostCurrency: Telemetry?.CostCurrency);
            var timelineItems = Entries.Select(static e => e.DisplayItem).OfType<AgentTimelineItem>();
            var doc = SessionTranscriptExporter.FromTimeline(metadata, timelineItems);
            var content = SessionTranscriptExporter.Export(doc, new SessionExportOptions(Format: format));
            await File.WriteAllTextAsync(destination, content, new UTF8Encoding(false));
            SessionActionNotice = Text($"已导出到 {Path.GetFileName(destination)}", $"Exported to {Path.GetFileName(destination)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorText = e.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanContinueInTerminal))]
    private async Task ContinueInTerminalAsync()
    {
        if (!IsConnected || IsContinuingInTerminal || _client is not { } client || _botId is not { } botId || _itemId is not { } itemId) return;
        var generation = _generation;
        IsContinuingInTerminal = true;
        SessionActionNotice = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            var created = await client.ContinueBotChatInTerminalAsync(botId, itemId, limit.Token);
            if (_disposed || generation != _generation) return;
            TerminalChatOpened?.Invoke(created);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed && generation == _generation) ErrorText = e.Message;
        }
        finally
        {
            if (!_disposed && generation == _generation) IsContinuingInTerminal = false;
        }
    }

    internal static string FormatTokenCount(long count) => count switch
    {
        >= 1_000_000 => (count / 1_000_000.0).ToString("F1", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (count / 1_000.0).ToString("F1", CultureInfo.InvariantCulture) + "k",
        _ => count.ToString(CultureInfo.InvariantCulture),
    };
}
