using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Explorer.Search;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteBotChannelTests
{
    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(Values.TryGetValue($"{service}:{account}", out var val) ? val : null);

        public Task SetAsync(string service, string account, string secret, CancellationToken cancellationToken = default)
        {
            Values[$"{service}:{account}"] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            Values.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }

    [AvaloniaFact]
    public async Task Legacy_remote_host_without_bot_channels_disables_all_add_buttons_and_shows_hint()
    {
        var bots = AppHost.Get<IBotService>();
        var projects = AppHost.Get<IProjectService>();
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var hostWorkspace = AppHost.Get<HostWorkspace>();
        var hostBot = bots.CreateBot(new NewBotRequest("CloudOps", "claude", "#2f9e63", "blank", null));
        var controller = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        var hostIdentity = DeviceIdentity.Create();
        var peers = new PairedPeerStore(null);
        peers.Add(controller.PublicKey, new DeviceDescription("Controller", DeviceKind.Desktop));

        var legacyHello = new HelloMessage
        {
            AppVersion = "1.0.3062",
            Capabilities = [RemoteMethods.CapabilityBots, RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityAcpGui],
        };
        var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("CloudHostLegacy", DeviceKind.Desktop),
            peers,
            hostWorkspace,
            legacyHello);

        var prevDial = runtime.Dial;
        var hostAddr = hostIdentity.Id + ".invalid";
        runtime.Dial = (address, ct) =>
        {
            if (address.Host != hostAddr) return prevDial(address, ct);
            var (clientSide, serverSide) = InMemoryTransport.CreatePair();
            _ = hostService.ServeAsync(serverSide);
            return Task.FromResult<IMessageTransport>(clientSide);
        };
        runtime.Hosts.Add(hostIdentity.PublicKey, new DeviceDescription("CloudHostLegacy", DeviceKind.Desktop), [$"ws://{hostAddr}/"]);

        var dialogs = AppHost.Get<IDialogService>();
        using var shared = new SharedBotsViewModel(runtime, projects, bots, dialogs);
        using var panelVm = new BotRightPanelViewModel(
            bots,
            dialogs,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IFileOpener>(),
            AppHost.Get<FileTreeViewModel>(),
            AppHost.Get<FileSearchViewModel>(),
            channelRuntime: AppHost.Get<BotChannelRuntime>(),
            channelStore: AppHost.Get<IBotChannelStore>());
        panelVm.UseSharedBots(shared, null);
        var panel = new BotRightPanelView { DataContext = panelVm };
        var window = new Window { Width = 420, Height = 720, Content = panel };
        window.Show();

        try
        {
            await runtime.ConnectAsync(hostIdentity.Id);
            await UntilAsync(() => shared.Hosts.Any(h => h.HostId == hostIdentity.Id && h.Bots.Any(b => b.Id == hostBot.Id)));
            var row = shared.Hosts.Single(h => h.HostId == hostIdentity.Id).Bots.Single(b => b.Id == hostBot.Id);
            row.SelectCommand.Execute(null);
            panelVm.Tab = BotRightTab.Channels;
            await UntilAsync(() => panelVm.IsChannelsTab && panelVm.ShowRemoteChannelsUnavailableHint);

            Assert.False(shared.SupportsChannels);
            Assert.False(panelVm.CanManageChannels);
            Assert.False(panelVm.CanBrowseChannelMarketplace);
            Assert.True(panelVm.ShowRemoteChannelsUnavailableHint);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotChannelsRemoteUnsupportedHint), panelVm.RemoteChannelsUnavailableHint);

            // Even when quick-connect official provider buttons exist, every button must be disabled when the host lacks bot.channels.
            panelVm.OfficialChannelProviders.Add(new ChannelProviderDescriptor(
                PluginId: "octopus.channel-telegram",
                ChannelId: "telegram",
                ProviderId: "octopus.channel-telegram/telegram",
                Title: "Telegram",
                Icon: null,
                Description: null,
                PluginName: "Telegram",
                IsBuiltin: true,
                Auth: new ChannelAuthContribution("form", []),
                Settings: [],
                Capabilities: new ChannelCapabilities(),
                Localized: PluginLocalized.Empty));
            await UntilAsync(() => panel.GetVisualDescendants().OfType<TKCode.Arc.Button>()
                .Any(b => b.DataContext is ChannelProviderDescriptor));

            var addButton = panel.GetVisualDescendants().OfType<TKCode.Arc.Button>()
                .First(b => Equals(b.Content, AppLangResources.Get(AppLangResourceKind.BotChannelsAddButton)));
            Assert.False(addButton.IsEnabled);

            var providerButtons = panel.GetVisualDescendants().OfType<TKCode.Arc.Button>()
                .Where(b => b.DataContext is ChannelProviderDescriptor)
                .ToList();
            Assert.NotEmpty(providerButtons);
            Assert.All(providerButtons, b => Assert.False(b.IsEnabled));

            // Should cleanly no-op instead of attempting local dialog or RPC on an unsupported host.
            await panelVm.OpenChannelWizardCommand.ExecuteAsync(providerButtons[0].CommandParameter);
            Assert.True(panelVm.IsChannelListView);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await runtime.DisconnectAsync(hostIdentity.Id);
            await hostService.DisposeAsync();
            hostIdentity.Dispose();
            bots.DeleteBot(hostBot.Id);
        }
    }

    [AvaloniaFact]
    public async Task Remote_host_bot_channels_end_to_end_covers_providers_verify_create_detail_pairing_and_remove()
    {
        var tempRoot = Directory.CreateTempSubdirectory("octo-remote-ch-").FullName;
        var builtinRoot = Path.Combine(tempRoot, "builtin");
        var pluginDir = Path.Combine(builtinRoot, "octopus.channel-echo");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), """
        {
          "schema": 1,
          "id": "octopus.channel-echo",
          "name": "Echo Channel",
          "version": "1.0.0",
          "builtin": true,
          "engines": { "api": 0 },
          "main": "main.js",
          "activation": ["onChannel:echo"],
          "permissions": { "channels": true },
          "contributes": {
            "channels": [
              {
                "id": "echo",
                "title": "Echo IM",
                "icon": "lucide:radio",
                "description": "Echo test IM platform",
                "auth": {
                  "kind": "form",
                  "fields": [
                    { "key": "botToken", "type": "secret", "label": "Bot Token", "placeholder": "token" }
                  ]
                },
                "capabilities": {
                  "conversations": ["dm", "group"],
                  "streaming": { "mode": "edit", "minIntervalMs": 500, "groupMinIntervalMs": 1000 },
                  "edit": true,
                  "media": { "outbound": ["file"] }
                }
              }
            ]
          }
        }
        """);
        File.WriteAllText(Path.Combine(pluginDir, "main.js"), """
        import { channels } from 'octopus';
        export function activate(ctx) {
          ctx.subscriptions.push(channels.register('echo', {
            async verify(creds) {
              if (!creds || creds.botToken !== 'secret-token-42') {
                return { ok: false, error: 'Bad token' };
              }
              return { ok: true, accountId: 'echo-bot', displayName: 'Echo Cloud Bot' };
            },
            async start(conn) { conn.status('online', 'connected'); },
            async stop(conn) { conn.status('offline', 'stopped'); },
            async send() { return { ok: true, messageId: 'm1' }; }
          }));
        }
        """);

        var services = new ServiceCollection();
        if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
        else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
        else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

        var secrets = new MemorySecretStore();
        services.AddOctopusHeadlessRuntime();
        services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new TempAppPaths(tempRoot)));
        services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secrets));
        services.Replace(ServiceDescriptor.Singleton<IPluginRuntimeFactory, JauntPluginRuntimeFactory>());
        services.Replace(ServiceDescriptor.Singleton<IPluginCatalog>(sp =>
        {
            SemanticVersion.TryParse("1.0.0", out var ver);
            return new PluginCatalog(
                sp.GetRequiredService<PluginPaths>(),
                sp.GetRequiredService<IPluginStateStore>(),
                PluginHostInfo.Current(ver),
                new PluginCatalogOptions { BuiltinRoots = [builtinRoot] });
        }));

        await using var hostProvider = services.BuildServiceProvider();
        try
        {
            hostProvider.GetRequiredService<ISettingsStore>().Load();
            hostProvider.GetRequiredService<IPluginStateStore>().Load();
            var hostWorkspace = hostProvider.GetRequiredService<HeadlessHostWorkspace>();
            await hostWorkspace.InitializeAsync(deferAgentScan: true);
            await hostProvider.GetRequiredService<PluginManager>().StartAsync();
            await hostProvider.GetRequiredService<BotChannelRuntime>().StartAsync();

            var hostBots = hostProvider.GetRequiredService<IBotService>();
            var hostBot = hostBots.CreateBot(new NewBotRequest("CloudChannelBot", "claude", "#2f9e63", "blank", null));

            var controller = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
            var hostIdentity = DeviceIdentity.Create();
            var peers = new PairedPeerStore(null);
            peers.Add(controller.PublicKey, new DeviceDescription("Controller", DeviceKind.Desktop));
            var hello = HeadlessHostHello.Build();
            Assert.Contains(RemoteMethods.CapabilityBotChannels, hello.Capabilities);

            var hostService = new RemoteHostService(
                hostIdentity,
                () => new DeviceDescription("CloudHost", DeviceKind.Desktop),
                peers,
                hostWorkspace,
                hello);

            var runtime = AppHost.Get<RemoteClientRuntime>();
            var prevDial = runtime.Dial;
            var hostAddr = hostIdentity.Id + ".invalid";
            runtime.Dial = (address, ct) =>
            {
                if (address.Host != hostAddr) return prevDial(address, ct);
                var (clientSide, serverSide) = InMemoryTransport.CreatePair();
                _ = hostService.ServeAsync(serverSide);
                return Task.FromResult<IMessageTransport>(clientSide);
            };
            runtime.Hosts.Add(hostIdentity.PublicKey, new DeviceDescription("CloudHost", DeviceKind.Desktop), [$"ws://{hostAddr}/"]);

            var dialogs = AppHost.Get<IDialogService>();
            using var shared = new SharedBotsViewModel(runtime, AppHost.Get<IProjectService>(), AppHost.Get<IBotService>(), dialogs);
            using var panelVm = new BotRightPanelViewModel(
                AppHost.Get<IBotService>(),
                dialogs,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IFileOpener>(),
                AppHost.Get<FileTreeViewModel>(),
                AppHost.Get<FileSearchViewModel>(),
                channelRuntime: AppHost.Get<BotChannelRuntime>(),
                channelStore: AppHost.Get<IBotChannelStore>());
            panelVm.UseSharedBots(shared, null);

            try
            {
                await runtime.ConnectAsync(hostIdentity.Id);
                await UntilAsync(() => shared.Hosts.Any(h => h.HostId == hostIdentity.Id && h.Bots.Any(b => b.Id == hostBot.Id)));
                var row = Assert.Single(shared.Hosts.Single(h => h.HostId == hostIdentity.Id).Bots);
                row.SelectCommand.Execute(null);
                panelVm.Tab = BotRightTab.Channels;

                await UntilAsync(() => shared.SupportsChannels && panelVm.CanManageChannels);
                Assert.False(panelVm.ShowRemoteChannelsUnavailableHint);
                Assert.False(panelVm.CanBrowseChannelMarketplace);

                // Drive setup wizard against RemoteBotChannelBackend
                using var backend = new RemoteBotChannelBackend(row, shared);
                using var wizard = new ChannelSetupDialogViewModel(backend);
                Assert.False(wizard.ShowMarketplace);
                await UntilAsync(() => wizard.Providers.Any(p => p.ProviderId == "octopus.channel-echo/echo"));

                wizard.SelectProviderCommand.Execute(wizard.Providers.Single(p => p.ProviderId == "octopus.channel-echo/echo"));
                Assert.Equal(2, wizard.Step);
                var tokenField = Assert.Single(wizard.AuthFields);
                tokenField.Value = "wrong";
                await wizard.VerifyCommand.ExecuteAsync(null);
                Assert.False(wizard.IsVerified);
                Assert.True(wizard.HasError);

                tokenField.Value = "secret-token-42";
                await wizard.VerifyCommand.ExecuteAsync(null);
                Assert.True(wizard.IsVerified);
                Assert.Equal("echo-bot", wizard.VerifiedAccountId);
                Assert.Equal("Echo Cloud Bot", wizard.DisplayName);

                wizard.NextToStep3Command.Execute(null);
                Assert.Equal(3, wizard.Step);
                wizard.SelectedPermission = ChannelPermissions.ReadOnly;
                wizard.SelectedGroupPolicy = ChannelGroupPolicies.All;
                wizard.SelectedStreamMode = ChannelStreamModes.Edit;
                await wizard.FinishCommand.ExecuteAsync(null);
                Assert.Equal(4, wizard.Step);
                Assert.False(string.IsNullOrWhiteSpace(wizard.PairingCode));

                // Host secret store persisted credentials; wire DTOs never expose secret text.
                Assert.Contains(secrets.Values.Values, v => v.Contains("secret-token-42", StringComparison.Ordinal));
                await UntilAsync(() => panelVm.HasChannels && panelVm.Channels.Count == 1);

                var card = Assert.Single(panelVm.Channels);
                Assert.Equal("Echo Cloud Bot", card.DisplayName);
                Assert.True(card.CanOperate);
                Assert.True(card.HasPendingPairing);
                var wireJson = System.Text.Json.JsonSerializer.Serialize(row.Message, RemoteJsonContext.Default.BotMessage);
                Assert.DoesNotContain("secret-token-42", wireJson, StringComparison.Ordinal);

                // Open detail view via card command -> loads remote detail/pairing and edits settings
                card.OpenDetailCommand.Execute(null);
                await UntilAsync(() => panelVm.IsChannelDetailView && panelVm.SelectedChannelDetail is not null);
                var detail = panelVm.SelectedChannelDetail!;
                await detail.RefreshAsync();
                Assert.Single(detail.PendingRequests);

                detail.SelectedPermission = ChannelPermissions.Ask;
                detail.LongReplyAsFile = false;
                await UntilAsync(() =>
                {
                    var ch = hostBots.Bots.Single(b => b.Id == hostBot.Id).Channels[0];
                    return ch.Permission == ChannelPermissions.Ask && !ch.Delivery.LongReplyAsFile;
                });

                // Reject the host-issued pairing request, then simulate an inbound user pairing request and approve as owner over RPC
                var pendingVm = Assert.Single(detail.PendingRequests);
                Assert.Equal(wizard.PairingCode, pendingVm.Code);
                pendingVm.RejectCommand.Execute(null);
                await UntilAsync(() => hostBots.Bots.Single(b => b.Id == hostBot.Id).Channels[0].Access.PendingRequests.Count == 0);

                hostBots.MutateChannels(hostBot.Id, list =>
                {
                    var binding = list.Single(c => c.Id == card.BindingId);
                    binding.Access.PendingRequests.Add(new ChannelPendingRequest
                    {
                        Code = "PAIR-7788",
                        Sender = new ChannelIdentity { Id = "u-alice", Name = "Alice" },
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
                    });
                    return true;
                });
                await UntilAsync(() => detail.PendingRequests.Any(p => p.Code == "PAIR-7788"));
                var inboundVm = detail.PendingRequests.Single(p => p.Code == "PAIR-7788");
                inboundVm.ApproveAsOwnerCommand.Execute(null);
                await UntilAsync(() => hostBots.Bots.Single(b => b.Id == hostBot.Id).Channels[0].Access.Owners.Any(o => o.Id == "u-alice"));
                Assert.Empty(hostBots.Bots.Single(b => b.Id == hostBot.Id).Channels[0].Access.PendingRequests);

                // Toggle off over RPC
                card.IsEnabled = false;
                await UntilAsync(() => !hostBots.Bots.Single(b => b.Id == hostBot.Id).Channels[0].Enabled);

                // Remove channel over RPC -> removes binding and secret
                var client = runtime.ClientOf(hostIdentity.Id)!;
                await client.RemoveBotChannelAsync(hostBot.Id, card.BindingId, TestContext.Current.CancellationToken);
                await UntilAsync(() => panelVm.HasNoChannels);
                Assert.Empty(hostBots.Bots.Single(b => b.Id == hostBot.Id).Channels);
                Assert.DoesNotContain(secrets.Values.Values, v => v.Contains("secret-token-42", StringComparison.Ordinal));
            }
            finally
            {
                panelVm.SelectedChannelDetail?.Dispose();
                Dispatcher.UIThread.RunJobs();
                await runtime.DisconnectAsync(hostIdentity.Id);
                await hostService.DisposeAsync();
                hostIdentity.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task UntilAsync(Func<bool> predicate, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            Frames.Pump();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Frames.Pump();
        Assert.True(predicate());
    }
}
