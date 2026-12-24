using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Live;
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

        public Task<bool> DeliverAsync(BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken cancellationToken = default)
        {
            Turns.Enqueue(turn);
            return Task.FromResult(true);
        }

        public Task StopAsync(string hostId, string botId, string chatId, string roomKey, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void OpenInspector(string hostId, string botId, string chatId)
        {
        }
    }
}
