using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.Svg;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common.Icons;
using Octopus.Core.Bots;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Bots;

public enum BotDetailTab
{
    Sessions = 0,
    Home = 1,
    Connectors = 2,
    Settings = 3,
    Identity = 4,
    Channels = 5,
}

/// <summary>One selectable CLI/agent option paired with its brand id so mobile pickers can render <see cref="AgentIcon"/>.</summary>
public sealed record BotAgentChoiceItem(string Id, string Name);

/// <summary>One selectable model option paired with its resolved provider icon key for <see cref="ModelIconView"/>.</summary>
public sealed record BotModelChoiceItem(string Id, string Label, string? IconKey)
{
    public bool HasIcon => !string.IsNullOrEmpty(IconKey);
}

public sealed partial class BotWorkItemOptionViewModel : ObservableObject
{
    private readonly Func<string, Task> _choose;

    public BotWorkItemOptionViewModel(string label, Func<string, Task> choose, bool isBusy = false)
    {
        Label = label;
        _choose = choose;
        IsBusy = isBusy;
    }

    public string Label { get; }
    [ObservableProperty] public partial bool IsBusy { get; set; }

    [RelayCommand]
    private Task ChooseAsync() => IsBusy ? Task.CompletedTask : _choose(Label);
}

public sealed class BotWorkItemRowViewModel
{
    public BotWorkItemRowViewModel(RemoteBotWorkItem item, Func<RemoteBotWorkItem, string?, Task> resolve, bool isBusy = false)
    {
        Item = item;
        NumberText = $"#{item.Number}";
        Title = item.Title;
        Question = item.Question ?? "";
        HasQuestion = !string.IsNullOrWhiteSpace(item.Question);
        IsNeedsYou = item.IsNeedsYou;
        IsWorking = item.IsWorking;
        StatusText = item.IsNeedsYou
            ? MobileLangResources.Format(MobileLangResourceKind.BotsStatusNeeds, 1)
            : item.IsWorking
                ? MobileLangResources.Get(MobileLangResourceKind.BotsStatusWorking)
                : (item.Status ?? "").ToLowerInvariant() switch
                {
                    "paused" => MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused),
                    "offline" => MobileLangResources.Get(MobileLangResourceKind.BotsStatusOffline),
                    _ => MobileLangResources.Get(MobileLangResourceKind.StatusWaiting),
                };
        Options = [.. item.Options.Select(opt => new BotWorkItemOptionViewModel(opt, chosen => resolve(item, chosen), isBusy))];
    }

    public RemoteBotWorkItem Item { get; }
    public string NumberText { get; }
    public string Title { get; }
    public string Question { get; }
    public bool HasQuestion { get; }
    public bool IsNeedsYou { get; }
    public bool IsWorking { get; }
    public string StatusText { get; }
    public IReadOnlyList<BotWorkItemOptionViewModel> Options { get; }

    public void SetBusy(bool busy)
    {
        foreach (var option in Options)
        {
            option.IsBusy = busy;
        }
    }
}

public sealed partial class BotChatItemViewModel : ObservableObject
{
    private readonly Func<RemoteBotChat, Task> _open;
    private readonly Action<RemoteBotChat> _openMenu;
    private readonly Func<RemoteBotChat, Task> _reopen;

    public BotChatItemViewModel(
        RemoteBotChat chat,
        Func<RemoteBotChat, Task> open,
        Action<RemoteBotChat> openMenu,
        Func<RemoteBotChat, Task> reopen)
    {
        Chat = chat;
        _open = open;
        _openMenu = openMenu;
        _reopen = reopen;
        Title = chat.Title;
        Subtitle = string.IsNullOrWhiteSpace(chat.Subtitle) ? (chat.AgentId ?? chat.Bot.AgentId) : chat.Subtitle!;
        IsHome = chat.IsHome;
        IsChannel = chat.IsChannel;
        IsOpen = chat.IsOpen;
        IsClosed = !chat.IsOpen;
        IsWaiting = chat.IsOpen && chat.Activity == SessionActivity.Waiting;
        IsWorking = chat.IsOpen && chat.Activity == SessionActivity.Working;
        HasStatus = IsWaiting || IsWorking;
        StatusText = IsWaiting
            ? MobileLangResources.Get(MobileLangResourceKind.StatusWaiting)
            : IsWorking
                ? MobileLangResources.Get(MobileLangResourceKind.StatusWorking)
                : "";
        var effectiveAgentId = chat.AgentId ?? chat.Bot.AgentId;
        AgentId = effectiveAgentId;
        AgentName = chat.Bot.Host.Agents.FirstOrDefault(a => string.Equals(a.Id, effectiveAgentId, StringComparison.OrdinalIgnoreCase))?.Name ?? effectiveAgentId;
        if (chat.IsChannel)
        {
            (AgentInitial, AgentTint) = ResolveChannelBadge(chat.Title);
        }
        else
        {
            AgentInitial = BotUiHelpers.AgentInitial(effectiveAgentId);
            AgentTint = BotUiHelpers.AgentBrush(effectiveAgentId);
        }
        TimeText = BotUiHelpers.FormatRelativeTime(chat.ClosedAt ?? chat.LastActivityAt);
    }

    private static (string Initial, UiBrush Tint) ResolveChannelBadge(string title)
    {
        var isZh = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        if (title.Contains("Telegram", StringComparison.OrdinalIgnoreCase))
        {
            return ("TG", BotUiHelpers.ParseBrush("#2AABEE", "#2AABEE"));
        }
        if (title.Contains("飞书", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Feishu", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Lark", StringComparison.OrdinalIgnoreCase))
        {
            var badge = isZh
                ? "飞"
                : title.Contains("Lark", StringComparison.OrdinalIgnoreCase)
                  && !title.Contains("Feishu", StringComparison.OrdinalIgnoreCase)
                    ? "LK"
                    : "FS";
            return (badge, BotUiHelpers.ParseBrush("#3370FF", "#3370FF"));
        }
        if (title.Contains("钉钉", StringComparison.OrdinalIgnoreCase)
            || title.Contains("DingTalk", StringComparison.OrdinalIgnoreCase))
        {
            return (isZh ? "钉" : "DT", BotUiHelpers.ParseBrush("#007FFF", "#007FFF"));
        }
        if (title.Contains("企业微信", StringComparison.OrdinalIgnoreCase)
            || title.Contains("企微", StringComparison.OrdinalIgnoreCase)
            || title.Contains("WeCom", StringComparison.OrdinalIgnoreCase))
        {
            return (isZh ? "企" : "WC", BotUiHelpers.ParseBrush("#2B7CE9", "#2B7CE9"));
        }
        if (title.Contains("微信", StringComparison.OrdinalIgnoreCase)
            || title.Contains("WeChat", StringComparison.OrdinalIgnoreCase))
        {
            return (isZh ? "微" : "WX", BotUiHelpers.ParseBrush("#07C160", "#07C160"));
        }
        return ("CH", BotUiHelpers.ParseBrush("#0EA5E9", "#0EA5E9"));
    }

    public RemoteBotChat Chat { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public bool IsHome { get; }
    public bool IsChannel { get; }
    public bool IsOpen { get; }
    public bool IsClosed { get; }
    public bool IsWaiting { get; }
    public bool IsWorking { get; }
    public bool HasStatus { get; }
    public string StatusText { get; }
    public string AgentId { get; }
    public string AgentName { get; }
    public string AgentInitial { get; }
    public UiBrush AgentTint { get; }
    public string TimeText { get; }

    [RelayCommand]
    private Task OpenAsync() => _open(Chat);

    [RelayCommand]
    private void OpenMenu() => _openMenu(Chat);

    [RelayCommand]
    private Task ReopenAsync() => _reopen(Chat);
}

public sealed partial class BotConnectorCategoryItemViewModel : ObservableObject
{
    private readonly Action<string> _select;

    public BotConnectorCategoryItemViewModel(string id, string name, int count, bool isSelected, Action<string> select)
    {
        Id = id;
        Name = name;
        Count = count;
        LabelText = $"{name} ({count})";
        IsSelected = isSelected;
        _select = select;
    }

    public string Id { get; }
    public string Name { get; }
    public int Count { get; }
    public string LabelText { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => _select(Id);
}

public sealed partial class BotConnectorCatalogItemViewModel
{
    private readonly Action<int> _select;

    public BotConnectorCatalogItemViewModel(
        Octopus.Core.Bots.ConnectorAppDefinition app,
        int appIndex,
        bool isChineseUi,
        bool isConnected,
        Action<int> select)
    {
        AppId = app.Id;
        AppIndex = appIndex;
        Name = app.DisplayName(isChineseUi);
        CategoryId = app.CategoryId;
        Description = isChineseUi ? app.DescriptionZh : app.DescriptionEn;
        BadgeText = app.BadgeText;
        BadgeBrush = BotUiHelpers.ParseBrush(app.AccentColor, "#5B5BD6");
        IsNoAuth = string.Equals(app.AuthMode, "none", StringComparison.OrdinalIgnoreCase);
        IsApiKey = string.Equals(app.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase);
        AuthBadgeText = BotUiHelpers.ResolveConnectorAuthLabel(app.AuthMode);
        IsConnected = isConnected;
        _select = select;
    }

    public string AppId { get; }
    public int AppIndex { get; }
    public string Name { get; }
    public string CategoryId { get; }
    public string Description { get; }
    public string BadgeText { get; }
    public UiBrush BadgeBrush { get; }
    public string AuthBadgeText { get; }
    public bool IsNoAuth { get; }
    public bool IsApiKey { get; }
    public bool IsConnected { get; }

    [RelayCommand]
    private void Select() => _select(AppIndex);
}

public sealed partial class BotConnectorRowViewModel : ObservableObject
{
    private readonly Func<RemoteBotConnector, bool, Task>? _toggle;
    private readonly Action<RemoteBotConnector>? _edit;
    private bool _reverting;

