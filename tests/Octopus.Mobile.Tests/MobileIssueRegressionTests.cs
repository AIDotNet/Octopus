using AwAUI;
using AwAUI.Platform;
using Octopus.Core.Agents;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileIssueRegressionTests
{
    [Fact]
    public async Task DevicesTabView_RemoveHostAsync_RemovesStaleCloudHostFromWorkspace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var staleCloud = new RemoteHost("cloud:old-machine", "Old Cloud Host", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "old-machine",
        };
        session.Workspace.Hosts.Clear();
        session.Workspace.Hosts.Add(staleCloud);

        var view = new DevicesTabView { Workspace = session.Workspace };
        using var mounted = session.MountNode(view);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        Assert.Single(session.Workspace.Hosts);
        await session.Workspace.RemoveHostAsync(staleCloud, ct);
        Assert.Empty(session.Workspace.Hosts);
    }

    [Fact]
    public async Task BotDetailPage_SettingsTab_AllowsSelectingProviderAndShowsProviderInModelList()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var host = session.Workspace.Hosts[0];
        var bot = host.Bots[0];
        var page = new BotDetailPage
        {
            Bot = bot,
            InitialTab = BotDetailTab.Settings,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page);
        await page.LoadBotConfigOptionsAsync(ct);
        session.PumpFrames(4);
        mounted.Host.RunFrame();

        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-provider-picker"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-config-card"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "bot-model-list"));

        await page.SelectProviderAsync(AgentBackendRefs.Provider("openrouter"), ct);
        await page.SelectModelAsync("gpt-5.4", ct);

        Assert.Equal("provider:openrouter", bot.BackendRef);
        Assert.Equal("gpt-5.4", bot.Model);
    }

    [Fact]
    public void MainTabsPage_AccountTab_TouchTapOpensListItemAndTouchDragScrollsBody()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 620));

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.SelectTab(MainTabsPage.TabAccountId);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        Assert.NotNull(bodyEl);
        Assert.True(bodyEl.ScrollController.MaxOffset.Y > 0, $"Expected scrollable Account tab body, got MaxOffsetY={bodyEl.ScrollController.MaxOffset.Y}");

        // Touch-scroll upward inside the Account tab body.
        var scrollX = bodyEl.BoundingRect.Left + (bodyEl.BoundingRect.Width * 0.5f);
        var startY = bodyEl.BoundingRect.Top + (bodyEl.BoundingRect.Height * 0.7f);
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 1, new Point(scrollX, startY),
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 1, new Point(scrollX, startY - 40),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(26)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Move, PointerType.Touch, 1, new Point(scrollX, startY - 120),
            PointerButtons.None, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(42)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 1, new Point(scrollX, startY - 120),
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(58)));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.True(bodyEl.ScrollController.OffsetY > 0, $"Expected Account tab to scroll on touch drag, got OffsetY={bodyEl.ScrollController.OffsetY}");

        // Reset scroll so the Notifications row is within the visible viewport and verify a real touch tap navigates.
        var notifRow = MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-notifications-row");
        Assert.NotNull(notifRow);
        var targetScrollY = Math.Max(0, notifRow.BoundingRect.Top - bodyEl.BoundingRect.Top - 80);
        bodyEl.ScrollController.JumpTo(0, targetScrollY);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        var rect = notifRow.BoundingRect;
        var tapPoint = new Point(rect.Left + (rect.Width * 0.5f), rect.Top + (rect.Height * 0.5f));
        var hit = phone.Host.Pipeline.HitTest(tapPoint);
        Assert.NotNull(hit);

        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 2, tapPoint,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(100)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 2, tapPoint,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(120)));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.True(
            phone.Shell.TopPage is NotificationsPage,
            $"Expected NotificationsPage after tapping ({tapPoint.X:F1},{tapPoint.Y:F1}) [body={bodyEl.BoundingRect}, row={rect}, hit={hit.Tag}.{hit.ClassName} slot={hit.GetAttribute("data-slot")}], got {phone.Shell.TopPage?.GetType().Name}");
    }

    [Fact]
    public void MainTabs_ActivityAndBots_BackgroundWorkspaceChanged_MarshalsFrameRequestToUiThread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var uiThreadId = Environment.CurrentManagedThreadId;
        var offThreadFrameRequests = 0;
        phone.Root.FrameRequested += _ =>
        {
            if (Environment.CurrentManagedThreadId != uiThreadId)
            {
                Interlocked.Increment(ref offThreadFrameRequests);
            }
        };

        // Activity tab is active by default; trigger Workspace.Changed from a dedicated background thread.
        RunOnBackgroundThread(() => _ = session.Workspace.RefreshAsync(ct));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        // Switch to Bots tab and repeat from a dedicated background thread.
        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.SelectTab(MainTabsPage.TabBotsId);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        RunOnBackgroundThread(() => _ = session.Workspace.RefreshAsync(ct));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.Equal(0, Volatile.Read(ref offThreadFrameRequests));
    }

    [Fact]
    public void WelcomePage_UseLocalOnly_ResetRoot_MeSettingsRowTapNavigatesToSettingsPage()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: false);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        Assert.IsType<WelcomePage>(phone.Shell.TopPage);

        // Transition from WelcomePage to MainTabsPage via Local mode (triggers MobileAwShell.ResetRoot).
        session.Account.UseLocalOnly();
        session.PumpFrames(4);
        phone.Host.RunFrame();

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        Assert.IsType<MainTabsPage>(phone.Shell.TopPage);

        // Tap the Me tab (index 3) in the floating GlassTabBar.
        var glassTabs = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .Where(static e => string.Equals(e.GetAttribute("data-slot"), "arc-glass-tab-bar-tab", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(4, glassTabs.Count);
        TapElement(phone, glassTabs[3], pointerId: 10);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.Equal(MainTabsPage.TabAccountId, mainTabs.ActiveTabId);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-tab-view"));

        // Scroll Settings row into view if needed, then tap it with a real touch down/up.
        var settingsRow = MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-settings-row");
        Assert.NotNull(settingsRow);
        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        if (bodyEl is not null && settingsRow.BoundingRect.Bottom > bodyEl.BoundingRect.Bottom)
        {
            var targetScrollY = Math.Max(0, settingsRow.BoundingRect.Top - bodyEl.BoundingRect.Top - 80);
            bodyEl.ScrollController.JumpTo(0, targetScrollY);
            session.PumpFrames(2);
            phone.Host.RunFrame();
        }

        TapElement(phone, settingsRow, pointerId: 11);
        session.PumpFrames(4);
        phone.Host.RunFrame();

        Assert.IsType<SettingsPage>(phone.Shell.TopPage);
    }

    [Fact]
    public void MainTabsPage_FloatingBottomTabbar_RepeatedTouchSwitchesStayInSync()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        (string Id, int Index)[] sequence =
        [
            (MainTabsPage.TabBotsId, 1),
            (MainTabsPage.TabHostsId, 2),
            (MainTabsPage.TabAccountId, 3),
            (MainTabsPage.TabActivityId, 0),
            (MainTabsPage.TabAccountId, 3),
            (MainTabsPage.TabBotsId, 1),
            (MainTabsPage.TabActivityId, 0),
        ];

        for (var i = 0; i < sequence.Length; i++)
        {
            var (expectedTab, tabIndex) = sequence[i];
            var glassTabs = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
                .Where(static e => string.Equals(e.GetAttribute("data-slot"), "arc-glass-tab-bar-tab", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(4, glassTabs.Count);
            TapElement(phone, glassTabs[tabIndex], pointerId: 20 + i);
            session.PumpFrames(3);
            phone.Host.RunFrame();

            Assert.Equal(expectedTab, mainTabs.ActiveTabId);
            var updatedTabs = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
                .Where(static e => string.Equals(e.GetAttribute("data-slot"), "arc-glass-tab-bar-tab", StringComparison.Ordinal))
                .ToList();
            Assert.Equal("true", updatedTabs[tabIndex].GetAttribute("data-selected"));

            var expectedViewId = expectedTab switch
            {
                MainTabsPage.TabBotsId => "bots-tab-view",
                MainTabsPage.TabHostsId => "devices-tab-view",
                MainTabsPage.TabAccountId => "account-tab-view",
                _ => "activity-tab-view",
            };
            Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, expectedViewId));
        }
    }

    [Fact]
    public void MainTabsPage_SearchSheet_BackdropTapDismissesOverlay()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        mainTabs.OpenQuickSearch();
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.True(mainTabs.IsSearchOpen);

        var scrim = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-sheet-scrim", StringComparison.Ordinal));
        Assert.NotNull(scrim);

        // Tap the top portion of the backdrop scrim (above the 85vh sheet panel).
        var tapPoint = new Point(scrim.BoundingRect.Left + (scrim.BoundingRect.Width * 0.5f), 40f);
        var hit = phone.Host.Pipeline.HitTest(tapPoint);
        Assert.NotNull(hit);
        Assert.Equal("arc-mobile-sheet-scrim", hit.GetAttribute("data-slot"));

        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, 31, tapPoint,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(300)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, 31, tapPoint,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(320)));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.False(mainTabs.IsSearchOpen);
    }

    [Fact]
    public void MainTabsPage_SafeAreaUpdate_OffsetsHeaderBelowStatusBar()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(390, 844));

        session.Bridge.SafeArea.UpdateSafeArea(new Thickness(0, 48.8, 0, 24));
        session.PumpFrames(4);
        phone.Host.RunFrame();

        var pageEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page", StringComparison.Ordinal));
        var pageHeader = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-header", StringComparison.Ordinal));
        var header = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => e.ClassName.Contains("mob-header", StringComparison.Ordinal));
        var bodyEl = MobileAwTestSession.EnumerateElements(phone.Root.RootElement)
            .FirstOrDefault(static e => string.Equals(e.GetAttribute("data-slot"), "arc-mobile-page-body", StringComparison.Ordinal));
        Assert.NotNull(header);
        Assert.True(
            header.BoundingRect.Top >= 48f,
            $"Expected .mob-header below 48.8px SafeAreaTop, got Top={header.BoundingRect.Top:F1} (pageRect={pageEl?.BoundingRect}, pageHeaderRect={pageHeader?.BoundingRect}, bodyRect={bodyEl?.BoundingRect}, pageHeaderStyle='{pageHeader?.InlineStyle}')");
    }

    private static void TapElement(MobileSingleViewHandle phone, AwAUI.UI.Element element, long pointerId)
    {
        var rect = element.BoundingRect;
        var point = new Point(rect.Left + (rect.Width * 0.5f), rect.Top + (rect.Height * 0.5f));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(pointerId * 50)));
        phone.Root.Input.DispatchPointer(new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Touch, pointerId, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds((pointerId * 50) + 20)));
    }

    private static void RunOnBackgroundThread(Action work)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        if (failure is not null)
        {
            throw failure;
        }
    }
}
