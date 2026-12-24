using System.Collections.ObjectModel;
using AwAUI.Platform;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotGroupsTests
{
    [Fact]
    public async Task EarlierPageArrivingAfterThreadSwitch_IsIgnored()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        var thread = Assert.Single(group.Threads);
        var workspace = new DelayedGroupWorkspace();
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell);
        Assert.True(vm.HasEarlier);
        var pending = vm.LoadEarlierCommand.ExecuteAsync(null);
        Assert.True(vm.IsLoading);

        await vm.ThreadTabs.Single(t => t.ThreadId == thread.Id).SelectCommand.ExecuteAsync(null);
        workspace.EarlierPage.SetResult(new(group, null, [new() { Id = "old", Sequence = 1 }], [], false));
        await pending;
        Assert.Equal(thread.Id, Assert.Single(vm.Entries).Entry.Id);
        Assert.False(vm.HasEarlier);
        Assert.False(vm.IsLoading);
    }

    private sealed class DelayedGroupWorkspace : IRemoteWorkspace
    {
        public TaskCompletionSource<RemoteBotGroupRoomSnapshot> EarlierPage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<string?, CancellationToken, Task<RemoteBotGroupRoomSnapshot>>? Read { get; init; }

        public Task<RemoteBotGroupRoomSnapshot> ReadBotGroupRoomAsync(RemoteBotGroup group, string? threadId, long? beforeSequence,
            int limit, CancellationToken cancellationToken) => Read?.Invoke(threadId, cancellationToken) ?? (beforeSequence.HasValue
            ? EarlierPage.Task
            : Task.FromResult(new RemoteBotGroupRoomSnapshot(group, threadId, [new() { Id = threadId ?? "main", Sequence = 2 }], [], threadId is null)));

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => throw new NotSupportedException();
        public Task ReleaseSizeAsync(RemoteSession session) => throw new NotSupportedException();
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => throw new NotSupportedException();
    }

    [Fact]
    public async Task OpenRoom_coalesces_pushes_polls_active_previews_and_cancels_when_closed()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        var answer = new RemoteBotGroupTurn { OperationId = "op", Status = "running", StreamingPreview = "Starting" };
        var entry = new RemoteBotGroupEntry { Id = "answer", Sequence = 10, Turns = [answer] };
        var approval = new RemoteBotGroupApproval { ApprovalId = "review", Options = [new("allow", "Allow")] };
        RemoteBotGroupRoomSnapshot Page() => new(group, null, [entry with { Turns = [answer] }],
            [approval with { Options = [.. approval.Options] }], false);
        var reads = 0;
        CancellationToken activeToken = default;
        TaskCompletionSource<RemoteBotGroupRoomSnapshot>? delayed = null;
        var workspace = new DelayedGroupWorkspace
        {
            Read = (_, token) =>
            {
                reads++;
                activeToken = token;
                return delayed?.Task ?? Task.FromResult(Page());
            },
        };
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell);
        var card = Assert.Single(vm.PendingApprovals);
        var tab = vm.ThreadTabs[0];
        delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = vm.RefreshAsync();
        for (var i = 0; i < 8; i++) group.InvalidateRoom();
        Assert.Equal(2, reads);
        answer = answer with { StreamingPreview = "Compiling" };
        delayed.SetResult(Page());
        delayed = null;
        await pending;
        Assert.Equal(3, reads);
        Assert.Equal("Compiling", vm.Entries[0].Turns[0].BodyText);
        Assert.Same(card, Assert.Single(vm.PendingApprovals));
        Assert.Same(tab, vm.ThreadTabs[0]);

        // No group metadata or workspace push between token chunks or at completion.
        answer = answer with { StreamingPreview = "Compiling project" };
        Assert.True(Phone.Until(() => vm.Entries[0].Turns[0].BodyText == "Compiling project"));
        answer = answer with { Status = "completed", Reply = "Done" };
        Assert.True(Phone.Until(() => vm.Entries[0].Turns[0].IsCompleted));
        Assert.Same(card, Assert.Single(vm.PendingApprovals));

        delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = vm.RefreshAsync();
        vm.Dispose();
        var readsAtClose = reads;
        Assert.True(activeToken.IsCancellationRequested);
        group.InvalidateRoom();
        answer = answer with { Reply = "Late reply" };
        delayed.SetResult(Page());
        await pending;
        Assert.Equal(readsAtClose, reads);
        Assert.Equal("Done", vm.Entries[0].Turns[0].BodyText);
    }

    [Fact]
    public async Task BotsTab_ListsAndCreatesBotGroups_AndNavigatesToDetailPage()
    {
        using var phone = new Phone();
        var hostsPage = phone.Top<HostsPage>();
        var hostsVm = Assert.IsType<HostsViewModel>(hostsPage.Model());

        hostsVm.SelectedTab = HostsViewModel.TabBots;
        Assert.True(hostsVm.IsBotsTab);

        // Seeded demo group appears in Groups section above single Bots
        Assert.Equal(1, hostsVm.Bots.TotalGroupCount);
        Assert.True(hostsVm.Bots.HasGroups);
        Assert.True(hostsVm.Bots.HasVisibleGroups);
        var seededCard = Assert.Single(hostsVm.Bots.VisibleGroups);
        Assert.Equal("发布协作组", seededCard.Name);
        Assert.True(seededCard.HasPendingApprovals);
        Assert.Equal(1, seededCard.PendingApprovalCount);
        Assert.Equal(2, seededCard.MemberAvatars.Count);

        // Search filters groups
        hostsVm.Bots.SearchQuery = "发布";
        Assert.Single(hostsVm.Bots.VisibleGroups);
        hostsVm.Bots.SearchQuery = "不存在的群组";
        Assert.Empty(hostsVm.Bots.VisibleGroups);
        hostsVm.Bots.SearchQuery = "";
        Assert.Single(hostsVm.Bots.VisibleGroups);

        // Open New Group sheet, fill name, choose All reply mode, and create -> navigates to BotGroupDetailPage
        hostsVm.Bots.OpenNewGroupCommand.Execute(null);
        Assert.True(hostsVm.Bots.IsNewGroupOpen);
        Assert.NotEmpty(hostsVm.Bots.NewGroupMemberChoices);
        hostsVm.Bots.NewGroupName = "架构评审组";
        hostsVm.Bots.SelectedGroupReplyModeIndex = 1; // All
        await hostsVm.Bots.ConfirmCreateGroupCommand.ExecuteAsync(null);

        Assert.False(hostsVm.Bots.IsNewGroupOpen);
        Assert.Equal(2, hostsVm.Bots.TotalGroupCount);
        var detailPage = Assert.IsType<BotGroupDetailPage>(phone.Shell.Top);
        var detailVm = Assert.IsType<BotGroupDetailViewModel>(detailPage.Model());
        Assert.Equal("架构评审组", detailVm.GroupName);
        Assert.True(detailVm.IsReplyModeAll);
    }

    [Fact]
    public async Task BotGroupDetailPage_SendStopThreadsApprovalsHandoffAndMembersWork()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");

        phone.Shell.ShowBotGroup(group);
        var page = phone.Top<BotGroupDetailPage>();
        var vm = Assert.IsType<BotGroupDetailViewModel>(page.Model());
        await vm.RefreshAsync();

        // Main Room loaded with owner entry, handoff pill, hop-limit pause card, and pending approval
        Assert.Equal("发布协作组", vm.GroupName);
        Assert.Equal(3, vm.Entries.Count);
        Assert.True(vm.Entries[0].IsOwner);
        Assert.Equal(2, vm.Entries[0].Turns.Count);
        Assert.True(vm.Entries[1].IsMentionHandoff);
        Assert.True(vm.Entries[2].IsHopLimitPause);
        Assert.True(vm.HasPendingApprovals);
        Assert.Single(vm.PendingApprovals);

        // @Reply button prefills composer with @BotName
        vm.Entries[0].Turns[0].ReplyAtCommand.Execute(null);
        Assert.Equal("@西瓜 ", vm.ComposerText);

        // Send a message -> appended to transcript with bot turn reply
        vm.ComposerText = "@西瓜 确认发布分支状态";
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Equal("", vm.ComposerText);
        Assert.Equal(4, vm.Entries.Count);
        Assert.Equal("@西瓜 确认发布分支状态", vm.Entries[^1].Text);
        Assert.Single(vm.Entries[^1].Turns);

        // Stop clears working state cleanly
        group.IsWorking = true;
        await vm.StopCommand.ExecuteAsync(null);
        Assert.False(group.IsWorking);

        // Continue hop-limit handoff resumes paused entry
        var pausedEntry = vm.Entries.Single(e => e.IsHopLimitPause);
        await pausedEntry.ContinueHandoffCommand.ExecuteAsync(null);
        Assert.DoesNotContain(vm.Entries, e => e.IsHopLimitPause);

        // Respond to pending approval removes it from dock
        var approval = Assert.Single(vm.PendingApprovals);
        await approval.Options[0].ChooseCommand.ExecuteAsync(null);
        Assert.False(vm.HasPendingApprovals);
        Assert.Equal(0, group.PendingApprovalCount);

        // ReplyMode switching (Bot / All / Mentions)
        await vm.SetReplyModeBotCommand.ExecuteAsync(null);
        Assert.True(vm.IsReplyModeBot);
        Assert.True(vm.ShowTargetBotBar);
        await vm.SetReplyModeAllCommand.ExecuteAsync(null);
        Assert.True(vm.IsReplyModeAll);
        await vm.SetReplyModeMentionsCommand.ExecuteAsync(null);
        Assert.True(vm.IsReplyModeMentions);

        // Create a new thread and switch to it
        var initialThreadCount = vm.ThreadTabs.Count;
        await vm.CreateThreadCommand.ExecuteAsync(null);
        Assert.Equal(initialThreadCount + 1, vm.ThreadTabs.Count);
        Assert.False(string.IsNullOrWhiteSpace(vm.CurrentThreadId));
        Assert.Empty(vm.Entries);

        // Send inside the new thread
        vm.ComposerText = "@西瓜 排查新话题问题";
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Single(vm.Entries);

        // Switch back to Main Room
        await vm.ThreadTabs[0].SelectCommand.ExecuteAsync(null);
        Assert.Null(vm.CurrentThreadId);
        Assert.Equal(4, vm.Entries.Count);

        // Member management sheet updates group name and members
        vm.OpenMembersSheetCommand.Execute(null);
        Assert.True(vm.IsMembersSheetOpen);
        vm.EditGroupName = "核心发布组";
        await vm.SaveMembersCommand.ExecuteAsync(null);
        Assert.False(vm.IsMembersSheetOpen);
        Assert.Equal("核心发布组", vm.GroupName);

        // Delete group navigates back
        vm.AskDeleteGroupCommand.Execute(null);
        Assert.True(vm.IsDeleteConfirmOpen);
        await vm.ConfirmDeleteGroupCommand.ExecuteAsync(null);
        Assert.DoesNotContain(phone.Workspace.Hosts.SelectMany(h => h.BotGroups), g => g.Id == group.Id);
        Assert.IsType<HostsPage>(phone.Shell.Top);
    }

    [Fact]
    public async Task GroupTranscript_OpensAtLatestAndKeepsVisibleMessageWhilePaging()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        for (var i = 1; i <= 60; i++)
        {
            await phone.Workspace.SendBotGroupMessageAsync(group, $"Message {i}", cancellationToken: TestContext.Current.CancellationToken);
        }

        phone.Shell.ShowBotGroup(group);
        var page = phone.Top<BotGroupDetailPage>();
        var vm = Assert.IsType<BotGroupDetailViewModel>(page.Model());
        Assert.True(Phone.Until(() => phone.Shell.Stack is { IsTransitioning: false }));
        var area = phone.Screen.Get("TranscriptScroll");
        var scroll = area.Scroller();
        var items = phone.Screen.Get("TranscriptItems");
        bool AtBottom() => scroll.MaxOffset.Y > 200 && scroll.LeftToScroll() <= 2;
        void ScrollTo(int y)
        {
            phone.Screen.Touch(RawPointerEventType.Down, area.Center());
            Phone.Pump();
            scroll.JumpTo(0, y);
            Phone.Pump();
            phone.Screen.Touch(RawPointerEventType.Up, area.Center());
            Phone.Pump();
        }
        Assert.True(Phone.Until(AtBottom));
        Assert.Equal(30, vm.Entries.Count);
        Assert.Equal("Message 60", vm.Entries[^1].Text);
        ScrollTo(160);
        Phone.Pump();
        await phone.Workspace.SendBotGroupMessageAsync(group, "Message 61", cancellationToken: TestContext.Current.CancellationToken);
        group.InvalidateRoom();
        Phone.Pump();
        Assert.Equal("Message 31", vm.Entries[0].Text);
        Assert.Equal(31, vm.Entries.Count);
        Assert.InRange(scroll.Offset.Y, 158, 162);

        var first = vm.Entries[0];
        double AnchorY() => items.Children.Single(e => e.GetAttribute("data-hold") == "e:" + first.Entry.Id).BoundingRect.Top;
        var expectedY = AnchorY() + scroll.Offset.Y;

        ScrollTo(0);
        Assert.True(Phone.Until(() => vm.Entries.Count == 61 && Math.Abs(AnchorY() - expectedY) <= 2));
        await phone.Workspace.SendBotGroupMessageAsync(group, "Message 62", cancellationToken: TestContext.Current.CancellationToken);
        group.InvalidateRoom();
        Phone.Pump();
        Assert.Equal(62, vm.Entries.Count);
        Assert.Equal("Message 1", vm.Entries[0].Text);
        Assert.True(vm.HasEarlier);
        ScrollTo(0);
        Assert.True(Phone.Until(() => !vm.HasEarlier && vm.Entries.Count == 65));
        Assert.Equal(65, vm.Entries.Select(e => e.Entry.Id).Distinct().Count());
        Assert.False(AtBottom());

        await vm.CreateThreadCommand.ExecuteAsync(null);
        Assert.Empty(vm.Entries);
        await vm.ThreadTabs[0].SelectCommand.ExecuteAsync(null);
        Assert.True(Phone.Until(AtBottom));
        Assert.Equal(30, vm.Entries.Count);
        Assert.Equal("Message 62", vm.Entries[^1].Text);
    }
}
