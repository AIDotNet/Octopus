using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Bots;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Bots;

/// <summary>One expandable Bot card inside the root Bots tab (Scheme A: embedded active chats + inline 1-tap approvals).</summary>
public sealed partial class BotAccordionCardViewModel : ObservableObject
{
    private readonly Action<RemoteBot, BotDetailTab> _openDetail;
    private readonly Action<RemoteBot> _openNewChat;
    private readonly Func<RemoteBotChat, Task> _openChat;
    private readonly Func<RemoteBot, RemoteBotWorkItem, string?, Task> _resolveItem;
    private readonly Action<string, bool> _rememberExpanded;

    public BotAccordionCardViewModel(
        RemoteBot bot,
        bool isExpanded,
        Action<RemoteBot, BotDetailTab> openDetail,
        Action<RemoteBot> openNewChat,
        Func<RemoteBotChat, Task> openChat,
        Func<RemoteBot, RemoteBotWorkItem, string?, Task> resolveItem,
        Action<string, bool> rememberExpanded)
    {
        Bot = bot;
        _openDetail = openDetail;
        _openNewChat = openNewChat;
        _openChat = openChat;
        _resolveItem = resolveItem;
        _rememberExpanded = rememberExpanded;

        Name = bot.Name;
        Initial = bot.Name.Length > 0 ? bot.Name[..1].ToUpperInvariant() : "B";
        UsesAppLogo = bot.UsesAppLogo;
        AvatarBrush = BotUiHelpers.ParseBrush(bot.Color, "#5B5BD6");

        var openChats = bot.Chats.Where(c => c.IsOpen)
            .OrderByDescending(c => c.IsHome)
            .ThenByDescending(c => c.IsChannel)
            .ThenByDescending(c => c.LastActivityAt)
            .ToList();
        var pendingItems = bot.Items.Where(i => i.IsNeedsYou).ToList();
        var needsCount = pendingItems.Count + openChats.Count(c => c.Activity == SessionActivity.Waiting);
        var isOffline = !bot.Host.IsOnline;
        var isWorking = !isOffline && bot.IsWorking;

        HasAttention = needsCount > 0;
        CornerBadgeText = needsCount > 99 ? "99+" : needsCount.ToString();
        HasCornerBadge = needsCount > 0;
        IsOffline = isOffline;
        IsWorking = isWorking;

        StatusIsWaiting = !isOffline && needsCount > 0;
        StatusIsWorking = !isOffline && needsCount == 0 && isWorking;
        StatusIsMuted = isOffline || bot.IsPaused || (!StatusIsWaiting && !StatusIsWorking);
        StatusPillText = isOffline
            ? MobileLangResources.Get(MobileLangResourceKind.BotsStatusOffline)
            : bot.IsPaused
                ? MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused)
                : needsCount > 0
                    ? MobileLangResources.Format(MobileLangResourceKind.BotsStatusNeeds, needsCount)
                    : isWorking
                        ? MobileLangResources.Get(MobileLangResourceKind.BotsStatusWorking)
                        : $"{openChats.Count}";

        SubtitleText = MobileLangResources.Format(MobileLangResourceKind.BotsActiveSessionsSubtitle, bot.Host.Name, openChats.Count);
        AllSessionsButtonText = MobileLangResources.Format(MobileLangResourceKind.BotsAllSessionsCount, bot.Chats.Count);
        ConnectorsButtonText = MobileLangResources.Format(MobileLangResourceKind.BotsConnectorsCount, bot.Connectors.Count(c => c.Enabled));

        PendingWorkItems = [.. pendingItems.Select(item => new BotWorkItemRowViewModel(item, (it, opt) => _resolveItem(bot, it, opt)))];
        HasPendingWorkItems = PendingWorkItems.Count > 0;

        ActiveChats = [.. openChats.Select(chat => new BotChatItemViewModel(chat, _openChat, _ => _openDetail(bot, BotDetailTab.Sessions), _openChat))];
        HasActiveChats = ActiveChats.Count > 0;

        IsExpanded = isExpanded;
    }

    public RemoteBot Bot { get; }
    public string Name { get; }
    public string Initial { get; }
    public bool UsesAppLogo { get; }
    public UiBrush AvatarBrush { get; }
    public string SubtitleText { get; }
    public bool HasAttention { get; }
    public bool HasCornerBadge { get; }
    public string CornerBadgeText { get; }
    public bool IsOffline { get; }
    public bool IsWorking { get; }
    public bool StatusIsWaiting { get; }
    public bool StatusIsWorking { get; }
    public bool StatusIsMuted { get; }
    public string StatusPillText { get; }
    public string AllSessionsButtonText { get; }
    public string ConnectorsButtonText { get; }
    public IReadOnlyList<BotWorkItemRowViewModel> PendingWorkItems { get; }
    public bool HasPendingWorkItems { get; }
    public IReadOnlyList<BotChatItemViewModel> ActiveChats { get; }
    public bool HasActiveChats { get; }

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
        _rememberExpanded(Bot.Id, IsExpanded);
    }

    [RelayCommand]
    private void OpenSessions() => _openDetail(Bot, BotDetailTab.Sessions);

    [RelayCommand]
    private void OpenHome() => _openDetail(Bot, BotDetailTab.Home);

    [RelayCommand]
    private void OpenConnectors() => _openDetail(Bot, BotDetailTab.Connectors);

    [RelayCommand]
    private void OpenSettings() => _openDetail(Bot, BotDetailTab.Settings);

    [RelayCommand]
    private void NewChat() => _openNewChat(Bot);
}

