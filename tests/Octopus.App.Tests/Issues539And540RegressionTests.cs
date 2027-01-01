using AwA.Arc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for GitHub Issues #539 (live provider refresh in open sessions) and #540
/// (Bot provider &amp; channel persistence/projection).
/// </summary>
public sealed class Issues539And540RegressionTests
{
    [Fact]
    public async Task Adding_second_compatible_provider_refreshes_open_session_backends_live_539()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.Home);
        var projectDir = Path.Combine(paths.Root, "repo-539");
        Directory.CreateDirectory(projectDir);

        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new NoOpTransportFactory()));
            services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp => new AgentSessionService(
                sp.GetRequiredService<IAgentAccountDiscovery>(),
                [],
                [],
                sp.GetRequiredService<UserHome>().Path)));
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountDiscovery>(static sp => new AgentAccountDiscovery(
                sp.GetRequiredService<ISignalHub>(),
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                home: sp.GetRequiredService<UserHome>().Path)));
        };

        using var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        try
        {
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "repo-539", activate: true, ct);
            var providerService = AwAppHost.Get<IModelProviderService>();

            var first = await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "routin-ai-8",
                Name = "RoutinAI8",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://cn.routin.ai/v1",
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "gpt-6.3-astra", DisplayName = "GPT 6.3 Astra", Enabled = true }],
            }, "sk-test-1", ct);

            var pane = runtime.OpenAgentTab("codex", workingDirectory: projectDir);
            Assert.NotNull(pane);
            var controller = runtime.FindAgentSession(pane!.Id);
            Assert.NotNull(controller);

            Assert.Contains(
                controller!.State.Composer.EnginePicker.Backends,
                b => string.Equals(b.BackendRef, AgentBackendRefs.Provider(first.Id), StringComparison.Ordinal));

            var second = await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "routin-9",
                Name = "Routin9",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://cn.routin.ai/v1",
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "gpt-6.2-sol", DisplayName = "GPT 6.2 Sol", Enabled = true }],
            }, "sk-test-2", ct);

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (!controller.State.Composer.EnginePicker.Backends.Any(b =>
                       string.Equals(b.BackendRef, AgentBackendRefs.Provider(second.Id), StringComparison.Ordinal)))
            {
                Assert.True(DateTimeOffset.UtcNow < deadline, "Second provider did not appear in open session picker.");
                await Task.Delay(15, ct);
            }

            Assert.Contains(
                controller.State.Composer.EnginePicker.Backends,
                b => string.Equals(b.BackendRef, AgentBackendRefs.Provider(first.Id), StringComparison.Ordinal));
            Assert.Contains(
                controller.State.Composer.EnginePicker.Backends,
                b => string.Equals(b.BackendRef, AgentBackendRefs.Provider(second.Id), StringComparison.Ordinal));
        }
        finally
        {
            runtime.Dispose();
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public void HostProviderSettingsHelper_preserves_pool_backend_ref_540()
    {
        Assert.Equal(
            AgentBackendRefs.PoolBackendRef,
            HostProviderSettingsHelper.NormalizeHostBackendRef("pool:octopus"));
        Assert.Equal(
            "provider:abc123",
            HostProviderSettingsHelper.NormalizeHostBackendRef("  provider:abc123  "));
        Assert.Null(HostProviderSettingsHelper.NormalizeHostBackendRef("tunnel:tok"));
    }

    [Fact]
    public void BotHomeManager_manifest_persists_backend_ref_and_channels_540()
    {
        using var paths = new TempAppPaths();
        Directory.CreateDirectory(paths.Home);
        var home = new BotHomeManager(new BotRootOptions(paths.Home));
        var bot = new BotDefinition
        {
            Id = "bot-manifest-540",
            Name = "Ops Bot",
            Slug = "ops-bot",
            AgentId = "claude",
            BackendRef = "provider:p-123",
            Channels =
            [
                new BotChannelBinding
                {
                    Id = "ch-feishu-1",
                    ProviderId = "channel-feishu/feishu",
                    DisplayName = "Feishu Ops",
                    Enabled = true,
                },
            ],
        };

        home.EnsureHome(bot);
        var manifestPath = home.GetManifestPath(bot);
        Assert.True(File.Exists(manifestPath));

        var json = File.ReadAllText(manifestPath);
        var manifest = System.Text.Json.JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotHomeManifest>());
        Assert.NotNull(manifest);
        Assert.Equal("provider:p-123", manifest!.BackendRef);
        var ch = Assert.Single(manifest.Channels);
        Assert.Equal("ch-feishu-1", ch.Id);
        Assert.Equal("Feishu Ops", ch.DisplayName);
    }

    [Fact]
    public void Bridge_preserves_remote_channel_live_state_instead_of_static_enabled_540()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubScanner();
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
        bridge.Load();

        bridge.ApplyRemoteHostBots(
            "cloud-host-540",
            [
                new BotMessage
                {
                    Id = "remote-bot-540",
                    Name = "Cloud Ops",
                    Slug = "cloud-ops",
                    AgentId = "claude",
                    BackendRef = "provider:remote-prov-1",
                    Channels =
                    [
                        new BotChannelMessage
                        {
                            Id = "ch-err-1",
                            ProviderId = "channel-feishu/feishu",
                            DisplayName = "Feishu",
                            Enabled = true,
                            State = ChannelConnectionStates.Error,
                            LastError = "invalid token",
                        },
                    ],
                },
            ],
            hostDisplayName: "Cloud",
            isCloud: true);

        bridge.SetActiveDevice("cloud:cloud-host-540", "Cloud", isCloud: true);
        var channels = bridge.GetChannelsForBot("remote-bot-540");
        var ch = Assert.Single(channels);
        Assert.Equal(ChannelConnectionStates.Error, ch.StatusText);
        Assert.False(ch.IsConnected);
    }

    [Fact]
    public async Task Opening_provider_session_with_routed_model_id_normalizes_display_and_selects_provider_model()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.Home);
        var projectDir = Path.Combine(paths.Root, "repo-routed-model");
        Directory.CreateDirectory(projectDir);

        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new NoOpTransportFactory()));
            services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp => new AgentSessionService(
                sp.GetRequiredService<IAgentAccountDiscovery>(),
                [],
                [],
                sp.GetRequiredService<UserHome>().Path)));
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountDiscovery>(static sp => new AgentAccountDiscovery(
                sp.GetRequiredService<ISignalHub>(),
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                home: sp.GetRequiredService<UserHome>().Path)));
        };

        using var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        try
        {
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "repo-routed-model", activate: true, ct);
            var providerService = AwAppHost.Get<IModelProviderService>();

            var provider = await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "openai-codex-subscription",
                Name = "ChatGPT 订阅 (Codex)",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://api.example.invalid/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-6.3-astra", DisplayName = "GPT-6.3 Astra", Enabled = true, Tier = ModelSlotTier.Flagship },
                    new ManagedModelSpec { Id = "gpt-6.2-sol", DisplayName = "GPT-6.2 Sol", Enabled = true, Tier = ModelSlotTier.Balanced },
                ],
            }, "sk-test-1", ct);

            var pane = runtime.OpenAgentTab(
                "codex",
                workingDirectory: projectDir,
                launch: new AgentLaunchOptions
                {
                    BackendRef = AgentBackendRefs.Provider(provider.Id),
                    Model = AgentBackendRefs.FormatRoutedModel(provider.Id, "gpt-6.3-astra"),
                    Surface = AgentSurface.Gui,
                });
            Assert.NotNull(pane);
            var controller = runtime.FindAgentSession(pane!.Id);
            Assert.NotNull(controller);

            var composer = controller!.State.Composer;
            Assert.Equal("gpt-6.3-astra", composer.SelectedModelId);
            Assert.Equal("GPT-6.3 Astra", composer.SelectedModelLabel);
            Assert.Equal("GPT-6.3 Astra", composer.EnginePicker.PreviewEffortModelLabel);
            Assert.Contains(
                composer.EnginePicker.Models,
                m => string.Equals(m.EngineId, "codex", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.Id, "gpt-6.3-astra", StringComparison.Ordinal)
                    && m.IsSelected);
        }
        finally
        {
            runtime.Dispose();
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    private sealed class StubScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken ct = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class NoOpTransportFactory : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => new NoOpTransport();
    }

    private sealed class NoOpTransport : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived { add { } remove { } }
        public bool IsConnected { get; private set; }
        public string? SessionId { get; private set; }
        public int ProtocolVersion => AcpProtocolConstants.DefaultPreferredProtocolVersion;
        public string SourceLabel => "noop";
        public AcpSessionModeState? Modes => null;
        public AcpSessionModelState? Models => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            SessionId = request.ResumeSessionId ?? "noop-1";
            IsConnected = true;
            return Task.FromResult(new AcpSessionStartResult { Kind = "new", SessionId = SessionId });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
