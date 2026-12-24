using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Managing a remote Bot changes it on the device it lives on; the local store knows nothing about it.</summary>
public sealed partial class RemoteBotConversationParityTests
{
    private static BotMessage ManagedBot() => new()
    {
        Id = "bot-1",
        Name = "Remote helper",
        HomeChatId = ChatId,
        Chats = [new BotChatMessage { Id = ChatId, BotId = "bot-1", Kind = "home", Title = "Home" }],
        Items = [new BotWorkItemMessage { Id = "item-1", Title = "Review" }],
        Connectors = [new BotConnectorMessage { Id = "conn-1", AppId = "github", DisplayName = "GitHub" }],
        Channels =
        [
            new BotChannelMessage
            {
                Id = "ch-1",
                ProviderId = "channel-telegram",
                DisplayName = "Telegram",
                PendingRequests = [new BotChannelPendingRequestMessage { Code = "ABC123", Sender = new() { Id = "42" } }],
            },
        ],
    };

    private static AwBotRuntimeBridge ConnectManagedBot(Fixture fixture)
    {
        var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
        bridge.RemoteHostClientResolver = _ => fixture.Client;
        bridge.RemoteBotsFetcher = static (_, _) => Task.FromResult<IReadOnlyList<BotMessage>>([ManagedBot()]);
        bridge.ApplyRemoteHostBots("host-1", [ManagedBot()], "Host");
        return bridge;
    }

    [Fact]
    public async Task Managing_a_remote_bot_changes_it_on_its_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bridge = ConnectManagedBot(fixture);
        var channel = bridge.FindChannelBinding("bot-1", "ch-1");
        Assert.Equal("ABC123", Assert.Single(channel!.Access.PendingRequests).Code);
        Assert.Null(bridge.CreateChannelPairingCode("bot-1", "ch-1"));

