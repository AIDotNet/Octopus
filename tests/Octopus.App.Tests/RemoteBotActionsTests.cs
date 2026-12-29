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
    public async Task Remote_connector_token_is_saved_only_on_the_matching_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bridge = ConnectManagedBot(fixture);
        var bot = ManagedBot();
        var binding = Assert.Single(bot.Connectors);
        binding.AppId = "luckin";
        binding.AuthMode = "bearer";
        binding.Url = BotCatalog.FindConnectorApp("luckin")?.McpUrl;
        bridge.ApplyRemoteHostBots("host-1", [bot], "Host");
        bridge.RemoteBotsFetcher = (_, _) => Task.FromResult<IReadOnlyList<BotMessage>>([bot]);
        var panel = new AwBotRightPanelView { Bridge = bridge, Bot = bridge.Bots.Single(b => b.Id == bot.Id) };
        using var mounted = fixture.Session.MountNode(panel, new Size(320, 800));
        panel.SelectTab("connectors");
        fixture.Session.PumpFrames(3);
        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-field", "connector-token"));
        var ct = TestContext.Current.CancellationToken;

        Assert.False(fixture.Wait(bridge.SaveRemoteConnectorTokenAsync("remote:other", bot.Id, binding.Id, "test-only", ct)));
        Assert.False(fixture.Wait(bridge.SaveRemoteConnectorTokenAsync("remote:host-1", bot.Id, binding.Id, " ", ct)));
        Assert.Empty(fixture.Host.BotCalls);
        fixture.Host.ConnectorConfigured = request =>
        {
            binding.HasSecret = request.BotId == bot.Id && request.ConnectorId == binding.Id && request.AppId == binding.AppId
                && request.Url == binding.Url && request.BearerToken == "test-only";
            return bot;
        };
        Assert.True(fixture.Wait(bridge.SaveRemoteConnectorTokenAsync("remote:host-1", bot.Id, binding.Id, " test-only ", ct)));
        fixture.WaitUntil(() => bridge.Bots.Single(b => b.Id == bot.Id).Connectors.Single().HasSecret);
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

    [Fact]
    public async Task Deleting_a_remote_bot_in_the_shell_updates_cache_selection_and_cleans_up_its_dock()
    {
        await using var fixture = await Fixture.CreateAsync(withRuntime: true);
        var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        var remaining = new List<BotMessage>
        {
            ManagedBot(),
            new()
            {
                Id = "bot-2",
                Name = "Cloud Reviewer",
                HomeChatId = "chat-bot-2",
                Chats = [new BotChatMessage { Id = "chat-bot-2", BotId = "bot-2", Kind = "home", Title = "Home" }],
            },
        };
        bridge.RemoteHostClientResolver = _ => fixture.Client;
        bridge.RemoteBotsFetcher = (_, _) => Task.FromResult<IReadOnlyList<BotMessage>>([.. remaining]);
        fixture.Host.OnDeleteBot = id => remaining.RemoveAll(b => string.Equals(b.Id, id, StringComparison.Ordinal));
        bridge.ApplyRemoteHostBots("cloud-1", remaining, "Octopus Cloud", isCloud: true);
        bridge.SetActiveDevice("remote:cloud-1", "Octopus Cloud", isCloud: true);
        bridge.SelectBot("bot-1");

        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = fixture.Session.MountNode(shell, new Size(1280, 900));
        fixture.Session.PumpFrames(2);

        var oldDock = runtime.GetBotDock("bot-1");
        shell.HandleDeleteBot("bot-1");

        fixture.WaitUntil(() => !bridge.Bots.Any(b => b.Id == "bot-1") && !ReferenceEquals(oldDock, runtime.GetBotDock("bot-1")));
        Assert.Contains("bot.delete bot-1", fixture.Host.BotCalls);
        Assert.Equal("bot-2", bridge.SelectedBotId);
        Assert.Empty(shell.Toasts.Items);
        runtime.Dispose();
    }

    [Fact]
    public async Task Deleting_a_remote_bot_surfaces_error_toast_and_keeps_dock_when_host_refuses()
    {
        await using var fixture = await Fixture.CreateAsync(withRuntime: true);
        fixture.Host.RefuseBotUpdates = true;
        var bridge = ConnectManagedBot(fixture);
        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = fixture.Session.MountNode(shell, new Size(1280, 900));
        fixture.Session.PumpFrames(2);

        var dock = runtime.GetBotDock("bot-1");
        shell.HandleDeleteBot("bot-1");

        fixture.WaitUntil(() => shell.Toasts.Items.Count > 0);
        var toast = Assert.Single(shell.Toasts.Items);
        Assert.Equal("Remote helper", toast.Title);
        Assert.Contains("Refused.", toast.Message);
        Assert.Contains(bridge.Bots, b => b.Id == "bot-1");
        Assert.Same(dock, runtime.GetBotDock("bot-1"));
        runtime.Dispose();
    }

    [Fact]
    public async Task Deleting_a_remote_bot_surfaces_unsupported_toast_when_host_lacks_bot_capability()
    {
        await using var fixture = await Fixture.CreateAsync(withRuntime: true, advertiseBots: false);
        var bridge = ConnectManagedBot(fixture);
        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = fixture.Session.MountNode(shell, new Size(1280, 900));
        fixture.Session.PumpFrames(2);

        var dock = runtime.GetBotDock("bot-1");
        shell.HandleDeleteBot("bot-1");
        fixture.Session.PumpFrames(2);

        var toast = Assert.Single(shell.Toasts.Items);
        Assert.Equal("Remote helper", toast.Title);
        Assert.Equal(AwBotUiHelpers.L(Octopus.App.Localization.AppLangResourceKind.BotRemoteDeleteUnsupportedError), toast.Message);
        Assert.Empty(fixture.Host.BotCalls);
        Assert.Same(dock, runtime.GetBotDock("bot-1"));
        runtime.Dispose();
    }

    [Fact]
    public async Task Remote_bot_settings_shows_cross_host_delegation_with_local_desktop_target_and_enforcing_host()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
        bridge.RemoteHostClientResolver = _ => fixture.Client;
        bridge.LocalDeviceIdentityResolver = static _ => Task.FromResult<(string, string)?>(("dev-local-1", "Owner Mac"));
        bridge.ApplyRemoteHostBots("cloud-1", [ManagedBot()], "Octopus Cloud", isCloud: true);
        var localBot = bridge.CreateBot(new NewBotRequest("Local Coder", "claude", "#5B5BD6", "blank", "Local"));
        var remoteBot = bridge.Bots.Single(b => b.Id == "bot-1" && b.HostDeviceKey == "remote:cloud-1");

        var panel = new AwBotRightPanelView { Bridge = bridge, Bot = remoteBot };
        using var mounted = fixture.Session.MountNode(panel, new Size(360, 1600));
        panel.OpenSettingsSubpage();

        fixture.WaitUntil(() => FindByAttribute(mounted.Root.RootElement, "data-bot-id", localBot.Id) is not null);

        var root = mounted.Root.RootElement;
        var section = FindBySlot(root, "bot-setting-cross-host-delegation");
        Assert.NotNull(section);
        Assert.Equal("true", section!.GetAttribute("data-remote"));

        var banner = FindBySlot(root, "cross-host-enforcement-banner");
        Assert.NotNull(banner);
        var bannerText = CollectText(banner!);
        Assert.Contains("Remote helper", bannerText);
        Assert.Contains("Octopus Cloud", bannerText);

        var localRow = FindByAttribute(root, "data-bot-id", localBot.Id);
        Assert.NotNull(localRow);
        Assert.Equal("dev-local-1", localRow!.GetAttribute("data-host-id"));
        var rowText = CollectText(localRow);
        Assert.Contains("Local Coder", rowText);
        Assert.Contains("Owner Mac", rowText);
    }

    [Fact]
    public async Task Remote_bot_cross_host_delegation_routes_grant_update_revoke_and_cancel_to_remote_host()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await Fixture.CreateAsync();
        var bridge = AwAppHost.Get<AwBotRuntimeBridge>();
        bridge.RemoteHostClientResolver = _ => fixture.Client;
        bridge.LocalDeviceIdentityResolver = static _ => Task.FromResult<(string, string)?>(("dev-local-1", "Owner Mac"));
        bridge.ApplyRemoteHostBots("cloud-1", [ManagedBot()], "Octopus Cloud", isCloud: true);
        var localBot = bridge.CreateBot(new NewBotRequest("Local Coder", "claude", "#5B5BD6", "blank", "Local"));
        var remoteBot = bridge.Bots.Single(b => b.Id == "bot-1" && b.HostDeviceKey == "remote:cloud-1");

        var initialState = fixture.Wait(bridge.LoadCrossHostDelegationStateAsync(remoteBot, cancellationToken: ct));
        Assert.True(initialState.IsRemote);
        Assert.True(initialState.IsConnected);
        Assert.True(initialState.IsSupported);
        Assert.Equal("Octopus Cloud", initialState.SourceHostName);
        Assert.Empty(initialState.Grants);

        var targets = fixture.Wait(bridge.DiscoverCrossHostDelegationTargetsAsync(remoteBot, initialState.Grants, cancellationToken: ct));
        var localTarget = Assert.Single(targets, t => t.IsLocalDevice && t.BotId == localBot.Id);
        Assert.Equal("dev-local-1", localTarget.HostId);
        Assert.Equal(RemoteBotDiscoveryStatus.Unauthorized, localTarget.Status);

        // Grant Cloud Bot -> Local Bot A on the remote host (not local desktop store)
        var granted = fixture.Wait(bridge.GrantCrossHostDelegationAsync(
            remoteBot, localTarget.HostId, localTarget.BotId!, BotDelegationScope.ReadOnly, "Allow cloud to call local", cancellationToken: ct));
        Assert.Equal("local", granted.SourceHostId);
        Assert.Equal(remoteBot.Id, granted.SourceBotId);
        Assert.Equal("dev-local-1", granted.TargetHostId);
        Assert.Equal(localBot.Id, granted.TargetBotId);
        Assert.Equal(BotDelegationScope.ReadOnly, granted.AllowedScope);
        Assert.Empty(bridge.CrossHostDelegation?.ListGrants() ?? []);

        // Update scope on the remote host
        var updated = fixture.Wait(bridge.UpdateCrossHostDelegationGrantAsync(
            remoteBot, granted.Id, BotDelegationScope.Workspace, "Upgrade to workspace", cancellationToken: ct));
        Assert.NotNull(updated);
        Assert.Equal(BotDelegationScope.Workspace, updated!.AllowedScope);

        var afterUpdate = fixture.Wait(bridge.LoadCrossHostDelegationStateAsync(remoteBot, cancellationToken: ct));
        Assert.Equal(BotDelegationScope.Workspace, Assert.Single(afterUpdate.Grants).AllowedScope);

        var discoveredAuthorized = fixture.Wait(bridge.DiscoverCrossHostDelegationTargetsAsync(remoteBot, afterUpdate.Grants, cancellationToken: ct));
        Assert.Equal(RemoteBotDiscoveryStatus.Authorized, Assert.Single(discoveredAuthorized, t => t.BotId == localBot.Id).Status);

        // Revoke on remote host
        fixture.Wait(bridge.RevokeCrossHostDelegationGrantAsync(remoteBot, granted.Id, "Done", cancellationToken: ct).ContinueWith(static _ => true, ct));
        var afterRevoke = fixture.Wait(bridge.LoadCrossHostDelegationStateAsync(remoteBot, cancellationToken: ct));
        Assert.Empty(afterRevoke.Grants);

        // Cancel task routes to remote host
        var canceled = fixture.Wait(bridge.CancelCrossHostDelegationTaskAsync(remoteBot, "del-cloud-9", cancellationToken: ct));
        Assert.True(canceled);
        Assert.Contains("delegation.cancel del-cloud-9", fixture.Host.BotCalls);
    }

    [Fact]
    public async Task Remote_bot_cross_host_delegation_handles_offline_and_unsupported_hosts()
    {
        await using var fixture = await Fixture.CreateAsync(isOldHost: true);
        var bridge = ConnectManagedBot(fixture);
        var remoteBot = bridge.Bots.Single(b => b.Id == "bot-1");

        // Connected to an older host without CapabilityBotDelegation
        var panelOld = new AwBotRightPanelView { Bridge = bridge, Bot = remoteBot };
        using (var mountedOld = fixture.Session.MountNode(panelOld, new Size(360, 1400)))
        {
            panelOld.OpenSettingsSubpage();
            fixture.WaitUntil(() => FindBySlot(mountedOld.Root.RootElement, "cross-host-remote-status") is not null);
            var statusText = CollectText(FindBySlot(mountedOld.Root.RootElement, "cross-host-remote-status")!);
            Assert.Contains(AwBotUiHelpers.L(Octopus.App.Localization.AppLangResourceKind.BotCrossHostRemoteUnsupported), statusText);
        }

        // Offline remote host
        bridge.RemoteHostClientResolver = static _ => null;
        var panelOffline = new AwBotRightPanelView { Bridge = bridge, Bot = remoteBot };
        using var mountedOffline = fixture.Session.MountNode(panelOffline, new Size(360, 1400));
        panelOffline.OpenSettingsSubpage();
        fixture.WaitUntil(() => FindBySlot(mountedOffline.Root.RootElement, "cross-host-remote-status") is not null);
        var offlineText = CollectText(FindBySlot(mountedOffline.Root.RootElement, "cross-host-remote-status")!);
        Assert.Contains(AwBotUiHelpers.L(Octopus.App.Localization.AppLangResourceKind.BotCrossHostRemoteOffline), offlineText);
    }

    private static string CollectText(Element element)
    {
        var parts = new List<string>();
        void Walk(Element el)
        {
            if (el is TextElement text && !string.IsNullOrEmpty(text.Content))
            {
                parts.Add(text.Content);
            }
            else if (el.Children.Count == 0 && !string.IsNullOrEmpty(el.TextContent))
            {
                parts.Add(el.TextContent);
            }

            foreach (var child in el.Children)
            {
                Walk(child);
            }
        }

        Walk(element);
        return string.Join(' ', parts);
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
        private readonly List<BotDelegationGrantMessage> _delegationGrants = [];
        public ConcurrentQueue<string> BotCalls { get; } = [];
        public Action<string>? OnDeleteBot { get; set; }
        public bool EnableBotDelegation { get; set; }
        public bool SupportsBotDelegation => EnableBotDelegation;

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

        public async Task DeleteBotAsync(string botId)
        {
            await Record($"bot.delete {botId}");
            OnDeleteBot?.Invoke(botId);
        }

        public Task<BotDelegationStateMessage> GetBotDelegationStateAsync(
            BotDelegationStateRequestMessage request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BotDelegationStateMessage
            {
                HostDeviceId = "cloud-1",
                HostName = "Octopus Cloud",
                Grants = [.. _delegationGrants.Where(g => g.RevokedAt is null && g.SourceBotId == request.BotId)],
            });

        public Task<BotDelegationDiscoveryListMessage> DiscoverBotDelegationTargetsAsync(
            BotRefMessage request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BotDelegationDiscoveryListMessage());

        public async Task<BotDelegationGrantMessage> GrantBotDelegationAsync(
            GrantBotDelegationMessage request,
            CancellationToken cancellationToken = default)
        {
            await Record($"delegation.grant {request.SourceBotId}->{request.TargetHostId}/{request.TargetBotId}:{request.AllowedScope}");
            var grant = new BotDelegationGrantMessage
            {
                Id = "grant-" + Guid.NewGuid().ToString("N")[..8],
                SourceHostId = "local",
                SourceBotId = request.SourceBotId,
                TargetHostId = request.TargetHostId,
                TargetBotId = request.TargetBotId,
                AllowedScope = request.AllowedScope,
                Note = request.Note,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _delegationGrants.Add(grant);
            return grant;
        }

        public async Task<BotDelegationGrantMessage> UpdateBotDelegationGrantAsync(
            UpdateBotDelegationGrantMessage request,
            CancellationToken cancellationToken = default)
        {
            await Record($"delegation.update {request.GrantId}:{request.AllowedScope}");
            var grant = _delegationGrants.FirstOrDefault(g => g.Id == request.GrantId && g.RevokedAt is null)
                ?? throw new RemoteException(RemoteMethods.NotFound, "Grant not found.");
            grant.AllowedScope = request.AllowedScope;
            if (request.UpdateNote)
            {
                grant.Note = request.Note;
            }

            return grant;
        }

        public async Task RevokeBotDelegationGrantAsync(
            RevokeBotDelegationGrantMessage request,
            CancellationToken cancellationToken = default)
        {
            await Record($"delegation.revoke {request.GrantId}");
            var grant = _delegationGrants.FirstOrDefault(g => g.Id == request.GrantId && g.RevokedAt is null)
                ?? throw new RemoteException(RemoteMethods.NotFound, "Grant not found.");
            grant.RevokedAt = DateTimeOffset.UtcNow;
        }

        public async Task<CancelBotDelegationTaskResultMessage> CancelBotDelegationTaskAsync(
            CancelBotDelegationTaskMessage request,
            CancellationToken cancellationToken = default)
        {
            await Record($"delegation.cancel {request.TaskId}");
            return new CancelBotDelegationTaskResultMessage { Canceled = true };
        }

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

        public Func<ConfigureBotConnectorMessage, BotMessage>? ConnectorConfigured { get; set; }

        public Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request) =>
            ConnectorConfigured is { } configure ? Task.FromResult(configure(request)) : RecordBot($"connector.add {request.AppId}");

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
