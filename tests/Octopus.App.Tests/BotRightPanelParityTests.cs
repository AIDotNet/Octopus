using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotRightPanelParityTests
{
    private static readonly string[] AllTabSlots =
    [
        "bot-tab-home",
        "bot-tab-channels",
        "bot-tab-connectors",
        "bot-tab-chats",
        "bot-tab-files",
    ];

    [Fact]
    public void AwBotRightPanelView_renders_5_tab_ExplorerTabStrip_warning_NeedsCount_badge_and_TopBarTrailing()
    {
        using var session = AwTestApp.Fresh();
        var bot = CreateSampleBot(needsItems: 2, needsChats: 1);

        var trailingSlot = new Div
        {
            Attributes = { ["data-slot"] = "bot-topbar-trailing-control" },
            Children = { new Text("Close") },
        };

        var panel = new AwBotRightPanelView
        {
            Bot = bot,
            TopBarTrailing = trailingSlot,
        };

        using var handle = session.MountNode(panel, new Size(360, 760));
        var root = handle.Root.RootElement;

        // Top bar container preserves data-slot="bot-right-tabs" and TopBarTrailing.
        var topBar = FindByAttr(root, "data-slot", "bot-right-tabs");
        Assert.NotNull(topBar);
        Assert.NotNull(FindByAttr(topBar!, "data-slot", "explorer-tab-strip"));
        Assert.NotNull(FindByAttr(topBar, "data-slot", "explorer-tab-indicator"));
        Assert.NotNull(FindByAttr(topBar, "data-slot", "bot-topbar-trailing-control"));

        // Exact 5 tabs in Avalonia order: home, channels, connectors, chats, files.
        var tabButtons = CollectTabKeys(topBar);
        Assert.Equal(["home", "channels", "connectors", "chats", "files"], tabButtons);
        foreach (var slot in AllTabSlots)
        {
            Assert.NotNull(FindByAttr(topBar, "data-slot", slot));
        }

        // Home tab renders NeedsCount warning badge (2 work items + 1 chat = 3) in var(--arc-warning).
        Assert.Equal(3, panel.NeedsCount);
        var badgeEl = FindByAttr(topBar, "data-slot", "bot-tab-home-count");
        Assert.NotNull(badgeEl);
        Assert.Equal("3", badgeEl!.TextContent?.Trim());
        Assert.Equal("var(--arc-warning)", badgeEl.GetAttribute("data-badge-color"));

        // Only the active tab label is expanded while inactive tabs stay icon-only.
        AssertOnlyTabLabelExpanded(root, "bot-tab-home");

        // Closed work item has strikethrough class; active work item does not.
        var closedCard = FindByAttr(root, "data-status", "done");
        Assert.NotNull(closedCard);
        var closedTitle = FindByAttr(closedCard!, "data-slot", "bot-workitem-title");
        Assert.NotNull(closedTitle);
        Assert.Contains("closed", closedTitle!.ClassName ?? string.Empty, StringComparison.Ordinal);

        // Switching across all 5 tabs keeps only the active label expanded.
        var sequence = new[]
        {
            ("channels", "bot-tab-channels"),
            ("connectors", "bot-tab-connectors"),
            ("chats", "bot-tab-chats"),
            ("files", "bot-tab-files"),
            ("home", "bot-tab-home"),
        };

        foreach (var (tabKey, slot) in sequence)
        {
            panel.SelectTab(tabKey);
            session.PumpFrames(2);
            Assert.Equal(tabKey, panel.CurrentTab);
            AssertOnlyTabLabelExpanded(root, slot);
            Assert.False(panel.IsStageAnimating);
        }
    }

    [Fact]
    public void AwBotRightPanelView_glides_indicator_pill_and_animates_stage_on_ArcSpring_Settle()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var bot = CreateSampleBot(needsItems: 1, needsChats: 0);

        var panel = new AwBotRightPanelView
        {
            Bot = bot,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };

        using var handle = session.MountNode(panel, new Size(380, 760));
        var strip = panel.TabStrip;
        Assert.NotNull(strip);

        // Initial mount snaps cleanly without animating.
        Assert.False(strip!.IsPillGliding);
        Assert.False(strip.IsLabelAnimating);
        Assert.False(panel.IsStageAnimating);
        Assert.Equal(1.0, strip.GetLabelOpenness("home"), precision: 3);
        Assert.Equal(0.0, strip.GetLabelOpenness("channels"), precision: 3);
        Assert.Equal(0, clock.PendingCount);

        // Switch home -> channels -> connectors -> chats -> files and verify glide + stage motion.
        var targets = new[] { "channels", "connectors", "chats", "files" };
        var previousKey = "home";
        foreach (var nextKey in targets)
        {
            var prevX = strip.IndicatorX;
            panel.SelectTab(nextKey);
            session.PumpFrames(2);

            Assert.True(strip.IsPillGliding, $"Expected pill glide when switching {previousKey} -> {nextKey}.");
            Assert.True(strip.IsLabelAnimating, $"Expected label reveal when switching {previousKey} -> {nextKey}.");
            Assert.True(panel.IsStageAnimating, $"Expected stage entrance animation when switching {previousKey} -> {nextKey}.");
            Assert.True(strip.TargetIndicatorX > prevX, $"Expected pill target X to advance right for {previousKey} -> {nextKey}.");

            // Mid-flight step: indicator is partway through the spring glide.
            AdvanceClock(clock, steps: 6, stepMs: 16);
            session.PumpFrames(1);
            Assert.True(strip.IndicatorX > prevX && strip.IndicatorX < strip.TargetIndicatorX);
            Assert.InRange(strip.GetLabelOpenness(nextKey), 0.05, 0.99);

            // Advance to settlement: pill, labels, and stage settle with zero lingering timers.
            AdvanceClock(clock, steps: 80, stepMs: 16);
            session.PumpFrames(2);
            Assert.False(strip.IsPillGliding);
            Assert.False(strip.IsLabelAnimating);
            Assert.False(panel.IsStageAnimating);
            Assert.Equal(1.0, strip.GetLabelOpenness(nextKey), precision: 2);
            Assert.Equal(0.0, strip.GetLabelOpenness(previousKey), precision: 2);
            Assert.InRange(Math.Abs(strip.IndicatorX - strip.TargetIndicatorX), 0.0, 1.0);
            Assert.Equal(0, clock.PendingCount);

            previousKey = nextKey;
        }

        // Unmounting mid-glide cleans up all scheduled clock timers.
        panel.SelectTab("home");
        session.PumpFrames(1);
        Assert.True(clock.PendingCount > 0);
        handle.Dispose();
        Assert.Equal(0, clock.PendingCount);
    }

    [Fact]
    public void AwBotRightPanelView_empty_state_preserves_top_drag_bar_and_TopBarTrailing_and_hides_zero_badge()
    {
        using var session = AwTestApp.Fresh();

        // 1. Empty state (no bot selected) still mounts flush top bar + TopBarTrailing.
        var emptyPanel = new AwBotRightPanelView
        {
            Bot = null,
            TopBarTrailing = new Div
            {
                Attributes = { ["data-slot"] = "empty-topbar-trailing" },
                Children = { new Text("Close") },
            },
        };

        using (var emptyHandle = session.MountNode(emptyPanel, new Size(340, 680)))
        {
            var root = emptyHandle.Root.RootElement;
            var topBar = FindByAttr(root, "data-slot", "bot-right-tabs");
            Assert.NotNull(topBar);
            Assert.NotNull(FindByAttr(topBar!, "data-slot", "empty-topbar-trailing"));
            Assert.Null(FindByAttr(topBar, "data-slot", "explorer-tab-strip"));
            Assert.NotNull(FindByAttr(root, "data-slot", "bot-right-empty"));
        }

        // 2. Bot with zero needs omits the warning badge on Home tab.
        var calmBot = CreateSampleBot(needsItems: 0, needsChats: 0);
        var calmPanel = new AwBotRightPanelView { Bot = calmBot };
        using (var calmHandle = session.MountNode(calmPanel, new Size(340, 680)))
        {
            Assert.Equal(0, calmPanel.NeedsCount);
            Assert.Null(FindByAttr(calmHandle.Root.RootElement, "data-slot", "bot-tab-home-count"));
        }
    }

    [Theory]
    [InlineData(ArcMotionLevel.Reduced)]
    [InlineData(ArcMotionLevel.Off)]
    public void AwBotRightPanelView_snaps_tab_strip_under_reduced_and_off_motion(ArcMotionLevel level)
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var panel = new AwBotRightPanelView
        {
            Bot = CreateSampleBot(needsItems: 0, needsChats: 0),
            ClockOverride = clock,
            MotionLevelOverride = () => level,
        };

        using var handle = session.MountNode(panel, new Size(360, 720));
        var strip = panel.TabStrip;
        Assert.NotNull(strip);
        var initialX = strip!.IndicatorX;

        panel.SelectTab("chats");
        session.PumpFrames(2);

        Assert.False(strip.IsPillGliding);
        Assert.False(strip.IsLabelAnimating);
        Assert.Equal(0.0, strip.GetLabelOpenness("home"), precision: 3);
        Assert.Equal(1.0, strip.GetLabelOpenness("chats"), precision: 3);
        Assert.True(strip.IndicatorX > initialX);

        if (level == ArcMotionLevel.Reduced)
        {
            // Reduced motion runs 150ms opacity-only stage fade and settles cleanly.
            AdvanceClock(clock, steps: 15, stepMs: 16);
            session.PumpFrames(2);
        }

        Assert.False(panel.IsStageAnimating);
        Assert.Equal(0, clock.PendingCount);
    }

    private static BotDefinition CreateSampleBot(int needsItems, int needsChats)
    {
        var items = new List<BotWorkItem>
        {
            new()
            {
                Id = "wi-done",
                Number = 1,
                Title = "Ship release notes",
                Status = BotWorkItemStatus.Done,
            },
        };

        for (var i = 0; i < needsItems; i++)
        {
            items.Add(new BotWorkItem
            {
                Id = $"wi-need-{i}",
                Number = i + 2,
                Title = $"Approve deployment #{i + 1}",
                Status = BotWorkItemStatus.NeedsYou,
                Question = "Ready to roll out to production?",
            });
        }

        var chats = new List<BotChat>
        {
            new()
            {
                Id = "chat-home",
                Kind = BotChatKind.Home,
                Title = "Home",
                Status = BotChatStatus.Idle,
            },
        };

        for (var i = 0; i < needsChats; i++)
        {
            chats.Add(new BotChat
            {
                Id = $"chat-need-{i}",
                Kind = BotChatKind.Chat,
                Title = $"Pending review #{i + 1}",
                Status = BotChatStatus.NeedsYou,
            });
        }

        return new BotDefinition
        {
            Id = "bot-parity-1",
            Name = "Release Guardian",
            Slug = "release-guardian",
            AgentId = "claude",
            Color = "#5B5BD6",
            Icon = "rocket",
            HomeChatId = "chat-home",
            ActiveChatId = "chat-home",
            Items = items,
            Chats = chats,
        };
    }

    private static void AdvanceClock(ManualUIClock clock, int steps, double stepMs)
    {
        var delta = TimeSpan.FromMilliseconds(stepMs);
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(delta);
        }
    }

    private static void AssertOnlyTabLabelExpanded(Element root, string activeSlot)
    {
        foreach (var slot in AllTabSlots)
        {
            var labelEl = FindByAttr(root, "data-slot", $"{slot}-label");
            Assert.NotNull(labelEl);
            var expectedExpanded = string.Equals(slot, activeSlot, StringComparison.Ordinal);
            Assert.Equal(expectedExpanded ? "true" : "false", labelEl!.GetAttribute("data-expanded"));

            var width = labelEl.GetBoundingRect().Width;
            if (expectedExpanded)
            {
                Assert.True(width > 10.0, $"Expected active tab '{slot}' label clip to have positive width, got {width}.");
            }
            else
            {
                Assert.True(width <= 0.5, $"Expected inactive tab '{slot}' label clip to collapse to 0px, got {width}.");
            }
        }
    }

    private static List<string> CollectTabKeys(Element root)
    {
        var keys = new List<string>();
        Walk(root, keys);
        return keys;

        static void Walk(Element el, List<string> list)
        {
            if (el.GetAttribute("data-tab-key") is { Length: > 0 } key)
            {
                list.Add(key);
            }

            foreach (var child in el.Children)
            {
                Walk(child, list);
            }
        }
    }

    private static Element? FindByAttr(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
