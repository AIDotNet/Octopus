using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using MobileNavigationEventArgs = AwA.Arc.Mobile.NavigationEventArgs;
using MobileNavigationKind = AwA.Arc.Mobile.NavigationKind;
using MobileNavigationStack = AwA.Arc.Mobile.NavigationStack;

namespace Octopus.Mobile.Shell;

/// <summary>
/// Top-level mobile application shell coordinating <see cref="AwA.Arc.Mobile.NavigationStack"/>, <see cref="MobileBackNavigation"/>,
/// safe-area insets, deep-link routing, and switching between <see cref="WelcomePage"/> and <see cref="MainTabsPage"/>.
/// </summary>
public sealed class MobileAwShell : Component, INavigator
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly MobileUpdater _updater;
    private readonly MobileVoiceService _voice;
    private readonly MobilePlatformBridge _bridge;
    private MobileNavigationStack _stack = new();
    private readonly List<Node> _pushedPages = [];
    private MainTabsPage? _mainTabs;
    private IDisposable? _backSubscription;

    public MobileAwShell(
        IRemoteWorkspace workspace,
        IAccountSession account,
        MobileUpdater? updater = null,
        MobileVoiceService? voice = null,
        MobilePlatformBridge? bridge = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _updater = updater ?? MobileUpdater.Unsupported;
        _voice = voice ?? MobileHost.Voice;
        _bridge = bridge ?? MobileHost.PlatformBridge ?? new MobilePlatformBridge();

        _stack.IsSwipeBackEnabled = true;
        _stack.Navigated += OnStackNavigated;
        ResetRoot();
    }

    public MobileNavigationStack Stack => _stack;

    public MobileSafeAreaState SafeArea => _bridge.SafeArea;

    public MainTabsPage? MainTabs => _mainTabs;

    public int StackDepth => _stack.Depth;

    public Node? TopPage => _stack.Top;

    protected override void OnMount()
    {
        if (Root is not null)
        {
            ArcTheme.Attach(Root);
        }
        _account.Changed += OnAccountChanged;
        MobileHost.DeepLinkReceived += HandleDeepLink;
        _backSubscription = MobileBackNavigation.Register(MobileBackPriority.Navigation, Back);

        if (MobileHost.TakePendingDeepLink() is { } pending)
        {
            HandleDeepLink(pending);
        }
    }

    protected override void OnUnmount()
    {
        _backSubscription?.Dispose();
        _backSubscription = null;
        _account.Changed -= OnAccountChanged;
        MobileHost.DeepLinkReceived -= HandleDeepLink;
    }

    protected override Node Build() =>
        new Div
        {
            Class = "mob-shell",
            Children = [_stack],
        };

    private void OnAccountChanged()
    {
        ResetRoot();
        if (IsMounted) Invalidate();
    }

    private void ResetRoot()
    {
        CloseAllPushed();
        _stack.Navigated -= OnStackNavigated;
        _stack = new MobileNavigationStack { IsSwipeBackEnabled = true };
        _stack.Navigated += OnStackNavigated;

        if (_account.IsSignedIn || _account.IsLocalOnly)
        {
            _mainTabs = new MainTabsPage
            {
                Workspace = _workspace,
                Account = _account,
                Updater = _updater,
                Navigator = this,
                SafeArea = _bridge.SafeArea,
            };
            _stack.Root = _mainTabs;
        }
        else
        {
            _mainTabs = null;
            _stack.Root = new WelcomePage
            {
                Account = _account,
                Navigator = this,
                SafeArea = _bridge.SafeArea,
            };
        }
    }

    public void HandleDeepLink(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;

        var host = uri.Host.ToLowerInvariant();
        switch (host)
        {
            case "pair":
                ShowAddHost(uri.AbsoluteUri, autoConnect: false);
                break;
            case "relay":
                ShowCustomServer(uri.AbsoluteUri);
                break;
            case "activity":
                ShowTab(MainTabsPage.TabActivityId);
                break;
            case "bots":
                ShowTab(MainTabsPage.TabBotsId);
                break;
            case "devices":
                ShowTab(MainTabsPage.TabHostsId);
                break;
            case "dispatch":
                ShowTab(MainTabsPage.TabActivityId);
                _mainTabs?.OpenQuickDispatch();
                break;
        }
    }

    public void PushPage(Node page)
    {
        ArgumentNullException.ThrowIfNull(page);
        _pushedPages.Add(page);
        _stack.Push(page);
        if (IsMounted) Invalidate();
    }

    public void ShowHost(RemoteHost host) =>
        PushPage(new HostPage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowProjectHub(RemoteProject project, int initialTab = 0) =>
        PushPage(new ProjectHubPage { Project = project, InitialTab = initialTab, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowSession(RemoteSession session)
    {
        if (session.IsGuiConversation)
        {
            ShowConversation(session);
        }
        else
        {
            ShowTerminal(session);
        }
    }

    public void ShowConversation(RemoteSession session) =>
        PushPage(new ConversationPage { Session = session, Workspace = _workspace, Voice = _voice, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowTerminal(RemoteSession session) =>
        PushPage(new TerminalPage { Session = session, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowSessionDetails(RemoteSession session) =>
        PushPage(new SessionDetailPage { Session = session, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowBot(RemoteBot bot, BotDetailTab initialTab = BotDetailTab.Sessions) =>
        PushPage(new BotDetailPage { Bot = bot, InitialTab = initialTab, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowBotGroup(RemoteBotGroup group)
    {
        var firstBot = group.Host.Bots.FirstOrDefault();
        if (firstBot is not null)
        {
            ShowBot(firstBot, BotDetailTab.Sessions);
        }
    }

    public void ShowBotCalendar(RemoteBot? scopeBot = null) =>
        PushPage(new BotCalendarPage { ScopeBot = scopeBot, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowFiles(RemoteProject project, string? folder = null) =>
        PushPage(new FilesPage { Project = project, Folder = folder, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowFile(RemoteProject project, string path, bool editMode = false) =>
        PushPage(new FileViewerPage { Project = project, FilePath = path, InitialEditMode = editMode, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowChanges(RemoteProject project) =>
        PushPage(new ChangesPage { Project = project, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowAddHost(string? initialTarget = null, bool autoConnect = false) =>
        PushPage(new AddHostPage { InitialTarget = initialTarget, AutoConnect = autoConnect, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowPairing(RemoteHost host) =>
        ShowPairing(host.Name, _workspace.BeginPairing(host));

    public void ShowPairing(string hostName, PairingAttempt attempt) =>
        PushPage(new PairingPage { HostName = hostName, Attempt = attempt, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowAccessPassword(RemoteHost host) =>
        PushPage(new AccessPasswordPage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowCustomServer(string? initialLink = null) =>
        PushPage(new CustomServerPage { InitialLink = initialLink, Account = _account, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowSignIn() => _ = _account.SignInAsync();

    public void ShowSettings() =>
        PushPage(new SettingsPage { Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowVoiceSettings() =>
        PushPage(new VoiceSettingsPage { Voice = _voice, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowUpdates() =>
        PushPage(new UpdatesPage { Updater = _updater, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowWallet() =>
        PushPage(new WalletPage { Account = _account, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowTab(string tabId)
    {
        ShowFirst();
        _mainTabs?.SelectTab(tabId);
    }

    public void ShowFirst()
    {
        if (!_stack.CanGoBack) return;
        CloseAllPushed();
        _stack.PopToRoot();
        if (IsMounted) Invalidate();
    }

    public bool Back()
    {
        if (!_stack.CanGoBack) return false;
        var popped = _stack.Pop();
        if (popped && _pushedPages.Count > 0)
        {
            var last = _pushedPages[^1];
            _pushedPages.RemoveAt(_pushedPages.Count - 1);
            if (last is IClosablePage closable)
            {
                closable.OnClosed();
            }
        }
        if (IsMounted) Invalidate();
        return popped;
    }

    private void OnStackNavigated(object? sender, MobileNavigationEventArgs e)
    {
        if (e.Kind == MobileNavigationKind.Pop && e.Page is IClosablePage closable)
        {
            _pushedPages.Remove(e.Page);
            closable.OnClosed();
        }
    }

    private void CloseAllPushed()
    {
        for (var i = _pushedPages.Count - 1; i >= 0; i--)
        {
            if (_pushedPages[i] is IClosablePage closable)
            {
                closable.OnClosed();
            }
        }
        _pushedPages.Clear();
    }
}
