using AwAUI;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotsTests
{
    [Fact]
    public async Task BotsTab_AggregatesCrossHostBots_ResolvesApprovals_AndHandlesDeepLinkImport()
    {
        using var phone = new Phone();
        var hostsPage = phone.Top<HostsPage>();
        var hostsVm = Assert.IsType<HostsViewModel>(hostsPage.Model());

        // Switch to the dedicated Bots tab (Scheme A 4-tab bar)
        hostsVm.SelectedTab = HostsViewModel.TabBots;
        Assert.True(hostsVm.IsBotsTab);
        Assert.Equal(2, hostsVm.Bots.TotalBotCount);
        Assert.True(hostsVm.Bots.TotalNeedsCount >= 1);
        Assert.Contains("(", hostsVm.BotsTabLabel);

        // 西瓜 card is expanded with pending work item & embedded active chats
        var xiguaCard = hostsVm.Bots.VisibleBots.Single(c => c.Name == "西瓜");
        Assert.True(xiguaCard.IsExpanded);
        Assert.True(xiguaCard.HasPendingWorkItems);
        Assert.Equal(3, xiguaCard.ActiveChats.Count);

        // 1-tap inline approval resolves the pending work item
        var itemVm = xiguaCard.PendingWorkItems[0];
        await itemVm.Options[0].ChooseCommand.ExecuteAsync(null);
        Assert.Equal(0, hostsVm.Bots.TotalNeedsCount);

        // Filter by working bots
        hostsVm.Bots.SelectFilterWorkingCommand.Execute(null);
        Assert.NotEmpty(hostsVm.Bots.VisibleBots);
        hostsVm.Bots.SelectFilterAllCommand.Execute(null);

        // Create a new Bot via sheet command -> navigates to BotDetailPage
        hostsVm.Bots.OpenNewBotCommand.Execute(null);
        hostsVm.Bots.NewBotName = "测试助手";
        await hostsVm.Bots.ConfirmCreateBotCommand.ExecuteAsync(null);
        Assert.Equal(3, hostsVm.Bots.TotalBotCount);
        Assert.IsType<BotDetailPage>(phone.Shell.Top);

        // Deep-link octopus://bot/import opens Bots tab & pre-fills Import Sheet
        phone.Shell.HandleDeepLink(new Uri("octopus://bot/import?data=demo-test"));
        Assert.IsType<HostsPage>(phone.Shell.Top);
        Assert.Equal(HostsViewModel.TabBots, hostsVm.SelectedTab);
        Assert.True(hostsVm.Bots.IsImportOpen);
        Assert.Equal("octopus://bot/import?data=demo-test", hostsVm.Bots.ImportLink);

        await hostsVm.Bots.ConfirmImportBotCommand.ExecuteAsync(null);
        Assert.Equal(4, hostsVm.Bots.TotalBotCount);
        Assert.IsType<BotDetailPage>(phone.Shell.Top);
    }

    [Fact]
    public async Task BotConnectors_AddLuckinWithTokenFromThePhone_AndForgetTheTokenAfterwards()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        phone.Shell.ShowBot(bot, BotDetailTab.Connectors);
        var vm = Assert.IsType<BotDetailViewModel>(phone.Top<BotDetailPage>().Model());

        vm.OpenAddConnectorCommand.Execute(null);
        Assert.True(vm.IsAddConnectorOpen);
        // OAuth-only apps need a sign-in on the computer, so the phone only offers token / key / no-auth ones.
        var luckin = Octopus.Core.Bots.BotCatalog.ConnectorApps.Where(a => a.AuthMode != "oauth" && !string.IsNullOrWhiteSpace(a.McpUrl))
            .Select((a, i) => (a.Id, Index: i)).Single(a => a.Id == "luckin").Index;
        vm.SelectedConnectorAppIndex = luckin;
        Assert.True(vm.ShowConnectorToken);
        Assert.False(vm.CanSaveConnector);

        vm.ConnectorToken = "secret-token";
        Assert.True(vm.CanSaveConnector);
        await vm.SaveConnectorCommand.ExecuteAsync(null);

        var connector = Assert.Single(bot.Connectors, c => c.AppId == "luckin");
        Assert.True(connector.HasSecret);
        Assert.True(connector.Enabled);
        Assert.False(vm.IsAddConnectorOpen);
        Assert.Equal("", vm.ConnectorToken);
    }

    [Fact]
    public async Task BotConnectors_TappingAConnectedRow_ReopensItsTokenSheet()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        await phone.Workspace.ConfigureBotConnectorAsync(bot, "luckin", null, "t1", TestContext.Current.CancellationToken);
        phone.Shell.ShowBot(bot, BotDetailTab.Connectors);
        var vm = Assert.IsType<BotDetailViewModel>(phone.Top<BotDetailPage>().Model());
        var row = Assert.Single(vm.Connectors, c => c.Connector.AppId == "luckin");

        Assert.True(row.CanEdit);
        row.EditCommand.Execute(null);

        Assert.True(vm.IsAddConnectorOpen);
        Assert.True(vm.IsConnectorConfigStep);
        Assert.False(vm.CanReturnToConnectorCatalog);
        Assert.True(vm.ShowConnectorToken);
        Assert.Contains("luckin", Octopus.Core.Bots.BotCatalog.ConnectorApps.Select(a => a.Id));
        Assert.False(vm.CanSaveConnector);
    }

    [Fact]
    public async Task BotConnectors_RewrittenTwoStepCatalog_SupportsSearchCategoryFilterApiKeyAndBrandIcons()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        phone.Shell.ShowBot(bot, BotDetailTab.Connectors);
        var vm = Assert.IsType<BotDetailViewModel>(phone.Top<BotDetailPage>().Model());

        // Shared desktop brand icons load inside Octopus.Mobile.
        Assert.True(Octopus.App.Common.Icons.ConnectorIconStore.Instance.Contains("github"));
        Assert.True(Octopus.App.Common.Icons.ConnectorIconStore.Instance.Contains("amap"));
        Assert.True(Octopus.App.Common.Icons.ConnectorIconStore.Instance.Contains("luckin"));
        Assert.True(Octopus.App.Common.Icons.ConnectorIconStore.Instance.Contains("context7"));

        // Step 1: opening Add Connector starts in the catalog view.
        vm.OpenAddConnectorCommand.Execute(null);
        Assert.True(vm.IsAddConnectorOpen);
        Assert.True(vm.IsConnectorCatalogStep);
        Assert.False(vm.IsConnectorConfigStep);
        Assert.True(vm.ConnectorCategories.Count >= 4);
        var totalApps = vm.FilteredConnectorApps.Count;
        Assert.True(totalApps >= 9);

        // Category filter narrows the catalog to map connectors.
        var mapsCat = Assert.Single(vm.ConnectorCategories, c => c.Id == "maps");
        mapsCat.SelectCommand.Execute(null);
        Assert.Equal(3, vm.FilteredConnectorApps.Count);
        Assert.All(vm.FilteredConnectorApps, item => Assert.Equal("maps", item.CategoryId));

        // Search narrows further and handles no-match + clear filters cleanly.
        vm.ConnectorSearchQuery = "amap";
        var amapItem = Assert.Single(vm.FilteredConnectorApps);
        Assert.Equal("amap", amapItem.AppId);
        Assert.False(vm.HasNoConnectorResults);

        vm.ConnectorSearchQuery = "__no_connector_matches__";
        Assert.Empty(vm.FilteredConnectorApps);
        Assert.True(vm.HasNoConnectorResults);
        Assert.True(vm.HasActiveConnectorFilter);

        vm.ClearConnectorFiltersCommand.Execute(null);
        Assert.Equal(totalApps, vm.FilteredConnectorApps.Count);
        Assert.False(vm.HasNoConnectorResults);
        Assert.False(vm.HasActiveConnectorFilter);

        // Step 2: selecting an API-key connector (AMap) asks ONLY for its API Key, not an extra Bearer token.
        var amapCard = Assert.Single(vm.FilteredConnectorApps, a => a.AppId == "amap");
        amapCard.SelectCommand.Execute(null);
        Assert.True(vm.IsConnectorConfigStep);
        Assert.False(vm.IsConnectorCatalogStep);
        Assert.True(vm.CanReturnToConnectorCatalog);
        Assert.True(vm.IsConnectorApiKeyMode);
        Assert.True(vm.ShowConnectorVariable);
        Assert.True(vm.ShowConnectorVariableAsSecret);
        Assert.False(vm.ShowConnectorToken);
        Assert.False(vm.CanSaveConnector);

        // Official token/key console link raises OpenUrlRequested.
        string? openedUrl = null;
        vm.OpenUrlRequested += url => openedUrl = url;
        Assert.True(vm.HasSelectedConnectorTokenUrl);
        vm.OpenConnectorTokenUrlCommand.Execute(null);
        Assert.Equal("https://console.amap.com/dev/key/app", openedUrl);

        // Secret visibility toggle and endpoint masking work as expected.
        Assert.Equal('•', vm.ConnectorSecretPasswordChar);
        vm.ToggleConnectorSecretVisibilityCommand.Execute(null);
        Assert.Equal('\0', vm.ConnectorSecretPasswordChar);

        vm.ConnectorVariable = "amap-secret-key-999";
        Assert.True(vm.CanSaveConnector);
        Assert.DoesNotContain("amap-secret-key-999", vm.SelectedConnectorEndpointPreview, StringComparison.Ordinal);
        Assert.Contains("••••••", vm.SelectedConnectorEndpointPreview, StringComparison.Ordinal);

        // Returning to Step 1 clears entered secret state.
        vm.BackToConnectorCatalogCommand.Execute(null);
        Assert.True(vm.IsConnectorCatalogStep);
        Assert.Equal("", vm.ConnectorVariable);
        Assert.Equal('•', vm.ConnectorSecretPasswordChar);

        // Re-select AMap, save, and verify masked URL in the list + secret cleared on close.
        Assert.Single(vm.FilteredConnectorApps, a => a.AppId == "amap").SelectCommand.Execute(null);
        vm.ConnectorVariable = "amap-secret-key-999";
        await vm.SaveConnectorCommand.ExecuteAsync(null);

        Assert.False(vm.IsAddConnectorOpen);
        Assert.Equal("", vm.ConnectorVariable);
        var saved = Assert.Single(bot.Connectors, c => c.AppId == "amap");
        Assert.True(saved.Enabled);
        var row = Assert.Single(vm.Connectors, r => r.AppId == "amap");
        Assert.True(row.IsConfigured);
        Assert.DoesNotContain("amap-secret-key-999", row.Url, StringComparison.Ordinal);
        Assert.Contains("••••••", row.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BotConnectors_NoAuthConnector_CanBeEnabledInOneTap()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        phone.Shell.ShowBot(bot, BotDetailTab.Connectors);
        var vm = Assert.IsType<BotDetailViewModel>(phone.Top<BotDetailPage>().Model());

        vm.OpenAddConnectorCommand.Execute(null);
        var context7 = Assert.Single(vm.FilteredConnectorApps, a => a.AppId == "context7");
        Assert.True(context7.IsNoAuth);

        context7.SelectCommand.Execute(null);
        Assert.True(vm.IsConnectorConfigStep);
        Assert.True(vm.IsConnectorNoAuth);
        Assert.False(vm.ShowConnectorToken);
        Assert.False(vm.ShowConnectorVariable);
        Assert.False(vm.RequiresConnectorSecret);
        Assert.True(vm.CanSaveConnector);

        await vm.SaveConnectorCommand.ExecuteAsync(null);
        Assert.False(vm.IsAddConnectorOpen);
        var saved = Assert.Single(bot.Connectors, c => c.AppId == "context7");
        Assert.True(saved.Enabled);
    }

    [Fact]
    public async Task BotDetailPage_FullSessionLifecycle_Connectors_AndSettingsWork()
    {
        using var phone = new Phone();
        var xigua = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");

        phone.Shell.ShowBot(xigua, BotDetailTab.Sessions);
        var page = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(page.Model());

        // Initial sessions: 3 active + 1 closed history
        Assert.True(vm.IsSessionsTab);
        Assert.Equal(3, vm.ActiveChats.Count);
        Assert.Single(vm.ClosedChats);

        // Create a new sub-chat -> opens session page
        vm.OpenNewChatCommand.Execute(null);
        vm.NewChatTitle = "排查移动重连";
        await vm.ConfirmCreateChatCommand.ExecuteAsync(null);
        Assert.Equal(4, xigua.Chats.Count(c => c.IsOpen));
        phone.Shell.Back();

        // Rename the created chat
        var created = xigua.Chats.Single(c => c.Title == "排查移动重连");
        vm.ActiveChats.Single(c => c.Chat.Id == created.Id).OpenMenuCommand.Execute(null);
        Assert.True(vm.IsChatMenuOpen);
        Assert.True(vm.MenuChatCanDelete);
        vm.StartRenameMenuChatCommand.Execute(null);
        vm.RenameTitle = "重连修复记录";
        await vm.ConfirmRenameChatCommand.ExecuteAsync(null);
        Assert.Equal("重连修复记录", created.Title);

        // Close chat -> moves from ActiveChats to ClosedChats (preserving history)
        vm.ActiveChats.Single(c => c.Chat.Id == created.Id).OpenMenuCommand.Execute(null);
        await vm.CloseMenuChatCommand.ExecuteAsync(null);
        Assert.False(created.IsOpen);
        Assert.Equal(2, vm.ClosedChats.Count);

        // Reopen from ClosedChats -> moves back to ActiveChats
        await vm.ClosedChats.Single(c => c.Chat.Id == created.Id).ReopenCommand.ExecuteAsync(null);
        Assert.True(created.IsOpen);
        phone.Shell.Back();

        // Delete non-Home chat
        vm.ActiveChats.Single(c => c.Chat.Id == created.Id).OpenMenuCommand.Execute(null);
        await vm.DeleteMenuChatCommand.ExecuteAsync(null);
        Assert.DoesNotContain(xigua.Chats, c => c.Id == created.Id);

        // Connectors tab: toggle Remote MCP switch
        vm.SelectedTab = (int)BotDetailTab.Connectors;
        Assert.True(vm.IsConnectorsTab);
        var gh = vm.Connectors.Single(c => c.Connector.AppId == "github");
        gh.IsEnabled = false;
        Phone.Settle(20);
        Assert.False(gh.Connector.Enabled);

        // Settings tab: toggle look-around & memory maintenance
        vm.SelectedTab = (int)BotDetailTab.Settings;
        Assert.True(vm.IsSettingsTab);
        vm.LookAroundEnabled = false;
        vm.TidyUpMemoryEnabled = false;
        Phone.Settle(20);
        Assert.False(xigua.LookAroundEnabled);
        Assert.False(xigua.TidyUpMemoryEnabled);
    }

    [Fact]
    public async Task BotSettings_CanSwitchDefaultAgentWithoutRewritingPreviousHome()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var original = bot.Chats.Single(c => c.Id == bot.HomeChatId);
        var originalAgent = original.AgentId;
        phone.Shell.ShowBot(bot, BotDetailTab.Settings);
        var settings = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(settings.Model());
        var originalOption = bot.Host.Agents.Single(a => a.Id == bot.AgentId);
        var choice = bot.Host.Agents.Select((a, i) => (a.Id, Index: i)).First(a => a.Id != bot.AgentId);
        Assert.True(vm.CanSelectDefaultAgent);
        var screen = phone.Screen;
        Assert.True(Phone.Until(() => screen.WithinFind("DefaultAgentRow", originalOption.Name) is not null));
        screen.Press("DefaultAgentRow");
        Assert.True(Phone.Until(() => vm.IsDefaultAgentPickerOpen));
        screen.TapWhenReady(() => screen.Find("DefaultAgentOptions")?.WithClass("lbi").ElementAtOrDefault(choice.Index));
        Assert.True(Phone.Until(() => vm.SelectedDefaultAgentIndex == choice.Index));
        Assert.Equal(originalOption.Id, bot.AgentId); // Choosing does not write before Save.
        screen.Press("SaveDefaultAgentButton");

        Assert.True(Phone.Until(() => bot.AgentId == choice.Id));
        var home = Assert.Single(bot.Chats, c => c.IsHome);
        Assert.Equal(bot.HomeChatId, home.Id);
        Assert.Equal(choice.Id, home.ToRemoteSession().AgentId);
        Assert.NotEqual(original.Id, home.Id);
        Assert.Contains(original, bot.Chats);
        Assert.Equal(originalAgent, original.AgentId);
        Assert.False(original.IsHome);
        Assert.Null(vm.ErrorMessage);
        vm.SelectedTab = (int)BotDetailTab.Sessions;
        Assert.Equal(home.Id, vm.ActiveChats[0].Chat.Id);
        await vm.ActiveChats[0].OpenCommand.ExecuteAsync(null);
        var page = phone.Top<Octopus.Mobile.Conversations.ConversationPage>();
        var conversation = Assert.IsType<Octopus.Mobile.Conversations.ConversationViewModel>(page.Model());
        Assert.Equal(home.Id, conversation.Session.Id);
        Assert.Equal(choice.Id, conversation.Session.AgentId);
    }

    [Fact]
    public void BotSettings_ShowsSavedAgentWhileHostCatalogIsUnavailable()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var savedId = bot.AgentId;
        bot.Host.Agents = [];
        phone.Shell.ShowBot(bot, BotDetailTab.Settings);
        var settings = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(settings.Model());
        Assert.True(Phone.Until(() => phone.Screen.WithinFind("DefaultAgentRow", savedId) is not null));
        Assert.False(vm.CanSelectDefaultAgent);
        Assert.False(vm.IsDefaultAgentPickerOpen);
    }

    [Fact]
    public void BotSettings_ScrollsLongModelMenuAndSavesOrClearsTheSelectedModel()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        bot.CanEditDefaultModel = true;
        var models = Enumerable.Range(1, 50).Select(i => $"Model {i:D2}").ToArray();
        bot.Host.Agents = bot.Host.Agents.Select(a => a.Id == bot.AgentId ? a with { Models = models } : a).ToArray();
        phone.Shell.ShowBot(bot, BotDetailTab.Settings);
        var page = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(page.Model());
        var screen = phone.Screen;
        Phone.Settle(400);
        screen.Press("DefaultAgentRow");
        Assert.True(Phone.Until(() => vm.IsDefaultAgentPickerOpen));
        Assert.False(page.IsModelMenuOpen);
        Assert.NotNull(screen.WithinFind("DefaultModelButton", vm.DefaultModelNames[vm.SelectedDefaultModelIndex]));
        screen.Press("DefaultModelButton");
        SelectModel(models.Length);
        Assert.Null(bot.DefaultModelId);
        screen.Press("SaveDefaultAgentButton");
        Assert.True(Phone.Until(() => bot.DefaultModelId is not null));
        Assert.Equal(bot.AgentId + "/" + models[^1], bot.DefaultModelId);
        Assert.Equal(bot.DefaultModelId, vm.DefaultModelSummary);

        screen.Press("DefaultAgentRow");
        Assert.True(Phone.Until(() => vm.IsDefaultAgentPickerOpen && vm.SelectedDefaultModelIndex == models.Length));
        screen.Press("DefaultModelButton");
        Assert.True(Phone.Until(() => page.IsModelMenuOpen));
        Assert.True(phone.Shell.HandleBackRequest());
        Assert.False(page.IsModelMenuOpen);
        Assert.True(vm.IsDefaultAgentPickerOpen);
        screen.Press("DefaultModelButton");
        SelectModel(0);
        screen.Press("SaveDefaultAgentButton");
        Assert.True(Phone.Until(() => bot.DefaultModelId is null));
        Assert.Null(vm.ErrorMessage);

        void SelectModel(int index)
        {
            Assert.True(Phone.Until(() => page.IsModelMenuOpen && screen.Find("DefaultModelMenu") is not null));
            var menu = screen.Get("DefaultModelMenu");
            var panel = Assert.Single(menu.WithClass("m-menu-panel"));
            var scroll = panel.Scroller();
            Assert.True(scroll.MaxOffset.Y > 0);
            var row = panel.WithClass("lbi").ElementAt(index);
            var center = panel.Center();
            var delta = panel.BoundingRect.Height * (index == 0 ? -0.3f : 0.3f);
            var save = screen.Get("SaveDefaultAgentButton");
            var position = save.Center();
            for (var i = 0; i < models.Length && !screen.IsReachable(row); i++)
            {
                screen.Swipe(new Point(center.X, center.Y + delta), new Point(center.X, center.Y - delta));
                scroll.Stop();
                Assert.Equal(position, save.Center());
            }
            screen.TapWhenReady(() => row);
            Assert.True(Phone.Until(() => !page.IsModelMenuOpen && vm.SelectedDefaultModelIndex == index));
        }
    }
}
