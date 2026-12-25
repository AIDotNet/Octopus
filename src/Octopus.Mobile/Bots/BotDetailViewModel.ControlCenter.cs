using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Bots;

/// <summary>
/// 5-Icon Bot Control Center state, SOUL.md / MEMORY.md editor, Channel Inbox &amp; preferences,
/// and Virtual Persona Share Card logic for <see cref="BotDetailViewModel"/>.
/// </summary>
public sealed partial class BotDetailViewModel
{
    private static readonly string[] WhoCanAskValues = ["only_you", "members", "anyone"];

    private static readonly (string CardHex, string BubbleTextHex, string Name)[] ShareCardThemes =
    [
        ("#F5CBE6", "#311629", "Blush"),
        ("#FFE1C6", "#3A1E0A", "Sunset"),
        ("#C9D6FF", "#162044", "Indigo"),
        ("#C7F0DF", "#0F3124", "Mint"),
    ];

    public ObservableCollection<BotActivityGroupViewModel> ActivityGroups { get; } = [];
    public ObservableCollection<BotApprovalRecordViewModel> ApprovalRecords { get; } = [];
    public ObservableCollection<BotChatItemViewModel> ChannelChats { get; } = [];

    public IReadOnlyList<string> WhoCanAskLabels { get; } =
    [
        MobileLangResources.Get(MobileLangResourceKind.BotControlWhoCanAskOnlyYou),
        MobileLangResources.Get(MobileLangResourceKind.BotControlWhoCanAskMembers),
        MobileLangResources.Get(MobileLangResourceKind.BotControlWhoCanAskAnyone),
    ];

    public bool IsIdentityTab => SelectedTab == (int)BotDetailTab.Identity;
    public bool IsChannelsTab => SelectedTab == (int)BotDetailTab.Channels;

    // 5-Icon Control Center tab bindings (exact Muse 图9 ~ 图13 order: ☰ | 🛡️ | 🖥️ | 👆 | ✉️)
    public bool IsActivityControlTab => SelectedTab == (int)BotDetailTab.Sessions;
    public bool IsSecurityControlTab => SelectedTab == (int)BotDetailTab.Home;
    public bool IsEnvironmentControlTab => SelectedTab == (int)BotDetailTab.Settings;
    public bool IsIdentityControlTab => SelectedTab == (int)BotDetailTab.Identity;
    public bool IsInboxControlTab => SelectedTab == (int)BotDetailTab.Channels || SelectedTab == (int)BotDetailTab.Connectors;
    public bool IsInboxMessagesView => SelectedTab == (int)BotDetailTab.Channels;
    public bool IsInboxConnectorsView => SelectedTab == (int)BotDetailTab.Connectors;

    /// <summary>0..4 index backing the Apple Liquid Glass <c>GlassTabBar</c> in the Bot Control Center.</summary>
    public int ControlCenterTabIndex
    {
        get => SelectedTab switch
        {
            (int)BotDetailTab.Sessions => 0,
            (int)BotDetailTab.Home => 1,
            (int)BotDetailTab.Settings => 2,
            (int)BotDetailTab.Identity => 3,
            _ => 4,
        };
        set
        {
            var target = value switch
            {
                0 => (int)BotDetailTab.Sessions,
                1 => (int)BotDetailTab.Home,
                2 => (int)BotDetailTab.Settings,
                3 => (int)BotDetailTab.Identity,
                _ => SelectedTab == (int)BotDetailTab.Connectors
                    ? (int)BotDetailTab.Connectors
                    : (int)BotDetailTab.Channels,
            };
            if (SelectedTab != target) SelectedTab = target;
        }
    }

    // Live connection hero status (图9~13: green ⚡ 已连接 / amber 已暂停 / muted 离线)
    public bool IsBotConnected => IsHostOnline && IsBotEnabled;
    public bool IsHostCloudHibernated => _bot.Host.IsCloudHibernated;

    public string ConnectionStatusText =>
        !IsHostOnline
            ? (_bot.Host.IsCloudHibernated
                ? MobileLangResources.Get(MobileLangResourceKind.BotControlHibernated)
                : MobileLangResources.Get(MobileLangResourceKind.BotControlOffline))
            : !IsBotEnabled
                ? MobileLangResources.Get(MobileLangResourceKind.BotControlPaused)
                : MobileLangResources.Get(MobileLangResourceKind.BotControlConnected);

