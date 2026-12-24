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
    private const double BottomDockClearance = 72;
    private const double EmbeddedTerminalTop = 82;

    /// <summary>More than any home indicator: whatever takes this much of the lower edge is a keyboard.</summary>
    private const double KeyboardMinHeight = 120;

    private readonly Ref<Element> _canvas = new();
    private readonly PageRefresh _refresh;
    private ConversationPage? _conversation;
    private TerminalPage? _terminal;
    private BotDetailViewModel? _wiredDetail;
    private UIRoot? _root;
    private bool _closed;

    public BotHomePage() => _refresh = new PageRefresh(TimeSpan.FromSeconds(12), () => Vm.RefreshAsync().SafeFireAndForget("BOTS"));

    /// <summary>Where the chats of the Bot come from.</summary>
    public required IRemoteWorkspace Workspace { get; set; }

    public required INavigator Navigator { get; set; }

    public Action<Uri>? OpenBrowser { get; set; }

    internal ConversationPage? EmbeddedConversation => _conversation;
    internal TerminalPage? EmbeddedTerminal => _terminal;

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
        _refresh.Cover();
        _conversation?.OnCovered();
        _terminal?.OnCovered();
    }

    public override void OnRevealed()
    {
        _refresh.Reveal();
        _conversation?.OnRevealed();
        _terminal?.OnRevealed();
        if (!MobileHost.IsBackgrounded) Vm.RefreshAsync().SafeFireAndForget("BOTS");
        _conversation?.ScrollToBottomOnEntry();
    }

    protected override void Close()
    {
        _closed = true;
        _refresh.Close();
        Vm.ActiveSessionChanged -= OnActiveSessionChanged;
        Vm.PrefillChatPromptRequested -= OnPrefillChatPromptRequested;
        WireActiveBotDetail(null);
        CloseSession();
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
            CloseSession();
            return;
        }
        if (session.IsGui && Workspace.SupportsConversations(session.Project.Host))
        {
            if (_conversation is not { Vm: var shown } || !ReferenceEquals(shown.Session, session))
            {
                CloseSession();
                _conversation = new ConversationPage
                {
                    Vm = new ConversationViewModel(
                        session,
                        Workspace,
                        Navigator,
                        OpenBrowser ?? MobileHost.OpenBrowser,
                        preferFullAccessDefault: Vm.ShouldPreferFullAccessForActiveBot),
                    IsEmbedded = true,
                };
                _conversation.ScrollToBottomOnEntry();
            }
        }
        else if (_terminal is not { Vm: var shown } || !ReferenceEquals(shown.Session, session))
        {
            CloseSession();
            _terminal = new TerminalPage
            {
                Vm = new TerminalViewModel(session, Workspace, Navigator),
                EmbeddedTop = EmbeddedTerminalTop,
            };
        }
        KeepClearOfDock();
        Refresh();
    }

    private void CloseSession()
    {
        var conversation = _conversation;
        var terminal = _terminal;
        _conversation = null;
        _terminal = null;
        conversation?.OnClosed();
        terminal?.OnClosed();
        Refresh();
    }

    private void KeepClearOfDock()
    {
        var inset = Vm.ShowBottomWorkspaceDock ? BottomDockClearance : 0;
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
