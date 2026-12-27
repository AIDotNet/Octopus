using AwA.Arc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ModelSelectionPersistenceTests
{
    [Fact]
    public async Task New_native_session_keeps_the_cli_default_model_instead_of_catalog_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var projectDir = Path.Combine(paths.Root, "repo-model-default");
        Directory.CreateDirectory(projectDir);

        var transports = new List<StubModelTransport>();
        using var runtime = await StartRuntimeOverPathsAsync(paths, new StubModelTransportFactory(transports), ct);
        try
        {
            await runtime.AddProjectAsync(projectDir, "repo-model-default", activate: true, ct);

            var pane = runtime.OpenAgentTab("claude", workingDirectory: projectDir);
            Assert.NotNull(pane);
            var controller = runtime.FindAgentSession(pane!.Id);
            Assert.NotNull(controller);
            await controller!.EnsureStartedAsync(cancellationToken: ct);

            Assert.Null(transports[0].LastStartRequest?.InitialModelId);
            Assert.Equal("claude-sonnet-4-5", controller.State.Composer.SelectedModelId);
        }
        finally
        {
            DisposeRuntimeHost(runtime);
        }
    }

    [Fact]
    public async Task User_selected_model_persists_on_item_and_survives_reload_and_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var projectDir = Path.Combine(paths.Root, "repo-model-persist");
        Directory.CreateDirectory(projectDir);
        string itemId;

        {
            var transports = new List<StubModelTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new StubModelTransportFactory(transports), ct);
            try
            {
                await runtime.AddProjectAsync(projectDir, "repo-model-persist", activate: true, ct);
                var pane = runtime.OpenAgentTab("claude", workingDirectory: projectDir);
                Assert.NotNull(pane);
                itemId = pane!.Id;
                var controller = runtime.FindAgentSession(itemId);
                Assert.NotNull(controller);
                await controller!.EnsureStartedAsync(cancellationToken: ct);
                Assert.Equal("claude-sonnet-4-5", controller.State.Composer.SelectedModelId);

                // Simulate selecting a CLI-owned model in the composer picker.
                controller.State.Composer.SetSelectedModel("claude-opus-4-5", "Claude Opus 4.5", "claude");
                await WaitUntilAsync(
                    () => transports.Count > 0
                        && transports[0].LastSetConfigOption == ("model", "claude-opus-4-5")
                        && string.Equals(controller.State.Composer.SelectedModelId, "claude-opus-4-5", StringComparison.Ordinal),
                    ct);

                var savedItem = runtime.ProjectService.FindItem(itemId);
                Assert.NotNull(savedItem);
                Assert.Equal("claude-opus-4-5", savedItem!.Launch?.Model);

                // Reloading/reconnecting the same conversation must keep the selected model.
                await controller.RefreshModelsAsync(ct);
                await WaitUntilAsync(
                    () => transports.Count >= 2
                        && string.Equals(controller.State.Composer.SelectedModelId, "claude-opus-4-5", StringComparison.Ordinal),
                    ct);
                Assert.Equal("claude-opus-4-5", transports[^1].LastStartRequest?.InitialModelId);

                await runtime.ProjectService.FlushAsync();
            }
            finally
            {
                DisposeRuntimeHost(runtime);
            }
        }

        {
            var transports = new List<StubModelTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new StubModelTransportFactory(transports), ct);
            try
            {
                var restoredItem = runtime.ProjectService.FindItem(itemId);
                Assert.NotNull(restoredItem);
                Assert.Equal("claude-opus-4-5", restoredItem!.Launch?.Model);

                runtime.ProjectService.ActivateItem(itemId);
                var controller = runtime.FindAgentSession(itemId);
                Assert.NotNull(controller);
                await controller!.EnsureStartedAsync(cancellationToken: ct);

                Assert.Equal("claude-opus-4-5", controller.State.Composer.SelectedModelId);
                Assert.Equal("claude-opus-4-5", transports[0].LastStartRequest?.InitialModelId);

                // Switching again after restore must also update ConfiguredInitialModelId so RefreshModelsAsync keeps the new choice.
                controller.State.Composer.SetSelectedModel("claude-sonnet-4-5", "Claude Sonnet 4.5", "claude");
                await WaitUntilAsync(
                    () => transports[0].LastSetConfigOption == ("model", "claude-sonnet-4-5"),
                    ct);
                await controller.RefreshModelsAsync(ct);
                Assert.Equal("claude-sonnet-4-5", transports[^1].LastStartRequest?.InitialModelId);
            }
            finally
            {
                DisposeRuntimeHost(runtime);
            }
        }
    }

    private static async Task<AwWorkbenchRuntime> StartRuntimeOverPathsAsync(
        TempAppPaths paths,
        IAwAgentTransportFactory transportFactory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.Home);
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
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

        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        await runtime.InitializeAsync(cancellationToken);
        return runtime;
    }

    private static void DisposeRuntimeHost(AwWorkbenchRuntime runtime)
    {
        runtime.Dispose();
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting for expected model state.");
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class StubModelTransportFactory(List<StubModelTransport> created) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId)
        {
            var transport = new StubModelTransport();
            created.Add(transport);
            return transport;
        }
    }

    private sealed class StubModelTransport : IAwAgentTransport
    {
        private string _currentModel = "claude-sonnet-4-5";

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => AcpProtocolConstants.DefaultPreferredProtocolVersion;

        public string SourceLabel => "stub-model-acp";

        public AcpSessionModeState? Modes { get; private set; }

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => BuildConfigOptions();

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public AwAgentTransportStartRequest? LastStartRequest { get; private set; }

        public (string ConfigId, string Value)? LastSetConfigOption { get; private set; }

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            LastStartRequest = request;
            SessionId = request.ResumeSessionId ?? "stub-" + Guid.NewGuid().ToString("N")[..6];
            _currentModel = !string.IsNullOrWhiteSpace(request.InitialModelId)
                ? request.InitialModelId.Trim()
                : "claude-sonnet-4-5";
            IsConnected = true;
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = request.ResumeSessionId is null ? "new" : "load",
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
            LastSetConfigOption = (configId, value);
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
                    new AcpConfigSelectOption { Value = "claude-sonnet-4-5", Name = "Claude Sonnet 4.5" },
                    new AcpConfigSelectOption { Value = "claude-opus-4-5", Name = "Claude Opus 4.5" },
                ],
            },
        ];
    }
}
