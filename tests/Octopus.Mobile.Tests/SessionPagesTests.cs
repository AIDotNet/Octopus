using AwAUI.Platform;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// The pages of design/ui/移动端功能扩展方案.html: the terminal above the keyboard (K-A) with its "⋯" menu (②), a session's
/// long-press menu and details page (M-C), GUI sessions (G-0), and new projects from a host's folders.
/// </summary>
public class SessionPagesTests
{
    private static (TerminalPage Page, TerminalViewModel ViewModel, RemoteSession Session) OpenTerminal(Phone phone, int project, int session)
    {
        var target = phone.Workspace.Hosts[0].Projects[project].Sessions[session];
        phone.Shell.ShowHost(target.Project.Host);
        phone.Shell.ShowSession(target);
        Assert.True(Phone.Until(() => phone.Top<TerminalPage>().ReadScreenText().Trim().Length > 0));
        var page = phone.Top<TerminalPage>();
        return (page, (TerminalViewModel)page.Model(), target);
    }

    [Fact]
    public void The_terminal_menu_fits_sizes_text_and_acts_on_the_session()
    {
        using var phone = new Phone();
        var (page, terminal, session) = OpenTerminal(phone, 0, 2);

        terminal.OpenMenuCommand.Execute(null);
        Phone.Pump();
        Assert.NotNull(phone.Screen.Find("MenuFilesButton"));
        Assert.True(terminal.WorkspaceMenu.ShowFontSizeControls);
        Assert.Equal("12pt", terminal.WorkspaceMenu.FontSizeLabel);
        Assert.Equal(["项目文件管理", "查看改动", "分支查看", "Session 查看", "适应手机", "重命名", "重启程序", "用相同设置再开一个", "会话详情", "关闭会话"], terminal.WorkspaceMenu.VisibleMenuLabels());

        terminal.LargerTextCommand.Execute(null);
        Assert.Equal(TerminalViewModel.DefaultFontSize + 1, terminal.FontSize);
        Assert.Equal("13pt", terminal.WorkspaceMenu.FontSizeLabel);
        Phone.Pump();
        Assert.Equal(TerminalViewModel.DefaultFontSize + 1, page.Terminal.FontSize);

        // Fitted: the primary session action gives the size back.
        terminal.FitCommand.Execute(null);
        Assert.Equal("交还尺寸", terminal.WorkspaceMenu.PrimaryActionLabel);

        terminal.WorkspaceMenu.RestartCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Workspace.Restarted.Contains(session.Id)));

        // Closed from its own page: the page leaves and the session is gone.
        terminal.WorkspaceMenu.CloseSessionCommand.Execute(null);
        Assert.Equal("关闭“dotnet watch”？", terminal.Actions.CloseTitle);
        terminal.Actions.ConfirmCloseCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage));
        Assert.DoesNotContain(session, phone.Workspace.Hosts[0].Projects[0].Sessions);
    }

    [Fact]
    public void The_session_popover_opens_branches_and_switches_project_sessions()
    {
        using var phone = new Phone();
        var (page, terminal, session) = OpenTerminal(phone, 0, 2);
        var menu = terminal.WorkspaceMenu;

        // Sibling session 0 is waiting, so the top-right menu button shows the attention count.
        Assert.Equal(1, menu.OtherAttentionCount);
        Assert.True(menu.HasOtherAttention);
        Assert.Equal("1", menu.OtherAttentionText);

        // Open Branches viewer from the popover menu: lists workspaces and loads repository branches.
        menu.OpenBranchesCommand.Execute(null);
        Assert.True(menu.IsBranchesSheetOpen);
        Assert.NotEmpty(menu.WorkspaceBranches);
        Assert.True(Phone.Until(() => !menu.IsLoadingBranches && menu.GitBranches.Count > 0));
        menu.IsBranchesSheetOpen = false;

        // Open Sessions viewer (also triggered by tapping the center Context Pill) and switch directly to sibling session 0.
        menu.OpenSessionsCommand.Execute(null);
        Assert.True(menu.IsSessionsSheetOpen);
        Assert.Equal(3, menu.ProjectSessions.Count);
        Assert.Same(session, menu.ProjectSessions.Single(item => item.IsCurrent).Session);

        var depthBefore = phone.Shell.Stack!.Depth;
        var target = menu.ProjectSessions[0];
        Assert.False(target.IsCurrent);
        target.SelectCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is TerminalPage p && ReferenceEquals(((TerminalViewModel)p.Model()).Session, target.Session)));
        // Switching sessions replaces the current session page instead of piling up the back stack.
        Assert.Equal(depthBefore, phone.Shell.Stack.Depth);
    }

    [Fact]
    public void A_gui_session_opens_its_conversation_when_supported_and_details_show_open_conversation()
    {
        using var phone = new Phone();
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Phone.Pump();

        var conversation = phone.Top<ConversationPage>();
        var vm = (ConversationViewModel)conversation.Model();
        Assert.Same(gui, vm.Session);
        Assert.True(vm.IsLoaded);

        // Session details are still reachable from the menu, and offer "打开对话" without the outdated-host notice.
        vm.Actions.ShowDetailsCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is SessionDetailPage));
        var page = phone.Top<SessionDetailPage>();
        var details = (SessionDetailViewModel)page.Model();
        Assert.True(details.IsGui);
        Assert.True(details.CanOpenConversation);
        Assert.False(details.ShowGuiNotice);
        Assert.False(details.CanOpenTerminal);
        Assert.Equal("GUI 对话", details.SurfaceText);
        Assert.True(phone.Screen.Find("OpenConversationRow") is not null);
        Assert.False(phone.Screen.Find("GuiNotice") is not null);
        Assert.False(phone.Screen.Find("OpenTerminalRow") is not null);
        Assert.False(details.Actions.CanRestart);
        Assert.False(phone.Screen.Find("RestartRow") is not null);

        details.OpenConversationCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
    }

    [Fact]
    public void A_gui_session_on_an_older_host_opens_its_details_with_a_notice()
    {
        using var phone = new Phone();
        phone.Workspace.ConversationsSupported = false;
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Phone.Pump();

        var page = phone.Top<SessionDetailPage>();
        var details = (SessionDetailViewModel)page.Model();
        Assert.True(details.IsGui);
        Assert.False(details.CanOpenConversation);
        Assert.True(details.ShowGuiNotice);
        Assert.False(details.CanOpenTerminal);
        Assert.Equal("GUI 对话", details.SurfaceText);
        Assert.True(phone.Screen.Find("GuiNotice") is not null);
        Assert.False(phone.Screen.Find("OpenConversationRow") is not null);
        Assert.False(phone.Screen.Find("OpenTerminalRow") is not null);
        // No terminal, so no restart.
        Assert.False(details.Actions.CanRestart);
        Assert.False(phone.Screen.Find("RestartRow") is not null);

        details.Actions.BeginRenameCommand.Execute(null);
        details.Actions.RenameText = "API 文档";
        details.Actions.ConfirmRenameCommand.Execute(null);
        Assert.True(Phone.Until(() => gui.Title == "API 文档"));
        Assert.Equal("API 文档", details.Title);
    }

    [Fact]
    public void A_new_project_is_picked_from_the_hosts_folders()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        phone.Shell.ShowHost(mac);
        var host = (HostViewModel)phone.Top<HostPage>().Model();

        // With projects, "+" asks which; the folder picker starts at home.
        host.OpenAddMenuCommand.Execute(null);
        Assert.True(host.IsAddMenuOpen);
        host.NewProjectCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is FolderPickerPage));
        var picker = (FolderPickerViewModel)phone.Top<FolderPickerPage>().Model();
        Assert.True(Phone.Until(() => !picker.IsLoading && picker.Folders.Count == 3));
        Assert.Equal("/Users/demo", picker.Path);
        Assert.Equal(["主目录", "/"], picker.Roots.Select(root => root.Name));

        picker.Folders.Single(folder => folder.Name == "code").OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => picker.Path == "/Users/demo/code" && !picker.IsLoading));
        // The computer's projects are marked.
        Assert.Equal(["Octopus", "OctopusServer", "TKCode.Arc"], picker.Folders.Where(folder => folder.IsProject).Select(folder => folder.Name));

        // A new folder, then that folder as the project.
        picker.BeginNewFolderCommand.Execute(null);
        Assert.True(picker.IsNewFolderOpen);
        picker.NewFolderName = "mobile-app";
        picker.CreateFolderCommand.Execute(null);
        Assert.True(Phone.Until(() => picker.Path == "/Users/demo/code/mobile-app" && !picker.IsLoading));
        Assert.Equal("把“mobile-app”设为项目", picker.ChooseText);
        picker.ChooseCommand.Execute(null);

        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage));
        Assert.Contains(mac.Projects, project => project.Path == "~/code/mobile-app");
        Assert.Equal(4, host.Sections.Count);
        Assert.True(host.NewSession.IsOpen);
        Assert.Equal("~/code/mobile-app", host.NewSession.Projects.Single(choice => choice.IsSelected).Path);
    }

    [Fact]
    public void Holding_a_session_row_opens_its_menu_without_opening_the_session()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        phone.Shell.ShowHost(mac);
        Phone.Settle(400);
        var page = phone.Top<HostPage>();
        var host = page.Vm;
        var row = phone.Screen.Root.WithClass("cardSessionRow").First();
        var session = mac.Projects.SelectMany(project => project.Sessions).Single(s => s.Id == row.GetAttribute("data-hold"));
        var point = row.Center();
        phone.Screen.Touch(RawPointerEventType.Down, point);
        Phone.Settle(700);
        phone.Screen.Touch(RawPointerEventType.Up, point);
        Phone.Settle(300);

        Assert.IsType<HostPage>(phone.Shell.Top);
        var overlays = Assert.Single(phone.Screen.Components<SessionActionOverlays>(), overlay => overlay.IsMenuOpen);
        Assert.Equal(["打开", "重命名", "重启程序", "用相同设置再开一个", "会话详情", "关闭会话"], overlays.MenuLabels);
        Assert.Same(session, host.Actions.Session);

        // Details from the menu.
        host.Actions.ShowDetailsCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is SessionDetailPage));
        var details = (SessionDetailViewModel)phone.Top<SessionDetailPage>().Model();
        Assert.Same(session, details.Session);
        Assert.Equal("MacBook Pro", details.HostText);
        Assert.Equal("终端", details.SurfaceText);
        Assert.True(details.CanOpenTerminal);

        // Another like it: same agent, model and effort, opened at once.
        var before = session.Project.Sessions.Count;
        details.Actions.DuplicateCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is TerminalPage));
        Assert.Equal(before + 1, session.Project.Sessions.Count);
        var copy = session.Project.Sessions[^1];
        Assert.Equal((session.AgentId, session.Model, session.Effort), (copy.AgentId, copy.Model, copy.Effort));
    }
    [Fact]
    public void A_long_session_title_is_trimmed_between_the_back_button_and_the_menu()
    {
        using var phone = new Phone();
        var (_, _, session) = OpenTerminal(phone, 0, 1);
        session.Title = string.Concat(Enumerable.Repeat("一个非常非常长的会话名称 ", 12));
        Phone.Settle(400);
        var backBounds = phone.Screen.Get("BackButton").BoundingRect;
        var pillBounds = phone.Screen.Get("ContextPill").BoundingRect;
        var menu = phone.Screen.Get("MenuButton");
        var menuBounds = menu.BoundingRect;
        Assert.True(pillBounds.Width > MobileAwApplication.PreviewWidth / 3);

        // Both circular buttons keep their place on screen, and the center capsule sits cleanly between them.
        Assert.True(backBounds.Width > 0 && backBounds.X >= 0, $"back at {backBounds}");
        Assert.True(menuBounds.Width > 0 && menuBounds.Right <= MobileAwApplication.PreviewWidth + 0.5, $"menu at {menuBounds}");
        Assert.True(pillBounds.X >= backBounds.Right - 0.5, $"pill at {pillBounds}, back ends at {backBounds.Right}");
        Assert.True(pillBounds.Right <= menuBounds.X + 0.5, $"pill at {pillBounds}, menu starts at {menuBounds.X}");
        Assert.True(phone.Screen.IsReachable(menu));
    }
}
