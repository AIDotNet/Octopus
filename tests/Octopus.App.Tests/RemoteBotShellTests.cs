using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Windows;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteBotShellTests
{
    [Fact]
    public void A_remote_chat_moves_into_its_own_window_and_back()
    {
        var language = AppLangResources.CurrentLanguage;
        using var env = new IsolatedHostEnv();
        using var session = AwTestApp.Fresh();
        try
        {
            env.ConfigureHost(extraOverrides: services => services.Replace(ServiceDescriptor.Singleton(session.PlatformServices)));
            var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            bridge.ApplyRemoteHostBots("host-1", [RemoteBot()], "Studio Mac");
            var botId = bridge.Bots.Single(static b => b.Name == "Remote helper").Id;
            bridge.OpenChatExplicitly(botId, "chat-1");
            var windows = new DetachedSessionWindowManager();
            var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService, DetachedWindows = windows };
            using var mounted = session.MountNode(shell, new AwAUI.Size(1280, 800));
            runtime.SidebarState.EnterBotMode();
            session.PumpFrames(4);
            var root = mounted.Root.RootElement;
            Assert.NotNull(FindBySlot(root, "remote-bot-conversation"));

            var identity = FindBySlot(root, "bot-top-identity");
            Assert.NotNull(identity);
            Assert.Equal(botId, identity.GetAttribute("data-bot-id"));
            Assert.NotNull(FindBySlot(identity, "bot-avatar-bloub"));

            shell.DetachRemoteBotChat(bridge.Bots.Single(b => b.Id == botId), "chat-1");
            session.PumpFrames(4);

            Assert.True(windows.IsDetached("chat-1"));
            Assert.Null(FindBySlot(root, "remote-bot-conversation"));
            Assert.NotNull(FindBySlot(root, "detached-placeholder"));
            var host = Assert.IsType<DetachedSessionWindowHost>(windows.FindWindow("chat-1")!.Content);
            var content = Assert.IsType<AwDetachedRemoteBotView>(host.SessionContent);
            var conversation = content.BuildConversation!();
            Assert.Equal("chat-1", conversation!.RemoteItemId);
            Assert.Null(conversation.OnDetachSession);

            Assert.True(windows.Reattach("chat-1"));
            session.PumpFrames(4);

            Assert.NotNull(FindBySlot(root, "remote-bot-conversation"));
            Assert.Null(FindBySlot(root, "detached-placeholder"));
            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage(language);
        }
    }

    private static BotMessage RemoteBot() => new()
    {
        Id = "bot-1",
        Name = "Remote helper",
        AgentId = "claude",
        HomeChatId = "chat-1",
        Chats = [new BotChatMessage { Id = "chat-1", BotId = "bot-1", Kind = "home", Title = "Home" }],
    };

    private static Element? FindBySlot(Element root, string slot) =>
        string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal)
            ? root
            : root.Children.Select(child => FindBySlot(child, slot)).FirstOrDefault(static match => match is not null);
}