public sealed class BotGroupAvatarViewModel(
    string initial,
    UiBrush background,
    string? botId = null,
    string? botName = null,
    string? botColor = null,
    string? botIcon = null,
    RemoteBot? bot = null)
{
    public string Initial { get; } = initial;
    public UiBrush Background { get; } = background;
    public string? BotId { get; } = botId;
    public string? BotName { get; } = botName;
    public string? BotColor { get; } = botColor;
    public string? BotIcon { get; } = botIcon;
    public RemoteBot? Bot { get; } = bot;
}

/// <summary>One Bot Group summary card shown above single Bots inside the root Bots tab.</summary>
public sealed partial class BotGroupCardViewModel : ObservableObject
{
    private readonly Action<RemoteBotGroup> _open;

    public BotGroupCardViewModel(RemoteBotGroup group, Action<RemoteBotGroup> open)
    {
        Group = group;
        _open = open;
        Name = group.Name;
        HostName = group.Host.Name;
        MemberCountText = MobileLangResources.Format(MobileLangResourceKind.BotGroupsMembersCount, group.Host.Name, group.Members.Count);

        var shown = group.Members.Take(4).ToList();
        MemberAvatars =
        [
            .. shown.Select(m =>
            {
                var matchedBot = group.Host.Bots.FirstOrDefault(b => string.Equals(b.Id, m.BotId, StringComparison.Ordinal));
                return new BotGroupAvatarViewModel(
                    m.BotName.Length > 0 ? m.BotName[..1].ToUpperInvariant() : "B",
                    BotUiHelpers.ParseBrush(m.BotColor, "#5B5BD6"),
                    botId: m.BotId,
                    botName: m.BotName,
                    botColor: matchedBot?.Color ?? m.BotColor,
                    botIcon: matchedBot?.Icon ?? m.BotIcon,
                    bot: matchedBot);
            }),
        ];
        var overflow = group.Members.Count - shown.Count;
        HasOverflow = overflow > 0;
        OverflowText = overflow > 0 ? $"+{overflow}" : "";

        var preview = string.IsNullOrWhiteSpace(group.LatestText)
            ? ""
            : string.IsNullOrWhiteSpace(group.LatestAuthorName)
                ? group.LatestText!
                : $"{group.LatestAuthorName}: {group.LatestText}";
        LatestPreview = preview;
        HasLatestPreview = preview.Length > 0;
        LatestTimeText = group.LatestAt.HasValue ? BotUiHelpers.FormatRelativeTime(group.LatestAt.Value) : "";
        HasLatestTime = LatestTimeText.Length > 0;

        PendingApprovalCount = group.PendingApprovalCount;
        HasPendingApprovals = PendingApprovalCount > 0;
        ApprovalBadgeText = HasPendingApprovals
            ? MobileLangResources.Format(MobileLangResourceKind.BotGroupsApprovalsBadge, PendingApprovalCount)
            : "";
        IsWorking = group.Host.IsOnline && group.IsWorking;
        IsUnread = group.IsUnread;
        HasAttention = HasPendingApprovals;
        StatusIsWorking = !HasPendingApprovals && IsWorking;
    }

    public RemoteBotGroup Group { get; }
    public string Name { get; }
    public string HostName { get; }
    public string MemberCountText { get; }
    public IReadOnlyList<BotGroupAvatarViewModel> MemberAvatars { get; }
    public bool HasOverflow { get; }
    public string OverflowText { get; }
    public string LatestPreview { get; }
    public bool HasLatestPreview { get; }
    public string LatestTimeText { get; }
    public bool HasLatestTime { get; }
    public int PendingApprovalCount { get; }
    public bool HasPendingApprovals { get; }
    public string ApprovalBadgeText { get; }
    public bool IsWorking { get; }
    public bool IsUnread { get; }
    public bool HasAttention { get; }
    public bool StatusIsWorking { get; }

    [RelayCommand]
    private void Open() => _open(Group);
}

/// <summary>
/// Unified IM list row in the root Bots tab representing either a single Bot or a multi-Bot Group.
/// Single Bots and Groups share identical 2-line IM geometry and differ primarily by avatar (single tile vs 2×2 group tile).
/// Tapping a Bot lands directly on its Home Chat; tapping a Group opens the collaborative group room.
/// </summary>
public sealed partial class BotUnifiedListItemViewModel : ObservableObject
{
    private readonly Action _open;

