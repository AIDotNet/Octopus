using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Live;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots.Channels;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for GitHub Issue #516: a Cloud Host (or local) Bot with no bound channels must show
/// an empty channel list and never display channels belonging to other Bots.
/// </summary>
public sealed class Issue516BotChannelIsolationTests
{
    private static BotMessage CloudBotWithChannel(string botId, string name, string channelId, string channelTitle) => new()
    {
        Id = botId,
        Name = name,
        Slug = botId,
        AgentId = "claude",
        HomeChatId = $"chat-{botId}",
        Chats = [new BotChatMessage { Id = $"chat-{botId}", BotId = botId, Kind = "home", Title = "Home" }],
        Channels =
        [
            new BotChannelMessage
            {
                Id = channelId,
                ProviderId = "channel-feishu/feishu",
                DisplayName = channelTitle,
                Enabled = true,
            },
        ],
    };

    private static BotMessage CloudBotWithoutChannels(string botId, string name) => new()
    {
        Id = botId,
        Name = name,
        Slug = botId,
        AgentId = "claude",
        HomeChatId = $"chat-{botId}",
        Chats = [new BotChatMessage { Id = $"chat-{botId}", BotId = botId, Kind = "home", Title = "Home" }],
        Channels = [],
    };

    private static (AwBotRuntimeBridge Bridge, BotService BotService, JsonBotStore BotStore, AwSidebarState Sidebar) CreateIsolatedBridge(AwTestSession session)
    {
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();
        var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher);
        bridge.Load();
        return (bridge, botService, botStore, sidebar);
    }

    [Fact]
    public void Bridge_isolates_channels_per_bot_across_cloud_host_and_local_bots()
    {
        using var session = AwTestApp.Fresh();
        var (bridge, botService, botStore, _) = CreateIsolatedBridge(session);
        using var _1 = bridge;
        using var _2 = botStore;

        var localBot = bridge.CreateBot(new NewBotRequest("Local Helper", "claude", "#5B5BD6", "blank", "Local"));
        botService.MutateChannels(localBot.Id, static list =>
        {
            list.Add(new BotChannelBinding
            {
                Id = "ch-local-slack",
                ProviderId = "channel-slack/slack",
                DisplayName = "Local Slack",
                Enabled = true,
            });
            return true;
        });

        bridge.ApplyRemoteHostBots(
            "cloud-host-1",
            [
                CloudBotWithChannel("cloud-bot-a", "Cloud Bot A", "ch-cloud-feishu", "Cloud Feishu A"),
                CloudBotWithoutChannels("cloud-bot-b", "Cloud Bot B"),
            ],
            hostDisplayName: "Octopus Cloud 1",
            isCloud: true);

        bridge.ApplyRemoteHostBots(
            "cloud-host-2",
            [
                CloudBotWithChannel("cloud-bot-c", "Cloud Bot C", "ch-cloud-tg", "Cloud Telegram C"),
            ],
            hostDisplayName: "Octopus Cloud 2",
            isCloud: true);

        bridge.SetActiveDevice("cloud:cloud-host-1", "Octopus Cloud 1", isCloud: true);
        bridge.SelectBot("cloud-bot-b");

        var cloudBotA = bridge.Bots.Single(b => b.Id == "cloud-bot-a");
        var cloudBotB = bridge.Bots.Single(b => b.Id == "cloud-bot-b");
        var cloudBotC = bridge.Bots.Single(b => b.Id == "cloud-bot-c");

        Assert.Empty(bridge.Channels);
        Assert.Empty(bridge.GetChannelsForBot(cloudBotB));
        Assert.Empty(bridge.GetChannelsForBot("cloud-bot-b"));

        var botAChannels = bridge.GetChannelsForBot(cloudBotA);
        var chA = Assert.Single(botAChannels);
        Assert.Equal("ch-cloud-feishu", chA.Id);
        Assert.Equal("cloud-bot-a", chA.BotId);
        Assert.True(chA.IsRemoteHost);

        var botCChannels = bridge.GetChannelsForBot(cloudBotC);
        var chC = Assert.Single(botCChannels);
        Assert.Equal("ch-cloud-tg", chC.Id);
        Assert.Equal("cloud-bot-c", chC.BotId);

        var localChannels = bridge.GetChannelsForBot(localBot);
        var chLocal = Assert.Single(localChannels);
        Assert.Equal("ch-local-slack", chLocal.Id);
        Assert.Equal(localBot.Id, chLocal.BotId);
        Assert.False(chLocal.IsRemoteHost);

        // Selecting Cloud Bot A exposes only Cloud Bot A's channel on Bridge.Channels.
        bridge.SelectBot("cloud-bot-a");
        Assert.Equal("ch-cloud-feishu", Assert.Single(bridge.Channels).Id);

        // Switching back to Cloud Bot B clears Bridge.Channels again.
        bridge.SelectBot("cloud-bot-b");
        Assert.Empty(bridge.Channels);
    }

    [Fact]
    public void RightPanel_with_empty_channels_never_shows_other_bots_channels()
    {
        using var session = AwTestApp.Fresh();
        var (bridge, botService, botStore, _) = CreateIsolatedBridge(session);
        using var _1 = bridge;
        using var _2 = botStore;

        var localBot = bridge.CreateBot(new NewBotRequest("Local Helper", "claude", "#5B5BD6", "blank", "Local"));
        botService.MutateChannels(localBot.Id, static list =>
        {
            list.Add(new BotChannelBinding
            {
                Id = "ch-local-slack",
                ProviderId = "channel-slack/slack",
                DisplayName = "Local Slack",
                Enabled = true,
            });
            return true;
        });

        bridge.ApplyRemoteHostBots(
            "cloud-host-1",
            [
                CloudBotWithChannel("cloud-bot-a", "Cloud Bot A", "ch-cloud-feishu", "Cloud Feishu A"),
                CloudBotWithoutChannels("cloud-bot-b", "Cloud Bot B"),
            ],
            hostDisplayName: "Octopus Cloud",
            isCloud: true);

        // Keep Cloud Bot A selected on Bridge while rendering RightPanel for Cloud Bot B.
        bridge.SetActiveDevice("cloud:cloud-host-1", "Octopus Cloud", isCloud: true);
        bridge.SelectBot("cloud-bot-a");
        var cloudBotA = bridge.Bots.Single(b => b.Id == "cloud-bot-a");
        var cloudBotB = bridge.Bots.Single(b => b.Id == "cloud-bot-b");

        // 1. Explicit empty Channels=[] (exact OctopusAwShell path) must not fall back to Bridge.Channels.
        var explicitEmptyPanel = new AwBotRightPanelView
        {
            Bridge = bridge,
            Bot = cloudBotB,
            Channels = [],
        };
        using (var mounted = session.MountNode(explicitEmptyPanel, new Size(340, 760)))
        {
            explicitEmptyPanel.SelectTab("channels");
            session.PumpFrames(3);

            var channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
            Assert.NotNull(channelsPane);
            Assert.Empty(FindAllBySlot(channelsPane!, "bot-channel-card"));
            var text = CollectAllText(channelsPane!);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotChannelsEmptyTitle), text, StringComparison.Ordinal);
            Assert.DoesNotContain("Cloud Feishu A", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Local Slack", text, StringComparison.Ordinal);

            explicitEmptyPanel.SelectTab("connectors");
            session.PumpFrames(3);
            var connectorsText = CollectAllText(FindBySlot(mounted.Root.RootElement, "bot-right-connectors")!);
            Assert.DoesNotContain("Cloud Feishu A", connectorsText, StringComparison.Ordinal);
            Assert.DoesNotContain("Local Slack", connectorsText, StringComparison.Ordinal);
        }

        // 2. Omitting Channels (null) resolves only the bound Bot's own channels from Bridge.
        var implicitBotBPanel = new AwBotRightPanelView { Bridge = bridge, Bot = cloudBotB };
        using (var mounted = session.MountNode(implicitBotBPanel, new Size(340, 760)))
        {
            implicitBotBPanel.SelectTab("channels");
            session.PumpFrames(3);

            var channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
            Assert.NotNull(channelsPane);
            Assert.Empty(FindAllBySlot(channelsPane!, "bot-channel-card"));
            Assert.DoesNotContain("Cloud Feishu A", CollectAllText(channelsPane!), StringComparison.Ordinal);
        }

        // 3. Cloud Bot A still displays its own channel (and never Local Bot's channel).
        var implicitBotAPanel = new AwBotRightPanelView { Bridge = bridge, Bot = cloudBotA };
        using (var mounted = session.MountNode(implicitBotAPanel, new Size(340, 760)))
        {
            implicitBotAPanel.SelectTab("channels");
            session.PumpFrames(3);

            var channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
            Assert.NotNull(channelsPane);
            var card = Assert.Single(FindAllBySlot(channelsPane!, "bot-channel-card"));
            Assert.Equal("ch-cloud-feishu", card.GetAttribute("data-channel-id"));
            var text = CollectAllText(channelsPane!);
            Assert.Contains("Cloud Feishu A", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Local Slack", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Shell_cloud_bot_with_no_channels_shows_empty_list_and_isolates_sibling_bots()
    {
        using var env = new IsolatedHostEnv();
        using var session = AwTestApp.Fresh();
        try
        {
            env.ConfigureHost(extraOverrides: services => services.Replace(ServiceDescriptor.Singleton(session.PlatformServices)));
            var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();

            var localBot = bridge.CreateBot(new NewBotRequest("Local Helper", "claude", "#5B5BD6", "blank", "Local"));
            bridge.BotService.MutateChannels(localBot.Id, static list =>
            {
                list.Add(new BotChannelBinding
                {
                    Id = "ch-local-tg",
                    ProviderId = "channel-telegram/telegram",
                    DisplayName = "Local Telegram",
                    Enabled = true,
                });
                return true;
            });

            runtime.SidebarState.SetDevices(
            [
                new AwDeviceEntry("local", "Local", "This machine", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "#3B82F6"),
                new AwDeviceEntry("cloud:cloud-1", "Cloud Box", "Octopus Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, "#6366F1"),
            ], activeDeviceId: "cloud:cloud-1");

            bridge.ApplyRemoteHostBots(
                "cloud-1",
                [
                    CloudBotWithChannel("cloud-bot-1", "Cloud Bot 1", "ch-cloud-1", "Cloud Feishu 1"),
                    CloudBotWithoutChannels("cloud-bot-2", "Cloud Bot 2"),
                ],
                hostDisplayName: "Cloud Box",
                isCloud: true);
            bridge.SetActiveDevice("cloud:cloud-1", "Cloud Box", isCloud: true);
            bridge.SelectBot("cloud-bot-2");

            var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
            runtime.LayoutState.ShowSecondarySidebar = true;

            using var mounted = session.MountNode(shell, new Size(1280, 900));
            runtime.SidebarState.EnterBotMode();
            session.PumpFrames(5);

            var channelsTab = FindBySlot(mounted.Root.RootElement, "bot-tab-channels");
            Assert.NotNull(channelsTab);
            ClickCenter(mounted, channelsTab!);
            session.PumpFrames(5);

            var channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
            Assert.NotNull(channelsPane);
            Assert.Empty(FindAllBySlot(channelsPane!, "bot-channel-card"));
            var bot2Text = CollectAllText(channelsPane!);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotChannelsEmptyTitle), bot2Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Cloud Feishu 1", bot2Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Local Telegram", bot2Text, StringComparison.Ordinal);

            // Switching to Cloud Bot 1 reveals only Cloud Bot 1's channel.
            shell.SelectBot("cloud-bot-1");
            session.PumpFrames(5);

            channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
            Assert.NotNull(channelsPane);
            var card = Assert.Single(FindAllBySlot(channelsPane!, "bot-channel-card"));
            Assert.Equal("ch-cloud-1", card.GetAttribute("data-channel-id"));
            var bot1Text = CollectAllText(channelsPane!);
            Assert.Contains("Cloud Feishu 1", bot1Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Local Telegram", bot1Text, StringComparison.Ordinal);

            // Switching back to Cloud Bot 2 returns to an empty channel list.
            shell.SelectBot("cloud-bot-2");
            session.PumpFrames(5);

            channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
            Assert.NotNull(channelsPane);
            Assert.Empty(FindAllBySlot(channelsPane!, "bot-channel-card"));
            Assert.DoesNotContain("Cloud Feishu 1", CollectAllText(channelsPane!), StringComparison.Ordinal);

            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
        }
    }

    [Fact]
    public void WorkspaceView_isolates_channels_between_two_local_bots()
    {
        using var session = AwTestApp.Fresh();
        var (bridge, botService, botStore, _) = CreateIsolatedBridge(session);
        using var _1 = bridge;
        using var _2 = botStore;

        var botWithChannel = bridge.CreateBot(new NewBotRequest("Bot Alpha", "claude", "#5B5BD6", "blank", "Alpha"));
        var botWithoutChannel = bridge.CreateBot(new NewBotRequest("Bot Beta", "claude", "#16A34A", "blank", "Beta"));

        botService.MutateChannels(botWithChannel.Id, static list =>
        {
            list.Add(new BotChannelBinding
            {
                Id = "ch-alpha",
                ProviderId = "channel-feishu/feishu",
                DisplayName = "Alpha Feishu",
                Enabled = true,
            });
            return true;
        });

        bridge.SelectBot(botWithoutChannel.Id);

        var workspace = new AwBotsWorkspaceView { Bridge = bridge };
        using var mounted = session.MountNode(workspace, new Size(1240, 800));
        session.PumpFrames(4);

        var channelsTab = FindBySlot(mounted.Root.RootElement, "bot-tab-channels");
        Assert.NotNull(channelsTab);
        ClickCenter(mounted, channelsTab!);
        session.PumpFrames(4);

        var channelsPane = FindBySlot(mounted.Root.RootElement, "bot-right-channels");
        Assert.NotNull(channelsPane);
        Assert.Empty(FindAllBySlot(channelsPane!, "bot-channel-card"));
        Assert.DoesNotContain("Alpha Feishu", CollectAllText(channelsPane!), StringComparison.Ordinal);
    }

    [Fact]
    public void HostOperations_isolate_bot_channels_and_reject_cross_bot_mutations()
    {
        using var session = AwTestApp.Fresh();
        var (bridge, botService, botStore, _) = CreateIsolatedBridge(session);
        using var _1 = bridge;
        using var _2 = botStore;

        var botA = botService.CreateBot(new NewBotRequest("Host Bot A", "claude", "#5B5BD6", "blank", "A"));
        var botB = botService.CreateBot(new NewBotRequest("Host Bot B", "claude", "#16A34A", "blank", "B"));

        botService.MutateChannels(botA.Id, static list =>
        {
            list.Add(new BotChannelBinding
            {
                Id = "ch-host-a",
                ProviderId = "channel-telegram/telegram",
                DisplayName = "Host A Telegram",
                Enabled = true,
            });
            return true;
        });

        var refreshedA = botService.Bots.Single(b => b.Id == botA.Id);
        var refreshedB = botService.Bots.Single(b => b.Id == botB.Id);

        var messagesA = BotChannelHostOperations.BuildBotChannelMessages(refreshedA, runtime: null);
        var messagesB = BotChannelHostOperations.BuildBotChannelMessages(refreshedB, runtime: null);

        Assert.Equal("ch-host-a", Assert.Single(messagesA).Id);
        Assert.Empty(messagesB);

        var ex = Assert.Throws<RemoteException>(() => BotChannelHostOperations.Update(
            botService,
            new UpdateBotChannelMessage { BotId = botB.Id, BindingId = "ch-host-a", Enabled = false },
            static b => new BotMessage { Id = b.Id }));
        Assert.Equal(RemoteMethods.NotFound, ex.Code);
        Assert.True(botService.Bots.Single(b => b.Id == botA.Id).Channels.Single().Enabled);
    }

    private static Element? FindBySlot(Element root, string slot) =>
        string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal)
            ? root
            : root.Children.Select(child => FindBySlot(child, slot)).FirstOrDefault(static match => match is not null);

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        Collect(root);
        return results;

        void Collect(Element el)
        {
            if (string.Equals(el.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            {
                results.Add(el);
            }

            foreach (var child in el.Children)
            {
                Collect(child);
            }
        }
    }

    private static string CollectAllText(Element root)
    {
        var parts = new List<string>();
        Walk(root);
        return string.Join(" ", parts);

        void Walk(Element el)
        {
            if (!string.IsNullOrWhiteSpace(el.TextContent))
            {
                parts.Add(el.TextContent);
            }

            foreach (var child in el.Children)
            {
                Walk(child);
            }
        }
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private static void ClickCenter(AwMountedNodeHandle mounted, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, center,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, center,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in up);
    }
}