    // Icon 0 (☰ Activity): Scheduled automations collapsible header + date-grouped timeline
    [ObservableProperty] public partial bool IsScheduledExpanded { get; set; }
    [ObservableProperty] public partial int ScheduledCount { get; private set; }
    public string ScheduledCountText => MobileLangResources.Format(MobileLangResourceKind.BotControlScheduledCount, ScheduledCount);
    public string LookAroundScheduleSubtitle => LookAroundEnabled
        ? MobileLangResources.Format(MobileLangResourceKind.BotTasksAutoLookAroundSub, Math.Max(1, _bot.LookAroundIntervalHours))
        : MobileLangResources.Get(MobileLangResourceKind.BotTasksAutoPaused);
    public string MemoryScheduleSubtitle => TidyUpMemoryEnabled
        ? MobileLangResources.Get(MobileLangResourceKind.BotTasksAutoMemorySub)
        : MobileLangResources.Get(MobileLangResourceKind.BotTasksAutoPaused);

    [ObservableProperty] public partial bool HasActivityGroups { get; private set; }
    [ObservableProperty] public partial bool HasApprovalRecords { get; private set; }
    [ObservableProperty] public partial bool HasChannelChats { get; private set; }
    public bool HasNoApprovalRecords => !HasApprovalRecords;
    public bool HasNoChannelChats => !HasChannelChats;

    // Icon 1 (🛡️ Security): Notification preferences
    [ObservableProperty] public partial bool NotifyNeedsPermission { get; set; } = true;
    [ObservableProperty] public partial bool NotifyTaskCompleted { get; set; } = true;
    [ObservableProperty] public partial bool NotifyUnableToComplete { get; set; } = true;

    // Icon 2 (🖥️ Environment): Cloud wake state & environment card CTA
    [ObservableProperty] public partial bool IsWakingCloud { get; private set; }
    public string EnvironmentActionLabel => IsHostCloudHibernated
        ? MobileLangResources.Get(MobileLangResourceKind.BotControlEnvWakeCloud)
        : MobileLangResources.Get(MobileLangResourceKind.BotControlEnvOpenFiles);

    // Icon 3 (👆 Identity): Persona (SOUL.md) & Memory (MEMORY.md) dual gradient cards + live editor sheet
    public string PersonaCardPreview => HasSoul
        ? SoulSummary
        : MobileLangResources.Get(MobileLangResourceKind.BotControlCautionAccess);
    public string MemoryCardSubtitle => _bot.MemoryFileCount is int count and > 0
        ? MobileLangResources.Format(MobileLangResourceKind.BotControlMemoryFilesCount, count)
        : MobileLangResources.Get(MobileLangResourceKind.BotControlCautionAccess);
    public string PersonaDateStamp => DateTimeOffset.Now.ToString("MM.dd.yy", CultureInfo.InvariantCulture);
    public string MemoryDateStamp => _bot.Chats.Count > 0
        ? _bot.Chats.Max(c => c.LastActivityAt).ToLocalTime().ToString("MM.dd.yy", CultureInfo.InvariantCulture)
        : PersonaDateStamp;

    [ObservableProperty] public partial bool IsDocEditorOpen { get; set; }
    [ObservableProperty] public partial string DocEditorFileName { get; private set; } = "SOUL.md";
    [ObservableProperty] public partial string DocEditorTitle { get; private set; } = "";
    [ObservableProperty] public partial string DocEditorContent { get; set; } = "";
    [ObservableProperty] public partial bool IsDocEditorLoading { get; private set; }
    [ObservableProperty] public partial bool IsDocEditorSaving { get; private set; }
    [ObservableProperty] public partial string? DocEditorError { get; private set; }
    public bool HasDocEditorError => !string.IsNullOrWhiteSpace(DocEditorError);
    public bool IsEditingMemoryDoc => string.Equals(DocEditorFileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase);
    public bool CanSaveDocEditor => !IsDocEditorLoading && !IsDocEditorSaving && IsHostOnline;
    private byte[] _docEditorOriginalBytes = [];

    // Icon 4 (✉️ Inbox): Channel Access settings sheet
    [ObservableProperty] public partial bool IsInboxSettingsOpen { get; set; }
    [ObservableProperty] public partial int SelectedWhoCanAskIndex { get; set; }

