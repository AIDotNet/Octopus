using AwA.Arc;
using AwA.Arc.Fonts;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Teams;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Shell;

/// <summary>
/// The whole app in one control: a stack of pages that starts at the host list while there are hosts to show (signed
/// in, or used without an account), and at the welcome page otherwise. It is the navigator of every view model.
/// </summary>
public sealed partial class MobileShell : Component, INavigator
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly Action<Uri> _openBrowser;
    private readonly MobileUpdater _updater;
    private readonly bool _useBotHomeRoot;
    private readonly bool _useMainTabsRoot;
    // The pages above the first one, bottom to top: the stack control only tells that a page left, not which.
    private readonly List<Component> _pages = [];
    private readonly MobileIconTooltip _iconTip = new();
    private MobileNavigationStack? _stack;
    private int _stackId;
    private IDisposable? _back;
    private bool _accountSubscribed;
    private (bool IsSignedIn, bool IsLocalOnly, string SignedInServer) _lastAccountState;
    private Uri? _pendingSignedInDeepLink;
    private string? _wakingMirroredKey;
    private CancellationTokenSource? _sessionDeepLinkCts;

    internal Task? PendingMirroredWakeTask { get; private set; }
    internal Task? PendingSessionDeepLinkTask { get; private set; }
    internal string? LastNoticeMessage { get; private set; }
    internal TimeSpan SessionDeepLinkSyncTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public MobileShell(IRemoteWorkspace workspace, IAccountSession account, Action<Uri>? openBrowser = null, MobileUpdater? updater = null, bool useBotHomeRoot = false, bool useMainTabsRoot = true)
    {
        _workspace = workspace;
        _account = account;
        _openBrowser = openBrowser ?? (_ => { });
        _updater = updater ?? MobileUpdater.Unsupported;
        _useBotHomeRoot = useBotHomeRoot;
        _useMainTabsRoot = useMainTabsRoot;
        SubscribeAccount();
        Show();
    }

    private (bool IsSignedIn, bool IsLocalOnly, string SignedInServer) CurrentAccountState() =>
        (_account.IsSignedIn, _account.IsLocalOnly, _account.IsSignedIn ? _account.Server ?? "" : "");

    private void SubscribeAccount()
    {
        if (_accountSubscribed) return;
        _account.Changed += OnAccountChanged;
        _accountSubscribed = true;
    }

    private void UnsubscribeAccount()
    {
        if (!_accountSubscribed) return;
        _account.Changed -= OnAccountChanged;
        _accountSubscribed = false;
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (Root is { } root)
        {
            root.UseArcFonts();
            ArcTheme.Attach(root);
            MobileDiagnostics.AttachRoot(root);
        }
        SubscribeAccount();
        _back = MobileBackNavigation.Register(MobileBackPriority.Navigation, HandleBackRequest);
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        MobileHost.DeepLinkReceived += OnDeepLinkReceived;
        if (_lastAccountState != CurrentAccountState()) Show();
        if (MobileHost.TakePendingDeepLink() is { } pending) HandleDeepLink(pending);
    }

    protected override void OnUnmount()
    {
        CancelPendingSessionDeepLink();
        UnsubscribeAccount();
        _back?.Dispose();
        _back = null;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        MobileHost.DeepLinkReceived -= OnDeepLinkReceived;
        base.OnUnmount();
    }

    protected override Node Build() => new Div
    {
        Class = MobilePreferences.Current.CompactDensity ? "m-shell compact" : "m-shell",
        OnPointerMoveCapture = _iconTip.Track,
        OnPointerLeave = _ => _iconTip.Hide(),
        OnPointerDownCapture = _ => _iconTip.Hide(),
        OnWheel = _ => _iconTip.Hide(),
        OnKeyDownCapture = _ => _iconTip.Hide(),
        Children = _stack is null ? [] : [_stack, _iconTip],
    };

    private void OnPreferencesChanged() => UiDispatcher.Run(() =>
    {
        if (IsMounted) Invalidate();
    });

    private void OnDeepLinkReceived(Uri uri)
    {
        if (UiDispatcher.CheckAccess()) HandleDeepLink(uri);
        else UiDispatcher.Post(() => HandleDeepLink(uri));
    }

    internal void HandleDeepLink(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(uri.Host, "relay", StringComparison.OrdinalIgnoreCase))
        {
            if (Top is CustomServerPage) Back();
            ShowCustomServer(uri.AbsoluteUri);
            return;
        }

        var isPair = string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase);
        var isBotImport = string.Equals(uri.Host, "bot", StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.AbsolutePath.Trim('/'), "import", StringComparison.OrdinalIgnoreCase);
        var isBots = string.Equals(uri.Host, "bots", StringComparison.OrdinalIgnoreCase);
        var isDevices = string.Equals(uri.Host, "devices", StringComparison.OrdinalIgnoreCase);
        var isSession = string.Equals(uri.Host, "session", StringComparison.OrdinalIgnoreCase);
        var isActivity = string.Equals(uri.Host, "activity", StringComparison.OrdinalIgnoreCase);
        var isDispatch = string.Equals(uri.Host, "dispatch", StringComparison.OrdinalIgnoreCase);
        var isScan = string.Equals(uri.Host, "scan", StringComparison.OrdinalIgnoreCase);
        var isTeams = string.Equals(uri.Host, "teams", StringComparison.OrdinalIgnoreCase);
        var isProviderImport = Octopus.Core.Agents.ProviderImportLink.IsProviderImportUri(uri);
        if (!isPair && !isBotImport && !isBots && !isDevices && !isSession && !isActivity && !isDispatch && !isScan && !isTeams && !isProviderImport) return;

        if (isSession)
        {
            if (!SessionDeepLink.TryParse(uri, out var sessionTarget) || sessionTarget is null) return;
            CancelDeliveredSessionNotifications(sessionTarget);
            if (!_account.IsSignedIn)
            {
                _pendingSignedInDeepLink = uri;
                return;
            }
            BeginSessionDeepLinkRouting(sessionTarget);
            return;
        }

        if (!_account.IsSignedIn)
        {
            _pendingSignedInDeepLink = uri;
            return;
        }

        if (isTeams)
        {
            ShowTeams();
            return;
        }

        if (isProviderImport)
        {
            ShowProviderImport(uri.AbsoluteUri);
            return;
        }

        if (isActivity)
        {
            ShowFirst();
            if (_stack?.RootPage is MainTabsPage mainTabs)
            {
                mainTabs.Vm.SelectedTab = HostsViewModel.TabActivity;
            }
            else if (_stack?.RootPage is HostsPage { Vm: { } hosts })
            {
                hosts.SelectedTab = HostsViewModel.TabActivity;
            }
            return;
        }

        if (isBots)
        {
            ShowDashboard(HostsViewModel.TabBots);
            return;
        }

        if (isDevices)
        {
            ShowDevices();
            return;
        }

        if (isScan)
        {
            LaunchScanFromDeepLinkAsync().SafeFireAndForget("SCAN");
            return;
        }

        if (isDispatch)
        {
            if (!ShareDispatchDeepLink.TryParse(uri, out var text, out var title, out var targetKey, out var voiceMode)) return;
            ShowFirst();
            if (_stack?.RootPage is MainTabsPage mainTabs)
            {
                mainTabs.Vm.SelectedTab = HostsViewModel.TabActivity;
                mainTabs.Vm.QuickDispatch.OpenWithSharedDraft(text, title, targetKey, voiceMode);
            }
            else if (_stack?.RootPage is HostsPage { Vm: { } hosts })
            {
                hosts.SelectedTab = HostsViewModel.TabActivity;
                hosts.QuickDispatch.OpenWithSharedDraft(text, title, targetKey, voiceMode);
            }
            return;
        }

        if (isPair)
        {
            if (Top is AddHostPage) Back();
            ShowAddHost(uri.AbsoluteUri, autoConnect: true);
        }
        else if (isBotImport)
        {
            ShowFirst();
            if (_stack?.RootPage is BotHomePage botHome)
            {
                botHome.Vm.OpenBotImportLink(uri.AbsoluteUri);
            }
            else if (_stack?.RootPage is MainTabsPage mainTabs)
            {
                mainTabs.Vm.SelectedTab = HostsViewModel.TabBots;
                mainTabs.Vm.Bots.OpenImportBotCommand.Execute(null);
                mainTabs.Vm.Bots.ImportLink = uri.AbsoluteUri;
            }
            else if (_stack?.RootPage is HostsPage { Vm: { } hosts })
            {
                hosts.SelectedTab = HostsViewModel.TabBots;
                hosts.Bots.OpenImportBotCommand.Execute(null);
                hosts.Bots.ImportLink = uri.AbsoluteUri;
            }
        }
    }

    private async Task LaunchScanFromDeepLinkAsync()
    {
        if (MobileHost.ScanQrCode is not { } scan)
        {
            ShowAddHost();
            return;
        }

        var scanned = await scan().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(scanned)) return;

        await UiDispatcher.InvokeAsync(() =>
        {
            var trimmed = scanned.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
                && string.Equals(parsed.Scheme, "octopus", StringComparison.OrdinalIgnoreCase))
            {
                HandleDeepLink(parsed);
                return;
            }

            if (Top is AddHostPage) Back();
            ShowAddHost(trimmed, autoConnect: false);
        });
    }

    /// <summary>
    /// Handles a system back gesture or hardware back press (Android full-screen edge swipe, back button, desktop Alt+Left).
    /// Dismisses the topmost open modal/sheet/popover on the active page first; otherwise pops the navigation stack.
    /// Returns false only at the root page with no open overlays so the OS can background/exit the app.
    /// </summary>
    public bool HandleBackRequest()
    {
        if (TryDismissTopOverlay()) return true;
        if (_stack is { CanGoBack: true })
        {
            Back();
            return true;
        }
        return false;
    }

    /// <summary>True when a voice recording, modal, sheet, dialog, menu or drawer is open on the top page.</summary>
    internal bool HasOpenOverlay()
    {
        if (Top is not { } top) return false;
        if (top is ConversationPage { Vm.Voice.IsRecording: true }) return true;
        if (top is BotHomePage botHome)
        {
            if (botHome.Vm.IsLeftDrawerOpen
                || botHome.Vm.IsBotSettingsOpen
                || botHome.Vm.IsSpaceOverflowOpen
                || botHome.Vm.IsSystemFilesOpen)
            {
                return true;
            }
            if (botHome.EmbeddedConversation?.Vm.Voice.IsRecording == true) return true;
        }
        return OpenOverlays.TopOn(top) is not null;
    }

    private bool TryDismissTopOverlay()
    {
        if (Top is not { } top) return false;

        // 1. Hold-to-talk in progress on the conversation (or the one embedded in Bot Home).
        if (top is ConversationPage { Vm: { Voice.IsRecording: true } conv })
        {
            conv.Voice.Abort();
            return true;
        }
        if (top is BotHomePage botHome)
        {
            if (botHome.EmbeddedConversation?.Vm is { Voice.IsRecording: true } embeddedConv)
            {
                embeddedConv.Voice.Abort();
                return true;
            }
            if (botHome.Vm.IsSpaceOverflowOpen)
            {
                botHome.Vm.IsSpaceOverflowOpen = false;
                return true;
            }
            if (botHome.Vm.IsLeftDrawerOpen)
            {
                botHome.Vm.IsLeftDrawerOpen = false;
                return true;
            }
            if (botHome.Vm.IsSystemFilesOpen)
            {
                botHome.Vm.NavigateSystemFilesBackCommand.Execute(null);
                return true;
            }
        }

        // 2. What opened last closes first (an action sheet above a sheet).
        if (OpenOverlays.TopOn(top) is not { } overlay) return false;
        overlay.DismissByBack();
        return true;
    }

    /// <summary>The stack of pages.</summary>
    public MobileNavigationStack? Stack => _stack;

    /// <summary>The page on top of the stack.</summary>
    public Component? Top => _stack?.Top;

    /// <summary>True while the first page is the host list rather than the login page (mobile requires sign-in).</summary>
    private bool ShowsHosts => _account.IsSignedIn;

    public void ShowHost(RemoteHost host) => ShowHost(host, initialProjectGroupKey: null, initialExpandedProjectId: null);

    public void ShowHost(RemoteHost host, string? initialProjectGroupKey, string? initialExpandedProjectId = null)
    {
        if (Top is HostPage { Vm: { } existing } && ReferenceEquals(existing.Host, host))
        {
            if (initialProjectGroupKey is not null) existing.SelectProjectGroup(initialProjectGroupKey);
            if (!string.IsNullOrWhiteSpace(initialExpandedProjectId)) existing.FocusProject(initialExpandedProjectId);
            return;
        }
        Push(new HostPage { Vm = new HostViewModel(host, _workspace, this, initialProjectGroupKey, initialExpandedProjectId) });
    }

    public void ReplaceHost(RemoteHost host)
    {
        if (Top is HostPage { Vm: { } existing } && ReferenceEquals(existing.Host, host)) return;
        if (_stack is null || _stack.Depth <= 1)
        {
            ShowHost(host);
            return;
        }
        var next = new HostPage { Vm = new HostViewModel(host, _workspace, this) };
        Component? replaced;
        try
        {
            replaced = _stack.ReplaceTop(next);
            if (replaced is not null) _pages.Remove(replaced);
            _pages.Add(next);
            MobileDiagnostics.NotePage(next.GetType().Name);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_stack.Top, next))
            {
                _pages.Remove(next);
                try { next.OnClosed(); } catch { }
            }
            MobileDiagnostics.RecordCrash("MobileShell.ReplaceHost", ex, isTerminating: false, isRecovered: true);
            return;
        }
        if (replaced is not null)
        {
            try { (replaced as IClosablePage)?.OnClosed(); }
            catch (Exception ex)
            {
                MobileDiagnostics.RecordCrash($"MobileShell.ReplaceHost.Close({replaced.GetType().Name})", ex, isTerminating: false, isRecovered: true);
            }
        }
    }

    public void ShowDevices()
    {
        if (_stack?.RootPage is MainTabsPage mainTabs)
        {
            ShowFirst();
            mainTabs.Vm.SelectedTab = HostsViewModel.TabHosts;
            return;
        }
        if (Top is HostsPage) return;
        Push(new HostsPage { Vm = new HostsViewModel(_workspace, _account, this, _openBrowser, _updater, HostsViewModel.TabHosts, canGoBack: true) });
    }

    public void ShowAccount()
    {
        if (_stack?.RootPage is MainTabsPage mainTabs)
        {
            ShowFirst();
            mainTabs.Vm.SelectedTab = HostsViewModel.TabAccount;
            return;
        }
        if (Top is AccountPage) return;
        Push(new AccountPage { Vm = new AccountPageViewModel(_workspace, _account, this, _openBrowser, _updater) });
    }

    public void ShowDashboard(int initialTab = HostsViewModel.TabHosts)
    {
        if (_stack?.RootPage is MainTabsPage mainTabs)
        {
            ShowFirst();
            mainTabs.Vm.SelectedTab = initialTab;
            return;
        }
        if (initialTab == HostsViewModel.TabAccount)
        {
            ShowAccount();
            return;
        }
        ShowDevices();
    }

    public void ShowBot(RemoteBot bot, BotDetailTab initialTab = BotDetailTab.Sessions)
    {
        if (_stack?.RootPage is MainTabsPage && initialTab == BotDetailTab.Home)
        {
            if (Top is BotHomePage existingHome && ReferenceEquals(existingHome.Vm.ActiveBot, bot))
            {
                return;
            }
            Push(new BotHomePage
            {
                Vm = new BotHomeViewModel(_workspace, _account, this, _openBrowser, initialBot: bot, isSecondaryWorkspace: true),
                Workspace = _workspace,
                Navigator = this,
                OpenBrowser = _openBrowser,
            });
            return;
        }
        if (Top is BotDetailPage { Vm: { } existing }
            && ReferenceEquals(existing.Bot, bot)
            && existing.SelectedTab == (int)initialTab)
        {
            return;
        }
        Push(new BotDetailPage { Vm = new BotDetailViewModel(bot, _workspace, this, initialTab) });
    }

    public void ShowBotGroup(RemoteBotGroup group, string? threadId = null)
    {
        if (Top is BotGroupDetailPage { Vm: { } existing }
            && ReferenceEquals(existing.Group, group)
            && string.Equals(existing.CurrentThreadId ?? "", threadId ?? "", StringComparison.Ordinal))
        {
            return;
        }
        Push(new BotGroupDetailPage { Vm = new BotGroupDetailViewModel(group, _workspace, this, threadId) });
    }

    public void ShowBotCalendar(RemoteBot? scopeBot = null)
    {
        if (Top is BotCalendarPage) return;
        Push(new BotCalendarPage { Vm = new BotCalendarViewModel(_workspace, this, scopeBot) });
    }

    public void ShowSession(RemoteSession session)
    {
        if (TryWakeMirroredCloudSession(session, replace: false, forceConversation: false)) return;
        var originalHostId = session.Project.Host.Id;
        var resolved = ResolveExecutableSession(session);
        if (!string.Equals(originalHostId, resolved.Project.Host.Id, StringComparison.Ordinal))
        {
            MobileSessionReadStore.Current.MarkRead(originalHostId, session.Id);
        }
        ShowResolvedSession(resolved);
    }

    public void ReplaceSession(RemoteSession session)
    {
        if (_stack is null) return;
        if (TryWakeMirroredCloudSession(session, replace: true, forceConversation: false)) return;
        ReplaceResolvedSession(ResolveExecutableSession(session));
    }

    private bool IsShowingSession(RemoteSession session) =>
        (Top is ConversationPage { Vm: { } cvm } && RemoteSession.HasSameIdentity(cvm.Session, session))
        || (Top is TerminalPage { Vm: { } tvm } && RemoteSession.HasSameIdentity(tvm.Session, session))
        || (Top is SessionDetailPage { Vm: { } svm } && RemoteSession.HasSameIdentity(svm.Session, session));

    private void ShowResolvedSession(RemoteSession session)
    {
        MobileSessionReadStore.Current.MarkRead(session.Project.Host.Id, session.Id);
        if (IsShowingSession(session)) return;
        Push(CreateSessionPage(session));
    }

    private void ReplaceResolvedSession(RemoteSession session)
    {
        if (_stack is null || IsShowingSession(session)) return;
        var next = CreateSessionPage(session);
        if (_stack.Depth <= 1)
        {
            Push(next);
            return;
        }
        Component? replaced;
        try
        {
            replaced = _stack.ReplaceTop(next);
            if (replaced is not null) _pages.Remove(replaced);
            _pages.Add(next);
            MobileDiagnostics.NotePage(next.GetType().Name);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_stack.Top, next))
            {
                _pages.Remove(next);
                try { (next as IClosablePage)?.OnClosed(); } catch { }
            }
            MobileDiagnostics.RecordCrash($"MobileShell.ReplaceSession({next.GetType().Name})", ex, isTerminating: false, isRecovered: true);
            return;
        }
        if (replaced is not null)
        {
            try { (replaced as IClosablePage)?.OnClosed(); }
            catch (Exception ex)
            {
                MobileDiagnostics.RecordCrash($"MobileShell.ReplaceSession.Close({replaced.GetType().Name})", ex, isTerminating: false, isRecovered: true);
            }
        }
    }

    private Component CreateSessionPage(RemoteSession session)
    {
        // A GUI session opens its conversation when the host speaks acp.gui (G-A), or its details with an update note (G-0).
        if (session.IsGui)
        {
            return _workspace.SupportsConversations(session.Project.Host)
                ? new ConversationPage { Vm = new ConversationViewModel(session, _workspace, this, _openBrowser) }
                : new SessionDetailPage { Vm = new SessionDetailViewModel(session, _workspace, this) };
        }
        return new TerminalPage { Vm = new TerminalViewModel(session, _workspace, this) };
    }

    /// <summary>
    /// Transparent cross-host session routing (design/29 §5.4): when a user taps a mirrored cross-device session
    /// listed under an initiator host (e.g. a Mac session whose execution host is Octopus Cloud), jump directly to
    /// the real executing session on that host when it is already synced online.
    /// </summary>
    internal RemoteSession ResolveExecutableSession(RemoteSession session)
    {
        if (!session.IsExecutedRemotely || string.IsNullOrWhiteSpace(session.ExecutionHostId)) return session;
        var execHost = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, session.ExecutionHostId, StringComparison.Ordinal));
        if (execHost is null || !execHost.IsOnline) return session;
        return FindSessionOnHost(execHost, session.Id) ?? session;
    }

    private static RemoteSession? FindSessionOnHost(RemoteHost host, string sessionId)
    {
        foreach (var project in host.Projects)
        {
            var real = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (real is not null) return real;
        }
        return null;
    }

    private bool TryWakeMirroredCloudSession(RemoteSession session, bool replace, bool forceConversation)
    {
        if (!session.IsExecutedRemotely || string.IsNullOrWhiteSpace(session.ExecutionHostId)) return false;
        var execHost = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, session.ExecutionHostId, StringComparison.Ordinal));
        if (execHost is not { IsCloud: true }) return false;
        var needsWake = execHost.IsCloudHibernated || execHost.IsCloudTransitioning;
        var needsConnect = execHost.IsOnline && !execHost.IsPaired;
        if (!needsWake && !needsConnect) return false;

        var key = $"{execHost.Id}\0{session.Id}";
        if (string.Equals(_wakingMirroredKey, key, StringComparison.Ordinal)) return true;
        _wakingMirroredKey = key;
        var label = needsConnect
            ? MobileLangResources.Get(MobileLangResourceKind.CloudConnectAction)
            : MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting);
        NotifyCurrentPage($"{execHost.Name} · {label}", isError: false);

        var wakeTask = WakeAndOpenMirroredCloudSessionAsync(session, execHost, key, needsConnect, replace, forceConversation);
        PendingMirroredWakeTask = wakeTask;
        wakeTask.SafeFireAndForget("CLOUD_MIRROR");
        return true;
    }

    private async Task WakeAndOpenMirroredCloudSessionAsync(
        RemoteSession session,
        RemoteHost execHost,
        string key,
        bool needsConnect,
        bool replace,
        bool forceConversation)
    {
        try
        {
            var ready = needsConnect
                ? await _workspace.ConnectCloudHostAsync(execHost).ConfigureAwait(false)
                : await _workspace.WakeCloudAsync(execHost).ConfigureAwait(false);
            if (ready is { IsOnline: true, IsPaired: true } && FindSessionOnHost(ready, session.Id) is null)
            {
                await _workspace.RefreshAsync().ConfigureAwait(false);
            }
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_stack is null) return;
                var resolved = (ready is not null ? FindSessionOnHost(ready, session.Id) : null)
                    ?? FindSessionOnHost(execHost, session.Id);
                if (resolved is not null)
                {
                    OpenResolvedSession(resolved, replace, forceConversation);
                }
                else if (ready is { IsOnline: true, IsPaired: true })
                {
                    ShowHost(ready);
                }
                else
                {
                    NotifyCurrentPage(MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, execHost.Name), isError: true);
                }
            });
        }
        catch (Octopus.Remote.Security.HandshakeException)
        {
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_stack is null) return;
                if (execHost.AcceptsPassword) ShowAccessPassword(execHost);
                else ShowPairing(execHost);
            });
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            var message = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase)
                ? MobileLangResources.Get(MobileLangResourceKind.CloudCoWorkRequired)
                : MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, e.Message);
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_stack is not null) NotifyCurrentPage(message, isError: true);
            });
        }
        finally
        {
            if (string.Equals(_wakingMirroredKey, key, StringComparison.Ordinal))
            {
                _wakingMirroredKey = null;
            }
        }
    }

    private void OpenResolvedSession(RemoteSession session, bool replace, bool forceConversation)
    {
        if (replace)
        {
            ReplaceResolvedSession(session);
        }
        else if (forceConversation)
        {
            if (Top is ConversationPage { Vm: { } existing } && RemoteSession.HasSameIdentity(existing.Session, session)) return;
            Push(new ConversationPage { Vm = new ConversationViewModel(session, _workspace, this, _openBrowser) });
        }
        else
        {
            ShowResolvedSession(session);
        }
    }

    private void NotifyCurrentPage(string message, bool isError)
    {
        LastNoticeMessage = message;
        switch (Top)
        {
            case HostPage { Vm: { } hostVm }:
                hostVm.Actions.ShowNotice(message);
                break;
            case ConversationPage { Vm: { } convVm }:
                convVm.Actions.ShowNotice(message);
                break;
            case TerminalPage { Vm: { } termVm }:
                termVm.Actions.ShowNotice(message);
                break;
            case SessionDetailPage { Vm: { } detailVm }:
                detailVm.Actions.ShowNotice(message);
                break;
            case BotHomePage botHome:
                botHome.ShowNotice(message);
                break;
            case MainTabsPage mainTabs:
                if (isError && mainTabs.Vm.IsHostsTab) mainTabs.Vm.ShowCloudError(message);
                else mainTabs.ShowNotice(message);
                break;
            case HostsPage { Vm: { } hostsVm } when isError:
                hostsVm.ShowCloudError(message);
                break;
        }
    }

    private static void CancelDeliveredSessionNotifications(SessionDeepLink target)
    {
        if (string.IsNullOrWhiteSpace(target.ItemId)) return;
        MobileHost.Notifications.Cancel(SessionDeepLink.BuildNotificationIdentifier(target.HostId, target.ItemId, target.EntryId, target.Kind));
        if (!string.IsNullOrWhiteSpace(target.EntryId))
        {
            MobileHost.Notifications.Cancel(SessionDeepLink.BuildNotificationIdentifier(target.HostId, target.ItemId, entryId: null, MobileNotificationCategory.Approval));
        }
        MobileHost.NotificationMonitor?.CancelForSession(target.HostId, target.ItemId);
    }

    private void CancelPendingSessionDeepLink()
    {
        var previous = Interlocked.Exchange(ref _sessionDeepLinkCts, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        try { previous.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private void BeginSessionDeepLinkRouting(SessionDeepLink target)
    {
        CancelPendingSessionDeepLink();
        var cts = new CancellationTokenSource();
        _sessionDeepLinkCts = cts;
        var task = RouteSessionDeepLinkAsync(target, cts.Token);
        PendingSessionDeepLinkTask = task;
        task.SafeFireAndForget("LINK");
    }

    private async Task RouteSessionDeepLinkAsync(SessionDeepLink target, CancellationToken cancellationToken)
    {
        try
        {
            // Trigger foreground reconnect & refresh before resolving the target host/session.
            MobileHost.NotifyForegrounded();
            _workspace.OnAppForegrounded();
            try
            {
                await _workspace.RefreshAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested) return;
            }

            if (cancellationToken.IsCancellationRequested) return;

            var (host, project, session) = await ResolveSessionTargetWithWaitAsync(target, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return;

            // Phase 1 4-Tab Activity landing (spec §7): for approval push notifications on MainTabsPage,
            // revalidate live state against the host first, then land on Activity & highlight the live card
            // (never auto-approve; expired/handled items surface a clear notice without exposing stale buttons).
            var isMainTabsApprovalPush = string.Equals(target.Kind, SessionDeepLink.CategoryKey(MobileNotificationCategory.Approval), StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(target.EntryId)
                && await UiDispatcher.InvokeAsync(() => _stack?.RootPage is MainTabsPage);

            if (isMainTabsApprovalPush)
            {
                var stillPending = await RevalidatePendingApprovalAsync(host, session, target, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) return;

                if (stillPending)
                {
                    var mainTabs = await UiDispatcher.InvokeAsync(() => _stack?.RootPage as MainTabsPage);
                    if (mainTabs is not null)
                    {
                        await UiDispatcher.InvokeAsync(async () =>
                        {
                            if (_stack is null || cancellationToken.IsCancellationRequested) return;
                            ShowFirst();
                            mainTabs.Vm.SelectedTab = HostsViewModel.TabActivity;
                            await mainTabs.Vm.RefreshPendingApprovalsAsync();
                            if (_stack is null || cancellationToken.IsCancellationRequested) return;
                            var highlighted = mainTabs.Vm.HighlightApprovalCard(target.HostId, target.ItemId, target.EntryId);
                            if (!highlighted && session is not null)
                            {
                                ShowSession(session);
                            }
                        });
                    }
                }
                else
                {
                    MobileActivityTelemetry.RecordInboxCardStale("approval_push");
                    await UiDispatcher.InvokeAsync(() =>
                    {
                        if (_stack is null || cancellationToken.IsCancellationRequested) return;
                        if (_stack.RootPage is MainTabsPage mainTabs)
                        {
                            ShowFirst();
                            mainTabs.Vm.SelectedTab = HostsViewModel.TabActivity;
                        }
                        NotifyCurrentPage(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), isError: false);
                    });
                }
                return;
            }

            await UiDispatcher.InvokeAsync(() =>
            {
                if (_stack is null || cancellationToken.IsCancellationRequested) return;
                if (session is not null)
                {
                    ShowSession(session);
                }
                else if (host is { IsOnline: true, IsPaired: true })
                {
                    ShowHost(host, initialProjectGroupKey: null, initialExpandedProjectId: project?.Id ?? target.ProjectId);
                    if (!string.IsNullOrWhiteSpace(target.ItemId) && string.IsNullOrWhiteSpace(target.EntryId))
                    {
                        NotifyCurrentPage(MobileLangResources.Get(MobileLangResourceKind.NotificationSessionClosed), isError: false);
                    }
                }
                else if (host is not null && !host.IsOnline && string.IsNullOrWhiteSpace(target.EntryId))
                {
                    NotifyCurrentPage(MobileLangResources.Format(MobileLangResourceKind.NotificationHostOffline, host.Name), isError: false);
                }
            });

            // Mandatory stale-approval security rule: NEVER auto-approve or act on cached notification payload.
            // Re-query fresh state from the host; if entryId is no longer pending (handled, cancelled, or host offline),
            // display a clear informational notice and never permit stale decisions.
            if (!string.IsNullOrWhiteSpace(target.EntryId))
            {
                var stillPending = await RevalidatePendingApprovalAsync(host, session, target, cancellationToken).ConfigureAwait(false);
                if (!stillPending && !cancellationToken.IsCancellationRequested)
                {
                    MobileActivityTelemetry.RecordInboxCardStale("approval_push");
                    await UiDispatcher.InvokeAsync(() =>
                    {
                        if (_stack is null || cancellationToken.IsCancellationRequested) return;
                        NotifyCurrentPage(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), isError: false);
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LINK", $"Session deep-link routing failed: {ex.Message}");
        }
    }

    private async Task<(RemoteHost? Host, RemoteProject? Project, RemoteSession? Session)> ResolveSessionTargetWithWaitAsync(
        SessionDeepLink target,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + SessionDeepLinkSyncTimeout;
        var loadedWithoutSessionChecks = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var resolved = await UiDispatcher.InvokeAsync(() => TryResolveSessionTarget(target));
            if (resolved.Session is not null) return resolved;
            if (string.IsNullOrWhiteSpace(target.ItemId) && resolved.Host is not null) return resolved;

            var host = resolved.Host;
            if (host is not null && !host.IsOnline && !_workspace.IsResuming)
            {
                return resolved;
            }
            if (host is { IsOnline: true, IsPaired: false } && !_workspace.IsResuming)
            {
                return resolved;
            }
            if (host is { IsOnline: true, IsPaired: true } && host.Projects.Count > 0 && !_workspace.IsResuming)
            {
                if (++loadedWithoutSessionChecks >= 4)
                {
                    return resolved;
                }
            }

            if (DateTimeOffset.UtcNow >= deadline) return resolved;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return (null, null, null);
    }

    private (RemoteHost? Host, RemoteProject? Project, RemoteSession? Session) TryResolveSessionTarget(SessionDeepLink target)
    {
        var host = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, target.HostId, StringComparison.Ordinal));
        if (host is null) return (null, null, null);

        var project = !string.IsNullOrWhiteSpace(target.ProjectId)
            ? host.Projects.FirstOrDefault(p => string.Equals(p.Id, target.ProjectId, StringComparison.Ordinal))
            : null;

        RemoteSession? session = null;
        if (!string.IsNullOrWhiteSpace(target.ItemId))
        {
            session = project?.Sessions.FirstOrDefault(s => string.Equals(s.Id, target.ItemId, StringComparison.Ordinal))
                ?? FindSessionOnHost(host, target.ItemId);
            if (session is not null)
            {
                project = session.Project;
            }
        }

        return (host, project, session);
    }

    private async Task<bool> RevalidatePendingApprovalAsync(
        RemoteHost? host,
        RemoteSession? session,
        SessionDeepLink target,
        CancellationToken cancellationToken)
    {
        if (host is not { IsOnline: true, IsPaired: true } || string.IsNullOrWhiteSpace(target.EntryId))
        {
            return false;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            if (_workspace.SupportsAcpInbox(host))
            {
                var pending = await _workspace.ListPendingApprovalsAsync(host, limit.Token).ConfigureAwait(false);
                return pending.Any(a =>
                    string.Equals(a.EntryId, target.EntryId, StringComparison.Ordinal)
                    && (string.IsNullOrWhiteSpace(target.ItemId) || string.Equals(a.ItemId, target.ItemId, StringComparison.Ordinal)));
            }

            if (session is { IsGui: true } && _workspace.SupportsConversations(host))
            {
                using var conversation = await _workspace.OpenConversationAsync(session, limit.Token).ConfigureAwait(false);
                return await UiDispatcher.InvokeAsync(() => conversation.Entries.Any(entry =>
                    string.Equals(entry.Id, target.EntryId, StringComparison.Ordinal)
                    && ((entry is ConversationPermissionEntry perm && perm.IsOpen)
                        || (entry is ConversationQuestionEntry question && question.IsOpen))));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        return false;
    }

    public void ShowConversation(RemoteSession session)
    {
        if (TryWakeMirroredCloudSession(session, replace: false, forceConversation: true)) return;
        var originalHostId = session.Project.Host.Id;
        session = ResolveExecutableSession(session);
        MobileSessionReadStore.Current.MarkRead(session.Project.Host.Id, session.Id);
        if (!string.Equals(originalHostId, session.Project.Host.Id, StringComparison.Ordinal))
        {
            MobileSessionReadStore.Current.MarkRead(originalHostId, session.Id);
        }
        if (Top is ConversationPage { Vm: { } existing } && RemoteSession.HasSameIdentity(existing.Session, session)) return;
        Push(new ConversationPage { Vm = new ConversationViewModel(session, _workspace, this, _openBrowser) });
    }

    public void ShowSessionDetails(RemoteSession session)
    {
        if (Top is SessionDetailPage { Vm: { } existing } && RemoteSession.HasSameIdentity(existing.Session, session)) return;
        Push(new SessionDetailPage { Vm = new SessionDetailViewModel(session, _workspace, this) });
    }

    public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null)
    {
        if (Top is FolderPickerPage { Vm: { } existing } && ReferenceEquals(existing.Host, host)) return;
        Push(new FolderPickerPage { Vm = new FolderPickerViewModel(host, _workspace, this, created) });
    }

    // Files, changes and diffs (Files/).
    public void ShowFiles(RemoteProject project, string? folder = null)
    {
        var targetFolder = folder ?? project.Path;
        if (Top is FilesPage { Vm: { } existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.Folder, targetFolder, StringComparison.Ordinal))
        {
            return;
        }
        Push(new FilesPage { Vm = new FilesViewModel(project, targetFolder, _workspace, this) });
    }

    public void ShowFile(RemoteProject project, string path, string? location = null) =>
        ShowFileCore(project, path, location, openInEditMode: false);

    public void ShowFileForEdit(RemoteProject project, string path, string? location = null) =>
        ShowFileCore(project, path, location, openInEditMode: true);

    private void ShowFileCore(RemoteProject project, string path, string? location, bool openInEditMode)
    {
        if (Top is FileViewerPage { Vm: { } existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.Path, path, StringComparison.Ordinal))
        {
            if (openInEditMode) existing.EnterEditModeCommand.Execute(null);
            return;
        }
        Push(new FileViewerPage { Vm = new FileViewerViewModel(project, path, location, _workspace, this, _openBrowser, openInEditMode) });
    }

    public void ShowChanges(RemoteProject project, string? workspacePath = null)
    {
        if (Top is ChangesPage { Vm: { } existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.WorkspacePath ?? "", workspacePath ?? "", StringComparison.Ordinal))
        {
            return;
        }
        Push(new ChangesPage { Vm = new ChangesViewModel(project, workspacePath, _workspace, this) });
    }

    public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change)
    {
        if (Top is DiffPage { Vm: { } existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.WorkspacePath ?? "", workspacePath ?? "", StringComparison.Ordinal)
            && string.Equals(existing.Change.Path, change.Path, StringComparison.Ordinal))
        {
            return;
        }
        Push(new DiffPage { Vm = new DiffViewModel(project, workspacePath, change, _workspace, this) });
    }

    public void ShowPairing(RemoteHost host)
    {
        if (Top is PairingPage { Vm: { } existing }
            && string.Equals(existing.HostName, host.Name, StringComparison.Ordinal))
        {
            return;
        }
        Push(new PairingPage { Vm = new PairingViewModel(host, _workspace, this) });
    }

    public void ShowAccessPassword(RemoteHost host)
    {
        if (Top is AccessPasswordPage { Vm: { } existing } && ReferenceEquals(existing.Host, host)) return;
        Push(new AccessPasswordPage { Vm = new AccessPasswordViewModel(host, _workspace, this) });
    }

    public void ShowPairing(string hostName, PairingAttempt attempt)
    {
        if (Top is PairingPage { Vm: { } existing }
            && string.Equals(existing.HostName, hostName, StringComparison.Ordinal))
        {
            return;
        }
        Push(new PairingPage { Vm = new PairingViewModel(hostName, attempt, this) });
    }

    public void ShowAddHost() => ShowAddHost(null, autoConnect: false);

    public void ShowAddHost(string? initialTarget, bool autoConnect = false)
    {
        if (Top is AddHostPage) return;
        Push(new AddHostPage { Vm = new AddHostViewModel(_workspace, _account, this, initialTarget, autoConnect) });
    }

    public void ShowSignIn()
    {
        // With an official service: the welcome page's "Sign in", on top of the list. Without one there is only the address to ask for.
        if (_account.OfficialServer is null)
        {
            ShowCustomServer();
        }
        else
        {
            if (Top is WelcomePage) return;
            Push(new WelcomePage { Vm = new WelcomeViewModel(_account, _workspace, this, _openBrowser, isOnTop: true) });
        }
    }

    public void ShowCustomServer() => ShowCustomServer(null);

    public void ShowCustomServer(string? initialLink)
    {
        if (Top is CustomServerPage) return;
        Push(new CustomServerPage { Vm = new CustomServerViewModel(_account, this, _openBrowser, initialLink) });
    }

    public void ShowVoiceSettings()
    {
        if (Top is VoiceSettingsPage) return;
        Push(new VoiceSettingsPage { Vm = new VoiceSettingsViewModel(MobileHost.Voice, this) });
    }

    public void ShowSettings()
    {
        if (Top is SettingsPage) return;
        Push(new SettingsPage { Vm = new SettingsViewModel(_workspace, _account, this, _openBrowser, _updater) });
    }

    public void ShowWallet()
    {
        if (Top is WalletPage) return;
        Push(new WalletPage { Vm = new WalletViewModel(_workspace, _account, this, _openBrowser) });
    }

    public void ShowDiagnostics()
    {
        if (Top is DiagnosticsPage) return;
        Push(new DiagnosticsPage { Vm = new DiagnosticsViewModel(_workspace, _account, this, _openBrowser) });
    }

    public void ShowProjectHub(RemoteProject project, int initialTab = 0)
    {
        if (Top is ProjectHubPage { Vm: { } existing }
            && ReferenceEquals(existing.Project, project)
            && existing.SelectedTab == initialTab)
        {
            return;
        }
        Push(new ProjectHubPage { Vm = new ProjectHubViewModel(project, _workspace, this, initialTab) });
    }

    public void ShowUsage(RemoteHost? host = null)
    {
        if (Top is UsagePage) return;
        Push(new UsagePage { Vm = new UsageViewModel(_workspace, this, host) });
    }

    public void ShowTunnels(RemoteHost? host = null)
    {
        if (Top is TunnelsPage) return;
        Push(new TunnelsPage { Vm = new TunnelsViewModel(_workspace, this, host) });
    }

    public void ShowDesktopSettings(RemoteHost? host = null)
    {
        if (Top is DesktopSettingsPage) return;
        Push(new DesktopSettingsPage { Vm = new DesktopSettingsViewModel(_workspace, this, host) });
    }

    public void ShowCloudDesktop(RemoteHost host)
    {
        if (Top is CloudDesktopPage { Vm: { } existing } && ReferenceEquals(existing.Host, host)) return;
        Push(new CloudDesktopPage { Vm = new CloudDesktopViewModel(host, _workspace, this) });
    }

    public void ShowTeams()
    {
        if (Top is TeamsPage) return;
        Push(new TeamsPage { Vm = new TeamsViewModel(_workspace, _account, this) });
    }

    public void ShowProviderImport(string link) =>
        Push(new ProviderImportPage { Vm = new ProviderImportViewModel(link, _workspace, this) });

    public void ShowFirst() => _stack?.PopToRoot();

    public void Back() => _stack?.Pop();

    private void Push(Component page)
    {
        if (_stack is null) return;
        try
        {
            _pages.Add(page);
            _stack.Push(page);
            MobileDiagnostics.NotePage(page.GetType().Name);
        }
        catch (Exception ex)
        {
            _pages.Remove(page);
            MobileDiagnostics.RecordCrash($"MobileShell.Push({page.GetType().Name})", ex, isTerminating: false, isRecovered: true);
        }
    }

    // Signing in or out, and choosing or leaving the use without an account, replace everything: no page of one
    // survives into the other.
    private void Show()
    {
        _lastAccountState = CurrentAccountState();
        CloseAll();
        Component first = ShowsHosts
            ? (_useBotHomeRoot
                ? new BotHomePage
                {
                    Vm = new BotHomeViewModel(_workspace, _account, this, _openBrowser),
                    Workspace = _workspace,
                    Navigator = this,
                    OpenBrowser = _openBrowser,
                }
                : _useMainTabsRoot
                    ? new MainTabsPage { Vm = new HostsViewModel(_workspace, _account, this, _openBrowser, _updater) }
                    : new HostsPage { Vm = new HostsViewModel(_workspace, _account, this, _openBrowser, _updater) })
            : new WelcomePage { Vm = new WelcomeViewModel(_account, _workspace, this, _openBrowser) };
        _stack = new MobileNavigationStack { Key = _stackId++, CanBeginSwipeBack = () => !HasOpenOverlay() };
        _stack.SetRoot(first);
        _stack.Navigated += OnNavigated;
        _stack.PageRevealed += OnPageRevealed;
        _stack.PageCovered += OnPageCovered;
        _stack.PageClosed += OnPageClosed;
        if (IsMounted) Invalidate();
        MobileDiagnostics.NotePage(first.GetType().Name);
        if (_account.IsSignedIn && _pendingSignedInDeepLink is { } pending)
        {
            _pendingSignedInDeepLink = null;
            HandleDeepLink(pending);
        }
    }

    private void CloseAll()
    {
        CancelPendingSessionDeepLink();
        if (_stack is not null)
        {
            _stack.Settle();
            _stack.CanBeginSwipeBack = null;
            _stack.Navigated -= OnNavigated;
            _stack.PageRevealed -= OnPageRevealed;
            _stack.PageCovered -= OnPageCovered;
            _stack.PageClosed -= OnPageClosed;
        }
        var pagesToClose = _pages.ToList();
        _pages.Clear();
        foreach (var page in pagesToClose) (page as IClosablePage)?.OnClosed();
        (_stack?.RootPage as IClosablePage)?.OnClosed();
        _stack = null;
    }

    private static void OnPageCovered(Component page) => (page as IMobilePage)?.OnCovered();

    private static void OnPageRevealed(Component page) => (page as IMobilePage)?.OnRevealed();

    private void OnPageClosed(Component page) => _pages.Remove(page);

    private void OnNavigated(MobileNavigationKind kind, Component? page)
    {
        if (_stack?.Top is { } top)
        {
            MobileDiagnostics.NotePage(top.GetType().Name);
        }
        if (kind == MobileNavigationKind.Pop && _stack?.Top is ConversationPage conversation)
        {
            conversation.ScrollToBottomOnEntry();
        }
    }

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        void Apply()
        {
            if (!_accountSubscribed || _lastAccountState == CurrentAccountState()) return;
            Show();
        }
        if (UiDispatcher.CheckAccess()) Apply();
        else UiDispatcher.Post(Apply);
    }
}