        bridge.RenameChat("bot-1", ChatId, "Renamed");
        bridge.DeleteChat("bot-1", "chat-2");
        Assert.NotNull(bridge.AddWorkItem("bot-1", "Ship it"));
        bridge.SetWorkItemStatus("bot-1", "item-1", BotWorkItemStatus.Done);
        bridge.DeleteWorkItem("bot-1", "item-1");
        bridge.SetConnectorEnabled("bot-1", "conn-1", false);
        bridge.AddConnector("bot-1", "linear");
        bridge.RemoveConnector("bot-1", "conn-1");
        _ = bridge.UpdateChannelAsync("bot-1", "ch-1", static c => c.Enabled = false, cancellationToken: TestContext.Current.CancellationToken);
        bridge.ApproveChannelPendingRequest("bot-1", "ch-1", "ABC123");
        _ = bridge.DeleteChannelAsync("bot-1", "ch-1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(bridge.DeleteBot("bot-1"));

        string[] expected =
        [
            "chat.rename Renamed", "chat.delete chat-2", "item.create Ship it", "item.update item-1 done", "item.delete item-1",
            "connector.toggle conn-1 False", "connector.add linear", "connector.remove conn-1", "channel.update ch-1 False",
            "channel.pairing ABC123 True", "channel.remove ch-1", "bot.delete bot-1",
        ];
        fixture.WaitUntil(() => fixture.Host.BotCalls.Count >= expected.Length);
        Assert.Equal(expected.Order(StringComparer.Ordinal), fixture.Host.BotCalls.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_channel_for_a_remote_bot_is_created_with_its_credentials_on_the_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bridge = ConnectManagedBot(fixture);

        var created = fixture.Wait(bridge.CreateChannelAsync(
            "bot-1", "channel-telegram", "Ops", "auto", "mention", "ask",
            new Dictionary<string, string> { ["token"] = "secret" }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("HOSTCODE", created.PairingCode);
        Assert.Equal("ch-new", created.Entry.Id);
        Assert.True(created.Entry.IsRemoteHost);
        Assert.Contains("channel.create secret", fixture.Host.BotCalls);
    }

    [Fact]
    public async Task A_remote_edit_the_host_refuses_is_reported()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Host.RefuseBotUpdates = true;
        var bridge = ConnectManagedBot(fixture);
        var failures = new ConcurrentQueue<(string Bot, string Reason)>();
        bridge.RemoteActionFailed += (bot, reason) => failures.Enqueue((bot, reason));

        bridge.DeleteChat("bot-1", ChatId);

        fixture.WaitUntil(() => !failures.IsEmpty);
        var failure = Assert.Single(failures);
        Assert.Equal("Remote helper", failure.Bot);
        Assert.Contains("Refused.", failure.Reason);
    }

    [Fact]
    public async Task Settings_a_host_cannot_change_are_not_offered_for_a_remote_bot()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bridge = ConnectManagedBot(fixture);
        var panel = new AwBotRightPanelView { Bridge = bridge, Bot = bridge.Bots.Single(b => b.Id == "bot-1") };
        using var mounted = fixture.Session.MountNode(panel, new Size(360, 1400));
        panel.OpenSettingsSubpage();
        fixture.Session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "bot-setting-automations"));
        Assert.Null(FindBySlot(root, "bot-setting-workdir"));
        Assert.Null(FindBySlot(root, "bot-setting-authorized-roots"));
    }

    [Fact]
    public async Task The_work_item_dialog_creates_one_item_on_the_remote_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bridge = ConnectManagedBot(fixture);
        var closed = false;
        var dialog = new AwBotWorkItemDialogView { Bridge = bridge, BotId = "bot-1", OnSaved = _ => closed = true };
        using var mounted = fixture.Session.MountNode(dialog, new Size(480, 800));
        fixture.Session.PumpFrames(2);
        Assert.Null(FindByAttribute(mounted.Root.RootElement, "data-field", "work-item-start"));

        TypeTitleAndSave(fixture.Session, mounted, "Ship it");

        fixture.WaitUntil(() => !fixture.Host.BotCalls.IsEmpty);
        Assert.True(closed);
        Assert.Equal("item.create Ship it", Assert.Single(fixture.Host.BotCalls));
    }

    [Fact]
    public void Saving_a_new_work_item_in_the_shell_adds_it_once()
    {
        using var env = new IsolatedHostEnv();
        using var session = AwTestApp.Fresh();
        try
        {
            env.ConfigureHost(extraOverrides: services => services.Replace(ServiceDescriptor.Singleton(session.PlatformServices)));
            var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            var bot = bridge.CreateBot(new NewBotRequest("Helper", "claude", "#5B5BD6", "blank", "Local bot"));
            bridge.SelectBot(bot.Id);
            var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
            using var mounted = session.MountNode(shell, new Size(1280, 900));
            runtime.SidebarState.EnterBotMode();
            session.PumpFrames(4);
            shell.OpenBotModal("work-item");
            session.PumpFrames(30);

            TypeTitleAndSave(session, mounted, "Ship it");

            Assert.Equal("Ship it", Assert.Single(bridge.BotService.Bots.Single(b => b.Id == bot.Id).Items).Title);
            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
        }
    }

    [Fact]
    public void The_shell_says_when_a_remote_bot_cannot_be_reached()
    {
        using var env = new IsolatedHostEnv();
        using var session = AwTestApp.Fresh();
        try
        {
            env.ConfigureHost(extraOverrides: services => services.Replace(ServiceDescriptor.Singleton(session.PlatformServices)));
            var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            bridge.RemoteHostClientResolver = static _ => null;
            bridge.ApplyRemoteHostBots("host-1", [ManagedBot()], "Host");
            var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
            using var mounted = session.MountNode(shell, new Size(1280, 900));
            session.PumpFrames(2);

            var dock = runtime.GetBotDock("bot-1");
            shell.HandleDeleteBot("bot-1");
            session.PumpFrames(2);

            Assert.Equal("Remote helper", Assert.Single(shell.Toasts.Items).Title);
            // Nothing was deleted, so the open chat stays (#494).
            Assert.Same(dock, runtime.GetBotDock("bot-1"));
            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
        }
    }

    private static void TypeTitleAndSave(AwTestSession session, AwMountedNodeHandle mounted, string title)
    {
        var field = FindByAttribute(mounted.Root.RootElement, "data-field", "work-item-title");
        Assert.NotNull(field);
        // The label comes first; the input is the last child.
        ClickCenter(mounted, field.Children[^1]);
        session.PumpFrames(2);
        mounted.Root.Input.DispatchTextInput(title);
        session.PumpFrames(2);
        var save = FindByAttribute(mounted.Root.RootElement, "data-action", "work-item-save");
        Assert.NotNull(save);
        ClickCenter(mounted, save.Children[0]);
        session.PumpFrames(4);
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

    private sealed partial class FakeHost
    {
        public ConcurrentQueue<string> BotCalls { get; } = [];

        private Task Record(string call)
        {
            BotCalls.Enqueue(call);
            return RefuseBotUpdates
                ? Task.FromException(new RemoteException(RemoteProtocol.InvalidParams, "Refused."))
                : Task.CompletedTask;
        }

        private async Task<BotMessage> RecordBot(string call)
        {
            await Record(call);
            return ManagedBot();
        }

        public Task DeleteBotAsync(string botId) => Record($"bot.delete {botId}");

        public Task RenameBotChatAsync(string botId, string chatId, string? title) => Record($"chat.rename {title}");

        public Task DeleteBotChatAsync(string botId, string chatId) => Record($"chat.delete {chatId}");

        public async Task<BotWorkItemMessage> CreateBotItemAsync(CreateBotItemMessage request)
        {
            await Record($"item.create {request.Title}");
            return new BotWorkItemMessage { Id = "item-new", Title = request.Title };
        }

        public async Task<BotWorkItemMessage> UpdateBotItemAsync(UpdateBotItemMessage request)
        {
            await Record($"item.update {request.ItemId} {request.Status}");
            return new BotWorkItemMessage { Id = request.ItemId };
        }

        public Task DeleteBotItemAsync(DeleteBotItemMessage request) => Record($"item.delete {request.ItemId}");

        public Task ToggleBotConnectorAsync(ToggleBotConnectorMessage request) => Record($"connector.toggle {request.ConnectorId} {request.Enabled}");

        public Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request) => RecordBot($"connector.add {request.AppId}");

        public Task<BotMessage> RemoveBotConnectorAsync(RemoveBotConnectorMessage request) => RecordBot($"connector.remove {request.ConnectorId}");

        public async Task<CreateBotChannelResultMessage> CreateBotChannelAsync(CreateBotChannelMessage request, CancellationToken cancellationToken = default)
        {
            await Record($"channel.create {request.Credentials["token"]}");
            return new CreateBotChannelResultMessage { Bot = ManagedBot(), BindingId = "ch-new", PairingCode = "HOSTCODE" };
        }

        public Task<BotMessage> UpdateBotChannelAsync(UpdateBotChannelMessage request, CancellationToken cancellationToken = default) =>
            RecordBot($"channel.update {request.BindingId} {request.Enabled}");

        public Task<BotMessage> RemoveBotChannelAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
            RecordBot($"channel.remove {request.BindingId}");

        public Task<BotMessage> DecideBotChannelPairingAsync(DecideBotChannelPairingMessage request, CancellationToken cancellationToken = default) =>
            RecordBot($"channel.pairing {request.Code} {request.Approve}");
    }
}
