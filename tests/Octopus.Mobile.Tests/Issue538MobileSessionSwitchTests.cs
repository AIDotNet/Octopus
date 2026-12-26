using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for GitHub #538 item 1:
/// - Identity-based <see cref="RemoteSession"/> deduplication (instead of <c>ReferenceEquals</c>),
/// - Zero blank-frame switching and LRU caching of embedded <see cref="ConversationPage"/>s in <see cref="BotHomePage"/>,
/// - Immediate <see cref="ConversationPage.TimelineBottomClearance"/> adjustment and static dock-height caching.
/// </summary>
public sealed class Issue538MobileSessionSwitchTests
{
    [Fact]
    public async Task BotHome_reselecting_same_chat_with_fresh_RemoteSession_reuses_ConversationPage_and_ViewModel()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;

        var xigua = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        vm.SelectBot(xigua);
        Assert.True(Phone.Until(() => ReferenceEquals(vm.ActiveBot, xigua) && homePage.EmbeddedConversation?.Vm.IsLoaded == true));

        var initialPage = homePage.EmbeddedConversation!;
        var initialVm = initialPage.Vm;
        var homeChat = xigua.Chats.Single(c => c.IsHome);

        // Force chat.ToRemoteSession() to allocate a brand-new RemoteSession instance with identical (Host.Id, Id, IsGui).
        xigua.BackingProject.Sessions.Clear();
        var freshSession = homeChat.ToRemoteSession();
        Assert.NotSame(initialVm.Session, freshSession);
        Assert.True(RemoteSession.HasSameIdentity(initialVm.Session, freshSession));

        // Re-selecting the same chat inline must reuse the existing ConversationPage and ConversationViewModel.
        xigua.BackingProject.Sessions.Clear();
        vm.OpenBotChatInline(homeChat);
        Phone.Pump();

        Assert.Same(initialPage, homePage.EmbeddedConversation);
        Assert.Same(initialVm, homePage.EmbeddedConversation!.Vm);
        Assert.False(initialPage.IsClosed);

        // Background refresh / EnsureActiveBotHomeSessionAsync must also keep the same page alive.
        xigua.BackingProject.Sessions.Clear();
        await vm.RefreshAsync();
        Phone.Pump();