    public BotUnifiedListItemViewModel(BotAccordionCardViewModel botCard)
    {
        BotCard = botCard;
        IsBot = true;
        IsGroup = false;
        _open = () => botCard.OpenHomeCommand.Execute(null);

        var bot = botCard.Bot;
        Name = botCard.Name;
        Initial = botCard.Initial;
        UsesAppLogo = botCard.UsesAppLogo;
        ShowBotInitialAvatar = !botCard.UsesAppLogo;
        AvatarBrush = botCard.AvatarBrush;
        GroupAvatars = [];
        HostName = bot.Host.Name;

        var latestChat = bot.Chats
            .OrderByDescending(c => c.LastActivityAt)
            .ThenByDescending(c => c.IsHome)
            .FirstOrDefault();
        var preview = latestChat?.Subtitle?.Trim() ?? "";
        LatestPreview = preview;
        SubtitleLine = preview.Length > 0 ? $"{HostName} · {preview}" : HostName;
        SortTimestamp = latestChat?.LastActivityAt ?? DateTimeOffset.MinValue;
        TimeText = latestChat is not null && latestChat.LastActivityAt != default
            ? BotUiHelpers.FormatRelativeTime(latestChat.LastActivityAt)
            : "";
        HasTime = TimeText.Length > 0;

        HasAttention = botCard.HasAttention;
        HasCornerBadge = botCard.HasCornerBadge;
        CornerBadgeText = botCard.CornerBadgeText;
        StatusIsWaiting = botCard.StatusIsWaiting;
        StatusIsWorking = botCard.StatusIsWorking;
        ShowStatusPill = botCard.StatusIsWaiting || botCard.StatusIsWorking || botCard.IsOffline || bot.IsPaused;
        StatusPillText = botCard.StatusPillText;
    }

    public BotUnifiedListItemViewModel(BotGroupCardViewModel groupCard)
    {
        GroupCard = groupCard;
        IsBot = false;
        IsGroup = true;
        _open = () => groupCard.OpenCommand.Execute(null);

        var group = groupCard.Group;
        Name = groupCard.Name;
        Initial = groupCard.Name.Length > 0 ? groupCard.Name[..1].ToUpperInvariant() : "G";
        UsesAppLogo = false;
        ShowBotInitialAvatar = false;
        AvatarBrush = UiBrush.Transparent;
        GroupAvatars = groupCard.MemberAvatars;
        HostName = groupCard.HostName;
        MemberCountBadge = group.Members.Count.ToString();
        HasMemberCountBadge = group.Members.Count > 0;

        LatestPreview = groupCard.LatestPreview;
        SubtitleLine = groupCard.HasLatestPreview
            ? $"{HostName} · {groupCard.LatestPreview}"
            : groupCard.MemberCountText;
        SortTimestamp = group.LatestAt ?? group.CreatedAt;
        TimeText = groupCard.LatestTimeText;
        HasTime = groupCard.HasLatestTime;

        HasAttention = groupCard.HasAttention;
        HasCornerBadge = groupCard.HasPendingApprovals;
        CornerBadgeText = groupCard.PendingApprovalCount > 99 ? "99+" : groupCard.PendingApprovalCount.ToString();
        StatusIsWaiting = groupCard.HasPendingApprovals;
        StatusIsWorking = groupCard.StatusIsWorking;
        ShowStatusPill = groupCard.HasPendingApprovals || groupCard.StatusIsWorking;
        StatusPillText = groupCard.HasPendingApprovals
            ? groupCard.ApprovalBadgeText
            : MobileLangResources.Get(MobileLangResourceKind.BotsStatusWorking);
    }

    public BotAccordionCardViewModel? BotCard { get; }
    public RemoteBot? Bot => BotCard?.Bot;
    public BotGroupCardViewModel? GroupCard { get; }
    public bool IsBot { get; }
    public bool IsGroup { get; }
    public string Name { get; }
    public string Initial { get; }
    public bool UsesAppLogo { get; }
    public bool ShowBotInitialAvatar { get; }
    public UiBrush AvatarBrush { get; }
    public IReadOnlyList<BotGroupAvatarViewModel> GroupAvatars { get; }
    public string HostName { get; }
    public string MemberCountBadge { get; } = "";
    public bool HasMemberCountBadge { get; }
    public string LatestPreview { get; }
    public string SubtitleLine { get; }
    public DateTimeOffset SortTimestamp { get; }
    public string TimeText { get; }
    public bool HasTime { get; }
    public bool HasAttention { get; }
    public bool HasCornerBadge { get; }
    public string CornerBadgeText { get; }
    public bool StatusIsWaiting { get; }
    public bool StatusIsWorking { get; }
    public bool ShowStatusPill { get; }
    public string StatusPillText { get; }

    [RelayCommand]
    private void Open() => _open();
}

/// <summary>
/// ViewModel for the root Bots tab (Scheme A): cross-host Bot &amp; Bot Group aggregation, accordion session cards,
/// 1-tap work item approval, New Group sheet, New Bot sheet, Import from <c>octopus://bot/import</c> sheet, and quick New Chat sheet.
/// </summary>
public sealed partial class BotsTabViewModel : ObservableObject, IDisposable
{
    private static readonly (string Id, string Color, MobileLangResourceKind Label)[] Templates =
    [
        ("pr", "#3B82D6", MobileLangResourceKind.BotsTemplatePr),
        ("ci", "#D97757", MobileLangResourceKind.BotsTemplateCi),
        ("daily", "#2F9E63", MobileLangResourceKind.BotsTemplateDaily),
        ("blank", "#5B5BD6", MobileLangResourceKind.BotsTemplateBlank),
    ];

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Dictionary<string, bool> _expandedMemory = new(StringComparer.Ordinal);
    private readonly List<RemoteHost> _watchedHosts = [];
    private readonly List<RemoteBot> _watchedBots = [];
    private readonly List<RemoteBotGroup> _watchedGroups = [];

