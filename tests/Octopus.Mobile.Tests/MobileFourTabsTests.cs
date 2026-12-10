using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Shell;
using TKCode.Arc;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for the 4-Tab Mobile Phase 1 redesign (octopus-mobile-inbox-tab-spec.md):
/// extracted tab views (Activity / Bots / Devices / Me), MainTabsPage 4-tab shell,
/// risk heuristic, state matrix, and deep-link landing.
/// </summary>
public sealed class MobileFourTabsTests
{
    [AvaloniaFact]
    public void MobileShell_defaults_to_MainTabsPage_on_Activity_tab_with_four_labeled_tabs()
    {
        var workspace = new DemoWorkspace();
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account);
        var window = new Window { Width = MobileApp.PreviewWidth, Height = MobileApp.PreviewHeight, Content = shell };
        try
        {
            window.Show();
            Phone.Pump();

            var mainTabs = Assert.IsType<MainTabsPage>(shell.Top);
            var vm = mainTabs.ViewModel;
            Assert.Equal(HostsViewModel.TabActivity, vm.SelectedTab);
            Assert.True(vm.IsActivityTab);

            var tabBar = mainTabs.FindControl<GlassTabBar>("MainTabbar");
            Assert.NotNull(tabBar);
            Assert.True(tabBar!.ShowLabels);
            Assert.NotNull(mainTabs.FindControl<GlassTab>("ActivityTab")!.Content);
            Assert.NotNull(mainTabs.FindControl<GlassTab>("BotsTab")!.Content);
            Assert.NotNull(mainTabs.FindControl<GlassTab>("HostsTab")!.Content);
            Assert.NotNull(mainTabs.FindControl<GlassTab>("AccountTab")!.Content);

            // Activity badge combines attention sessions + Bot NeedsYou work items.
            Assert.True(vm.ActivityTabBadgeCount >= vm.AttentionSessions.Count);
            Assert.False(string.IsNullOrEmpty(vm.ActivityTabBadge));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainTabsPage_switches_tabs_routes_shell_shortcuts_and_handles_bot_import_deep_link()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var mainTabs = phone.Top<MainTabsPage>();
        var vm = mainTabs.ViewModel;

        // Switching tabs updates active container visibility cleanly.
        Assert.True(mainTabs.FindControl<Control>("ActivityTabScroll")!.IsVisible);
        Assert.False(mainTabs.FindControl<Control>("BotsTabScroll")!.IsVisible);

        phone.Shell.ShowDevices();
        Phone.Pump();
        Assert.Same(mainTabs, phone.Shell.Top);
        Assert.Equal(HostsViewModel.TabHosts, vm.SelectedTab);
        Assert.True(mainTabs.FindControl<Control>("DevicesTabScroll")!.IsVisible);

        phone.Shell.ShowAccount();
        Phone.Pump();
        Assert.Same(mainTabs, phone.Shell.Top);
        Assert.Equal(HostsViewModel.TabAccount, vm.SelectedTab);
        Assert.True(mainTabs.FindControl<Control>("AccountTabScroll")!.IsVisible);

        // Deep-link octopus://bot/import lands on Bots tab and lazily mounts ImportBotSheet.
        phone.Shell.HandleDeepLink(new Uri("octopus://bot/import?data=four-tabs-demo"));
        Phone.Pump();
        Assert.Same(mainTabs, phone.Shell.Top);
        Assert.Equal(HostsViewModel.TabBots, vm.SelectedTab);
        Assert.True(vm.Bots.IsImportOpen);
        Assert.Equal("octopus://bot/import?data=four-tabs-demo", vm.Bots.ImportLink);
        Assert.True(phone.Shell.HasOpenOverlay());

        // Back gesture dismisses the sheet without leaving MainTabsPage.
        Assert.True(phone.Shell.HandleBackRequest());
        Phone.Pump();
        Assert.False(vm.Bots.IsImportOpen);
        Assert.Same(mainTabs, phone.Shell.Top);
    }

    [AvaloniaFact]
    public void MainTabsPage_allows_switching_all_four_tabs_when_zero_hosts_exist()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        phone.Workspace.Hosts.Clear();
        Phone.Pump();

        var mainTabs = phone.Top<MainTabsPage>();
        var vm = mainTabs.ViewModel;
        Assert.True(vm.IsEmpty);

        for (var tab = 0; tab < 4; tab++)
        {
            vm.SelectedTab = tab;
            Phone.Pump();
            Assert.Equal(tab, vm.SelectedTab);
            Assert.Same(mainTabs, phone.Shell.Top);
        }
        Assert.IsType<AccountTabView>(mainTabs.FindControl<AccountTabView>("MainAccountView"));
    }

    [AvaloniaFact]
    public void BotsTabView_renders_cross_host_bots_and_keeps_pending_items_read_only()
    {
        using var phone = new Phone();
        var hostsVm = (HostsViewModel)phone.Top<HostsPage>().DataContext!;
        var view = new BotsTabView { DataContext = hostsVm.Bots };
        var window = new Window { Width = MobileApp.PreviewWidth, Height = MobileApp.PreviewHeight, Content = view };
        try
        {
            window.Show();
            Phone.Pump();

            Assert.NotNull(view.FindControl<Control>("BotsTabContent"));
            Assert.NotNull(view.FindControl<Control>("BotGroupsSection"));
            Assert.NotNull(view.FindControl<Control>("BotAccordionList"));
            Assert.True(hostsVm.Bots.HasBots);

            // Actionable approvals live exclusively in Activity; BotsTabView keeps pending items read-only.
            var optionButtons = view.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Where(b => b.Classes.Contains("botOptionBtn"))
                .ToList();
            Assert.Empty(optionButtons);
        }
        finally
        {
            window.Close();
        }
    }
}
