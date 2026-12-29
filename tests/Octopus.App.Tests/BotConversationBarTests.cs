using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Settings;
using Octopus.Remote.Protocol;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class BotConversationBarTests
{
    [Theory]
    [InlineData(WindowCaptionStyle.MacOS, "zh-CN")]
    [InlineData(WindowCaptionStyle.Windows, "en-US")]
    public void A_single_chat_centers_the_current_bot_and_keeps_the_same_dock_when_showing_tools(WindowCaptionStyle captions, string language)
    {
        var previous = AppLangResources.CurrentLanguage;
        try
        {
            using var shell = new Workbench(captions, preset: null);
            AppLangResources.SetLanguage(language);
            var bot = ShowBot(shell);
            var dock = shell.Runtime.GetBotDock(bot.Id);
            var pane = dock.ActivePane;
            Assert.NotNull(pane);
            var identity = shell.Need("bot-top-identity");
            Assert.Equal(bot.Id, identity.GetAttribute("data-bot-id"));
            var bar = shell.Need("octopus-topbar").GetBoundingClientRect();
            var center = Button(shell, "avatar").GetBoundingClientRect();
            Assert.InRange(Math.Abs(center.Left + center.Right - bar.Left - bar.Right), 0, 2);
            Assert.Equal(40, center.Width);
            Assert.Equal(center.Width, identity.GetBoundingClientRect().Width);
            Assert.Empty(identity.TextContent);
            Assert.Null(shell.Find("bot-top-name"));
            Assert.Null(shell.Find("bot-top-chat-title"));
            Assert.Null(shell.Find(null, "data-action", "bot-top-title"));
            Assert.Contains(bot.Name, Button(shell, "avatar").GetAttribute("aria-label"), StringComparison.Ordinal);
            Assert.NotNull(shell.Find("bot-top-status"));
            Assert.Equal(0, shell.Need("agent-conversation-header").GetBoundingClientRect().Height);
            Assert.Single(shell.FindAll("octopus-topbar"), IsVisible);

            var open = shell.Runtime.LayoutState.ShowSecondarySidebar;
            shell.Click(Button(shell, "menu"));
            shell.Click(Option(shell, "tools"));
            Assert.InRange(shell.Need("agent-conversation-header").GetBoundingClientRect().Height, 34, 38);
            Assert.Empty(shell.Need("bot-top-identity").TextContent);
            shell.Click(Button(shell, "menu"));
            shell.Click(Option(shell, "tools"));
            Assert.False(IsVisible(shell.Need("agent-conversation-header")));
            Assert.Same(pane, dock.ActivePane);

            shell.Click(Button(shell, "avatar"));
            Assert.NotEqual(open, shell.Runtime.LayoutState.ShowSecondarySidebar);
            shell.Click(Button(shell, "avatar"));
            Assert.Equal(open, shell.Runtime.LayoutState.ShowSecondarySidebar);
            Assert.Same(pane, dock.ActivePane);

            shell.Click(shell.Need(null, "data-nav-item", "projects"));
            Assert.Null(shell.Find("bot-top-identity"));
            Assert.True(IsVisible(shell.Need("agent-conversation-header")));
        }
        finally
        {
            AppLangResources.SetLanguage(previous);
        }
    }

    [Fact]
    public void More_menu_dismisses_without_switching_panels_and_its_actions_follow_the_selected_bot()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var first = ShowBot(shell);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var second = bridge.CreateBot(Request("Atlas", activate: false));
        shell.Pump();
        var original = shell.Runtime.GetBotDock(first.Id).ActivePane;
        var right = shell.Runtime.LayoutState.ShowSecondarySidebar;
        shell.Click(Button(shell, "menu"));
        Assert.NotNull(shell.Find("bot-top-menu"));
        Assert.NotNull(Option(shell, "folder"));
        Assert.NotNull(Option(shell, "soul"));
        Assert.Equal(right, shell.Runtime.LayoutState.ShowSecondarySidebar);
        shell.Key(PhysicalKey.Escape);
        Assert.Null(shell.Find("bot-top-menu"));

        shell.Click(Button(shell, "menu"));
        shell.Click(Button(shell, "menu"));
        Assert.Null(shell.Find("bot-top-menu"));
        shell.Click(Button(shell, "menu"));
        shell.Click(Option(shell, second.Id));
        Assert.Null(shell.Find("bot-top-menu"));
        Assert.Equal(second.Id, shell.Need("bot-top-identity").GetAttribute("data-bot-id"));
        Assert.Contains(second.Name, Button(shell, "avatar").GetAttribute("aria-label"), StringComparison.Ordinal);
        shell.Click(Button(shell, "menu"));
        shell.Click(Option(shell, "pause"));
        Assert.True(bridge.Bots.Single(b => b.Id == second.Id).IsPaused);
        Assert.False(bridge.Bots.Single(b => b.Id == first.Id).IsPaused);
        Assert.Equal("paused", shell.Need("bot-top-status").GetAttribute("data-status"));
        shell.Click(Button(shell, "menu"));
        shell.Click(Option(shell, first.Id));
        Assert.Same(original, shell.Runtime.GetBotDock(first.Id).ActivePane);
        shell.Click(Button(shell, "menu"));
        shell.Click(Option(shell, "calendar"));
        Assert.NotNull(shell.Find("bot-calendar-view"));
        Assert.Null(shell.Find("bot-top-menu"));
    }

    [Fact]
    public void Chat_switcher_activates_the_requested_chat_and_shows_tabs_only_when_needed()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var bot = ShowBot(shell);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var dock = shell.Runtime.GetBotDock(bot.Id);
        var home = dock.ActivePane;
        Assert.NotNull(home);
        var second = bridge.CreateChat(bot.Id, title: "Review", activate: false);
        Assert.NotNull(second);
        shell.Pump();
        shell.Click(Button(shell, "switch"));
        Assert.NotNull(shell.Find("bot-top-chats"));
        shell.Click(Option(shell, second.Id));
        Assert.Null(shell.Find("bot-top-chats"));
        Assert.Equal(second.Id, dock.ActivePane?.Id);
        Assert.Equal(2, dock.PaneCount);
        Assert.Equal(2, shell.FindAll("octopus-topbar").Count(IsVisible));

        shell.Click(Button(shell, "switch"));
        shell.Click(Option(shell, home.Id));
        Assert.Same(home, dock.ActivePane);
        shell.Click(Button(shell, "new"));
        Assert.Equal(3, dock.PaneCount);
        Assert.NotEqual(home.Id, dock.ActivePane?.Id);
        Assert.NotEqual(second.Id, dock.ActivePane?.Id);
        Assert.True(dock.ActivateTab(second.Id));
        shell.Pump();
        Assert.Equal(second.Id, dock.ActivePane?.Id);
    }

    [Fact]
    public void Other_layouts_and_the_project_panel_keep_the_current_chat_and_a_single_menu()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var bot = ShowBot(shell);
        var dock = shell.Runtime.GetBotDock(bot.Id);
        var home = dock.ActivePane;
        Assert.NotNull(home);
        foreach (var preset in new[] { WorkbenchLayoutPresets.Classic, WorkbenchLayoutPresets.Inset, WorkbenchLayoutPresets.Split })
        {
            shell.Runtime.LayoutState.ApplyPreset(preset);
            shell.Pump(20);
            Assert.True(IsVisible(Button(shell, "avatar")));
            shell.Click(Button(shell, "menu"));
            Assert.Single(shell.FindAll("bot-top-menu"));
            shell.Key(PhysicalKey.Escape);
            Assert.Same(home, dock.ActivePane);
        }

        shell.Click(shell.Need(null, "data-action", "toggle-sidebar"));
        shell.Pump(30);
        Assert.Equal(bot.Id, shell.Need("bot-top-identity").GetAttribute("data-bot-id"));
        Assert.Same(home, dock.ActivePane);
    }

    [Fact]
    public void Remote_chats_follow_the_host_and_never_create_a_local_agent_tab()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var remote = new BotMessage
        {
            Id = "remote-pilot",
            Name = "Remote pilot",
            AgentId = "claude",
            HomeChatId = "home",
            Chats =
            [
                new BotChatMessage { Id = "home", BotId = "remote-pilot", Kind = "home", Title = "Home" },
                new BotChatMessage { Id = "reviews", BotId = "remote-pilot", Kind = "chat", Title = "Reviews" },
            ],
        };
        bridge.ApplyRemoteHostBots("host-1", [remote], "Studio Mac");
        var bot = bridge.Bots.Single(b => b.Name == remote.Name);
        bridge.OpenChatExplicitly(bot.Id, "home");
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        Assert.Empty(shell.Need("bot-top-identity").TextContent);
        Assert.Equal("remote", shell.Need("bot-top-status").GetAttribute("data-status"));
        shell.Click(Button(shell, "menu"));
        Assert.NotNull(shell.Find("bot-top-menu"));
        Assert.Null(shell.Find(null, "data-bot-option", "folder"));
        Assert.Null(shell.Find(null, "data-bot-option", "soul"));
        shell.Key(PhysicalKey.Escape);
        shell.Click(Button(shell, "switch"));
        Assert.Contains("selected", Option(shell, "home").ClassName, StringComparison.Ordinal);
        shell.Click(Option(shell, "reviews"));
        Assert.Equal("reviews", bridge.SelectedChatId);
        Assert.Empty(shell.Need("bot-top-identity").TextContent);
        shell.Click(Button(shell, "switch"));
        Assert.Contains("selected", Option(shell, "reviews").ClassName, StringComparison.Ordinal);
        shell.Key(PhysicalKey.Escape);
        shell.Click(Button(shell, "new"));
        Assert.NotNull(shell.Find("remote-bot-conversation"));
        Assert.Empty(shell.Runtime.GetBotDock(bot.Id).Panes);
    }

    [Theory]
    [InlineData(WindowCaptionStyle.MacOS, 720, true)]
    [InlineData(WindowCaptionStyle.Windows, 720, false)]
    [InlineData(WindowCaptionStyle.MacOS, 900, true)]
    [InlineData(WindowCaptionStyle.MacOS, 980, false)]
    public void Narrow_chats_keep_the_menu_clear_of_window_controls(WindowCaptionStyle captions, int width, bool showDetails)
    {
        using var shell = new Workbench(captions, preset: null, width: width, height: 610);
        ShowBot(shell, "Workspace review and quality assurance · 01234567890123456789");
        if (shell.Runtime.LayoutState.ShowSecondarySidebar != showDetails) shell.Click(Button(shell, "avatar"));
        var bar = shell.Need("octopus-topbar").GetBoundingClientRect();
        var button = Button(shell, "menu");
        var menu = button.GetBoundingClientRect();
        var avatar = Button(shell, "avatar").GetBoundingClientRect();
        Assert.True(avatar.Left >= shell.Need(null, "data-action", "toggle-sidebar").GetBoundingClientRect().Right);
        Assert.True(avatar.Right <= menu.Left);
        Assert.InRange(menu.Right, menu.Left + 1, bar.Right);
        if (shell.Find("octopus-win-captions") is { } captionsHost && !showDetails)
        {
            Assert.True(menu.Right <= captionsHost.GetBoundingClientRect().Left);
        }
        shell.Click(button);
        var popup = shell.Need("bot-top-menu").GetBoundingClientRect();
        Assert.InRange(popup.Left, 0, shell.Size.Width);
        Assert.InRange(popup.Right, popup.Left + 1, shell.Size.Width);
        Assert.InRange(popup.Top, 0, shell.Size.Height);
        Assert.InRange(popup.Bottom, popup.Top + 1, shell.Size.Height);
        if (shell.Find(null, "data-action", "bot-top-new") is null)
        {
            Assert.True(IsVisible(Option(shell, "new")));
            Assert.True(IsVisible(Option(shell, "tools")));
        }
        shell.Key(PhysicalKey.Escape);
        Assert.Null(shell.Find("bot-top-menu"));
    }

    private static BotDefinition ShowBot(Workbench shell, string name = "Pilot")
    {
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var bot = bridge.CreateBot(Request(name, activate: true));
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        return bot;
    }

    private static NewBotRequest Request(string name, bool activate) =>
        new(name, "codex", "#FF772A", "blank", Soul: "", Surface: "gui", Activate: activate, LookAroundEnabled: false, TidyUpMemoryEnabled: false);

    private static Element Button(Workbench shell, string action) => shell.Need(null, "data-action", $"bot-top-{action}");

    private static Element Option(Workbench shell, string id) => shell.Need(null, "data-bot-option", id);

    private static bool IsVisible(Element element) => element.GetBoundingClientRect() is { Height: > 0, Width: > 0 };
}
