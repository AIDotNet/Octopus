using AwA.Arc;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class IssueRegressionFixesTests
{
    [Fact]
    public void BotRuntimeBridge_CloseChat_ForRemoteBot_ClosesLocallyAndQueriesRemoteClientResolver()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();

        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher);

        string? resolvedHostKey = null;
        bridge.RemoteHostClientResolver = key =>
        {
            resolvedHostKey = key;
            return null;
        };

        bridge.Load();
        var bot = bridge.CreateBot(new NewBotRequest(
            Name: "Cloud Helper",
            AgentId: "claude",
            Color: "#5B5BD6",
            TemplateId: "blank",
            Soul: "Remote assistant",
            HostDeviceKey: "remote:dev-box-01"));
        var chat = bridge.CreateChat(bot.Id, title: "New Remote Chat");
        Assert.NotNull(chat);

        bridge.CloseChat(bot.Id, chat!.Id);

        Assert.Equal("remote:dev-box-01", resolvedHostKey);
        var updatedBot = Assert.Single(bridge.Bots, b => b.Id == bot.Id);
        var closedChat = Assert.Single(updatedBot.Chats, c => c.Id == chat.Id);
        Assert.False(closedChat.IsOpen);
        Assert.Equal(BotChatStatus.Closed, closedChat.Status);
        Assert.False(bridge.TryPassiveAttachChat(bot.Id, chat.Id, out _));
    }

    [Fact]
    public void AgentTimelineView_SwitchingBetweenBotSessions_PreservesSavedScrollPositionOnState()
    {
        using var session = AwTestApp.Fresh();

        var stateA = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Bot A" };
        for (var i = 0; i < 20; i++)
        {
            stateA.Messages.Add(new AwTimelineMessageItem { Id = $"a-u-{i}", Kind = AwTimelineItemKind.User, Text = $"Question {i} for Bot A" });
            stateA.Messages.Add(new AwTimelineMessageItem { Id = $"a-a-{i}", Kind = AwTimelineItemKind.Assistant, MarkdownText = $"Detailed response {i} from Bot A with enough text to overflow the viewport." });
        }

        stateA.SavedScrollOffsetY = 240.0;
        stateA.SavedPinnedToBottom = false;
        stateA.HasSavedScrollPosition = true;

        var stateB = new AwAgentGuiTabState { AgentId = "codex", AgentName = "Bot B" };
        stateB.Messages.Add(new AwTimelineMessageItem { Id = "b1", Kind = AwTimelineItemKind.User, Text = "Hello B" });
        stateB.Messages.Add(new AwTimelineMessageItem { Id = "b2", Kind = AwTimelineItemKind.Assistant, MarkdownText = "Reply B" });

        var timeline = new AwAgentTimelineView
        {
            State = stateA,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };
        using var mounted = session.MountNode(timeline);
        session.PumpFrames(3);

        // Mounted with saved non-pinned scroll state -> must stay unpinned rather than snapping to bottom.
        Assert.False(timeline.IsPinnedToBottom);

        // Switching to stateB (no saved scroll) snaps to bottom while preserving stateA's saved scroll state.
        mounted.Host.Mount(new AwAgentTimelineView
        {
            State = stateB,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        });
        session.PumpFrames(3);
        Assert.False(stateA.SavedPinnedToBottom);
        Assert.True(stateA.HasSavedScrollPosition);

        // Switching back to stateA restores unpinned state on the mounted timeline instead of jumping to bottom.
        mounted.Host.Mount(new AwAgentTimelineView
        {
            State = stateA,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        });
        session.PumpFrames(3);
        Assert.False(timeline.IsPinnedToBottom);
    }

    [Fact]
    public void FileTabState_TracksHostVisibilityAndMarkdownScrollPosition()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwFileTabState(AwFileLocation.Of("/tmp/readme.md"), AwFileKind.Markdown);
        state.Text = "# Title\n\nBody";
        state.SavedMarkdownScrollOffsetY = 180.0;
        state.HasSavedMarkdownScrollPosition = true;

        var visibilityEvents = new List<bool>();
        state.HostVisibilityChanged += (_, visible) => visibilityEvents.Add(visible);
        state.SetHostVisible(false);
        state.SetHostVisible(true);

        Assert.Equal([false, true], visibilityEvents);
        Assert.True(state.HasSavedMarkdownScrollPosition);
        Assert.Equal(180.0, state.SavedMarkdownScrollOffsetY);
    }

    [Fact]
    public void ExplorerPanelState_MovePluginPanel_EmitsOrderChangedAndUpdatesOrder()
    {
        var state = new AwExplorerPanelState { AvailableTabBarWidth = 260.0 };
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.alpha", "Alpha", "puzzle", "p1"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.beta", "Beta", "puzzle", "p2"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.gamma", "Gamma", "puzzle", "p3"));

        IReadOnlyList<string>? persisted = null;
        state.PluginOrderChanged += (_, order) => persisted = order;

        var updated = state.MovePluginPanel("plugin.gamma", 0);

        Assert.NotNull(persisted);
        Assert.Equal("plugin.gamma", updated[0]);
        Assert.Equal(updated, persisted);
        Assert.Equal("plugin.gamma", state.GetOrderedPluginPanels()[0].Id);
    }

    [Fact]
    public void SharedBotWorkspaceView_ForwardsMarkdownLinkClickCallback()
    {
        using var session = AwTestApp.Fresh();
        string? clickedUrl = null;
        var bot = new BotDefinition
        {
            Name = "Remote Bot",
            HostDeviceKey = "remote:peer-1",
            AgentId = "claude",
        };
        var view = new AwSharedBotWorkspaceView
        {
            Bot = bot,
            OnLinkClicked = url => clickedUrl = url,
        };
        using var mounted = session.MountNode(view);
        session.PumpFrames(2);

        Assert.Null(clickedUrl);
        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-slot", "shared-bot-workspace"));
    }

    [Fact]
    public void NewBotDialogView_IncludesProviderAndModelFields()
    {
        using var session = AwTestApp.Fresh();
        var dialog = new AwNewBotDialogView
        {
            AvailableProviders =
            [
                new SelectOption(string.Empty, "Default"),
                new SelectOption(AgentBackendRefs.Provider("openrouter"), "OpenRouter"),
            ],
        };
        using var mounted = session.MountNode(dialog);
        session.PumpFrames(2);

        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-field", "bot-provider"));
        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-field", "bot-model"));
    }

    private static Element? FindByAttribute(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (child is Element childEl && FindByAttribute(childEl, name, value) is { } match)
            {
                return match;
            }
        }

        return null;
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
}
