using AwA.Arc;
using AwA.Arc.Special;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Bots;

/// <summary>
/// The workspace of a Bot: its chat fills the page under a floating name and a floating dock, which leads to its
/// sessions, capabilities, tasks and files. As the root of the app it also has a drawer that pushes all of it aside.
/// </summary>
public partial class BotHomePage
{
    internal const int MaxCachedConversations = 3;
    private const double BottomDockClearance = 72;
    private const double EmbeddedTerminalTop = 82;

    /// <summary>More than any home indicator: whatever takes this much of the lower edge is a keyboard.</summary>
    private const double KeyboardMinHeight = 120;

    internal readonly record struct SessionIdentityKey(string HostId, string SessionId)
    {
        public static SessionIdentityKey From(RemoteSession session) => new(session.Project.Host.Id, session.Id);

        public string RenderKey => $"conv:{HostId}\0{SessionId}";
    }

    private readonly record struct BotScopeKey(string HostId, string ProjectId)
    {
        public static BotScopeKey From(RemoteSession session) => new(session.Project.Host.Id, session.Project.Id);
    }

    internal sealed class CachedConversation(SessionIdentityKey key, ConversationPage page, long lastUsedStamp)
    {
        public SessionIdentityKey Key { get; } = key;
        public ConversationPage Page { get; } = page;
        public long LastUsedStamp { get; set; } = lastUsedStamp;
    }

    private readonly Ref<Element> _canvas = new();
    private readonly PageRefresh _refresh;
    private readonly List<CachedConversation> _conversationCache = [];
    private BotScopeKey? _cachedBotScope;
    private long _cacheUseStamp;
    private ConversationPage? _conversation;
    private TerminalPage? _terminal;
    private BotDetailViewModel? _wiredDetail;
    private UIRoot? _root;
    private bool _isCovered;
    private bool _closed;

    public BotHomePage() => _refresh = new PageRefresh(TimeSpan.FromSeconds(12), () => Vm.RefreshOnPollAsync().SafeFireAndForget("BOTS"));

    /// <summary>Where the chats of the Bot come from.</summary>
    public required IRemoteWorkspace Workspace { get; set; }

    public required INavigator Navigator { get; set; }

    public Action<Uri>? OpenBrowser { get; set; }

    internal ConversationPage? EmbeddedConversation => _conversation;
    internal TerminalPage? EmbeddedTerminal => _terminal;
    internal IReadOnlyList<CachedConversation> CachedConversations => _conversationCache;
    internal int CachedConversationCount => _conversationCache.Count;

    private string? EmbeddedTerminalKey => _terminal is { Vm.Session: var session }
        ? $"term:{session.Project.Host.Id}\0{session.Id}"
        : null;

    private double CurrentBottomDockInset => Vm.ShowBottomWorkspaceDock ? BottomDockClearance : 0;

    internal void ShowNotice(string message)
    {
        if (!string.IsNullOrWhiteSpace(message)) Toasts.Show(message);
    }

    protected override void OnOpened()
    {
        Vm.ActiveSessionChanged += OnActiveSessionChanged;
        Vm.PrefillChatPromptRequested += OnPrefillChatPromptRequested;
        WireActiveBotDetail(Vm.ActiveBotDetail);
        ShowSession(Vm.ActiveHomeSession);
        _refresh.Open();
        // After the first frame, so that the page comes in smoothly.
        UiDispatcher.Post(() =>
        {
            if (!_closed) Vm.StartAsync().SafeFireAndForget("BOTS");
        });
    }

    protected override void OnMount()
    {
        base.OnMount();
        _root = Root;
        _root?.LayoutCompleted += OnLayoutCompleted;
    }

    protected override void OnUnmount()
    {
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _root = null;
        base.OnUnmount();
    }

    public override void OnCovered()
    {
        _isCovered = true;
        _refresh.Cover();
        _conversation?.OnCovered();
        _terminal?.OnCovered();
    }

    public override void OnRevealed()
    {
        _isCovered = false;
        _refresh.Reveal();
        _conversation?.OnRevealed();
        _terminal?.OnRevealed();
        if (!MobileHost.IsBackgrounded) Vm.RefreshOnRevealAsync().SafeFireAndForget("BOTS");
        _conversation?.ScrollToBottomOnEntry();
    }

    protected override void Close()
    {
        _closed = true;
        _refresh.Close();
        Vm.ActiveSessionChanged -= OnActiveSessionChanged;
        Vm.PrefillChatPromptRequested -= OnPrefillChatPromptRequested;
        WireActiveBotDetail(null);
        CloseAllSessions();
    }

    protected override void OnModelChanged(object? sender, string? propertyName)
    {
        if (!ReferenceEquals(sender, Vm)) return;
        switch (propertyName)
        {
            case nameof(BotHomeViewModel.ActiveBotDetail):
                WireActiveBotDetail(Vm.ActiveBotDetail);
                break;
            case nameof(BotHomeViewModel.ShowBottomWorkspaceDock):
            case nameof(BotHomeViewModel.IsKeyboardVisible):
                KeepClearOfDock();
                break;
        }
    }

