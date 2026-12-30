using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class BotPanelExpansionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_saved_collapsed_bot_expands_on_the_first_click_and_toggles_without_changing_chats(bool alreadySelected)
    {
        using var shell = new Workbench(preset: null);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var first = bridge.CreateBot(Request("Pilot"));
        var bot = bridge.CreateBot(Request("Designer", alreadySelected));
        bridge.BotService.SetBotExpanded(bot.Id, false);
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        Assert.Equal(alreadySelected ? bot.Id : first.Id, bridge.SelectedBotId);
        Assert.Null(HomeRow(shell, bot));

        shell.Click(Avatar(shell, bot));
        Assert.Equal(bot.Id, bridge.SelectedBotId);
        Assert.NotNull(HomeRow(shell, bot));
        Assert.NotNull(HomeRow(shell, first));
        Assert.True(bot.IsExpanded);
        var chat = bridge.SelectedChatId;
        var pane = shell.Runtime.GetBotDock(bot.Id).ActivePane;
        Assert.NotNull(pane);

        shell.Click(Avatar(shell, bot));
        Assert.Null(HomeRow(shell, bot));
        Assert.False(bot.IsExpanded);
        bridge.BotService.Load();
        shell.Pump();
        Assert.Null(HomeRow(shell, bot));
        shell.Click(Avatar(shell, bot));
        Assert.NotNull(HomeRow(shell, bot));
        Assert.True(bridge.Bots.Single(b => b.Id == bot.Id).IsExpanded);
        Assert.Equal(chat, bridge.SelectedChatId);
        Assert.Same(pane, shell.Runtime.GetBotDock(bot.Id).ActivePane);
    }

    [Fact]
    public void Clicking_the_padding_of_a_collapsed_row_expands_it_without_a_runtime_bridge()
    {
        using var session = AwTestApp.Fresh();
        var bot = new BotDefinition { Name = "Designer", IsExpanded = false };
        var panel = new AwBotPanelView { Bots = [bot], SelectedBotId = bot.Id };
        using var mounted = session.MountNode(panel, new Size(264, 640));
        var node = mounted.FindByAttribute("data-bot-id", bot.Id);
        Assert.NotNull(node);
        var rect = node.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width / 2), rect.Y + 2);
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in up);
        session.PumpFrames(3);
        Assert.True(bot.IsExpanded);
        Assert.NotNull(mounted.FindByAttribute("data-action", "inline-new-chat"));
    }

    [Fact]
    public void Searching_temporarily_reveals_collapsed_chats_and_new_chat_reopens_the_tree()
    {
        using var shell = new Workbench(preset: null);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var bot = bridge.CreateBot(Request("Zebra"));
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        shell.Click(Avatar(shell, bot));
        Assert.Null(HomeRow(shell, bot));

        var search = Assert.Single(shell.FindAll(null, "class").OfType<InputElement>(),
            static input => Workbench.HasAncestorAttribute(input, "data-slot", "bot-panel-view"));
        shell.Click(search);
        shell.Type("z");
        Assert.NotNull(HomeRow(shell, bot));
        shell.Click(Avatar(shell, bot));
        Assert.Null(HomeRow(shell, bot));
        shell.Click(Avatar(shell, bot));
        Assert.NotNull(HomeRow(shell, bot));
        shell.Click(search);
        shell.Key(PhysicalKey.Backspace);
        Assert.Null(HomeRow(shell, bot));

        shell.Click(shell.Need(null, "data-action", "new-bot-chat"));
        Assert.NotNull(HomeRow(shell, bot));
        Assert.NotEqual(bot.HomeChatId, bridge.SelectedChatId);
        Assert.NotNull(shell.Find(null, "data-chat-id", bridge.SelectedChatId));
    }

    [Fact]
    public void Remote_bots_remain_collapsed_after_a_host_refresh_and_can_reopen_locally()
    {
        using var shell = new Workbench(preset: null);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var remote = new BotMessage
        {
            Id = "remote-pilot",
            Name = "Remote pilot",
            HomeChatId = "home",
            Chats = [new BotChatMessage { Id = "home", BotId = "remote-pilot", Kind = "home", Title = "Home" }],
        };
        bridge.ApplyRemoteHostBots("host-1", [remote]);
        var bot = Assert.Single(bridge.Bots);
        bridge.SelectBot(bot.Id);
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        Assert.NotNull(HomeRow(shell, bot));
        shell.Click(Avatar(shell, bot));
        bridge.ApplyRemoteHostBots("host-1", [remote]);
        shell.Pump();
        Assert.Null(HomeRow(shell, bot));
        Assert.False(Assert.Single(bridge.Bots).IsExpanded);
        shell.Click(Avatar(shell, bot));
        Assert.NotNull(HomeRow(shell, bot));
        Assert.Empty(bridge.BotService.Bots);
    }

    private static NewBotRequest Request(string name, bool activate = true) =>
        new(name, "codex", "#5B5BD6", "blank", null, Surface: "gui", Activate: activate, LookAroundEnabled: false, TidyUpMemoryEnabled: false);

    private static Element Avatar(Workbench shell, BotDefinition bot) =>
        Assert.Single(shell.FindAll("bot-avatar-bloub"), e => Workbench.HasAncestorAttribute(e, "data-bot-id", bot.Id)
            && Workbench.HasAncestorAttribute(e, "data-slot", "bot-panel-bots"));

    private static Element? HomeRow(Workbench shell, BotDefinition bot) =>
        shell.FindAll(null, "data-chat-id", bot.HomeChatId).FirstOrDefault(e => Workbench.HasAncestorAttribute(e, "data-bot-id", bot.Id));
}
