using Octopus.Mobile.Bots;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotChannelTests
{
    [Fact]
    public void RemoteBotChat_IdentifiesChannelKindAndBadgeInitials()
    {
        var host = new RemoteHost("h1", "Mac", HostLink.Lan, isPaired: true);
        var bot = new RemoteBot(host, "bot_1", "Ops", "/tmp/ops");

        var home = new RemoteBotChat(bot, "c_home", "home", "Home Chat");
        var tg = new RemoteBotChat(bot, "c_tg", "channel", "Telegram · Alice");
        var fs = new RemoteBotChat(bot, "c_fs", "channel", "飞书 · 前端群");
        var dt = new RemoteBotChat(bot, "c_dt", "channel", "钉钉 · 值班群");
        var wc = new RemoteBotChat(bot, "c_wc", "channel", "企业微信 · 运维");
        var wx = new RemoteBotChat(bot, "c_wx", "channel", "微信 · 张三");
        var regular = new RemoteBotChat(bot, "c_reg", "chat", "Debug logs");

        Assert.False(home.IsChannel);
        Assert.True(home.IsHome);
        Assert.False(regular.IsChannel);
        Assert.True(tg.IsChannel);

        Assert.Equal("TG", MakeRow(tg).AgentInitial);
        Assert.Equal("飞", MakeRow(fs).AgentInitial);
        Assert.Equal("钉", MakeRow(dt).AgentInitial);
        Assert.Equal("企", MakeRow(wc).AgentInitial);
        Assert.Equal("微", MakeRow(wx).AgentInitial);
        Assert.True(MakeRow(tg).IsChannel);
        Assert.False(MakeRow(regular).IsChannel);
    }

    [Fact]
    public void BotAccordionCard_OrdersHomeThenChannelThenRegularChats()
    {
        var host = new RemoteHost("h1", "Mac", HostLink.Lan, isPaired: true);
        var bot = new RemoteBot(host, "bot_1", "Ops", "/tmp/ops");
        var now = DateTimeOffset.UtcNow;

        bot.Chats.Add(new RemoteBotChat(bot, "c_reg", "chat", "Newest regular") { LastActivityAt = now });
        bot.Chats.Add(new RemoteBotChat(bot, "c_ch", "channel", "飞书 · 研发群") { LastActivityAt = now.AddMinutes(-5) });
        bot.Chats.Add(new RemoteBotChat(bot, "c_home", "home", "Home Chat") { LastActivityAt = now.AddHours(-1) });

        var card = new BotAccordionCardViewModel(
            bot,
            isExpanded: true,
            openDetail: (_, _) => { },
            openNewChat: _ => { },
            openChat: _ => Task.CompletedTask,
            resolveItem: (_, _, _) => Task.CompletedTask,
            rememberExpanded: (_, _) => { });

        Assert.Equal(["c_home", "c_ch", "c_reg"], card.ActiveChats.Select(c => c.Chat.Id).ToArray());
    }

    private static BotChatItemViewModel MakeRow(RemoteBotChat chat) =>
        new(chat, _ => Task.CompletedTask, _ => { }, _ => Task.CompletedTask);
}
