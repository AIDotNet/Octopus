using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue538BotDelegationTreeTests
{
    [Fact]
    public void Single_level_bot_to_bot_delegation_nests_child_under_caller_with_target_bot_badge()
    {
        using var session = AwTestApp.Fresh();
        var now = DateTimeOffset.UtcNow;

        var botA = new BotDefinition
        {
            Id = "bot-a",
            Name = "Planner Bot",
            Slug = "planner-bot",
            Color = "#5B5BD6",
            IsExpanded = true,
            HomeChatId = "chat-a-home",
            Chats =
            [
                new BotChat
                {
                    Id = "chat-a-home",
                    Kind = BotChatKind.Home,
                    Title = "Release Plan",
                    IsOpen = true,
                    Status = BotChatStatus.Idle,
                    LastActivityAt = now.AddMinutes(-5),
                },
            ],
        };

        var botB = new BotDefinition
        {
            Id = "bot-b",
            Name = "Builder Bot",
            Slug = "builder-bot",
            Color = "#16A34A",
            IsExpanded = true,
            HomeChatId = "chat-b-home",
            Chats =
            [
                new BotChat
                {
                    Id = "chat-b-home",
                    Kind = BotChatKind.Home,
                    Title = "Builder Home",
                    IsOpen = true,
                    Status = BotChatStatus.Idle,
                    LastActivityAt = now.AddMinutes(-10),
                },
                new BotChat
                {
                    Id = "chat-b-delegated",
                    Kind = BotChatKind.Chat,
                    Title = "Run CI Build",
                    ParentChatId = "chat-a-home",
                    IsOpen = true,
                    Status = BotChatStatus.Working,
                    LastActivityAt = now.AddMinutes(-1),
                },
            ],
        };

        var panel = new AwBotPanelView
        {
            Bots = [botA, botB],
            SelectedBotId = botA.Id,
            SelectedChatId = "chat-a-home",
        };

        using var mounted = session.MountNode(panel, new Size(260, 720));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var botANode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-a"));
        var botBNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-b"));

        var parentRow = Assert.IsType<Element>(FindByAttr(botANode, "data-chat-id", "chat-a-home"));
        var delegatedRow = Assert.IsType<Element>(FindByAttr(botANode, "data-chat-id", "chat-b-delegated"));

        // Delegated chat is removed from Bot B's root list and nested under Bot A's calling chat.
        Assert.Null(FindByAttr(botBNode, "data-chat-id", "chat-b-delegated"));
        Assert.NotNull(FindByAttr(botBNode, "data-chat-id", "chat-b-home"));

        Assert.Equal("0", parentRow.GetAttribute("data-depth"));
        Assert.Equal("false", parentRow.GetAttribute("data-delegated"));
        Assert.Equal("bot-a", parentRow.GetAttribute("data-owner-bot-id"));

        Assert.Equal("1", delegatedRow.GetAttribute("data-depth"));
        Assert.Equal("true", delegatedRow.GetAttribute("data-delegated"));
        Assert.Equal("bot-b", delegatedRow.GetAttribute("data-owner-bot-id"));
        Assert.Equal("Builder Bot", delegatedRow.GetAttribute("data-runs-in-bot"));

        Assert.NotNull(FindByAttr(delegatedRow, "data-slot", "bot-chat-delegation-icon"));
        var runsInBadge = Assert.IsType<Element>(FindByAttr(delegatedRow, "data-slot", "bot-chat-runs-in"));
        var expectedRunsInText = AwBotUiHelpers.Format(AppLangResourceKind.BotChatRunsIn, "Builder Bot");
        Assert.Contains(expectedRunsInText, CollectText(runsInBadge), StringComparison.Ordinal);

        // Indentation shifts depth-1 delegated row visually to the right of depth-0 parent.
        var parentRect = parentRow.GetBoundingRect();
        var delegatedRect = delegatedRow.GetBoundingRect();
        Assert.True(
            delegatedRect.X >= parentRect.X + 12f,
            $"Expected delegated row X ({delegatedRect.X}) to be indented right of parent X ({parentRect.X}).");
    }

    [Fact]
    public void Multi_level_delegation_chain_renders_depths_0_1_2_in_order_and_guards_cycles()
    {
        using var session = AwTestApp.Fresh();
        var now = DateTimeOffset.UtcNow;

        var botA = new BotDefinition
        {
            Id = "bot-a",
            Name = "Coordinator",
            Slug = "coordinator",
            IsExpanded = true,
            HomeChatId = "chat-a",
            Chats =
            [
                new BotChat
                {
                    Id = "chat-a",
                    Kind = BotChatKind.Home,
                    Title = "Top Goal",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-10),
                },
            ],
        };

        var botB = new BotDefinition
        {
            Id = "bot-b",
            Name = "Reviewer",
            Slug = "reviewer",
            IsExpanded = true,
            Chats =
            [
                new BotChat
                {
                    Id = "chat-b-older",
                    Kind = BotChatKind.Chat,
                    Title = "Older Sibling",
                    ParentChatId = "chat-a",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-8),
                },
                new BotChat
                {
                    Id = "chat-b-newer",
                    Kind = BotChatKind.Chat,
                    Title = "Newer Sibling",
                    ParentChatId = "chat-a",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-2),
                },
            ],
        };

        var botC = new BotDefinition
        {
            Id = "bot-c",
            Name = "Tester",
            Slug = "tester",
            IsExpanded = true,
            Chats =
            [
                new BotChat
                {
                    Id = "chat-c",
                    Kind = BotChatKind.Chat,
                    Title = "Run Smoke Suite",
                    ParentChatId = "chat-b-newer",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-1),
                },
            ],
        };

        var panel = new AwBotPanelView
        {
            Bots = [botA, botB, botC],
            SelectedBotId = botA.Id,
            SelectedChatId = "chat-a",
        };

        using (var mounted = session.MountNode(panel, new Size(280, 760)))
        {
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;

            var botANode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-a"));
            var botBNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-b"));
            var botCNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-c"));

            var rowsUnderA = FindAllWithAttr(botANode, "data-chat-id");
            var chatOrder = rowsUnderA.Select(static el => (
                Id: el.GetAttribute("data-chat-id"),
                Depth: el.GetAttribute("data-depth"),
                Owner: el.GetAttribute("data-owner-bot-id"),
                RunsIn: el.GetAttribute("data-runs-in-bot"))).ToList();

            Assert.Equal(4, chatOrder.Count);
            Assert.Equal(("chat-a", "0", "bot-a", ""), chatOrder[0]);
            Assert.Equal(("chat-b-newer", "1", "bot-b", "Reviewer"), chatOrder[1]);
            Assert.Equal(("chat-c", "2", "bot-c", "Tester"), chatOrder[2]);
            Assert.Equal(("chat-b-older", "1", "bot-b", "Reviewer"), chatOrder[3]);

            // Nested chats are not duplicated at Bot B or Bot C root levels.
            Assert.Empty(FindAllWithAttr(botBNode, "data-chat-id"));
            Assert.Empty(FindAllWithAttr(botCNode, "data-chat-id"));

            // Multi-level indentation scales with depth.
            var x0 = rowsUnderA[0].GetBoundingRect().X;
            var x1 = rowsUnderA[1].GetBoundingRect().X;
            var x2 = rowsUnderA[2].GetBoundingRect().X;
            Assert.True(x1 > x0 + 10f, $"Expected depth 1 ({x1}) > depth 0 ({x0}).");
            Assert.True(x2 > x1 + 10f, $"Expected depth 2 ({x2}) > depth 1 ({x1}).");
        }

        // Cycles (self-loop and 2-node loop) must never hang or drop chats.
        var cyclicBot = new BotDefinition
        {
            Id = "bot-cycle",
            Name = "Cycle Guard",
            Slug = "cycle-guard",
            IsExpanded = true,
            Chats =
            [
                new BotChat { Id = "chat-self", Title = "Self Loop", ParentChatId = "chat-self", IsOpen = true },
                new BotChat { Id = "chat-loop-1", Title = "Loop 1", ParentChatId = "chat-loop-2", IsOpen = true },
                new BotChat { Id = "chat-loop-2", Title = "Loop 2", ParentChatId = "chat-loop-1", IsOpen = true },
            ],
        };

        using var cyclicMounted = session.MountNode(new AwBotPanelView { Bots = [cyclicBot] }, new Size(260, 500));
        session.PumpFrames(2);
        var cyclicRoot = cyclicMounted.Root.RootElement;
        var cyclicRows = FindAllWithAttr(cyclicRoot, "data-chat-id");
        Assert.Equal(3, cyclicRows.Count);
        Assert.NotNull(FindByAttr(cyclicRoot, "data-chat-id", "chat-self"));
        Assert.NotNull(FindByAttr(cyclicRoot, "data-chat-id", "chat-loop-1"));
        Assert.NotNull(FindByAttr(cyclicRoot, "data-chat-id", "chat-loop-2"));
    }

    [Fact]
    public void Clicking_selecting_and_closing_delegated_chat_target_owner_bot_and_activate_owner_in_workspace()
    {
        using var session = AwTestApp.Fresh();
        var now = DateTimeOffset.UtcNow;

        var botA = new BotDefinition
        {
            Id = "bot-a",
            Name = "Architect",
            Slug = "architect",
            IsExpanded = true,
            HomeChatId = "chat-a-home",
            ActiveChatId = "chat-a-home",
            Chats =
            [
                new BotChat
                {
                    Id = "chat-a-home",
                    Kind = BotChatKind.Home,
                    Title = "Design Spec",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-5),
                },
            ],
        };

        var botB = new BotDefinition
        {
            Id = "bot-b",
            Name = "Implementer",
            Slug = "implementer",
            IsExpanded = true,
            HomeChatId = "chat-b-home",
            ActiveChatId = "chat-b-home",
            Chats =
            [
                new BotChat
                {
                    Id = "chat-b-home",
                    Kind = BotChatKind.Home,
                    Title = "Implementer Home",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-9),
                },
                new BotChat
                {
                    Id = "chat-b-child",
                    Kind = BotChatKind.Chat,
                    Title = "Patch Sidebar",
                    ParentChatId = "chat-a-home",
                    IsOpen = true,
                    LastActivityAt = now.AddMinutes(-1),
                },
            ],
        };

        (string BotId, string ChatId)? selectedCall = null;
        (string BotId, string ChatId)? closedCall = null;

        var panel = new AwBotPanelView
        {
            Bots = [botA, botB],
            SelectedBotId = botB.Id,
            SelectedChatId = "chat-b-child",
            OnSelectChat = (botId, chatId) => selectedCall = (botId, chatId),
            OnCloseChat = (botId, chatId) => closedCall = (botId, chatId),
        };

        using (var mounted = session.MountNode(panel, new Size(260, 720)))
        {
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;
            var botANode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-a"));
            var delegatedRow = Assert.IsType<Element>(FindByAttr(botANode, "data-chat-id", "chat-b-child"));

            // Selection highlights delegated row when (SelectedBotId, SelectedChatId) matches (owner.Id, chat.Id).
            Assert.Contains("selected", delegatedRow.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);

            // Clicking the delegated row targets (botB.Id, childChat.Id), never (botA.Id, childChat.Id).
            var trigger = Assert.IsType<Element>(FindByAttr(delegatedRow, "data-slot", "bot-chat-row-trigger"));
            ClickCenter(mounted, trigger);
            session.PumpFrames(1);
            Assert.Equal(("bot-b", "chat-b-child"), selectedCall);

            // Clicking the close action on the delegated row also targets (botB.Id, childChat.Id).
            var closeBtn = Assert.IsType<Element>(FindByAttr(delegatedRow, "data-action", "close-bot-chat"));
            ClickCenter(mounted, closeBtn);
            session.PumpFrames(1);
            Assert.Equal(("bot-b", "chat-b-child"), closedCall);
        }

        // End-to-end inside AwBotsWorkspaceView: clicking Bot B's delegated chat under Bot A activates Bot B's detail view.
        var workspace = new AwBotsWorkspaceView { InitialBots = [botA, botB] };
        using var wsMounted = session.MountNode(workspace, new Size(1240, 800));
        session.PumpFrames(2);
        var wsRoot = wsMounted.Root.RootElement;

        var detailBefore = Assert.IsType<Element>(FindByAttr(wsRoot, "data-slot", "bot-detail-view"));
        Assert.Equal("bot-a", detailBefore.GetAttribute("data-bot-id"));

        var botANodeInWs = Assert.IsType<Element>(FindByAttr(wsRoot, "data-bot-id", "bot-a"));
        var delegatedInWs = Assert.IsType<Element>(FindByAttr(botANodeInWs, "data-chat-id", "chat-b-child"));
        var wsTrigger = Assert.IsType<Element>(FindByAttr(delegatedInWs, "data-slot", "bot-chat-row-trigger"));
        ClickCenter(wsMounted, wsTrigger);
        session.PumpFrames(2);

        var detailAfter = Assert.IsType<Element>(FindByAttr(wsRoot, "data-slot", "bot-detail-view"));
        Assert.Equal("bot-b", detailAfter.GetAttribute("data-bot-id"));
        Assert.Equal("chat-b-child", botB.ActiveChatId);
    }

    [Fact]
    public void Orphan_parent_chat_id_when_parent_closed_or_missing_stays_visible_at_owner_root()
    {
        using var session = AwTestApp.Fresh();
        var now = DateTimeOffset.UtcNow;

        var botA = new BotDefinition
        {
            Id = "bot-a",
            Name = "Caller Bot",
            Slug = "caller-bot",
            IsExpanded = true,
            Chats =
            [
                new BotChat
                {
                    Id = "chat-a-closed",
                    Kind = BotChatKind.Chat,
                    Title = "Closed Caller",
                    IsOpen = false,
                    Status = BotChatStatus.Closed,
                    ClosedAt = now.AddMinutes(-3),
                    LastActivityAt = now.AddMinutes(-3),
                },
            ],
        };

        var botB = new BotDefinition
        {
            Id = "bot-b",
            Name = "Worker Bot",
            Slug = "worker-bot",
            IsExpanded = true,
            Chats =
            [
                new BotChat
                {
                    Id = "chat-b-closed-parent",
                    Kind = BotChatKind.Chat,
                    Title = "Parent Was Closed",
                    ParentChatId = "chat-a-closed",
                    IsOpen = true,
                    Status = BotChatStatus.Idle,
                    LastActivityAt = now.AddMinutes(-2),
                },
                new BotChat
                {
                    Id = "chat-b-missing-parent",
                    Kind = BotChatKind.Chat,
                    Title = "Parent Missing",
                    ParentChatId = "chat-nonexistent",
                    IsOpen = true,
                    Status = BotChatStatus.Idle,
                    LastActivityAt = now.AddMinutes(-1),
                },
            ],
        };

        var panel = new AwBotPanelView { Bots = [botA, botB] };
        using var mounted = session.MountNode(panel, new Size(260, 720));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var botANode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-a"));
        var botBNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-b"));

        Assert.Null(FindByAttr(botANode, "data-chat-id", "chat-a-closed"));

        var fromClosedParent = Assert.IsType<Element>(FindByAttr(botBNode, "data-chat-id", "chat-b-closed-parent"));
        Assert.Equal("0", fromClosedParent.GetAttribute("data-depth"));
        Assert.Equal("false", fromClosedParent.GetAttribute("data-delegated"));
        Assert.Equal("bot-b", fromClosedParent.GetAttribute("data-owner-bot-id"));

        var fromMissingParent = Assert.IsType<Element>(FindByAttr(botBNode, "data-chat-id", "chat-b-missing-parent"));
        Assert.Equal("0", fromMissingParent.GetAttribute("data-depth"));
        Assert.Equal("false", fromMissingParent.GetAttribute("data-delegated"));
        Assert.Equal("bot-b", fromMissingParent.GetAttribute("data-owner-bot-id"));
    }

    [Fact]
    public async Task Remote_bot_snapshot_preserves_parent_chat_id_and_selects_delegated_owner_via_bridge()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();
        sidebar.SetDevices(
            [
                new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("cloud-1", "Octopus Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
            ],
            activeDeviceId: "cloud-1");

        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher);
        bridge.Load();

        var now = DateTimeOffset.UtcNow;
        bridge.RemoteBotsFetcher = (_, _) =>
        {
            IReadOnlyList<BotMessage> remoteBots =
            [
                new BotMessage
                {
                    Id = "remote-bot-a",
                    Name = "Cloud Planner",
                    Slug = "cloud-planner",
                    AgentId = "claude",
                    Color = "#5B5BD6",
                    HomeChatId = "remote-chat-a",
                    Chats =
                    [
                        new BotChatMessage
                        {
                            Id = "remote-chat-a",
                            BotId = "remote-bot-a",
                            Kind = "home",
                            Title = "Cloud Plan",
                            IsOpen = true,
                            LastActivityAt = now.AddMinutes(-5),
                        },
                    ],
                },
                new BotMessage
                {
                    Id = "remote-bot-b",
                    Name = "Cloud Runner",
                    Slug = "cloud-runner",
                    AgentId = "codex",
                    Color = "#0EA5E9",
                    HomeChatId = "remote-chat-b-home",
                    Chats =
                    [
                        new BotChatMessage
                        {
                            Id = "remote-chat-b-home",
                            BotId = "remote-bot-b",
                            Kind = "home",
                            Title = "Runner Home",
                            IsOpen = true,
                            LastActivityAt = now.AddMinutes(-8),
                        },
                        new BotChatMessage
                        {
                            Id = "remote-chat-b-sub",
                            BotId = "remote-bot-b",
                            Kind = "chat",
                            Title = "Deploy Worker",
                            ParentChatId = "remote-chat-a",
                            DelegatedFromBotId = "remote-bot-a",
                            DelegatedFromBotName = "Cloud Planner",
                            DelegatedFromChatId = "remote-chat-a",
                            IsOpen = true,
                            LastActivityAt = now.AddMinutes(-1),
                        },
                    ],
                },
            ];
            return Task.FromResult(remoteBots);
        };

        bridge.SetActiveDevice("remote:cloud-1", "Octopus Cloud", isCloud: true);
        var synced = await bridge.SyncActiveRemoteHostAsync(ct);
        Assert.True(synced);

        var mappedRunner = Assert.Single(bridge.Bots, static b => b.Id == "remote-bot-b");
        var mappedDelegated = Assert.Single(mappedRunner.Chats, static c => c.Id == "remote-chat-b-sub");
        Assert.Equal("remote-chat-a", mappedDelegated.ParentChatId);
        Assert.Equal("remote-bot-a", mappedDelegated.DelegatedFromBotId);

        var panel = new AwBotPanelView { Bridge = bridge };
        using var mounted = session.MountNode(panel, new Size(260, 720));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var plannerNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "remote-bot-a"));
        var runnerNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "remote-bot-b"));

        var nestedRow = Assert.IsType<Element>(FindByAttr(plannerNode, "data-chat-id", "remote-chat-b-sub"));
        Assert.Null(FindByAttr(runnerNode, "data-chat-id", "remote-chat-b-sub"));
        Assert.Equal("1", nestedRow.GetAttribute("data-depth"));
        Assert.Equal("remote-bot-b", nestedRow.GetAttribute("data-owner-bot-id"));
        Assert.Equal("Cloud Runner", nestedRow.GetAttribute("data-runs-in-bot"));

        var trigger = Assert.IsType<Element>(FindByAttr(nestedRow, "data-slot", "bot-chat-row-trigger"));
        ClickCenter(mounted, trigger);
        session.PumpFrames(2);

        Assert.Equal("remote-bot-b", bridge.SelectedBotId);
        Assert.Equal("remote-chat-b-sub", bridge.SelectedChatId);
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var hit = FindByAttr(child, attr, value);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    private static List<Element> FindAllWithAttr(Element root, string attr)
    {
        var results = new List<Element>();
        CollectWithAttr(root, attr, results);
        return results;
    }

    private static void CollectWithAttr(Element node, string attr, List<Element> results)
    {
        if (!string.IsNullOrEmpty(node.GetAttribute(attr)))
        {
            results.Add(node);
        }

        foreach (var child in node.Children)
        {
            CollectWithAttr(child, attr, results);
        }
    }

    private static string CollectText(Element root)
    {
        var parts = new List<string>();
        CollectTextRecursive(root, parts);
        return string.Join(" ", parts);
    }

    private static void CollectTextRecursive(Element node, List<string> parts)
    {
        if (node is TextElement text && !string.IsNullOrWhiteSpace(text.Content))
        {
            parts.Add(text.Content);
        }
        else if (node.Children.Count == 0 && !string.IsNullOrWhiteSpace(node.TextContent))
        {
            parts.Add(node.TextContent);
        }

        foreach (var child in node.Children)
        {
            CollectTextRecursive(child, parts);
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
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in up);
    }
}
