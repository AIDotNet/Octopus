using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Protocol;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Remote;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotWorkItemTests
{
    [AvaloniaFact, FreshApp]
    public void BotService_WorkItemCrudStatusAndPersistence_RoundTripsCleanly()
    {
        var bots = AppHost.Get<IBotService>();
        var store = AppHost.Get<IBotStore>();
        var bot = bots.CreateBot(new NewBotRequest("TodoBot", "claude", "#2f9e63", "blank", null));

        var events = new List<BotChangedEventArgs>();
        bots.Changed += (_, e) => events.Add(e);

        // Create rejects blank title or unknown bot.
        Assert.Null(bots.AddWorkItem(bot.Id, "   "));
        Assert.Null(bots.AddWorkItem("missing-bot", "Valid"));
        Assert.Empty(events);

        // Create normalizes fields and assigns sequential numbers.
        var first = bots.AddWorkItem(
            bot.Id,
            "  Review PR #42  ",
            BotWorkItemStatus.Planned,
            "  Check CI logs  ",
            ["  Merge ", "", "Hold"],
            bot.HomeChatId,
            "  from review  ");
        Assert.NotNull(first);
        Assert.Equal(1, first!.Number);
        Assert.Equal("Review PR #42", first.Title);
        Assert.Equal(BotWorkItemStatus.Planned, first.Status);
        Assert.Equal("Check CI logs", first.Question);
        Assert.Equal(["Merge", "Hold"], first.Options);
        Assert.Equal(bot.HomeChatId, first.ChatId);
        Assert.Equal("from review", first.Meta);
        Assert.Single(events, e => e.Kind == BotChangeKind.Items && e.Bot?.Id == bot.Id);

        var second = bots.AddWorkItem(bot.Id, "Deploy release", BotWorkItemStatus.Working);
        Assert.NotNull(second);
        Assert.Equal(2, second!.Number);
        Assert.True(bots.HasWorkingBots());

        // Update edits title, status, question, options, and meta.
        events.Clear();
        var updated = bots.UpdateWorkItem(
            bot.Id,
            first.Id,
            title: "Merge PR #42",
            status: BotWorkItemStatus.NeedsYou,
            question: "Ready to merge now?",
            updateQuestion: true,
            options: ["Approve", "Request changes"],
            updateOptions: true,
            meta: "CI green",
            updateMeta: true);
        Assert.NotNull(updated);
        Assert.Equal("Merge PR #42", updated!.Title);
        Assert.Equal(BotWorkItemStatus.NeedsYou, updated.Status);
        Assert.Equal("Ready to merge now?", updated.Question);
        Assert.Equal(["Approve", "Request changes"], updated.Options);
        Assert.Equal("CI green", updated.Meta);
        Assert.Equal(1, bots.TotalNeedsAttentionCount());
        Assert.Single(events, e => e.Kind == BotChangeKind.Items);

        // Rejecting blank title on update returns null and changes nothing.
        Assert.Null(bots.UpdateWorkItem(bot.Id, first.Id, title: "   "));
        Assert.Equal("Merge PR #42", bots.Bots.Single(b => b.Id == bot.Id).Items.Single(i => i.Id == first.Id).Title);

        // No-op status change does not emit redundant Changed event.
        events.Clear();
        var unchanged = bots.SetWorkItemStatus(bot.Id, first.Id, BotWorkItemStatus.NeedsYou);
        Assert.NotNull(unchanged);
        Assert.Empty(events);

        // Status transitions across Done and Canceled.
        var done = bots.SetWorkItemStatus(bot.Id, first.Id, BotWorkItemStatus.Done, "Approved", updateMeta: true);
        Assert.Equal(BotWorkItemStatus.Done, done!.Status);
        Assert.Equal("Approved", done.Meta);
        Assert.Equal(0, bots.TotalNeedsAttentionCount());

        var canceled = bots.SetWorkItemStatus(bot.Id, second.Id, BotWorkItemStatus.Canceled);
        Assert.Equal(BotWorkItemStatus.Canceled, canceled!.Status);
        Assert.False(bots.HasWorkingBots());

        // Persistence round-trip via IBotStore.Load().
        store.Load();
        var reloadedBot = store.Current.Bots.Single(b => b.Id == bot.Id);
        Assert.Equal(2, reloadedBot.Items.Count);
        var reloadedFirst = reloadedBot.Items.Single(i => i.Id == first.Id);
        Assert.Equal("Merge PR #42", reloadedFirst.Title);
        Assert.Equal(BotWorkItemStatus.Done, reloadedFirst.Status);
        Assert.Equal("Approved", reloadedFirst.Meta);

        // Delete removes item and persists.
        Assert.False(bots.DeleteWorkItem(bot.Id, "missing-item"));
        Assert.False(bots.DeleteWorkItem("missing-bot", first.Id));
        Assert.True(bots.DeleteWorkItem(bot.Id, first.Id));
        Assert.Single(bots.Bots.Single(b => b.Id == bot.Id).Items);

        store.Load();
        Assert.Single(store.Current.Bots.Single(b => b.Id == bot.Id).Items, i => i.Id == second.Id);
    }

    [AvaloniaFact, FreshApp]
    public async Task BotRightPanel_WorkItems_SupportsCreateEditStatusSwitchDeleteAndRendersCleanly()
    {
        var bots = AppHost.Get<IBotService>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var right = AppHost.Get<BotRightPanelViewModel>();
        var bot = bots.CreateBot(new NewBotRequest("TaskBot", "claude", "#2f9e63", "blank", "管理待办"));

        right.Refresh();
        Assert.True(right.HasNoWorkItems);
        Assert.True(right.ShowWorkItemActions);
        Assert.True(right.CanManageWorkItems);

        // Create from empty state via CreateWorkItemCommand.
        dialogs.NextWorkItemDraft = new BotWorkItemDraft(
            "Check nightly build",
            BotWorkItemStatus.NeedsYou,
            "Should we re-run flaky integration test?",
            ["Rerun", "Skip"]);
        await right.CreateWorkItemCommand.ExecuteAsync(null);

        Assert.Equal(1, dialogs.WorkItemDialogAsked);
        Assert.True(right.HasWorkItems);
        Assert.Equal(1, right.NeedsCount);
        var card = Assert.Single(right.WorkItems);
        Assert.Equal("#1", card.NumberText);
        Assert.Equal("Check nightly build", card.Title);
        Assert.True(card.IsNeedsYou);
        Assert.True(card.ShowOptions);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusNeedsYou), card.StatusLabel);

        // Render BotRightPanelView & BotWorkItemDialogView headlessly to validate compiled bindings.
        var panelWindow = new Window { Width = 360, Height = 720, Content = new BotRightPanelView { DataContext = right } };
        panelWindow.Show();
        panelWindow.UpdateLayout();
        panelWindow.Close();

        var existingItem = bots.Bots.Single(b => b.Id == bot.Id).Items.Single();
        var dialogVm = new BotWorkItemDialogViewModel(existingItem);
        Assert.True(dialogVm.IsEdit);
        Assert.True(dialogVm.CanConfirm);
        Assert.Equal("Check nightly build", dialogVm.Title);
        Assert.Equal("needsYou", dialogVm.SelectedStatusKey);
        var dialogWindow = new Window { Width = 480, Height = 520, Content = new BotWorkItemDialogView(dialogVm) };
        dialogWindow.Show();
        dialogWindow.UpdateLayout();
        dialogWindow.Close();

        // Edit via card EditCommand.
        dialogs.NextWorkItemDraft = new BotWorkItemDraft(
            "Check nightly build (v2)",
            BotWorkItemStatus.Working,
            "Inspecting logs now",
            []);
        await card.EditCommand.ExecuteAsync(null);

        card = Assert.Single(right.WorkItems);
        Assert.Equal("Check nightly build (v2)", card.Title);
        Assert.True(card.IsWorking);
        Assert.True(right.IsBotWorking);
        Assert.Equal(0, right.NeedsCount);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusWorking), card.StatusLabel);

        // Quick status switching to Done and Canceled (both remain visible so user can reopen or delete).
        card.MarkDoneCommand.Execute(null);
        card = Assert.Single(right.WorkItems);
        Assert.True(card.IsDone);
        Assert.True(card.IsClosed);
        Assert.False(right.IsBotWorking);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusDone), card.StatusLabel);

        card.MarkCanceledCommand.Execute(null);
        card = Assert.Single(right.WorkItems);
        Assert.True(card.IsCanceled);
        Assert.True(card.IsClosed);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusCanceled), card.StatusLabel);

        // Delete respects cancel confirmation and deletes on confirm.
        dialogs.Answer = false;
        await card.DeleteCommand.ExecuteAsync(null);
        Assert.Single(right.WorkItems);

        dialogs.Answer = true;
        await card.DeleteCommand.ExecuteAsync(null);
        Assert.Empty(right.WorkItems);
        Assert.True(right.HasNoWorkItems);
    }

    [AvaloniaFact, FreshApp]
    public async Task BotGroupRightPanel_WorkItems_ShowLocalizedStatusAndSupportEditStatusDelete()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var groupRight = AppHost.Get<BotGroupRightPanelViewModel>();

        var bot = bots.CreateBot(new NewBotRequest("CouncilBot", "claude", "#3b82d6", "blank", null));
        var item = bots.AddWorkItem(bot.Id, "Draft RFC", BotWorkItemStatus.NeedsYou, "Pick option", ["A", "B"])!;
        var group = groups.CreateGroup(new CreateBotGroupRequest("Council", [bot.Id]));
        groups.SelectGroup(group.Id);
        groupRight.Refresh();

        var card = Assert.Single(groupRight.WorkItems);
        Assert.True(card.CanManage);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusNeedsYou), card.StatusLabel);

        card.MarkWorkingCommand.Execute(null);
        Assert.Equal(BotWorkItemStatus.Working, bots.Bots.Single(b => b.Id == bot.Id).Items.Single(i => i.Id == item.Id).Status);

        dialogs.NextWorkItemDraft = new BotWorkItemDraft("Draft RFC v2", BotWorkItemStatus.Done, "Completed", []);
        await card.EditCommand.ExecuteAsync(null);
        Assert.Equal("Draft RFC v2", bots.Bots.Single(b => b.Id == bot.Id).Items.Single(i => i.Id == item.Id).Title);

        dialogs.Answer = true;
        await card.DeleteCommand.ExecuteAsync(null);
        Assert.Empty(bots.Bots.Single(b => b.Id == bot.Id).Items);
        Assert.Empty(groupRight.WorkItems);
    }

    [AvaloniaFact, FreshApp]
    public async Task OctopusBotMcp_WorkItemTools_CrudScopedToOwningBot_AndRefreshesRightPanel()
    {
        var bots = AppHost.Get<IBotService>();
        var right = AppHost.Get<BotRightPanelViewModel>();
        using var scheduler = new BotScheduler(bots, () => null);
        using var mcp = new BotScheduleMcpServer(bots, scheduler);

        var botA = bots.CreateBot(new NewBotRequest("BotA", "claude", "#2f9e63", "blank", null));
        var botB = bots.CreateBot(new NewBotRequest("BotB", "claude", "#3b82d6", "blank", null));
        bots.SelectBot(botA.Id);
        right.Refresh();
        Assert.True(right.HasNoWorkItems);

        // Non-bot item is denied.
        var denied = await mcp.CallOnUiAsync("plain-project-item", "work_item_list", null);
        Assert.True(denied["isError"]?.GetValue<bool>());

        // Create work item via octopus-bot MCP for BotA -> panel updates live.
        var createResult = await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_create", new JsonObject
        {
            ["title"] = "Investigate memory leak",
            ["status"] = "needsYou",
            ["question"] = "Should I restart the worker?",
            ["options"] = new JsonArray("Restart", "Keep monitoring"),
        });
        Assert.Null(createResult["isError"]);
        Assert.True(right.HasWorkItems);
        var createdItem = Assert.Single(bots.Bots.Single(b => b.Id == botA.Id).Items);
        Assert.Equal("Investigate memory leak", createdItem.Title);
        Assert.Equal(BotWorkItemStatus.NeedsYou, createdItem.Status);
        Assert.Equal(botA.HomeChatId, createdItem.ChatId);
        Assert.Equal(["Restart", "Keep monitoring"], createdItem.Options);
        Assert.Single(right.WorkItems, c => c.Id == createdItem.Id && c.IsNeedsYou);

        // Cross-bot isolation: BotB cannot see, update, change status, or delete BotA's item.
        var listB = TextOf(await mcp.CallOnUiAsync(botB.HomeChatId!, "work_item_list", null));
        Assert.Equal("No work items.", listB);
        Assert.True((await mcp.CallOnUiAsync(botB.HomeChatId!, "work_item_update", new JsonObject
        {
            ["id"] = createdItem.Id,
            ["title"] = "Hijacked",
        }))["isError"]?.GetValue<bool>());
        Assert.True((await mcp.CallOnUiAsync(botB.HomeChatId!, "work_item_set_status", new JsonObject
        {
            ["number"] = 1,
            ["status"] = "done",
        }))["isError"]?.GetValue<bool>());
        Assert.True((await mcp.CallOnUiAsync(botB.HomeChatId!, "work_item_delete", new JsonObject
        {
            ["id"] = createdItem.Id,
        }))["isError"]?.GetValue<bool>());
        Assert.Equal("Investigate memory leak", bots.Bots.Single(b => b.Id == botA.Id).Items.Single().Title);

        // Update by number, clear question and options.
        var updateResult = await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_update", new JsonObject
        {
            ["number"] = 1,
            ["title"] = "Fixed memory leak",
            ["question"] = "",
            ["options"] = new JsonArray(),
            ["meta"] = "Patched cache eviction",
        });
        Assert.Null(updateResult["isError"]);
        var updatedItem = bots.Bots.Single(b => b.Id == botA.Id).Items.Single();
        Assert.Equal("Fixed memory leak", updatedItem.Title);
        Assert.Null(updatedItem.Question);
        Assert.Empty(updatedItem.Options);
        Assert.Equal("Patched cache eviction", updatedItem.Meta);

        // Set status via work_item_set_status (also supports snake_case alias and canonical values).
        var statusResult = await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_set_status", new JsonObject
        {
            ["id"] = createdItem.Id,
            ["status"] = "done",
        });
        Assert.Null(statusResult["isError"]);
        Assert.Equal(BotWorkItemStatus.Done, bots.Bots.Single(b => b.Id == botA.Id).Items.Single().Status);
        Assert.Single(right.WorkItems, c => c.Id == createdItem.Id && c.IsDone);

        // List with include_closed = false filters out done item; default includes it.
        Assert.Equal("No work items.", TextOf(await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_list", new JsonObject
        {
            ["include_closed"] = false,
        })));
        var fullList = TextOf(await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_list", null));
        Assert.Contains(createdItem.Id, fullList);
        Assert.Contains("[done]", fullList);
        Assert.Contains("Fixed memory leak", fullList);

        // Invalid inputs return errors cleanly.
        Assert.True((await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_create", new JsonObject { ["title"] = "  " }))["isError"]?.GetValue<bool>());
        Assert.True((await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_set_status", new JsonObject { ["id"] = createdItem.Id, ["status"] = "bogus" }))["isError"]?.GetValue<bool>());
        Assert.True((await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_update", new JsonObject { ["id"] = createdItem.Id }))["isError"]?.GetValue<bool>());

        // Delete via MCP removes from store and updates right panel immediately.
        var deleteResult = await mcp.CallOnUiAsync(botA.HomeChatId!, "work_item_delete", new JsonObject { ["number"] = 1 });
        Assert.Null(deleteResult["isError"]);
        Assert.Empty(bots.Bots.Single(b => b.Id == botA.Id).Items);
        Assert.True(right.HasNoWorkItems);

        // Closed chat is denied.
        var extraChat = bots.CreateChat(botA.Id, activate: false)!;
        bots.CloseChat(botA.Id, extraChat.Id);
        Assert.True((await mcp.CallOnUiAsync(extraChat.Id, "work_item_create", new JsonObject { ["title"] = "After close" }))["isError"]?.GetValue<bool>());
    }

    [Fact]
    public void BotWorkItemDialogViewModel_ParsesOptionsAndValidatesTitle()
    {
        var vm = new BotWorkItemDialogViewModel();
        Assert.False(vm.IsEdit);
        Assert.False(vm.CanConfirm);
        Assert.Null(vm.BuildResult());

        vm.Title = "  Ship v2  ";
        vm.SelectedStatusKey = "needsYou";
        vm.Question = "  Go live? ";
        vm.OptionsText = "Yes, No\nLater，Hold";

        Assert.True(vm.CanConfirm);
        var draft = vm.BuildResult();
        Assert.NotNull(draft);
        Assert.Equal("Ship v2", draft!.Title);
        Assert.Equal(BotWorkItemStatus.NeedsYou, draft.Status);
        Assert.Equal("Go live?", draft.Question);
        Assert.Equal(["Yes", "No", "Later", "Hold"], draft.Options);
    }

    [Fact]
    public void CollabMcpToolMatcher_RecognizesOctopusBotTools()
    {
        Assert.True(CollabMcpToolMatcher.IsBotToolCall(new AcpToolCallUpdate { Name = "mcp__octopus-bot__work_item_create" }));
        Assert.True(CollabMcpToolMatcher.IsBotToolCall(new AcpToolCallUpdate { Name = "mcp__octopus_bot__work_item_list" }));
        Assert.True(CollabMcpToolMatcher.IsBotToolCall(new AcpToolCallUpdate { Title = "octopus-bot: work_item_delete" }));
        Assert.False(CollabMcpToolMatcher.IsBotToolCall(new AcpToolCallUpdate { Name = "mcp__github__create_issue" }));
    }

    [AvaloniaFact, FreshApp]
    public async Task HostWorkspace_RemoteBotWorkItemCrud_WorksAndRejectsInvalidRequests()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("RemoteHostBot", "claude", "#2f9e63", "blank", null));
        using var workspace = new HostWorkspace(
            AppHost.Get<Octopus.App.Services.IProjectService>(),
            AppHost.Get<Octopus.App.Services.IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            AppHost.Get<TerminalSessionRegistry>(),
            AppHost.Get<Octopus.App.Workspace.ITabContentRegistry>(),
            AppHost.Get<Octopus.App.Activity.IItemActivityService>(),
            AppHost.Get<Octopus.Agents.IAgentCatalog>(),
            AppHost.Get<Octopus.Agents.IAgentScanner>(),
            AppHost.Get<Octopus.Storage.ISettingsStore>(),
            AppHost.Get<IShellResolver>(),
            AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
            AppHost.Get<Octopus.Git.IGitService>(),
            AppHost.Get<Octopus.App.Common.PathComparer>(),
            bots: bots);

        var created = await workspace.CreateBotItemAsync(new CreateBotItemMessage
        {
            BotId = bot.Id,
            Title = "Remote task",
            Status = "planned",
            Question = "Check host disk",
            Options = ["Clean", "Ignore"],
        });
        Assert.Equal(1, created.Number);
        Assert.Equal("planned", created.Status);

        var updated = await workspace.UpdateBotItemAsync(new UpdateBotItemMessage
        {
            BotId = bot.Id,
            ItemId = created.Id,
            Title = "Remote task updated",
            Status = "canceled",
            Question = "",
            UpdateQuestion = true,
        });
        Assert.Equal("Remote task updated", updated.Title);
        Assert.Equal("canceled", updated.Status);
        Assert.Null(updated.Question);

        // Snapshot includes canceled item so remote panels can manage/delete it.
        var snapshot = (await workspace.ListBotsAsync()).Single(b => b.Id == bot.Id);
        Assert.Single(snapshot.Items, i => i.Id == created.Id && i.Status == "canceled");

        await workspace.DeleteBotItemAsync(new DeleteBotItemMessage { BotId = bot.Id, ItemId = created.Id });
        Assert.Empty((await workspace.ListBotsAsync()).Single(b => b.Id == bot.Id).Items);

        // Missing item throws RemoteException(NotFound) instead of silently succeeding.
        var ex = await Assert.ThrowsAsync<RemoteException>(() =>
            workspace.DeleteBotItemAsync(new DeleteBotItemMessage { BotId = bot.Id, ItemId = created.Id }));
        Assert.Equal(RemoteMethods.NotFound, ex.Code);
    }

    [AvaloniaFact, FreshApp]
    public async Task McpServer_GroupMemberChat_CanCreateAndListWorkItems()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("GroupBot", "claude", "#2f9e63", "blank", null));
        var groupChat = bots.CreateGroupMemberChat(bot.Id, "group-1", "thread-1", "GroupBot");
        Assert.NotNull(groupChat);
        Assert.False(groupChat!.IsOpen);
        Assert.Equal(BotChatKind.GroupMember, groupChat.Kind);

        using var server = new BotScheduleMcpServer(bots, AppHost.Get<BotScheduler>());
        var created = await server.CallOnUiAsync(groupChat.Id, "work_item_create", new JsonObject
        {
            ["title"] = "Follow up on group review",
            ["status"] = "working",
        });
        Assert.Null(created["isError"]);
        Assert.Contains("#1", TextOf(created));

        var listed = await server.CallOnUiAsync(groupChat.Id, "work_item_list", new JsonObject());
        Assert.Null(listed["isError"]);
        Assert.Contains("Follow up on group review", TextOf(listed));

        // Closing the group member chat revokes MCP access.
        bots.CloseChat(bot.Id, groupChat.Id);
        var rejected = await server.CallOnUiAsync(groupChat.Id, "work_item_list", new JsonObject());
        Assert.True(rejected["isError"]?.GetValue<bool>());
    }

    [Fact]
    public void SharedBotSnapshot_ParsesWireStatusAliasesCorrectly()
    {
        var def = SharedBotSnapshot.ToDefinition("host-1", new BotMessage
        {
            Id = "b1",
            Name = "RemoteBot",
            Items =
            [
                new BotWorkItemMessage { Id = "i1", Number = 1, Title = "One", Status = "needs_you" },
                new BotWorkItemMessage { Id = "i2", Number = 2, Title = "Two", Status = "cancelled" },
                new BotWorkItemMessage { Id = "i3", Number = 3, Title = "Three", Status = "working" },
            ],
        });

        Assert.Equal(BotWorkItemStatus.NeedsYou, def.Items[0].Status);
        Assert.Equal(BotWorkItemStatus.Canceled, def.Items[1].Status);
        Assert.Equal(BotWorkItemStatus.Working, def.Items[2].Status);
    }

    private static string TextOf(JsonObject result) => result["content"]![0]!["text"]!.GetValue<string>();
}
