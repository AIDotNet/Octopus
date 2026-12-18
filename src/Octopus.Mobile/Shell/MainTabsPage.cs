using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Shell;

/// <summary>
/// Four-tab primary mobile workspace screen (<c>Activity</c>, <c>Bots</c>, <c>Devices</c>, <c>Me</c>)
/// built on <see cref="Page"/>, <see cref="Tabbar"/>, <see cref="PullToRefresh"/>, <see cref="Sheet"/>,
/// and <see cref="ActionSheet"/>.
/// </summary>
public sealed class MainTabsPage : Component
{
    public const string TabActivityId = "activity";
    public const string TabBotsId = "bots";
    public const string TabHostsId = "hosts";
    public const string TabAccountId = "account";

    private string _activeTabId = TabActivityId;
    private bool _searchOpen;
    private string _searchQuery = string.Empty;
    private bool _quickDispatchOpen;
    private string _quickDispatchPrompt = string.Empty;
    private bool _botsAddMenuOpen;
    private bool _isRefreshing;
    private IDisposable? _overlayBackSubscription;
    private readonly BotsTabView _botsTabView = new();

    public IRemoteWorkspace? Workspace { get; set; }
    public IAccountSession? Account { get; set; }
    public MobileUpdater? Updater { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string ActiveTabId => _activeTabId;

    public bool IsSearchOpen => _searchOpen;

    public bool IsQuickDispatchOpen => _quickDispatchOpen;

    public void SelectTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || string.Equals(_activeTabId, tabId, StringComparison.Ordinal)) return;
        _activeTabId = tabId;
        if (IsMounted) Invalidate();
    }

    public void OpenQuickSearch()
    {
        _searchOpen = true;
        if (IsMounted) Invalidate();
    }

    public void OpenQuickDispatch(string? initialDraft = null)
    {
        if (!string.IsNullOrWhiteSpace(initialDraft))
        {
            _quickDispatchPrompt = initialDraft;
        }
        _quickDispatchOpen = true;
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        Workspace?.Changed += OnChanged; Account?.Changed += OnChanged; SafeArea?.SafeAreaChanged += OnSafeAreaChanged; MobileLangResources.LanguageChanged += OnLanguageChanged;

        _overlayBackSubscription = MobileBackNavigation.Register(MobileBackPriority.Overlay, HandleOverlayBack);
    }

    protected override void OnUnmount()
    {
        _overlayBackSubscription?.Dispose();
        _overlayBackSubscription = null;
        Workspace?.Changed -= OnChanged; Account?.Changed -= OnChanged; SafeArea?.SafeAreaChanged -= OnSafeAreaChanged; MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnChanged() { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    private bool HandleOverlayBack()
    {
        if (_searchOpen)
        {
            _searchOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_quickDispatchOpen)
        {
            _quickDispatchOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_botsAddMenuOpen)
        {
            _botsAddMenuOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        return false;
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var account = Account ?? MobileHost.Account;
        var updater = Updater ?? MobileHost.Updater;

        var activityBadge = workspace.PendingApprovals.Count
            + workspace.Hosts.SelectMany(static h => h.Projects).SelectMany(static p => p.Sessions).Count(static s => s.Activity == SessionActivity.Waiting);
        var botsBadge = workspace.Hosts.SelectMany(static h => h.Bots).Count();
        var meBadge = updater.State == MobileUpdateState.Available ? 1 : 0;

        var (title, subtitle) = _activeTabId switch
        {
            TabBotsId => (MobileLangResources.Get(MobileLangResourceKind.TabBots), $"{botsBadge} bots"),
            TabHostsId => (MobileLangResources.Get(MobileLangResourceKind.TabHosts), $"{workspace.Hosts.Count(static h => h.IsOnline)} online"),
            TabAccountId => (MobileLangResources.Get(MobileLangResourceKind.TabMe), account.DisplayName),
            _ => (MobileLangResources.Get(MobileLangResourceKind.TabActivity), $"{workspace.PendingApprovals.Count} pending"),
        };

        var headerActions = new List<Node>();
        if (_activeTabId is TabActivityId or TabHostsId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Search,
                Variant = IconButtonVariant.Tinted,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
                OnClick = _ => OpenQuickSearch(),
            });
        }
        if (_activeTabId == TabActivityId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Mic,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSheetTitle),
                OnClick = _ => OpenQuickDispatch(),
            });
        }
        else if (_activeTabId == TabBotsId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Clock,
                Variant = IconButtonVariant.Tinted,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                OnClick = _ => Navigator?.ShowBotCalendar(),
            });
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Plus,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotsAddMenuTitle),
                OnClick = ev =>
                {
                    _botsAddMenuOpen = true;
                    if (IsMounted) Invalidate();
                },
            });
        }
        else if (_activeTabId == TabHostsId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Plus,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.AddHost),
                OnClick = _ => Navigator?.ShowAddHost(),
            });
        }

        var header = new Div
        {
            Class = "mob-header",
            Children =
            [
                new Div
                {
                    Class = "mob-header-titles",
                    Children =
                    [
                        new Text(title) { Class = "mob-header-title" },
                        new Text(subtitle) { Class = "mob-header-subtitle" },
                    ],
                },
                new Div { Class = "mob-header-actions", Children = [.. headerActions] },
            ],
        };

        _botsTabView.Workspace = workspace;
        _botsTabView.Navigator = Navigator;

        Node tabBody = _activeTabId switch
        {
            TabBotsId => _botsTabView,
            TabHostsId => new DevicesTabView { Workspace = workspace, Navigator = Navigator },
            TabAccountId => new AccountTabView { Account = account, Workspace = workspace, Updater = updater, Navigator = Navigator },
            _ => new ActivityTabView { Workspace = workspace, Navigator = Navigator, OnOpenQuickDispatch = () => OpenQuickDispatch() },
        };

        var tabbar = new Tabbar
        {
            ActiveId = _activeTabId,
            ActiveIdChanged = id =>
            {
                _activeTabId = id;
                if (IsMounted) Invalidate();
            },
            Items =
            [
                new TabbarItem(TabActivityId, MobileLangResources.Get(MobileLangResourceKind.TabActivity), ArcIcons.Sparkles, activityBadge),
                new TabbarItem(TabBotsId, MobileLangResources.Get(MobileLangResourceKind.TabBots), ArcIcons.MessageSquare, botsBadge),
                new TabbarItem(TabHostsId, MobileLangResources.Get(MobileLangResourceKind.TabHosts), ArcIcons.Monitor),
                new TabbarItem(TabAccountId, MobileLangResources.Get(MobileLangResourceKind.TabMe), ArcIcons.User, meBadge),
            ],
        };

        var overlayNodes = new List<Node>();
        if (_searchOpen)
        {
            overlayNodes.Add(BuildSearchSheet(workspace));
        }
        if (_quickDispatchOpen)
        {
            overlayNodes.Add(BuildQuickDispatchSheet(workspace));
        }
        if (_botsAddMenuOpen)
        {
            overlayNodes.Add(new ActionSheet
            {
                Open = true,
                OpenChanged = open =>
                {
                    _botsAddMenuOpen = open;
                    if (IsMounted) Invalidate();
                },
                Title = MobileLangResources.Get(MobileLangResourceKind.BotsAddMenuTitle),
                CancelLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                Actions =
                [
                    new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.BotsNewButton), ArcIcons.Plus, OnClick: () =>
                    {
                        _botsAddMenuOpen = false;
                        _botsTabView.OpenNewBotSheet();
                        if (IsMounted) Invalidate();
                    }),
                    new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle), ArcIcons.CalendarDays, OnClick: () =>
                    {
                        _botsAddMenuOpen = false;
                        Navigator?.ShowBotCalendar();
                    }),
                ],
            });
        }

        return new Page
        {
            Title = title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = header,
            Footer = tabbar,
            Overlay = overlayNodes.Count > 0 ? new Div { Children = [.. overlayNodes] } : null,
            Children =
            [
                new PullToRefresh
                {
                    IsRefreshing = _isRefreshing,
                    OnRefreshAsync = async () =>
                    {
                        _isRefreshing = true;
                        if (IsMounted) Invalidate();
                        try
                        {
                            await workspace.RefreshAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            _isRefreshing = false;
                            if (IsMounted) Invalidate();
                        }
                    },
                    Children = [tabBody],
                },
            ],
        };
    }

    private Node BuildSearchSheet(IRemoteWorkspace workspace)
    {
        var results = new List<Node>();
        var q = _searchQuery.Trim();

        foreach (var host in workspace.Hosts)
        {
            if (q.Length == 0 || host.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                var captured = host;
                results.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                    Icon = ArcIcons.Monitor,
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        _searchOpen = false;
                        Navigator?.ShowHost(captured);
                    },
                });
            }
            foreach (var session in host.Projects.SelectMany(static p => p.Sessions))
            {
                if (q.Length == 0 || session.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    var captured = session;
                    results.Add(new ListItem
                    {
                        Title = captured.Title,
                        Description = $"{host.Name} · {captured.Project.Name}",
                        Icon = ArcIcons.MessageSquare,
                        ShowChevron = true,
                        OnClick = ev =>
                        {
                            _searchOpen = false;
                            Navigator?.ShowSession(captured);
                        },
                    });
                }
            }
        }

        return new Sheet
        {
            Open = true,
            OpenChanged = open =>
            {
                _searchOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
            ShowGrabber = true,
            Detents = [0.85],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Searchbar
                        {
                            Value = _searchQuery,
                            ValueChanged = v =>
                            {
                                _searchQuery = v;
                                if (IsMounted) Invalidate();
                            },
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchPlaceholder),
                            Clearable = true,
                        },
                        results.Count > 0
                            ? new ListGroup { Inset = true, Children = [.. results] }
                            : new Text(MobileLangResources.Get(MobileLangResourceKind.GlobalSearchEmpty)) { Class = "mob-card-muted" },
                    ],
                },
            ],
        };
    }

    private Node BuildQuickDispatchSheet(IRemoteWorkspace workspace) =>
        new Sheet
        {
            Open = true,
            OpenChanged = open =>
            {
                _quickDispatchOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSheetTitle),
            ShowGrabber = true,
            Detents = [0.75],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new MobileTextArea
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchTargetLabel),
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchPromptPlaceholder),
                            Value = _quickDispatchPrompt,
                            ValueChanged = v =>
                            {
                                _quickDispatchPrompt = v;
                                if (IsMounted) Invalidate();
                            },
                            Rows = 3,
                        },
                        new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendAction),
                            Variant = MobileButtonVariant.Filled,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = ev =>
                            {
                                var targetProject = workspace.Hosts.Where(static h => h.IsPaired && h.IsOnline)
                                    .SelectMany(static h => h.Projects)
                                    .FirstOrDefault();
                                if (targetProject is not null && !string.IsNullOrWhiteSpace(_quickDispatchPrompt))
                                {
                                    var created = workspace.CreateSessionAsync(
                                        targetProject,
                                        new NewSessionRequest(SessionKind.Agent, "claude", Prompt: _quickDispatchPrompt)).GetAwaiter().GetResult();
                                    _quickDispatchPrompt = string.Empty;
                                    _quickDispatchOpen = false;
                                    if (IsMounted) Invalidate();
                                    Navigator?.ShowSession(created);
                                }
                            },
                        },
                    ],
                },
            ],
        };
}