    public BotConnectorRowViewModel(RemoteBotConnector connector, Func<RemoteBotConnector, bool, Task> toggle, Action<RemoteBotConnector>? edit = null)
    {
        _edit = edit;
        Connector = connector;
        AppId = connector.AppId;
        var app = Octopus.Core.Bots.BotCatalog.FindConnectorApp(connector.AppId);
        var isZh = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        Name = app is not null ? app.DisplayName(isZh) : connector.DisplayName;
        Url = string.IsNullOrWhiteSpace(connector.Url)
            ? (app is not null ? (isZh ? app.DescriptionZh : app.DescriptionEn) : connector.AppId)
            : BotUiHelpers.FormatSafeConnectorUrl(connector.Url!, app);
        TransportBadge = string.Equals(connector.Transport, "sse", StringComparison.OrdinalIgnoreCase) ? "SSE" : "HTTP";
        BadgeText = app?.BadgeText ?? (Name.Length > 0 ? Name[..Math.Min(2, Name.Length)].ToUpperInvariant() : "MC");
        BadgeBrush = BotUiHelpers.ParseBrush(app?.AccentColor ?? BotUiHelpers.ConnectorColor(connector.AppId), "#5B5BD6");

        var effectiveAuth = !string.IsNullOrWhiteSpace(connector.AuthMode) ? connector.AuthMode : (app?.AuthMode ?? "none");
        var hasUrl = !string.IsNullOrWhiteSpace(connector.Url);
        IsApiKeyMode = string.Equals(effectiveAuth, "apikey", StringComparison.OrdinalIgnoreCase)
            || string.Equals(app?.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase);
        IsNoAuth = !IsApiKeyMode && !connector.HasSecret && string.Equals(effectiveAuth, "none", StringComparison.OrdinalIgnoreCase);
        IsConfigured = connector.HasSecret || (IsApiKeyMode && hasUrl);
        NeedsSetup = !IsNoAuth && !IsConfigured;
        StatusBadgeText = IsNoAuth
            ? MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAuthNone)
            : IsConfigured
                ? MobileLangResources.Get(MobileLangResourceKind.BotsConnectorStatusConfigured)
                : MobileLangResources.Get(MobileLangResourceKind.BotsConnectorStatusNeedsSetup);
        IsEnabled = connector.Enabled;
        _toggle = toggle;
    }

    public RemoteBotConnector Connector { get; }
    public string AppId { get; }
    public string Name { get; }
    public string Url { get; }
    public string TransportBadge { get; }
    public string BadgeText { get; }
    public UiBrush BadgeBrush { get; }
    public bool IsApiKeyMode { get; }
    public bool IsNoAuth { get; }
    public bool IsConfigured { get; }
    public bool NeedsSetup { get; }
    public string StatusBadgeText { get; }

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    /// <summary>Tapping the row re-opens the config sheet for it; false for connectors the phone can't set up (OAuth, custom URLs).</summary>
    public bool CanEdit => _edit is not null;

    /// <summary>Resynchronizes the toggle switch back to <see cref="Connector"/> state (e.g. after a failed toggle RPC).</summary>
    public void SyncEnabledFromModel()
    {
        _reverting = true;
        try
        {
            IsEnabled = Connector.Enabled;
        }
        finally
        {
            _reverting = false;
        }
    }

    // Do not disable via CanExecute: ListItem derives from Button and disabling it would disable its trailing Switch.
    [RelayCommand]
    private void Edit() => _edit?.Invoke(Connector);

    partial void OnIsEnabledChanged(bool value)
    {
        if (_reverting) return;
        if (_toggle is not null && Connector.Enabled != value)
        {
            _ = _toggle(Connector, value);
        }
    }
}

/// <summary>
/// Full mobile workspace for a single <see cref="RemoteBot"/>:
/// <c>Chats (Sessions)</c> | <c>Home</c> | <c>Connectors</c> | <c>Settings</c>.
/// </summary>
public sealed partial class BotDetailViewModel : ObservableObject, IDisposable
{
    private readonly RemoteBot _bot;
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Action<RemoteBotChat>? _openChatInline;
    private bool _hydrating;

    public BotDetailViewModel(
        RemoteBot bot,
        IRemoteWorkspace workspace,
        INavigator navigator,
        BotDetailTab initialTab = BotDetailTab.Sessions,
        Action<RemoteBotChat>? openChatInline = null)
    {
        _bot = bot;
        _workspace = workspace;
        _navigator = navigator;
        _openChatInline = openChatInline;
        SelectedTab = (int)initialTab;

        TabLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.BotsTabSessions),
            MobileLangResources.Get(MobileLangResourceKind.BotsTabHome),
            MobileLangResources.Get(MobileLangResourceKind.BotsTabConnectors),
            MobileLangResources.Get(MobileLangResourceKind.BotsTabSettings),
        ];

        PermissionModeLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermFull),
            MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermAsk),
            MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermReadOnly),
            MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermFollow),
        ];

        _bot.PropertyChanged += OnBotChanged;
        _bot.Host.PropertyChanged += OnHostChanged;
        _bot.Chats.CollectionChanged += OnCollectionChanged;
        _bot.Items.CollectionChanged += OnCollectionChanged;
        _bot.Connectors.CollectionChanged += OnCollectionChanged;

        RebuildAll();
    }

    private static readonly string[] PermissionModeValues = ["auto", "ask", "read_only", "same_as_chat"];

    public RemoteBot Bot => _bot;
    public IReadOnlyList<string> TabLabels { get; }
    public IReadOnlyList<string> PermissionModeLabels { get; }

    public ObservableCollection<BotChatItemViewModel> ActiveChats { get; } = [];
    public ObservableCollection<BotChatItemViewModel> ClosedChats { get; } = [];
    public ObservableCollection<BotWorkItemRowViewModel> WorkItems { get; } = [];
    public ObservableCollection<BotConnectorRowViewModel> Connectors { get; } = [];
    public ObservableCollection<string> AgentNames { get; } = [];
    public ObservableCollection<BotAgentChoiceItem> AgentItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSessionsTab), nameof(IsHomeTab), nameof(IsConnectorsTab), nameof(IsSettingsTab),
        nameof(IsIdentityTab), nameof(IsChannelsTab),
        nameof(IsActivityControlTab), nameof(IsSecurityControlTab), nameof(IsEnvironmentControlTab),
        nameof(IsIdentityControlTab), nameof(IsInboxControlTab),
        nameof(IsInboxMessagesView), nameof(IsInboxConnectorsView),
        nameof(ControlCenterTabIndex))]
    public partial int SelectedTab { get; set; }

    [ObservableProperty] public partial string BotName { get; private set; } = "";
    [ObservableProperty] public partial string BotSubtitle { get; private set; } = "";
    [ObservableProperty] public partial string BotInitial { get; private set; } = "B";
    [ObservableProperty] public partial bool UsesAppLogo { get; private set; }
    [ObservableProperty] public partial UiBrush BotAvatarBrush { get; private set; } = UiBrush.Parse("#5B5BD6");
    [ObservableProperty] public partial string HostName { get; private set; } = "";
    [ObservableProperty] public partial bool IsHostOnline { get; private set; }
    [ObservableProperty] public partial bool IsHostCloud { get; private set; }
    [ObservableProperty] public partial string HostStatusText { get; private set; } = "";
    [ObservableProperty] public partial string HomePath { get; private set; } = "";
    [ObservableProperty] public partial int ActiveChatsCount { get; private set; }
    [ObservableProperty] public partial int EnabledConnectorsCount { get; private set; }
    [ObservableProperty] public partial int PendingWorkItemsCount { get; private set; }
    [ObservableProperty] public partial string AgentId { get; private set; } = "claude";
    [ObservableProperty] public partial string AgentName { get; private set; } = "";
    public SvgDocument HostIcon => IsHostCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string CurrentModelDisplayText => string.IsNullOrWhiteSpace(DefaultModelSummary)
        ? MobileLangResources.Get(MobileLangResourceKind.BotsModelFollowAgent)
        : DefaultModelSummary!;
    public string? CurrentModelIconKey => string.IsNullOrWhiteSpace(DefaultModelSummary)
        ? null
        : ModelIcons.KeyFor(DefaultModelSummary, DefaultModelSummary, null, AgentId);
    public bool HasCurrentModelIcon => !string.IsNullOrEmpty(CurrentModelIconKey);
    public string LookAroundHintText => MobileLangResources.Format(
        MobileLangResourceKind.BotsSettingsLookAroundHint,
        Math.Max(1, _bot.LookAroundIntervalHours));
    [ObservableProperty] public partial IReadOnlyList<string> DefaultAgentNames { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<BotAgentChoiceItem> DefaultAgentItems { get; private set; } = [];
    [ObservableProperty] public partial int SelectedDefaultAgentIndex { get; set; } = -1;
    [ObservableProperty] public partial bool IsDefaultAgentPickerOpen { get; set; }
    /// <summary>"Agent default" first, then the providers of the host that fit the chosen agent; "" is the default.</summary>
    [ObservableProperty] public partial IReadOnlyList<BotAgentChoiceItem> DefaultProviderItems { get; private set; } = [];
    [ObservableProperty] public partial string SelectedDefaultProviderRef { get; set; } = "";
    public bool ShowDefaultProviders => DefaultProviderItems.Count > 1;
    public string SelectedDefaultProviderName => DefaultProviderItems.FirstOrDefault(p => p.Id == SelectedDefaultProviderRef)?.Name ?? "";

    private void LoadDefaultProviders(int agentIndex)
    {
        var providers = agentIndex >= 0 && agentIndex < _defaultAgentChoices.Length ? _defaultAgentChoices[agentIndex].Providers : null;
        var sameAgent = agentIndex >= 0 && agentIndex < _defaultAgentChoices.Length
            && string.Equals(_defaultAgentChoices[agentIndex].Id, _bot.AgentId, StringComparison.OrdinalIgnoreCase);
        var current = sameAgent ? _bot.BackendRef ?? "" : "";
        List<BotAgentChoiceItem> items = [new("", MobileLangResources.Get(MobileLangResourceKind.BotsProviderFollowAgent))];
        foreach (var provider in providers ?? []) items.Add(new(provider.BackendRef, provider.Name));
        // A provider that is chosen but no longer listed stays visible, so that saving does not silently drop it.
        if (current.Length > 0 && items.All(item => item.Id != current)) items.Add(new(current, current));
        DefaultProviderItems = items;
        SelectedDefaultProviderRef = current;
        OnPropertyChanged(nameof(ShowDefaultProviders));
        OnPropertyChanged(nameof(SelectedDefaultProviderName));
    }

    partial void OnSelectedDefaultProviderRefChanged(string value) => OnPropertyChanged(nameof(SelectedDefaultProviderName));
    private AgentOption[] _defaultAgentChoices = [];
    private IReadOnlyList<BotModelChoice> _defaultModelChoices = [];
    private CancellationTokenSource? _defaultModelRequest;
    [ObservableProperty] public partial IReadOnlyList<string> DefaultModelNames { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<BotModelChoiceItem> DefaultModelItems { get; private set; } = [];
    [ObservableProperty] public partial int SelectedDefaultModelIndex { get; set; } = -1;
    [ObservableProperty] public partial bool IsLoadingDefaultModels { get; private set; }
    [ObservableProperty] public partial string? DefaultModelError { get; private set; }
    [ObservableProperty] public partial string? DefaultModelSummary { get; private set; }

    public bool ShowDefaultModels => _bot.CanEditDefaultModel;
    public bool CanSaveDefaultSettings => CanSelectDefaultAgent && !IsLoadingDefaultModels;
    public bool HasDefaultModelError => DefaultModelError is not null;
    public bool CanOpenDefaultModelPicker => !IsLoadingDefaultModels && !HasDefaultModelError && DefaultModelNames.Count > 0;
    public string? SelectedDefaultModelIconKey =>
        !IsLoadingDefaultModels
        && !HasDefaultModelError
        && SelectedDefaultModelIndex >= 0
        && SelectedDefaultModelIndex < DefaultModelItems.Count
            ? DefaultModelItems[SelectedDefaultModelIndex].IconKey
            : null;
    public bool HasSelectedDefaultModelIcon => !string.IsNullOrEmpty(SelectedDefaultModelIconKey);
    public string DefaultModelButtonText
    {
        get
        {
            if (IsLoadingDefaultModels)
            {
                return MobileLangResources.Get(MobileLangResourceKind.BotsModelLoading);
            }
            if (HasDefaultModelError)
            {
                return DefaultModelError ?? MobileLangResources.Get(MobileLangResourceKind.BotsModelLoadFailed);
            }
            if (SelectedDefaultModelIndex >= 0 && SelectedDefaultModelIndex < DefaultModelNames.Count)
            {
                return DefaultModelNames[SelectedDefaultModelIndex];
            }
            return DefaultModelNames.Count > 0
                ? DefaultModelNames[0]
                : MobileLangResources.Get(MobileLangResourceKind.BotsModelFollowAgent);
        }
    }
    private bool _changingDefaultAgent;
    public bool CanSelectDefaultAgent => !_changingDefaultAgent && _bot.Host.IsOnline && _bot.Host.Agents.Count > 0;
    [ObservableProperty] public partial bool IsOpeningChat { get; private set; }
    [ObservableProperty] public partial bool IsResolvingWorkItem { get; private set; }
    [ObservableProperty] public partial string SoulSummary { get; private set; } = "";
    [ObservableProperty] public partial bool HasSoul { get; private set; }
    [ObservableProperty] public partial string ShareLinkText { get; private set; } = "";
    [ObservableProperty] public partial bool HasShareLink { get; private set; }

    [ObservableProperty] public partial bool IsBotEnabled { get; set; } = true;
    [ObservableProperty] public partial bool LookAroundEnabled { get; set; } = true;
    [ObservableProperty] public partial bool TidyUpMemoryEnabled { get; set; } = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PermissionModeHint), nameof(CurrentPermissionBadgeText))]
    public partial int SelectedPermissionIndex { get; set; }

    public string CurrentPermissionBadgeText =>
        SelectedPermissionIndex >= 0 && SelectedPermissionIndex < PermissionModeLabels.Count
            ? PermissionModeLabels[SelectedPermissionIndex]
            : PermissionModeLabels[0];

    public string PermissionModeHint => SelectedPermissionIndex switch
    {
        0 => MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermFullHint),
        1 => MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermAskHint),
        2 => MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermReadOnlyHint),
        _ => MobileLangResources.Get(MobileLangResourceKind.BotsSettingsPermFollowHint),
    };

    [ObservableProperty] public partial bool IsRenameBotOpen { get; set; }
    [ObservableProperty] public partial string RenameBotName { get; set; } = "";
    [ObservableProperty] public partial bool IsAvatarPickerOpen { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarPreviewIcon))]
    public partial string AvatarDraftShape { get; set; } = BotAvatarSpec.DefaultShape;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarPreviewIcon))]
    public partial string AvatarDraftMaterial { get; set; } = BotAvatarSpec.DefaultMaterial;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarPreviewIcon))]
    public partial string AvatarDraftExpression { get; set; } = BotAvatarSpec.DefaultExpression;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarPreviewIcon))]
    public partial string AvatarDraftColor { get; set; } = BotAvatarSpec.DefaultColorHex;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarPreviewIcon))]
    public partial string AvatarDraftColorKey { get; set; } = "orange";
    [ObservableProperty] public partial string AvatarCustomHex { get; set; } = BotAvatarSpec.DefaultColorHex;
    [ObservableProperty] public partial bool HasCustomAvatarImage { get; private set; }

    public string AvatarPreviewIcon => new BotAvatarSpec(
        AvatarDraftShape,
        AvatarDraftMaterial,
        AvatarDraftExpression,
        string.IsNullOrWhiteSpace(AvatarDraftColorKey) ? null : AvatarDraftColorKey,
        AvatarDraftColor).FormatIcon();

    partial void OnAvatarCustomHexChanged(string value)
    {
        if (!BotAvatarSpec.TryNormalizeHex(value, out var normalized))
        {
            return;
        }

        AvatarDraftColor = normalized;
        AvatarDraftColorKey = BotAvatarSpec.FindSwatchByHex(normalized)?.Key ?? "";
    }

    // Sessions management filters
    [ObservableProperty] public partial string ChatSearchQuery { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatFilterAll), nameof(IsChatFilterActive), nameof(IsChatFilterClosed))]
    public partial int ChatFilter { get; set; } // 0 = All, 1 = Active, 2 = Closed

    [ObservableProperty] public partial string FilterAllText { get; private set; } = "";
    [ObservableProperty] public partial string FilterActiveText { get; private set; } = "";
    [ObservableProperty] public partial string FilterClosedText { get; private set; } = "";
    [ObservableProperty] public partial string ActiveChatsHeader { get; private set; } = "";
    [ObservableProperty] public partial string ClosedChatsHeader { get; private set; } = "";
    [ObservableProperty] public partial bool HasActiveChats { get; private set; }
    [ObservableProperty] public partial bool HasClosedChats { get; private set; }
    [ObservableProperty] public partial bool IsChatsEmpty { get; private set; }
    [ObservableProperty] public partial bool HasWorkItems { get; private set; }
    [ObservableProperty] public partial bool HasConnectors { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }

    // Overlays: New chat, Chat ActionSheet, Rename chat, Delete Bot confirmation
    [ObservableProperty] public partial bool IsNewChatOpen { get; set; }
    [ObservableProperty] public partial int SelectedAgentIndex { get; set; }
    [ObservableProperty] public partial string NewChatTitle { get; set; } = "";

    [ObservableProperty] public partial bool IsChatMenuOpen { get; set; }
    [ObservableProperty] public partial RemoteBotChat? MenuChat { get; private set; }
    public string MenuChatTitle => MenuChat?.Title ?? "";
    public bool MenuChatIsOpen => MenuChat?.IsOpen ?? false;
    public bool MenuChatIsClosed => MenuChat is { IsOpen: false };
    public bool MenuChatCanDelete => MenuChat is { IsHome: false };

    [ObservableProperty] public partial bool IsRenameOpen { get; set; }
    [ObservableProperty] public partial string RenameTitle { get; set; } = "";

    // Add / configure connector: 2-step flow (Step 1: searchable categorized catalog -> Step 2: selected connector setup).
    // Only catalog apps that need no browser OAuth sign-in (token / API key / no-auth) can be configured from the phone.
    private static readonly Octopus.Core.Bots.ConnectorAppDefinition[] PhoneConnectorApps =
        [.. Octopus.Core.Bots.BotCatalog.ConnectorApps.Where(a =>
            !string.IsNullOrWhiteSpace(a.McpUrl) && !string.Equals(a.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase))];

    public ObservableCollection<BotConnectorCategoryItemViewModel> ConnectorCategories { get; } = [];
    public ObservableCollection<BotConnectorCatalogItemViewModel> FilteredConnectorApps { get; } = [];

    [ObservableProperty] public partial bool IsAddConnectorOpen { get; set; }
    [ObservableProperty] public partial int SelectedConnectorAppIndex { get; set; } = -1;
    [ObservableProperty] public partial string ConnectorToken { get; set; } = "";
    [ObservableProperty] public partial string ConnectorVariable { get; set; } = "";
    [ObservableProperty] public partial string ConnectorSearchQuery { get; set; } = "";
    [ObservableProperty] public partial string SelectedConnectorCategoryId { get; set; } = "all";
    [ObservableProperty] public partial bool IsConnectorSecretVisible { get; set; }
    [ObservableProperty] public partial bool IsEditingExistingConnector { get; private set; }
    [ObservableProperty] public partial bool IsSavingConnector { get; private set; }
    [ObservableProperty] public partial bool HasNoConnectorResults { get; private set; }

    public IReadOnlyList<string> ConnectorAppNames { get; } =
        [.. PhoneConnectorApps.Select(a => a.DisplayName(IsChineseUi))];

    private static bool IsChineseUi => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";

    private Octopus.Core.Bots.ConnectorAppDefinition? SelectedConnectorApp =>
        SelectedConnectorAppIndex >= 0 && SelectedConnectorAppIndex < PhoneConnectorApps.Length
            ? PhoneConnectorApps[SelectedConnectorAppIndex]
            : null;

    private RemoteBotConnector? SelectedConnectorExisting =>
        SelectedConnectorApp is { } app
            ? _bot.Connectors.FirstOrDefault(c => string.Equals(c.AppId, app.Id, StringComparison.OrdinalIgnoreCase))
            : null;

    public bool IsConnectorCatalogStep => SelectedConnectorApp is null;
    public bool IsConnectorConfigStep => SelectedConnectorApp is not null;
    public bool CanReturnToConnectorCatalog => IsConnectorConfigStep && !IsEditingExistingConnector;
    public bool HasActiveConnectorFilter => !string.IsNullOrWhiteSpace(ConnectorSearchQuery)
        || !string.Equals(SelectedConnectorCategoryId, "all", StringComparison.OrdinalIgnoreCase);

    public string ConnectorSheetTitle => SelectedConnectorApp is { } app
        ? MobileLangResources.Format(
            IsSelectedConnectorConnected ? MobileLangResourceKind.BotsConnectorConfigureTitle : MobileLangResourceKind.BotsConnectorConnectTitle,
            app.DisplayName(IsChineseUi))
        : MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAddTitle);

    public string SelectedConnectorAppId => SelectedConnectorApp?.Id ?? "";
    public string SelectedConnectorName => SelectedConnectorApp?.DisplayName(IsChineseUi) ?? "";
    public string SelectedConnectorBadgeText => SelectedConnectorApp?.BadgeText ?? "";
    public UiBrush SelectedConnectorBadgeBrush => BotUiHelpers.ParseBrush(SelectedConnectorApp?.AccentColor, "#5B5BD6");
    public bool IsSelectedConnectorConnected => SelectedConnectorExisting is not null;
    public bool IsConnectorApiKeyMode => SelectedConnectorApp is { } a && string.Equals(a.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase);
    public bool IsConnectorNoAuth => SelectedConnectorApp is { } a && string.Equals(a.AuthMode, "none", StringComparison.OrdinalIgnoreCase);
    public string SelectedConnectorAuthBadge => SelectedConnectorApp is { } a ? BotUiHelpers.ResolveConnectorAuthLabel(a.AuthMode) : "";
    public bool ShowConnectorVariable => SelectedConnectorApp?.UrlVariable is not null;
    public bool ShowConnectorVariableAsSecret => ShowConnectorVariable && IsConnectorApiKeyMode;
    public bool ShowConnectorVariableAsPlain => ShowConnectorVariable && !IsConnectorApiKeyMode;
    public bool IsConnectorVariableRequired => SelectedConnectorApp?.UrlVariable is { } v && string.IsNullOrWhiteSpace(v.DefaultValue);
    public string ConnectorVariableLabel => SelectedConnectorApp?.UrlVariable is { } v ? (IsChineseUi ? v.LabelZh : v.LabelEn) : "";
    public string ConnectorVariablePlaceholder => SelectedConnectorApp?.UrlVariable?.Placeholder ?? "";
    public bool ShowConnectorToken => SelectedConnectorApp is { } a
        && !string.Equals(a.AuthMode, "none", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(a.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase);
    public bool RequiresConnectorSecret => ShowConnectorToken || IsConnectorApiKeyMode;
    public bool ShowConnectorTokenReplaceHint => IsSelectedConnectorConnected && (SelectedConnectorExisting?.HasSecret == true || IsConnectorApiKeyMode);
    public string ConnectorDescription => SelectedConnectorApp is { } a ? (IsChineseUi ? a.DescriptionZh : a.DescriptionEn) : "";
    public string? SelectedConnectorTokenUrl => SelectedConnectorApp?.TokenUrl;
    public bool HasSelectedConnectorTokenUrl => !string.IsNullOrWhiteSpace(SelectedConnectorTokenUrl);
    public string SelectedConnectorTokenUrlHost =>
        Uri.TryCreate(SelectedConnectorTokenUrl, UriKind.Absolute, out var uri) ? uri.Host : "";
    public string SelectedConnectorGetCredentialLabel => MobileLangResources.Get(
        IsConnectorApiKeyMode ? MobileLangResourceKind.BotsConnectorGetApiKey : MobileLangResourceKind.BotsConnectorGetToken);
    public string SelectedConnectorEndpointPreview
    {
        get
        {
            if (SelectedConnectorApp is not { } app) return "";
            if (IsConnectorApiKeyMode && app.UrlVariable is not null)
            {
                return string.IsNullOrWhiteSpace(ConnectorVariable)
                    ? (app.McpUrl ?? "")
                    : (Octopus.Core.Bots.BotCatalog.ResolveMcpUrl(app, "••••••") ?? app.McpUrl ?? "");
            }
            return Octopus.Core.Bots.BotCatalog.ResolveMcpUrl(app, ConnectorVariable) ?? app.McpUrl ?? "";
        }
    }

    public char ConnectorSecretPasswordChar => IsConnectorSecretVisible ? '\0' : '•';
    public SvgDocument ConnectorSecretRevealIcon => IsConnectorSecretVisible ? ArcIcons.EyeOff : ArcIcons.Eye;

    public string SaveConnectorButtonText => IsSavingConnector
        ? MobileLangResources.Get(MobileLangResourceKind.BotsConnectorConnecting)
        : IsSelectedConnectorConnected
            ? MobileLangResources.Get(MobileLangResourceKind.BotsConnectorSaveUpdate)
            : IsConnectorNoAuth
                ? MobileLangResources.Get(MobileLangResourceKind.BotsConnectorEnableNow)
                : MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAddSave);

    public bool CanSaveConnector => !IsSavingConnector
        && SelectedConnectorApp is { } a
        && (!ShowConnectorToken || !string.IsNullOrWhiteSpace(ConnectorToken))
        && (a.UrlVariable is null || !string.IsNullOrWhiteSpace(ConnectorVariable) || !string.IsNullOrWhiteSpace(a.UrlVariable.DefaultValue));

    partial void OnSelectedConnectorAppIndexChanged(int value)
    {
        ConnectorToken = "";
        ConnectorVariable = SelectedConnectorApp?.UrlVariable?.DefaultValue ?? "";
        IsConnectorSecretVisible = false;
        NotifySelectedConnectorChanged();
    }

    partial void OnConnectorTokenChanged(string value)
    {
        OnPropertyChanged(nameof(CanSaveConnector));
        SaveConnectorCommand.NotifyCanExecuteChanged();
    }

    partial void OnConnectorVariableChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedConnectorEndpointPreview));
        OnPropertyChanged(nameof(CanSaveConnector));
        SaveConnectorCommand.NotifyCanExecuteChanged();
    }

    partial void OnConnectorSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveConnectorFilter));
        RebuildConnectorCatalogItems();
    }

    partial void OnSelectedConnectorCategoryIdChanged(string value)
    {
        foreach (var cat in ConnectorCategories)
        {
            cat.IsSelected = string.Equals(cat.Id, value, StringComparison.OrdinalIgnoreCase);
        }
        OnPropertyChanged(nameof(HasActiveConnectorFilter));
        RebuildConnectorCatalogItems();
    }

    partial void OnIsConnectorSecretVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectorSecretPasswordChar));
        OnPropertyChanged(nameof(ConnectorSecretRevealIcon));
    }

    partial void OnIsEditingExistingConnectorChanged(bool value)
    {
        OnPropertyChanged(nameof(CanReturnToConnectorCatalog));
    }

    partial void OnIsSavingConnectorChanged(bool value)
    {
        OnPropertyChanged(nameof(SaveConnectorButtonText));
        OnPropertyChanged(nameof(CanSaveConnector));
        SaveConnectorCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsAddConnectorOpenChanged(bool value)
    {
        // Secrets (token / API key) must never linger on the phone once the sheet closes.
        if (!value)
        {
            ConnectorToken = "";
            ConnectorVariable = "";
            ConnectorSearchQuery = "";
            SelectedConnectorCategoryId = "all";
            IsConnectorSecretVisible = false;
            IsEditingExistingConnector = false;
            SelectedConnectorAppIndex = -1;
        }
    }

    private void NotifySelectedConnectorChanged()
    {
        OnPropertyChanged(nameof(IsConnectorCatalogStep));
        OnPropertyChanged(nameof(IsConnectorConfigStep));
        OnPropertyChanged(nameof(CanReturnToConnectorCatalog));
        OnPropertyChanged(nameof(ConnectorSheetTitle));
        OnPropertyChanged(nameof(SelectedConnectorAppId));
        OnPropertyChanged(nameof(SelectedConnectorName));
        OnPropertyChanged(nameof(SelectedConnectorBadgeText));
        OnPropertyChanged(nameof(SelectedConnectorBadgeBrush));
        OnPropertyChanged(nameof(IsSelectedConnectorConnected));
        OnPropertyChanged(nameof(IsConnectorApiKeyMode));
        OnPropertyChanged(nameof(IsConnectorNoAuth));
        OnPropertyChanged(nameof(SelectedConnectorAuthBadge));
        OnPropertyChanged(nameof(ShowConnectorVariable));
        OnPropertyChanged(nameof(ShowConnectorVariableAsSecret));
        OnPropertyChanged(nameof(ShowConnectorVariableAsPlain));
        OnPropertyChanged(nameof(IsConnectorVariableRequired));
        OnPropertyChanged(nameof(ConnectorVariableLabel));
        OnPropertyChanged(nameof(ConnectorVariablePlaceholder));
        OnPropertyChanged(nameof(ShowConnectorToken));
        OnPropertyChanged(nameof(RequiresConnectorSecret));
        OnPropertyChanged(nameof(ShowConnectorTokenReplaceHint));
        OnPropertyChanged(nameof(ConnectorDescription));
        OnPropertyChanged(nameof(SelectedConnectorTokenUrl));
        OnPropertyChanged(nameof(HasSelectedConnectorTokenUrl));
        OnPropertyChanged(nameof(SelectedConnectorTokenUrlHost));
        OnPropertyChanged(nameof(SelectedConnectorGetCredentialLabel));
        OnPropertyChanged(nameof(SelectedConnectorEndpointPreview));
        OnPropertyChanged(nameof(SaveConnectorButtonText));
        OnPropertyChanged(nameof(CanSaveConnector));
        SaveConnectorCommand.NotifyCanExecuteChanged();
    }

    private void RebuildConnectorCatalog()
    {
        var isZh = IsChineseUi;
        ConnectorCategories.Clear();
        ConnectorCategories.Add(new BotConnectorCategoryItemViewModel(
            "all",
            MobileLangResources.Get(MobileLangResourceKind.BotsConnectorCategoryAll),
            PhoneConnectorApps.Length,
            string.Equals(SelectedConnectorCategoryId, "all", StringComparison.OrdinalIgnoreCase),
            SelectConnectorCategory));

        foreach (var cat in Octopus.Core.Bots.BotCatalog.ConnectorCategories)
        {
            if (cat.Id is "all" or "composio") continue;
            var count = PhoneConnectorApps.Count(a => string.Equals(a.CategoryId, cat.Id, StringComparison.OrdinalIgnoreCase));
            if (count == 0) continue;
            ConnectorCategories.Add(new BotConnectorCategoryItemViewModel(
                cat.Id,
                isZh ? cat.NameZh : cat.NameEn,
                count,
                string.Equals(SelectedConnectorCategoryId, cat.Id, StringComparison.OrdinalIgnoreCase),
                SelectConnectorCategory));
        }

        RebuildConnectorCatalogItems();
    }

    private void RebuildConnectorCatalogItems()
    {
        FilteredConnectorApps.Clear();
        var isZh = IsChineseUi;
        var query = ConnectorSearchQuery.Trim();
        var category = SelectedConnectorCategoryId;
        var connectedIds = _bot.Connectors
            .Select(c => c.AppId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < PhoneConnectorApps.Length; i++)
        {
            var app = PhoneConnectorApps[i];
            if (!string.Equals(category, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(app.CategoryId, category, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (query.Length > 0
                && !app.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !(app.NameZh?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                && !app.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !app.DescriptionZh.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !app.DescriptionEn.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredConnectorApps.Add(new BotConnectorCatalogItemViewModel(
                app,
                i,
                isZh,
                connectedIds.Contains(app.Id),
                SelectConnectorFromCatalog));
        }

        HasNoConnectorResults = FilteredConnectorApps.Count == 0;
    }

    private void SelectConnectorCategory(string categoryId) => SelectedConnectorCategoryId = categoryId;

    private void SelectConnectorFromCatalog(int appIndex)
    {
        if (appIndex < 0 || appIndex >= PhoneConnectorApps.Length) return;
        IsEditingExistingConnector = false;
        SelectedConnectorAppIndex = appIndex;
    }

    [RelayCommand]
    private void OpenAddConnector()
    {
        ConnectorToken = "";
        ConnectorVariable = "";
        ConnectorSearchQuery = "";
        SelectedConnectorCategoryId = "all";
        IsConnectorSecretVisible = false;
        IsEditingExistingConnector = false;
        SelectedConnectorAppIndex = -1;
        RebuildConnectorCatalog();
        IsAddConnectorOpen = true;
    }

    private void OpenEditConnector(RemoteBotConnector connector)
    {
        var index = Array.FindIndex(PhoneConnectorApps, a => string.Equals(a.Id, connector.AppId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        ConnectorToken = "";
        ConnectorVariable = "";
        IsConnectorSecretVisible = false;
        IsEditingExistingConnector = true;
        SelectedConnectorAppIndex = -1;
        SelectedConnectorAppIndex = index;
        IsAddConnectorOpen = true;
    }

    [RelayCommand]
    private void BackToConnectorCatalog()
    {
        ConnectorToken = "";
        ConnectorVariable = "";
        IsConnectorSecretVisible = false;
        IsEditingExistingConnector = false;
        SelectedConnectorAppIndex = -1;
        RebuildConnectorCatalogItems();
    }

    [RelayCommand]
    private void ClearConnectorFilters()
    {
        ConnectorSearchQuery = "";
        SelectedConnectorCategoryId = "all";
    }

    [RelayCommand]
    private void ToggleConnectorSecretVisibility() => IsConnectorSecretVisible = !IsConnectorSecretVisible;

    [RelayCommand]
    private void OpenConnectorTokenUrl()
    {
        if (HasSelectedConnectorTokenUrl)
        {
            OpenUrlRequested?.Invoke(SelectedConnectorTokenUrl!);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveConnector))]
    private async Task SaveConnectorAsync()
    {
        var app = SelectedConnectorApp;
        if (app is null || IsSavingConnector) return;
        var token = ShowConnectorToken ? ConnectorToken.Trim() : "";
        var variable = ShowConnectorVariable ? ConnectorVariable.Trim() : "";
        IsSavingConnector = true;
        try
        {
            var ok = await RunAsync(() => _workspace.ConfigureBotConnectorAsync(
                _bot, app.Id, variable.Length == 0 ? null : variable, token.Length == 0 ? null : token));
            if (ok)
            {
                IsAddConnectorOpen = false;
            }
        }
        finally
        {
            IsSavingConnector = false;
        }
    }

    [ObservableProperty] public partial bool IsDeleteConfirmOpen { get; set; }
    public string DeleteConfirmTitle => MobileLangResources.Format(MobileLangResourceKind.BotsSettingsDeleteConfirm, BotName, HostName);

    public bool IsSessionsTab => SelectedTab == (int)BotDetailTab.Sessions;
    public bool IsHomeTab => SelectedTab == (int)BotDetailTab.Home;
    public bool IsConnectorsTab => SelectedTab == (int)BotDetailTab.Connectors;
    public bool IsSettingsTab => SelectedTab == (int)BotDetailTab.Settings;

    public bool IsChatFilterAll => ChatFilter == 0;
    public bool IsChatFilterActive => ChatFilter == 1;
    public bool IsChatFilterClosed => ChatFilter == 2;
    public bool HasNoWorkItems => !HasWorkItems;
    public bool HasNoConnectors => !HasConnectors;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    partial void OnChatSearchQueryChanged(string value) => RebuildChats();
    partial void OnChatFilterChanged(int value) => RebuildChats();
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnHasWorkItemsChanged(bool value) => OnPropertyChanged(nameof(HasNoWorkItems));
    partial void OnHasConnectorsChanged(bool value) => OnPropertyChanged(nameof(HasNoConnectors));

    [RelayCommand(CanExecute = nameof(CanSelectDefaultAgent))]
    private void OpenDefaultAgentPicker()
    {
        // Keep the choices stable while the sheet is open. A background host refresh must
        // not remap the selected index to a different agent before Save is tapped.
        _defaultAgentChoices = _bot.Host.Agents.ToArray();
        DefaultAgentNames = _defaultAgentChoices.Select(a => a.Name).ToArray();
        DefaultAgentItems = _defaultAgentChoices.Select(a => new BotAgentChoiceItem(a.Id, a.Name)).ToArray();
        SelectedDefaultAgentIndex = Array.FindIndex(_defaultAgentChoices,
            a => string.Equals(a.Id, _bot.AgentId, StringComparison.OrdinalIgnoreCase));
        IsDefaultAgentPickerOpen = true;
    }

    partial void OnSelectedDefaultAgentIndexChanged(int value)
    {
        if (!IsDefaultAgentPickerOpen) return;
        LoadDefaultProviders(value);
        _ = LoadDefaultModelsAsync(value);
    }

    partial void OnIsDefaultAgentPickerOpenChanged(bool value)
    {
        if (value)
        {
            LoadDefaultProviders(SelectedDefaultAgentIndex);
            _ = LoadDefaultModelsAsync(SelectedDefaultAgentIndex);
        }
        else CancelDefaultModelRequest();
    }

    partial void OnIsLoadingDefaultModelsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSaveDefaultSettings));
        OnPropertyChanged(nameof(CanOpenDefaultModelPicker));
        OnPropertyChanged(nameof(DefaultModelButtonText));
        OnPropertyChanged(nameof(SelectedDefaultModelIconKey));
        OnPropertyChanged(nameof(HasSelectedDefaultModelIcon));
    }

    partial void OnDefaultModelErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDefaultModelError));
        OnPropertyChanged(nameof(CanOpenDefaultModelPicker));
        OnPropertyChanged(nameof(DefaultModelButtonText));
        OnPropertyChanged(nameof(SelectedDefaultModelIconKey));
        OnPropertyChanged(nameof(HasSelectedDefaultModelIcon));
    }

    partial void OnDefaultModelNamesChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(CanOpenDefaultModelPicker));
        OnPropertyChanged(nameof(DefaultModelButtonText));
        OnPropertyChanged(nameof(SelectedDefaultModelIconKey));
        OnPropertyChanged(nameof(HasSelectedDefaultModelIcon));
    }

    partial void OnDefaultModelItemsChanged(IReadOnlyList<BotModelChoiceItem> value)
    {
        OnPropertyChanged(nameof(SelectedDefaultModelIconKey));
        OnPropertyChanged(nameof(HasSelectedDefaultModelIcon));
    }

    partial void OnSelectedDefaultModelIndexChanged(int value)
    {
        OnPropertyChanged(nameof(DefaultModelButtonText));
        OnPropertyChanged(nameof(SelectedDefaultModelIconKey));
        OnPropertyChanged(nameof(HasSelectedDefaultModelIcon));
    }

    private void CancelDefaultModelRequest()
    {
        _defaultModelRequest?.Cancel();
        _defaultModelRequest = null;
        IsLoadingDefaultModels = false;
    }

    private async Task LoadDefaultModelsAsync(int index)
    {
        CancelDefaultModelRequest();
        _defaultModelChoices = [];
        DefaultModelNames = [];
        DefaultModelItems = [];
        SelectedDefaultModelIndex = -1;
        DefaultModelError = null;
        if (!ShowDefaultModels || index < 0 || index >= _defaultAgentChoices.Length) return;
        var agent = _defaultAgentChoices[index].Id;
        using var request = new CancellationTokenSource();
        _defaultModelRequest = request;
        IsLoadingDefaultModels = true;
        try
        {
            var choices = await _workspace.ListBotDefaultModelsAsync(_bot, agent, request.Token);
            if (!ReferenceEquals(_defaultModelRequest, request)) return;
            _defaultModelChoices = [new("", MobileLangResources.Get(MobileLangResourceKind.BotsModelFollowAgent)), .. choices];
            var current = string.Equals(agent, _bot.AgentId, StringComparison.OrdinalIgnoreCase) ? _bot.DefaultModelId ?? "" : "";
            DefaultModelNames = _defaultModelChoices.Select(m => m.Label).ToArray();
            DefaultModelItems = _defaultModelChoices.Select(m => new BotModelChoiceItem(
                m.Id,
                m.Label,
                m.Id.Length == 0 ? null : ModelIcons.KeyFor(m.Id, m.Label, null, agent))).ToArray();
            SelectedDefaultModelIndex = _defaultModelChoices.ToList().FindIndex(m => string.Equals(m.Id, current, StringComparison.Ordinal));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (IOException)
        {
            if (ReferenceEquals(_defaultModelRequest, request))
                DefaultModelError = MobileLangResources.Get(MobileLangResourceKind.BotsModelLoadFailed);
        }
        finally
        {
            if (ReferenceEquals(_defaultModelRequest, request))
            {
                _defaultModelRequest = null;
                IsLoadingDefaultModels = false;
            }
        }
    }

    [RelayCommand]
    private async Task ConfirmDefaultAgentAsync()
    {
        var index = SelectedDefaultAgentIndex;
        if (!IsDefaultAgentPickerOpen || !CanSaveDefaultSettings || index < 0 || index >= _defaultAgentChoices.Length) return;
        var agent = _defaultAgentChoices[index].Id;
        if (!_bot.Host.Agents.Any(a => string.Equals(a.Id, agent, StringComparison.OrdinalIgnoreCase)))
        {
            OpenDefaultAgentPicker();
            return;
        }

        var agentChanged = !string.Equals(agent, _bot.AgentId, StringComparison.OrdinalIgnoreCase);
        var model = ShowDefaultModels && SelectedDefaultModelIndex >= 0 && SelectedDefaultModelIndex < _defaultModelChoices.Count
            ? _defaultModelChoices[SelectedDefaultModelIndex].Id : null;
        if (model is not null && string.Equals(model, agentChanged ? "" : _bot.DefaultModelId ?? "", StringComparison.Ordinal))
            model = null;
        // Null leaves the provider as it is; "" gives it back to the agent.
        var provider = ShowDefaultProviders && !string.Equals(SelectedDefaultProviderRef, _bot.BackendRef ?? "", StringComparison.Ordinal)
            ? SelectedDefaultProviderRef : null;
        IsDefaultAgentPickerOpen = false;
        if (agentChanged || model is not null || provider is not null)
            await ChangeDefaultAgentAsync(agent, model, provider);
    }

    private void RefreshDefaultAgentAvailability()
    {
        OnPropertyChanged(nameof(CanSelectDefaultAgent));
        OnPropertyChanged(nameof(CanSaveDefaultSettings));
        OpenDefaultAgentPickerCommand.NotifyCanExecuteChanged();
    }

    private async Task ChangeDefaultAgentAsync(string agent, string? model, string? provider = null)
    {
        _changingDefaultAgent = true;
        RefreshDefaultAgentAvailability();
        try
        {
            await RunAsync(() => _workspace.UpdateBotAsync(_bot, agentId: agent, defaultModelId: model, backendRef: provider));
        }
        finally
        {
            _changingDefaultAgent = false;
            RebuildAll();
        }
    }

    partial void OnIsBotEnabledChanged(bool value)
    {
        if (_hydrating) return;
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotAsync(_bot, isPaused: !value),
            () => IsBotEnabled = !_bot.IsPaused);
    }

    partial void OnLookAroundEnabledChanged(bool value)
    {
        if (_hydrating) return;
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotAsync(_bot, lookAroundEnabled: value),
            () => LookAroundEnabled = _bot.LookAroundEnabled);
    }

    partial void OnTidyUpMemoryEnabledChanged(bool value)
    {
        if (_hydrating) return;
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotAsync(_bot, tidyUpMemoryEnabled: value),
            () => TidyUpMemoryEnabled = _bot.TidyUpMemoryEnabled);
    }

    partial void OnSelectedPermissionIndexChanged(int value)
    {
        if (_hydrating || value < 0 || value >= PermissionModeValues.Length) return;
        var mode = PermissionModeValues[value];
        _ = UpdateToggleWithRollbackAsync(
            () => _workspace.UpdateBotAsync(_bot, permissionMode: mode),
            () => SelectedPermissionIndex = ResolvePermissionIndex(_bot));
    }

    private static int ResolvePermissionIndex(RemoteBot bot)
    {
        var raw = bot.PermissionMode?.Trim().ToLowerInvariant();
        return raw switch
        {
            "auto" or "full" or "full_access" or "bypass" => 0,
            "ask" => 1,
            "read_only" or "readonly" or "plan" => 2,
            "same_as_chat" or "default" => 3,
            _ => (bot.Host.IsCloud || bot.UsesAppLogo) ? 0 : 3,
        };
    }

    [RelayCommand]
    private void SwitchToSessionsTab() => SelectedTab = (int)BotDetailTab.Sessions;

    [RelayCommand]
    private void SwitchToConnectorsTab() => SelectedTab = (int)BotDetailTab.Connectors;

    [RelayCommand]
    private void SwitchToHomeTab() => SelectedTab = (int)BotDetailTab.Home;

    [RelayCommand]
    private void OpenAvatarPicker()
    {
        var spec = BotAvatarSpec.Resolve(_bot.Icon, _bot.Color, _bot.Id, _bot.Name, _bot.Slug);
        AvatarDraftShape = spec.Shape;
        AvatarDraftMaterial = spec.Material;
        AvatarDraftExpression = spec.Expression;
        AvatarDraftColor = spec.ColorHex;
        AvatarDraftColorKey = spec.ColorKey ?? "";
        AvatarCustomHex = spec.ColorHex;
        HasCustomAvatarImage = _bot.ImageBitmap is not null || !string.IsNullOrWhiteSpace(_bot.ImageKey);
        IsAvatarPickerOpen = true;
    }

    public void SelectAvatarShape(string shapeKey) =>
        AvatarDraftShape = BotAvatarSpec.NormalizeShape(shapeKey);

    public void SelectAvatarMaterial(string materialKey) =>
        AvatarDraftMaterial = BotAvatarSpec.NormalizeMaterial(materialKey);

    public void SelectAvatarExpression(string expressionKey) =>
        AvatarDraftExpression = BotAvatarSpec.NormalizeExpression(expressionKey);

    public void SelectAvatarColor(BotBloubColorSwatch swatch)
    {
        AvatarDraftColor = swatch.LightHex;
        AvatarDraftColorKey = swatch.Key;
        AvatarCustomHex = swatch.LightHex;
    }

    [RelayCommand]
    private void RandomizeAvatar()
    {
        var next = BotAvatarSpec.Randomize();
        AvatarDraftShape = next.Shape;
        AvatarDraftMaterial = next.Material;
        AvatarDraftExpression = next.Expression;
        AvatarDraftColor = next.ColorHex;
        AvatarDraftColorKey = next.ColorKey ?? "";
        AvatarCustomHex = next.ColorHex;
    }

    [RelayCommand]
    private async Task ConfirmSaveAvatarAsync()
    {
        var color = AvatarDraftColor;
        var icon = AvatarPreviewIcon;
        IsAvatarPickerOpen = false;
        await RunAsync(() => _workspace.UpdateBotAppearanceAsync(_bot, color, icon, clearImage: true));
        RebuildAll();
    }

    [RelayCommand]
    private void OpenRenameBot()
    {
        RenameBotName = _bot.Name;
        IsRenameBotOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmRenameBotAsync()
    {
        var next = RenameBotName.Trim();
        IsRenameBotOpen = false;
        if (next.Length == 0 || string.Equals(next, _bot.Name, StringComparison.Ordinal)) return;
        await RunAsync(() => _workspace.UpdateBotAsync(_bot, name: next));
        RebuildAll();
    }

    private async Task UpdateToggleWithRollbackAsync(Func<Task> action, Action revert)
    {
        var ok = await RunAsync(action);
        if (!ok)
        {
            _hydrating = true;
            try
            {
                revert();
            }
            finally
            {
                _hydrating = false;
            }
        }
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void SelectChatFilterAll() => ChatFilter = 0;

    [RelayCommand]
    private void SelectChatFilterActive() => ChatFilter = 1;

    [RelayCommand]
    private void SelectChatFilterClosed() => ChatFilter = 2;

    [RelayCommand]
    private void OpenNewChat()
    {
        ErrorMessage = null;
        NewChatTitle = "";
        RebuildAgentOptions();
        IsNewChatOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmCreateChatAsync()
    {
        var agents = _bot.Host.Agents;
        var chosenAgentId = SelectedAgentIndex >= 0 && SelectedAgentIndex < agents.Count
            ? agents[SelectedAgentIndex].Id
            : _bot.AgentId;
        var title = string.IsNullOrWhiteSpace(NewChatTitle) ? null : NewChatTitle.Trim();
        IsNewChatOpen = false;
        await RunAsync(async () =>
        {
            var created = await _workspace.CreateBotChatAsync(_bot, new CreateRemoteBotChatRequest(chosenAgentId, title));
            RebuildChats();
            _navigator.ShowSession(created.ToRemoteSession());
        });
    }

    [RelayCommand]
    private Task OpenMenuChatAsync()
    {
        var target = MenuChat;
        IsChatMenuOpen = false;
        return target is null ? Task.CompletedTask : OpenChatAsync(target);
    }

    [RelayCommand]
    private void StartRenameMenuChat()
    {
        if (MenuChat is null) return;
        RenameTitle = MenuChat.Title;
        IsChatMenuOpen = false;
        IsRenameOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmRenameChatAsync()
    {
        var target = MenuChat;
        var next = RenameTitle.Trim();
        IsRenameOpen = false;
        if (target is null || next.Length == 0) return;
        await RunAsync(async () =>
        {
            await _workspace.RenameBotChatAsync(target, next);
            RebuildChats();
        });
    }

    [RelayCommand]
    private async Task CloseMenuChatAsync()
    {
        var target = MenuChat;
        IsChatMenuOpen = false;
        if (target is null) return;
        await RunAsync(async () =>
        {
            await _workspace.CloseBotChatAsync(target);
            RebuildChats();
        });
    }

    [RelayCommand]
    private async Task ReopenMenuChatAsync()
    {
        var target = MenuChat;
        IsChatMenuOpen = false;
        if (target is null) return;
        await ReopenChatAsync(target);
    }

    [ObservableProperty] public partial bool IsClearChatConfirmOpen { get; set; }
    public string ClearChatConfirmBody => MobileLangResources.Format(MobileLangResourceKind.BotsClearChatConfirmBody, MenuChatTitle);

    [RelayCommand]
    private void RequestClearMenuChat()
    {
        if (MenuChat is null) return;
        IsChatMenuOpen = false;
        OnPropertyChanged(nameof(ClearChatConfirmBody));
        IsClearChatConfirmOpen = true;
    }

    [RelayCommand]
    private async Task ClearMenuChatAsync()
    {
        var target = MenuChat;
        IsChatMenuOpen = false;
        IsClearChatConfirmOpen = false;
        if (target is null) return;
        await RunAsync(async () =>
        {
            await _workspace.ClearBotChatAsync(target);
            RebuildChats();
        });
    }

    [ObservableProperty] public partial bool IsDeleteChatConfirmOpen { get; set; }
    public string DeleteChatConfirmBody => MobileLangResources.Format(MobileLangResourceKind.BotsDeleteChatConfirmBody, MenuChatTitle);

    public event Action<string>? CopyShareLinkRequested;
    public event Action<string>? ErrorNoticeRequested;
    public event Action<string>? OpenUrlRequested;

    [RelayCommand]
    private void RequestDeleteMenuChat()
    {
        if (MenuChat is null || MenuChat.IsHome) return;
        IsChatMenuOpen = false;
        OnPropertyChanged(nameof(DeleteChatConfirmBody));
        IsDeleteChatConfirmOpen = true;
    }

    [RelayCommand]
    private async Task DeleteMenuChatAsync()
    {
        var target = MenuChat;
        IsChatMenuOpen = false;
        IsDeleteChatConfirmOpen = false;
        if (target is null || target.IsHome) return;
        await RunAsync(async () =>
        {
            await _workspace.DeleteBotChatAsync(target);
            RebuildChats();
        });
    }

    [RelayCommand]
    private void CopyShareLink()
    {
        if (string.IsNullOrWhiteSpace(ShareLinkText)) return;
        CopyShareLinkRequested?.Invoke(ShareLinkText);
    }

    [RelayCommand]
    private void BrowseFiles() => _navigator.ShowFiles(_bot.BackingProject);

    [RelayCommand]
    private void AskDeleteBot() => IsDeleteConfirmOpen = true;

    [RelayCommand]
    private async Task ConfirmDeleteBotAsync()
    {
        IsDeleteConfirmOpen = false;
        await RunAsync(async () =>
        {
            await _workspace.DeleteBotAsync(_bot);
            _navigator.Back();
        });
    }

    private async Task OpenChatAsync(RemoteBotChat chat)
    {
        if (IsOpeningChat) return;
        IsOpeningChat = true;
        try
        {
            await RunAsync(async () =>
            {
                var opened = chat.IsOpen ? chat : await _workspace.OpenBotChatAsync(chat);
                RebuildChats();
                if (_openChatInline is not null) _openChatInline(opened);
                else _navigator.ShowSession(opened.ToRemoteSession());
            });
        }
        finally
        {
            IsOpeningChat = false;
        }
    }

    private Task ReopenChatAsync(RemoteBotChat chat) => OpenChatAsync(chat);

    private void OpenChatMenu(RemoteBotChat chat)
    {
        MenuChat = chat;
        OnPropertyChanged(nameof(MenuChatTitle));
        OnPropertyChanged(nameof(MenuChatIsOpen));
        OnPropertyChanged(nameof(MenuChatIsClosed));
        OnPropertyChanged(nameof(MenuChatCanDelete));
        IsChatMenuOpen = true;
    }

    private async Task ResolveWorkItemAsync(RemoteBotWorkItem item, string? chosenOption)
    {
        if (IsResolvingWorkItem) return;
        IsResolvingWorkItem = true;
        SyncWorkItemBusyState();
        try
        {
            await RunAsync(async () =>
            {
                await _workspace.ResolveBotWorkItemAsync(_bot, item, chosenOption);
                RebuildWorkItems();
                RebuildChats();
            });
        }
        finally
        {
            IsResolvingWorkItem = false;
            SyncWorkItemBusyState();
        }
    }

    private async Task ToggleConnectorAsync(RemoteBotConnector connector, bool enabled)
    {
        var ok = await RunAsync(() => _workspace.ToggleBotConnectorAsync(_bot, connector, enabled));
        if (!ok)
        {
            foreach (var row in Connectors)
            {
                if (ReferenceEquals(row.Connector, connector))
                {
                    row.SyncEnabledFromModel();
                }
            }
        }
    }

    private void SyncWorkItemBusyState()
    {
        foreach (var row in WorkItems)
        {
            row.SetBusy(IsResolvingWorkItem);
        }
        SyncApprovalRecordsBusyState();
    }

    private void RebuildAll()
    {
        _hydrating = true;
        try
        {
            BotName = _bot.Name;
            HostName = _bot.Host.Name;
            IsHostOnline = _bot.Host.IsOnline;
            IsHostCloud = _bot.Host.IsCloud;
            HostStatusText = !_bot.Host.IsOnline
                ? MobileLangResources.Get(MobileLangResourceKind.BotsStatusOffline)
                : _bot.IsPaused
                    ? MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused)
                    : MobileLangResources.Get(MobileLangResourceKind.HostsOnline);
            HomePath = _bot.HomePath;
            UsesAppLogo = _bot.UsesAppLogo;
            var openCount = _bot.Chats.Count(c => c.IsOpen);
            ActiveChatsCount = openCount;
            EnabledConnectorsCount = _bot.Connectors.Count(c => c.Enabled);
            PendingWorkItemsCount = _bot.Items.Count(i =>
                !string.Equals(i.Status, "done", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(i.Status, "canceled", StringComparison.OrdinalIgnoreCase));
            BotSubtitle = MobileLangResources.Format(MobileLangResourceKind.BotsActiveSessionsSubtitle, _bot.Host.Name, openCount);
            BotInitial = _bot.Name.Length > 0 ? _bot.Name[..1].ToUpperInvariant() : "B";
            BotAvatarBrush = BotUiHelpers.ParseBrush(_bot.Color, "#5B5BD6");
            HasCustomAvatarImage = _bot.ImageBitmap is not null || !string.IsNullOrWhiteSpace(_bot.ImageKey);
            var agents = _bot.Host.Agents;
            var selectedDefault = -1;
            for (var i = 0; i < agents.Count; i++)
                if (string.Equals(agents[i].Id, _bot.AgentId, StringComparison.OrdinalIgnoreCase)) selectedDefault = i;
            AgentId = _bot.AgentId;
            AgentName = selectedDefault < 0 ? _bot.AgentId : agents[selectedDefault].Name;
            DefaultModelSummary = _bot.DefaultModelId;
            OnPropertyChanged(nameof(HostIcon));
            OnPropertyChanged(nameof(CurrentModelDisplayText));
            OnPropertyChanged(nameof(CurrentModelIconKey));
            OnPropertyChanged(nameof(HasCurrentModelIcon));
            OnPropertyChanged(nameof(LookAroundHintText));
            OnPropertyChanged(nameof(ShowDefaultModels));
            RefreshDefaultAgentAvailability();
            SoulSummary = _bot.SoulSummary?.Trim() ?? "";
            HasSoul = SoulSummary.Length > 0;
            ShareLinkText = _bot.ShareLink ?? "";
            HasShareLink = !string.IsNullOrWhiteSpace(ShareLinkText);
            IsBotEnabled = !_bot.IsPaused;
            LookAroundEnabled = _bot.LookAroundEnabled;
            TidyUpMemoryEnabled = _bot.TidyUpMemoryEnabled;
            SelectedPermissionIndex = ResolvePermissionIndex(_bot);
            OnPropertyChanged(nameof(CurrentPermissionBadgeText));
            OnPropertyChanged(nameof(PermissionModeHint));
            OnPropertyChanged(nameof(DeleteConfirmTitle));
        }
        finally
        {
            _hydrating = false;
        }

        RebuildAgentOptions();
        RebuildChats();
        RebuildWorkItems();
        RebuildConnectors();
        RebuildControlCenter();
    }

    private void RebuildAgentOptions()
    {
        AgentNames.Clear();
        AgentItems.Clear();
        var agents = _bot.Host.Agents;
        var defaultIdx = 0;
        for (var i = 0; i < agents.Count; i++)
        {
            AgentNames.Add(agents[i].Name);
            AgentItems.Add(new BotAgentChoiceItem(agents[i].Id, agents[i].Name));
            if (string.Equals(agents[i].Id, _bot.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                defaultIdx = i;
            }
        }
        if (AgentNames.Count == 0)
        {
            AgentNames.Add(_bot.AgentId);
            AgentItems.Add(new BotAgentChoiceItem(_bot.AgentId, _bot.AgentId));
        }
        SelectedAgentIndex = defaultIdx;
    }

    private void RebuildChats()
    {
        var all = _bot.Chats.ToList();
        var allOpen = all.Where(c => c.IsOpen)
            .OrderByDescending(c => c.IsHome)
            .ThenByDescending(c => c.IsChannel)
            .ThenByDescending(c => c.LastActivityAt)
            .ToList();
        var allClosed = all.Where(c => !c.IsOpen).OrderByDescending(c => c.ClosedAt ?? c.LastActivityAt).ToList();

        FilterAllText = MobileLangResources.Format(MobileLangResourceKind.BotsSessionsFilterAll, all.Count);
        FilterActiveText = MobileLangResources.Format(MobileLangResourceKind.BotsSessionsFilterActive, allOpen.Count);
        FilterClosedText = MobileLangResources.Format(MobileLangResourceKind.BotsSessionsFilterClosed, allClosed.Count);

        var q = ChatSearchQuery.Trim();
        bool Matches(RemoteBotChat c) => q.Length == 0
            || c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (c.Subtitle?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (c.AgentId?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);

        ActiveChats.Clear();
        if (ChatFilter != 2)
        {
            foreach (var c in allOpen.Where(Matches))
            {
                ActiveChats.Add(new BotChatItemViewModel(c, OpenChatAsync, OpenChatMenu, ReopenChatAsync));
            }
        }

        ClosedChats.Clear();
        if (ChatFilter != 1)
        {
            foreach (var c in allClosed.Where(Matches))
            {
                ClosedChats.Add(new BotChatItemViewModel(c, OpenChatAsync, OpenChatMenu, ReopenChatAsync));
            }
        }

        HasActiveChats = ActiveChats.Count > 0;
        HasClosedChats = ClosedChats.Count > 0;
        ActiveChatsHeader = MobileLangResources.Format(MobileLangResourceKind.BotsSessionsActiveHeader, ActiveChats.Count);
        ClosedChatsHeader = MobileLangResources.Format(MobileLangResourceKind.BotsSessionsClosedHeader, ClosedChats.Count);
        IsChatsEmpty = !HasActiveChats && !HasClosedChats;
        BotSubtitle = MobileLangResources.Format(MobileLangResourceKind.BotsActiveSessionsSubtitle, _bot.Host.Name, allOpen.Count);
    }

    private void RebuildWorkItems()
    {
        WorkItems.Clear();
        foreach (var item in _bot.Items.Where(i => !string.Equals(i.Status, "done", StringComparison.OrdinalIgnoreCase) && !string.Equals(i.Status, "canceled", StringComparison.OrdinalIgnoreCase)))
        {
            WorkItems.Add(new BotWorkItemRowViewModel(item, ResolveWorkItemAsync, IsResolvingWorkItem));
        }
        HasWorkItems = WorkItems.Count > 0;
    }

    private void RebuildConnectors()
    {
        Connectors.Clear();
        foreach (var conn in _bot.Connectors)
        {
            Connectors.Add(new BotConnectorRowViewModel(conn, ToggleConnectorAsync,
                Array.FindIndex(PhoneConnectorApps, a => string.Equals(a.Id, conn.AppId, StringComparison.OrdinalIgnoreCase)) >= 0 ? OpenEditConnector : null));
        }
        HasConnectors = Connectors.Count > 0;
        RebuildConnectorCatalog();
        if (IsAddConnectorOpen && SelectedConnectorApp is not null)
        {
            NotifySelectedConnectorChanged();
        }
    }

    private async Task<bool> RunAsync(Func<Task> action)
    {
        ErrorMessage = null;
        try
        {
            await action();
            return true;
        }
        catch (IOException e)
        {
            ErrorMessage = e.Message;
            ErrorNoticeRequested?.Invoke(e.Message);
            return false;
        }
    }

    private void OnBotChanged(object? sender, PropertyChangedEventArgs e) => RebuildAll();
    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteHost.IsOnline) or nameof(RemoteHost.Agents)) RebuildAll();
    }
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildAll();

    public void Dispose()
    {
        CancelDefaultModelRequest();
        _bot.PropertyChanged -= OnBotChanged;
        _bot.Host.PropertyChanged -= OnHostChanged;
        _bot.Chats.CollectionChanged -= OnCollectionChanged;
        _bot.Items.CollectionChanged -= OnCollectionChanged;
        _bot.Connectors.CollectionChanged -= OnCollectionChanged;
    }
}

internal static class BotUiHelpers
{
    public static UiBrush ParseBrush(string? hex, string fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex)) return UiBrush.Parse(hex);
        }
        catch (FormatException)
        {
        }
        return UiBrush.Parse(fallback);
    }

    public static string AgentInitial(string? agentId) => (agentId ?? "").ToLowerInvariant() switch
    {
        "codex" => "X",
        "gemini" => "G",
        "opencode" => "O",
        _ => "C",
    };

    public static UiBrush AgentBrush(string? agentId) => (agentId ?? "").ToLowerInvariant() switch
    {
        "codex" => UiBrush.Parse("#1F9D74"),
        "gemini" => UiBrush.Parse("#4C7FE0"),
        "opencode" => UiBrush.Parse("#8B6FD6"),
        _ => UiBrush.Parse("#D97757"),
    };

    public static string ResolveConnectorAuthLabel(string? authMode) => (authMode ?? "").ToLowerInvariant() switch
    {
        "none" => MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAuthNone),
        "apikey" => MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAuthApiKey),
        "oauth" => MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAuthOAuth),
        _ => MobileLangResources.Get(MobileLangResourceKind.BotsConnectorAuthToken),
    };

    public static string FormatSafeConnectorUrl(string url, Octopus.Core.Bots.ConnectorAppDefinition? app)
    {
        if (app is null || !string.Equals(app.AuthMode, "apikey", StringComparison.OrdinalIgnoreCase) || app.UrlVariable is not { } v)
        {
            return url;
        }

        // Never leak an API key embedded in a query parameter (?key=... / ?ak=...) on screen.
        var marker = v.Key + "=";
        var idx = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return url;
        var valStart = idx + marker.Length;
        var valEnd = url.IndexOf('&', valStart);
        var suffix = valEnd >= 0 ? url[valEnd..] : "";
        return string.Concat(url.AsSpan(0, valStart), "••••••", suffix);
    }

    public static string ConnectorColor(string? appId) => (appId ?? "").ToLowerInvariant() switch
    {
        "github" => "#24292E",
        "context7" => "#22C55E",
        "sentry" => "#362D59",
        "datadog" => "#632CA6",
        "linear" => "#5E6AD2",
        "slack" => "#4A154B",
        "notion" => "#1F1F1F",
        "cloudflare" => "#F38020",
        "supabase" => "#3ECF8E",
        "gitlab" => "#FC6D26",
        "luckin" => "#0022AB",
        "feishu" => "#3370FF",
        "amap" => "#2E7CF6",
        _ => "#5B5BD6",
    };

    public static string ResolveAgentDisplayName(RemoteHost? host, string? agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return "";
        if (host is not null)
        {
            foreach (var agent in host.Agents)
            {
                if (string.Equals(agent.Id, agentId, StringComparison.OrdinalIgnoreCase))
                    return agent.Name;
            }
        }
        return agentId;
    }

    public static string FormatRelativeTime(DateTimeOffset time)
    {
        var diff = DateTimeOffset.Now - time;
        if (diff.TotalMinutes < 1) return MobileLangResources.Get(MobileLangResourceKind.TimeRelativeJustNow);
        if (diff.TotalHours < 1) return MobileLangResources.Format(MobileLangResourceKind.TimeRelativeMinutes, Math.Max(1, (int)diff.TotalMinutes));
        if (diff.TotalDays < 1) return MobileLangResources.Format(MobileLangResourceKind.TimeRelativeHours, Math.Max(1, (int)diff.TotalHours));
        return time.ToLocalTime().ToString("MM/dd");
    }
}
