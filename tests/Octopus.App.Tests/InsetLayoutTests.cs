using System.Text.Json;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The inset layout in the real shell: one sidebar with every project, the content on a card.</summary>
public sealed class InsetLayoutTests
{
    [Fact]
    public void The_inset_layout_has_one_sidebar_and_a_content_card_instead_of_the_rail_and_the_panel()
    {
        using var shell = new Workbench();

        Assert.NotNull(shell.Find("octopus-inset-sidebar"));
        Assert.Null(shell.Find("octopus-project-rail"));
        Assert.Null(shell.Find("octopus-project-panel"));
        var card = shell.Need("octopus-main-card").GetBoundingClientRect();
        var sidebar = shell.Need("octopus-inset-sidebar").GetBoundingClientRect();
        Assert.True(card.Left >= sidebar.Right, $"The card starts at {card.Left}, the sidebar ends at {sidebar.Right}.");
        Assert.Equal(8, card.Top, 1.0);
        Assert.Equal(shell.Size.Width - 8, card.Right, 1.0);
        Assert.Equal(shell.Size.Height - 8, card.Bottom, 1.0);
        shell.Shot("light");
        shell.Runtime.ThemeService.SetTheme("dark");
        shell.Pump(20);
        shell.Shot("dark");
    }

    [Fact]
    public void The_classic_layout_stays_available_and_switching_takes_effect_at_once()
    {
        using var shell = new Workbench();

        shell.Runtime.LayoutState.ApplyPreset(WorkbenchLayoutPresets.Classic);
        shell.Pump(30);

        Assert.Null(shell.Find("octopus-inset-sidebar"));
        Assert.NotNull(shell.Find("octopus-rail"));
        Assert.NotNull(shell.Find("octopus-project-panel"));
        Assert.Null(shell.Find("agent-header-more"));
        Assert.NotNull(shell.Find("agent-header-copy"));
        shell.Shot("classic");

        shell.Runtime.LayoutState.ApplyPreset(WorkbenchLayoutPresets.Inset);
        shell.Pump(30);

        Assert.NotNull(shell.Find("octopus-inset-sidebar"));
        Assert.Null(shell.Find("octopus-rail"));
        Assert.NotNull(shell.Find("agent-header-more"));
    }

    [Fact]
    public void The_window_buttons_of_macos_have_room_above_the_title_and_beside_the_tabs()
    {
        using var shell = new Workbench(captions: WindowCaptionStyle.MacOS);
        Assert.True(shell.Need("inset-title-row").GetBoundingClientRect().Top >= 24);
        shell.Shot("mac");

        shell.Click(shell.Need(null, "data-action", "toggle-sidebar"));
        shell.Pump(60);

        // The card goes to the edges, because the buttons stay where they are.
        var card = shell.Need("octopus-main-card").GetBoundingClientRect();
        Assert.Equal(0, card.Left, 1.0);
        Assert.Equal(0, card.Top, 1.0);
        var toggle = shell.Need(null, "data-action", "toggle-sidebar").GetBoundingClientRect();
        Assert.True(toggle.Left >= 60, $"The sidebar button starts at {toggle.Left}.");
        shell.Shot("mac-collapsed");
    }

    [Fact]
    public void The_window_buttons_of_windows_are_at_the_top_right()
    {
        using var shell = new Workbench(captions: WindowCaptionStyle.Windows);
        Assert.Null(shell.Find("octopus-inset-lead"));
        shell.Shot("windows");
    }

    [Fact]
    public void A_click_on_another_project_goes_there_and_a_second_click_folds_it()
    {
        using var shell = new Workbench();
        var state = shell.Runtime.SidebarState;

        shell.Click(shell.Project(shell.Second));
        Assert.Equal(shell.Second.Id, shell.Runtime.CurrentProject?.Id);
        Assert.Equal("true", shell.Project(shell.Second).GetAttribute("data-active"));
        Assert.True(state.IsProjectOpen(shell.Second.Id));

        shell.Click(shell.Project(shell.Second));
        Assert.False(state.IsProjectOpen(shell.Second.Id));
        Assert.Equal(shell.Second.Id, shell.Runtime.CurrentProject?.Id);
    }

    [Fact]
    public void Folded_projects_are_remembered_in_the_settings()
    {
        using var shell = new Workbench();

        shell.Click(shell.Project(shell.Main));
        Assert.Empty(shell.Sessions());
        Assert.False(AwAppHost.Get<ISettingsStore>().Current.Sidebar.ProjectFolding[shell.Main.Id]);
    }

    [Fact]
    public void Only_the_group_of_the_current_project_is_open_and_opening_another_closes_it()
    {
        using var shell = new Workbench();
        shell.AssertOpenGroup(isGrouped: false);
        shell.Shot("groups-ungrouped");

        shell.Click(shell.GroupHeader(shell.Group.Id));
        shell.AssertOpenGroup(isGrouped: true);
        Assert.Equal(shell.Group.Id, shell.Runtime.ProjectService.ExpandedGroupId);
        shell.Shot("groups-open");

        // The folding stays when the list is filled again.
        shell.Runtime.ProjectService.RenameProject(shell.Second.Id, "Homepage");
        shell.Pump(20);
        shell.AssertOpenGroup(isGrouped: true);

        shell.Click(shell.GroupHeader(shell.Group.Id));
        shell.AssertOpenGroup(isGrouped: null);

        shell.Click(shell.GroupHeader(string.Empty));
        shell.AssertOpenGroup(isGrouped: false);

        shell.Click(shell.GroupHeader(shell.Group.Id));
        shell.Click(shell.GroupHeader(string.Empty));
        shell.AssertOpenGroup(isGrouped: false);
        Assert.Null(shell.Runtime.ProjectService.ExpandedGroupId);
    }

