using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>A group on this computer can have members that live on another device.</summary>
public sealed class RemoteBotGroupTests
{
    private static readonly string RemoteMemberId = BotGroupMemberIdentity.Create("host-1", "bot-1");

    private static BotMessage RemoteBot() => new()
    {
        Id = "bot-1",
        Name = "Cloud helper",
        AgentId = "claude",
        HomeChatId = "chat-1",
        Chats = [new BotChatMessage { Id = "chat-1", BotId = "bot-1", Kind = "home", Title = "Home" }],
    };

    [Fact]
    public void The_sidebar_only_hides_chats_proven_to_belong_to_the_group()
    {
        using var app = new GroupApp();
        var bot = RemoteBot();
        bot.Chats.Add(new BotChatMessage { Id = "group-chat", BotId = bot.Id, Title = "Renamed" });
        bot.Chats.Add(new BotChatMessage { Id = "personal", BotId = bot.Id, Title = "Cloud · Cloud helper · Group" });
        app.Bridge.ApplyRemoteHostBots("host-1", [bot], "Octopus Cloud", isCloud: true);
        var member = Assert.Single(app.Bridge.BuildGroupCandidates(), b => b.Id == RemoteMemberId);
        Assert.Contains(member.Chats, c => c.Id == "personal");
        Assert.Contains(member.Chats, c => c.Id == "chat-1");
        Assert.DoesNotContain(member.Chats, c => c.Id == "group-chat");
    }

    [Fact]
    public async Task Remote_inspection_reads_only_the_requested_operation_without_opening_or_sending_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var peer = new RecordingPeer();
            using var remote = new RemoteBotGroupRuntime((_, _) => Task.FromResult<IRemoteBotGroupPeer>(peer),
                dir.FullName, TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(10));
            Assert.False(remote.IsMemberChat("host-1", "bot-1", "group-chat"));
            var turn = new BotGroupRemoteTurn("host-1", "bot-1", "logical", "team", null, "first", "review", "team", "helper");
            foreach (var operation in new[] { "first", "second" })
            {
                var finished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var callbacks = new BotGroupRemoteCallbacks(_ => { }, (reply, _, error) =>
                {
                    finished.TrySetResult(error ?? reply);
                    return Task.CompletedTask;
                }, _ => { });
                Assert.True(await remote.DeliverAsync(turn with { OperationId = operation }, callbacks, ct));
                Assert.Equal($"reply {peer.Prompts}", await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            }

            Assert.True(remote.IsMemberChat("host-1", "bot-1", "group-chat"));
            Assert.False(remote.IsMemberChat("other-host", "bot-1", "group-chat"));
            Assert.True(new RemoteBotGroupSessionStore(dir.FullName).IsMemberChat("host-1", "bot-1", "group-chat"));
            var opens = peer.Opens;
            var trace = await remote.ReadTurnTraceAsync("host-1", "bot-1", "logical", "first", ct);
            Assert.NotNull(trace);
            Assert.Equal("reply 1", trace.Reply);
            Assert.Equal("tool 1", Assert.Single(trace.Steps).Title);
            Assert.Null(await remote.ReadTurnTraceAsync("host-1", "bot-1", "logical", "missing", ct));
            Assert.Null(await remote.ReadTurnTraceAsync("host-1", "bot-1", "unmapped", "first", ct));
            peer.Offline = true;
            await Assert.ThrowsAsync<IOException>(() => remote.ReadTurnTraceAsync("host-1", "bot-1", "logical", "first", ct));
            peer.Offline = false;
            Assert.Equal("reply 2", (await remote.ReadTurnTraceAsync("host-1", "bot-1", "logical", "second", ct))?.Reply);
            Assert.Equal(2, peer.Prompts);
            Assert.Equal(opens, peer.Opens);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Stopping_a_remote_queue_entry_only_withdraws_that_operation()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var peer = new RecordingPeer { WaitForPrompt = release.Task };
            using var remote = new RemoteBotGroupRuntime((_, _) => Task.FromResult<IRemoteBotGroupPeer>(peer),
                dir.FullName, TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(10));
            var turn = new BotGroupRemoteTurn("host-1", "bot-1", "logical", "team", null, "one", "review", "team", "helper");
            var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var third = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = remote.DeliverAsync(turn, Callbacks(first), ct);
            Assert.True(await remote.DeliverAsync(turn with { OperationId = "two" }, Callbacks(second), ct));
            Assert.True(await remote.DeliverAsync(turn with { OperationId = "three" }, Callbacks(third), ct));
            await remote.StopAsync("host-1", "bot-1", "logical", "bot-group:team:main", "two", ct);
            Assert.True(await second.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            release.SetResult();
            Assert.True(await started);
            Assert.False(await first.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.False(await third.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(2, peer.Prompts);
            Assert.Null(await remote.ReadTurnTraceAsync("host-1", "bot-1", "logical", "two", ct));
        }
        finally
        {
            dir.Delete(recursive: true);
        }

        static BotGroupRemoteCallbacks Callbacks(TaskCompletionSource<bool> completion) => new(_ => { }, (_, cancelled, _) =>
        {
            completion.TrySetResult(cancelled);
            return Task.CompletedTask;
        }, _ => { });
    }

    private sealed class RecordingPeer : IRemoteBotGroupPeer
    {
        private readonly AcpSnapshotMessage _snapshot = new() { ItemId = "group-chat", State = AcpStates.Ready };
        public Task WaitForPrompt { get; init; } = Task.CompletedTask;
        public int Prompts { get; private set; }
        public int Opens { get; private set; }
        public bool Offline { get; set; }
        public bool SupportsExecution => true;
        public Task Completion { get; } = new TaskCompletionSource().Task;
        public event Action<AcpUpdateMessage>? Updated { add { } remove { } }
        public Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BotMessage>>([RemoteBot()]);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgentMessage>>([new() { Id = "claude", SupportsAcp = true, DefaultSurface = ItemSurfaces.Gui }]);

        public Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct) =>
            Task.FromResult(new BotChatMessage { Id = "group-chat", BotId = botId, Surface = ItemSurfaces.Gui });

        public Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct)
        {
            Opens++;
            return Task.FromResult(new BotChatMessage { Id = chatId, BotId = botId, Surface = ItemSurfaces.Gui, AgentId = "claude" });
        }

        public Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct) =>
            Offline ? throw new IOException("offline") : Task.FromResult(_snapshot);