    /// <summary>The page ends above the keyboard while that is up; the dock makes room for typing then.</summary>
    private void OnLayoutCompleted(UIRoot root)
    {
        if (_closed || _canvas.Current?.BoundingRect is not { Height: > 0 } canvas) return;
        var isUp = root.RootElement.BoundingRect.Bottom - canvas.Bottom > KeyboardMinHeight;
        if (Vm.IsKeyboardVisible != isUp) Vm.IsKeyboardVisible = isUp;
    }

    // ---- the chat that is shown

    private void OnActiveSessionChanged(RemoteSession? session) => UiDispatcher.Run(() => ShowSession(session));

    private void ShowSession(RemoteSession? session)
    {
        if (_closed) return;
        if (session is null)
        {
            CloseAllSessions();
            return;
        }

        var isGui = session.IsGui && Workspace.SupportsConversations(session.Project.Host);
        var botScope = BotScopeKey.From(session);
        var key = SessionIdentityKey.From(session);
        var inset = CurrentBottomDockInset;

        if (isGui)
        {
            if (_conversation is { Vm: var shown } && RemoteSession.HasSameIdentity(shown.Session, session))
            {
                var staleTerminal = _terminal;
                _terminal = null;
                _conversation.SetExternalBottomInset(inset);
                if (staleTerminal is not null)
                {
                    Refresh();
                    staleTerminal.OnCovered();
                    staleTerminal.OnClosed();
                }
                return;
            }

            List<ConversationPage>? toDispose = null;
            if (_cachedBotScope is { } currentScope && currentScope != botScope && _conversationCache.Count > 0)
            {
                toDispose = [.. _conversationCache.Select(static entry => entry.Page)];
                _conversationCache.Clear();
            }
            _cachedBotScope = botScope;

            var previousConversation = _conversation;
            var previousTerminal = _terminal;
            CachedConversation? cached = null;
            for (var i = 0; i < _conversationCache.Count; i++)
            {
                if (_conversationCache[i].Key == key)
                {
                    cached = _conversationCache[i];
                    break;
                }
            }

            ConversationPage target;
            var fromCache = cached is not null;
            if (cached is not null)
            {
                cached.LastUsedStamp = ++_cacheUseStamp;
                target = cached.Page;
            }
            else
            {
                if (_conversationCache.Count >= MaxCachedConversations)
                {
                    var lruIndex = FindLruIndex();
                    if (lruIndex >= 0)
                    {
                        var evicted = _conversationCache[lruIndex].Page;
                        _conversationCache.RemoveAt(lruIndex);
                        toDispose ??= [];
                        toDispose.Add(evicted);
                    }
                }

                target = new ConversationPage
                {
                    Vm = new ConversationViewModel(
                        session,
                        Workspace,
                        Navigator,
                        OpenBrowser ?? MobileHost.OpenBrowser,
                        preferFullAccessDefault: Vm.ShouldPreferFullAccessForActiveBot),
                    IsEmbedded = true,
                };
                _conversationCache.Add(new CachedConversation(key, target, ++_cacheUseStamp));
            }

            // Switch active page directly without an intermediate blank Refresh().
            if (previousConversation is not null && !ReferenceEquals(previousConversation, target))
            {
                previousConversation.OnCovered();
            }
            previousTerminal?.OnCovered();
            if (previousConversation is not null || previousTerminal is not null)
            {
                _root?.FocusManager.ClearFocus();
            }

            _conversation = target;
            _terminal = null;

            if (fromCache)
            {
                if (!_isCovered) target.OnRevealed();
            }
            else if (_isCovered)
            {
                target.OnCovered();
            }
            target.SetExternalBottomInset(inset);
            Refresh();

            previousTerminal?.OnClosed();
            DisposePages(toDispose, exclude: target);
            return;
        }

        if (_terminal is { Vm: var shownTerminal } && RemoteSession.HasSameIdentity(shownTerminal.Session, session))
        {
            _terminal.SetExternalBottomInset(inset);
            return;
        }

        List<ConversationPage>? evictedConversations = null;
        if (_cachedBotScope is { } prevScope && prevScope != botScope)
        {
            if (_conversationCache.Count > 0)
            {
                evictedConversations = [.. _conversationCache.Select(static entry => entry.Page)];
                _conversationCache.Clear();
            }
        }
        else
        {
            for (var i = _conversationCache.Count - 1; i >= 0; i--)
            {
                if (_conversationCache[i].Key == key)
                {
                    evictedConversations ??= [];
                    evictedConversations.Add(_conversationCache[i].Page);
                    _conversationCache.RemoveAt(i);
                }
            }
        }
        _cachedBotScope = botScope;

        var oldConversation = _conversation;
        var oldTerminal = _terminal;
        var nextTerminal = new TerminalPage
        {
            Vm = new TerminalViewModel(session, Workspace, Navigator),
            EmbeddedTop = EmbeddedTerminalTop,
        };
        nextTerminal.SetExternalBottomInset(inset);

        oldConversation?.OnCovered();
        oldTerminal?.OnCovered();
        if (oldConversation is not null || oldTerminal is not null)
        {
            _root?.FocusManager.ClearFocus();
        }

        _conversation = null;
        _terminal = nextTerminal;
        if (_isCovered) nextTerminal.OnCovered();
        Refresh();

        oldTerminal?.OnClosed();
        DisposePages(evictedConversations, exclude: null);
    }

