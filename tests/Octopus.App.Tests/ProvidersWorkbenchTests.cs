using System.Text;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Agents.Providers.Subscription;
using Octopus.App.AgentLauncher;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Settings;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ProvidersWorkbenchTests
{
    [Fact]
    public void SaveProvider_updating_existing_record_preserves_model_metadata_and_advanced_settings()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var createdAt = new DateTimeOffset(2026, 1, 15, 8, 30, 0, TimeSpan.Zero);
        var syncedAt = new DateTimeOffset(2026, 2, 10, 12, 0, 0, TimeSpan.Zero);

        providerStore.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = "prov-rich",
            Name = "Original Anthropic",
            ModelVendor = "anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://old.example.test",
            AuthEnvPreference = "ANTHROPIC_API_KEY",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Team"] = "core" },
            Enabled = false,
            IsolateConfigDir = false,
            AllowRemoteTunnel = true,
            EnableAutoModeServer = true,
            ExternalId = "ext-42",
            Source = "new-api",
            CreatedAt = createdAt,
            ModelsSyncedAt = syncedAt,
            Models =
            [
                new ManagedModelSpec
                {
                    Id = "claude-opus-5-6",
                    DisplayName = "Claude Opus 5.6",
                    Enabled = false,
                    Tier = ModelSlotTier.Flagship,
                    SupportedEfforts = ["low", "high", "max"],
                    ContextWindow = 1_000_000,
                },
            ],
        }));

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
        };

        using var handle = session.MountNode(page, new Size(1040, 720));

        var ok = page.SaveProvider(
            name: "Renamed Anthropic",
            protocol: ProviderProtocol.Anthropic,
            baseUrl: "https://new.example.test",
            apiKey: null,
            modelsCsv: "claude-opus-5-6, claude-haiku-5-5",
            allowRemoteTunnel: false,
            existingId: "prov-rich");

        Assert.True(ok);
        session.PumpFrames(2);

        var saved = Assert.Single(providerStore.Current.Providers);
        Assert.Equal("prov-rich", saved.Id);
        Assert.Equal("Renamed Anthropic", saved.Name);
        Assert.Equal("https://new.example.test", saved.BaseUrl);
        Assert.False(saved.AllowRemoteTunnel);

        // Existing metadata must NOT be reset to defaults.
        Assert.Equal("anthropic", saved.ModelVendor);
        Assert.Equal("ANTHROPIC_API_KEY", saved.AuthEnvPreference);
        Assert.False(saved.Enabled);
        Assert.False(saved.IsolateConfigDir);
        Assert.True(saved.EnableAutoModeServer);
        Assert.Equal("ext-42", saved.ExternalId);
        Assert.Equal("new-api", saved.Source);
        Assert.Equal(createdAt, saved.CreatedAt);
        Assert.Equal(syncedAt, saved.ModelsSyncedAt);
        Assert.Equal("core", saved.Headers["X-Team"]);

        // Existing model preserves DisplayName, Enabled=false, Tier, SupportedEfforts, ContextWindow.
        Assert.Equal(2, saved.Models.Count);
        var opus = saved.Models[0];
        Assert.Equal("claude-opus-5-6", opus.Id);
        Assert.Equal("Claude Opus 5.6", opus.DisplayName);
        Assert.False(opus.Enabled);
        Assert.Equal(ModelSlotTier.Flagship, opus.Tier);
        Assert.Equal(["low", "high", "max"], opus.SupportedEfforts);
        Assert.Equal(1_000_000, opus.ContextWindow);

        var haiku = saved.Models[1];
        Assert.Equal("claude-haiku-5-5", haiku.Id);
        Assert.True(haiku.Enabled);
    }

    [Fact]
    public void Workbench_logic_merges_fetched_models_and_resolves_vendor_icons_and_status()
    {
        var existing = new List<ManagedModelSpec>
        {
            new()
            {
                Id = "claude-opus-5-6",
                DisplayName = "My Opus",
                Enabled = false,
                Tier = ModelSlotTier.Flagship,
                SupportedEfforts = ["high", "max"],
            },
        };

        var fetched = new List<ManagedModelSpec>
        {
            new()
            {
                Id = "claude-opus-5-6",
                DisplayName = "Claude Opus 5.6",
                Enabled = true,
                Tier = ModelSlotTier.None,
                ContextWindow = 1_000_000,
            },
            new()
            {
                Id = "claude-sonnet-5-6",
                DisplayName = "Claude Sonnet 5.6",
                Enabled = true,
                ContextWindow = 1_000_000,
            },
        };

        var merged = AwProvidersWorkbenchLogic.MergeFetchedModels(existing, fetched);
        Assert.Equal(2, merged.Count);
        Assert.Equal("My Opus", merged[0].DisplayName);
        Assert.False(merged[0].Enabled);
        Assert.Equal(ModelSlotTier.Flagship, merged[0].Tier);
        Assert.Equal(["high", "max"], merged[0].SupportedEfforts);
        Assert.Equal(1_000_000, merged[0].ContextWindow);
        Assert.Equal("claude-sonnet-5-6", merged[1].Id);
        Assert.True(merged[1].Enabled);

        // Vendor-specific Anthropic-compatible endpoints resolve to their own brand icon, not Claude.
        var deepseekAnthropic = new ModelProviderRecord
        {
            Id = "deepseek-anthropic",
            Name = "DeepSeek (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.deepseek.com/anthropic",
        };
        Assert.Equal("deepseek", AwProvidersWorkbenchLogic.ResolveIconKey(deepseekAnthropic));

        var genericCorp = new ModelProviderRecord
        {
            Id = "corp",
            Name = "Internal Gateway",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://llm.corp.internal/v1",
        };
        Assert.Null(AwProvidersWorkbenchLogic.ResolveIconKey(genericCorp));

        // Loopback Ollama does not require an API key, while remote providers do.
        var ollama = new ModelProviderRecord
        {
            Id = "ollama-local",
            Name = "Local Ollama",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "http://127.0.0.1:11434/v1",
            Enabled = true,
        };
        Assert.False(AwProvidersWorkbenchLogic.RequiresApiKey(ollama));
        Assert.Equal(ProviderHealthStatus.Idle, AwProvidersWorkbenchLogic.ComputeStatus(ollama, probe: null, hasSecret: false));

        Assert.True(AwProvidersWorkbenchLogic.RequiresApiKey(deepseekAnthropic));
        Assert.Equal(ProviderHealthStatus.MissingKey, AwProvidersWorkbenchLogic.ComputeStatus(deepseekAnthropic, probe: null, hasSecret: false));
        Assert.True(AwProvidersWorkbenchLogic.NeedsAttention(deepseekAnthropic, probe: null, hasSecret: false));
        Assert.Equal("1M", AwProvidersWorkbenchLogic.FormatContextWindow(1_000_000));
        Assert.Equal("200K", AwProvidersWorkbenchLogic.FormatContextWindow(200_000));
    }

    [Fact]
    public void Two_pane_workbench_supports_presets_per_row_model_editing_per_provider_probe_and_narrow_mode()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var fakeService = new FakeProviderService(providerStore, secretStore);
        var catalog = new AgentCatalog(session.Paths);

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            ModelProviderService = fakeService,
            AgentCatalog = catalog,
        };

        using var handle = session.MountNode(page, new Size(1040, 720));

        // 1. Add from preset -> immediately created, selected, and grouped under Needs Attention (missing key).
        var deepseekPreset = ProviderPresets.All.First(static p => p.Id == "deepseek-anthropic");
        var created = page.AddFromPreset(deepseekPreset);
        session.PumpFrames(2);

        Assert.Equal(1, page.ProviderCount);
        Assert.Equal(created.Id, page.CurrentSelectedProviderId);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-detail"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-group-attention"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-status-alert"));

        // Mark this provider as Claude Code's default backend -> compatible agents section shows it.
        session.Settings.Update(s =>
        {
            s.Agents.Profiles["claude"] = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(created.Id) };
        });

        // 2. Per-row model editing persists immediately without wiping other model metadata.
        page.ToggleModelEnabled(created.Id, "deepseek-flash", false);
        page.UpdateModelTier(created.Id, "deepseek-v4-pro", ModelSlotTier.Balanced);
        Assert.True(page.AddModel(created.Id, "deepseek-v4", "DeepSeek V4", ModelSlotTier.Flagship));
        page.UpdateProviderFlag(created.Id, r => r.IsolateConfigDir = false);
        session.PumpFrames(2);

        var updated = Assert.Single(providerStore.Current.Providers);
        Assert.False(updated.IsolateConfigDir);
        Assert.Equal(3, updated.Models.Count);
        Assert.Equal(ModelSlotTier.Balanced, updated.Models.First(m => m.Id == "deepseek-v4-pro").Tier);
        Assert.False(updated.Models.First(m => m.Id == "deepseek-flash").Enabled);
        Assert.Equal("DeepSeek V4", updated.Models.First(m => m.Id == "deepseek-v4").DisplayName);
        Assert.Equal(ModelSlotTier.Flagship, updated.Models.First(m => m.Id == "deepseek-v4").Tier);

        page.RemoveModel(created.Id, "deepseek-v4");
        session.PumpFrames(2);
        Assert.Equal(2, providerStore.Current.Providers[0].Models.Count);

        // 3. Add local Ollama preset (no key required) + run per-provider connection probes.
        var ollamaPreset = ProviderPresets.All.First(static p => p.Id == "ollama-local");
        var ollama = page.AddFromPreset(ollamaPreset);
        fakeService.NextResults[ollama.Id] = new ProviderTestResult(true, 18);
        fakeService.NextResults[created.Id] = new ProviderTestResult(false, 0, "HTTP 401 Unauthorized");

        // Save key for DeepSeek so probe failure drives its status rather than MissingKey.
        Assert.True(page.SaveProvider(
            updated.Name,
            updated.Protocol,
            updated.BaseUrl,
            apiKey: "sk-test-key",
            modelsCsv: null,
            allowRemoteTunnel: updated.AllowRemoteTunnel,
            existingId: created.Id));

        var t1 = page.TestProviderAsync(ollama.Id);
        var t2 = page.TestProviderAsync(created.Id);
        Assert.True(t1.IsCompletedSuccessfully);
        Assert.True(t2.IsCompletedSuccessfully);
        session.PumpFrames(2);

        // Verify per-provider latency/failure status renders directly on rows and detail pane.
        page.SelectProvider(ollama.Id);
        session.PumpFrames(2);
        var ollamaDetailStatus = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(ollamaDetailStatus);
        Assert.Equal("ok", ollamaDetailStatus!.GetAttribute("data-status"));
        Assert.Contains("18 ms", CollectText(ollamaDetailStatus), StringComparison.Ordinal);

        page.SelectProvider(created.Id);
        session.PumpFrames(2);
        var failedDetailStatus = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(failedDetailStatus);
        Assert.Equal("fail", failedDetailStatus!.GetAttribute("data-status"));
        var alert = FindBySlot(handle.Root.RootElement, "provider-status-alert");
        Assert.NotNull(alert);
        Assert.Contains("HTTP 401 Unauthorized", CollectText(alert!), StringComparison.Ordinal);

        // 4. Narrow viewport activates responsive drill-down mode.
        var narrowPage = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
        };
        using var narrowHandle = session.MountNode(narrowPage, new Size(680, 720));
        session.PumpFrames(2);
        var narrowRoot = FindBySlot(narrowHandle.Root.RootElement, "settings-providers-page");
        Assert.NotNull(narrowRoot);
        Assert.Equal("True", narrowRoot!.GetAttribute("data-narrow"));

        var narrowLeftBefore = FindBySlot(narrowHandle.Root.RootElement, "providers-left-pane");
        var narrowRightBefore = FindBySlot(narrowHandle.Root.RootElement, "providers-right-pane");
        Assert.NotNull(narrowLeftBefore);
        Assert.NotNull(narrowRightBefore);
        Assert.True(narrowLeftBefore!.BoundingRect.Width >= 660.0);
        Assert.Equal(0.0, narrowRightBefore!.BoundingRect.Width);

        narrowPage.SelectProvider(created.Id, drillIn: true);
        session.PumpFrames(2);
        var narrowLeftAfter = FindBySlot(narrowHandle.Root.RootElement, "providers-left-pane");
        var narrowRightAfter = FindBySlot(narrowHandle.Root.RootElement, "providers-right-pane");
        Assert.Equal(0.0, narrowLeftAfter!.BoundingRect.Width);
        Assert.True(narrowRightAfter!.BoundingRect.Width >= 660.0);
    }

    [Fact]
    public void Settings_view_hosts_providers_page_full_bleed_with_side_by_side_panes()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        providerStore.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = "anthropic",
            Name = "Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            Enabled = true,
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship, ContextWindow = 1_000_000 },
            ],
        }));

        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            InitialSection = "providers",
        };

        using var handle = session.MountNode(settingsView, new Size(1240, 780));
        session.PumpFrames(3);

        var workbench = FindBySlot(handle.Root.RootElement, "settings-providers-page");
        var leftPane = FindBySlot(handle.Root.RootElement, "providers-left-pane");
        var rightPane = FindBySlot(handle.Root.RootElement, "providers-right-pane");
        var cowork = FindBySlot(handle.Root.RootElement, "providers-cowork-strip");
        var detail = FindBySlot(handle.Root.RootElement, "provider-detail");

        Assert.NotNull(workbench);
        Assert.NotNull(leftPane);
        Assert.NotNull(rightPane);
        Assert.NotNull(cowork);
        Assert.NotNull(detail);

        var wbRect = workbench!.BoundingRect;
        var leftRect = leftPane!.BoundingRect;
        var rightRect = rightPane!.BoundingRect;
        var coworkRect = cowork!.BoundingRect;

        // Breaks out of the 920px centered container and fills the full right side of Settings (1240 - 196 = 1044).
        Assert.True(wbRect.Width >= 1000.0, $"Expected full-bleed width >= 1000, got {wbRect.Width}");
        Assert.True(wbRect.Height >= 740.0, $"Expected full-bleed height >= 740, got {wbRect.Height}");

        // Left pane is ~268px wide, right pane occupies the rest side-by-side without overlap.
        Assert.InRange(leftRect.Width, 260.0, 276.0);
        Assert.True(rightRect.Width >= 700.0, $"Expected right pane width >= 700, got {rightRect.Width}");
        Assert.True(leftRect.X + leftRect.Width <= rightRect.X + 1.0, "Left and right panes must not overlap");

        // CoWork strip is anchored at the bottom of the left pane.
        Assert.True(coworkRect.Y > leftRect.Y + leftRect.Height - 120.0, "CoWork strip should sit at bottom of left pane");
    }

    [Fact]
    public void Multi_protocol_tabs_hosting_catalog_local_discovery_and_test_dialog_work_end_to_end()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var fakeService = new FakeProviderService(providerStore, secretStore);
        var fakeDiagnostics = new FakeDiagnosticsService();
        var fakeLocalScanner = new FakeLocalScanner();
        var catalog = new AgentCatalog(session.Paths);

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            ModelProviderService = fakeService,
            DiagnosticsService = fakeDiagnostics,
            LocalInferenceScanner = fakeLocalScanner,
            AgentCatalog = catalog,
        };

        using var handle = session.MountNode(page, new Size(1120, 760));

        // 1. Add multi-protocol DeepSeek preset -> exposes both Anthropic and OpenAI Chat endpoints under ONE provider.
        var deepseek = page.AddFromPreset(ProviderPresets.All.First(static p => p.Id == "deepseek-anthropic"));
        session.PumpFrames(2);
        Assert.Equal(2, deepseek.GetEnabledEndpoints().Count);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-section-protocols"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-endpoint-card"));

        // 2. The hosting tab links compatible agents to the centralized gateway.
        page.SelectDetailTab("hosting");
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-takeover"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-hosting-row"));
        Assert.Null(FindBySlot(handle.Root.RootElement, "provider-hosting-scope"));

        // 3. Switch to Models tab -> model rows render cleanly.
        page.SelectDetailTab("models");
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-section-models"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-model-row"));

        // 4. Open full Test Dialog -> verify 4 timing metrics & preview update after single test run.
        page.OpenTestDialog(deepseek, ProviderProtocol.Anthropic, "deepseek-v4-pro", mode: "single");
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-test-modal"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-test-dialog"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-test-metrics"));

        // 5. Connect auto-detected local Ollama engine -> merges into provider list with both endpoints and models.
        var detected = fakeLocalScanner.OllamaEngine;
        var localRecord = page.AddFromDetectedLocalEngine(detected);
        session.PumpFrames(2);
        Assert.Equal("ollama-local", localRecord.Id);
        Assert.Equal(2, localRecord.GetEnabledEndpoints().Count);
        Assert.Single(localRecord.Models, m => m.Id == "qwen3-coder:32b");
    }

    [Fact]
    public void Provider_test_dialog_runs_single_model_test_and_displays_metrics_and_redacted_diagnostics()
    {
        using var session = AwTestApp.Fresh();
        var provider = new ModelProviderRecord
        {
            Id = "ds",
            Name = "DeepSeek",
            Endpoints =
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://api.deepseek.com/anthropic", Enabled = true },
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = "https://api.deepseek.com/v1", Enabled = true },
            ],
            Models = [new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true }],
        };
        provider.SyncLegacyFieldsFromEndpoints();

        ProviderDiagnosticOutcome? recorded = null;
        var dialog = new AwProviderTestDialogView
        {
            Provider = provider,
            InitialProtocol = ProviderProtocol.Anthropic,
            InitialModelId = "deepseek-v4-pro",
            DiagnosticsService = new FakeDiagnosticsService(),
            OnOutcomeRecorded = o => recorded = o,
        };

        using var handle = session.MountNode(dialog, new Size(980, 680));
        dialog.StartSingleTest();
        Thread.Sleep(50);
        session.PumpFrames(4);

        Assert.NotNull(recorded);
        Assert.True(recorded!.Succeeded);
        var metrics = FindBySlot(handle.Root.RootElement, "provider-test-metrics");
        Assert.NotNull(metrics);
        var metricsText = CollectText(metrics!);
        Assert.Contains("120 ms", metricsText, StringComparison.Ordinal);
        Assert.Contains("340 ms", metricsText, StringComparison.Ordinal);
        var preview = FindBySlot(handle.Root.RootElement, "provider-test-preview-text");
        Assert.NotNull(preview);
        Assert.Contains("OK", CollectText(preview!), StringComparison.Ordinal);
        var thinking = FindBySlot(handle.Root.RootElement, "provider-test-thinking");
        Assert.NotNull(thinking);
        Assert.Contains("step", CollectText(thinking!), StringComparison.Ordinal);
    }

    [Fact]
    public void Launch_panel_exposes_unified_octopus_model_pool_across_multiple_providers()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        providerStore.Update(doc =>
        {
            var cowork = new ModelProviderRecord
            {
                Id = CoWorkProviderIds.Unified,
                Name = "CoWork",
                Endpoints =
                [
                    new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "http://127.0.0.1:50001", Enabled = true },
                ],
                Models = [new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true }],
            };
            cowork.SyncLegacyFieldsFromEndpoints();

            var ds = new ModelProviderRecord
            {
                Id = "deepseek",
                Name = "DeepSeek",
                Endpoints =
                [
                    new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://api.deepseek.com/anthropic", Enabled = true },
                ],
                Models = [new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true }],
            };
            ds.SyncLegacyFieldsFromEndpoints();

            doc.Providers.Add(cowork);
            doc.Providers.Add(ds);
        });

        var launcher = new Octopus.App.AgentLauncher.AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SettingsStore = session.Settings,
            ProviderStore = providerStore,
            AgentCatalog = new AgentCatalog(session.Paths),
        };

        using var handle = session.MountNode(launcher, new Size(400, 640));
        session.PumpFrames(2);

        Assert.Contains(launcher.CurrentBackendOptions, o => o.Value == AgentBackendRefs.PoolBackendRef);
        launcher.SelectBackend(AgentBackendRefs.PoolBackendRef);
        session.PumpFrames(2);

        Assert.Contains(launcher.CurrentModels, m => m.Id == "cowork/claude-opus-5-6");
        Assert.Contains(launcher.CurrentModels, m => m.Id == "deepseek/deepseek-v4-pro");
    }

    [Fact]
    public void Provider_test_dialog_batch_mode_tests_multiple_models_and_records_outcomes()
    {
        using var session = AwTestApp.Fresh();
        var provider = new ModelProviderRecord
        {
            Id = "ds-batch",
            Name = "DeepSeek",
            Endpoints =
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://api.deepseek.com/anthropic", Enabled = true },
            ],
            Models =
            [
                new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true },
                new ManagedModelSpec { Id = "deepseek-flash", DisplayName = "DeepSeek Flash", Enabled = true },
            ],
        };
        provider.SyncLegacyFieldsFromEndpoints();

        var outcomes = new List<ProviderDiagnosticOutcome>();
        var dialog = new AwProviderTestDialogView
        {
            Provider = provider,
            InitialProtocol = ProviderProtocol.Anthropic,
            InitialMode = "batch",
            DiagnosticsService = new FakeDiagnosticsService(),
            OnOutcomeRecorded = outcomes.Add,
        };

        using var handle = session.MountNode(dialog, new Size(980, 680));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-test-batch"));

        dialog.StartBatchTest();
        Thread.Sleep(60);
        session.PumpFrames(4);

        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, static o => Assert.True(o.Succeeded));
        var batchText = CollectText(FindBySlot(handle.Root.RootElement, "provider-test-batch")!);
        Assert.Contains("deepseek-v4-pro", batchText, StringComparison.Ordinal);
        Assert.Contains("deepseek-flash", batchText, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_add_dialog_lists_categorized_presets_and_auto_detected_local_engines()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new FakeLocalScanner();
        DetectedLocalEngine? pickedLocal = null;

        var dialog = new AwProviderAddDialogView
        {
            LocalScanner = scanner,
            OnSelectLocalEngine = e => pickedLocal = e,
        };

        using var handle = session.MountNode(dialog, new Size(880, 660));
        Thread.Sleep(50);
        session.PumpFrames(4);

        var localSection = FindBySlot(handle.Root.RootElement, "provider-add-local-discovery");
        var grid = FindBySlot(handle.Root.RootElement, "provider-add-grid");
        Assert.NotNull(localSection);
        Assert.NotNull(grid);
        Assert.Contains("11434", CollectText(localSection!), StringComparison.Ordinal);
        Assert.Contains("DeepSeek", CollectText(grid!), StringComparison.Ordinal);
        Assert.Null(pickedLocal);
    }

    [Fact]
    public async Task Agent_config_panel_shows_available_gateways_without_provider_or_takeover_controls()
    {
        var ct = TestContext.Current.CancellationToken;
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        await secretStore.SetAsync(ModelProviderService.SecretServiceName, "ds", "sk-ds-secret", ct);
        await secretStore.SetAsync(ModelProviderService.SecretServiceName, "or", "sk-or-secret", ct);

        using var session = AwTestApp.Fresh();
        providerStore.Update(doc =>
        {
            var ds = new ModelProviderRecord
            {
                Id = "ds",
                Name = "DeepSeek",
                Endpoints = [new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://api.deepseek.com/anthropic", Enabled = true }],
                Models = [new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true }],
            };
            ds.SyncLegacyFieldsFromEndpoints();

            var or = new ModelProviderRecord
            {
                Id = "or",
                Name = "OpenRouter",
                Endpoints = [new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://openrouter.ai/api", Enabled = true }],
                Models = [new ManagedModelSpec { Id = "anthropic/claude-opus-4", DisplayName = "Claude Opus 4", Enabled = true }],
            };
            or.SyncLegacyFieldsFromEndpoints();

            doc.Providers.Add(ds);
            doc.Providers.Add(or);
        });

        var catalog = new AgentCatalog(session.Paths);
        var providerService = new FakeProviderService(providerStore, secretStore);
        using var gateway = new ProviderGateway(providerService);
        var takeoverDir = Path.Combine(session.Paths.DataDirectory, "takeover-test-home");
        Directory.CreateDirectory(takeoverDir);
        using var takeover = new AgentTakeoverService(
            providerService,
            gateway,
            session.Paths,
            secretStore,
            new StubLoginEnvironment(),
            homeOverride: takeoverDir);

        using var routes = new AgentGatewayService(providerService, gateway, session.Paths, catalog);
        routes.Save(new AgentGatewayPolicy("claude", true, ProviderProtocol.Anthropic, ["ds", "or"]));
        var panel = new Octopus.App.Settings.Agents.AwAgentConfigPanel
        {
            AgentId = "claude",
            DefaultCommand = "claude",
            Settings = session.Settings,
            Gateway = routes,
            Catalog = catalog,
            TakeoverService = takeover,
        };

        using var handle = session.MountNode(panel, new Size(760, 640));
        session.PumpFrames(3);

        var hostingControl = FindBySlot(handle.Root.RootElement, "agent-hosting-control");
        Assert.NotNull(hostingControl);
        Assert.NotNull(FindByAttr(hostingControl, "data-action", "agent-manage-gateway"));
        Assert.Null(FindByAttr(hostingControl, "data-action", "agent-takeover-enable"));
        Assert.Null(FindBySlot(hostingControl, "gateway-session"));
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.GatewayLocal), CollectText(hostingControl), StringComparison.Ordinal);
        Assert.DoesNotContain("DeepSeek", CollectText(hostingControl), StringComparison.Ordinal);
        Assert.DoesNotContain("OpenRouter", CollectText(hostingControl), StringComparison.Ordinal);

        var page = new AwProvidersPageView
        {
            Gateway = routes,
            AgentCatalog = catalog,
            Settings = session.Settings,
            ProviderStore = providerStore,
            InitialGatewayAgentId = "claude",
        };
        using var gatewayHandle = session.MountNode(page, new Size(1024, 720));
        session.PumpFrames(3);
        var editor = gatewayHandle.FindByAttribute("data-slot", "gateway-settings");
        Assert.NotNull(editor);
        Assert.Equal("claude", editor.GetAttribute("data-agent-id"));
        Assert.Equal("ds", FindBySlot(editor, "gateway-route")?.GetAttribute("data-provider-id"));
        gatewayHandle.ClickAttribute("data-action", "gateway-up-or");
        session.PumpFrames(3);
        Assert.Equal(["or", "ds"], routes.Find("claude")?.ProviderIds);
        Assert.Equal("or", FindBySlot(gatewayHandle.Root.RootElement, "gateway-route")?.GetAttribute("data-provider-id"));
        Assert.Null(session.Settings.Current.Agents.ProfileOf("claude").DefaultBackend);
        Assert.Empty(takeover.Bindings);
        routes.SetPreference("offline");
        var summary = AgentGatewayEditor.Summary(routes, "claude", []);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.GatewayUnavailable), summary, StringComparison.Ordinal);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.GatewayLocal), summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("muse", AppLangResourceKind.GatewayTerminalSession)]
    [InlineData("stakpak", AppLangResourceKind.GatewayTerminalSession)]
    [InlineData("letta", AppLangResourceKind.GatewayTerminalSession)]
    [InlineData("devin", AppLangResourceKind.GatewayDevinSession)]
    [InlineData("poolside", AppLangResourceKind.GatewaySession)]
    public void Gateway_settings_describe_the_supported_session_type(string agentId, AppLangResourceKind label)
    {
        using var session = AwTestApp.Fresh();
        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = new InMemoryProviderStore(),
            AgentCatalog = new AgentCatalog(session.Paths),
            InitialGatewayAgentId = agentId,
        };
        using var handle = session.MountNode(page, new Size(1120, 760));
        session.PumpFrames(3);
        var slot = FindBySlot(handle.Root.RootElement, "gateway-session");
        Assert.NotNull(slot);
        Assert.Contains(AppLangResources.Get(label), CollectText(slot), StringComparison.Ordinal);
    }

    [Fact]
    public void Launcher_preserves_fixed_remote_gateway_even_when_the_catalog_is_unavailable()
    {
        using var session = AwTestApp.Fresh();
        var store = new InMemoryProviderStore();
        var catalog = new AgentCatalog(session.Paths);
        var providers = new FakeProviderService(store, new MemorySecretStore());
        using var gateway = new ProviderGateway(providers);
        using var routes = new AgentGatewayService(providers, gateway, session.Paths, catalog);
        routes.SetPreference("remote");
        using var resolver = new AgentBackendResolver(providers, new ProviderMaterializer(session.Paths), gateway: gateway, agentGateway: routes);
        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "poolside",
            AgentCatalog = catalog,
            ProviderStore = store,
            BackendResolver = resolver,
            Gateway = routes,
            SettingsStore = session.Settings,
            OnLaunchSpecRequested = request => emitted = request,
        };
        using var handle = session.MountNode(panel, new Size(460, 720));
        session.PumpFrames(3);
        Assert.Equal(AgentBackendRefs.Tunnel("remote"), panel.CurrentSelectedBackend);
        panel.LaunchSurface(AgentSurface.Terminal);
        Assert.Equal(AgentBackendRefs.Tunnel("remote"), emitted?.BackendRef);
        Assert.Null(emitted?.AccountId);
        Assert.Null(emitted?.ModelId);
    }

    [Theory]
    [InlineData("muse", ProviderProtocol.OpenAIResponses, true)]
    [InlineData("droid", ProviderProtocol.OpenAIChat, false)]
    public void Launcher_respects_a_single_gateway_even_without_a_native_model_flag(string agentId, ProviderProtocol protocol, bool terminal)
    {
        using var session = AwTestApp.Fresh();
        var store = new InMemoryProviderStore();
        store.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = "only",
            Name = "One",
            Enabled = true,
            Protocol = protocol,
            BaseUrl = "https://example.invalid/v1",
            Models = [new ManagedModelSpec { Id = "first" }, new ManagedModelSpec { Id = "second" }],
        }));
        var catalog = new AgentCatalog(session.Paths);
        var providers = new FakeProviderService(store, new MemorySecretStore());
        using var gateway = new ProviderGateway(providers);
        using var routes = new AgentGatewayService(providers, gateway, session.Paths, catalog);
        routes.Save(new AgentGatewayPolicy(agentId, true, protocol, ["only"]));
        using var resolver = new AgentBackendResolver(providers, new ProviderMaterializer(session.Paths), gateway: gateway, agentGateway: routes);
        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = agentId,
            AgentCatalog = catalog,
            ProviderStore = store,
            BackendResolver = resolver,
            Gateway = routes,
            SettingsStore = session.Settings,
            OnLaunchSpecRequested = request => emitted = request,
        };
        using var handle = session.MountNode(panel, new Size(460, 720));
        session.PumpFrames(3);
        Assert.Equal(AgentBackendRefs.PoolBackendRef, panel.CurrentSelectedBackend);
        Assert.True(panel.HasModel);
        Assert.Equal("first", panel.CurrentSelectedModelId);
        Assert.Equal(!terminal, panel.SupportsAcp);
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Equal(terminal ? AgentSurface.Terminal : AgentSurface.Gui, emitted?.Surface);
        Assert.Equal(AgentBackendRefs.PoolBackendRef, emitted?.BackendRef);
        panel.SelectBackend("");
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), emitted?.BackendRef);
        Assert.Equal(AgentSurface.Gui, emitted?.Surface);
    }

    [Fact]
    public void Gateway_directory_works_without_any_local_provider_and_filters_offline_or_unrelated_agents()
    {
        using var session = AwTestApp.Fresh();
        var peers = new RemoteGatewayDevice[]
        {
            new("a", "Machine A", true, "local", ["codex"], false),
            new("b", "Machine B", true, "local", ["claude"], false),
            new("c", "Machine C", false, null, ["codex"], false),
        };
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.GatewaySources, "Machine A"),
            AgentGatewayEditor.Summary(null, "codex", peers));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.GatewayNoRoute), AgentGatewayEditor.Summary(null, "gemini", peers));
        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = new InMemoryProviderStore(),
            AgentCatalog = new AgentCatalog(session.Paths),
            InitialGatewayAgentId = "codex",
        };
        using var handle = session.MountNode(page, new Size(1120, 760));
        session.PumpFrames(3);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-pool-card"));
        Assert.Equal("codex", handle.FindByAttribute("data-slot", "gateway-settings")?.GetAttribute("data-agent-id"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "gateway-devices"));
        Assert.Null(FindBySlot(handle.Root.RootElement, "gateway-route"));
    }

    [Fact]
    public void Dragging_a_provider_preserves_relative_order_and_device_permissions()
    {
        var policy = new AgentGatewayPolicy("codex", true, ProviderProtocol.OpenAIResponses, ["one", "two", "three"], true, ["a"]);
        var moved = AgentGatewayEditor.Move(policy, 2, -2);
        Assert.Equal(["three", "one", "two"], moved.ProviderIds);
        Assert.Equal(["one", "two", "three"], policy.ProviderIds);
        Assert.Equal(["a"], moved.AllowedDeviceIds ?? []);
        var updated = AgentGatewayEditor.AllowDevice(AgentGatewayEditor.AllowDevice(moved, "b", true), "a", false);
        Assert.Equal(["b"], updated.AllowedDeviceIds ?? []);
    }

    [Fact]
    public void Gateway_route_drag_lifts_displaces_neighbors_and_springs_into_place_on_drop()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var (view, routes, gateway) = CreateGatewayDragFixture(session, clock, () => ArcMotionLevel.Full);
        using var disposeRoutes = routes;
        using var disposeGateway = gateway;

        using var handle = session.MountNode(view, new Size(760, 640));
        session.PumpFrames(3);

        var root = handle.Root.RootElement;
        var row1 = Assert.IsType<Element>(FindByAttr(root, "data-provider-id", "p1"));
        var row2 = Assert.IsType<Element>(FindByAttr(root, "data-provider-id", "p2"));
        var grip1 = Assert.IsType<Element>(FindBySlot(row1, "gateway-grip"));

        var g1 = grip1.BoundingRect;
        var r2 = row2.BoundingRect;
        var startPt = new Point(g1.X + (g1.Width * 0.5f), g1.Y + (g1.Height * 0.5f));
        var dragPt = new Point(startPt.X, r2.Y + (r2.Height * 0.85f));

        DispatchMouse(handle.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, grip1);
        DispatchMouse(handle.Root, RawPointerEventType.Move, dragPt, PointerButtons.None, PointerButtons.Left, grip1);
        session.PumpFrames(1);

        Assert.True(view.IsDraggingRoute);
        Assert.Equal("p1", view.DraggingRouteId);
        Assert.Equal("true", row1.GetAttribute("data-dragging"));
        Assert.True(view.GetActiveRouteDragOffsetY("p1") > 10.0);

        AdvanceClock(clock, steps: 4, stepMs: 16);
        session.PumpFrames(1);

        Assert.InRange(view.GetActiveRouteDragScale("p1"), 1.002, 1.025);
        Assert.True(view.GetActiveRouteDragOffsetY("p2") < -2.0, $"Expected p2 to displace upward, got {view.GetActiveRouteDragOffsetY("p2")}");
        Assert.Equal(0.0, view.GetActiveRouteDragOffsetY("p3"), precision: 2);

        DispatchMouse(handle.Root, RawPointerEventType.Up, dragPt, PointerButtons.Left, PointerButtons.None, grip1);
        session.PumpFrames(1);

        Assert.False(view.IsDraggingRoute);
        Assert.True(view.IsSettlingRouteDrag);

        AdvanceClock(clock, steps: 50, stepMs: 16);
        session.PumpFrames(2);

        Assert.False(view.IsSettlingRouteDrag);
        Assert.Equal(["p2", "p1", "p3"], routes.Find("codex")?.ProviderIds);
        Assert.Equal(0.0, view.GetActiveRouteDragOffsetY("p1"), precision: 2);
        Assert.Equal(1.0, view.GetActiveRouteDragScale("p1"), precision: 3);
    }

    [Fact]
    public void Gateway_route_drag_escape_cancels_and_springs_back_without_reordering()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var (view, routes, gateway) = CreateGatewayDragFixture(session, clock, () => ArcMotionLevel.Full);
        using var disposeRoutes = routes;
        using var disposeGateway = gateway;

        using var handle = session.MountNode(view, new Size(760, 640));
        session.PumpFrames(3);

        var root = handle.Root.RootElement;
        var row1 = Assert.IsType<Element>(FindByAttr(root, "data-provider-id", "p1"));
        var row2 = Assert.IsType<Element>(FindByAttr(root, "data-provider-id", "p2"));
        var grip1 = Assert.IsType<Element>(FindBySlot(row1, "gateway-grip"));

        var g1 = grip1.BoundingRect;
        var r2 = row2.BoundingRect;
        var startPt = new Point(g1.X + (g1.Width * 0.5f), g1.Y + (g1.Height * 0.5f));
        var dragPt = new Point(startPt.X, r2.Y + (r2.Height * 0.85f));

        DispatchMouse(handle.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, grip1);
        DispatchMouse(handle.Root, RawPointerEventType.Move, dragPt, PointerButtons.None, PointerButtons.Left, grip1);
        AdvanceClock(clock, steps: 6, stepMs: 16);
        session.PumpFrames(1);

        Assert.True(view.IsDraggingRoute);
        Assert.True(view.GetActiveRouteDragOffsetY("p2") < -2.0);

        handle.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(1);

        Assert.False(view.IsDraggingRoute);
        Assert.True(view.IsSettlingRouteDrag);

        AdvanceClock(clock, steps: 50, stepMs: 16);
        session.PumpFrames(2);

        Assert.False(view.IsSettlingRouteDrag);
        Assert.Equal(["p1", "p2", "p3"], routes.Find("codex")?.ProviderIds);
        Assert.Equal(0.0, view.GetActiveRouteDragOffsetY("p1"), precision: 2);
        Assert.Equal(0.0, view.GetActiveRouteDragOffsetY("p2"), precision: 2);
    }

    [Fact]
    public void Gateway_route_drag_commits_immediately_under_reduced_motion()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var (view, routes, gateway) = CreateGatewayDragFixture(session, clock, () => ArcMotionLevel.Reduced);
        using var disposeRoutes = routes;
        using var disposeGateway = gateway;

        using var handle = session.MountNode(view, new Size(760, 640));
        session.PumpFrames(3);

        var root = handle.Root.RootElement;
        var row1 = Assert.IsType<Element>(FindByAttr(root, "data-provider-id", "p1"));
        var row2 = Assert.IsType<Element>(FindByAttr(root, "data-provider-id", "p2"));
        var grip1 = Assert.IsType<Element>(FindBySlot(row1, "gateway-grip"));

        var g1 = grip1.BoundingRect;
        var r2 = row2.BoundingRect;
        var startPt = new Point(g1.X + (g1.Width * 0.5f), g1.Y + (g1.Height * 0.5f));
        var dragPt = new Point(startPt.X, r2.Y + (r2.Height * 0.85f));

        DispatchMouse(handle.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, grip1);
        DispatchMouse(handle.Root, RawPointerEventType.Move, dragPt, PointerButtons.None, PointerButtons.Left, grip1);
        DispatchMouse(handle.Root, RawPointerEventType.Up, dragPt, PointerButtons.Left, PointerButtons.None, grip1);
        session.PumpFrames(2);

        Assert.False(view.IsDraggingRoute);
        Assert.False(view.IsSettlingRouteDrag);
        Assert.Equal(["p2", "p1", "p3"], routes.Find("codex")?.ProviderIds);
    }

    private static (AwAgentGatewayView View, AgentGatewayService Routes, ProviderGateway Gateway) CreateGatewayDragFixture(
        AwTestSession session,
        UIClock clock,
        Func<ArcMotionLevel> motionLevel)
    {
        var providerStore = new InMemoryProviderStore();
        providerStore.Update(doc =>
        {
            doc.Providers.Add(new ModelProviderRecord
            {
                Id = "p1",
                Name = "Provider One",
                Enabled = true,
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://one.example.invalid/v1",
                Models = [new ManagedModelSpec { Id = "gpt-5" }],
            });
            doc.Providers.Add(new ModelProviderRecord
            {
                Id = "p2",
                Name = "Provider Two",
                Enabled = true,
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://two.example.invalid/v1",
                Models = [new ManagedModelSpec { Id = "gpt-5" }],
            });
            doc.Providers.Add(new ModelProviderRecord
            {
                Id = "p3",
                Name = "Provider Three",
                Enabled = true,
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://three.example.invalid/v1",
                Models = [new ManagedModelSpec { Id = "gpt-5" }],
            });
        });

        var catalog = new AgentCatalog(session.Paths);
        var providerService = new FakeProviderService(providerStore, new MemorySecretStore());
        var gateway = new ProviderGateway(providerService);
        var routes = new AgentGatewayService(providerService, gateway, session.Paths, catalog);
        routes.Save(new AgentGatewayPolicy("codex", true, ProviderProtocol.OpenAIResponses, ["p1", "p2", "p3"]));

        var view = new AwAgentGatewayView
        {
            Catalog = catalog,
            Settings = session.Settings,
            Gateway = routes,
            Providers = providerStore.Current.Providers,
            InitialAgentId = "codex",
            ClockOverride = clock,
            MotionLevelOverride = motionLevel,
        };

        return (view, routes, gateway);
    }

    private static void DispatchMouse(
        UIRoot root,
        RawPointerEventType type,
        Point position,
        PointerButtons button,
        PointerButtons buttons,
        Element? target) =>
        root.Input.DispatchPointer(
            new RawPointerEvent(type, PointerType.Mouse, 0, position, button, buttons, KeyModifiers.None, TimeSpan.Zero),
            target);

    private static void AdvanceClock(ManualUIClock clock, int steps, double stepMs)
    {
        var delta = TimeSpan.FromMilliseconds(stepMs);
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(delta);
        }
    }

    [Fact]
    public void Unified_pool_overview_card_and_detail_aggregate_routes_across_providers()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            AgentCatalog = new AgentCatalog(session.Paths),
        };

        using var handle = session.MountNode(page, new Size(1120, 760));
        var ds = page.AddFromPreset(ProviderPresets.All.First(static p => p.Id == "deepseek-anthropic"));
        var or = page.AddFromPreset(ProviderPresets.All.First(static p => p.Id == "openrouter"));
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-pool-card"));

        page.SelectPoolOverview(drillIn: true);
        session.PumpFrames(2);

        var overview = FindBySlot(handle.Root.RootElement, "provider-pool-overview");
        Assert.NotNull(overview);
        var text = CollectText(overview!);
        Assert.Contains($"{ds.Id}/deepseek-v4-pro", text, StringComparison.Ordinal);
        Assert.Contains($"{or.Id}/", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_duplicate_clear_key_bulk_cleanup_and_escape_dismissal_work()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var fakeService = new FakeProviderService(providerStore, secretStore);

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            ModelProviderService = fakeService,
            DiagnosticsService = new FakeDiagnosticsService(),
            AgentCatalog = new AgentCatalog(session.Paths),
        };

        using var handle = session.MountNode(page, new Size(1120, 760));
        var ds = page.AddFromPreset(ProviderPresets.All.First(static p => p.Id == "deepseek-anthropic"));
        session.PumpFrames(2);

        // Save key, then clear it -> status reverts to MissingKey.
        Assert.True(page.SaveProvider(ds.Name, ds.Protocol, ds.BaseUrl, apiKey: "sk-live-123", modelsCsv: null, allowRemoteTunnel: true, existingId: ds.Id));
        session.PumpFrames(2);
        page.ClearApiKey(ds.Id);
        session.PumpFrames(2);
        var status = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(status);
        Assert.Equal("nokey", status!.GetAttribute("data-status"));

        // Duplicate creates an independent multi-protocol copy.
        var copy = page.DuplicateSelectedProvider(ds.Id);
        session.PumpFrames(2);
        Assert.NotNull(copy);
        Assert.NotEqual(ds.Id, copy!.Id);
        Assert.Equal(2, page.ProviderCount);
        Assert.Equal(ds.GetEnabledEndpoints().Count, copy.GetEnabledEndpoints().Count);

        // RemoveDisabledModels removes only disabled models.
        page.ToggleModelEnabled(copy.Id, "deepseek-flash", false);
        page.RemoveDisabledModels(copy.Id);
        session.PumpFrames(2);
        var updatedCopy = providerStore.Current.Providers.First(p => p.Id == copy.Id);
        Assert.Single(updatedCopy.Models);
        Assert.Equal("deepseek-v4-pro", updatedCopy.Models[0].Id);

        // TryDismissInnerModal closes test modal cleanly without closing Settings.
        page.OpenTestDialog(updatedCopy, ProviderProtocol.Anthropic, "deepseek-v4-pro", mode: "single");
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-test-modal"));
        Assert.True(page.TryDismissInnerModal());
        session.PumpFrames(2);
        Assert.Null(FindBySlot(handle.Root.RootElement, "providers-test-modal"));
        Assert.False(page.TryDismissInnerModal());
    }

    [Fact]
    public void Provider_test_dialog_offers_add_model_action_for_custom_tested_model()
    {
        using var session = AwTestApp.Fresh();
        var provider = new ModelProviderRecord
        {
            Id = "ds-custom-test",
            Name = "DeepSeek",
            Endpoints = [new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://api.deepseek.com/anthropic", Enabled = true }],
            Models = [new ManagedModelSpec { Id = "deepseek-v4-pro", DisplayName = "DeepSeek V4 Pro", Enabled = true }],
        };
        provider.SyncLegacyFieldsFromEndpoints();

        string? addedModel = null;
        var dialog = new AwProviderTestDialogView
        {
            Provider = provider,
            InitialProtocol = ProviderProtocol.Anthropic,
            InitialModelId = "deepseek-new-experimental",
            DiagnosticsService = new FakeDiagnosticsService(),
            OnAddModel = (mid, _) => addedModel = mid,
        };

        using var handle = session.MountNode(dialog, new Size(980, 680));
        dialog.StartSingleTest();
        Thread.Sleep(50);
        session.PumpFrames(4);

        var addBtn = FindByAttr(handle.Root.RootElement, "data-action", "provider-test-add-model");
        Assert.NotNull(addBtn);
        Assert.Null(addedModel);
    }

    [Theory]
    [InlineData(1040, true)]
    [InlineData(840, false)]
    public void Codex_subscription_preset_opens_accounts_tab_and_renders_multi_account_cards(int width, bool sideBySide)
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        using var subService = new ProviderSubscriptionService(providerStore, secretStore);
        using var providerService = new ModelProviderService(providerStore, secretStore, subscriptionFactory: () => subService);

        var page = new AwProvidersPageView
        {
            ProviderStore = providerStore,
            SecretStore = secretStore,
            ModelProviderService = providerService,
            SubscriptionService = subService,
        };

        using var handle = session.MountNode(page, new Size(width, 720));
        session.PumpFrames(2);

        var codexPreset = ProviderPresets.All.First(static p => p.Id == "openai-codex-subscription");
        var created = page.AddFromPreset(codexPreset);
        session.PumpFrames(3);

        Assert.True(created.IsCodexSubscription);
        Assert.Single(created.GetEnabledEndpoints(), static e => e.Protocol == ProviderProtocol.OpenAIResponses);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-tab-accounts"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-subscription-accounts"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "sub-empty-accounts"));

        var statusBefore = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(statusBefore);
        Assert.Equal("nokey", statusBefore!.GetAttribute("data-status"));

        // Populate two active subscription accounts and verify multi-account cards and status update.
        var now = DateTimeOffset.UtcNow;
        providerStore.Update(doc =>
        {
            var p = doc.Providers.First(x => x.Id == created.Id);
            p.Subscription!.Accounts.Add(new ProviderSubscriptionAccount
            {
                Id = "acc-1",
                DisplayName = "alice@example.com",
                Email = "alice@example.com",
                Plan = "pro",
                Status = SubscriptionAccountStatus.Active,
                Enabled = true,
                IsCurrent = true,
                SortOrder = 0,
                Quota = new ProviderQuotaSnapshot
                {
                    FetchedAtUtc = now,
                    Session = new ProviderQuotaWindow { UsedPercent = 25, WindowMinutes = 10080, ResetsAtUtc = now.AddDays(4) },
                    Weekly = new ProviderQuotaWindow { UsedPercent = 12, WindowMinutes = 300, ResetsAtUtc = now.AddHours(3) },
                },
            });
            p.Subscription.Accounts.Add(new ProviderSubscriptionAccount
            {
                Id = "acc-2",
                DisplayName = "team@example.com",
                Email = "team@example.com",
                Plan = "team",
                Status = SubscriptionAccountStatus.Active,
                Enabled = true,
                SortOrder = 1,
            });
        });

        page.ReloadProviders();
        session.PumpFrames(3);

        var statusAfter = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(statusAfter);
        Assert.Equal("idle", statusAfter!.GetAttribute("data-status"));
        var card = FindByAttr(handle.Root.RootElement, "data-account-id", "acc-1");
        Assert.NotNull(card);
        var secondCard = FindByAttr(handle.Root.RootElement, "data-account-id", "acc-2");
        Assert.NotNull(secondCard);
        var first = card.BoundingRect;
        var second = secondCard.BoundingRect;
        Assert.True(first.Width > 0);
        if (sideBySide)
        {
            Assert.Equal(first.Top, second.Top);
            Assert.True(second.Left >= first.Right);
        }
        else
        {
            Assert.Equal(first.Left, second.Left);
            Assert.True(second.Top >= first.Bottom);
        }

        var more = FindByAttr(card, "data-action", "sub-account-more");
        Assert.NotNull(more);
        Assert.NotNull(FindBySlot(card, "sub-current"));
        Assert.NotNull(FindByAttr(card, "data-tone", "Success"));
        Assert.Null(FindBySlot(card, "sub-quota-empty"));
        Assert.NotNull(FindBySlot(secondCard, "sub-quota-empty"));
        Assert.Null(FindBySlot(secondCard, "arc-progress"));
        var quotaText = CollectText(card);
        Assert.Contains(AwSettingsText.Format(AppLangResourceKind.ProvidersQuotaDays, 7), quotaText, StringComparison.Ordinal);
        Assert.Contains(AwSettingsText.Format(AppLangResourceKind.ProvidersQuotaLeft, 75), quotaText, StringComparison.Ordinal);
        Assert.Contains(AwSettingsText.Format(AppLangResourceKind.ProvidersQuotaHours, 5), quotaText, StringComparison.Ordinal);
        Assert.Contains(AwSettingsText.Format(AppLangResourceKind.ProvidersQuotaLeft, 88), quotaText, StringComparison.Ordinal);
        var refreshToken = AwSettingsText.Bi("刷新令牌", "Refresh Token");
        Assert.DoesNotContain(refreshToken, quotaText, StringComparison.Ordinal);

        handle.Click(more);
        session.PumpFrames(3);
        Assert.Contains(refreshToken, CollectText(handle.Root.RootElement), StringComparison.Ordinal);
        Assert.Equal(first, card.BoundingRect);
        Assert.Equal(second, secondCard.BoundingRect);

        // Duplicating a subscription provider keeps OAuthSubscription config without cloning accounts.
        var duplicate = AwProvidersWorkbenchLogic.DuplicateProvider(providerStore.Current.Providers[0], providerStore.Current.Providers, isChinese: false);
        Assert.True(duplicate.IsCodexSubscription);
        Assert.Empty(duplicate.Subscription!.Accounts);
    }

    [Fact]
    public void Subscription_cards_move_the_current_marker_and_keep_low_quota_warnings_on_their_account()
    {
        using var session = AwTestApp.Fresh();
        session.ThemeService.SetTheme("dark");
        AwSettingsStyles.EnsureRegistered();
        var provider = new ModelProviderRecord
        {
            Id = "codex",
            AuthKind = ProviderAuthKind.OAuthSubscription,
            Subscription = new ProviderSubscriptionConfig
            {
                Accounts =
                [
                    new ProviderSubscriptionAccount { Id = "a", DisplayName = "Personal", IsCurrent = true },
                    new ProviderSubscriptionAccount
                    {
                        Id = "b",
                        DisplayName = "Team",
                        Quota = new ProviderQuotaSnapshot
                        {
                            Session = new ProviderQuotaWindow { UsedPercent = 80, WindowMinutes = 300 },
                            Weekly = new ProviderQuotaWindow { UsedPercent = 95, WindowMinutes = 10080 },
                        },
                    },
                ],
            },
        };
        var store = new InMemoryProviderStore(new ProvidersDocument { Providers = [provider] });
        using var service = new ProviderSubscriptionService(store, new MemorySecretStore());
        using var handle = session.MountNode(new AwProviderSubscriptionAccountsView
        {
            Provider = provider,
            Subscriptions = service,
        }, new Size(692, 650));

        var current = handle.FindByAttribute("data-account-id", "a");
        Assert.NotNull(FindBySlot(current, "sub-current"));
        handle.ClickAttribute("data-action", "sub-activate");
        session.PumpFrames(3);

        var personal = handle.FindByAttribute("data-account-id", "a");
        var team = handle.FindByAttribute("data-account-id", "b");
        Assert.NotNull(FindByAttr(personal, "data-action", "sub-activate"));
        Assert.Null(FindBySlot(personal, "sub-current"));
        Assert.NotNull(FindBySlot(team, "sub-current"));
        Assert.NotNull(FindByAttr(team, "data-tone", "Warning"));
        Assert.NotNull(FindByAttr(team, "data-tone", "Danger"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refreshing_subscription_quota_updates_the_bar_with_the_percentage(bool refreshAll)
    {
        var secrets = new MemorySecretStore();
        await secrets.SetAsync(ProviderSubscriptionService.SecretServiceName, "codex/a", """{"accessToken":"test"}""",
            TestContext.Current.CancellationToken);
        using var session = AwTestApp.Fresh();
        AwSettingsStyles.EnsureRegistered();
        var account = new ProviderSubscriptionAccount
        {
            Id = "a",
            DisplayName = "Personal",
            IsCurrent = true,
            Quota = new ProviderQuotaSnapshot { Weekly = new ProviderQuotaWindow { UsedPercent = 1, WindowMinutes = 10080 } },
        };
        var provider = new ModelProviderRecord
        {
            Id = "codex",
            AuthKind = ProviderAuthKind.OAuthSubscription,
            Subscription = new ProviderSubscriptionConfig { Accounts = [account] },
        };
        var store = new InMemoryProviderStore(new ProvidersDocument { Providers = [provider] });
        using var client = new HttpClient(new QuotaHandler());
        using var service = new ProviderSubscriptionService(store, secrets, quota: new CodexSubscriptionQuotaService(httpClient: client));
        using var handle = session.MountNode(new AwProviderSubscriptionAccountsView
        {
            Provider = provider,
            Subscriptions = service,
        }, new Size(692, 550));

        AssertQuota(99);
        if (refreshAll)
        {
            handle.ClickAttribute("data-action", "sub-refresh-all-quotas");
        }
        else
        {
            handle.ClickAttribute("aria-label", AwSettingsText.Get(AppLangResourceKind.ProvidersQuotaRefresh));
        }

        AssertQuota(15);

        void AssertQuota(int remaining)
        {
            var card = handle.FindByAttribute("data-account-id", "a");
            Assert.NotNull(card);
            Assert.Contains(AwSettingsText.Format(AppLangResourceKind.ProvidersQuotaLeft, remaining), CollectText(card), StringComparison.Ordinal);
            var track = FindBySlot(card, "arc-progress-track");
            Assert.NotNull(track);
            var fill = FindBySlot(track, "arc-progress-fill");
            Assert.NotNull(fill);
            var width = track.BoundingRect.Width;
            Assert.True(width > 0);
            Assert.Equal(width * remaining / 100, fill.BoundingRect.Width, 1f);
        }
    }

    private sealed class QuotaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""{"rate_limit":{"secondary_window":{"used_percent":85,"window_minutes":10080}}}"""),
            });
    }

    [Fact]
    public void Batch_import_previews_in_a_dialog_and_clears_input_when_dismissed()
    {
        using var session = AwTestApp.Fresh();
        AwSettingsStyles.EnsureRegistered();
        var provider = new ModelProviderRecord
        {
            Id = "codex",
            AuthKind = ProviderAuthKind.OAuthSubscription,
            Subscription = new ProviderSubscriptionConfig
            {
                Accounts = [new ProviderSubscriptionAccount { Id = "a", DisplayName = "Personal", IsCurrent = true }],
            },
        };
        var store = new InMemoryProviderStore(new ProvidersDocument { Providers = [provider] });
        using var service = new ProviderSubscriptionService(store, new MemorySecretStore(), home: session.Paths.Home);
        using var handle = session.MountNode(new AwProviderSubscriptionAccountsView
        {
            Provider = provider,
            Subscriptions = service,
        }, new Size(692, 550));
        var root = handle.Root.RootElement;
        var card = handle.FindByAttribute("data-account-id", "a");
        Assert.NotNull(card);
        var before = card.BoundingRect;
        Assert.Null(FindBySlot(root, "sub-batch-import-dialog"));

        handle.ClickAttribute("data-action", "sub-batch-import");
        session.PumpFrames(4);
        var dialog = handle.FindByAttribute("data-slot", "arc-dialog-content");
        Assert.NotNull(FindBySlot(dialog, "sub-batch-import-dialog"));
        Assert.NotNull(handle.FindByAttribute("data-action", "sub-confirm-batch-import")?.GetAttribute("data-disabled"));
        Assert.True(FindBySlot(dialog, "arc-textarea")?.Focus());
        handle.Root.Input.DispatchTextInput(string.Join("\n", Enumerable.Repeat("{}", 14)));
        session.PumpFrames(2);
        Assert.True(handle.FindByAttribute("data-action", "sub-preview-import")?.Focus());
        handle.Window.TypeKey(PhysicalKey.Enter, KeyModifiers.None);
        session.PumpFrames(4);

        var result = FindBySlot(dialog, "sub-import-result");
        Assert.NotNull(result);
        Assert.Contains(AwSettingsText.Format(AppLangResourceKind.ProvidersImportPreviewResult, 0, 0, 14), CollectText(result), StringComparison.Ordinal);
        var submit = handle.FindByAttribute("data-action", "sub-confirm-batch-import");
        Assert.NotNull(submit);
        Assert.NotNull(submit.GetAttribute("data-disabled"));
        Assert.True(result.GetBoundingClientRect().Bottom <= submit.GetBoundingClientRect().Top);
        Assert.Single(service.ListAccounts(provider.Id));
        Assert.Equal(before, card.BoundingRect);

        Assert.True(FindBySlot(dialog, "arc-input-control")?.Focus());
        handle.Root.Input.DispatchTextInput("http://proxy.invalid");
        session.PumpFrames(2);
        Assert.Null(FindBySlot(dialog, "sub-import-result"));

        handle.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        Assert.True(session.PumpUntil(() => FindBySlot(root, "sub-batch-import-dialog") is null));
        // The dialog body unmounts before its closing overlay stops intercepting pointer input.
        session.PumpFrames(16);
        handle.ClickAttribute("data-action", "sub-batch-import");
        Assert.True(session.PumpUntil(() => FindBySlot(root, "sub-batch-import-dialog") is not null));
        Assert.Null(FindBySlot(root, "sub-import-result"));
        Assert.NotNull(handle.FindByAttribute("data-action", "sub-preview-import")?.GetAttribute("data-disabled"));
    }

    [Fact]
    public void Local_import_opens_an_empty_picker_in_a_dialog_and_can_be_cancelled()
    {
        using var session = AwTestApp.Fresh();
        AwSettingsStyles.EnsureRegistered();
        var previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", session.Paths.Home);
            using var service = new ProviderSubscriptionService(new InMemoryProviderStore(), new MemorySecretStore(), home: session.Paths.Home);
            using var handle = session.MountNode(new AwProviderSubscriptionImportDialog
            {
                ProviderId = "codex",
                Local = true,
                Subscriptions = service,
            }, new Size(500, 450));
            handle.ClickAttribute("data-action", "sub-import-local");
            session.PumpFrames(4);

            var dialog = handle.FindByAttribute("data-slot", "arc-dialog-content");
            Assert.NotNull(FindBySlot(dialog, "sub-local-import-dialog"));
            Assert.Null(FindBySlot(dialog, "arc-textarea"));
            Assert.NotNull(handle.FindByAttribute("data-action", "sub-confirm-local-import")?.GetAttribute("data-disabled"));
            Assert.True(handle.FindByAttribute("data-action", "sub-cancel-import")?.Focus());
            handle.Window.TypeKey(PhysicalKey.Enter, KeyModifiers.None);
            Assert.True(session.PumpUntil(() => FindBySlot(handle.Root.RootElement, "sub-local-import-dialog") is null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
        }
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static Element? FindByAttr(Element? root, string attr, string value)
    {
        if (root is null) return null;
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal)) return root;
        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null) return found;
        }
        return null;
    }

    private sealed class FakeDiagnosticsService : IProviderDiagnosticsService
    {
        public Task<ProviderDiagnosticOutcome> TestModelAsync(
            ProviderDiagnosticRequest request,
            Action<ProviderDiagnosticProgress>? onProgress = null,
            CancellationToken cancellationToken = default)
        {
            var outcome = new ProviderDiagnosticOutcome(
                Succeeded: true,
                ModelId: request.ModelId,
                Protocol: request.Protocol,
                StatusCode: 200,
                ReasonPhrase: "OK",
                HttpResponseMs: 120,
                FirstTokenWaitMs: 30,
                TtftMs: 150,
                TotalMs: 340,
                PreviewText: "OK",
                ThinkingText: "step 1",
                RawBody: "event: message_start\ndata: {}\n",
                RawBodyTruncated: false,
                ResponseContentType: "text/event-stream",
                RequestMethod: "POST",
                SanitizedRequestUrl: "https://api.deepseek.com/anthropic/v1/messages",
                RequestBodyJson: """{"model":"deepseek-v4-pro"}""",
                RequestHeaders: [new ProviderDiagnosticHeader("Authorization", "Bearer sk-t***1234")],
                ResponseHeaders: [new ProviderDiagnosticHeader("content-type", "text/event-stream")],
                Usage: new ProviderDiagnosticUsage(10, 4),
                TokensPerSecond: 21.0);
            return Task.FromResult(outcome);
        }

        public async Task<IReadOnlyList<ProviderDiagnosticOutcome>> TestBatchAsync(
            ProviderBatchTestRequest request,
            Action<ProviderBatchModelEvent>? onModelEvent = null,
            CancellationToken cancellationToken = default)
        {
            var list = new List<ProviderDiagnosticOutcome>(request.ModelIds.Count);
            foreach (var id in request.ModelIds)
            {
                onModelEvent?.Invoke(new ProviderBatchModelEvent(id, true, null));
                var o = await TestModelAsync(new ProviderDiagnosticRequest(request.Provider, request.Protocol, id), null, cancellationToken).ConfigureAwait(false);
                onModelEvent?.Invoke(new ProviderBatchModelEvent(id, false, o));
                list.Add(o);
            }
            return list;
        }
    }

    private sealed class FakeLocalScanner : ILocalInferenceScanner
    {
        public DetectedLocalEngine OllamaEngine { get; } = new(
            EngineId: "ollama-local",
            DisplayName: "Local Ollama",
            DisplayNameZh: "本地 Ollama",
            PresetId: "ollama-local",
            RootUrl: "http://127.0.0.1:11434",
            IsRunning: true,
            LatencyMs: 6,
            Endpoints:
            [
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = "http://127.0.0.1:11434/v1", Enabled = true },
                new ProviderProtocolEndpoint { Protocol = ProviderProtocol.Anthropic, BaseUrl = "http://127.0.0.1:11434", Enabled = true },
            ],
            Models:
            [
                new ManagedModelSpec { Id = "qwen3-coder:32b", DisplayName = "Qwen3 Coder 32B", Enabled = true },
            ]);

        public Task<IReadOnlyList<DetectedLocalEngine>> ScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DetectedLocalEngine>>([OllamaEngine]);

        public Task<DetectedLocalEngine?> ProbeCustomLoopbackAsync(string baseUrl, string? displayName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<DetectedLocalEngine?>(OllamaEngine);
    }

    private static Element? FindBySlot(Element? root, string slot)
    {
        if (root is null)
        {
            return null;
        }

        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Collect(root, sb);
        return sb.ToString();

        static void Collect(Element node, StringBuilder acc)
        {
            if (!string.IsNullOrWhiteSpace(node.TextContent))
            {
                acc.Append(node.TextContent).Append(' ');
            }

            foreach (var child in node.Children)
            {
                Collect(child, acc);
            }
        }
    }

    private sealed class FakeProviderService(IProviderStore store, ISecretStore secrets) : IModelProviderService
    {
        public Dictionary<string, ProviderTestResult> NextResults { get; } = new(StringComparer.Ordinal);

        public event EventHandler? Changed
        {
            add => store.Changed += value;
            remove => store.Changed -= value;
        }

        public IReadOnlyList<ModelProviderRecord> ListProviders() => store.Current.Providers;

        public IReadOnlyList<ModelProviderRecord> ListCompatibleProviders(AgentDefinition definition, bool requireRemoteTunnel = false) =>
            store.Current.Providers;

        public ModelProviderRecord? Find(string providerId) =>
            store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));

        public IReadOnlyList<PinnedLaunchPreset> ListPinnedPresets() => store.Current.PinnedPresets;

        public async Task<ModelProviderRecord> SaveAsync(ModelProviderRecord record, string? newApiKey = null, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(newApiKey))
            {
                await secrets.SetAsync(ModelProviderService.SecretServiceName, record.Id, newApiKey, cancellationToken).ConfigureAwait(false);
            }

            store.Update(doc =>
            {
                var idx = doc.Providers.FindIndex(p => string.Equals(p.Id, record.Id, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    doc.Providers[idx] = record;
                }
                else
                {
                    doc.Providers.Add(record);
                }
            });
            return record;
        }

        public async Task RemoveAsync(string providerId, CancellationToken cancellationToken = default)
        {
            await secrets.DeleteAsync(ModelProviderService.SecretServiceName, providerId, cancellationToken).ConfigureAwait(false);
            store.Update(doc => doc.Providers.RemoveAll(p => string.Equals(p.Id, providerId, StringComparison.Ordinal)));
        }

        public void SetEnabled(string providerId, bool enabled) =>
            store.Update(doc =>
            {
                var target = doc.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
                target?.Enabled = enabled;
            });

        public async Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default) =>
            !string.IsNullOrWhiteSpace(await ReadSecretAsync(providerId, cancellationToken).ConfigureAwait(false));

        public Task<string?> ReadSecretAsync(string providerId, CancellationToken cancellationToken = default) =>
            secrets.GetAsync(ModelProviderService.SecretServiceName, providerId, cancellationToken);

        public Task<ProviderTestResult> TestConnectionAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextResults.TryGetValue(record.Id, out var res) ? res : new ProviderTestResult(true, 42));

        public Task<IReadOnlyList<ManagedModelSpec>> FetchRemoteModelsAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedModelSpec>>([]);

        public PinnedLaunchPreset PinPreset(PinnedLaunchPreset preset) => preset;

        public void UnpinPreset(string presetId) { }
    }
}