    public BotsTabViewModel(IRemoteWorkspace workspace, INavigator navigator)
    {
        _workspace = workspace;
        _navigator = navigator;
        TemplateLabels = [.. Templates.Select(t => MobileLangResources.Get(t.Label))];
        GroupReplyModeLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.BotGroupsReplyModeBot),
            MobileLangResources.Get(MobileLangResourceKind.BotGroupsReplyModeAll),
            MobileLangResources.Get(MobileLangResourceKind.BotGroupsReplyModeMentions),
        ];

        _workspace.Hosts.CollectionChanged += OnStructureChanged;
        Rebuild();
    }

    public event Action? SummaryChanged;

    public IReadOnlyList<string> TemplateLabels { get; }
    public IReadOnlyList<string> GroupReplyModeLabels { get; }
    public ObservableCollection<BotGroupCardViewModel> VisibleGroups { get; } = [];
    public ObservableCollection<BotAccordionCardViewModel> VisibleBots { get; } = [];
    public ObservableCollection<BotUnifiedListItemViewModel> VisibleItems { get; } = [];
    public ObservableCollection<string> OnlineHostNames { get; } = [];
    public ObservableCollection<string> AvailableAgentNames { get; } = [];
    public ObservableCollection<BotAgentChoiceItem> AvailableAgentItems { get; } = [];
    public ObservableCollection<string> QuickChatAgentNames { get; } = [];
    public ObservableCollection<BotAgentChoiceItem> QuickChatAgentItems { get; } = [];
    public ObservableCollection<BotGroupMemberToggleViewModel> NewGroupMemberChoices { get; } = [];

    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll), nameof(IsFilterNeeds), nameof(IsFilterWorking), nameof(IsFilterGroups))]
    public partial int SelectedFilter { get; set; } // 0 = All, 1 = Needs, 2 = Working, 3 = Groups

    [ObservableProperty] public partial int TotalBotCount { get; private set; }
    [ObservableProperty] public partial int TotalNeedsCount { get; private set; }
    [ObservableProperty] public partial int TotalWorkingCount { get; private set; }
    [ObservableProperty] public partial int TotalGroupCount { get; private set; }
    [ObservableProperty] public partial int TotalGroupApprovalCount { get; private set; }
    [ObservableProperty] public partial bool HasBots { get; private set; }
    [ObservableProperty] public partial bool HasVisibleBots { get; private set; }
    [ObservableProperty] public partial bool HasGroups { get; private set; }
    [ObservableProperty] public partial bool HasVisibleGroups { get; private set; }
    [ObservableProperty] public partial bool HasVisibleItems { get; private set; }
    [ObservableProperty] public partial bool HasOnlineHosts { get; private set; }
    [ObservableProperty] public partial string FilterAllText { get; private set; } = "";
    [ObservableProperty] public partial string FilterNeedsText { get; private set; } = "";
    [ObservableProperty] public partial string FilterWorkingText { get; private set; } = "";
    [ObservableProperty] public partial string FilterGroupsText { get; private set; } = "";
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }

    // Unified '+' Add ActionSheet (New Bot / New Group / Import Bot)
    [ObservableProperty] public partial bool IsAddMenuOpen { get; set; }

    // New Bot Group Sheet
    [ObservableProperty] public partial bool IsNewGroupOpen { get; set; }
    [ObservableProperty] public partial string NewGroupName { get; set; } = "";
    [ObservableProperty] public partial int SelectedGroupHostIndex { get; set; }
    [ObservableProperty] public partial int SelectedGroupReplyModeIndex { get; set; } = 2; // 0 = Bot, 1 = All, 2 = Mentions

    // New Bot Sheet
    [ObservableProperty] public partial bool IsNewBotOpen { get; set; }
    [ObservableProperty] public partial string NewBotName { get; set; } = "";
    [ObservableProperty] public partial int SelectedHostIndex { get; set; }
    [ObservableProperty] public partial int SelectedAgentIndex { get; set; }
    [ObservableProperty] public partial int SelectedTemplateIndex { get; set; }
    [ObservableProperty] public partial string NewBotSoul { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewBotAvatarSummary))]
    public partial string NewBotAvatarColor { get; set; } = BotAvatarSpec.DefaultColorHex;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewBotAvatarSummary))]
    public partial string NewBotAvatarIcon { get; set; } = BotAvatarSpec.ForTemplate("blank").FormatIcon();

    public string NewBotAvatarSummary
    {
        get
        {
            var isZh = MobileLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return BotAvatarSpec.Resolve(NewBotAvatarIcon, NewBotAvatarColor).FormatSummary(isZh);
        }
    }

    // Import Bot Sheet
    [ObservableProperty] public partial bool IsImportOpen { get; set; }
    [ObservableProperty] public partial string ImportLink { get; set; } = "";
    public bool CanImportBot => !string.IsNullOrWhiteSpace(ImportLink);

    partial void OnImportLinkChanged(string value) => OnPropertyChanged(nameof(CanImportBot));

    // Quick New Chat Sheet
    [ObservableProperty] public partial bool IsNewChatOpen { get; set; }
    [ObservableProperty] public partial RemoteBot? NewChatTargetBot { get; private set; }
    [ObservableProperty] public partial int SelectedQuickChatAgentIndex { get; set; }
    [ObservableProperty] public partial string QuickChatTitle { get; set; } = "";

    public bool HasAnyBotsOrGroups => HasBots || HasGroups;
    public bool ShowSingleBotsHeader => HasVisibleGroups && HasVisibleBots;
    public bool IsEmpty => !HasBots && !HasGroups;
    public bool IsFilteredEmpty => HasAnyBotsOrGroups && !HasVisibleBots && !HasVisibleGroups;
    public bool IsFilterAll => SelectedFilter == 0;
    public bool IsFilterNeeds => SelectedFilter == 1;
    public bool IsFilterWorking => SelectedFilter == 2;
    public bool IsFilterGroups => SelectedFilter == 3;
    public bool ShowGroupsFilterChip => HasGroups;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasNoOnlineHosts => !HasOnlineHosts;
    public bool HasNewGroupMemberChoices => NewGroupMemberChoices.Count > 0;
    public bool HasNoNewGroupMemberChoices => NewGroupMemberChoices.Count == 0;
    public string QuickChatSheetTitle => NewChatTargetBot is null
        ? MobileLangResources.Get(MobileLangResourceKind.BotsNewChatTitle)
        : $"{NewChatTargetBot.Name} · {MobileLangResources.Get(MobileLangResourceKind.BotsNewChatTitle)}";

    partial void OnSearchQueryChanged(string value) => RebuildVisible();
    partial void OnSelectedFilterChanged(int value) => RebuildVisible();
    partial void OnSelectedHostIndexChanged(int value) => RebuildAgentsForSelectedHost();
    partial void OnSelectedGroupHostIndexChanged(int value) => RebuildNewGroupMemberChoices();
    partial void OnHasBotsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasAnyBotsOrGroups));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFilteredEmpty));
    }
    partial void OnHasGroupsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasAnyBotsOrGroups));
        OnPropertyChanged(nameof(ShowGroupsFilterChip));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsFilteredEmpty));
        if (!value && SelectedFilter == 3) SelectedFilter = 0;
    }
    partial void OnHasVisibleBotsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSingleBotsHeader));
        OnPropertyChanged(nameof(IsFilteredEmpty));
    }
    partial void OnHasVisibleGroupsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSingleBotsHeader));
        OnPropertyChanged(nameof(IsFilteredEmpty));
    }
    partial void OnHasOnlineHostsChanged(bool value) => OnPropertyChanged(nameof(HasNoOnlineHosts));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    [RelayCommand]
    private void SelectFilterAll() => SelectedFilter = 0;

    [RelayCommand]
    private void SelectFilterNeeds() => SelectedFilter = 1;

    [RelayCommand]
    private void SelectFilterWorking() => SelectedFilter = 2;

    [RelayCommand]
    private void SelectFilterGroups() => SelectedFilter = 3;

    [RelayCommand]
    private void OpenAddMenu() => IsAddMenuOpen = true;

    [RelayCommand]
    private void OpenNewGroup()
    {
        IsAddMenuOpen = false;
        ErrorMessage = null;
        NewGroupName = "";
        SelectedGroupReplyModeIndex = 2;
        RebuildHostChoices();
        var online = GetOnlinePairedHosts();
        if (SelectedGroupHostIndex < 0 || SelectedGroupHostIndex >= online.Count)
        {
            SelectedGroupHostIndex = 0;
        }
        RebuildNewGroupMemberChoices();
        IsNewGroupOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmCreateGroupAsync()
    {
        var host = GetSelectedGroupOnlineHost();
        if (host is null)
        {
            ErrorMessage = MobileLangResources.Get(MobileLangResourceKind.BotsNoOnlineHostHint);
            return;
        }
        var selectedBotIds = NewGroupMemberChoices.Where(m => m.IsSelected).Select(m => m.BotId).ToList();
        if (selectedBotIds.Count == 0)
        {
            ErrorMessage = MobileLangResources.Get(MobileLangResourceKind.BotGroupsNewMembersRequired);
            return;
        }
        var replyModeKind = SelectedGroupReplyModeIndex switch
        {
            0 => "bot",
            1 => "all",
            _ => "mentions",
        };
        var replyModeBotId = replyModeKind == "bot" ? selectedBotIds[0] : null;
        var name = string.IsNullOrWhiteSpace(NewGroupName)
            ? MobileLangResources.Get(MobileLangResourceKind.BotGroupsSectionHeader)
            : NewGroupName.Trim();

        await RunAsync(async () =>
        {
            var created = await _workspace.CreateBotGroupAsync(host, new CreateRemoteBotGroupRequest(name, selectedBotIds, replyModeKind, replyModeBotId));
            IsNewGroupOpen = false;
            Rebuild();
            _navigator.ShowBotGroup(created);
        });
    }

    [RelayCommand]
    private void OpenNewBot()
    {
        IsAddMenuOpen = false;
        ErrorMessage = null;
        NewBotName = "";
        NewBotSoul = "";
        SelectedTemplateIndex = 0;
        var initialAvatar = BotAvatarSpec.Randomize();
        NewBotAvatarColor = initialAvatar.ColorHex;
        NewBotAvatarIcon = initialAvatar.FormatIcon();
        RebuildHostChoices();
        IsNewBotOpen = true;
    }

    [RelayCommand]
    private void RandomizeNewBotAvatar()
    {
        var next = BotAvatarSpec.Randomize();
        NewBotAvatarColor = next.ColorHex;
        NewBotAvatarIcon = next.FormatIcon();
    }

    [RelayCommand]
    private void OpenImportBot()
    {
        IsAddMenuOpen = false;
        ErrorMessage = null;
        ImportLink = "";
        RebuildHostChoices();
        IsImportOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmCreateBotAsync()
    {
        var host = GetSelectedOnlineHost();
        if (host is null)
        {
            ErrorMessage = MobileLangResources.Get(MobileLangResourceKind.BotsNoOnlineHostHint);
            return;
        }
        var tpl = SelectedTemplateIndex >= 0 && SelectedTemplateIndex < Templates.Length ? Templates[SelectedTemplateIndex] : Templates[0];
        var agentId = SelectedAgentIndex >= 0 && SelectedAgentIndex < host.Agents.Count ? host.Agents[SelectedAgentIndex].Id : host.Agents.FirstOrDefault()?.Id;
        var name = string.IsNullOrWhiteSpace(NewBotName) ? MobileLangResources.Get(tpl.Label) : NewBotName.Trim();
        await RunAsync(async () =>
        {
            var created = await _workspace.CreateBotAsync(host, new CreateRemoteBotRequest(
                name,
                agentId,
                string.IsNullOrWhiteSpace(NewBotAvatarColor) ? tpl.Color : NewBotAvatarColor,
                tpl.Id,
                string.IsNullOrWhiteSpace(NewBotSoul) ? null : NewBotSoul.Trim(),
                Icon: NewBotAvatarIcon));
            IsNewBotOpen = false;
            _expandedMemory[created.Id] = true;
            Rebuild();
            _navigator.ShowBot(created, BotDetailTab.Sessions);
        });
    }

    [RelayCommand]
    private async Task ConfirmImportBotAsync()
    {
        var host = GetSelectedOnlineHost();
        if (host is null)
        {
            ErrorMessage = MobileLangResources.Get(MobileLangResourceKind.BotsNoOnlineHostHint);
            return;
        }
        var link = ImportLink.Trim();
        if (link.Length == 0) return;
        await RunAsync(async () =>
        {
            var imported = await _workspace.ImportBotAsync(host, link);
            IsImportOpen = false;
            _expandedMemory[imported.Id] = true;
            Rebuild();
            _navigator.ShowBot(imported, BotDetailTab.Sessions);
        });
    }

    [RelayCommand]
    private async Task ConfirmQuickNewChatAsync()
    {
        var bot = NewChatTargetBot;
        if (bot is null) return;
        var agents = bot.Host.Agents;
        var agentId = SelectedQuickChatAgentIndex >= 0 && SelectedQuickChatAgentIndex < agents.Count
            ? agents[SelectedQuickChatAgentIndex].Id
            : bot.AgentId;
        var title = string.IsNullOrWhiteSpace(QuickChatTitle) ? null : QuickChatTitle.Trim();
        await RunAsync(async () =>
        {
            var chat = await _workspace.CreateBotChatAsync(bot, new CreateRemoteBotChatRequest(agentId, title));
            IsNewChatOpen = false;
            _expandedMemory[bot.Id] = true;
            Rebuild();
            _navigator.ShowSession(chat.ToRemoteSession());
        });
    }

    private void OpenQuickNewChat(RemoteBot bot)
    {
        ErrorMessage = null;
        NewChatTargetBot = bot;
        QuickChatTitle = "";
        QuickChatAgentNames.Clear();
        QuickChatAgentItems.Clear();
        var defaultIdx = 0;
        for (var i = 0; i < bot.Host.Agents.Count; i++)
        {
            QuickChatAgentNames.Add(bot.Host.Agents[i].Name);
            QuickChatAgentItems.Add(new BotAgentChoiceItem(bot.Host.Agents[i].Id, bot.Host.Agents[i].Name));
            if (string.Equals(bot.Host.Agents[i].Id, bot.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                defaultIdx = i;
            }
        }
        if (QuickChatAgentNames.Count == 0)
        {
            QuickChatAgentNames.Add(bot.AgentId);
            QuickChatAgentItems.Add(new BotAgentChoiceItem(bot.AgentId, bot.AgentId));
        }
        SelectedQuickChatAgentIndex = defaultIdx;
        OnPropertyChanged(nameof(QuickChatSheetTitle));
        IsNewChatOpen = true;
    }

    private async Task OpenChatAsync(RemoteBotChat chat)
    {
        await RunAsync(async () =>
        {
            var opened = chat.IsOpen ? chat : await _workspace.OpenBotChatAsync(chat);
            _navigator.ShowSession(opened.ToRemoteSession());
        });
    }

    private async Task ResolveWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? chosenOption)
    {
        await RunAsync(async () =>
        {
            await _workspace.ResolveBotWorkItemAsync(bot, item, chosenOption);
            Rebuild();
        });
    }

    public void Rebuild()
    {
        UnwatchAll();
        WatchAll();
        RebuildHostChoices();
        RebuildVisible();
    }

    private void RebuildVisible()
    {
        var allGroups = _workspace.Hosts
            .Where(h => h.IsPaired)
            .SelectMany(h => h.BotGroups)
            .OrderByDescending(g => g.PendingApprovalCount > 0)
            .ThenByDescending(g => g.IsWorking)
            .ThenByDescending(g => g.LatestAt ?? g.CreatedAt)
            .ToList();

        var allBots = _workspace.Hosts
            .Where(h => h.IsPaired)
            .SelectMany(h => h.Bots)
            .OrderByDescending(b => b.NeedsAttentionCount > 0)
            .ThenByDescending(b => b.IsWorking)
            .ThenByDescending(b => b.Host.IsOnline)
            .ToList();

        TotalGroupCount = allGroups.Count;
        TotalGroupApprovalCount = allGroups.Sum(g => g.PendingApprovalCount);
        HasGroups = allGroups.Count > 0;

        TotalBotCount = allBots.Count;
        TotalNeedsCount = allBots.Sum(b => b.NeedsAttentionCount);
        TotalWorkingCount = allBots.Count(b => b.IsWorking);
        HasBots = allBots.Count > 0;

        FilterAllText = MobileLangResources.Format(MobileLangResourceKind.BotsFilterAll, TotalBotCount + TotalGroupCount);
        FilterNeedsText = MobileLangResources.Format(MobileLangResourceKind.BotsFilterNeeds, TotalNeedsCount + TotalGroupApprovalCount);
        FilterWorkingText = MobileLangResources.Format(MobileLangResourceKind.BotsFilterWorking, TotalWorkingCount + allGroups.Count(g => g.IsWorking));
        FilterGroupsText = MobileLangResources.Format(MobileLangResourceKind.BotsFilterGroups, TotalGroupCount);

        var q = SearchQuery.Trim();
        var filteredGroups = allGroups.Where(g =>
        {
            if (SelectedFilter == 1 && g.PendingApprovalCount == 0)
            {
                return false;
            }
            if (SelectedFilter == 2 && !g.IsWorking)
            {
                return false;
            }
            if (q.Length == 0)
            {
                return true;
            }
            return g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || g.Host.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (g.LatestText?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || g.Members.Any(m => m.BotName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        VisibleGroups.Clear();
        foreach (var group in filteredGroups)
        {
            VisibleGroups.Add(new BotGroupCardViewModel(group, g => _navigator.ShowBotGroup(g)));
        }
        HasVisibleGroups = VisibleGroups.Count > 0;

        var filtered = allBots.Where(b =>
        {
            if (SelectedFilter == 3)
            {
                return false;
            }
            if (SelectedFilter == 1 && b.NeedsAttentionCount == 0)
            {
                return false;
            }
            if (SelectedFilter == 2 && !b.IsWorking)
            {
                return false;
            }
            if (q.Length == 0)
            {
                return true;
            }
            return b.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Host.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || b.Chats.Any(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || (c.Subtitle?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        }).ToList();

        VisibleBots.Clear();
        foreach (var bot in filtered)
        {
            var expanded = _expandedMemory.TryGetValue(bot.Id, out var saved)
                ? saved
                : (bot.NeedsAttentionCount > 0 || bot.IsWorking || filtered.Count <= 3);
            VisibleBots.Add(new BotAccordionCardViewModel(
                bot,
                expanded,
                openDetail: (b, tab) => _navigator.ShowBot(b, tab),
                openNewChat: OpenQuickNewChat,
                openChat: OpenChatAsync,
                resolveItem: ResolveWorkItemAsync,
                rememberExpanded: (id, exp) => _expandedMemory[id] = exp));
        }

        HasVisibleBots = VisibleBots.Count > 0;

        // Build unified IM list merging Bots and Groups (differentiated solely by avatar style), ordered by urgency & recency.
        List<BotUnifiedListItemViewModel> unified = [with(capacity: VisibleBots.Count + VisibleGroups.Count)];
        foreach (var groupCard in VisibleGroups)
        {
            unified.Add(new BotUnifiedListItemViewModel(groupCard));
        }
        foreach (var botCard in VisibleBots)
        {
            unified.Add(new BotUnifiedListItemViewModel(botCard));
        }
        unified.Sort(static (a, b) =>
        {
            var attnCmp = b.HasAttention.CompareTo(a.HasAttention);
            if (attnCmp != 0) return attnCmp;
            var workCmp = b.StatusIsWorking.CompareTo(a.StatusIsWorking);
            if (workCmp != 0) return workCmp;
            var timeCmp = b.SortTimestamp.CompareTo(a.SortTimestamp);
            if (timeCmp != 0) return timeCmp;
            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });

        VisibleItems.Clear();
        foreach (var item in unified) VisibleItems.Add(item);
        HasVisibleItems = VisibleItems.Count > 0;
        SummaryChanged?.Invoke();
    }

    private List<RemoteHost> GetOnlinePairedHosts() =>
        [.. _workspace.Hosts.Where(h => h.IsPaired && h.IsOnline)];

    private RemoteHost? GetSelectedOnlineHost()
    {
        var online = GetOnlinePairedHosts();
        if (online.Count == 0)
        {
            return null;
        }
        return SelectedHostIndex >= 0 && SelectedHostIndex < online.Count ? online[SelectedHostIndex] : online[0];
    }

    private RemoteHost? GetSelectedGroupOnlineHost()
    {
        var online = GetOnlinePairedHosts();
        if (online.Count == 0)
        {
            return null;
        }
        return SelectedGroupHostIndex >= 0 && SelectedGroupHostIndex < online.Count ? online[SelectedGroupHostIndex] : online[0];
    }

    private void RebuildHostChoices()
    {
        var online = GetOnlinePairedHosts();
        OnlineHostNames.Clear();
        foreach (var host in online)
        {
            OnlineHostNames.Add(host.Name);
        }
        HasOnlineHosts = online.Count > 0;
        if (SelectedHostIndex < 0 || SelectedHostIndex >= online.Count)
        {
            SelectedHostIndex = 0;
        }
        if (SelectedGroupHostIndex < 0 || SelectedGroupHostIndex >= online.Count)
        {
            SelectedGroupHostIndex = 0;
        }
        RebuildAgentsForSelectedHost();
        RebuildNewGroupMemberChoices();
    }

    private void RebuildNewGroupMemberChoices()
    {
        NewGroupMemberChoices.Clear();
        var host = GetSelectedGroupOnlineHost();
        if (host is not null)
        {
            foreach (var bot in host.Bots)
            {
                NewGroupMemberChoices.Add(new BotGroupMemberToggleViewModel(
                    bot.Id,
                    bot.Name,
                    bot.Color,
                    BotUiHelpers.ResolveAgentDisplayName(host, bot.AgentId),
                    isSelected: true,
                    botIcon: bot.Icon,
                    bot: bot));
            }
        }
        OnPropertyChanged(nameof(HasNewGroupMemberChoices));
        OnPropertyChanged(nameof(HasNoNewGroupMemberChoices));
    }

    private void RebuildAgentsForSelectedHost()
    {
        AvailableAgentNames.Clear();
        AvailableAgentItems.Clear();
        var host = GetSelectedOnlineHost();
        if (host is not null)
        {
            foreach (var agent in host.Agents)
            {
                AvailableAgentNames.Add(agent.Name);
                AvailableAgentItems.Add(new BotAgentChoiceItem(agent.Id, agent.Name));
            }
        }
        if (AvailableAgentNames.Count == 0)
        {
            AvailableAgentNames.Add("Claude");
            AvailableAgentItems.Add(new BotAgentChoiceItem("claude", "Claude"));
        }
        if (SelectedAgentIndex < 0 || SelectedAgentIndex >= AvailableAgentNames.Count) SelectedAgentIndex = 0;
    }

    private async Task RunAsync(Func<Task> action)
    {
        ErrorMessage = null;
        try
        {
            await action();
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
        }
    }

    private void WatchAll()
    {
        foreach (var host in _workspace.Hosts)
        {
            _watchedHosts.Add(host);
            host.PropertyChanged += OnHostChanged;
            host.Bots.CollectionChanged += OnStructureChanged;
            host.BotGroups.CollectionChanged += OnStructureChanged;
            foreach (var bot in host.Bots)
            {
                _watchedBots.Add(bot);
                bot.PropertyChanged += OnBotChanged;
                bot.Chats.CollectionChanged += OnStructureChanged;
                bot.Items.CollectionChanged += OnStructureChanged;
                bot.Connectors.CollectionChanged += OnStructureChanged;
            }
            foreach (var group in host.BotGroups)
            {
                _watchedGroups.Add(group);
                group.PropertyChanged += OnBotChanged;
                group.Members.CollectionChanged += OnStructureChanged;
                group.Threads.CollectionChanged += OnStructureChanged;
            }
        }
    }

    private void UnwatchAll()
    {
        foreach (var group in _watchedGroups)
        {
            group.PropertyChanged -= OnBotChanged;
            group.Members.CollectionChanged -= OnStructureChanged;
            group.Threads.CollectionChanged -= OnStructureChanged;
        }
        _watchedGroups.Clear();
        foreach (var bot in _watchedBots)
        {
            bot.PropertyChanged -= OnBotChanged;
            bot.Chats.CollectionChanged -= OnStructureChanged;
            bot.Items.CollectionChanged -= OnStructureChanged;
            bot.Connectors.CollectionChanged -= OnStructureChanged;
        }
        _watchedBots.Clear();
        foreach (var host in _watchedHosts)
        {
            host.PropertyChanged -= OnHostChanged;
            host.Bots.CollectionChanged -= OnStructureChanged;
            host.BotGroups.CollectionChanged -= OnStructureChanged;
        }
        _watchedHosts.Clear();
    }

    private void OnStructureChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();
    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteHost.Link) or nameof(RemoteHost.IsPaired)) Rebuild();
    }
    private void OnBotChanged(object? sender, PropertyChangedEventArgs e) => RebuildVisible();

    public void Dispose()
    {
        _workspace.Hosts.CollectionChanged -= OnStructureChanged;
        UnwatchAll();
    }
}
