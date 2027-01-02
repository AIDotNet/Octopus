using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class SplitNavigationTests
{
    private const string History = "view:octopus.agent-usage/octopus.agent-usage.history";

    [Theory]
    [InlineData(1360)]
    [InlineData(800)]
    public void Conversation_keeps_expanded_commands_and_replies_in_the_same_column(int width)
    {
        using var shell = new Workbench(preset: WorkbenchLayoutPresets.Split, width: width);
        shell.Runtime.ThemeService.SetTheme("dark");
        var view = Assert.IsType<AwAgentGuiTabView>(shell.Runtime.ActiveProjectDock?.ActivePane?.Content);
        var messages = view.State.Messages;
        messages.Add(new AwTimelineMessageItem
        {
            Id = "request",
            Kind = AwTimelineItemKind.User,
            Text = "Check the navigation tests and show the command for running them again.",
        });
        var reply = new AwTimelineMessageItem
        {
            Id = "reply",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "**Navigation tests passed.** Both layouts keep the active tab visible.\n\n```sh\nnpm test -- navigation\n```",
        };
        reply.ToolCalls.Add(new AwToolCallStep
        {
            Id = "test",
            Kind = "execute",
            Title = "Shell",
            Status = "done",
            CommandPreview = "npm test -- packages/workbench/navigation/tests/active-tab-visibility-in-split-workspaces.spec.ts",
            TerminalOutput = "PASS  navigation\n2 tests passed",
        });
        reply.IsWorkGroupExpanded = true;
        messages.Add(reply);
        shell.Pump(30);
        shell.Click(shell.Need("timeline-tool-step-header"));
        shell.Shot($"conversation-{width}");
        var column = shell.Need("timeline-assistant-message").GetBoundingClientRect();
        foreach (var slot in new[] { "timeline-user-message", "timeline-tool-command", "timeline-tool-stdout" })
        {
            var rect = shell.Need(slot).GetBoundingClientRect();
            Assert.True(rect.Width > 0 && rect.Left >= column.Left - 1 && rect.Right <= column.Right + 1, $"{slot}: {rect} in {column}");
        }
    }

    [Fact]
    public void A_fresh_desktop_shows_one_set_of_features_a_project_tree_and_an_accessible_device_switcher()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        Assert.Equal(WorkbenchLayoutPresets.Split, shell.Runtime.LayoutState.ActivePreset);
        Assert.Equal(["projects", "fleet", "bots", "marketplace"], Order(shell));
        Assert.Null(shell.Find("octopus-rail"));
        Assert.Null(shell.Find("inset-bots"));
        Assert.Null(shell.Find("inset-marketplace"));
        Assert.Null(shell.Find("inset-fleet"));
        Assert.Null(shell.Find("inset-device-card"));
        Assert.Equal("page", Button(shell, "projects").GetAttribute("aria-current"));

        var rail = shell.Need("navigation-rail").GetBoundingClientRect();
        var list = shell.Need("octopus-inset-sidebar").GetBoundingClientRect();
        var main = shell.Need("octopus-main-card").GetBoundingClientRect();
        Assert.Equal(44, rail.Width, 1);
        Assert.Equal(268, list.Width, 1);
        Assert.Equal(30, rail.Top, 1);
        Assert.Equal(rail.Top, list.Top, 1);
        Assert.True(list.Left >= rail.Right && main.Left >= list.Right);
        var projectButton = Button(shell, "projects").GetBoundingClientRect();
        var heading = shell.Need("inset-title-row");
        var title = heading.GetBoundingClientRect();
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.InsetSidebarProjects), heading.GetAttribute("aria-label"));
        Assert.Equal(41, projectButton.Top, 1);
        Assert.InRange(Math.Abs((title.Top + title.Height / 2) - (projectButton.Top + projectButton.Height / 2)), 0, 3);
        var lastPage = Button(shell, "marketplace").GetBoundingClientRect();
        Assert.True(shell.Need("navigation-more").GetBoundingClientRect().Top >= lastPage.Bottom + 14);
        shell.Runtime.SidebarState.SetDevices(
        [
            new("local", "Studio Mac", "", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, ProjectCount: 3),
            new("builder", "Build Server", "", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady, WaitingCount: 2),
        ], "local");
        shell.Pump();
        var avatar = shell.Need("navigation-device");
        var avatarBox = avatar.GetBoundingClientRect();
        Assert.InRange(rail.Bottom - avatarBox.Bottom, 0, 20);
        Assert.Contains("Studio Mac", avatar.GetAttribute("aria-label"), StringComparison.Ordinal);
        Assert.Contains("2", avatar.TextContent, StringComparison.Ordinal);
        shell.Shot("split");

        shell.Click(avatar);
        var devices = shell.Need("device-switcher");
        Assert.Contains("Studio Mac", devices.TextContent, StringComparison.Ordinal);
        Assert.Contains("Build Server", devices.TextContent, StringComparison.Ordinal);
        var popover = shell.Need("octopus-device-popover").GetBoundingClientRect();
        Assert.True(popover.Left >= rail.Right && popover.Top >= 0 && popover.Bottom <= shell.Size.Height);
        shell.Shot("split-devices");
        shell.Key(PhysicalKey.Escape);
        Assert.Null(shell.Find("device-switcher"));

        var divider = shell.Need("octopus-left-splitter");
        var box = divider.GetBoundingClientRect();
        shell.Drag(divider, new Point(box.Left - 100, box.Top + (box.Height / 2)));
        Assert.Equal(200, shell.Need("octopus-inset-sidebar").GetBoundingClientRect().Width, 1);
        Assert.Equal(44, shell.Need("inset-status-filter").GetBoundingClientRect().Height, 1);
        shell.Shot("split-narrow");
    }

    [Fact]
    public void Split_navigation_opens_launcher_and_model_picker_from_the_workbench()
    {
        using var shell = new Workbench(preset: WorkbenchLayoutPresets.Split);
        shell.Runtime.ThemeService.SetTheme("dark");
        shell.Pump(30);
        Assert.NotEmpty(shell.FindAll("project-folder"));
        // Inactive project docks can stay mounted with zero-sized controls.
        var add = Assert.Single(shell.FindAll("strip-add-button"), static e => e.GetBoundingClientRect() is { Width: > 0, Height: > 0 });
        shell.Click(add);
        Assert.True(shell.Runtime.IsLauncherOpen);
        Assert.NotNull(shell.Find("launcher-first-level"));
        shell.Shot("split-launcher");
        shell.Key(PhysicalKey.Escape);
        shell.Pump(20);
        Assert.Null(shell.Find("launcher-first-level"));
        shell.Click(Assert.Single(shell.FindAll("composer-engine-capsule"), static e => e.GetBoundingClientRect() is { Width: > 0, Height: > 0 }));
        Assert.NotNull(shell.Find("engine-picker-search-input"));
        shell.Shot("split-models");
    }

    [Fact]
    public void Split_navigation_keeps_tab_search_local_to_each_group_without_showing_unneeded_scroll_buttons()
    {
        using var shell = new Workbench(preset: WorkbenchLayoutPresets.Split);
        shell.Runtime.ThemeService.SetTheme("dark");
        shell.Pump(30);
        shell.Shot("split-dark");
        var picker = shell.Need(null, "data-action", "dock-group-tabs-picker");
        Assert.Equal("2", picker.GetAttribute("data-tab-count"));
        Assert.Null(shell.Find(null, "data-action", "dock-scroll-tabs-left"));
        shell.Click(picker);
        Assert.Equal(2, shell.FindAll("dock-tabs-popover-item").Count);
        shell.Key(PhysicalKey.Escape);

        var dock = shell.Runtime.ActiveProjectDock;
        Assert.NotNull(dock);
        Assert.True(dock.SplitRight());
        shell.Pump(20);
        var pickers = shell.FindAll(null, "data-action", "dock-group-tabs-picker");
        Assert.Equal(2, pickers.Count);
        Assert.Null(shell.Find(null, "data-action", "dock-scroll-tabs-left"));
        foreach (var button in pickers)
        {
            Assert.Equal("1", button.GetAttribute("data-tab-count"));
            shell.Click(button);
            Assert.Single(shell.FindAll("dock-tabs-popover-item"));
            shell.Key(PhysicalKey.Escape);
        }
        shell.Shot("split-two-groups");
    }

    [Fact]
    public void Maximizing_a_group_preserves_the_split_and_restores_when_another_group_activates()
    {
        using var shell = new Workbench(preset: WorkbenchLayoutPresets.Split);
        var dock = shell.Runtime.ActiveProjectDock;
        Assert.NotNull(dock);
        Assert.Null(shell.Find(null, "data-action", "dock-group-zoom"));
        Assert.True(dock.SplitRight());
        shell.Runtime.ThemeService.SetTheme("dark");
        shell.Pump(30);
        var root = dock.Workspace.Root;
        var other = dock.ActivePane;
        Assert.NotNull(other);
        var divider = shell.Need("octopus-dock-splitter").BoundingRect;
        shell.Drag(shell.Need("octopus-dock-splitter"), new Point(divider.Left - 70, divider.Top + divider.Height / 2));
        var before = shell.Need("octopus-dock-splitter").BoundingRect;
        Assert.InRange(Math.Abs(before.Left + before.Width / 2 - (divider.Left - 70)), 0, 1);
        var buttons = shell.FindAll(null, "data-action", "dock-group-zoom");
        Assert.Equal(2, buttons.Count);
        shell.Click(buttons[0]);
        Assert.Same(root, dock.Workspace.Root);
        Assert.NotSame(other, dock.ActivePane);
        Assert.Equal("true", shell.Need(null, "data-action", "dock-group-zoom").GetAttribute("aria-pressed"));
        var zoom = shell.Need("octopus-dock-group").GetBoundingClientRect();
        var layout = shell.Need("octopus-dock-layout").GetBoundingClientRect();
        Assert.Equal(layout.Width, zoom.Width, 1);
        Assert.Equal(2, shell.FindAll("dock-tab").Count);
        shell.Shot("split-maximized");
        shell.Key(PhysicalKey.Escape);
        Assert.Equal(before, shell.Need("octopus-dock-splitter").BoundingRect);
        shell.Click(shell.Need(null, "data-action", "dock-group-zoom"));
        Assert.True(dock.ActivatePane(other));
        shell.Pump(12);
        Assert.Equal(before, shell.Need("octopus-dock-splitter").BoundingRect);
        Assert.Same(other, dock.ActivePane);
        shell.Shot("split-restored");
        shell.Click(shell.Need("octopus-dock-splitter"));
        shell.Click(shell.Need("octopus-dock-splitter"));
        Assert.Equal(divider, shell.Need("octopus-dock-splitter").BoundingRect);
    }

    [Fact]
    public void Nested_group_zoom_fills_both_axes_and_returns_the_window_controls_to_their_corners()
    {
        using var shell = new Workbench(preset: WorkbenchLayoutPresets.Split);
        var dock = shell.Runtime.ActiveProjectDock;
        Assert.NotNull(dock);
        Assert.True(dock.SplitRight());
        Assert.NotNull(shell.Runtime.OpenAgentTab("codex", title: "Review the diff"));
        Assert.True(dock.SplitDown());
        shell.Pump(20);
        var groups = shell.FindAll("octopus-dock-group");
        Assert.Equal(3, groups.Count);
        var before = groups.Select(group => group.BoundingRect).ToArray();
        var buttons = shell.FindAll(null, "data-action", "dock-group-zoom");
        shell.Click(buttons[2]);
        var layout = shell.Need("octopus-dock-layout").BoundingRect;
        Assert.Equal(layout, shell.FindAll("octopus-dock-group")[2].BoundingRect);
        Assert.Single(shell.FindAll(null, "data-action", "open-quick-jump"));
        var restore = Assert.Single(shell.FindAll(null, "data-action", "dock-group-zoom"), b => b.GetAttribute("aria-pressed") == "true");
        shell.Click(restore);
        Assert.Equal(before, shell.FindAll("octopus-dock-group").Select(group => group.BoundingRect).ToArray());
        Assert.Single(shell.FindAll(null, "data-action", "open-quick-jump"));
    }

    [Fact]
    public void Switching_pages_and_collapsing_the_tree_keeps_the_same_project_dock_and_editor()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var dock = shell.Runtime.ActiveProjectDock;
        var pane = dock?.ActivePane;
        Assert.NotNull(pane);
        var sidebar = shell.Runtime.SidebarState;
        sidebar.SetFilterQuery("flaky");
        shell.Pump();

        shell.Click(shell.Need(null, "data-status-filter", nameof(SessionStatusFilter.Working)));
        Assert.Equal(SessionStatusFilter.Working, sidebar.StatusFilter);
        var projects = Button(shell, "projects").GetBoundingClientRect();
        var rail = shell.Need("navigation-rail").GetBoundingClientRect();
        shell.Shot("split-expanded");
        shell.Click(Button(shell, "projects"));
        Assert.Null(shell.Find("octopus-primary-sidebar"));
        Assert.Equal(rail, shell.Need("navigation-rail").GetBoundingClientRect());
        Assert.Equal(projects, Button(shell, "projects").GetBoundingClientRect());
        AssertMacCaption(shell, "toggle-sidebar");
        shell.Shot("split-collapsed");
        shell.Click(Button(shell, "projects"));
        Assert.Equal(projects, Button(shell, "projects").GetBoundingClientRect());
        Assert.Equal(SessionStatusFilter.Working, sidebar.StatusFilter);
        var selected = shell.Need(null, "data-status-filter", nameof(SessionStatusFilter.Working));
        Assert.Equal(selected.GetBoundingClientRect(), shell.Need("status-filter-indicator").GetBoundingClientRect());
        shell.Click(Button(shell, "projects"));
        shell.Click(Button(shell, "fleet"));
        Assert.True(shell.Runtime.IsFleetMode);
        Assert.Null(shell.Find("octopus-primary-sidebar"));
        var device = shell.Need("fleet-card", "data-device", "local");
        shell.Click(device.Children.First(static e => e.GetAttribute("class") == "fl-card-head"));
        Assert.NotNull(shell.Find("fleet-device-tab"));
        Assert.Equal("local", shell.Runtime.FleetState?.AnchorKey);
        shell.Click(Button(shell, "bots"));
        Assert.True(sidebar.IsBotMode);
        Assert.False(shell.Runtime.IsFleetMode);
        Assert.NotNull(shell.Find("bot-panel-view"));
        shell.Click(Button(shell, "marketplace"));
        Assert.True(shell.Runtime.IsPluginMarketplaceMode);
        Assert.False(sidebar.IsBotMode);
        Assert.NotNull(shell.Find("plugin-marketplace-sidebar"));
        Assert.Null(shell.Find(null, "data-action", "inset-back-to-projects"));
        shell.Click(Button(shell, "projects"));
        Assert.False(shell.Runtime.IsPluginMarketplaceMode);
        Assert.Equal("flaky", sidebar.FilterQuery);
        Assert.Same(dock, shell.Runtime.ActiveProjectDock);
        Assert.Same(pane, shell.Runtime.ActiveProjectDock?.ActivePane);
        Assert.True(shell.Runtime.ActiveProjectDock?.IsProjectVisible);
    }

    [Theory]
    [InlineData(WindowCaptionStyle.MacOS, false)]
    [InlineData(WindowCaptionStyle.MacOS, true)]
    [InlineData(WindowCaptionStyle.Windows, false)]
    public void Fleet_uses_the_space_next_to_the_rail_without_changing_the_project_sidebar(WindowCaptionStyle captions, bool collapsed)
    {
        using var shell = new Workbench(captions, preset: null);
        if (collapsed) shell.Click(Button(shell, "projects"));
        var card = shell.Need("octopus-main-card").GetBoundingClientRect();
        var rail = shell.Need("navigation-rail").GetBoundingClientRect();
        var avatar = shell.Need("navigation-device").GetBoundingClientRect();
        var inspector = shell.Runtime.LayoutState.ShowSecondarySidebar;
        var mod = Shortcuts.UseMacConventions ? KeyModifiers.Meta : KeyModifiers.Control;

        shell.Click(Button(shell, "fleet"));
        Assert.Equal("page", Button(shell, "fleet").GetAttribute("aria-current"));
        Assert.Null(shell.Find("navigation-fleet-sidebar"));
        Assert.Null(shell.Find("octopus-primary-sidebar"));
        Assert.Null(shell.Find("octopus-left-splitter"));
        Assert.Null(shell.Find(null, "data-action", "toggle-sidebar"));
        Assert.Equal(rail, shell.Need("navigation-rail").GetBoundingClientRect());
        Assert.Equal(avatar, shell.Need("navigation-device").GetBoundingClientRect());
        Assert.Equal(rail.Right, shell.Need("octopus-main-card").GetBoundingClientRect().Left, 1);
        var page = shell.Need("fleet-workbench").GetBoundingClientRect();
        Assert.InRange(page.Left - rail.Right, 0, 1);
        Assert.InRange(shell.Size.Width - page.Right, 0, 9);
        if (captions == WindowCaptionStyle.MacOS)
        {
            var inset = shell.Need("octopus-traffic-inset").GetBoundingClientRect();
            Assert.True(inset.Right >= AwWindowChromeController.MacTrafficLightMinimumInset);
            Assert.Equal(rail.Right, page.Left, 1);
            if (!collapsed)
            {
                shell.Runtime.ThemeService.SetTheme("dark");
                shell.Pump(30);
                shell.Shot("split-fleet");
            }
        }

        shell.Click(shell.Need("navigation-device"));
        Assert.NotNull(shell.Find("device-switcher"));
        shell.Key(PhysicalKey.Escape);
        shell.Key(PhysicalKey.KeyB, mod);
        shell.Key(PhysicalKey.KeyB, mod | KeyModifiers.Shift);
        Assert.True(shell.Runtime.IsFleetMode);
        Assert.Null(shell.Find("octopus-primary-sidebar"));
        Assert.Equal(collapsed, shell.Runtime.SidebarState.IsSidebarCollapsed);
        Assert.Equal(inspector, shell.Runtime.LayoutState.ShowSecondarySidebar);

        shell.Click(shell.Need(null, "data-action", "fleet-close"));
        Assert.False(shell.Runtime.IsFleetMode);
        Assert.Equal(card, shell.Need("octopus-main-card").GetBoundingClientRect());
        shell.Click(Button(shell, "fleet"));
        shell.Click(Button(shell, "projects"));
        Assert.Equal(card, shell.Need("octopus-main-card").GetBoundingClientRect());
        Assert.True(shell.Runtime.ActiveProjectDock?.IsProjectVisible);
    }

    [Fact]
    public void More_can_pin_several_features_and_toggle_layout_without_losing_the_order()
    {
        using var shell = new Workbench(preset: null);
        shell.Click(shell.Need("navigation-more"));
        Assert.NotNull(shell.Find("navigation-picker"));
        Assert.Equal("page", Button(shell, "projects").GetAttribute("aria-current"));
        Assert.Null(shell.Need("navigation-more").GetAttribute("aria-current"));
        Assert.Null(shell.Find(null, "data-nav-pin", "projects"));
        Assert.Equal(["calendar", History], shell.FindAll(null, "data-nav-feature").Select(e => e.GetAttribute("data-nav-feature")));
        Assert.InRange(shell.Need("navigation-picker").GetBoundingClientRect().Height, 180, 230);
        var target = Pin(shell, "calendar").GetBoundingClientRect();
        shell.Click(Pin(shell, History));
        Assert.Equal("true", Pin(shell, History).GetAttribute("aria-pressed"));
        Assert.Equal(target, Pin(shell, "calendar").GetBoundingClientRect());
        shell.Click(Pin(shell, "calendar"));
        Assert.Equal(["projects", "fleet", "bots", "marketplace", History, "calendar"], Order(shell));
        shell.Shot("split-picker");
        shell.Click(Pin(shell, "calendar"));
        Assert.Equal("false", Pin(shell, "calendar").GetAttribute("aria-pressed"));
        shell.Click(Pin(shell, "calendar"));
        Assert.Equal("true", Pin(shell, "calendar").GetAttribute("aria-pressed"));
        shell.Click(shell.Need("navigation-single"));
        shell.Pump(20);
        Assert.Null(shell.Find("navigation-rail"));
        Assert.NotNull(shell.Find("inset-bots"));
        Assert.NotNull(shell.Find("inset-device-card"));

        shell.RightClick(shell.Need("inset-settings"));
        var label = AppLangResources.Get(AppLangResourceKind.NavigationSplit);
        shell.Click(Assert.Single(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(label, StringComparison.Ordinal)));
        Assert.Equal(["projects", "fleet", "bots", "marketplace", History, "calendar"], Order(shell));
        shell.Click(Button(shell, "calendar"));
        Assert.False(shell.Runtime.IsSettingsOpen);
        Assert.NotNull(shell.Find("bot-calendar-view"));
        shell.Click(Button(shell, "projects"));
        Assert.Equal(["projects", "fleet", "bots", "marketplace", History, "calendar"], Order(shell));
        shell.Click(shell.Need("navigation-more"));
        shell.Click(shell.Need("navigation-reset"));
        shell.Click(shell.Need("navigation-reset-confirm"));
        Assert.Equal(["projects", "fleet", "bots", "marketplace"], Order(shell));
        shell.Runtime.ThemeService.SetTheme("dark");
        shell.Pump(30);
        shell.Shot("split-picker-dark");
        shell.Key(PhysicalKey.Escape);
        Assert.Null(shell.Find("navigation-picker"));
    }

    [Fact]
    public void Dragging_reorders_required_items_and_pins_features_from_the_picker_without_opening_them()
    {
        using var shell = new Workbench(preset: null);
        var first = Button(shell, "projects").GetBoundingClientRect();
        var target = new Point(first.Left + 15, first.Top + 2);
        shell.Drag(Button(shell, "bots"), target);
        Assert.Equal(["bots", "projects", "fleet", "marketplace"], Order(shell));
        Assert.False(shell.Runtime.SidebarState.IsBotMode);
        shell.Drag(Button(shell, "fleet"), target, cancel: true);
        Assert.Equal(["bots", "projects", "fleet", "marketplace"], Order(shell));
        Assert.False(shell.Runtime.IsFleetMode);
        shell.Drag(Button(shell, "marketplace"), new Point(300, 300));
        Assert.Equal(["bots", "projects", "fleet", "marketplace"], Order(shell));
        Assert.False(shell.Runtime.IsPluginMarketplaceMode);

        shell.Click(shell.Need("navigation-more"));
        shell.Drag(shell.Need(null, "data-nav-feature", "calendar"), new Point(target.X, 550));
        Assert.Equal(["bots", "projects", "fleet", "marketplace", "calendar"], Order(shell));
        shell.Drag(shell.Need(null, "data-nav-feature", "calendar"), target);
        Assert.Equal(["calendar", "bots", "projects", "fleet", "marketplace"], Order(shell));
        Assert.Null(shell.Runtime.NavigationPage);
        shell.Drag(Button(shell, "bots"), target);
        Assert.Equal(["bots", "calendar", "projects", "fleet", "marketplace"], Order(shell));
        Assert.NotNull(shell.Find("navigation-picker"));
        var restored = new LayoutCustomizerState(shell.Runtime.Settings);
        Assert.Equal(Order(shell), restored.Navigation.Items);
        var more = shell.Need("navigation-more").GetBoundingClientRect();
        shell.Drag(Button(shell, "calendar"), new Point(more.Left + 15, more.Top + 15));
        Assert.Equal(["bots", "projects", "fleet", "marketplace"], Order(shell));
        Assert.Equal("false", Pin(shell, "calendar").GetAttribute("aria-pressed"));
        shell.Click(Button(shell, "fleet"));
        Assert.True(shell.Runtime.IsFleetMode);
        Assert.Null(shell.Find("navigation-picker"));
    }

    [Fact]
    public void On_a_short_window_the_picker_exposes_overflow_and_keeps_the_avatar_reachable()
    {
        using var shell = new Workbench(height: 380, preset: null);
        shell.Click(shell.Need("navigation-more"));
        shell.Click(Pin(shell, "calendar"));
        shell.Click(Pin(shell, History));
        var picker = shell.Need("navigation-picker").GetBoundingClientRect();
        var more = shell.Need("navigation-more").GetBoundingClientRect();
        var settings = shell.Need("navigation-settings").GetBoundingClientRect();
        Assert.True(picker.Top >= 0 && picker.Bottom <= shell.Size.Height);
        Assert.True(more.Bottom <= settings.Top);
        Assert.True(shell.Need("navigation-device").GetBoundingClientRect().Bottom <= shell.Size.Height);
        Assert.Null(shell.Find(null, "data-nav-item", History));
        Assert.NotNull(shell.Find(null, "data-nav-feature", History));
        shell.Key(PhysicalKey.Escape);
        shell.Click(shell.Need("navigation-more"));
        Assert.Equal("true", Pin(shell, History).GetAttribute("aria-pressed"));
        shell.Shot("split-short");
        shell.Click(Feature(shell, History));
        Assert.Equal(History, shell.Need("navigation-page").GetAttribute("data-page-id"));
        Assert.Equal("page", shell.Need("navigation-more").GetAttribute("aria-current"));
    }

    [Fact]
    public void Searching_offers_only_pages_and_escape_dismisses_only_the_picker()
    {
        using var shell = new Workbench(preset: null);
        shell.Click(shell.Need("navigation-more"));
        shell.Type("sSh");
        Assert.Empty(shell.FindAll(null, "data-nav-feature"));
        shell.Key(PhysicalKey.Escape);
        Assert.Null(shell.Find("navigation-picker"));
        shell.Click(shell.Need("navigation-more"));
        shell.Type("CaLen");
        Assert.Equal("calendar", Assert.Single(shell.FindAll(null, "data-nav-feature")).GetAttribute("data-nav-feature"));
        shell.Key(PhysicalKey.Enter);
        Assert.Null(shell.Find("navigation-picker"));
        Assert.NotNull(shell.Find("bot-calendar-view"));
        Assert.Equal("page", shell.Need("navigation-more").GetAttribute("aria-current"));
        Assert.Equal("false", Button(shell, "projects").GetAttribute("aria-current"));
        shell.Click(shell.Need("navigation-more"));
        Assert.Equal("page", Feature(shell, "calendar").GetAttribute("aria-current"));
        shell.Type("bot");
        shell.Key(PhysicalKey.Enter);
        Assert.True(shell.Runtime.SidebarState.IsBotMode);
        Assert.Null(shell.Find("navigation-page"));
        Assert.Null(shell.Find("quick-jump-palette"));
    }

    [Fact]
    public void Independent_pages_do_not_open_settings_panels_or_project_tabs_and_back_restores_the_workspace()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var dock = shell.Runtime.ActiveProjectDock;
        var pane = dock?.ActivePane;
        Assert.NotNull(pane);
        var tabIds = shell.Main.Items.Select(static i => i.Id).ToList();
        var panel = shell.Runtime.ExplorerState.ActiveTab;
        var showInspector = shell.Runtime.LayoutState.ShowSecondarySidebar;

        shell.Click(shell.Need("navigation-more"));
        shell.Click(Pin(shell, "calendar"));
        shell.Click(Pin(shell, History));
        shell.Key(PhysicalKey.Escape);
        shell.Shot("split-custom");
        shell.Click(Button(shell, "fleet"));
        shell.Click(Button(shell, "calendar"));
        Assert.False(shell.Runtime.IsFleetMode);
        AssertStandalonePage("calendar");
        Assert.NotNull(shell.Find("bot-calendar-view"));
        shell.Shot("split-calendar");

        shell.Click(Button(shell, "marketplace"));
        Assert.True(shell.Runtime.IsPluginMarketplaceMode);
        shell.Click(Button(shell, History));
        Assert.False(shell.Runtime.IsPluginMarketplaceMode);
        AssertStandalonePage(History);
        Assert.Equal("octopus.agent-usage.history", shell.Need("plugin-panel-host").GetAttribute("data-panel-id"));
        shell.WaitUntil(() => shell.Runtime.NavigationPage is { Surface: not null } or { Error: not null }, "The usage page did not load.");
        Assert.Null(shell.Runtime.NavigationPage?.Error);
        Assert.NotNull(shell.Runtime.NavigationPage?.Surface?.Tree);
        shell.Pump(10);
        shell.Shot("split-history");
        shell.Click(Button(shell, "bots"));
        Assert.True(shell.Runtime.SidebarState.IsBotMode);
        shell.Click(Button(shell, "calendar"));
        Assert.False(shell.Runtime.SidebarState.IsBotMode);
        AssertStandalonePage("calendar");
        shell.Click(shell.Need(null, "data-action", "navigation-back"));
        Assert.Null(shell.Find("navigation-page"));
        Assert.NotNull(shell.Find("octopus-primary-sidebar"));
        Assert.True(dock?.IsProjectVisible);
        Assert.Same(dock, shell.Runtime.ActiveProjectDock);
        Assert.Same(pane, shell.Runtime.ActiveProjectDock?.ActivePane);
        Assert.Equal(tabIds, shell.Main.Items.Select(static i => i.Id));
        Assert.Equal(panel, shell.Runtime.ExplorerState.ActiveTab);
        Assert.Equal(showInspector, shell.Runtime.LayoutState.ShowSecondarySidebar);

        void AssertStandalonePage(string id)
        {
            Assert.Equal(id, shell.Need("navigation-page").GetAttribute("data-page-id"));
            Assert.Equal("page", Button(shell, id).GetAttribute("aria-current"));
            Assert.False(dock?.IsProjectVisible);
            Assert.False(shell.Runtime.IsSettingsOpen);
            Assert.Null(shell.Find("octopus-primary-sidebar"));
            Assert.Null(shell.Find("octopus-right-panel"));
            Assert.Null(shell.Find("quick-jump-palette"));
            AssertMacCaption(shell, "navigation-back");
            var rail = shell.Need("navigation-rail").GetBoundingClientRect();
            var page = shell.Need("navigation-page").GetBoundingClientRect();
            Assert.Equal(rail.Right, page.Left, 1);
            Assert.Equal(shell.Size.Width, page.Right, 1);
            Assert.Equal(tabIds, shell.Main.Items.Select(static i => i.Id));
        }
    }

    [Fact]
    public void Closing_an_unpinned_page_keeps_the_hidden_tab_and_the_collapsed_project_list()
    {
        using var shell = new Workbench(preset: null);
        var pane = shell.Runtime.ActiveProjectDock?.ActivePane;
        Assert.NotNull(pane);
        shell.Click(Button(shell, "projects"));
        shell.Click(shell.Need("navigation-more"));
        shell.Click(Feature(shell, "calendar"));
        Assert.NotNull(shell.Find("bot-calendar-view"));
        shell.Key(PhysicalKey.KeyW, Shortcuts.UseMacConventions ? KeyModifiers.Meta : KeyModifiers.Control);
        Assert.Null(shell.Find("navigation-page"));
        Assert.Null(shell.Find("octopus-primary-sidebar"));
        Assert.Same(pane, shell.Runtime.ActiveProjectDock?.ActivePane);

        shell.Click(shell.Need("navigation-more"));
        shell.Click(Feature(shell, "calendar"));
        shell.Click(shell.Need("navigation-more"));
        shell.Click(shell.Need("navigation-single"));
        Assert.Null(shell.Find("navigation-page"));
        Assert.NotNull(shell.Find("inset-bots"));
        Assert.True(shell.Runtime.ActiveProjectDock?.IsProjectVisible);
    }

    [Fact]
    public void Calendar_creation_handles_no_bot_and_chooses_a_target_when_there_are_several()
    {
        using var shell = new Workbench(preset: null);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        Assert.Empty(bridge.Bots);
        shell.Click(shell.Need("navigation-more"));
        shell.Click(Feature(shell, "calendar"));
        shell.Click(shell.Need("calendar-create"));
        Assert.NotNull(shell.Find("new-bot-dialog"));
        Assert.Null(shell.Find("bot-work-item-dialog"));
        var create = AppLangResources.Get(AppLangResourceKind.BotDialogCreate);
        var submit = shell.FindAll(null).First(e =>
            e.TextContent == create && Workbench.HasAncestorAttribute(e, "data-slot", "new-bot-dialog"));
        if (submit.GetScrollContainer() is { } scroll)
        {
            scroll.JumpTo(0, scroll.MaxOffset.Y);
            shell.Pump();
        }
        shell.Click(submit);
        Assert.Null(shell.Find("new-bot-dialog"));
        Assert.NotNull(shell.Find("bot-calendar-view"));
        var first = Assert.Single(bridge.Bots);
        shell.Click(shell.Need("calendar-create"));
        Assert.Equal(first.Id, shell.Need("bot-work-item-dialog").GetAttribute("data-bot-id"));
        shell.Key(PhysicalKey.Escape);
        var second = bridge.CreateBot(new NewBotRequest("Plan", "codex", "#0284C7", "blank", Soul: "", Activate: false));
        shell.Pump(12);
        shell.Click(shell.Need("calendar-create"));
        var choice = Assert.IsType<AwChoiceDialogRequest>(shell.Runtime.Dialogs.ActivePayload);
        Assert.Contains(choice.Choices, row => row.Id == first.Id);
        Assert.Contains(choice.Choices, row => row.Id == second.Id);
        shell.Runtime.Dialogs.Complete(second.Id);
        shell.WaitUntil(() => shell.Find("bot-work-item-dialog") is not null, "Expected the chosen Bot's task dialog.");
        Assert.Equal(second.Id, shell.Need("bot-work-item-dialog").GetAttribute("data-bot-id"));
        Assert.Equal("calendar", shell.Runtime.NavigationPage?.Id);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void The_calendar_actions_stay_inside_the_toolbar_at_the_minimum_window_width(string language)
    {
        using var shell = new Workbench(preset: null, width: 720, height: 565);
        var originalLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage(language);
            shell.Pump();
            shell.Click(shell.Need("navigation-more"));
            shell.Click(Feature(shell, "calendar"));
            var toolbar = shell.Need("calendar-toolbar").GetBoundingClientRect();
            var create = shell.Need("calendar-create").GetBoundingClientRect();
            var inspector = shell.Need("bot-calendar-inspector").GetBoundingClientRect();
            shell.Shot($"split-calendar-{language}");
            Assert.True(create.Width > 0 && create.Left >= toolbar.Left && create.Right <= inspector.Left, $"{create} overlaps {inspector}.");
            Assert.True(create.Top >= toolbar.Top && create.Bottom <= toolbar.Bottom, $"{create} extends past {toolbar}.");
            shell.Click(shell.Need("calendar-create"));
            Assert.NotNull(shell.Find("new-bot-dialog"));
        }
        finally
        {
            AppLangResources.SetLanguage(originalLanguage);
        }
    }

    [Fact]
    public void Only_native_app_pages_opted_into_the_launcher_are_eligible_for_pinning()
    {
        using var shell = new Workbench(preset: null);
        var contribution = shell.Runtime.PluginHost?.Views.Find("octopus.agent-usage.history")?.Contribution;
        Assert.NotNull(contribution);
        Assert.True(NavigationOrder.IsPluginPage(contribution));
        Assert.False(NavigationOrder.IsPluginPage(contribution with { Launcher = false }));
        Assert.False(NavigationOrder.IsPluginPage(contribution with { Singleton = ViewSingleton.Project }));
        Assert.False(NavigationOrder.IsPluginPage(contribution with { Singleton = ViewSingleton.None }));
        Assert.False(NavigationOrder.IsPluginPage(contribution with { Renderer = ViewRendererKind.Webview }));
        foreach (var invalid in (string[])["ssh", "quick-jump", "commands", "files", "sessions", "schedules", "providers", "view:unknown/page"])
        {
            shell.Runtime.OpenNavigationPage(invalid);
            Assert.Null(shell.Runtime.NavigationPage);
            Assert.False(shell.Runtime.IsSettingsOpen);
        }
    }

    [Fact]
    public void The_context_menu_can_move_and_unpin_a_tool_but_keeps_the_default_pages()
    {
        using var shell = new Workbench(preset: null);
        shell.Click(shell.Need("navigation-more"));
        shell.Click(Pin(shell, "calendar"));
        shell.Key(PhysicalKey.Escape);
        var unpin = AppLangResources.Get(AppLangResourceKind.NavigationUnpin);
        shell.RightClick(Button(shell, "calendar"));
        ClickMenuItem(AppLangResources.Get(AppLangResourceKind.FleetZoneMoveUp));
        Assert.Equal(["projects", "fleet", "bots", "calendar", "marketplace"], Order(shell));
        Assert.False(shell.Runtime.IsSettingsOpen);
        shell.RightClick(Button(shell, "calendar"));
        ClickMenuItem(unpin);
        Assert.Equal(["projects", "fleet", "bots", "marketplace"], Order(shell));
        shell.RightClick(Button(shell, "fleet"));
        Assert.DoesNotContain(shell.FindAll("arc-menu-item"), item => item.TextContent.Contains(unpin, StringComparison.Ordinal));
        ClickMenuItem(AppLangResources.Get(AppLangResourceKind.FleetZoneMoveDown));
        Assert.Equal(["projects", "bots", "fleet", "marketplace"], Order(shell));

        void ClickMenuItem(string label) =>
            shell.Click(Assert.Single(shell.FindAll("arc-menu-item"), item => item.TextContent.Contains(label, StringComparison.Ordinal)));
    }

    [Fact]
    public void Switching_presets_from_appearance_preserves_widths_order_and_other_menu_choices()
    {
        using var shell = new Workbench(height: 2200, preset: null);
        shell.Runtime.Settings.Update(s =>
        {
            s.Layout.HiddenProjectMenuItems = ["rename", "reveal"];
            s.Layout.HiddenStatusBarItems = ["context"];
        });
        var previous = shell.Runtime.Settings.Current.Sidebar.Width;
        var divider = shell.Need("octopus-left-splitter");
        var box = divider.GetBoundingClientRect();
        shell.Drag(divider, new Point(box.Left + (box.Width / 2) + 32, box.Top + (box.Height / 2)));
        Assert.Equal(300, shell.Runtime.Settings.Current.Sidebar.SplitWidth, 1);
        Assert.Equal(previous, shell.Runtime.Settings.Current.Sidebar.Width);
        shell.Click(shell.Need("navigation-more"));
        shell.Click(Pin(shell, "calendar"));
        shell.Key(PhysicalKey.Escape);
        shell.Click(Button(shell, "projects"));
        Assert.Null(shell.Find("octopus-primary-sidebar"));

        SelectPreset(WorkbenchLayoutPresets.Inset);
        Assert.Null(shell.Find("navigation-rail"));
        Assert.Equal(previous, shell.Need("octopus-inset-sidebar").GetBoundingClientRect().Width, 1);
        Assert.NotNull(shell.Find("inset-device-card"));
        SelectPreset(WorkbenchLayoutPresets.Split);
        Assert.Equal(300, shell.Need("octopus-inset-sidebar").GetBoundingClientRect().Width, 1);
        Assert.Equal(["projects", "fleet", "bots", "marketplace", "calendar"], Order(shell));
        Assert.Equal(["rename", "reveal"], shell.Runtime.Settings.Current.Layout.HiddenProjectMenuItems);
        Assert.Equal(["context"], shell.Runtime.Settings.Current.Layout.HiddenStatusBarItems);
        shell.Runtime.LayoutState.ResetToDefault();
        shell.Pump(20);
        Assert.Equal(["projects", "fleet", "bots", "marketplace"], Order(shell));

        void SelectPreset(string preset)
        {
            shell.Runtime.OpenSettings("appearance");
            shell.Pump(20);
            shell.Click(shell.Need(null, "data-layout-preset", preset));
            Assert.Equal(preset, shell.Runtime.LayoutState.ActivePreset);
            shell.Runtime.CloseSettings();
            shell.Pump(30);
        }
    }

    [Fact]
    public void Returning_to_the_same_project_restores_the_project_lists_scroll_position()
    {
        using var shell = new Workbench(height: 460, preset: null);
        foreach (var name in (string[])["Mail", "Desktop", "Web", "Sync", "Search", "Tools", "Billing", "Gateway"])
        {
            shell.Runtime.ProjectService.MoveProjectToGroup(shell.Add(name).Id, shell.Group.Id);
        }

        shell.Runtime.SidebarState.SelectProject(shell.Grouped.Id);
        shell.Pump(30);
        var scroll = ProjectScroll();
        scroll.JumpTo(0, scroll.MaxOffset.Y);
        shell.Pump(20);
        var before = scroll.OffsetY;
        Assert.True(before > 50);
        shell.Click(Button(shell, "fleet"));
        shell.Click(Button(shell, "projects"));
        Assert.Equal(before, ProjectScroll().OffsetY, 1);
        shell.Click(Button(shell, "projects"));
        shell.Click(Button(shell, "projects"));
        Assert.Equal(before, ProjectScroll().OffsetY, 1);

        ScrollController ProjectScroll() => Assert.IsType<ScrollController>(shell.GroupHeader(string.Empty).GetScrollContainer());
    }

    [Fact]
    public void Invalid_saved_entries_cannot_hide_system_items_or_change_a_disabled_plugins_position()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
            s.Layout.NavigationItems = ["bots", "view:example/history", "bots", " ", "ssh", "commands", "files", "view:", "calendar"]);
        var order = new NavigationOrder(session.Settings);
        Assert.Equal(["bots", "view:example/history", "calendar", "projects", "fleet", "marketplace"], order.Items);
        foreach (var id in (string[])["projects", "bots", "marketplace", "fleet"]) order.Unpin(id);
        order.PlaceBefore("marketplace", "bots");
        order.PlaceBefore("projects", "projects");
        order.PlaceBefore("calendar", "missing");
        order.PlaceBefore("agents", "bots");
        Assert.Equal(["marketplace", "bots", "view:example/history", "calendar", "projects", "fleet"], order.Items);
        Assert.Equal(order.Items, new NavigationOrder(session.Settings).Items);
        order.Reset();
        Assert.True(order.IsDefault);
    }

    [Theory]
    [InlineData("zh-CN", 268)]
    [InlineData("zh-CN", 200)]
    [InlineData("en-US", 268)]
    [InlineData("en-US", 200)]
    public void All_three_session_counts_are_readable_at_the_default_and_minimum_width(string language, int width)
    {
        using var session = AwTestApp.Fresh();
        var originalLanguage = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage(language);
            var state = new AwSidebarState();
            state.SetProjects([new("project", "Octopus", session.Paths.Root)]);
            state.SetProjectOpen("project", false);
            state.SetProjectSessions("project", Enumerable.Range(1, 150).Select(i =>
                new AwSessionRowItem($"s{i}", "project", $"Session {i}", ProjectItemKind.Agent, Activity: i switch
                {
                    1 => AwSessionActivity.Waiting,
                    <= 3 => AwSessionActivity.Working,
                    <= 114 => AwSessionActivity.Done,
                    _ => AwSessionActivity.Idle,
                })));
            using var view = session.MountNode(new AwInsetSidebarView { State = state, SplitPanelWidth = width }, new Size(width, 620));
            session.PumpFrames(8);
            var search = view.FindByAttribute("data-slot", "inset-search");
            Assert.NotNull(search);
            var labelText = AppLangResources.Get(AppLangResourceKind.InsetSidebarSearch);
            Assert.Equal(labelText, search.GetAttribute("aria-label"));
            if (width == 200) Assert.Equal(labelText, search.GetAttribute("title"));
            var searchBox = search.GetBoundingClientRect();
            var create = view.FindByAttribute("data-slot", "inset-new-project");
            Assert.NotNull(create);
            var createBox = create.GetBoundingClientRect();
            Assert.True(searchBox.Width >= 100 && searchBox.Right <= createBox.Left && createBox.Right <= width);
            Assert.InRange(Math.Abs(searchBox.Top + searchBox.Height / 2 - createBox.Top - createBox.Height / 2), 0, 1);
            var bar = view.FindByAttribute("data-slot", "inset-status-filter");
            Assert.NotNull(bar);
            Workbench.Capture(view.Root.RootElement, $"filter-{language}-{width}");
            var bounds = bar.GetBoundingClientRect();
            Assert.True(bounds.Left >= 0 && bounds.Right <= width);
            var pills = bar.Children.Where(static pill => pill.GetAttribute("data-status-filter") is not null).ToArray();
            Assert.Equal(["150", "3", "111"], pills.Select(pill => pill.Children.Last().TextContent));
            var indicator = view.FindByAttribute("data-slot", "status-filter-indicator");
            Assert.NotNull(indicator);
            Assert.Equal(pills[0].GetBoundingClientRect(), indicator.GetBoundingClientRect());
            foreach (var pill in pills)
            {
                var cell = pill.GetBoundingClientRect();
                Assert.True(cell.Left >= bounds.Left && cell.Right <= bounds.Right, $"Filter {pill.TextContent} at {cell} exceeds {bounds}.");
                var label = pill.Children[^2].GetBoundingClientRect();
                var count = pill.Children[^1].GetBoundingClientRect();
                if (width == 200)
                {
                    Assert.True(count.Top >= label.Bottom - 1, $"Label at {label} overlaps count at {count}.");
                }
                else
                {
                    Assert.True(count.Left >= label.Right - 1, $"Label at {label} overlaps count at {count}.");
                }
                foreach (var part in pill.Children)
                {
                    var box = part.GetBoundingClientRect();
                    Assert.True(box.Left >= cell.Left - 1 && box.Right <= cell.Right + 1, $"{part.TextContent} at {box} exceeds {cell}.");
                    Assert.True(box.Top >= cell.Top - 1 && box.Bottom <= cell.Bottom + 1, $"{part.TextContent} at {box} exceeds {cell}.");
                }
            }
        }
        finally
        {
            AppLangResources.SetLanguage(originalLanguage);
        }
    }

    private static void AssertMacCaption(Workbench shell, string action)
    {
        var lead = shell.Need("octopus-sidebar-lead").GetBoundingClientRect();
        var top = Assert.Single(shell.FindAll("octopus-topbar"), static e => e.GetBoundingClientRect().Width > 0).GetBoundingClientRect();
        var rail = shell.Need("navigation-rail").GetBoundingClientRect();
        var control = shell.Need(null, "data-action", action).GetBoundingClientRect();
        Assert.Equal(rail.Width, lead.Width, 1);
        Assert.Equal(lead.Right, top.Left, 1);
        Assert.Equal(30, lead.Height, 1);
        Assert.Equal(lead.Bottom, rail.Top, 1);
        Assert.True(control.Left >= AwWindowChromeController.MacTrafficLightMinimumInset);
        Assert.True(Button(shell, "projects").GetBoundingClientRect().Top >= top.Bottom);
    }

    private static Element Feature(Workbench shell, string id) => shell.Need(null, "data-nav-feature", id);

    private static Element Button(Workbench shell, string id) => shell.Need(null, "data-nav-item", id);

    private static Element Pin(Workbench shell, string id) => shell.Need(null, "data-nav-pin", id);

    private static string[] Order(Workbench shell) =>
        [.. shell.FindAll(null, "data-nav-item").Select(static element => element.GetAttribute("data-nav-item") ?? "")];
}