    [Fact]
    public void Opening_a_group_keeps_it_in_view_when_a_long_one_above_it_closes()
    {
        using var shell = new Workbench(height: 460);
        foreach (var name in (string[])["Gateway", "Billing", "Search", "Mail", "Metrics", "Backup"])
        {
            shell.Runtime.ProjectService.MoveProjectToGroup(shell.Add(name).Id, shell.Group.Id);
        }

        shell.Runtime.SidebarState.SelectProject(shell.Grouped.Id);
        shell.Pump(20);
        shell.AssertOpenGroup(isGrouped: true);
        var header = shell.GroupHeader(string.Empty);
        var list = Assert.IsType<ScrollController>(header.GetScrollContainer());
        list.JumpTo(0, list.MaxOffset.Y);
        shell.Pump(20);
        Assert.True(list.OffsetY > 100, $"The list is scrolled by {list.OffsetY}.");

        shell.Click(header);

        shell.AssertOpenGroup(isGrouped: false);
        var top = shell.GroupHeader(string.Empty).GetBoundingClientRect().Top;
        var view = shell.Need("inset-project-list").GetBoundingClientRect();
        Assert.True(top >= view.Top - 1 && top < view.Bottom, $"The header is at {top}, the list at {view}.");
    }

    [Fact]
    public void Going_to_a_project_opens_its_group()
    {
        using var shell = new Workbench();

        shell.Runtime.SidebarState.SelectProject(shell.Grouped.Id);
        shell.Pump(20);
        shell.AssertOpenGroup(isGrouped: true);

        shell.Runtime.SidebarState.SelectProject(shell.Second.Id);
        shell.Pump(20);
        shell.AssertOpenGroup(isGrouped: false);
    }

    [Fact]
    public void A_folded_group_shows_which_projects_are_inside()
    {
        using var shell = new Workbench();
        Assert.Contains(shell.GroupHeader(shell.Group.Id).Children, static e => e.GetAttribute("data-slot") == "inset-group-icons");
        Assert.DoesNotContain(shell.GroupHeader(string.Empty).Children, static e => e.GetAttribute("data-slot") == "inset-group-icons");
    }

    [Fact]
    public void Without_groups_the_projects_are_listed_without_a_card()
    {
        using var shell = new Workbench();

        shell.Runtime.ProjectService.RemoveGroup(shell.Group.Id);
        shell.Pump(20);

        Assert.Null(shell.Find("inset-group-header"));
        Assert.NotNull(shell.Find(null, "data-project-row", shell.Grouped.Id));
    }

