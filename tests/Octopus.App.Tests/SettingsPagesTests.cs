using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Import;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Settings;
using Octopus.App.Settings.Agents;
using Octopus.App.Settings.Appearance;
using Octopus.App.Settings.Budget;
using Octopus.App.Settings.General;
using Octopus.App.Settings.Mcp;
using Octopus.App.Settings.Plugins;
using Octopus.App.Settings.Providers;
using Octopus.App.Settings.Remote;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Settings.Ssh;
using Octopus.App.Settings.Wallet;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;
using Octopus.Core.Updates;
using Octopus.Platform;
using Octopus.Remote.Relay;
using Octopus.Ssh;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class SettingsPagesTests
{
    [Fact]
    public void General_shows_startup_before_recovery_and_explains_background_options_without_hover()
    {
        using var session = AwTestApp.Fresh();
        var view = new AwSettingsView { Settings = session.Settings, ThemeService = session.ThemeService };
        using var handle = session.MountNode(view, new Size(1050, 820));
        var text = CollectText(handle.Root.RootElement);
        var previous = -1;
        foreach (var key in new[]
        {
            AppLangResourceKind.SettingsTrayShow,
            AppLangResourceKind.SettingsStartInTray,
            AppLangResourceKind.SettingsAgentRecoveryGroup,
            AppLangResourceKind.SettingsResumeAgentsDescription,
            AppLangResourceKind.SettingsBackgroundGroup,
            AppLangResourceKind.SettingsAutoDisconnectIdleAgentsDescription,
            AppLangResourceKind.SettingsPreventSleepDescription,
        })
        {
            var index = text.IndexOf(AppLangResources.Get(key), StringComparison.Ordinal);
            Assert.True(index > previous, $"Missing or out of order: {key}");
            previous = index;
        }
    }

    [Fact]
    public void DevicePicker_overlays_navigation()
    {
        using var session = AwTestApp.Fresh();
        var view = new AwSettingsView { Settings = session.Settings, ThemeService = session.ThemeService };
        using var handle = session.MountNode(view, new Size(1080, 720));
        session.PumpFrames(3);

        var root = handle.Root.RootElement;
        Element Slot(string name) => Assert.IsAssignableFrom<Element>(FindBySlot(root, name));
        var before = Slot("settings-nav-list").GetBoundingRect();
        ClickElement(handle, Slot("settings-device-trigger"));
        session.PumpFrames(12);
        Assert.Equal(before, Slot("settings-nav-list").GetBoundingRect());
        Assert.True(Slot("settings-device-picker").GetBoundingRect().Height > 0);

        ClickElement(handle, Slot("settings-device-trigger"));
        session.PumpFrames(12);
        Assert.False(view.TryDismissInnerModal());
        Assert.Equal(before, Slot("settings-nav-list").GetBoundingRect());
    }

    [Fact]
    public async Task Providers_page_has_no_fake_rows_and_persists_crud_to_provider_and_secret_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var importRequested = 0;

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            OnImportDeepLinkRequested = () => importRequested++,
        };

        using var handle = session.MountNode(page, new Size(920, 720));

        // 0 fake providers when store is empty.
        Assert.Equal(0, page.ProviderCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-empty-state"));
        var initialText = CollectText(handle.Root.RootElement);
        Assert.DoesNotContain("api.example.com", initialText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OpenRouter Aggregator", initialText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Anthropic Official", initialText, StringComparison.OrdinalIgnoreCase);

        // Save persists metadata to IProviderStore and API key strictly to ISecretStore.
        var saved = page.SaveProvider(
            "My Gateway",
            ProviderProtocol.Anthropic,
            "https://gateway.internal.test/v1",
            apiKey: "sk-ant-real-secret-1234",
            modelsCsv: "claude-sonnet-4-5, claude-opus-4-5",
            allowRemoteTunnel: true);
        Assert.True(saved);
        session.PumpFrames(2);

        Assert.Equal(1, page.ProviderCount);
        Assert.Single(providerStore.Current.Providers);
        var record = providerStore.Current.Providers[0];
        Assert.Equal("My Gateway", record.Name);
        Assert.Equal(ProviderProtocol.Anthropic, record.Protocol);
        Assert.Equal("https://gateway.internal.test/v1", record.BaseUrl);
        Assert.Equal(2, record.Models.Count);
        Assert.True(record.Enabled);
        Assert.Null(FindBySlot(handle.Root.RootElement, "providers-empty-state"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-row"));

        var storedSecret = await secretStore.GetAsync(ModelProviderService.SecretServiceName, record.Id, ct);
        Assert.Equal("sk-ant-real-secret-1234", storedSecret);

        // Toggle enabled persists to IProviderStore.
        page.ToggleProvider(record.Id, false);
        session.PumpFrames(2);
        Assert.False(providerStore.Current.Providers[0].Enabled);

        // Delete removes from IProviderStore and restores clean empty state.
        page.RemoveProvider(record.Id);
        session.PumpFrames(2);
        Assert.Equal(0, page.ProviderCount);
        Assert.Empty(providerStore.Current.Providers);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-empty-state"));
        Assert.Equal(0, importRequested);
    }

    [Fact]
    public void Mcp_page_has_no_fake_rows_and_persists_to_settings_store()
    {
        using var session = AwTestApp.Fresh();
        var page = new AwMcpPageView { Settings = session.Settings };
        using var handle = session.MountNode(page, new Size(920, 720));

        // 0 fake servers when settings store is empty.
        Assert.Equal(0, page.ServerCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-empty-state"));
        var emptyText = CollectText(handle.Root.RootElement);
        Assert.DoesNotContain("mcp.context7.com", emptyText, StringComparison.OrdinalIgnoreCase);

        // Add stdio and http servers -> persisted into AppSettingsModel.Agents.McpServers.
        Assert.True(page.AddServer("local-fs", McpTransportKinds.Stdio, "npx -y @modelcontextprotocol/server-filesystem ."));
        Assert.True(page.AddServer("docs-http", McpTransportKinds.Http, "https://docs.internal.test/mcp"));
        session.PumpFrames(2);

        Assert.Equal(2, page.ServerCount);
        Assert.Equal(2, session.Settings.Current.Agents.McpServers.Count);
        var stdioSrv = session.Settings.Current.Agents.McpServers[0];
        Assert.Equal("local-fs", stdioSrv.Name);
        Assert.Equal("npx", stdioSrv.Command);
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "."], stdioSrv.Args);
        var httpSrv = session.Settings.Current.Agents.McpServers[1];
        Assert.Equal("https://docs.internal.test/mcp", httpSrv.Url);

        // Toggle enabled & remove persist back to ISettingsStore.
        page.ToggleServer(stdioSrv.Id, false);
        session.PumpFrames(2);
        Assert.False(session.Settings.Current.Agents.McpServers[0].Enabled);

        page.RemoveServer(stdioSrv.Id);
        page.RemoveServer(httpSrv.Id);
        session.PumpFrames(2);
        Assert.Equal(0, page.ServerCount);
        Assert.Empty(session.Settings.Current.Agents.McpServers);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "mcp-empty-state"));
    }

    [Fact]
    public void Plugins_page_reads_and_toggles_real_plugin_state_store_without_fake_entries()
    {
        using var session = AwTestApp.Fresh();
        using var pluginStore = new JsonPluginStateStore(session.Paths);
        pluginStore.Load();

        var page = new AwPluginsPageView
        {
            Settings = session.Settings,
            PluginStateStore = pluginStore,
        };
        using var handle = session.MountNode(page, new Size(920, 720));

        // 0 fake plugins when store is empty.
        Assert.Equal(0, page.PluginCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "plugins-empty-state"));
        var emptyText = CollectText(handle.Root.RootElement);
        Assert.DoesNotContain("Telegram Bot Bridge", emptyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Feishu / Lark Bridge", emptyText, StringComparison.OrdinalIgnoreCase);

        // Permissions tab also shows clean empty state with no fake grants.
        page.SelectTab("permissions");
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "plugins-permissions-empty-state"));

        // Seed a real plugin entry with a permission grant in IPluginStateStore.
        pluginStore.Update(doc =>
        {
            doc.Plugins["acme.custom-tool"] = new PluginRecord
            {
                Enabled = true,
                Version = "1.2.3",
                Source = PluginSource.File,
                Grants = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["storage:kv"] = "granted",
                },
            };
        });
        session.PumpFrames(2);

        page.SelectTab("installed");
        session.PumpFrames(2);
        Assert.Equal(1, page.PluginCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "plugin-row"));
        Assert.Single(page.PermissionEntries);

        // Toggling plugin enabled state persists to IPluginStateStore.
        page.TogglePlugin("acme.custom-tool", false);
        session.PumpFrames(2);
        Assert.False(pluginStore.Current.Plugins["acme.custom-tool"].Enabled);
    }

    [Fact]
    public void Ssh_and_remote_hosts_pages_have_zero_fake_hosts_and_ssh_persists_to_catalog()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.Home);
        var sshCatalog = new SshHostCatalog(session.Paths.Home);

        var sshPage = new AwSshPageView
        {
            Settings = session.Settings,
            SshHostCatalog = sshCatalog,
        };
        using (var sshHandle = session.MountNode(sshPage, new Size(920, 720)))
        {
            Assert.Equal(0, sshPage.HostCount);
            Assert.NotNull(FindBySlot(sshHandle.Root.RootElement, "ssh-empty-state"));
            var sshText = CollectText(sshHandle.Root.RootElement);
            Assert.DoesNotContain("192.168.", sshText, StringComparison.Ordinal);
            Assert.DoesNotContain("ubuntu@", sshText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dev-box", sshText, StringComparison.OrdinalIgnoreCase);

            // Adding a host writes cleanly into isolated temp ~/.ssh/config and reloads.
            Assert.True(sshPage.AddHost("build-node", "10.20.30.40", "ci", "2222"));
            session.PumpFrames(2);
            Assert.Equal(1, sshPage.HostCount);
            Assert.Single(sshCatalog.Current.Hosts);
            Assert.Equal("build-node", sshCatalog.Current.Hosts[0].Alias);

            // Removing the host updates ~/.ssh/config and restores empty state.
            sshPage.RemoveHost("build-node");
            session.PumpFrames(2);
            Assert.Equal(0, sshPage.HostCount);
            Assert.Empty(sshCatalog.Current.Hosts);
            Assert.NotNull(FindBySlot(sshHandle.Root.RootElement, "ssh-empty-state"));
        }

        var remotePage = new AwRemoteHostsPageView { Settings = session.Settings };
        using var remoteHandle = session.MountNode(remotePage, new Size(920, 720));
        Assert.Equal(0, remotePage.HostCount);
        Assert.NotNull(FindBySlot(remoteHandle.Root.RootElement, "remote-hosts-empty-state"));
        var remoteText = CollectText(remoteHandle.Root.RootElement);
        Assert.DoesNotContain("192.168.", remoteText, StringComparison.Ordinal);
        Assert.DoesNotContain("hk-free-01", remoteText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sandboxes_page_persists_default_policy_and_custom_profiles_to_sandbox_store()
    {
        using var session = AwTestApp.Fresh();
        var sandboxStore = new InMemorySandboxStore();
        var page = new AwSandboxesPageView
        {
            Settings = session.Settings,
            SandboxStore = sandboxStore,
        };
        using var handle = session.MountNode(page, new Size(920, 720));

        Assert.Equal(0, page.ProfileCount);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "sandboxes-empty-state"));

        page.SetDefaultImage("ubuntu:24.04");
        page.SetNetworkPolicy(SandboxNetworkPolicy.Deny);
        page.SetMemoryLimitGb(8);
        page.SetBlockSensitiveMounts(true);
        session.PumpFrames(2);

        Assert.Single(sandboxStore.Current.Profiles);
        var defaultProfile = sandboxStore.Current.Profiles[0];
        Assert.Equal("ubuntu:24.04", defaultProfile.Image);
        Assert.Equal(SandboxNetworkPolicy.Deny, defaultProfile.NetworkPolicy);
        Assert.Equal(8192, defaultProfile.Resources.MemoryMb);
        Assert.True(defaultProfile.MountPolicy.BlockSensitiveHostPaths);
        Assert.Equal(defaultProfile.Id, sandboxStore.Current.DefaultProfileId);

        Assert.True(page.AddProfile("Podman Dev", SandboxProviderKind.Podman, "node:22-bookworm"));
        session.PumpFrames(2);
        Assert.Equal(2, page.ProfileCount);
        Assert.Equal(2, sandboxStore.Current.Profiles.Count);
    }

    [Fact]
    public void General_appearance_budget_and_wallet_pages_bind_cleanly_without_fake_metrics()
    {
        using var session = AwTestApp.Fresh();

        var general = new AwGeneralPageView { Settings = session.Settings };
        using (var genHandle = session.MountNode(general, new Size(920, 720)))
        {
            general.SetCloseAction(TrayCloseActions.MinimizeToTray);
            general.SetUpdateMode(UpdateSettingValues.Notify);
            general.SetUpdateChannel(UpdateSettingValues.Preview);
            session.PumpFrames(2);

            Assert.Equal(TrayCloseActions.MinimizeToTray, session.Settings.Current.Tray.CloseAction);
            Assert.True(session.Settings.Current.Tray.CloseToTray);
            Assert.Equal(UpdateSettingValues.Notify, session.Settings.Current.Updates.Mode);
            Assert.Equal(UpdateSettingValues.Preview, session.Settings.Current.Updates.Channel);
            Assert.NotNull(FindBySlot(genHandle.Root.RootElement, "settings-general-page"));
        }

        var appearance = new AwAppearancePageView
        {
            ThemeService = session.ThemeService,
            Settings = session.Settings,
        };
        using (var appHandle = session.MountNode(appearance, new Size(920, 720)))
        {
            appearance.SelectLayoutPreset(WorkbenchLayoutPresets.Codex);
            session.PumpFrames(2);
            Assert.Equal(WorkbenchLayoutPresets.Codex, session.Settings.Current.Layout.Preset);
            Assert.False(session.Settings.Current.Layout.ShowActivityBar);
            Assert.NotNull(FindBySlot(appHandle.Root.RootElement, "settings-appearance-page"));
        }

        var budget = new AwBudgetPageView { Settings = session.Settings };
        using (var budgetHandle = session.MountNode(budget, new Size(920, 720)))
        {
            var budgetText = CollectText(budgetHandle.Root.RootElement);
            Assert.DoesNotContain("$4.20", budgetText, StringComparison.Ordinal);
            Assert.DoesNotContain("$38.60", budgetText, StringComparison.Ordinal);
        }

        var wallet = new AwWalletPageView { Settings = session.Settings };
        using (var walletHandle = session.MountNode(wallet, new Size(920, 720)))
        {
            var walletText = CollectText(walletHandle.Root.RootElement);
            Assert.DoesNotContain("$12.50", walletText, StringComparison.Ordinal);
            Assert.DoesNotContain("1.4 GB", walletText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Settings_view_wires_external_import_and_provider_import_dialogs_with_real_persistence()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();

        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            ProviderStore = providerStore,
            SecretStore = secretStore,
        };
        using var handle = session.MountNode(settingsView, new Size(1200, 820));

        // Device picker contains only the local machine when no remote hosts are paired (zero fake cloud-hk-01).
        Assert.Single(settingsView.EffectiveDevices);
        Assert.True(settingsView.EffectiveDevices[0].IsLocal);

        // 1. Open External Import dialog from SettingsView (Orca / T3Code).
        settingsView.OpenExternalImportDialog("t3code");
        session.PumpFrames(2);
        Assert.True(settingsView.IsExternalImportDialogOpen);
        var extModal = FindBySlot(handle.Root.RootElement, "settings-external-import-modal");
        Assert.NotNull(extModal);
        var extDialog = FindBySlot(extModal!, "external-import-dialog");
        Assert.NotNull(extDialog);
        Assert.Equal("t3code", extDialog!.GetAttribute("data-source"));

        settingsView.CloseImportDialogs();
        session.PumpFrames(2);
        Assert.False(settingsView.IsExternalImportDialogOpen);
        Assert.Null(FindBySlot(handle.Root.RootElement, "settings-external-import-modal"));

        // 2. Open Provider Import dialog with no pre-filled link -> starts on clean paste input step (zero fake api.example.com).
        settingsView.SelectSection("providers");
        settingsView.OpenProviderImportDialog();
        session.PumpFrames(2);
        Assert.True(settingsView.IsProviderImportDialogOpen);
        var provModal = FindBySlot(handle.Root.RootElement, "settings-provider-import-modal");
        Assert.NotNull(provModal);
        Assert.NotNull(FindBySlot(provModal!, "provider-import-input-step"));
        Assert.DoesNotContain("api.example.com", CollectText(provModal!), StringComparison.OrdinalIgnoreCase);
        settingsView.CloseImportDialogs();
        session.PumpFrames(2);

        // 3. Parse & confirm an OPIP v1 deep link directly through AwProviderImportDialogView wired to IProviderStore & ISecretStore.
        const string deepLink = "octopus://provider/import?v=1&name=RelayProd&protocol=anthropic&baseUrl=https%3A%2F%2Frelay.company.test&apiKey=sk-ant-prod-secret-4321";
        IReadOnlyList<ModelProviderRecord>? persisted = null;
        var importDialog = new AwProviderImportDialogView
        {
            ProviderStore = providerStore,
            SecretStore = secretStore,
            OnProvidersPersisted = list => persisted = list,
        };
        using (var importHandle = session.MountNode(importDialog, new Size(640, 720)))
        {
            Assert.False(importDialog.HasParsedPayload);
            Assert.NotNull(FindBySlot(importHandle.Root.RootElement, "provider-import-input-step"));

            // Invalid input shows validation feedback and does not fabricate a payload.
            Assert.False(importDialog.ParseInput("not-a-valid-link"));
            Assert.False(importDialog.HasParsedPayload);

            // Valid OPIP v1 deep link parses cleanly and masks the API key.
            Assert.True(importDialog.ParseInput(deepLink));
            session.PumpFrames(2);
            Assert.True(importDialog.HasParsedPayload);
            Assert.Equal("relay.company.test", importDialog.TargetHostSummary);
            Assert.DoesNotContain("prod-secret", importDialog.MaskedApiKey, StringComparison.OrdinalIgnoreCase);

            // Confirming import persists provider record to IProviderStore and secret to ISecretStore.
            var created = importDialog.ConfirmImport();
            Assert.Single(created);
            Assert.NotNull(persisted);
            Assert.Single(providerStore.Current.Providers);
            Assert.Equal("RelayProd", providerStore.Current.Providers[0].Name);
            var savedKey = await secretStore.GetAsync(ModelProviderService.SecretServiceName, created[0].Id, ct);
            Assert.Equal("sk-ant-prod-secret-4321", savedKey);
        }

        // AwProvidersPageView inside AwSettingsView automatically reflects the newly imported provider!
        session.PumpFrames(2);
        var providersPage = FindBySlot(handle.Root.RootElement, "settings-providers-page");
        Assert.NotNull(providersPage);
        Assert.Equal("1", providersPage!.GetAttribute("data-provider-count"));
        Assert.Contains("RelayProd", CollectText(providersPage), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provider_import_dialog_supports_target_cloud_and_both_and_settings_view_consumes_pending_deep_link()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();

        const string cloudOnlyLink = "octopus://provider/import?v=1&target=cloud&cloudMachineId=cm-primary&name=RoutinCloud&protocol=anthropic&baseUrl=https%3A%2F%2Fapi.routin.ai%2Fplan&apiKey=plan-cloud-secret-9999&source=routin-ai";
        var cloudPushedCount = 0;
        string? capturedMachineId = null;
        var cloudDialog = new AwProviderImportDialogView
        {
            ImportUriText = cloudOnlyLink,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            CloudImportOverride = (items, source, machineId, pinToLauncher, _) =>
            {
                cloudPushedCount = items.Count;
                capturedMachineId = machineId;
                return Task.FromResult(new CloudProviderImportResult(machineId ?? "cm-primary", "HK Cloud", items.Count, 0));
            },
        };

        using (var cloudHandle = session.MountNode(cloudDialog, new Size(640, 760)))
        {
            Assert.True(cloudDialog.HasParsedPayload);
            Assert.False(cloudDialog.IsLocalTargetSelected);
            Assert.True(cloudDialog.IsCloudTargetSelected);

            var localCreated = cloudDialog.ConfirmImport();
            Assert.Empty(localCreated);
            Assert.Empty(providerStore.Current.Providers);
            Assert.NotNull(cloudDialog.LastCloudImportTask);
            await cloudDialog.LastCloudImportTask!.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, cloudPushedCount);
            Assert.Equal("cm-primary", capturedMachineId);
        }

        // target=both persists locally AND pushes to Octopus Cloud.
        const string bothLink = "octopus://provider/import?v=1&target=both&name=RoutinBoth&protocol=openaiResponses&baseUrl=https%3A%2F%2Fapi.routin.ai%2Fv1&apiKey=sk-both-secret-1111&source=routin-ai";
        var bothCloudCount = 0;
        var bothDialog = new AwProviderImportDialogView
        {
            ImportUriText = bothLink,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            CloudImportOverride = (items, _, _, _, _) =>
            {
                bothCloudCount = items.Count;
                return Task.FromResult(new CloudProviderImportResult("cm-primary", "HK Cloud", items.Count, 0));
            },
        };

        using (var bothHandle = session.MountNode(bothDialog, new Size(640, 760)))
        {
            Assert.True(bothDialog.IsLocalTargetSelected);
            Assert.True(bothDialog.IsCloudTargetSelected);

            var localCreated = bothDialog.ConfirmImport();
            Assert.Single(localCreated);
            Assert.Single(providerStore.Current.Providers);
            Assert.NotNull(bothDialog.LastCloudImportTask);
            await bothDialog.LastCloudImportTask!.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(1, bothCloudCount);
        }

        // AwSettingsView consumes PendingProviderImportUri + PendingProviderImportVersion on mount.
        var handled = false;
        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            InitialSection = "providers",
            PendingProviderImportUri = cloudOnlyLink,
            PendingProviderImportVersion = 1,
            OnPendingProviderImportHandled = () => handled = true,
        };
        using var settingsHandle = session.MountNode(settingsView, new Size(1040, 760));
        session.PumpFrames(2);
        Assert.True(handled);
        Assert.True(settingsView.IsProviderImportDialogOpen);
    }

    [Fact]
    public void Settings_first_scroll_keeps_offset_when_content_relayouts()
    {
        using var session = AwTestApp.Fresh();
        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            InitialSection = "general",
        };
        using var handle = session.MountNode(settingsView, new Size(1100, 420));
        session.PumpFrames(4);

        var content = FindByClass(handle.Root.RootElement, "octo-settings-content-scroll");
        var nav = FindBySlot(handle.Root.RootElement, "settings-nav-list");
        Assert.NotNull(content);
        Assert.NotNull(nav);
        Assert.False(content!.ScrollController.ScrollAnchoring);
        Assert.False(nav!.ScrollController.ScrollAnchoring);
        Assert.True(
            content.ScrollController.MaxOffset.Y > 80,
            $"Expected the general page to overflow, got MaxOffset.Y={content.ScrollController.MaxOffset.Y:0.#}");

        var rect = content.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var timestamp = 20.0;
        var began = RawPointerEvent.CreateWheel(
            center, 0f, -80f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Began, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestamp));
        handle.Window.SendPointer(in began);
        session.PumpFrames(1);

        timestamp += 16;
        var changed = RawPointerEvent.CreateWheel(
            center, 0f, -160f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Changed, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestamp));
        handle.Window.SendPointer(in changed);
        session.PumpFrames(1);

        timestamp += 16;
        var ended = RawPointerEvent.CreateWheel(
            center, 0f, 0f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Ended, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestamp));
        handle.Window.SendPointer(in ended);
        SettleScroll(session, content.ScrollController);

        var scrolled = content.ScrollController.OffsetY;
        Assert.False(content.ScrollController.IsScrolling);
        Assert.True(scrolled > 40, $"Expected the first scroll to stick, got OffsetY={scrolled:0.#}");

        var general = FindOwner<AwGeneralPageView>(handle.Root.RootElement);
        Assert.NotNull(general);
        general!.SetCloseAction(TrayCloseActions.MinimizeToTray);
        session.PumpFrames(4);

        Assert.True(
            Math.Abs(content.ScrollController.OffsetY - scrolled) <= 8,
            $"Expected the first scroll to survive the general-page reflow, before={scrolled:0.#}, after={content.ScrollController.OffsetY:0.#}");

        settingsView.OpenExternalImportDialog("orca");
        session.PumpFrames(4);
        settingsView.CloseImportDialogs();
        session.PumpFrames(4);

        var after = FindByClass(handle.Root.RootElement, "octo-settings-content-scroll");
        Assert.NotNull(after);
        Assert.False(after!.ScrollController.ScrollAnchoring);
        Assert.True(
            Math.Abs(after.ScrollController.OffsetY - scrolled) <= 8,
            $"Expected offset to survive the follow-up layout, before={scrolled:0.#}, after={after.ScrollController.OffsetY:0.#}");

        settingsView.SelectSection("agents");
        session.PumpFrames(2);
        Assert.Null(FindByClass(handle.Root.RootElement, "octo-settings-content-scroll"));

        settingsView.SelectSection("general");
        session.PumpFrames(4);
        var returned = FindByClass(handle.Root.RootElement, "octo-settings-content-scroll");
        Assert.NotNull(returned);
        Assert.False(returned!.ScrollController.ScrollAnchoring);
        Assert.True(
            returned.ScrollController.OffsetY <= 1,
            $"Expected leaving Agents to reopen the section at the top, got OffsetY={returned.ScrollController.OffsetY:0.#}");
    }

    [Fact]
    public void Agents_uninstalled_section_scroll_stays_put_across_background_updates_and_selection()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var installedIds = catalog.Definitions.Take(12).Select(static d => d.Id).ToList();
        var scanner = new FakeAgentsScrollScanner(installedIds);
        var installer = new FakeAgentsScrollInstaller
        {
            UpdatableIds = new HashSet<string>(installedIds.Take(2), StringComparer.OrdinalIgnoreCase),
        };
        using var updates = new AgentCliUpdates(
            catalog,
            scanner,
            installer,
            session.Settings,
            new AwDialogCoordinator(),
            session.PlatformServices.Dispatcher,
            TimeProvider.System);

        AwAppHost.Reset();
        AwAppHost.PlatformBackend = session.Platform;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.AddSingleton<IAppPaths>(session.Paths);
            services.AddSingleton<ISettingsStore>(session.Settings);
            services.AddSingleton<IAgentCatalog>(catalog);
            services.AddSingleton<IAgentScanner>(scanner);
            services.AddSingleton<IAgentInstaller>(installer);
        };

        try
        {
            _ = AwAppHost.Get<IAgentScanner>();
            var settingsView = new AwSettingsView
            {
                Settings = session.Settings,
                ThemeService = session.ThemeService,
                AgentCatalog = catalog,
                AgentUpdates = updates,
                InitialSection = "agents",
            };

            using var handle = session.MountNode(settingsView, new Size(1100, 600));
            session.PumpFrames(4);

            var list = FindByClass(handle.Root.RootElement, "octo-agents-list-scroll");
            var detail = FindByClass(handle.Root.RootElement, "octo-agents-detail-scroll");
            Assert.NotNull(list);
            Assert.NotNull(detail);
            var listScroll = list!.ScrollController;
            Assert.False(listScroll.ScrollAnchoring);
            Assert.False(detail!.ScrollController.ScrollAnchoring);

            var uninstalledGroup = FindBySlot(handle.Root.RootElement, "agents-group-uninstalled");
            Assert.NotNull(uninstalledGroup);
            listScroll.JumpTo(0, listScroll.MaxOffset.Y);
            session.PumpFrames(3);
            ClickElement(handle, uninstalledGroup!);
            session.PumpFrames(4);

            Assert.True(
                listScroll.MaxOffset.Y > 800,
                $"Expected expanded uninstalled CLI list to overflow significantly, got MaxOffset.Y={listScroll.MaxOffset.Y:0.#}");

            // Scroll so the uninstalled CLI header sits at the top of the viewport, then let a
            // background update check insert the Updatable group above it (#500).
            var listRect = list.GetBoundingRect();
            var expandedGroup = FindBySlot(handle.Root.RootElement, "agents-group-uninstalled");
            Assert.NotNull(expandedGroup);
            var groupScrollY = listScroll.OffsetY + (expandedGroup!.GetBoundingRect().Top - listRect.Top);
            listScroll.JumpTo(0, groupScrollY);
            session.PumpFrames(4);
            var beforeUpdatesY = listScroll.OffsetY;
            Assert.True(beforeUpdatesY > 300, $"Expected scrolled offset at uninstalled header, got {beforeUpdatesY:0.#}");

            installer.Target = "9.9.9";
            _ = updates.CheckAsync();
            WaitForCondition(session, () => !updates.IsBusy && updates.Count > 0);
            session.PumpFrames(4);

            Assert.True(
                Math.Abs(listScroll.OffsetY - beforeUpdatesY) <= 2,
                $"Expected background update refresh not to jump scroll toward top: before={beforeUpdatesY:0.#}, after={listScroll.OffsetY:0.#}");

            // Manually scroll down via wheel all the way to the bottom and verify it stays there.
            var center = new Point(listRect.X + (listRect.Width * 0.5f), listRect.Y + (listRect.Height * 0.5f));
            var timestamp = 100.0;
            var began = RawPointerEvent.CreateWheel(
                center, 0f, -80f, WheelDeltaMode.Pixel, precise: true,
                ScrollPhase.Began, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                TimeSpan.FromMilliseconds(timestamp));
            handle.Window.SendPointer(in began);
            session.PumpFrames(1);

            for (var i = 0; i < 40; i++)
            {
                timestamp += 16.0;
                var wheel = RawPointerEvent.CreateWheel(
                    center, 0f, -120f, WheelDeltaMode.Pixel, precise: true,
                    ScrollPhase.Changed, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                    TimeSpan.FromMilliseconds(timestamp));
                handle.Window.SendPointer(in wheel);
                session.PumpFrames(1);
            }

            timestamp += 16.0;
            var ended = RawPointerEvent.CreateWheel(
                center, 0f, 0f, WheelDeltaMode.Pixel, precise: true,
                ScrollPhase.Ended, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                TimeSpan.FromMilliseconds(timestamp));
            handle.Window.SendPointer(in ended);
            SettleScroll(session, listScroll);

            var bottomY = listScroll.OffsetY;
            Assert.True(
                bottomY >= listScroll.MaxOffset.Y - 2,
                $"Expected wheel scroll to reach the bottom: OffsetY={bottomY:0.#}, MaxOffset.Y={listScroll.MaxOffset.Y:0.#}");

            // Clicking the last uninstalled agent triggers SelectAgent + async install option loading.
            var items = FindAllBySlot(list, "agent-list-item");
            Assert.True(items.Count > installedIds.Count);
            ClickElement(handle, items[^1]);
            session.PumpFrames(6);

            Assert.True(
                Math.Abs(listScroll.OffsetY - bottomY) <= 2,
                $"Expected selecting an uninstalled agent not to reset scroll: before={bottomY:0.#}, after={listScroll.OffsetY:0.#}");

            // Clearing the updates group above must not pull the bottom scroll position back to the top.
            installer.Target = null;
            _ = updates.CheckAsync();
            WaitForCondition(session, () => !updates.IsBusy && updates.Count == 0);
            session.PumpFrames(4);

            Assert.True(
                listScroll.OffsetY >= listScroll.MaxOffset.Y - 2 && listScroll.OffsetY > 800,
                $"Expected clearing updates to stay at the bottom: OffsetY={listScroll.OffsetY:0.#}, MaxOffset.Y={listScroll.MaxOffset.Y:0.#}");
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    [Fact]
    public void Agents_defaults_scroller_disables_scroll_anchoring()
    {
        using var session = AwTestApp.Fresh();
        var page = new AwAgentsPageView
        {
            Settings = session.Settings,
            Catalog = new AgentCatalog(session.Paths),
        };

        using var handle = session.MountNode(page, new Size(1024, 600));
        session.PumpFrames(4);

        var list = FindByClass(handle.Root.RootElement, "octo-agents-list-scroll");
        Assert.NotNull(list);
        Assert.False(list!.ScrollController.ScrollAnchoring);

        // Switch to the Defaults tab via the segmented control and verify its scroller also disables anchoring.
        var header = FindByClass(handle.Root.RootElement, "octo-agents-list-header");
        Assert.NotNull(header);
        var modeTabs = FindAllBySlot(header!, "arc-segmented-item");
        Assert.Equal(2, modeTabs.Count);
        ClickElement(handle, modeTabs[1]);
        session.PumpFrames(4);

        var defaultsScroll = FindBySlot(handle.Root.RootElement, "agents-defaults-panel");
        Assert.NotNull(defaultsScroll);
        Assert.False(defaultsScroll!.ScrollController.ScrollAnchoring);
    }

    [Fact]
    public void Disabling_scroll_anchoring_keeps_the_offset_when_content_is_inserted_above()
    {
        var anchored = MeasureAnchorShift(disableAnchoring: false);
        var disabled = MeasureAnchorShift(disableAnchoring: true);

        Assert.True(anchored.Scrolled > 80, anchored.ToString());
        Assert.True(disabled.Scrolled > 80, disabled.ToString());
        Assert.False(disabled.AnchoringEnabled, disabled.ToString());
        Assert.True(anchored.AnchoringEnabled, anchored.ToString());

        // Default anchoring keeps the same row on screen, so the offset grows with the inserted block.
        Assert.True(
            anchored.AfterInsert > anchored.Scrolled + 120,
            $"Expected anchoring to follow content inserted above. {anchored}");

        // The settings fix turns anchoring off. The same insert must not rewind the first scroll.
        Assert.True(
            Math.Abs(disabled.AfterInsert - disabled.Scrolled) <= 8,
            $"Expected a disabled anchor to leave the scrolled offset alone. {disabled}");
        Assert.True(disabled.AfterInsert > 40, disabled.ToString());
    }

    private static AnchorShift MeasureAnchorShift(bool disableAnchoring)
    {
        using var session = AwTestApp.Fresh();
        var probe = new ScrollShiftProbe { DisableAnchoring = disableAnchoring };
        using var _ = session.MountNode(probe, new Size(420, 260));
        session.PumpFrames(2);
        var scroll = probe.Scroller;
        Assert.NotNull(scroll);
        Assert.True(scroll!.MaxOffset.Y > 200, $"Probe did not overflow: {scroll.MaxOffset.Y:0.#}");

        // JumpTo suspends anchoring for the layout that applies it. Settle that frame
        // before inserting content, so the next layout is the one that would correct.
        scroll.JumpTo(0, 240);
        session.PumpFrames(3);
        var scrolled = scroll.OffsetY;

        probe.InsertHeader();
        session.PumpFrames(4);
        return new AnchorShift(disableAnchoring, scroll.ScrollAnchoring, scrolled, scroll.OffsetY, scroll.MaxOffset.Y);
    }

    private static void SettleScroll(AwTestSession session, ScrollController scroll)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        while (scroll.IsScrolling && DateTime.UtcNow < deadline)
        {
            session.PumpFrames(1);
            Thread.Sleep(20);
        }
    }

    private readonly record struct AnchorShift(
        bool RequestedDisable,
        bool AnchoringEnabled,
        double Scrolled,
        double AfterInsert,
        double MaxOffset)
    {
        public override string ToString() =>
            $"disable={RequestedDisable} anchoring={AnchoringEnabled} scrolled={Scrolled:0.#} afterInsert={AfterInsert:0.#} max={MaxOffset:0.#}";
    }

    private static T? FindOwner<T>(Element root) where T : Component
    {
        for (var component = root.Owner; component is not null; component = component.ParentComponent)
        {
            if (component is T match)
            {
                return match;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindOwner<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed partial class ScrollShiftProbe : Component
    {
        private readonly Ref<Element> _scroller = new();
        private bool _insertHeader;
        private UIRoot? _root;

        public bool DisableAnchoring { get; set; }

        public ScrollController? Scroller => _scroller.Current?.ScrollController;

        public void InsertHeader()
        {
            _insertHeader = true;
            Invalidate();
        }

        protected override void OnMount()
        {
            _root = Root;
            _root?.LayoutCompleted += OnLayoutCompleted;
        }

        protected override void OnUnmount()
        {
            _root?.LayoutCompleted -= OnLayoutCompleted;
            _root = null;
        }

        private void OnLayoutCompleted(UIRoot _)
        {
            if (!DisableAnchoring || _scroller.Current is not { IsAttached: true } element)
            {
                return;
            }

            element.ScrollController.ScrollAnchoring = false;
        }

        protected override Node Build()
        {
            var scroller = new Div
            {
                Ref = _scroller,
                Style = "display: flex; flex-direction: column; width: 400px; height: 240px; overflow-y: auto; overflow-x: hidden;",
            };
            if (_insertHeader)
            {
                scroller.Children.Add(new Div
                {
                    Key = "inserted-header",
                    Style = "height: 280px; flex-shrink: 0;",
                });
            }

            for (var i = 0; i < 12; i++)
            {
                scroller.Children.Add(new Div
                {
                    Key = $"row-{i}",
                    Style = "height: 80px; flex-shrink: 0;",
                });
            }

            return scroller;
        }
    }

    [Fact]
    public void Wallet_page_renders_octopus_credits_overage_and_usage_tabs()
    {
        using var session = AwTestApp.Fresh();
        var fakeWallet = new FakeBillingWalletService();
        var wallet = new AwWalletPageView
        {
            Settings = session.Settings,
            WalletService = fakeWallet,
        };
        using var handle = session.MountNode(wallet, new Size(980, 760));
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-credits-hero"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-overage-card"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-not-bound-card"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-ledger-card"));

        var billingText = CollectText(handle.Root.RootElement);
        Assert.Contains("Octopus", billingText, StringComparison.Ordinal);
        Assert.DoesNotContain("CoWork", billingText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("499.69 / 500 Credits", billingText, StringComparison.Ordinal);
        Assert.Contains("Free", billingText, StringComparison.Ordinal);
        Assert.Contains("1,000 Credits", billingText, StringComparison.Ordinal);

        wallet.SelectTab("usage");
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-sandbox-quota-card"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-usage-overview"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "wallet-usage-models-card"));

        var usageText = CollectText(handle.Root.RootElement);
        Assert.Contains("claude-haiku-4-5", usageText, StringComparison.Ordinal);
        Assert.Contains("0.31 Credits", usageText, StringComparison.Ordinal);
    }

    [Fact]
    public void Appearance_slot_switches_keep_inset_preset_selected_and_sync_layout_state()
    {
        using var session = AwTestApp.Fresh();
        var layoutState = new LayoutCustomizerState(session.Settings);
        layoutState.ApplyPreset(WorkbenchLayoutPresets.Inset);

        var appearance = new AwAppearancePageView
        {
            ThemeService = session.ThemeService,
            Settings = session.Settings,
            LayoutState = layoutState,
        };
        using var handle = session.MountNode(appearance, new Size(920, 3200));
        session.PumpFrames(4);

        var insetCard = FindByAttribute(handle.Root.RootElement, "data-layout-preset", WorkbenchLayoutPresets.Inset);
        Assert.NotNull(insetCard);
        Assert.Contains("selected", insetCard!.GetAttribute("class"), StringComparison.Ordinal);

        ClickElement(handle.Window, session, FindSlotCheckbox(handle.Root.RootElement, "Activity Bar"));
        Assert.True(session.Settings.Current.Layout.ShowActivityBar);
        Assert.True(layoutState.ShowActivityBar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, session.Settings.Current.Layout.Preset);
        Assert.Equal(SidebarLayoutModes.Inset, session.Settings.Current.Layout.SidebarMode);
        Assert.Equal(WorkbenchLayoutPresets.Inset, layoutState.ActivePreset);
        Assert.True(layoutState.IsInset);
        insetCard = FindByAttribute(handle.Root.RootElement, "data-layout-preset", WorkbenchLayoutPresets.Inset);
        Assert.Contains("selected", insetCard!.GetAttribute("class"), StringComparison.Ordinal);

        ClickElement(handle.Window, session, FindSlotCheckbox(handle.Root.RootElement, "Primary Sidebar"));
        Assert.False(session.Settings.Current.Layout.ShowPrimarySidebar);
        Assert.False(layoutState.ShowPrimarySidebar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, session.Settings.Current.Layout.Preset);
        Assert.Equal(WorkbenchLayoutPresets.Inset, layoutState.ActivePreset);
        Assert.True(layoutState.IsInset);

        ClickElement(handle.Window, session, FindSlotCheckbox(handle.Root.RootElement, "Secondary Sidebar"));
        Assert.True(session.Settings.Current.RightPanel.IsOpen);
        Assert.True(layoutState.ShowSecondarySidebar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, session.Settings.Current.Layout.Preset);

        ClickElement(handle.Window, session, FindSlotCheckbox(handle.Root.RootElement, "Status Bar"));
        Assert.True(session.Settings.Current.Layout.ShowStatusBar);
        Assert.True(layoutState.ShowStatusBar);
        Assert.Equal(WorkbenchLayoutPresets.Inset, session.Settings.Current.Layout.Preset);

        // LayoutCustomizerState direct toggle methods also preserve the active Inset preset.
        layoutState.ToggleActivityBar();
        layoutState.TogglePrimarySidebar();
        layoutState.ToggleSecondarySidebar();
        layoutState.ToggleStatusBar();
        Assert.Equal(WorkbenchLayoutPresets.Inset, layoutState.ActivePreset);
        Assert.Equal(SidebarLayoutModes.Inset, layoutState.SidebarMode);
        Assert.True(layoutState.IsInset);
        Assert.False(layoutState.ShowActivityBar);
        Assert.True(layoutState.ShowPrimarySidebar);
        Assert.False(layoutState.ShowSecondarySidebar);
        Assert.False(layoutState.ShowStatusBar);
    }

    private sealed class FakeBillingWalletService : ICoWorkWalletService
    {
        public event EventHandler? Changed;
        public CoWorkIntegrationStatus? Status => null;
        public bool IsSignedIn => true;
        public string? AccountId => "acc_test";
        public bool IsBound => false;
        public IReadOnlyList<CoWorkTeamInfo> Teams => [];
        public CoWorkRechargeOptionsInfo? CachedRechargeOptions => null;

        public BillingSummaryInfo? BillingSummary { get; } = new(
            "account",
            "acc_test",
            "free",
            "Free",
            false,
            1000,
            499.69m,
            500m,
            0m,
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            0.31m,
            0m,
            true,
            null,
            1.0000m,
            null,
            null);

        public UsageSummaryInfo? UsageSummary { get; } = new(
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            1000,
            new SandboxResourceQuotaInfo(2, 2, 20, 20, 2, 2),
            [new UsageModelRowInfo("claude-haiku-4-5", "chat", 666, 1074, 0, 0, 0, 0, 0, 0, 0.31m, 0m, 1)],
            new UsageOverviewInfo(666, 1074, 0, 0, 0, 0.31m, 0m, 1));

        public IReadOnlyList<CreditBatchInfo> CreditBatches { get; } =
        [
            new CreditBatchInfo(
                "bat_free",
                "free_cycle",
                "free_cycle:acc_test:0",
                "Free Monthly Credits",
                500m,
                499.69m,
                0m,
                499.69m,
                new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
                "active",
                new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)),
        ];

        public IReadOnlyList<BillingTransactionInfo> BillingTransactions { get; } =
        [
            new BillingTransactionInfo("tx_1", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), "credit_grant", "Free Monthly Credits", 500m, "Credits", "free_cycle"),
        ];

        public string? GetBindPageUrl() => "https://octoterm.si/account?view=settings";
        public string? GetPricingPageUrl() => "https://octoterm.si/pricing";
        public Task<CoWorkIntegrationStatus?> RefreshStatusAsync(bool autoSyncProviders = false, CancellationToken cancellationToken = default) => Task.FromResult<CoWorkIntegrationStatus?>(null);
        public Task<BillingSummaryInfo?> RefreshBillingAsync(CancellationToken cancellationToken = default) => Task.FromResult(BillingSummary);
        public Task<(bool Succeeded, string? Error)> SelectTeamAsync(string teamId, CancellationToken cancellationToken = default) => Task.FromResult<(bool, string?)>((false, null));
        public Task<CoWorkRechargeOptionsResult> GetRechargeOptionsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new CoWorkRechargeOptionsResult(false, null, "not_bound"));
        public Task<CoWorkRechargeCheckoutResult> CreateRechargeCheckoutAsync(decimal amount, string? currency = null, CancellationToken cancellationToken = default) => Task.FromResult(new CoWorkRechargeCheckoutResult(false, null, "not_bound"));
        public Task<CoWorkRechargeOrderResult> GetRechargeOrderAsync(string orderNo, CancellationToken cancellationToken = default) => Task.FromResult(new CoWorkRechargeOrderResult(false, null, "not_bound"));
        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void WaitForCondition(AwTestSession session, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        Assert.True(condition(), "Timed out waiting for condition.");
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(50));
        var up = new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Mouse, 1, point,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(60));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        Collect(root);
        return results;

        void Collect(Element node)
        {
            if (string.Equals(node.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            {
                results.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child);
            }
        }
    }

    private static Element? FindByAttribute(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static Element FindSlotCheckbox(Element root, string labelPart)
    {
        Element? matchedRow = null;
        Visit(root);
        Assert.NotNull(matchedRow);
        return matchedRow!.Children.First();

        void Visit(Element element)
        {
            if (string.Equals(element.GetAttribute("class"), "octo-layout-check-row", StringComparison.Ordinal)
                && element.TextContent.Contains(labelPart, StringComparison.Ordinal))
            {
                matchedRow = element;
            }

            foreach (var child in element.Children)
            {
                Visit(child);
            }
        }
    }

    private sealed class FakeAgentsScrollScanner : IAgentScanner
    {
        public FakeAgentsScrollScanner(IEnumerable<string> installedIds)
        {
            Current = new AgentScanResult
            {
                ScannedAt = DateTimeOffset.UtcNow,
                Installations =
                [
                    .. installedIds.Select(static id => new AgentInstallation
                    {
                        AgentId = id,
                        Path = $"/usr/local/bin/{id}",
                        Version = "1.0.0",
                    }),
                ],
            };
        }

        public AgentScanResult Current { get; }

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task<AgentScanResult> ScanForUpgradeAsync(string agentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) =>
            Current.Installations.Find(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeAgentsScrollInstaller : IAgentInstaller
    {
        public string? Target { get; set; }

        public HashSet<string> UpdatableIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool CanElevateInBackground => false;

        public Task<AgentInstallPlan?> PlanAsync(AgentDefinition definition, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentInstallPlan?> PlanAsync(string agentId, IReadOnlyList<AgentInstallHint> hints, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentInstallPlan?> PlanUpgradeAsync(
            AgentDefinition definition, AgentInstallation? installation = null, CancellationToken cancellationToken = default)
        {
            if (Target is null || !UpdatableIds.Contains(definition.Id))
            {
                return Task.FromResult<AgentInstallPlan?>(null);
            }

            var hint = new AgentInstallHint { Kind = "npm", Command = $"npm i -g {definition.Id}@{Target}" };
            return Task.FromResult<AgentInstallPlan?>(new AgentInstallPlan(definition.Id, hint, "npm", "sh", ["-c", hint.Command]));
        }

        public Task<string?> CheckLatestVersionAsync(
            AgentDefinition definition, AgentInstallation? installation = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(UpdatableIds.Contains(definition.Id) ? Target : null);

        public Task<AgentInstallResult> InstallAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentInstallResult(true, ""));

        public Task<AgentInstallResult> InstallElevatedAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentInstallResult(true, ""));

        public AgentCommand BuildTerminalCommand(AgentInstallPlan plan, bool elevated) =>
            new(plan.Shell, plan.ShellArguments, new Dictionary<string, string>());
    }

    private static void ClickElement(AwAUI.Headless.HeadlessWindow window, AwTestSession session, Element element)
    {
        var box = element.GetBoundingClientRect();
        var at = new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
        var move = new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 1, at, PointerButtons.None, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, at, PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, at, PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(30));
        window.SendPointer(in move);
        window.SendPointer(in down);
        window.SendPointer(in up);
        session.PumpFrames(4);
    }

    private static Element? FindByClass(Element root, string className)
    {
        if (root.GetAttribute("class") is { } classes && classes.Split(' ').Contains(className))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByClass(child, className) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new System.Text.StringBuilder();
        AppendText(root, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, System.Text.StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(element.TextContent))
        {
            sb.Append(element.TextContent).Append(' ');
        }

        foreach (var child in element.Children)
        {
            AppendText(child, sb);
        }
    }
}