        Assert.Same(initialPage, homePage.EmbeddedConversation);
        Assert.Same(initialVm, homePage.EmbeddedConversation!.Vm);
        Assert.False(initialPage.IsClosed);
    }

    [Fact]
    public void BotHome_switching_chats_reuses_LRU_cached_ConversationPages_with_lifecycle_and_disposes_evicted_and_closed()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;

        var xigua = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var otherBot = phone.Workspace.Hosts.SelectMany(h => h.Bots).First(b => !ReferenceEquals(b, xigua));
        Assert.True(xigua.Chats.Count >= 4, "Demo xigua bot should seed at least 4 chats");

        var chatA = xigua.Chats[0];
        var chatB = xigua.Chats[1];
        var chatC = xigua.Chats[2];
        var chatD = xigua.Chats[3];
        chatD.IsOpen = true;
        chatD.IsGui = true;

        // 1. Open Chat A.
        vm.SelectBot(xigua);
        Assert.True(Phone.Until(() => ReferenceEquals(vm.ActiveBot, xigua) && homePage.EmbeddedConversation?.Vm.IsLoaded == true));
        vm.OpenBotChatInline(chatA);
        Assert.True(Phone.Until(() => homePage.EmbeddedConversation?.Vm.Session.Id == chatA.Id && homePage.EmbeddedConversation.Vm.IsLoaded));

        var pageA = homePage.EmbeddedConversation!;
        var vmA = pageA.Vm;
        Assert.False(pageA.IsCovered);
        Assert.Equal(1, homePage.CachedConversationCount);

        // 2. Switch A -> B: A is covered (kept warm in cache), B becomes active.
        vm.OpenBotChatInline(chatB);
        Assert.True(Phone.Until(() => homePage.EmbeddedConversation?.Vm.Session.Id == chatB.Id && homePage.EmbeddedConversation.Vm.IsLoaded));

        var pageB = homePage.EmbeddedConversation!;
        Assert.NotSame(pageA, pageB);
        Assert.True(pageA.IsCovered);
        Assert.Equal(1, pageA.CoveredCount);
        Assert.False(pageA.IsClosed);
        Assert.False(pageB.IsCovered);
        Assert.Equal(2, homePage.CachedConversationCount);

        // 3. Switch B -> A: A is reused from LRU cache (same page & VM) with OnRevealed, B gets OnCovered.
        vm.OpenBotChatInline(chatA);
        Phone.Pump();

        Assert.Same(pageA, homePage.EmbeddedConversation);
        Assert.Same(vmA, homePage.EmbeddedConversation!.Vm);
        Assert.False(pageA.IsCovered);
        Assert.Equal(1, pageA.RevealedCount);
        Assert.True(pageB.IsCovered);
        Assert.Equal(1, pageB.CoveredCount);
        Assert.False(pageB.IsClosed);
        Assert.Equal(2, homePage.CachedConversationCount);

        // 4. Switch A -> C: cache reaches cap (3). LRU order from oldest to newest is B, A, C.
        vm.OpenBotChatInline(chatC);
        Assert.True(Phone.Until(() => homePage.EmbeddedConversation?.Vm.Session.Id == chatC.Id && homePage.EmbeddedConversation.Vm.IsLoaded));

        var pageC = homePage.EmbeddedConversation!;
        Assert.Equal(BotHomePage.MaxCachedConversations, homePage.CachedConversationCount);
        Assert.False(pageA.IsClosed);
        Assert.False(pageB.IsClosed);
        Assert.False(pageC.IsClosed);

        // 5. Switch C -> D: exceeds cap (3), so LRU entry B is evicted & disposed while A, C, D stay cached.
        vm.OpenBotChatInline(chatD);
        Assert.True(Phone.Until(() => homePage.EmbeddedConversation?.Vm.Session.Id == chatD.Id && homePage.EmbeddedConversation.Vm.IsLoaded));

        var pageD = homePage.EmbeddedConversation!;
        Assert.Equal(BotHomePage.MaxCachedConversations, homePage.CachedConversationCount);
        Assert.True(pageB.IsClosed);
        Assert.False(pageA.IsClosed);
        Assert.False(pageC.IsClosed);
        Assert.False(pageD.IsClosed);

        // 6. Switch to another Bot: all cached pages of xigua are evicted and disposed.
        vm.SelectBot(otherBot);
        Assert.True(Phone.Until(() => ReferenceEquals(vm.ActiveBot, otherBot)
            && homePage.EmbeddedConversation is { } otherPage
            && otherPage.Vm.Session.Project.Id == otherBot.BackingProject.Id));

        var otherBotPage = homePage.EmbeddedConversation!;
        Assert.True(pageA.IsClosed);
        Assert.True(pageC.IsClosed);
        Assert.True(pageD.IsClosed);
        Assert.Equal(1, homePage.CachedConversationCount);
        Assert.False(otherBotPage.IsClosed);

        // 7. Closing BotHomePage disposes all remaining cached conversations cleanly.
        homePage.OnClosed();
        Assert.True(otherBotPage.IsClosed);
        Assert.Equal(0, homePage.CachedConversationCount);
    }

    [Fact]
    public void ConversationPage_SetExternalBottomInset_immediately_updates_clearance_and_caches_dock_height_for_next_page()
    {
        ConversationPage.ResetCachedDockHeightForTests();
        using var phone = new Phone();
        var station = phone.Workspace.Hosts.Single(h => h.Id == "station");
        var gui = station.Projects[0].Sessions.Single(s => s.IsGui);

        var page1 = new ConversationPage
        {
            Vm = new ConversationViewModel(gui, phone.Workspace, phone.Shell),
            IsEmbedded = true,
        };
        try
        {
            // Before first layout, SetExternalBottomInset(72) must immediately add 72px to TimelineBottomClearance.
            var baseClearance = page1.TimelineBottomClearance;
            page1.SetExternalBottomInset(72);
            Assert.Equal(baseClearance + 72, page1.TimelineBottomClearance, 0.5);

            // Clearing the external inset (e.g. keyboard shown -> dock hidden) immediately restores base clearance.
            page1.SetExternalBottomInset(0);
            Assert.Equal(baseClearance, page1.TimelineBottomClearance, 0.5);

            // Mount page1 with the 72px dock inset so OnLayoutCompleted measures the real composer dock height.
            page1.SetExternalBottomInset(72);
            using var screen1 = new Screen(page1, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
            Assert.True(Phone.Until(() => page1.Vm.IsLoaded));
            var dock = screen1.Get("BottomDockWrapper");
            Assert.True(dock.BoundingRect.Height > 0);
            var settledClearance = page1.TimelineBottomClearance;
            Assert.True(settledClearance >= dock.BoundingRect.Height + 72 + 36);

            // A newly constructed ConversationPage starts with the cached dock height + inset BEFORE first layout,
            // preventing any frame-2 vertical jump when switching sessions.
            var page2 = new ConversationPage
            {
                Vm = new ConversationViewModel(gui, phone.Workspace, phone.Shell),
                IsEmbedded = true,
            };
            try
            {
                page2.SetExternalBottomInset(72);
                Assert.Equal(settledClearance, page2.TimelineBottomClearance, 0.5);

                using var screen2 = new Screen(page2, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
                Assert.True(Phone.Until(() => page2.Vm.IsLoaded));
                Assert.Equal(settledClearance, page2.TimelineBottomClearance, 0.5);
            }
            finally
            {
                page2.OnClosed();
            }
        }
        finally
        {
            page1.OnClosed();
        }
    }

    [Fact]
    public void MobileShell_session_navigation_deduplicates_by_stable_identity_and_respects_surface_change()
    {
        using var phone = new Phone();
        var station = phone.Workspace.Hosts.Single(h => h.Id == "station");
        var gui = station.Projects[0].Sessions.Single(s => s.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Vm.IsLoaded));

        var initialPage = phone.Top<ConversationPage>();
        var initialVm = initialPage.Vm;
        var initialDepth = phone.Shell.Stack!.Depth;

        // A freshly allocated RemoteSession with the same (Host.Id, Id, IsGui) must not push or replace the page.
        var duplicateGui = new RemoteSession(gui.Project, gui.Id, gui.Kind, gui.Title)
        {
            AgentId = gui.AgentId,
            IsGui = true,
        };
        Assert.NotSame(gui, duplicateGui);

        phone.Shell.ShowSession(duplicateGui);
        phone.Shell.ShowConversation(duplicateGui);
        phone.Shell.ReplaceSession(duplicateGui);
        Phone.Pump();

        Assert.Equal(initialDepth, phone.Shell.Stack.Depth);
        Assert.Same(initialPage, phone.Top<ConversationPage>());
        Assert.Same(initialVm, phone.Top<ConversationPage>().Vm);
        Assert.False(initialPage.IsClosed);

        // Changing surface (IsGui: true -> false) for the same (Host.Id, Id) must switch to TerminalPage.
        var terminalSurface = new RemoteSession(gui.Project, gui.Id, gui.Kind, gui.Title)
        {
            AgentId = gui.AgentId,
            IsGui = false,
        };
        Assert.False(RemoteSession.HasSameIdentity(gui, terminalSurface));

        phone.Shell.ReplaceSession(terminalSurface);
        Phone.Pump();

        Assert.IsType<TerminalPage>(phone.Shell.Top);
        Assert.True(initialPage.IsClosed);
    }
}