        public Task PromptAsync(string chatId, string text, CancellationToken ct)
        {
            Prompts++;
            _snapshot.Entries.Add(new AcpEntryMessage { Id = $"u{Prompts}", Kind = AcpEntryKinds.User, Text = text });
            _snapshot.Entries.Add(new AcpEntryMessage
            {
                Id = $"a{Prompts}",
                Kind = AcpEntryKinds.Assistant,
                Text = $"reply {Prompts}",
                Tools = [new AcpToolMessage { Id = "step", Title = $"tool {Prompts}", Status = "completed" }],
            });
            return WaitForPrompt.WaitAsync(ct);
        }

        public Task CancelAsync(string chatId, CancellationToken ct) => throw new NotSupportedException();
        public Task RespondAsync(AcpRespondMessage response, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void A_group_of_one_cloud_bot_is_created_once_from_the_dialog()
    {
        using var app = new GroupApp();
        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = app.Session.MountNode(shell, new Size(1280, 900));
        runtime.SidebarState.EnterBotMode();
        app.Session.PumpFrames(4);
        shell.OpenBotModal("new-group");
        app.Session.PumpFrames(30);

        var dialog = FindByAttribute(mounted.Root.RootElement, "data-slot", "bot-group-dialog");
        Assert.NotNull(dialog);
        ClickCenter(mounted, dialog.Children[^1].Children[^1]);
        app.Session.PumpFrames(30);

        var group = Assert.Single(app.Groups.Groups);
        var member = Assert.Single(group.Members);
        Assert.Equal(RemoteMemberId, member.BotId);
        Assert.Equal("host-1", member.Source?.HostId);
        Assert.Equal("bot-1", member.Source?.BotId);
        Assert.Equal("Cloud helper", Assert.Single(app.Bridge.ResolveGroupMembers(app.Bridge.Groups.Single())).Name);
        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-member-id", RemoteMemberId));
        runtime.Dispose();
    }

    [Fact]
    public async Task A_remote_bot_is_not_dropped_from_a_group_with_local_bots()
    {
        using var app = new GroupApp();
        var local = app.Bridge.CreateBot(new NewBotRequest("Local helper", "claude", "#5B5BD6", "blank", "Local bot"));

        var created = app.Bridge.CreateGroup(new CreateBotGroupRequest("Mixed", [local.Id, "bot-1"]));
        Assert.Equal([local.Id, RemoteMemberId], created!.Members.Select(static m => m.BotId));

        var localOnly = app.Bridge.CreateGroup(new CreateBotGroupRequest("Later", [local.Id]));
        var updated = await app.Bridge.UpdateGroupAsync(
            new UpdateBotGroupRequest(localOnly!.Id, localOnly.Revision, BotIds: [local.Id, RemoteMemberId]),
            TestContext.Current.CancellationToken);
        Assert.Equal([local.Id, RemoteMemberId], updated!.Members.Select(static m => m.BotId));
    }

    [Fact]
    public async Task A_group_message_reaches_the_remote_member_on_its_device()
    {
        using var app = new GroupApp();
        var group = app.Bridge.CreateGroup(new CreateBotGroupRequest(
            "Cloud room", [RemoteMemberId], new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        var send = app.Groups.SendMessageAsync(group!.Id, group.Revision, "hello", cancellationToken: TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (app.Remote.Turns.IsEmpty && DateTime.UtcNow < deadline)
        {
            app.Session.PumpFrames(1);
            Thread.Sleep(10);
        }

        await send;
        var turn = Assert.Single(app.Remote.Turns);
        Assert.Equal(("host-1", "bot-1"), (turn.HostId, turn.BotId));
        Assert.Contains("hello", turn.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remote_completion_returns_to_the_local_planner_and_the_next_task_uses_the_same_remote_session_once()
    {
        using var app = new GroupApp();
        var service = Assert.IsType<BotGroupService>(app.Groups);
        var planner = app.Bridge.CreateBot(new NewBotRequest("@Planner", "codex", "#5B5BD6", "blank", ""));
        var group = Assert.IsType<BotGroupDefinition>(app.Bridge.CreateGroup(new CreateBotGroupRequest("Mixed", [planner.Id, RemoteMemberId])));
        var reviews = new List<string>();
        service.DeliverOverride = (_, _, _, prompt) =>
        {
            reviews.Add(prompt);
            return Task.FromResult(true);
        };

        var start = await service.SendMessageAsync(group.Id, group.Revision, "@Planner run the plan",
            cancellationToken: TestContext.Current.CancellationToken);
        var initial = Assert.Single(start.Turns);
        await service.HandleTurnSettledAsync(initial.ChatId, initial.OperationId, "/handoff @Cloud helper JOB-1 inspect", false, null);
        var first = Assert.Single(app.Remote.Turns);
        var callback = Assert.Single(app.Remote.Callbacks);
        await callback.Settled("Inspection passed.", false, null);
        await callback.Settled("Inspection passed.", false, null);
        Assert.Equal(2, reviews.Count);
        Assert.Contains("Inspection passed.", reviews[^1], StringComparison.Ordinal);
        var review = Assert.Single(Assert.Single(service.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary).Turns);
        Assert.Equal(planner.Id, review.BotId);
        await service.HandleTurnSettledAsync(review.ChatId, review.OperationId, "/handoff @Cloud helper JOB-2 implement", false, null);

        Assert.Equal(2, app.Remote.Turns.Count);
        var next = app.Remote.Turns.Last();
        Assert.Equal((first.HostId, first.BotId, first.ChatId), (next.HostId, next.BotId, next.ChatId));
        Assert.NotEqual(first.OperationId, next.OperationId);
        Assert.Contains("Assignment: JOB-2 implement", next.Prompt, StringComparison.Ordinal);
        await app.Remote.Callbacks.Last().Settled(null, false, "offline");
        Assert.Equal(2, reviews.Count);
        Assert.Equal(BotGroupTurnStatus.Failed, Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns).Status);
    }

    private static Element? FindByAttribute(Element root, string name, string value) =>
        string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal)
            ? root
            : root.Children.Select(child => FindByAttribute(child, name, value)).FirstOrDefault(static match => match is not null);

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

    /// <summary>The desktop composition with one Bot on a paired host and a stand-in for the link to it.</summary>
    private sealed class GroupApp : IDisposable
    {
        private readonly IsolatedHostEnv _env = new();

        public GroupApp()
        {
            _env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(Session.PlatformServices));
                services.Replace(ServiceDescriptor.Singleton<IBotGroupRemoteRuntime>(Remote));
            });
            Bridge = AwAppHost.Get<AwBotRuntimeBridge>();
            Bridge.ApplyRemoteHostBots("host-1", [RemoteBot()], "Octopus Cloud", isCloud: true);
        }

        public AwTestSession Session { get; } = AwTestApp.Fresh();

        public FakeRemoteMembers Remote { get; } = new();

        public AwBotRuntimeBridge Bridge { get; }

        public IBotGroupService Groups => Bridge.GroupService!;

        public void Dispose()
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            Session.Dispose();
            _env.Dispose();
        }
    }

    private sealed class FakeRemoteMembers : IBotGroupRemoteRuntime
    {
        public ConcurrentQueue<BotGroupRemoteTurn> Turns { get; } = [];
        public ConcurrentQueue<BotGroupRemoteCallbacks> Callbacks { get; } = [];

        public Task<bool> DeliverAsync(BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken cancellationToken = default)
        {
            Callbacks.Enqueue(callbacks);
            Turns.Enqueue(turn);
            return Task.FromResult(true);
        }

        public Task StopAsync(string hostId, string botId, string chatId, string roomKey, string? operationId = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public bool IsMemberChat(string hostId, string botId, string chatId) => (hostId, botId, chatId) == ("host-1", "bot-1", "group-chat");

        public Task<BotGroupTurnTrace?> ReadTurnTraceAsync(
            string hostId, string botId, string chatId, string operationId, CancellationToken cancellationToken) =>
            Task.FromResult<BotGroupTurnTrace?>(new BotGroupTurnTrace("Remote reply", []));
    }
}