    [Fact]
    public void Dropping_a_project_on_the_card_of_the_projects_without_a_group_takes_it_out_of_its_group()
    {
        using var shell = new Workbench();
        shell.Click(shell.GroupHeader(shell.Group.Id));
        var target = shell.GroupHeader(string.Empty).GetBoundingClientRect();

        shell.Drag(shell.Project(shell.Grouped), new Point(target.Left + 60, target.Top + (target.Height / 2)));

        Assert.Null(shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Grouped.Id).GroupId);
    }

    [Fact]
    public void The_search_shows_only_projects_with_a_match_and_opens_them()
    {
        using var shell = new Workbench();
        shell.Click(shell.Project(shell.Main));
        Assert.Empty(shell.Sessions());

        shell.Runtime.SidebarState.SetFilterQuery("flaky");
        shell.Pump(20);

        Assert.Contains("Fix the flaky test", Assert.Single(shell.Sessions()).TextContent, StringComparison.Ordinal);
        Assert.Null(shell.Find(null, "data-project-row", shell.Second.Id));
        Assert.Null(shell.Find(null, "data-rail-slot-id", shell.Group.Id));

        shell.Runtime.SidebarState.SetFilterQuery("nothing is called this");
        shell.Pump(20);
        Assert.NotNull(shell.Find("inset-empty"));

        shell.Runtime.SidebarState.SetFilterQuery(string.Empty);
        shell.Pump(20);
        Assert.NotNull(shell.Find(null, "data-project-row", shell.Second.Id));
        Assert.Empty(shell.Sessions());
    }

    [Fact]
    public void A_session_of_another_project_opens_with_one_click()
    {
        using var shell = new Workbench();
        shell.Click(shell.Project(shell.Second));

        shell.Click(shell.Sessions()[0]);

        Assert.Equal(shell.Main.Id, shell.Runtime.CurrentProject?.Id);
        Assert.Equal("Rewrite the layout", shell.Runtime.ActiveProjectDock?.ActivePane?.Title);
    }

    [Fact]
    public void Sessions_of_every_open_project_follow_changes_while_another_project_is_current()
    {
        using var shell = new Workbench();
        var session = shell.Runtime.ActiveProjectDock!.ActivePane!.Id;
        shell.Click(shell.Project(shell.Second));

        shell.Runtime.ProjectService.RenameItem(session, "Stable tests");
        shell.Pump(20);
        Assert.Contains("Stable tests", shell.Need(null, "data-session-row", session).TextContent, StringComparison.Ordinal);

        shell.Runtime.ProjectService.RemoveItem(session);
        shell.Pump(20);
        Assert.Null(shell.Find(null, "data-session-row", session));
        Assert.Single(shell.Sessions());

        shell.Runtime.OpenAgentTab("claude", title: "Write the docs");
        shell.Pump(20);
        Assert.Contains(shell.Sessions(), static e => e.TextContent.Contains("Write the docs", StringComparison.Ordinal));
    }

    [Fact]
    public void Dragging_a_project_onto_the_edge_of_another_changes_the_order()
    {
        using var shell = new Workbench();
        var target = shell.Project(shell.Main).GetBoundingClientRect();

        shell.Drag(shell.Project(shell.Second), new Point(target.Left + 60, target.Top + 2));

        var order = shell.Runtime.ProjectService.Projects.Select(static p => p.Id).ToList();
        Assert.True(order.IndexOf(shell.Second.Id) < order.IndexOf(shell.Main.Id));
        // The press that started the drag is not a click on the project.
        Assert.Equal(shell.Main.Id, shell.Runtime.CurrentProject?.Id);
    }

    [Fact]
    public void Collapsing_the_sidebar_gives_its_room_to_the_card_and_keeps_the_way_back()
    {
        using var shell = new Workbench();

        shell.Click(shell.Need(null, "data-action", "toggle-sidebar"));
        shell.Pump(60);

        Assert.Null(shell.Find("octopus-inset-sidebar"));
        Assert.True(shell.Need("octopus-main-card").GetBoundingClientRect().Left <= 8);
        shell.Shot("collapsed");

        shell.Click(shell.Need(null, "data-action", "toggle-sidebar"));
        shell.Pump(60);
        Assert.NotNull(shell.Find("octopus-inset-sidebar"));
    }

    [Fact]
    public void Bots_and_marketplace_open_beside_the_sidebar_and_lead_back_to_the_projects()
    {
        using var shell = new Workbench();

        shell.Click(shell.Need("inset-bots"));
        Assert.True(shell.Runtime.SidebarState.IsBotMode);
        shell.Shot("bots");
        shell.Click(shell.Need(null, "data-action", "inset-back-to-projects"));
        Assert.False(shell.Runtime.SidebarState.IsBotMode);
        Assert.NotNull(shell.Find("octopus-inset-sidebar"));

        shell.Click(shell.Need("inset-marketplace"));
        shell.Shot("marketplace");
        shell.Click(shell.Need(null, "data-action", "inset-back-to-projects"));
        Assert.NotNull(shell.Find("octopus-inset-sidebar"));
    }

    [Fact]
    public void The_device_workbench_opens_on_the_card_and_a_project_closes_it()
    {
        using var shell = new Workbench();

        shell.Click(shell.Need("inset-fleet"));
        shell.Pump(30);
        Assert.True(shell.Runtime.IsFleetMode);
        Assert.NotNull(shell.Find("octopus-inset-sidebar"));
        var page = shell.Need("fleet-workbench").GetBoundingClientRect();
        var card = shell.Need("octopus-main-card").GetBoundingClientRect();
        Assert.True(page.Left >= card.Left && page.Right <= card.Right, $"The page is at {page}, the card at {card}.");
        shell.Shot("fleet");

        shell.Click(shell.Project(shell.Second));
        shell.Pump(30);
        Assert.False(shell.Runtime.IsFleetMode);
        Assert.Equal(shell.Second.Id, shell.Runtime.CurrentProject?.Id);
    }

    [Fact]
    public void Clicking_a_session_closes_the_device_workbench()
    {
        using var shell = new Workbench();
        var secondMainTab = shell.Runtime.OpenTerminalTab();
        Assert.NotNull(secondMainTab);
        var mainSessionIds = shell.Main.Items.Select(static item => item.Id).ToList();
        Assert.True(mainSessionIds.Count >= 2);
        var activeMainSessionId = shell.Runtime.SidebarState.ActiveSessionId!;
        var otherMainSessionId = mainSessionIds.First(id => !string.Equals(id, activeMainSessionId, StringComparison.Ordinal));

        // Open the second project briefly so it has a visible session row in the sidebar too.
        shell.Click(shell.Project(shell.Second));
        var secondProjectTab = shell.Runtime.OpenTerminalTab();
        Assert.NotNull(secondProjectTab);
        var secondProjectSessionId = secondProjectTab.Id;
        shell.Click(shell.Project(shell.Main));
        shell.Pump(20);
        Assert.Equal(activeMainSessionId, shell.Runtime.SidebarState.ActiveSessionId);

        // 1. Clicking the already-active session of the current project leaves the device workbench.
        shell.Click(shell.Need("inset-fleet"));
        shell.Pump(30);
        Assert.True(shell.Runtime.IsFleetMode);
        Assert.True(shell.Runtime.SidebarState.IsFleetActive);

        shell.Click(shell.Need(null, "data-session-row", activeMainSessionId));
        shell.Pump(30);
        Assert.False(shell.Runtime.IsFleetMode);
        Assert.False(shell.Runtime.SidebarState.IsFleetActive);
        Assert.Null(shell.Find("fleet-workbench"));
        Assert.Equal(shell.Main.Id, shell.Runtime.CurrentProject?.Id);
        Assert.Equal(activeMainSessionId, shell.Runtime.SidebarState.ActiveSessionId);
        Assert.True(shell.Runtime.ActiveProjectDock?.IsProjectVisible);

        // 2. Clicking another session of the current project leaves the device workbench and switches to it.
        shell.Click(shell.Need("inset-fleet"));
        shell.Pump(30);
        Assert.True(shell.Runtime.IsFleetMode);

        shell.Click(shell.Need(null, "data-session-row", otherMainSessionId));
        shell.Pump(30);
        Assert.False(shell.Runtime.IsFleetMode);
        Assert.False(shell.Runtime.SidebarState.IsFleetActive);
        Assert.Null(shell.Find("fleet-workbench"));
        Assert.Equal(shell.Main.Id, shell.Runtime.CurrentProject?.Id);
        Assert.Equal(otherMainSessionId, shell.Runtime.SidebarState.ActiveSessionId);
        Assert.True(shell.Runtime.ActiveProjectDock?.IsProjectVisible);

        // 3. Clicking a session in another project leaves the device workbench and switches project + session.
        shell.Click(shell.Need("inset-fleet"));
        shell.Pump(30);
        Assert.True(shell.Runtime.IsFleetMode);

        shell.Click(shell.Need(null, "data-session-row", secondProjectSessionId));
        shell.Pump(30);
        Assert.False(shell.Runtime.IsFleetMode);
        Assert.False(shell.Runtime.SidebarState.IsFleetActive);
        Assert.Null(shell.Find("fleet-workbench"));
        Assert.Equal(shell.Second.Id, shell.Runtime.CurrentProject?.Id);
        Assert.Equal(secondProjectSessionId, shell.Runtime.SidebarState.ActiveSessionId);
        Assert.True(shell.Runtime.ActiveProjectDock?.IsProjectVisible);
    }

    [Fact]
    public void The_right_panel_and_the_device_menu_stay_inside_the_window()
    {
        using var shell = new Workbench();
        if (!shell.Runtime.LayoutState.ShowSecondarySidebar)
        {
            shell.Runtime.LayoutState.ToggleSecondarySidebar();
        }

        shell.Pump(60);
        shell.Click(shell.Need("inset-device-card"));
        shell.Pump(20);
        var menu = shell.Need("octopus-device-popover").GetBoundingClientRect();
        var footer = shell.Need("inset-device-card").GetBoundingClientRect();
        Assert.True(menu.Top >= 0 && menu.Bottom <= footer.Top + 1, $"The menu is at {menu}, the device card at {footer}.");
        shell.Shot("right-panel");
    }

    [Fact]
    public void Toggling_slot_switches_in_settings_keeps_the_inset_preset_selected_and_preserves_inset_layout()
    {
        // Tall enough to show the whole page without scrolling.
        using var shell = new Workbench(height: 3200);
        shell.Runtime.OpenSettings("appearance");
        shell.Pump(40);
        shell.Shot("settings");

        Assert.Contains("selected", shell.Need(null, "data-layout-preset", WorkbenchLayoutPresets.Inset).GetAttribute("class"), StringComparison.Ordinal);

        // Checking Activity Bar must not deselect the inset preset or force classic sidebar mode.
        shell.Click(shell.CheckboxLabelled("Activity Bar"));
        shell.Pump(30);

        var layout = AwAppHost.Get<ISettingsStore>().Current.Layout;
        Assert.True(layout.ShowActivityBar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, layout.Preset);
        Assert.Equal(SidebarLayoutModes.Inset, layout.SidebarMode);
        Assert.Equal(WorkbenchLayoutPresets.Inset, shell.Runtime.LayoutState.ActivePreset);
        Assert.True(shell.Runtime.LayoutState.IsInset);
        Assert.True(shell.Runtime.LayoutState.ShowActivityBar);
        Assert.Contains("selected", shell.Need(null, "data-layout-preset", WorkbenchLayoutPresets.Inset).GetAttribute("class"), StringComparison.Ordinal);

        shell.Runtime.CloseSettings();
        shell.Pump(30);
        Assert.NotNull(shell.Find("octopus-rail"));
        Assert.NotNull(shell.Find("octopus-inset-sidebar"));

        // Toggling all remaining slot switches keeps the inset preset selected and updates live state cleanly.
        shell.Runtime.OpenSettings("appearance");
        shell.Pump(40);

        shell.Click(shell.CheckboxLabelled("Activity Bar"));
        shell.Click(shell.CheckboxLabelled("Primary Sidebar"));
        shell.Pump(20);
        layout = AwAppHost.Get<ISettingsStore>().Current.Layout;
        Assert.False(layout.ShowActivityBar);
        Assert.False(layout.ShowPrimarySidebar);
        Assert.False(shell.Runtime.LayoutState.ShowPrimarySidebar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, layout.Preset);
        Assert.Equal(SidebarLayoutModes.Inset, layout.SidebarMode);
        Assert.Contains("selected", shell.Need(null, "data-layout-preset", WorkbenchLayoutPresets.Inset).GetAttribute("class"), StringComparison.Ordinal);

        shell.Click(shell.CheckboxLabelled("Primary Sidebar"));
        shell.Click(shell.CheckboxLabelled("Secondary Sidebar"));
        shell.Click(shell.CheckboxLabelled("Status Bar"));
        shell.Pump(20);
        layout = AwAppHost.Get<ISettingsStore>().Current.Layout;
        Assert.True(layout.ShowPrimarySidebar);
        Assert.True(AwAppHost.Get<ISettingsStore>().Current.RightPanel.IsOpen);
        Assert.True(shell.Runtime.LayoutState.ShowSecondarySidebar);
        Assert.True(layout.ShowStatusBar);
        Assert.True(shell.Runtime.LayoutState.ShowStatusBar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, layout.Preset);
        Assert.Equal(SidebarLayoutModes.Inset, layout.SidebarMode);
        Assert.True(shell.Runtime.LayoutState.IsInset);
        Assert.Contains("selected", shell.Need(null, "data-layout-preset", WorkbenchLayoutPresets.Inset).GetAttribute("class"), StringComparison.Ordinal);

        shell.Runtime.CloseSettings();
        shell.Pump(30);
        Assert.Null(shell.Find("octopus-rail"));
        Assert.NotNull(shell.Find("octopus-inset-sidebar"));
    }

    [Fact]
    public void The_conversation_header_has_the_session_title_and_follows_renames()
    {
        using var shell = new Workbench();
        Assert.Equal("Fix the flaky test", shell.Need("agent-header-session-title").TextContent);
        Assert.Equal("Octopus", shell.Need("agent-header-workdir").TextContent);

        shell.Runtime.ProjectService.RenameItem(shell.Runtime.ActiveProjectDock!.ActivePane!.Id, "Stable tests");
        shell.Runtime.ProjectService.RenameProject(shell.Main.Id, "Desktop");
        shell.Pump(20);

        Assert.Equal("Stable tests", shell.Need("agent-header-session-title").TextContent);
        Assert.Equal("Desktop", shell.Need("agent-header-workdir").TextContent);
    }

    [Fact]
    public void The_conversation_header_keeps_a_compact_title_and_an_icon_only_terminal_action()
    {
        using var shell = new Workbench();

        var header = shell.Need("agent-conversation-header").GetBoundingClientRect();
        var terminal = shell.Need("agent-header-terminal");
        var more = shell.Need("agent-header-more");
        var expectedLabel = AppLangResources.Get(AppLangResourceKind.AgentGuiContinueInTerminal);

        Assert.InRange(header.Height, 40, 50);
        Assert.Equal(string.Empty, terminal.TextContent);
        Assert.Equal(expectedLabel, terminal.GetAttribute("title"));
        Assert.Equal(expectedLabel, terminal.GetAttribute("aria-label"));
        Assert.True(terminal.GetBoundingClientRect().Right <= more.GetBoundingClientRect().Left);
    }

    [Fact]
    public void Less_frequent_conversation_actions_are_in_the_overflow_menu()
    {
        using var shell = new Workbench();
        Assert.Null(shell.Find("agent-header-copy"));
        Assert.Null(shell.Find("agent-header-clear"));

        shell.Click(shell.Need("agent-header-more"));
        shell.Pump(30);
        shell.Shot("header-menu");
        var items = shell.FindAll("arc-menu-item").Select(static e => e.TextContent).ToList();
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.AgentGuiNewSession), items);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.AgentHeaderCopyConversation), items);

        // Export asks for its options in a popover that hangs from the menu's button.
        shell.Click(shell.FindAll("arc-menu-item").Single(static e => e.TextContent is "导出对话" or "Export conversation"));
        shell.Pump(20);
        var popover = shell.Need("agent-header-export-popover").GetBoundingClientRect();
        var card = shell.Need("octopus-main-card").GetBoundingClientRect();
        Assert.True(popover.Right <= card.Right && popover.Width > 200, $"The popover is at {popover}, the card at {card}.");
        shell.Shot("header-export");
    }

    [Fact]
    public void Right_clicking_the_ungrouped_header_creates_a_normal_persisted_group_and_keeps_future_projects_ungrouped()
    {
        using var shell = new Workbench();

        shell.RightClick(shell.GroupHeader(string.Empty));
        var createLabel = AppLangResources.Format(AppLangResourceKind.UngroupedNewGroupMany, 2);
        var menuItem = Assert.Single(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(createLabel, StringComparison.Ordinal));
        shell.Click(menuItem);

        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.NameInput, "Expected new group name dialog.");
        var req = Assert.IsType<AwNameInputDialogRequest>(shell.Runtime.Dialogs.ActivePayload);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.NewGroupTitle), req.Title);
        shell.Runtime.Dialogs.Complete("Client Apps");

        shell.WaitUntil(
            () => shell.Runtime.ProjectService.Groups.Any(static g => g.Name == "Client Apps"),
            "Expected Client Apps group to be created.");
        shell.Pump(20);

        var created = shell.Runtime.ProjectService.Groups.Single(static g => g.Name == "Client Apps");
        Assert.Equal(created.Id, shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Main.Id).GroupId);
        Assert.Equal(created.Id, shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Second.Id).GroupId);
        Assert.Equal(shell.Group.Id, shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Grouped.Id).GroupId);
        Assert.Equal(created.Id, shell.Runtime.ProjectService.ExpandedGroupId);
        Assert.DoesNotContain(shell.FindAll("inset-group-header"), static h => Workbench.HasAncestorAttribute(h, "data-rail-slot-id", string.Empty));

        // The newly created group is persisted to projects.json by PromptCreateGroupAsync's FlushAsync().
        ProjectsDocument? persisted = null;
        var projectsPath = Path.Combine(shell.DataDirectory, "projects.json");
        shell.WaitUntil(
            () =>
            {
                if (!File.Exists(projectsPath)) return false;
                try
                {
                    persisted = JsonSerializer.Deserialize(
                        File.ReadAllText(projectsPath),
                        OctopusJsonContext.Default.ProjectsDocument);
                    return persisted?.Groups.Any(g => g.Id == created.Id) == true;
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    return false;
                }
            },
            "Expected Client Apps group to be persisted to projects.json.");
        Assert.NotNull(persisted);
        var persistedGroup = Assert.Single(persisted.Groups, g => g.Id == created.Id);
        Assert.Equal("Client Apps", persistedGroup.Name);
        Assert.Equal(created.Id, persisted.Projects.Single(p => p.Id == shell.Main.Id).GroupId);
        Assert.Equal(created.Id, persisted.Projects.Single(p => p.Id == shell.Second.Id).GroupId);

        // The created group behaves like a normal renameable group.
        shell.RightClick(shell.GroupHeader(created.Id));
        var renameLabel = AppLangResources.Get(AppLangResourceKind.RenameGroup);
        var renameItem = Assert.Single(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(renameLabel, StringComparison.Ordinal));
        shell.Click(renameItem);
        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.NameInput, "Expected rename group dialog.");
        shell.Runtime.Dialogs.Complete("Frontend");
        shell.WaitUntil(
            () => shell.Runtime.ProjectService.Groups.Any(g => g.Id == created.Id && g.Name == "Frontend"),
            "Expected new group to rename cleanly.");

        // Future ungrouped projects still appear under default "No group" with the singular action label.
        var fresh = shell.Add("Docs");
        shell.Pump(20);
        Assert.Null(shell.Runtime.ProjectService.Projects.Single(p => p.Id == fresh.Id).GroupId);
        shell.RightClick(shell.GroupHeader(string.Empty));
        var singleLabel = AppLangResources.Get(AppLangResourceKind.UngroupedNewGroupOne);
        Assert.Contains(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(singleLabel, StringComparison.Ordinal));
    }

    [Fact]
    public void Right_clicking_a_single_project_can_create_a_new_group_for_just_that_project()
    {
        using var shell = new Workbench();

        shell.RightClick(shell.Project(shell.Second));
        var moveLabel = AppLangResources.Get(AppLangResourceKind.MoveToGroupMenu);
        var newGroupLabel = AppLangResources.Get(AppLangResourceKind.NewGroupMenu);
        var items = shell.FindAll("arc-menu-item");
        Assert.Contains(items, e => e.TextContent.Contains(moveLabel, StringComparison.Ordinal));
        var newGroupItem = Assert.Single(items, e => e.TextContent.Contains(newGroupLabel, StringComparison.Ordinal));
        shell.Click(newGroupItem);

        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.NameInput, "Expected new group name dialog.");
        shell.Runtime.Dialogs.Complete("Web");

        shell.WaitUntil(
            () => shell.Runtime.ProjectService.Groups.Any(static g => g.Name == "Web"),
            "Expected Web group to be created.");
        shell.Pump(20);

        var webGroup = shell.Runtime.ProjectService.Groups.Single(static g => g.Name == "Web");
        Assert.Equal(webGroup.Id, shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Second.Id).GroupId);
        // Other ungrouped projects stay untouched in "No group".
        Assert.Null(shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Main.Id).GroupId);
        Assert.Equal(shell.Group.Id, shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Grouped.Id).GroupId);
    }

    [Fact]
    public void Right_clicking_a_project_can_move_it_to_an_existing_group_ungroup_it_or_create_a_new_group()
    {
        using var shell = new Workbench();
        var moveLabel = AppLangResources.Get(AppLangResourceKind.MoveToGroupMenu);

        // 1. Move an ungrouped project into an existing group.
        shell.RightClick(shell.Project(shell.Second));
        shell.Click(Assert.Single(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(moveLabel, StringComparison.Ordinal)));
        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.Choice, "Expected move-to-group choice dialog.");
        var choiceReq = Assert.IsType<AwChoiceDialogRequest>(shell.Runtime.Dialogs.ActivePayload);
        Assert.Contains(choiceReq.Choices, static c => c.Id == "__none__" && c.IsPrimary);
        Assert.Contains(choiceReq.Choices, c => c.Id == shell.Group.Id);
        Assert.Contains(choiceReq.Choices, static c => c.Id == "__new__");

        shell.Runtime.Dialogs.Complete(shell.Group.Id);
        shell.WaitUntil(
            () => shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Second.Id).GroupId == shell.Group.Id,
            "Expected Second to move into Servers.");
        Assert.Null(shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Main.Id).GroupId);

        // 2. Move it back out to "No group" from inside the group card.
        shell.Click(shell.GroupHeader(shell.Group.Id));
        shell.RightClick(shell.Project(shell.Second));
        shell.Click(Assert.Single(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(moveLabel, StringComparison.Ordinal)));
        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.Choice, "Expected move-to-group choice dialog.");
        shell.Runtime.Dialogs.Complete("__none__");
        shell.WaitUntil(
            () => shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Second.Id).GroupId is null,
            "Expected Second to return to ungrouped.");

        // 3. Create a brand-new group directly from the "Move to group" choice dialog.
        shell.Click(shell.GroupHeader(string.Empty));
        shell.RightClick(shell.Project(shell.Second));
        shell.Click(Assert.Single(shell.FindAll("arc-menu-item"), e => e.TextContent.Contains(moveLabel, StringComparison.Ordinal)));
        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.Choice, "Expected move-to-group choice dialog.");
        shell.Runtime.Dialogs.Complete("__new__");
        shell.WaitUntil(() => shell.Runtime.Dialogs.ActiveKind == AwDialogKind.NameInput, "Expected chained new-group name dialog.");
        shell.Runtime.Dialogs.Complete("Marketing");
        shell.WaitUntil(
            () => shell.Runtime.ProjectService.Groups.Any(static g => g.Name == "Marketing"),
            "Expected Marketing group to be created.");

        var marketing = shell.Runtime.ProjectService.Groups.Single(static g => g.Name == "Marketing");
        Assert.Equal(marketing.Id, shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Second.Id).GroupId);
        Assert.Null(shell.Runtime.ProjectService.Projects.Single(p => p.Id == shell.Main.Id).GroupId);
    }

    [Fact]
    public void Project_context_menu_reflects_compatible_groups_across_sidebars()
    {
        var state = new AwSidebarState();
        var local = new AwProjectChipItem("p-local", "Local", "/tmp/local", DeviceId: "local");
        var cloud = new AwProjectChipItem("p-cloud", "Cloud", "/srv/cloud", DeviceId: "cloud-1");
        state.SetProjects([local, cloud]);

        // Without groups, "New group…" is still available while "Move to group…" is omitted.
        var noGroupsMenu = AwProjectRailView.BuildProjectContextMenuItems(state, local);
        Assert.Contains(noGroupsMenu, static i => i.Id == "project-new-group");
        Assert.DoesNotContain(noGroupsMenu, static i => i.Id == "project-move-to-group");

        // A remote host group only unlocks "Move to group…" for projects on that remote host.
        var remoteGroup = new AwProjectGroupItem("g-cloud", "Cloud Group", RemoteHost: "cloud-1");
        state.SetProjects([local, cloud], [remoteGroup]);
        Assert.DoesNotContain(AwProjectRailView.BuildProjectContextMenuItems(state, local), static i => i.Id == "project-move-to-group");
        Assert.Contains(AwProjectRailView.BuildProjectContextMenuItems(state, cloud), static i => i.Id == "project-move-to-group");

        // Adding a local group unlocks "Move to group…" for local projects too.
        var localGroup = new AwProjectGroupItem("g-local", "Local Group", RemoteHost: null);
        state.SetProjects([local, cloud], [remoteGroup, localGroup]);
        Assert.Contains(AwProjectRailView.BuildProjectContextMenuItems(state, local), static i => i.Id == "project-move-to-group");
    }

    /// <summary>The shell over a started runtime with three projects, one of them in a group, and two sessions.</summary>
    internal sealed class Workbench : IDisposable
    {
        private readonly IsolatedHostEnv _env = new();
        private readonly AwTestSession _session = AwTestApp.Fresh();
        private readonly AwMountedNodeHandle _mounted;
        private readonly AwWindowChromeController? _chrome;
        private int _time = 10;

        public Workbench(
            WindowCaptionStyle? captions = null,
            float height = 860,
            string? preset = WorkbenchLayoutPresets.Inset,
            float width = 1360,
            UIClock? leftSlideClock = null)
        {
            Size = new Size(width, height);
            _env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(_session.PlatformServices));
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new FakeTransportFactory()));
                services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new StubAgentScanner()));
            });
            AwAppHost.Get<ISettingsStore>().Update(settings =>
            {
                settings.Onboarding.Status = OnboardingStatus.Skipped;
            });
            Runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            if (preset is not null) Runtime.LayoutState.ApplyPreset(preset);
            Wait(Runtime.InitializeAsync(TestContext.Current.CancellationToken));
            Main = Add("Octopus");
            Second = Add("Website");
            Grouped = Add("Relay");
            Group = Runtime.ProjectService.AddGroup("Servers", [Grouped.Id]);
            Wait(Runtime.SelectProjectAsync(Main.Id, TestContext.Current.CancellationToken));
            Assert.NotNull(Runtime.OpenAgentTab("claude", title: "Rewrite the layout"));
            Assert.NotNull(Runtime.OpenAgentTab("codex", title: "Fix the flaky test"));
            var shell = new OctopusAwShell { Runtime = Runtime, ThemeService = Runtime.ThemeService, LeftSlideClockOverride = leftSlideClock };
            if (captions is { } style)
            {
                _chrome = new AwWindowChromeController(captionStyleOverride: style);
                _chrome.Attach(new Window(new WindowOptions { Size = Size, Decorations = WindowDecorations.ExtendClientArea }), WindowDecorations.ExtendClientArea);
                shell.ChromeController = _chrome;
            }

            _mounted = _session.MountNode(shell, Size);
            Pump(30);
        }

        public Size Size { get; }

        public string DataDirectory => _env.Paths.DataDirectory;

        public AwWorkbenchRuntime Runtime { get; }

        public Project Main { get; }

        public Project Second { get; }

        public Project Grouped { get; }

        public ProjectGroup Group { get; }

        public Element Root => _mounted.Root.RootElement;

        public void Pump(int frames = 4) => _session.PumpFrames(frames);

        public Element Project(Project project) => Need(null, "data-project-row", project.Id);

        /// <summary>The header of a group's card; an empty id is the card of the projects without a group.</summary>
        public Element GroupHeader(string groupId) => FindAll("inset-group-header")
            .Single(header => HasAncestorAttribute(header, "data-rail-slot-id", groupId));

        public static bool HasAncestorAttribute(Element element, string attribute, string value)
        {
            for (var at = element.Parent; at is not null; at = at.Parent)
            {
                if (at.GetAttribute(attribute) == value)
                {
                    return true;
                }
            }

            return false;
        }

        /// <param name="isGrouped">Whether the open card is that of the group or that of the projects without one; null when both are folded.</param>
        public void AssertOpenGroup(bool? isGrouped)
        {
            Assert.Equal(isGrouped == true, Find(null, "data-project-row", Grouped.Id) is not null);
            Assert.Equal(isGrouped == false, Find(null, "data-project-row", Second.Id) is not null);
        }

        public List<Element> Sessions() => [.. FindAll(null, "data-session-row", null)];

        public Element? Find(string? slot, string? attribute = null, string? value = null) => FindAll(slot, attribute, value).FirstOrDefault();

        public Element Need(string? slot, string? attribute = null, string? value = null) =>
            Find(slot, attribute, value) ?? throw new InvalidOperationException($"{slot ?? value} is not on screen.");

        public List<Element> FindAll(string? slot, string? attribute = null, string? value = null)
        {
            var found = new List<Element>();
            Collect(Root);
            return found;

            void Collect(Element element)
            {
                var hasAttribute = attribute is null
                    || (element.GetAttribute(attribute) is { } actual && (value is null || actual == value));
                if (hasAttribute && (slot is null || element.GetAttribute("data-slot") == slot))
                {
                    found.Add(element);
                }

                for (var child = element.FirstChild; child is not null; child = child.NextSibling)
                {
                    if (child is Element next)
                    {
                        Collect(next);
                    }
                }
            }
        }

        public Element CheckboxLabelled(string text)
        {
            var row = FindAll(null, "class", null).Last(e => e.GetAttribute("class") == "octo-layout-check-row"
                && e.TextContent.Contains(text, StringComparison.Ordinal));
            return row.Children.First();
        }

        public void Click(Element element)
        {
            var box = element.GetBoundingClientRect();
            var at = new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
            Send(RawPointerEventType.Move, at, PointerButtons.None);
            Send(RawPointerEventType.Down, at, PointerButtons.Left);
            Send(RawPointerEventType.Up, at, PointerButtons.None);
            Pump(20);
        }

        public void RightClick(Element element)
        {
            var box = element.GetBoundingClientRect();
            var at = new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
            Send(RawPointerEventType.Move, at, PointerButtons.None, PointerButtons.None);
            Send(RawPointerEventType.Down, at, PointerButtons.Right, PointerButtons.Right);
            Send(RawPointerEventType.Up, at, PointerButtons.None, PointerButtons.Right);
            Pump(20);
        }

        public void WaitUntil(Func<bool> condition, string description)
        {
            var deadline = Environment.TickCount64 + 15_000;
            while (!condition() && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(5);
                Pump(1);
            }

            Assert.True(condition(), description);
        }

        public void Key(PhysicalKey key, KeyModifiers modifiers = KeyModifiers.None)
        {
            _mounted.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, key, modifiers, false, 0, TimeSpan.FromMilliseconds(_time)));
            Pump(10);
        }

        public void Type(string query)
        {
            _mounted.Window.TypeText(query);
            Pump(10);
        }

        public void Drag(Element element, Point to, bool cancel = false)
        {
            var box = element.GetBoundingClientRect();
            var from = new Point(box.Left + Math.Min(60, box.Width / 2), box.Top + (box.Height / 2));
            Send(RawPointerEventType.Move, from, PointerButtons.None);
            Send(RawPointerEventType.Down, from, PointerButtons.Left);
            for (var i = 1; i <= 6; i++)
            {
                Send(RawPointerEventType.Move, new Point(from.X + ((to.X - from.X) * i / 6), from.Y + ((to.Y - from.Y) * i / 6)), PointerButtons.Left);
                Pump(1);
            }

            Shot("drag");
            if (cancel) Key(PhysicalKey.Escape);
            Send(RawPointerEventType.Up, to, PointerButtons.None);
            Pump(20);
        }

        /// <summary>Writes the window as raw RGBA when <c>OCTOPUS_INSET_SHOT</c> names a path prefix.</summary>
        public void Shot(string name) => Capture(Root, name);

        internal static void Capture(Element root, string name)
        {
            if (Environment.GetEnvironmentVariable("OCTOPUS_INSET_SHOT") is { Length: > 0 } path)
            {
                using var bitmap = root.CaptureSnapshot(2) ?? throw new InvalidOperationException("The window has nothing to capture.");
                File.WriteAllBytes($"{path}{name}-{bitmap.Width}x{bitmap.Height}.rgba", bitmap.ToRgbaUnpremultiplied());
            }
        }

        public void Dispose()
        {
            _mounted.Dispose();
            _chrome?.Dispose();
            Runtime.Dispose();
            _session.Dispose();
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            ArcThemeManager.Apply(ArcThemeState.Default);
            _env.Dispose();
        }

        private void Send(RawPointerEventType type, Point at, PointerButtons held, PointerButtons? buttonOverride = null)
        {
            _time += 20;
            var button = buttonOverride ?? (type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left);
            var e = new RawPointerEvent(type, PointerType.Mouse, 1, at, button, held, KeyModifiers.None, TimeSpan.FromMilliseconds(_time));
            _mounted.Window.SendPointer(in e);
        }

        public Project Add(string name)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_env.Root, name)).FullName;
            var added = Runtime.AddProjectAsync(folder, name, activate: true, TestContext.Current.CancellationToken);
            Wait(added);
            return added.Result;
        }

        // The headless dispatcher belongs to this thread, so the test must not await.
        private void Wait(Task task)
        {
            var deadline = Environment.TickCount64 + 60_000;
            while (!task.IsCompleted && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(5);
                Pump(1);
            }

            Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString() ?? "Still running.");
        }
    }

    private sealed class FakeTransportFactory : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => new LiveAcpSessionTests.InMemoryFakeAgentTransport();
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            ScannedAt = DateTimeOffset.UtcNow,
            Installations =
            [
                new AgentInstallation { AgentId = "claude", Path = "/usr/local/bin/claude", Version = "2.1.0" },
                new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex", Version = "0.50.0" },
            ],
        };

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) =>
            Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }
}
