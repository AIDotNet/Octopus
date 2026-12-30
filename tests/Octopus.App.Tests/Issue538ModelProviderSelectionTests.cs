using System.Reflection;
using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue538ModelProviderSelectionTests
{
    [Fact]
    public async Task TrySwitchProvider_rejects_hot_switch_when_confirmed_transport_model_differs_from_requested_model()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedSelectionEnv();
        var transportFactory = new RecordingMultiAgentTransportFactory();

        try
        {
            await env.ConfigureHostAsync(transportFactory, ct);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectDir = Path.Combine(env.Root, "repo");
            Directory.CreateDirectory(projectDir);
            await runtime.AddProjectAsync(projectDir, "Repo", activate: true, ct);

            // Launch Qwen (Env strategy with OpenAIChat protocol that supports gateway hot-switch) on chat-a.
            var pane = runtime.OpenAgentTab(
                agentId: "qwen",
                launch: new AgentLaunchOptions
                {
                    BackendRef = AgentBackendRefs.Provider("chat-a"),
                    Model = "gpt-5.4-mini",
                });
            Assert.NotNull(pane);
            var tabId = pane!.Id;
            var controller = runtime.FindAgentSession(tabId);
            Assert.NotNull(controller);

            await WaitUntilAsync(
                () => transportFactory.StartRequests.Count == 1
                    && controller!.IsModelConfirmedOnTransport("gpt-5.4-mini"),
                ct);

            // Simulate AwAgentComposerView.HandleModelSelected: it updates SelectedModelId with
            // suppressTransportSync: true BEFORE invoking OnSwitchAgent -> SwitchAgentOnTabAsync.
            runtime.PreviewEngineInPicker(tabId, "qwen", AgentBackendRefs.Provider("chat-b"));
            controller!.State.Composer.SetSelectedModel(
                "gpt-5.6-sol",
                "5.6 Sol",
                "openai",
                suppressTransportSync: true);
            Assert.Equal("gpt-5.6-sol", controller.ActiveModelId);
            Assert.False(controller.IsModelConfirmedOnTransport("gpt-5.6-sol"));

            await runtime.SwitchAgentOnTabAsync(tabId, "qwen", "gpt-5.6-sol", ct);

            // Because the live transport was still confirmed on gpt-5.4-mini, TrySwitchProvider
            // must return false so the transport restarts and applies gpt-5.6-sol on chat-b.
            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Equal("gpt-5.6-sol", transportFactory.StartRequests[1].InitialModelId);
            Assert.Contains(transportFactory.AllConfigCalls, static c => c.ConfigId == "model" && c.Value == "gpt-5.6-sol");
            Assert.True(controller.IsModelConfirmedOnTransport("gpt-5.6-sol"));
            Assert.Equal(AgentBackendRefs.Provider("chat-b"), controller.LaunchedBackendRef);
            Assert.Equal("gpt-5.6-sol", controller.State.Composer.SelectedModelId);

            // Now switch back to chat-a with the SAME confirmed model (gpt-5.6-sol):
            // TrySwitchProvider succeeds as an in-place hot-switch without restarting the process.
            runtime.PreviewEngineInPicker(tabId, "qwen", AgentBackendRefs.Provider("chat-a"));
            await runtime.SwitchAgentOnTabAsync(tabId, "qwen", "gpt-5.6-sol", ct);

            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Equal(AgentBackendRefs.Provider("chat-a"), controller.LaunchedBackendRef);
            Assert.Null(controller.ConfiguredInitialModelId);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task TrySwitchProvider_direct_compares_confirmed_transport_model_and_prefix_instead_of_ui_ActiveModelId()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var secrets = new InMemorySecretStore();
        var providerStore = new JsonProviderStore(session.Paths);
        using var providerService = new ModelProviderService(providerStore, secrets);
        var materializer = new ProviderMaterializer(session.Paths, session.Paths.Home);
        using var gateway = new ProviderGateway(providerService);
        var resolver = new AgentBackendResolver(providerService, materializer, gateway: gateway);
        var catalog = new AgentCatalog(session.Paths);
        var qwenDef = catalog.Find("qwen");
        Assert.NotNull(qwenDef);

        await providerService.SaveAsync(new ModelProviderRecord
        {
            Id = "prov-a",
            Name = "Provider A",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://prov-a.example/v1",
            Enabled = true,
            Models =
            [
                new ManagedModelSpec { Id = "gpt-5.4-mini", Enabled = true },
                new ManagedModelSpec { Id = "gpt-5.6-sol", Enabled = true },
            ],
        }, "sk-a", ct);
        await providerService.SaveAsync(new ModelProviderRecord
        {
            Id = "prov-b",
            Name = "Provider B",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://prov-b.example/v1",
            Enabled = true,
            Models =
            [
                new ManagedModelSpec { Id = "gpt-5.4-mini", Enabled = true },
                new ManagedModelSpec { Id = "gpt-5.6-sol", Enabled = true },
            ],
        }, "sk-b", ct);

        var profile = new AgentProfile();
        var resolvedA = await resolver.ResolveAsync(
            qwenDef!,
            profile,
            project: null,
            new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider("prov-a"), Model = "gpt-5.4-mini" },
            ct);
        Assert.NotNull(resolvedA.Lease);
        Assert.NotNull(resolvedA.Environment);

        var transport = new StaticDefaultFakeTransport(defaultModel: "openai/gpt-5.4-mini", rejectCustomConfigOption: false);
        var state = new AwAgentGuiTabState
        {
            AgentId = "qwen",
            AgentName = "Qwen Code",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport)
        {
            ConfiguredBackendRef = AgentBackendRefs.Provider("prov-a"),
            AccountEnvironment = resolvedA.Environment,
            ModelPrefix = "openai/",
        };
        controller.PrepareBackendBeforeConnectAsync = _ =>
        {
            controller.SetProviderLease(resolvedA.Lease);
            return Task.CompletedTask;
        };
        await controller.StartAsync(cancellationToken: ct);

        Assert.True(controller.IsModelConfirmedOnTransport("gpt-5.4-mini"));

        // UI updates ActiveModelId before TrySwitchProvider runs (mirroring HandleModelSelected).
        state.Composer.SetSelectedModel("gpt-5.6-sol", "5.6 Sol", "openai", suppressTransportSync: true);
        Assert.Equal("gpt-5.6-sol", controller.ActiveModelId);

        // Resolve provider B with identical env (same OPENAI_MODEL) to prove model mismatch itself rejects hot-switch.
        var resolvedBForCheck = await resolver.ResolveAsync(
            qwenDef!,
            profile,
            project: null,
            new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider("prov-b"), Model = "gpt-5.4-mini" },
            ct);
        using (resolvedBForCheck.Lease)
        {
            // Model differs from _confirmedTransportModelId -> MUST reject hot-switch even though ActiveModelId matches!
            Assert.False(controller.TrySwitchProvider(
                resolvedBForCheck.Lease,
                resolvedBForCheck.Environment,
                AgentBackendRefs.Provider("prov-b"),
                "gpt-5.6-sol",
                "openai/"));
            // Model matches but ModelPrefix changed -> MUST reject hot-switch!
            Assert.False(controller.TrySwitchProvider(
                resolvedBForCheck.Lease,
                resolvedBForCheck.Environment,
                AgentBackendRefs.Provider("prov-b"),
                "gpt-5.4-mini",
                nextModelPrefix: null));
        }

        // Model matches _confirmedTransportModelId (with prefix) and prefix unchanged -> hot-switch succeeds.
        var resolvedBSameModel = await resolver.ResolveAsync(
            qwenDef!,
            profile,
            project: null,
            new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider("prov-b"), Model = "gpt-5.4-mini" },
            ct);
        using (resolvedBSameModel.Lease)
        {
            controller.ConfiguredInitialModelId = "gpt-5.4-mini";
            Assert.True(controller.TrySwitchProvider(
                resolvedBSameModel.Lease,
                resolvedBSameModel.Environment,
                AgentBackendRefs.Provider("prov-b"),
                "gpt-5.4-mini",
                "openai/"));
        }

        Assert.Equal(AgentBackendRefs.Provider("prov-b"), controller.LaunchedBackendRef);
        Assert.Null(controller.ConfiguredInitialModelId);
    }

    [Fact]
    public async Task StartAsync_reconnect_preserves_user_selected_custom_provider_model_when_adapter_reports_default()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new StaticDefaultFakeTransport(defaultModel: "gpt-5.4-mini", rejectCustomConfigOption: false);
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Composer.RunningBackendRef = AgentBackendRefs.Provider("custom-proxy");
        state.Composer.EnginePicker.SelectedEngineId = "codex";
        state.Composer.EnginePicker.Models.Add(new AwEngineModelItem("deepseek-r1-custom", "codex", "DeepSeek R1", Meta: "Custom Proxy", IsSelected: true));
        state.Composer.SetSelectedModel("deepseek-r1-custom", "DeepSeek R1", "deepseek", suppressTransportSync: true);

        await using var controller = new AwAcpSessionController(state, transport)
        {
            ConfiguredBackendRef = AgentBackendRefs.Provider("custom-proxy"),
            ConfiguredInitialModelId = "deepseek-r1-custom",
        };

        await controller.StartAsync(cancellationToken: ct);
        Assert.Null(controller.ConfiguredInitialModelId);
        Assert.Equal("deepseek-r1-custom", state.Composer.SelectedModelId);
        Assert.Contains(transport.ConfigCalls, static c => c.ConfigId == "model" && c.Value == "deepseek-r1-custom");

        // Simulate idle disconnect & reconnect when ConfiguredInitialModelId is now null.
        await controller.StartAsync(resumeSessionId: transport.SessionId, cancellationToken: ct);

        Assert.Equal(2, transport.StartRequests.Count);
        Assert.Equal("deepseek-r1-custom", transport.StartRequests[1].InitialModelId);
        Assert.Equal(2, transport.ConfigCalls.Count(static c => c.ConfigId == "model" && c.Value == "deepseek-r1-custom"));
        Assert.Equal("deepseek-r1-custom", state.Composer.SelectedModelId);
        Assert.Single(state.Composer.EnginePicker.Models, static m => m.Id == "deepseek-r1-custom");
    }

    [Fact]
    public async Task SendAgentPrompt_does_not_restart_following_takeover_or_committed_backend_and_clears_preview_cache()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedSelectionEnv();
        var transportFactory = new RecordingMultiAgentTransportFactory();

        try
        {
            await env.ConfigureHostAsync(transportFactory, ct);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectDir = Path.Combine(env.Root, "repo");
            Directory.CreateDirectory(projectDir);
            await runtime.AddProjectAsync(projectDir, "Repo", activate: true, ct);

            var takeovers = AwAppHost.Get<AgentTakeoverService>();
            Assert.Equal(TakeoverResult.Applied, await takeovers.ApplyAsync("codex", "hd2y-sub2api", cancellationToken: ct));

            var pane = runtime.OpenAgentTab("codex");
            Assert.NotNull(pane);
            var tabId = pane!.Id;
            var controller = runtime.FindAgentSession(tabId);
            Assert.NotNull(controller);

            await WaitUntilAsync(
                () => transportFactory.StartRequests.Count == 1
                    && controller!.LaunchedBackendRef == AgentBackendRefs.Provider("hd2y-sub2api"),
                ct);
            Assert.True(controller!.FollowsTakeover);

            // Preview the SAME backend already running under takeover, then send two prompts.
            // FollowsTakeover must NOT cause HasPendingAgentSwitch to falsely trigger a switch on every send.
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("hd2y-sub2api"));

            Assert.True(await runtime.SendAgentPromptAsync(tabId, MakePayload("first"), ct));
            Assert.True(await runtime.SendAgentPromptAsync(tabId, MakePayload("second"), ct));

            Assert.Single(transportFactory.StartRequests);
            Assert.True(controller.FollowsTakeover);
            Assert.Equal(2, transportFactory.PromptRuns.Count);

            // Now preview a DIFFERENT backend, commit it via SwitchAgentOnTabAsync, and verify the preview cache
            // is cleared so subsequent sends do not re-trigger SwitchAgentCoreAsync.
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("alt-openai"));
            await runtime.SwitchAgentOnTabAsync(tabId, "codex", "gpt-5.6-sol", ct);
            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.False(controller.FollowsTakeover);
            Assert.Equal(AgentBackendRefs.Provider("alt-openai"), controller.LaunchedBackendRef);

            Assert.True(await runtime.SendAgentPromptAsync(tabId, MakePayload("third"), ct));
            Assert.True(await runtime.SendAgentPromptAsync(tabId, MakePayload("fourth"), ct));
            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Equal(4, transportFactory.PromptRuns.Count);

            // Preview another backend, then cancel the preview -> sending must stay on alt-openai without restart.
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("hd2y-sub2api"));
            runtime.CancelEnginePickerPreview(tabId);

            Assert.True(await runtime.SendAgentPromptAsync(tabId, MakePayload("fifth"), ct));
            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Equal(AgentBackendRefs.Provider("alt-openai"), controller.LaunchedBackendRef);

            // Preview another backend, then click back to running backend alt-openai and pick a different model
            // after SetSelectedModel(..., suppressTransportSync: true) -> live transport MUST still switch model.
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("hd2y-sub2api"));
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("alt-openai"));
            controller.State.Composer.SetSelectedModel("gpt-5.4-mini", "5.4 mini", "openai", suppressTransportSync: true);
            await runtime.SwitchAgentOnTabAsync(tabId, "codex", "gpt-5.4-mini", ct);

            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Contains(transportFactory.AllConfigCalls, static c => c.ConfigId == "model" && c.Value == "gpt-5.4-mini");
            Assert.True(controller.IsModelConfirmedOnTransport("gpt-5.4-mini"));
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public void TurnBridge_preserves_managed_provider_models_and_custom_or_pending_model_on_runtime_updates()
    {
        // (a) Managed provider backend: AcpModelsUpdatedEvent and AcpConfigOptionsUpdatedEvent must not wipe
        // the provider's model catalog or revert SelectedModelId back to Models[0].
        var providerState = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
        };
        providerState.Composer.RunningBackendRef = AgentBackendRefs.Provider("deepseek-proxy");
        providerState.Composer.EnginePicker.SelectedEngineId = "codex";
        providerState.Composer.EnginePicker.Models.Add(new AwEngineModelItem("deepseek-chat", "codex", "DeepSeek Chat", Meta: "DeepSeek Proxy"));
        providerState.Composer.EnginePicker.Models.Add(new AwEngineModelItem("deepseek-reasoner", "codex", "DeepSeek Reasoner", Meta: "DeepSeek Proxy", IsSelected: true));
        providerState.Composer.SetSelectedModel("deepseek-reasoner", "DeepSeek Reasoner", "deepseek", suppressTransportSync: true);

        using var providerBridge = new AwAgentTurnBridge(providerState);
        var gen = providerBridge.BeginSession(1);

        providerBridge.EnqueueEvent(
            new AcpModelsUpdatedEvent(new AcpSessionModelState
            {
                CurrentModelId = "gpt-5.4-mini",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "gpt-5.4-mini", Name = "5.4 mini" },
                    new AcpModelInfo { ModelId = "gpt-5.4", Name = "5.4" },
                ],
            }),
            gen);
        providerBridge.EnqueueEvent(
            new AcpConfigOptionsUpdatedEvent(
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    CurrentValue = "gpt-5.4-mini",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "gpt-5.4-mini", Name = "5.4 mini" },
                        new AcpConfigSelectOption { Value = "gpt-5.4", Name = "5.4" },
                    ],
                },
            ]),
            gen);

        Assert.Equal("deepseek-reasoner", providerState.Composer.SelectedModelId);
        Assert.Equal(["deepseek-chat", "deepseek-reasoner"], providerState.Composer.EnginePicker.Models.Select(static m => m.Id));

        // (b) Native backend with custom model not in adapter's static list: must NOT revert to Models[0].
        var customState = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
        };
        customState.Composer.RunningBackendRef = AgentBackendRefs.Account(AgentAccountRecord.DefaultId);
        customState.Composer.EnginePicker.SelectedEngineId = "codex";
        customState.Composer.SetSelectedModel("my-custom-ft-model", "my-custom-ft-model", "codex", suppressTransportSync: true);

        using var customBridge = new AwAgentTurnBridge(customState);
        var customGen = customBridge.BeginSession(1);

        customBridge.EnqueueEvent(
            new AcpModelsUpdatedEvent(new AcpSessionModelState
            {
                CurrentModelId = "gpt-5.4-mini",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "gpt-5.4-mini", Name = "5.4 mini" },
                    new AcpModelInfo { ModelId = "gpt-5.4", Name = "5.4" },
                ],
            }),
            customGen);
        customBridge.EnqueueEvent(
            new AcpConfigOptionsUpdatedEvent(
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    CurrentValue = "my-custom-ft-model",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "gpt-5.4-mini", Name = "5.4 mini" },
                        new AcpConfigSelectOption { Value = "gpt-5.4", Name = "5.4" },
                    ],
                },
            ]),
            customGen);

        Assert.Equal("my-custom-ft-model", customState.Composer.SelectedModelId);

        // (c) Native backend with pending user model switch: stale adapter event must not overwrite SelectedModelId.
        var pendingState = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
        };
        pendingState.Composer.RunningBackendRef = AgentBackendRefs.Account(AgentAccountRecord.DefaultId);
        pendingState.Composer.EnginePicker.SelectedEngineId = "codex";
        pendingState.Composer.SetSelectedModel("gpt-5.4", "5.4", "openai", suppressTransportSync: true);

        using var pendingBridge = new AwAgentTurnBridge(pendingState)
        {
            HasPendingModelSelection = static () => true,
        };
        var pendingGen = pendingBridge.BeginSession(1);

        pendingBridge.EnqueueEvent(
            new AcpConfigOptionsUpdatedEvent(
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    CurrentValue = "gpt-5.4-mini",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "gpt-5.4-mini", Name = "5.4 mini" },
                        new AcpConfigSelectOption { Value = "gpt-5.4", Name = "5.4" },
                    ],
                },
            ]),
            pendingGen);

        Assert.Equal("gpt-5.4", pendingState.Composer.SelectedModelId);
    }

    [Fact]
    public void Composer_dismissing_engine_picker_rolls_back_backend_preview_even_when_RunningBackendRef_is_empty()
    {
        using var session = AwTestApp.Fresh();
        var composer = new AwComposerState
        {
            AgentId = "codex",
            RunningBackendRef = string.Empty,
        };
        composer.EnginePicker.SelectedEngineId = "codex";
        composer.EnginePicker.SelectedBackendRef = string.Empty;

        var cancelCalls = 0;
        var backendCalls = new List<(string EngineId, string BackendRef)>();
        var view = new AwAgentComposerView
        {
            State = composer,
            OnBackendSelected = (engineId, backendRef) =>
            {
                backendCalls.Add((engineId, backendRef));
                composer.EnginePicker.SelectedBackendRef = backendRef;
            },
            OnCancelEnginePickerPreview = () =>
            {
                cancelCalls++;
                composer.EnginePicker.SelectedBackendRef = string.Empty;
            },
        };

        using var mounted = session.MountNode(view, new Size(920, 320));
        var openMethod = typeof(AwAgentComposerView).GetMethod(
            "HandleEnginePickerOpenChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var backendMethod = typeof(AwAgentComposerView).GetMethod(
            "HandleBackendSelected",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(openMethod);
        Assert.NotNull(backendMethod);

        // Open picker with RunningBackendRef == "", preview a provider, then dismiss without committing.
        openMethod!.Invoke(view, [true]);
        backendMethod!.Invoke(view, ["codex", AgentBackendRefs.Provider("hd2y-sub2api")]);
        Assert.Equal(AgentBackendRefs.Provider("hd2y-sub2api"), composer.EnginePicker.SelectedBackendRef);

        openMethod.Invoke(view, [false]);
        Assert.Equal(1, cancelCalls);
        Assert.Equal(string.Empty, composer.EnginePicker.SelectedBackendRef);

        // Without OnCancelEnginePickerPreview, fallback reverts via OnBackendSelected using _initialBackendRefOnOpen.
        view.OnCancelEnginePickerPreview = null;
        openMethod.Invoke(view, [true]);
        backendMethod.Invoke(view, ["codex", AgentBackendRefs.Provider("hd2y-sub2api")]);
        openMethod.Invoke(view, [false]);
        Assert.Equal(string.Empty, composer.EnginePicker.SelectedBackendRef);
        Assert.Equal(("codex", string.Empty), backendCalls[^1]);
    }

    private static AwComposerSendPayload MakePayload(string text) =>
        new(
            Text: text,
            Attachments: [],
            ModeId: "default",
            CustomAgentId: null,
            ModelId: "gpt-5.4-mini",
            PermissionId: "default",
            EffortIndex: 1,
            FastMode: false,
            ThinkingEnabled: true);

    private static Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return Task.CompletedTask;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(20);
        }

        Assert.True(predicate(), "Timed out waiting for async test condition.");
        return Task.CompletedTask;
    }

    private sealed class EmptyLogin : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Key), string> _map = [];

        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.GetValueOrDefault((service, key)));

        public Task SetAsync(string service, string key, string secret, CancellationToken cancellationToken = default)
        {
            _map[(service, key)] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string key, CancellationToken cancellationToken = default)
        {
            _map.Remove((service, key));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCoWorkBridge : ICoWorkProviderBridge
    {
        public bool IsSignedIn => true;

        public Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(
            ProviderProtocol protocol,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<CoWorkRuntimeEndpoint?>(new CoWorkRuntimeEndpoint("http://127.0.0.1:50101", "octopus-local-cowork-key"));
    }

    private sealed class IsolatedSelectionEnv : IDisposable
    {
        public IsolatedSelectionEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public async Task ConfigureHostAsync(
            RecordingMultiAgentTransportFactory transportFactory,
            CancellationToken cancellationToken)
        {
            var secrets = new InMemorySecretStore();
            var providerStore = new JsonProviderStore(Paths);
            var providerService = new ModelProviderService(providerStore, secrets);
            var materializer = new ProviderMaterializer(Paths, Paths.Home);
            var cowork = new FakeCoWorkBridge();

            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "chat-a",
                Name = "Chat A",
                Protocol = ProviderProtocol.OpenAIChat,
                BaseUrl = "https://chat-a.example/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true },
                    new ManagedModelSpec { Id = "gpt-5.6-sol", DisplayName = "5.6 Sol", Enabled = true },
                ],
            }, newApiKey: "sk-chat-a", cancellationToken: cancellationToken);

            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "chat-b",
                Name = "Chat B",
                Protocol = ProviderProtocol.OpenAIChat,
                BaseUrl = "https://chat-b.example/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true },
                    new ManagedModelSpec { Id = "gpt-5.6-sol", DisplayName = "5.6 Sol", Enabled = true },
                ],
            }, newApiKey: "sk-chat-b", cancellationToken: cancellationToken);

            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "hd2y-sub2api",
                Name = "hd2y-sub2api",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://hd2y.example/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true },
                    new ManagedModelSpec { Id = "gpt-5.6-sol", DisplayName = "5.6 Sol", Enabled = true },
                ],
            }, newApiKey: "sk-hd2y-secret", cancellationToken: cancellationToken);

            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "alt-openai",
                Name = "Alt OpenAI",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://alt-openai.example/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true },
                    new ManagedModelSpec { Id = "gpt-5.6-sol", DisplayName = "5.6 Sol", Enabled = true },
                ],
            }, newApiKey: "sk-alt-secret", cancellationToken: cancellationToken);

            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secrets));
                services.Replace(ServiceDescriptor.Singleton<IProviderStore>(providerStore));
                services.Replace(ServiceDescriptor.Singleton(providerService));
                services.Replace(ServiceDescriptor.Singleton(materializer));
                services.Replace(ServiceDescriptor.Singleton<ICoWorkProviderBridge>(cowork));
                services.Replace(ServiceDescriptor.Singleton<IModelProviderService>(providerService));
                services.Replace(ServiceDescriptor.Singleton<ILoginEnvironment>(new EmptyLogin()));
                services.Replace(ServiceDescriptor.Singleton<IAgentBackendResolver>(sp => new AgentBackendResolver(
                    providerService, materializer, cowork: cowork, gateway: sp.GetRequiredService<ProviderGateway>(),
                    takeovers: sp.GetRequiredService<AgentTakeoverService>())));
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
            };
        }

        public void Dispose() => Paths.Dispose();
    }

    private sealed class StaticDefaultFakeTransport : IAwAgentTransport
    {
        private readonly string _defaultModel;
        private readonly bool _rejectCustomConfigOption;
        private readonly List<AwAgentTransportStartRequest> _startRequests = [];
        private readonly List<(string ConfigId, string Value)> _configCalls = [];
        private string _currentModel;
        private int _startCount;

        public StaticDefaultFakeTransport(string defaultModel, bool rejectCustomConfigOption)
        {
            _defaultModel = defaultModel;
            _rejectCustomConfigOption = rejectCustomConfigOption;
            _currentModel = defaultModel;
        }

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => 1;

        public string SourceLabel => "StaticDefaultFake";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => BuildConfigOptions();

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public IReadOnlyList<AwAgentTransportStartRequest> StartRequests => _startRequests;

        public IReadOnlyList<(string ConfigId, string Value)> ConfigCalls => _configCalls;

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            _startRequests.Add(request);
            SessionId = "sess-" + Interlocked.Increment(ref _startCount);
            _currentModel = _defaultModel;
            IsConnected = true;
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                ConfigOptions = BuildConfigOptions(),
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            onPromptWritten?.Invoke();
            EventReceived?.Invoke(new AcpTextDeltaEvent("message", "ok", "m-1"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            _currentModel = modelId;
            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
        {
            _configCalls.Add((configId, value));
            if (string.Equals(configId, "model", StringComparison.OrdinalIgnoreCase) && !_rejectCustomConfigOption)
            {
                _currentModel = value;
            }

            return Task.CompletedTask;
        }

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }

        private List<AcpSessionConfigOption> BuildConfigOptions() =>
        [
            new AcpSessionConfigOption
            {
                Id = "model",
                Category = "model",
                Name = "Model",
                CurrentValue = _currentModel,
                Options =
                [
                    new AcpConfigSelectOption { Value = _defaultModel, Name = _defaultModel },
                    new AcpConfigSelectOption { Value = "gpt-5.4", Name = "5.4" },
                ],
            },
        ];
    }

    private sealed class RecordingMultiAgentTransportFactory : IAwAgentTransportFactory
    {
        private readonly Lock _gate = new();
        private readonly List<AwAgentTransportStartRequest> _startRequests = [];
        private readonly List<(string ConfigId, string Value)> _configCalls = [];
        private readonly List<(string AgentId, string Prompt)> _promptRuns = [];

        public IReadOnlyList<AwAgentTransportStartRequest> StartRequests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _startRequests];
                }
            }
        }

        public IReadOnlyList<(string ConfigId, string Value)> AllConfigCalls
        {
            get
            {
                lock (_gate)
                {
                    return [.. _configCalls];
                }
            }
        }

        public IReadOnlyList<(string AgentId, string Prompt)> PromptRuns
        {
            get
            {
                lock (_gate)
                {
                    return [.. _promptRuns];
                }
            }
        }

        public IAwAgentTransport Create(string agentId) => new RecordingTransport(this, agentId);

        private sealed class RecordingTransport(RecordingMultiAgentTransportFactory owner, string agentId) : IAwAgentTransport
        {
            private string _currentModel = string.Equals(agentId, "claude", StringComparison.OrdinalIgnoreCase)
                ? "claude-sonnet-4-5"
                : "gpt-5.4-mini";

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected { get; private set; }

            public string? SessionId { get; private set; }

            public int ProtocolVersion => 1;

            public string SourceLabel => "RecordingMultiAgent";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => null;

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => BuildConfigOptions();

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                lock (owner._gate)
                {
                    owner._startRequests.Add(request);
                    SessionId = agentId + "-live-" + owner._startRequests.Count;
                }

                _currentModel = string.Equals(agentId, "claude", StringComparison.OrdinalIgnoreCase)
                    ? "claude-sonnet-4-5"
                    : "gpt-5.4-mini";
                IsConnected = true;

                return Task.FromResult(new AcpSessionStartResult
                {
                    Kind = "new",
                    SessionId = SessionId,
                    ConfigOptions = BuildConfigOptions(),
                });
            }

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                lock (owner._gate)
                {
                    owner._promptRuns.Add((agentId, text));
                }

                onPromptWritten?.Invoke();
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", "ok", "m-1"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
            {
                _currentModel = modelId;
                return Task.CompletedTask;
            }

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
            {
                lock (owner._gate)
                {
                    owner._configCalls.Add((configId, value));
                }

                if (string.Equals(configId, "model", StringComparison.OrdinalIgnoreCase))
                {
                    _currentModel = value;
                }

                return Task.CompletedTask;
            }

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
                Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                IsConnected = false;
                return ValueTask.CompletedTask;
            }

            private List<AcpSessionConfigOption> BuildConfigOptions()
            {
                var options = string.Equals(agentId, "claude", StringComparison.OrdinalIgnoreCase)
                    ? new List<AcpConfigSelectOption>
                    {
                        new() { Value = "claude-sonnet-4-5", Name = "Sonnet 4.5" },
                        new() { Value = "claude-opus-4-6", Name = "Opus 4.6" },
                    }
                    : new List<AcpConfigSelectOption>
                    {
                        new() { Value = "gpt-5.4-mini", Name = "5.4 mini" },
                        new() { Value = "gpt-5.6-sol", Name = "5.6 Sol" },
                    };

                return
                [
                    new AcpSessionConfigOption
                    {
                        Id = "model",
                        Category = "model",
                        Name = "Model",
                        CurrentValue = _currentModel,
                        Options = options,
                    },
                ];
            }
        }
    }
}