    // Bot Virtual Persona Share Card Modal (图14)
    [ObservableProperty] public partial bool IsShareCardOpen { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShareCardBackground),
        nameof(ShareCardDot0Active), nameof(ShareCardDot1Active),
        nameof(ShareCardDot2Active), nameof(ShareCardDot3Active))]
    public partial int ShareCardThemeIndex { get; set; }

    public UiBrush ShareCardBackground =>
        UiBrush.Parse(ShareCardThemes[Math.Clamp(ShareCardThemeIndex, 0, ShareCardThemes.Length - 1)].CardHex);
    public string ShareCardGreetingText =>
        MobileLangResources.Format(MobileLangResourceKind.BotShareCardGreeting, BotName);
    public bool ShareCardDot0Active => ShareCardThemeIndex == 0;
    public bool ShareCardDot1Active => ShareCardThemeIndex == 1;
    public bool ShareCardDot2Active => ShareCardThemeIndex == 2;
    public bool ShareCardDot3Active => ShareCardThemeIndex == 3;

    // 5-Icon Control Center tab switch commands
    [RelayCommand] private void SelectActivityControlTab() => SelectedTab = (int)BotDetailTab.Sessions;
    [RelayCommand] private void SelectSecurityControlTab() => SelectedTab = (int)BotDetailTab.Home;
    [RelayCommand] private void SelectEnvironmentControlTab() => SelectedTab = (int)BotDetailTab.Settings;
    [RelayCommand] private void SelectIdentityControlTab() => SelectedTab = (int)BotDetailTab.Identity;
    [RelayCommand] private void SelectInboxControlTab() => SelectedTab = (int)BotDetailTab.Channels;
    [RelayCommand] private void SelectInboxMessagesView() => SelectedTab = (int)BotDetailTab.Channels;
    [RelayCommand] private void SelectInboxConnectorsView() => SelectedTab = (int)BotDetailTab.Connectors;

    [RelayCommand]
    private void ToggleScheduledExpanded() => IsScheduledExpanded = !IsScheduledExpanded;

    [RelayCommand]
    private void OpenInboxSettings() => IsInboxSettingsOpen = true;

    [RelayCommand]
    private void OpenShareCard() => IsShareCardOpen = true;

    [RelayCommand]
    private void CloseShareCard() => IsShareCardOpen = false;

    public void StepShareCardTheme(int delta)
    {
        var count = ShareCardThemes.Length;
        ShareCardThemeIndex = (((ShareCardThemeIndex + delta) % count) + count) % count;
    }

    [RelayCommand]
    private void CycleShareCardTheme() => StepShareCardTheme(1);

    [RelayCommand]
    private void PreviousShareCardTheme() => StepShareCardTheme(-1);

    [RelayCommand]
    private void NextShareCardTheme() => StepShareCardTheme(1);

    [RelayCommand]
    private void SelectShareCardTheme0() => ShareCardThemeIndex = 0;

    [RelayCommand]
    private void SelectShareCardTheme1() => ShareCardThemeIndex = 1;

    [RelayCommand]
    private void SelectShareCardTheme2() => ShareCardThemeIndex = 2;

    [RelayCommand]
    private void SelectShareCardTheme3() => ShareCardThemeIndex = 3;

    [RelayCommand]
    private void CopyShareCardInvite()
    {
        var payload = HasShareLink
            ? $"{ShareCardGreetingText}\n{ShareLinkText}"
            : ShareCardGreetingText;
        CopyShareLinkRequested?.Invoke(payload);
    }

    [RelayCommand]
    private async Task OpenPersonaFromShareCardAsync()
    {
        IsShareCardOpen = false;
        SelectedTab = (int)BotDetailTab.Identity;
        await OpenSoulEditorAsync();
    }

    [RelayCommand]
    private async Task EnvironmentPrimaryActionAsync()
    {
        if (IsHostCloudHibernated)
        {
            await WakeCloudHostAsync();
            return;
        }
        BrowseFiles();
    }

    public bool CanOpenCloudDesktop => _bot.Host.IsCloud;

    [RelayCommand]
    private void OpenCloudDesktop() => _navigator.ShowCloudDesktop(_bot.Host);

    [RelayCommand]
    private async Task WakeCloudHostAsync()
    {
        if (IsWakingCloud || !_bot.Host.IsCloudHibernated) return;
        IsWakingCloud = true;
        try
        {
            await RunAsync(() => _workspace.WakeCloudAsync(_bot.Host));
            RebuildAll();
        }
        finally
        {
            IsWakingCloud = false;
        }
    }

    [RelayCommand]
    private Task OpenSoulEditorAsync() => OpenBotDocumentEditorAsync(
        "SOUL.md",
        MobileLangResources.Get(MobileLangResourceKind.BotControlPersonaTitle));

    [RelayCommand]
    private Task OpenMemoryEditorAsync() => OpenBotDocumentEditorAsync(
        "MEMORY.md",
        MobileLangResources.Get(MobileLangResourceKind.BotControlMemoryTitle));

    private async Task OpenBotDocumentEditorAsync(string fileName, string title)
    {
        DocEditorFileName = fileName;
        DocEditorTitle = $"{title} · {fileName}";
        DocEditorError = null;
        DocEditorContent = "";
        _docEditorOriginalBytes = [];
        IsDocEditorLoading = true;
        IsDocEditorOpen = true;
        OnPropertyChanged(nameof(IsEditingMemoryDoc));
        OnPropertyChanged(nameof(CanSaveDocEditor));
        try
        {
            var doc = await _workspace.ReadBotDocumentAsync(_bot, fileName);
            if (!string.Equals(DocEditorFileName, fileName, StringComparison.Ordinal)) return;
            DocEditorContent = doc.Content;
            _docEditorOriginalBytes = doc.RawBytes;
        }
        catch (IOException e)
        {
            DocEditorError = e.Message;
        }
        finally
        {
            IsDocEditorLoading = false;
            OnPropertyChanged(nameof(CanSaveDocEditor));
            OnPropertyChanged(nameof(HasDocEditorError));
        }
    }

    [RelayCommand]
    private async Task SaveDocEditorAsync()
    {
        if (!CanSaveDocEditor) return;
        DocEditorError = null;
        IsDocEditorSaving = true;
        OnPropertyChanged(nameof(CanSaveDocEditor));
        try
        {
            var fileName = DocEditorFileName;
            var text = DocEditorContent ?? "";
            await _workspace.WriteBotDocumentAsync(_bot, fileName, _docEditorOriginalBytes, text);
            _docEditorOriginalBytes = System.Text.Encoding.UTF8.GetBytes(text);
            IsDocEditorOpen = false;
            ErrorNoticeRequested?.Invoke(MobileLangResources.Format(MobileLangResourceKind.BotControlDocEditorSaved, fileName));
            RebuildAll();
        }
        catch (IOException e)
        {
            DocEditorError = e.Message;
            OnPropertyChanged(nameof(HasDocEditorError));
        }
        finally
        {
            IsDocEditorSaving = false;
            OnPropertyChanged(nameof(CanSaveDocEditor));
        }
    }

    [RelayCommand]
    private void BrowseMemoryFolder()
    {
        IsDocEditorOpen = false;
        var memPath = string.IsNullOrEmpty(_bot.HomePath)
            ? "memory"
            : _bot.HomePath.TrimEnd('/', '\\') + "/memory";
        _navigator.ShowFiles(_bot.BackingProject, memPath);
    }

    partial void OnDocEditorErrorChanged(string? value) => OnPropertyChanged(nameof(HasDocEditorError));

    partial void OnSelectedWhoCanAskIndexChanged(int value)
    {
        if (_hydrating || value < 0 || value >= WhoCanAskValues.Length) return;
        var scope = WhoCanAskValues[value];
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotPreferencesAsync(_bot, whoCanAsk: scope),
            () => SelectedWhoCanAskIndex = ResolveWhoCanAskIndex(_bot.WhoCanAsk));
    }

    partial void OnNotifyNeedsPermissionChanged(bool value)
    {
        if (_hydrating) return;
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotPreferencesAsync(_bot, notifyNeedsPermission: value),
            () => NotifyNeedsPermission = _bot.NotifyNeedsPermission);
    }

    partial void OnNotifyTaskCompletedChanged(bool value)
    {
        if (_hydrating) return;
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotPreferencesAsync(_bot, notifyTaskCompleted: value),
            () => NotifyTaskCompleted = _bot.NotifyTaskCompleted);
    }

    partial void OnNotifyUnableToCompleteChanged(bool value)
    {
        if (_hydrating) return;
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotPreferencesAsync(_bot, notifyUnableToComplete: value),
            () => NotifyUnableToComplete = _bot.NotifyUnableToComplete);
    }

    private static int ResolveWhoCanAskIndex(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "members" => 1,
        "anyone" => 2,
        _ => 0,
    };

    private void SyncApprovalRecordsBusyState()
    {
        foreach (var rec in ApprovalRecords)
        {
            rec.SetBusy(IsResolvingWorkItem);
        }
    }

    private void RebuildControlCenter()
    {
        _hydrating = true;
        try
        {
            NotifyNeedsPermission = _bot.NotifyNeedsPermission;
            NotifyTaskCompleted = _bot.NotifyTaskCompleted;
            NotifyUnableToComplete = _bot.NotifyUnableToComplete;
            SelectedWhoCanAskIndex = ResolveWhoCanAskIndex(_bot.WhoCanAsk);
        }
        finally
        {
            _hydrating = false;
        }

        // Scheduled automations count (built-in look-around + memory maintenance + active items)
        var schedCount = (_bot.LookAroundEnabled ? 1 : 0) + (_bot.TidyUpMemoryEnabled ? 1 : 0);
        ScheduledCount = schedCount;

        // Date-grouped Activity timeline (图9) combining filtered active + closed chats
        ActivityGroups.Clear();
        var combinedChats = ActiveChats.Concat(ClosedChats)
            .OrderByDescending(c => c.Chat.ClosedAt ?? c.Chat.LastActivityAt)
            .ToList();
        var today = DateTimeOffset.Now.Date;
        foreach (var grp in combinedChats.GroupBy(c => (c.Chat.ClosedAt ?? c.Chat.LastActivityAt).ToLocalTime().Date))
        {
            var header = FormatDateGroupHeader(grp.Key, today);
            ActivityGroups.Add(new BotActivityGroupViewModel(header, [.. grp]));
        }
        HasActivityGroups = ActivityGroups.Count > 0;

        // Approval & decision records (图10): pending needsYou first, then completed/declined history
        ApprovalRecords.Clear();
        var orderedApprovals = _bot.Items
            .OrderByDescending(i => i.IsNeedsYou)
            .ThenByDescending(i => i.Number)
            .ToList();
        foreach (var item in orderedApprovals)
        {
            ApprovalRecords.Add(new BotApprovalRecordViewModel(item, ResolveWorkItemAsync, IsResolvingWorkItem));
        }
        HasApprovalRecords = ApprovalRecords.Count > 0;
        OnPropertyChanged(nameof(HasNoApprovalRecords));

        // Channel Inbox chats (图13)
        ChannelChats.Clear();
        foreach (var ch in _bot.Chats.Where(c => c.IsChannel).OrderByDescending(c => c.LastActivityAt))
        {
            ChannelChats.Add(new BotChatItemViewModel(ch, OpenChatAsync, OpenChatMenu, ReopenChatAsync));
        }
        HasChannelChats = ChannelChats.Count > 0;
        OnPropertyChanged(nameof(HasNoChannelChats));

        // Notify derived hero/card bindings
        OnPropertyChanged(nameof(IsBotConnected));
        OnPropertyChanged(nameof(IsHostCloudHibernated));
        OnPropertyChanged(nameof(ConnectionStatusText));
        OnPropertyChanged(nameof(ScheduledCountText));
        OnPropertyChanged(nameof(LookAroundScheduleSubtitle));
        OnPropertyChanged(nameof(MemoryScheduleSubtitle));
        OnPropertyChanged(nameof(EnvironmentActionLabel));
        OnPropertyChanged(nameof(PersonaCardPreview));
        OnPropertyChanged(nameof(MemoryCardSubtitle));
        OnPropertyChanged(nameof(PersonaDateStamp));
        OnPropertyChanged(nameof(MemoryDateStamp));
        OnPropertyChanged(nameof(ShareCardGreetingText));
        OnPropertyChanged(nameof(CanSaveDocEditor));
    }

    private static string FormatDateGroupHeader(DateTime localDate, DateTime today)
    {
        if (localDate == today) return MobileLangResources.Get(MobileLangResourceKind.BotControlToday);
        if (localDate == today.AddDays(-1)) return MobileLangResources.Get(MobileLangResourceKind.BotControlYesterday);
        if ((today - localDate).TotalDays is > 1 and < 7)
        {
            return localDate.ToString("dddd", CultureInfo.CurrentUICulture);
        }
        var isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        return isZh
            ? localDate.ToString("yyyy年M月d日", CultureInfo.CurrentUICulture)
            : localDate.ToString("MMM d, yyyy", CultureInfo.CurrentUICulture);
    }
}
