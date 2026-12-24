using System.Collections.ObjectModel;
using AwAUI.Platform;
using Octopus.App.Common.Icons;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Tests;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for Scheme B Liquid Glass mobile redesign:
/// 1. Signed-in root defaults to <see cref="BotHomePage"/> (Bot Home conversation).
/// 2. Auto-provisions an Octopus Cloud machine if the user has none, and auto-creates a default <c>Octopus</c> Bot using the app logo.
/// 3. Top-left button expands the floating Left Drawer (user info + Cloud status + Bots + Global menu).
/// 4. Top-right button opens the 3-tab segmented Bottom Sheet for Bot settings.
/// </summary>
public sealed class MobileBotHomeTests
{
    [Fact]
    public void MobileShell_defaults_signed_in_root_to_BotHomePage_and_embeds_home_conversation()
    {
        var workspace = new DemoWorkspace();
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var homePage = Assert.IsType<BotHomePage>(shell.Top);
        var vm = homePage.Vm;

        // Auto-creates the default Octopus Bot on the online host with app logo and opens its Home chat directly.
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession && vm.ActiveBotUsesAppLogo), "default Octopus Bot Home chat opens automatically");
        Assert.Equal(RemoteBot.DefaultOctopusName, vm.ActiveBotName);
        Assert.True(vm.ActiveBot!.UsesAppLogo);
        Assert.NotNull(homePage.EmbeddedConversation);
        Assert.True(homePage.EmbeddedConversation!.IsEmbedded);
        Assert.True(screen.Find("HeaderOctopusLogo") is not null);
    }

    [Fact]
    public async Task FirstSignIn_without_cloud_auto_provisions_cloud_and_creates_default_Octopus_bot_with_logo()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var homePage = Assert.IsType<BotHomePage>(shell.Top);
        var vm = homePage.Vm;

        await vm.StartAsync();
        Phone.Pump();

        Assert.Equal(1, workspace.ProvisionCount);
        Assert.Equal(1, workspace.CreateBotCount);
        Assert.NotNull(workspace.LastCreateBotRequest);
        Assert.Equal("claude", workspace.LastCreateBotRequest!.AgentId);
        Assert.Equal("gui", workspace.LastCreateBotRequest.Surface);
        Assert.Equal("deepseek-v4.1-flash", workspace.LastCreateBotRequest.Model);
        Assert.NotNull(vm.ActiveBot);
        Assert.Equal("Octopus", vm.ActiveBot!.Name);
        Assert.Equal("deepseek-v4.1-flash", vm.ActiveBot.DefaultModelId);
        Assert.Equal(RemoteBot.DefaultOctopusIcon, vm.ActiveBot.Icon);
        Assert.True(vm.ActiveBot.UsesAppLogo);
        Assert.True(vm.ActiveBot.Host.IsCloud);
        Assert.NotNull(vm.ActiveHomeSession);
        Assert.True(vm.ActiveHomeSession!.IsGui);
        Assert.NotNull(homePage.EmbeddedConversation);
        Assert.False(vm.ShowSetupHero);
    }

    [Fact]
    public async Task SetupHero_reports_retryable_error_when_cloud_host_never_comes_online_and_recovers_after_retry()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        workspace.SeedRunningCloudWithOfflineHost();
        var account = new DemoAccount();

        // Built directly (not through a shown shell) so the short timeout is in place before the first bootstrap pass arms it.
        using var vm = new BotHomeViewModel(workspace, account, new MobileShell(workspace, account, useBotHomeRoot: true))
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
        };
        await vm.StartAsync();
        Phone.Pump();

        // The server says the machine is running, but the relay never reports the host online: the hero must stay on
        // the connect step without an error until the timeout, then surface a retryable error instead of spinning.
        Assert.True(vm.ShowSetupHero);
        Assert.True(vm.StepConnectActive);
        Assert.False(vm.HasActiveSession);
        Assert.True(Phone.Until(() => vm.HasSetupError), "connect step must time out into a retryable error");
        Assert.False(vm.StepConnectActive);
        Assert.True(vm.ShowSetupHero);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.BotHomeSetupConnectTimeout), vm.SetupErrorText);

        // The host recovers; Retry re-runs the bootstrap and finishes the setup.
        workspace.BringCloudHostOnline();
        vm.RetrySetupCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.HasActiveSession && !vm.HasSetupError), "retry must complete setup once the host is online");
    }

    [Fact]
    public async Task FirstSignIn_with_hibernated_cloud_auto_wakes_and_creates_default_Octopus_bot()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        workspace.SeedHibernatedCloud();
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var vm = Assert.IsType<BotHomePage>(shell.Top).Vm;
        await vm.StartAsync();
        Phone.Pump();

        Assert.Equal(0, workspace.ProvisionCount);
        Assert.Equal(1, workspace.WakeCount);
        Assert.Equal(1, workspace.CreateBotCount);
        Assert.True(vm.ActiveBotUsesAppLogo);
        Assert.Equal("Octopus", vm.ActiveBotName);
        Assert.True(vm.HasActiveSession);
    }

    [Fact]
    public async Task Bootstrap_refreshes_live_bots_before_creating_default_Octopus_bot_preventing_duplicates()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        var host = workspace.SeedOnlineCloudWithoutLoadedBots();
        workspace.OnRefreshBots = h =>
        {
            if (h.Bots.Count == 0)
            {
                var existing = new RemoteBot(h, "existing-octo", "Octopus", "/home/octo/.octopus/bots/octopus")
                {
                    Slug = "octopus",
                    AgentId = "claude",
                    Color = RemoteBot.DefaultOctopusColor,
                    HomeChatId = "existing-home-chat",
                };
                existing.Chats.Add(new RemoteBotChat(existing, "existing-home-chat", "home", "Home Chat")
                {
                    AgentId = "claude",
                    IsGui = true,
                    IsOpen = true,
                });
                h.Bots.Add(existing);
            }
            return true;
        };

        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var vm = Assert.IsType<BotHomePage>(shell.Top).Vm;
        await vm.StartAsync();
        Phone.Pump();

        Assert.True(workspace.RefreshBotsCount >= 1);
        Assert.Equal(0, workspace.CreateBotCount);
        Assert.Single(host.Bots);
        Assert.Equal("existing-octo", vm.ActiveBot!.Id);
        Assert.True(vm.HasActiveSession);
    }

    [Fact]
    public async Task Bootstrap_does_not_create_duplicate_bot_when_live_bot_refresh_fails()
    {
        var workspace = new AutoCloudTestWorkspace
        {
            IsCloudEnabled = true,
            OnRefreshBots = _ => false,
        };
        workspace.SeedOnlineCloudWithoutLoadedBots();

        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var vm = Assert.IsType<BotHomePage>(shell.Top).Vm;
        await vm.StartAsync();
        Phone.Pump();

        Assert.True(workspace.RefreshBotsCount >= 1);
        Assert.Equal(0, workspace.CreateBotCount);
    }

    [Fact]
    public async Task Provision_failure_shows_setup_error_and_retry_recovers_into_Octopus_home()
    {
        var workspace = new AutoCloudTestWorkspace
        {
            IsCloudEnabled = true,
            FailNextProvisionMessage = "Please bind your CoWork account first.",
        };
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var vm = Assert.IsType<BotHomePage>(shell.Top).Vm;
        await vm.StartAsync();
        Phone.Pump();

        Assert.True(vm.ShowSetupHero);
        Assert.True(vm.HasSetupError);
        Assert.True(vm.IsSetupCoWorkRequired);

        // Retry after resolving the error succeeds and opens the default Octopus Bot Home chat.
        await vm.RetrySetupCommand.ExecuteAsync(null);
        Phone.Pump();

        Assert.False(vm.HasSetupError);
        Assert.False(vm.ShowSetupHero);
        Assert.True(vm.HasActiveSession);
        Assert.Equal("Octopus", vm.ActiveBotName);
    }

    [Fact]
    public void LeftDrawer_and_RightBotSettingsSheet_and_DashboardNavigation_work_and_dismiss_on_back()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession));

        // 1. Top-left button opens floating Left Drawer with user info and Octopus Bot pinned first.
        vm.ToggleLeftDrawerCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsLeftDrawerOpen);
        Assert.Equal("Demo", vm.AccountName);
        Assert.NotEmpty(vm.DrawerBots);
        Assert.True(vm.DrawerBots[0].UsesAppLogo);
        Assert.True(vm.DrawerBots[0].IsDefault);

        // Hardware back dismisses Left Drawer first without exiting root.
        Assert.True(phone.Shell.HandleBackRequest());
        Assert.False(vm.IsLeftDrawerOpen);

        // 2. Top-right button navigates to the standalone BotDetailPage on the Settings tab.
        vm.OpenBotSettingsCommand.Execute(null);
        Phone.Settle();
        var detailPage = phone.Top<BotDetailPage>();
        var detailVm = Assert.IsType<BotDetailViewModel>(detailPage.Model());
        Assert.True(detailVm.IsSettingsTab);
        Assert.True(detailVm.UsesAppLogo);
        Assert.Equal(0, detailVm.SelectedPermissionIndex);

        // Hardware back pops BotDetailPage cleanly back to BotHomePage.
        Assert.True(phone.Shell.HandleBackRequest());
        Phone.Settle();
        Assert.IsType<BotHomePage>(phone.Shell.Top);

        // 3. Left Drawer global menu navigates to Scheme A HostsPage (no legacy 4-tab bar) with Back enabled.
        vm.OpenHostsDashboardCommand.Execute(null);
        Phone.Settle();
        var devicesPage = phone.Top<HostsPage>();
        var devicesVm = Assert.IsType<HostsViewModel>(devicesPage.Model());
        Assert.True(devicesVm.ShowBack);
        Assert.Null(phone.Screen.Find("HomeBottomDock"));
        Assert.Null(phone.Screen.Find("MainTabbar"));
        Assert.NotNull(phone.Screen.Find("DevicesPageTitle"));
        devicesVm.BackCommand.Execute(null);
        Phone.Settle();
        Assert.IsType<BotHomePage>(phone.Shell.Top);

        // 3b. Left Drawer Account button opens dedicated Liquid Glass AccountPage cleanly.
        vm.OpenAccountCommand.Execute(null);
        Phone.Settle();
        var accountPage = phone.Top<AccountPage>();
        var accountVm = Assert.IsType<AccountPageViewModel>(accountPage.Model());
        Assert.True(accountVm.IsSignedIn);
        accountVm.BackCommand.Execute(null);
        Phone.Settle();
        Assert.IsType<BotHomePage>(phone.Shell.Top);

        // 4. Deep-link octopus://bot/import opens Import Sheet directly on BotHomePage root.
        phone.Shell.HandleDeepLink(new Uri("octopus://bot/import?data=demo-home"));
        Assert.IsType<BotHomePage>(phone.Shell.Top);
        Assert.True(vm.Bots.IsImportOpen);
        Assert.Equal("octopus://bot/import?data=demo-home", vm.Bots.ImportLink);
    }

    [Fact]
    public async Task Legacy_terminal_cloud_bot_auto_upgrades_host_surface_to_gui_and_opens_gui_chat()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        var cloudHost = workspace.SeedOnlineCloudWithTerminalOctopusBot();
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var homePage = Assert.IsType<BotHomePage>(shell.Top);
        var vm = homePage.Vm;
        await vm.StartAsync();
        Phone.Pump();

        Assert.Equal("gui", workspace.HostDefaultSurface);
        Assert.Equal("full", workspace.HostDefaultPermission);
        Assert.Equal("auto", cloudHost.Bots[0].PermissionMode);
        Assert.NotNull(vm.ActiveHomeSession);
        Assert.True(vm.ActiveHomeSession!.IsGui);
        Assert.NotNull(homePage.EmbeddedConversation);
        Assert.Contains(cloudHost.Bots[0].Chats, c => c.IsGui);
    }

    [Fact]
    public void BotSettings_default_agent_sheet_shows_model_picker_controls()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession));

        vm.OpenBotSettingsCommand.Execute(null);
        Phone.Settle();
        var detailPage = phone.Top<BotDetailPage>();
        var detail = Assert.IsType<BotDetailViewModel>(detailPage.Model());
        detail.OpenDefaultAgentPickerCommand.Execute(null);
        Assert.True(Phone.Until(() => detail.IsDefaultAgentPickerOpen && detail.CanOpenDefaultModelPicker));
        Assert.True(detail.ShowDefaultModels);
        Assert.NotEmpty(detail.DefaultModelNames);
        Assert.NotEmpty(detail.DefaultAgentItems);
        Assert.NotEmpty(detail.DefaultModelItems);
        Assert.NotNull(phone.Screen.Find("DefaultModelButton"));
    }

    [Fact]
    public async Task Cloud_Bot_conversation_defaults_to_full_access_permission_mode()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        workspace.SeedOnlineCloudWithTerminalOctopusBot();
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var homePage = Assert.IsType<BotHomePage>(shell.Top);
        await homePage.Vm.StartAsync();
        Assert.True(Phone.Until(() => homePage.EmbeddedConversation?.Vm.IsLoaded == true));

        Assert.Equal("full", workspace.HostDefaultPermission);
        Assert.Equal("bypassPermissions", workspace.LastConversation?.LastModeSelected);
    }

    [Fact]
    public async Task RealSignIn_with_BotHomeRoot_lands_directly_on_BotHomePage()
    {
        await using var relay = new FakeRelay();
        using var phone = new RealPhone(relay, useBotHomeRoot: true);
        var welcome = phone.Model<WelcomeViewModel>();
        Assert.True(Phone.Until(() => welcome.IsReady));
        welcome.Email = "ada@example.com";
        welcome.SendCodeCommand.Execute(null);
        Assert.True(Phone.Until(() => welcome.IsCodeStep));
        welcome.Code = relay.LastEmailCode!;

        Assert.True(Phone.Until(() => phone.Shell.Top is BotHomePage && phone.Remote.Account.IsSignedIn),
            "signing in lands directly on BotHomePage");
    }

    [Fact]
    public async Task Initial_launch_shows_animated_loader_until_first_sync_finishes_and_never_flashes_empty_state()
    {
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = new AutoCloudTestWorkspace
        {
            IsCloudEnabled = false,
            RefreshGate = refreshGate.Task,
        };
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var homePage = Assert.IsType<BotHomePage>(shell.Top);
        var vm = homePage.Vm;
        var loader = screen.Part<OctopusLaunchLoader>("LaunchLoaderCanvas");

        // Before first sync finishes: animated Liquid Glass launch loader is shown; "No Bot" card is NOT shown!
        Assert.True(vm.ShowInitialLoadingView);
        Assert.False(vm.ShowEmptyNoBotCard);
        Assert.True(vm.IsHeaderStatusBusy);
        Assert.True(screen.Find("LaunchLoaderCanvas") is not null);
        Assert.True(loader.IsRunning);

        // Release the refresh gate with no Cloud & no hosts -> cleanly transitions to empty state & pauses timer.
        var startTask = vm.StartAsync();
        refreshGate.TrySetResult();
        await startTask;
        Phone.Pump();

        Assert.False(vm.ShowInitialLoadingView);
        Assert.True(vm.ShowEmptyNoBotCard);
        Assert.False(screen.Find("LaunchLoaderCanvas") is not null);
        Assert.False(loader.IsRunning);
    }

    [Fact]
    public async Task SetupHero_launch_loader_animates_when_revealed_and_resumes_after_ancestor_hide_and_show()
    {
        var wakeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        workspace.SeedHibernatedCloud();
        workspace.WakeGate = wakeGate.Task;

        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            Phone.Pump();

            var homePage = Assert.IsType<BotHomePage>(shell.Top);
            var vm = homePage.Vm;
            var startTask = vm.StartAsync();
            Assert.True(Phone.Until(() => vm.ShowSetupHero && screen.Find("SetupHeroOrbital") is not null));
            var orbital = screen.Part<OctopusLaunchLoader>("SetupHeroOrbital");
            Assert.True(Phone.Until(() => orbital.IsRunning), "SetupHeroOrbital animation timer must run when SetupHeroView appears");

            // Switching to another tab hides ancestor WorkspaceChatView -> pauses timer; returning revives it.
            vm.SelectWorkspaceTasksTabCommand.Execute(null);
            Phone.Pump();
            Assert.True(Phone.Until(() => !orbital.IsRunning));

            vm.SelectWorkspaceChatTabCommand.Execute(null);
            Phone.Pump();
            Assert.True(Phone.Until(() => screen.Find("SetupHeroOrbital") is not null && screen.Part<OctopusLaunchLoader>("SetupHeroOrbital").IsRunning), "the hero moves again when the chat tab is back");

            wakeGate.TrySetResult();
            await startTask;
            Phone.Pump();
        }
        finally
        {
            wakeGate.TrySetResult();
        }
    }

    [Fact]
    public void SchemeA_Devices_deduplicates_CloudHero_jumps_to_expanded_project_and_HostPage_uses_glass_pill_and_collapsible_search()
    {
        var workspace = new AutoCloudTestWorkspace { IsCloudEnabled = true };
        var cloudHost = workspace.SeedOnlineCloudWithTerminalOctopusBot();
        var p1 = new RemoteProject(cloudHost, "p-octo", "Octopus", "~/code/Octopus") { DefaultBranch = "main", Color = "#38BDF8" };
        p1.Sessions.Add(new RemoteSession(p1, "s-1", SessionKind.Agent, "Refactor Devices") { IsGui = true, Activity = SessionActivity.Working });
        var p2 = new RemoteProject(cloudHost, "p-ws", "workspace", "~/workspace") { DefaultBranch = "main", Color = "#818CF8" };
        p2.Sessions.Add(new RemoteSession(p2, "s-2", SessionKind.Terminal, "zsh") { Activity = SessionActivity.Idle });
        cloudHost.Projects.Add(p1);
        cloudHost.Projects.Add(p2);

        var localMac = new RemoteHost("mac-1", "MacBook Pro", HostLink.Lan, isPaired: true);
        var macProj = new RemoteProject(localMac, "p-mac", "Means", "~/Means") { DefaultBranch = "main", Color = "#22C55E" };
        localMac.Projects.Add(macProj);
        workspace.Hosts.Add(localMac);

        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        // Open Scheme A Devices hub from Bot Home.
        var homeVm = Assert.IsType<BotHomePage>(shell.Top).Vm;
        homeVm.OpenHostsDashboardCommand.Execute(null);
        Phone.Settle();

        var devicesPage = Assert.IsType<HostsPage>(shell.Top);
        var devicesVm = Assert.IsType<HostsViewModel>(devicesPage.Model());

        // Cloud appears in CloudHeroCard (with 1-tap project chips) and is NOT duplicated inside OnlineLocal.
        Assert.True(devicesVm.ShowCloudHeroCard);
        Assert.Equal(2, devicesVm.CloudProjectChips.Count);
        Assert.Single(devicesVm.OnlineLocal);
        Assert.Equal("MacBook Pro", devicesVm.OnlineLocal[0].Name);
        Assert.True(devicesVm.OnlineLocal[0].HasProjectChips);
        Assert.Null(screen.Find("MainTabbar"));

        // Tapping the 2nd Cloud project chip jumps to HostPage with that project focused & expanded.
        devicesVm.CloudProjectChips[1].OpenCommand.Execute(null);
        Phone.Settle();

        var hostPage = Assert.IsType<HostPage>(shell.Top);
        var hostVm = Assert.IsType<HostViewModel>(hostPage.Model());
        Assert.Equal("Octopus Cloud", hostVm.Title);
        Assert.NotNull(screen.Find("SwitchDeviceButton"));
        Assert.NotNull(screen.Find("HostSearchToggleButton"));

        // Collapsible search starts hidden to keep slim project cards immediately visible, and toggles open on tap.
        Assert.False(hostVm.ShowSearchBar);
        hostVm.ToggleSearchCommand.Execute(null);
        Assert.True(hostVm.ShowSearchBar);
        hostVm.ToggleSearchCommand.Execute(null);
        Assert.False(hostVm.ShowSearchBar);

        // Focused project chip ("workspace") is expanded while non-focused "Octopus" is collapsed.
        Assert.True(hostVm.Sections.Single(s => s.Project.Id == "p-ws").IsExpanded);
        Assert.False(hostVm.Sections.Single(s => s.Project.Id == "p-octo").IsExpanded);
    }

    [Fact]
    public void FiveTab_BotWorkspace_Navigation_TasksTemplates_SpaceSystemFiles_AndKeyboardDockCoordination_Work()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession));

        // 1. Default Tab 0 (Chat): centered floating Bot avatar + dual quick actions + 5-tab bottom glass dock.
        Assert.True(vm.IsChatWorkspaceTab);
        Assert.True(vm.ShowBottomWorkspaceDock);
        Assert.True(vm.ShowChatQuickActions);
        Assert.True(phone.Screen.Find("WorkspaceBottomDock") is not null);
        Assert.True(phone.Screen.Find("ChatQuickActionsPill") is not null);

        // Keyboard opening hides the bottom dock cleanly and restores when dismissed.
        phone.Screen.Window.SendSafeArea(new Thickness(0, 0, 0, 300));
        Assert.True(Phone.Until(() => vm.IsKeyboardVisible));
        Assert.False(vm.ShowBottomWorkspaceDock);
        phone.Screen.Window.SendSafeArea(default);
        Assert.True(Phone.Until(() => !vm.IsKeyboardVisible));
        Assert.True(vm.ShowBottomWorkspaceDock);

        // 2. Switch to Tab 1 (Sessions), select a non-home sub-chat inline -> returns to Tab 0 with return pill.
        var xigua = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        vm.SelectBot(xigua);
        Assert.True(Phone.Until(() => ReferenceEquals(vm.ActiveBot, xigua) && vm.HasActiveSession));

        vm.SelectWorkspaceSessionsTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsSessionsWorkspaceTab);
        Assert.True(vm.ShowSessionsPlusAction);
        var subChat = vm.ActiveBotDetail!.ActiveChats.First(c => !c.IsHome);
        subChat.OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.IsChatWorkspaceTab && vm.IsViewingSubChat));
        Assert.Equal(subChat.Title, vm.ActiveChatTitle);

        vm.ReturnToHomeChatCommand.Execute(null);
        Assert.True(Phone.Until(() => !vm.IsViewingSubChat));

        // 3. Switch to Tab 2 (Capabilities): Connectors + Skills discovery from skills/.
        vm.SelectWorkspaceCapabilitiesTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsCapabilitiesWorkspaceTab);
        Assert.True(vm.ShowCapabilitiesPlusAction);
        Assert.True(vm.IsConnectorsSubTab);

        vm.CapabilitiesSubTab = 1;
        Assert.True(Phone.Until(() => vm.HasSkillItems));
        Assert.Contains(vm.SkillItems, s => s.Name == "daily-brief");

        // 4. Switch to Tab 3 (Tasks): WorkItems + 6 conversational templates prefill chat prompt on pick.
        vm.SelectWorkspaceTasksTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsTasksWorkspaceTab);
        Assert.True(vm.ShowTasksMoreAction);
        Assert.Equal(6, vm.TaskTemplates.Count);
        vm.TaskTemplates[0].PickCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsChatWorkspaceTab);
        Assert.True(Phone.Until(() => !string.IsNullOrWhiteSpace(homePage.EmbeddedConversation?.Vm.PromptText)));

        // 5. Switch to Tab 4 (Space): Files | Media filtering + Top-Right "..." -> System Files drill-down + Back.
        vm.SelectWorkspaceSpaceTabCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.HasSpaceDocuments && vm.HasSpaceMedia));
        Assert.DoesNotContain(vm.SpaceDocumentItems, f => f.Name == "AGENTS.md");
        Assert.Contains(vm.SpaceMediaItems, m => m.IsAudio && m.Name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));

        vm.ToggleSpaceOverflowCommand.Execute(null);
        Assert.True(vm.IsSpaceOverflowOpen);
        // Hardware back dismisses the floating Space overflow popover first.
        Assert.True(phone.Shell.HandleBackRequest());
        Assert.False(vm.IsSpaceOverflowOpen);

        vm.ToggleSpaceOverflowCommand.Execute(null);
        vm.OpenSystemFilesCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.IsSystemFilesOpen && vm.ShowSystemFilesTopBar && vm.HasSystemFileItems));
        Assert.Contains(vm.SystemFileItems, f => f.IsDirectory && f.Name == "memory");
        Assert.Contains(vm.SystemFileItems, f => !f.IsDirectory && f.Name == "AGENTS.md");

        // Toggle sort order and drill into memory/, then hardware back unwinds cleanly.
        vm.ToggleSystemFilesSortCommand.Execute(null);
        Assert.True(vm.SystemFilesSortDescending);
        var memoryFolder = vm.SystemFileItems.Single(f => f.IsDirectory && f.Name == "memory");
        memoryFolder.OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.SystemFilesTitle == "memory" && vm.SystemFileItems.Any(f => f.Name.EndsWith(".md", StringComparison.Ordinal))));

        Assert.True(phone.Shell.HandleBackRequest());
        Assert.True(Phone.Until(() => vm.IsSystemFilesOpen && vm.SystemFilesTitle != "memory"));
        Assert.True(phone.Shell.HandleBackRequest());
        Assert.False(vm.IsSystemFilesOpen);
    }

    [Fact]
    public async Task FiveIcon_BotControlCenter_PersonaMemoryEditor_InboxSettings_AndShareCard_Work()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var homeVm = homePage.Vm;
        Assert.True(Phone.Until(() => homeVm.HasActiveBot && homeVm.HasActiveSession));

        // Tap centered Bot avatar to enter 5-Icon Bot Control Center (defaulting to Environment & Engine).
        homeVm.OpenBotSettingsCommand.Execute(null);
        Phone.Settle();
        var detailPage = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(detailPage.Model());

        Assert.True(vm.IsEnvironmentControlTab);
        Assert.NotNull(phone.Screen.Find("ControlCenterSegBar"));
        Assert.NotNull(phone.Screen.Find("EnvironmentPreviewCard"));
        Assert.NotNull(phone.Screen.Find("DefaultAgentRow"));

        // Icon 0 (☰ Activity): collapsible scheduled automations + date-grouped timeline.
        vm.SelectActivityControlTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsActivityControlTab);
        Assert.False(vm.IsScheduledExpanded);
        vm.ToggleScheduledExpandedCommand.Execute(null);
        Assert.True(vm.IsScheduledExpanded);
        Assert.True(vm.HasActivityGroups);

        // Icon 1 (🛡️ Security): permission mode + notification switches.
        vm.SelectSecurityControlTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsSecurityControlTab);
        vm.NotifyTaskCompleted = false;
        Phone.Settle(20);
        Assert.False(vm.Bot.NotifyTaskCompleted);

        // Icon 3 (👆 Identity): Persona (SOUL.md) & Memory (MEMORY.md) dual gradient cards + live save.
        vm.SelectIdentityControlTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsIdentityControlTab);
        Assert.NotNull(phone.Screen.Find("PersonaGradientCard"));
        Assert.NotNull(phone.Screen.Find("MemoryGradientCard"));

        await vm.OpenSoulEditorCommand.ExecuteAsync(null);
        Assert.True(vm.IsDocEditorOpen);
        Assert.Equal("SOUL.md", vm.DocEditorFileName);
        Assert.False(vm.IsEditingMemoryDoc);
        vm.DocEditorContent = "# Octopus\n\n全新的移动端专属智能体人设。";
        await vm.SaveDocEditorCommand.ExecuteAsync(null);
        Assert.False(vm.IsDocEditorOpen);
        Assert.Equal("全新的移动端专属智能体人设。", vm.Bot.SoulSummary);

        await vm.OpenMemoryEditorCommand.ExecuteAsync(null);
        Assert.True(vm.IsDocEditorOpen);
        Assert.Equal("MEMORY.md", vm.DocEditorFileName);
        Assert.True(vm.IsEditingMemoryDoc);
        vm.DocEditorContent = "# Memory\n\n- 记住新的布局偏好。";
        await vm.SaveDocEditorCommand.ExecuteAsync(null);
        Assert.False(vm.IsDocEditorOpen);

        // Icon 4 (✉️ Inbox): switch between Inbox & Connectors + WhoCanAsk access sheet.
        vm.SelectInboxControlTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsInboxControlTab);
        Assert.True(vm.IsInboxMessagesView);
        vm.SelectInboxConnectorsViewCommand.Execute(null);
        Assert.True(vm.IsInboxConnectorsView);
        vm.OpenInboxSettingsCommand.Execute(null);
        Assert.True(vm.IsInboxSettingsOpen);
        vm.SelectedWhoCanAskIndex = 1;
        Phone.Settle(20);
        Assert.Equal("members", vm.Bot.WhoCanAsk);
        vm.IsInboxSettingsOpen = false;

        // Top-right ↗ Share Persona Card Modal: theme cycling & invite copy.
        string? copied = null;
        vm.CopyShareLinkRequested += text => copied = text;
        vm.OpenShareCardCommand.Execute(null);
        Assert.True(vm.IsShareCardOpen);
        Assert.Equal(0, vm.ShareCardThemeIndex);
        vm.CycleShareCardThemeCommand.Execute(null);
        Assert.Equal(1, vm.ShareCardThemeIndex);
        vm.CopyShareCardInviteCommand.Execute(null);
        Assert.NotNull(copied);
        Assert.Contains(vm.BotName, copied, StringComparison.Ordinal);
        vm.CloseShareCardCommand.Execute(null);
        Assert.False(vm.IsShareCardOpen);
    }

    private sealed class StubConversation : RemoteConversation
    {
        public StubConversation(RemoteSession session) : base(session)
        {
            Timeline.ApplySnapshot(new AcpSnapshotMessage
            {
                ItemId = session.Id,
                Sequence = 1,
                State = AcpStates.Ready,
                AgentName = "Claude Code",
                Composer = new AcpComposerMessage
                {
                    Model = "deepseek-v4.1-flash",
                    Models = [new() { Id = "deepseek-v4.1-flash", Label = "deepseek-v4.1-flash" }],
                    Mode = "default",
                    Modes =
                    [
                        new() { Id = "default", Label = "Ask" },
                        new() { Id = "acceptEdits", Label = "Auto Edit" },
                        new() { Id = "bypassPermissions", Label = "Full Access" },
                    ],
                },
            });
        }

        public string? LastModeSelected { get; private set; }

        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default)
        {
            if (kind == ConversationOptionKind.Mode) LastModeSelected = value;
            return Task.CompletedTask;
        }
    }

    private sealed class AutoCloudTestWorkspace : IRemoteWorkspace
    {
        private int _nextId = 1;
        private MobileCloudMachine? _machine;

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;
        public bool IsCloudEnabled { get; set; }
        public MobileCloudMachine? CloudMachine => _machine;
        public event Action? CloudChanged;

        public int ProvisionCount { get; private set; }
        public int WakeCount { get; private set; }
        public Task? WakeGate { get; set; }
        public int CreateBotCount { get; private set; }
        public string HostDefaultSurface { get; private set; } = "terminal";
        public string HostDefaultPermission { get; private set; } = "default";
        public StubConversation? LastConversation { get; private set; }
        public CreateRemoteBotRequest? LastCreateBotRequest { get; private set; }
        public CloudDefaultBotConfigInfo CloudDefaultBotConfig { get; set; } = CloudDefaultBotConfigInfo.Default;
        public string? FailNextProvisionMessage { get; set; }

        public RemoteHost SeedOnlineCloudWithTerminalOctopusBot()
        {
            _machine = new MobileCloudMachine(
                Id: "cm-1", Name: "Octopus Cloud", DeviceId: "cloud-dev-1", State: "running", Stage: "",
                Online: true, Throttled: false, CpuMilli: 2000, MemoryMb: 4096, DiskGb: 10, TrafficGb: 10,
                TotalTrafficBytes: 0, TrafficLimitBytes: 10_000_000_000, DiskPeakBytes: 0, DiskLimitBytes: 10_000_000_000, LastError: null);
            var host = new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Relay, isPaired: true)
            {
                IsCloud = true,
                CloudMachineId = "cm-1",
                CloudState = "running",
                Agents = [new AgentOption("claude", "Claude Code", "C", "#D97757", ["deepseek-v4.1-flash"], ["high"], SupportsAcp: true)],
            };
            var bot = new RemoteBot(host, "bot-existing", "Octopus", "/home/octo/.octopus/bots/octopus")
            {
                Slug = "octopus",
                AgentId = "claude",
                DefaultModelId = "deepseek-v4.1-flash",
                CanEditDefaultModel = true,
                HomeChatId = "chat-term-home",
            };
            bot.Chats.Add(new RemoteBotChat(bot, "chat-term-home", "home", "Home Chat")
            {
                AgentId = "claude",
                IsGui = false,
                IsOpen = true,
            });
            host.Bots.Add(bot);
            Hosts.Add(host);
            return host;
        }

        public bool SupportsHostSettings(RemoteHost host) => host.IsOnline;

        public Task<RemoteHostSettings> UpdateHostSettingsAsync(RemoteHost host, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(update.DefaultSurface))
            {
                HostDefaultSurface = update.DefaultSurface;
            }
            if (!string.IsNullOrWhiteSpace(update.DefaultPermission))
            {
                HostDefaultPermission = update.DefaultPermission;
            }
            return Task.FromResult(new RemoteHostSettings(
                "system", "comfortable", null, false, false, "auto", "stable", 13, 5000, null, [],
                true, true, true, update.DefaultAgentId ?? "claude", HostDefaultSurface, HostDefaultPermission,
                false, false, false, [], [], false, false, false, 7, 0, null, []));
        }

        public Task<RemoteBot> UpdateBotAsync(
            RemoteBot bot,
            bool? isPaused = null,
            bool? lookAroundEnabled = null,
            bool? tidyUpMemoryEnabled = null,
            string? agentId = null,
            string? name = null,
            CancellationToken cancellationToken = default,
            string? defaultModelId = null,
            string? permissionMode = null,
            string? backendRef = null)
        {
            if (!string.IsNullOrWhiteSpace(permissionMode)) bot.PermissionMode = permissionMode;
            if (!string.IsNullOrWhiteSpace(agentId)) bot.AgentId = agentId;
            if (defaultModelId is not null) bot.DefaultModelId = defaultModelId;
            return Task.FromResult(bot);
        }

        public Task<RemoteBotChat> CreateBotChatAsync(RemoteBot bot, CreateRemoteBotChatRequest request, CancellationToken cancellationToken = default)
        {
            var chat = new RemoteBotChat(bot, $"chat-{_nextId++}", "chat", request.Title ?? "Home Chat")
            {
                AgentId = request.AgentId ?? bot.AgentId,
                IsGui = string.Equals(HostDefaultSurface, "gui", StringComparison.OrdinalIgnoreCase),
                IsOpen = true,
            };
            bot.Chats.Add(chat);
            return Task.FromResult(chat);
        }

        public void SeedRunningCloudWithOfflineHost()
        {
            _machine = new MobileCloudMachine(
                Id: "cm-1", Name: "Octopus Cloud", DeviceId: "cloud-dev-1", State: "running", Stage: "",
                Online: false, Throttled: false, CpuMilli: 2000, MemoryMb: 4096, DiskGb: 10, TrafficGb: 10,
                TotalTrafficBytes: 0, TrafficLimitBytes: 10_000_000_000, DiskPeakBytes: 0, DiskLimitBytes: 10_000_000_000, LastError: null);
            Hosts.Add(new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Offline, isPaired: true)
            {
                IsCloud = true,
                CloudMachineId = "cm-1",
                CloudState = "running",
                Agents = [new AgentOption("claude", "Claude", "C", "#D97757", ["Sonnet 4.6"], ["high"], SupportsAcp: true)],
            });
        }

        public void BringCloudHostOnline()
        {
            var host = Hosts.First(h => h.IsCloud);
            host.Link = HostLink.Relay;
            if (_machine is not null) _machine = _machine with { Online = true };
            CloudChanged?.Invoke();
        }

        // Reconnecting returns the host unchanged: the relay link stays down until the test brings it online.
        public Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            Task.FromResult<RemoteHost?>(host);

        public void SeedHibernatedCloud()
        {
            _machine = new MobileCloudMachine(
                Id: "cm-1", Name: "Octopus Cloud", DeviceId: "cloud-dev-1", State: "hibernated", Stage: "",
                Online: false, Throttled: false, CpuMilli: 2000, MemoryMb: 4096, DiskGb: 10, TrafficGb: 10,
                TotalTrafficBytes: 0, TrafficLimitBytes: 10_000_000_000, DiskPeakBytes: 0, DiskLimitBytes: 10_000_000_000, LastError: null);
            Hosts.Add(new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Offline, isPaired: true)
            {
                IsCloud = true,
                CloudMachineId = "cm-1",
                CloudState = "hibernated",
                Agents = [new AgentOption("claude", "Claude", "C", "#D97757", ["Sonnet 4.6"], ["high"], SupportsAcp: true)],
            });
        }

        public int RefreshBotsCount { get; private set; }
        public Func<RemoteHost, bool>? OnRefreshBots { get; set; }
        public Task? RefreshGate { get; set; }

        public RemoteHost SeedOnlineCloudWithoutLoadedBots()
        {
            _machine = new MobileCloudMachine(
                Id: "cm-1", Name: "Octopus Cloud", DeviceId: "cloud-dev-1", State: "running", Stage: "",
                Online: true, Throttled: false, CpuMilli: 2000, MemoryMb: 4096, DiskGb: 10, TrafficGb: 10,
                TotalTrafficBytes: 0, TrafficLimitBytes: 10_000_000_000, DiskPeakBytes: 0, DiskLimitBytes: 10_000_000_000, LastError: null);
            var host = new RemoteHost("cloud-dev-1", "Octopus Cloud", HostLink.Relay, isPaired: true)
            {
                IsCloud = true,
                CloudMachineId = "cm-1",
                CloudState = "running",
                Agents = [new AgentOption("claude", "Claude", "C", "#D97757", ["Sonnet 4.6"], ["high"], SupportsAcp: true)],
            };
            Hosts.Add(host);
            return host;
        }

        public Task<bool> RefreshBotsAsync(RemoteHost host, CancellationToken cancellationToken = default)
        {
            RefreshBotsCount++;
            return Task.FromResult(OnRefreshBots?.Invoke(host) ?? true);
        }

        public bool SupportsBots(RemoteHost host) => host.IsPaired && host.IsOnline;

        public Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default)
        {
            ProvisionCount++;
            if (FailNextProvisionMessage is { } err)
            {
                FailNextProvisionMessage = null;
                throw new IOException(err);
            }
            _machine = new MobileCloudMachine(
                Id: "cm-1", Name: name ?? "Octopus Cloud", DeviceId: "cloud-dev-1", State: "running", Stage: "",
                Online: true, Throttled: false, CpuMilli: 2000, MemoryMb: 4096, DiskGb: 10, TrafficGb: 10,
                TotalTrafficBytes: 0, TrafficLimitBytes: 10_000_000_000, DiskPeakBytes: 0, DiskLimitBytes: 10_000_000_000, LastError: null);
            var host = new RemoteHost("cloud-dev-1", _machine.Name, HostLink.Relay, isPaired: true)
            {
                IsCloud = true,
                CloudMachineId = _machine.Id,
                CloudState = "running",
                Agents = [new AgentOption("claude", "Claude", "C", "#D97757", ["Sonnet 4.6"], ["high"], SupportsAcp: true)],
            };
            Hosts.Add(host);
            CloudChanged?.Invoke();
            return Task.FromResult<MobileCloudMachine?>(_machine);
        }

        public async Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default)
        {
            WakeCount++;
            if (WakeGate is not null) await WakeGate.WaitAsync(cancellationToken);
            var target = host ?? Hosts.FirstOrDefault(h => h.IsCloud);
            if (target is not null)
            {
                target.Link = HostLink.Relay;
                target.IsPaired = true;
                target.CloudState = "running";
                if (_machine is not null) _machine = _machine with { State = "running", Online = true };
                CloudChanged?.Invoke();
            }
            return target;
        }

        public Task<RemoteBot> CreateBotAsync(RemoteHost host, CreateRemoteBotRequest request, CancellationToken cancellationToken = default)
        {
            CreateBotCount++;
            LastCreateBotRequest = request;
            var id = $"bot-{_nextId++}";
            var bot = new RemoteBot(host, id, request.Name, $"/home/octo/.octopus/bots/{id}")
            {
                Slug = request.Name.ToLowerInvariant(),
                AgentId = request.AgentId ?? "claude",
                DefaultModelId = request.Model,
                Color = request.Color ?? RemoteBot.DefaultOctopusColor,
                SoulSummary = request.Soul,
                HomeChatId = $"chat-{id}-home",
            };
            bot.Chats.Add(new RemoteBotChat(bot, bot.HomeChatId, "home", "Home Chat")
            {
                AgentId = bot.AgentId,
                IsGui = !string.Equals(request.Surface, "terminal", StringComparison.OrdinalIgnoreCase),
                IsOpen = true,
            });
            host.Bots.Add(bot);
            return Task.FromResult(bot);
        }

        public Task<RemoteBotChat> OpenBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default)
        {
            chat.IsOpen = true;
            return Task.FromResult(chat);
        }

        public bool SupportsConversations(RemoteHost host) => host.IsOnline;

        public Task<RemoteConversation> OpenConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
        {
            var conv = new StubConversation(session);
            LastConversation = conv;
            return Task.FromResult<RemoteConversation>(conv);
        }

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) => Task.FromResult(AccessOutcome.WrongPassword);
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => RefreshGate ?? Task.CompletedTask;
    }

    [Fact]
    public void Mobile_agent_and_model_brand_logos_load_and_render_in_BotHome_settings()
    {
        using var phone = new Phone(useBotHomeRoot: true);
        var homePage = phone.Top<BotHomePage>();
        var vm = homePage.Vm;
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession));

        Assert.NotNull(AgentLogoStore.Instance.Get("claude"));
        Assert.NotNull(AgentLogoStore.Instance.Get("codex"));
        Assert.NotNull(AgentLogoStore.Instance.Get("agy"));
        Assert.NotNull(AgentLogoStore.Instance.Get("gemini"));
        Assert.Equal("deepseek", ModelIcons.KeyFor("deepseek-v4.1-flash"));

        vm.OpenBotSettingsCommand.Execute(null);
        Phone.Settle();
        var detailPage = phone.Top<BotDetailPage>();
        var detailVm = Assert.IsType<BotDetailViewModel>(detailPage.Model());
        Assert.NotNull(phone.Screen.Find("BotSettingsHeroCard"));
        Assert.True(phone.Screen.Find("SettingsOctopusLogo") is not null);
        var row = phone.Screen.Get("DefaultAgentRow");
        Assert.NotEmpty(phone.Screen.Components<AgentIcon>(row));

        // Changing inline permission mode updates the Bot's permission mode immediately.
        detailVm.SelectedPermissionIndex = 1;
        Assert.True(Phone.Until(() => vm.ActiveBot?.PermissionMode == "ask"));
    }
}