    private int FindLruIndex()
    {
        var bestIndex = -1;
        var oldestStamp = long.MaxValue;
        for (var i = 0; i < _conversationCache.Count; i++)
        {
            if (_conversationCache[i].LastUsedStamp < oldestStamp)
            {
                oldestStamp = _conversationCache[i].LastUsedStamp;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    private static void DisposePages(List<ConversationPage>? pages, ConversationPage? exclude)
    {
        if (pages is null) return;
        foreach (var page in pages)
        {
            if (ReferenceEquals(page, exclude)) continue;
            page.OnCovered();
            page.OnClosed();
        }
    }

    private void CloseAllSessions()
    {
        var conversations = _conversationCache.Count > 0
            ? _conversationCache.Select(static entry => entry.Page).ToList()
            : (_conversation is not null ? [_conversation] : new List<ConversationPage>());
        var terminal = _terminal;
        var hadAny = conversations.Count > 0 || terminal is not null;

        _conversationCache.Clear();
        _cachedBotScope = null;
        _conversation = null;
        _terminal = null;

        if (hadAny && !_closed) Refresh();

        DisposePages(conversations, exclude: null);
        if (terminal is not null)
        {
            terminal.OnCovered();
            terminal.OnClosed();
        }
    }

    private void KeepClearOfDock()
    {
        var inset = CurrentBottomDockInset;
        _conversation?.SetExternalBottomInset(inset);
        _terminal?.SetExternalBottomInset(inset);
    }

    // The composer it goes to may only come up with the next build.
    private void OnPrefillChatPromptRequested(string prompt) => UiDispatcher.Post(() => _conversation?.PrefillPrompt(prompt));

    // ---- the dock

    /// <summary>The tabs with the number each has in the view model: a Bot that was opened from a list has fewer.</summary>
    private List<(int Tab, GlassTab View)> DockTabs()
    {
        var tabs = new List<(int, GlassTab)>
        {
            (BotHomeViewModel.WorkspaceTabChat, Dock("DockTabChat", MobileLangResourceKind.BotWorkspaceTabChat, ArcIcons.MessageCircle)),
            (BotHomeViewModel.WorkspaceTabSessions, Dock("DockTabSessions", MobileLangResourceKind.BotWorkspaceTabSessions, LucideGlyphs.MessagesSquare, Vm.SessionsDockBadge)),
        };
        if (Vm.IsRootWorkspace) tabs.Add((BotHomeViewModel.WorkspaceTabCapabilities, Dock("DockTabCapabilities", MobileLangResourceKind.BotWorkspaceTabCapabilities, LucideGlyphs.Plug)));
        tabs.Add((BotHomeViewModel.WorkspaceTabTasks, Dock("DockTabTasks", MobileLangResourceKind.BotWorkspaceTabTasks, LucideGlyphs.SquareCheck, Vm.TasksDockBadge)));
        if (Vm.IsRootWorkspace) tabs.Add((BotHomeViewModel.WorkspaceTabSpace, Dock("DockTabSpace", MobileLangResourceKind.BotWorkspaceTabSpace, ArcIcons.LayoutGrid)));
        return tabs;
    }

    private static GlassTab Dock(string id, MobileLangResourceKind label, AwAUI.Svg.SvgDocument icon, string? badge = null) =>
        new() { Id = id, Label = L(label), Icon = icon, Badge = badge };

    // ---- the Bot's details ask for things only a page can do

    private void WireActiveBotDetail(BotDetailViewModel? detail)
    {
        if (ReferenceEquals(_wiredDetail, detail)) return;
        if (_wiredDetail is not null)
        {
            _wiredDetail.CopyShareLinkRequested -= OnCopyShareLinkRequested;
            _wiredDetail.ErrorNoticeRequested -= ShowNotice;
            _wiredDetail.OpenUrlRequested -= OnOpenUrlRequested;
        }
        _wiredDetail = detail;
        if (_wiredDetail is not null)
        {
            _wiredDetail.CopyShareLinkRequested += OnCopyShareLinkRequested;
            _wiredDetail.ErrorNoticeRequested += ShowNotice;
            _wiredDetail.OpenUrlRequested += OnOpenUrlRequested;
        }
    }

    private void OnCopyShareLinkRequested(string link) => BotLinks.CopyAsync(this, link, Toasts).SafeFireAndForget("CLIPBOARD");

    private void OnOpenUrlRequested(string url) => BotLinks.Open(url);
}
