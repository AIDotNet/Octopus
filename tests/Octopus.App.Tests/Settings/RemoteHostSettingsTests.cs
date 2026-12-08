using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings;
using Octopus.App.Settings.Remote;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class RemoteHostSettingsTests
{
    [Fact]
    public void Cloud_host_first_boot_defaults_apply_once_and_preserve_user_edits_across_restarts()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-host-boot-").FullName;
        try
        {
            var paths = new TempAppPaths(tempDir);
            using (var settings = new JsonSettingsStore(paths))
            {
                settings.Load();
                settings.Update(s =>
                {
                    s.Agents.DefaultSurface = AgentSurface.Terminal;
                    s.Agents.DefaultPermission = PermissionModes.Default;
                });
                // Remove settings.json before first boot simulation to mirror brand-new container volume.
                if (File.Exists(paths.SettingsFile)) File.Delete(paths.SettingsFile);

                var appliedFirst = Octopus.Host.Program.ApplyFirstBootAgentDefaultsIfNeeded(settings, paths.DataDirectory);
                Assert.True(appliedFirst);
                Assert.Equal(AgentSurface.Gui, settings.Current.Agents.DefaultSurface);
                Assert.Equal(PermissionModes.Full, settings.Current.Agents.DefaultPermission);
                Assert.True(File.Exists(Path.Combine(paths.DataDirectory, Octopus.Host.Program.FirstBootDefaultsMarkerFileName)));

                // User remotely changes defaults to Terminal + AcceptEdits.
                settings.Update(s =>
                {
                    s.Agents.DefaultSurface = AgentSurface.Terminal;
                    s.Agents.DefaultPermission = PermissionModes.AcceptEdits;
                });
                settings.Flush();
            }

            // Simulate container restart with a fresh JsonSettingsStore.
            using (var restarted = new JsonSettingsStore(paths))
            {
                restarted.Load();
                var appliedSecond = Octopus.Host.Program.ApplyFirstBootAgentDefaultsIfNeeded(restarted, paths.DataDirectory);
                Assert.False(appliedSecond);
                Assert.Equal(AgentSurface.Terminal, restarted.Current.Agents.DefaultSurface);
                Assert.Equal(PermissionModes.AcceptEdits, restarted.Current.Agents.DefaultPermission);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Bridge_delivers_pending_host_on_fresh_open_and_live_event_when_already_open()
    {
        var bridge = new RemoteHostSettingsBridge();
        var gateway = new FakeGateway
        {
            Hosts =
            [
                new RemoteHostTargetInfo("host-a", "Host A", IsCloud: false, IsHeadless: false, RemoteHostState.Disconnected, SupportsHostSettings: false, SupportsHostConfigSync: false),
                new RemoteHostTargetInfo("host-b", "Host B", IsCloud: true, IsHeadless: true, RemoteHostState.Disconnected, SupportsHostSettings: false, SupportsHostConfigSync: false, CloudMachineId: "m1", CloudMachineState: "hibernated"),
            ],
        };

        // Publish before VM exists (freshly opened Settings).
        bridge.Publish("host-b");
        using var vm = new RemoteHostSettingsViewModel(gateway, bridge);
        Assert.Equal("host-b", vm.SelectedHostId);
        Assert.Equal(RemoteHostSettingsState.HostOffline, vm.State);
        Assert.True(vm.IsSelectedHostCloud);
        Assert.False(vm.ShowDesktopGuiRows);

        // Publish while VM is already open.
        bridge.Publish("host-a");
        Assert.Equal("host-a", vm.SelectedHostId);
        Assert.True(vm.ShowDesktopGuiRows);
    }

    [Fact]
    public async Task State_machine_transitions_through_no_hosts_offline_connecting_unsupported_loaded_and_error()
    {
        var bridge = new RemoteHostSettingsBridge();
        var gateway = new FakeGateway();
        using var vm = new RemoteHostSettingsViewModel(gateway, bridge);

        Assert.Equal(RemoteHostSettingsState.NoHosts, vm.State);

        // Cloud hibernated -> HostOffline
        gateway.Hosts =
        [
            new RemoteHostTargetInfo("cloud-1", "My Cloud", IsCloud: true, IsHeadless: true, RemoteHostState.Disconnected, SupportsHostSettings: false, SupportsHostConfigSync: false, CloudMachineId: "m-1", CloudMachineState: "hibernated"),
        ];
        gateway.NotifyChanged();
        Assert.Equal(RemoteHostSettingsState.HostOffline, vm.State);

        // Cloud waking -> HostConnecting with formatted stage
        gateway.Hosts =
        [
            new RemoteHostTargetInfo("cloud-1", "My Cloud", IsCloud: true, IsHeadless: true, RemoteHostState.Connecting, SupportsHostSettings: false, SupportsHostConfigSync: false, CloudMachineId: "m-1", CloudMachineState: "starting", CloudWakeStage: "starting_container"),
        ];
        gateway.NotifyChanged();
        Assert.Equal(RemoteHostSettingsState.HostConnecting, vm.State);
        Assert.False(string.IsNullOrWhiteSpace(vm.ConnectingBody));

        // Connected without host.settings -> UnsupportedHost
        gateway.Hosts =
        [
            new RemoteHostTargetInfo("cloud-1", "My Cloud", IsCloud: true, IsHeadless: true, RemoteHostState.Connected, SupportsHostSettings: false, SupportsHostConfigSync: false),
        ];
        gateway.NotifyChanged();
        Assert.Equal(RemoteHostSettingsState.UnsupportedHost, vm.State);

        // Connected with host.settings -> Loaded (hides desktop GUI rows on cloud)
        gateway.Hosts =
        [
            new RemoteHostTargetInfo("cloud-1", "My Cloud", IsCloud: true, IsHeadless: true, RemoteHostState.Connected, SupportsHostSettings: true, SupportsHostConfigSync: true),
        ];
        gateway.NotifyChanged();
        await vm.PendingLoad;
        Assert.Equal(RemoteHostSettingsState.Loaded, vm.State);
        Assert.False(vm.ShowDesktopGuiRows);
        Assert.True(vm.SupportsConfigSync);
        Assert.Equal("claude", vm.DefaultAgentId);

        // Refresh failure -> Error
        gateway.FailNextGet = new IOException("connection dropped");
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(RemoteHostSettingsState.Error, vm.State);
        Assert.Contains("connection dropped", vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Optimistic_update_rolls_back_to_last_snapshot_on_IOException_and_serializes_concurrent_updates()
    {
        var bridge = new RemoteHostSettingsBridge();
        var gateway = new FakeGateway
        {
            Hosts =
            [
                new RemoteHostTargetInfo("desk-1", "Mac Studio", IsCloud: false, IsHeadless: false, RemoteHostState.Connected, SupportsHostSettings: true, SupportsHostConfigSync: true),
            ],
        };
        using var vm = new RemoteHostSettingsViewModel(gateway, bridge);
        await vm.PendingLoad;
        Assert.Equal(RemoteHostSettingsState.Loaded, vm.State);
        Assert.True(vm.ShowDesktopGuiRows);
        Assert.False(vm.UseSystemProxy);

        // Fail update -> rolls back UseSystemProxy to false
        gateway.FailNextUpdate = new IOException("network timeout");
        vm.UseSystemProxy = true;
        await vm.PendingUpdate;
        Assert.False(vm.UseSystemProxy);
        Assert.True(vm.HasUpdateError);
        Assert.Contains("network timeout", vm.UpdateErrorMessage, StringComparison.Ordinal);

        // Serialized concurrent updates: verify max concurrent in-flight update == 1
        gateway.UpdateDelayMs = 25;
        var t1 = vm.ApplyUpdateAsync(new UpdateHostSettingsMessage { UseSystemProxy = true });
        var t2 = vm.ApplyUpdateAsync(new UpdateHostSettingsMessage { CollabEnabled = true });
        await Task.WhenAll(t1, t2);
        Assert.Equal(1, gateway.MaxConcurrentUpdates);
        Assert.True(vm.UseSystemProxy);
        Assert.True(vm.CollabEnabled);
    }

    [Fact]
    public async Task Cleanup_requires_danger_confirmation_and_gracefully_handles_MethodNotFound_for_CLI_daemons()
    {
        var bridge = new RemoteHostSettingsBridge();
        var dialogs = new FakeDialogService { ConfirmResult = false };
        var gateway = new FakeGateway
        {
            Hosts =
            [
                new RemoteHostTargetInfo("cli-1", "Ubuntu CLI", IsCloud: false, IsHeadless: true, RemoteHostState.Connected, SupportsHostSettings: true, SupportsHostConfigSync: true),
            ],
        };
        gateway.Snapshot.CleanupCandidateCount = 3;

        using var vm = new RemoteHostSettingsViewModel(gateway, bridge, dialogs: dialogs);
        await vm.PendingLoad;

        // Declined confirmation -> RPC not invoked
        await vm.RunCleanupNowCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.ConfirmCalls);
        Assert.True(dialogs.LastConfirmIsDanger);
        Assert.Equal(0, gateway.CleanupCalls);

        // Confirmed -> CLI daemon throws MethodNotFound -> marks IsCleanupSupported = false gracefully (no error banner)
        dialogs.ConfirmResult = true;
        gateway.CleanupException = new RemoteException(RemoteProtocol.MethodNotFound, "Not supported on CLI");
        await vm.RunCleanupNowCommand.ExecuteAsync(null);
        Assert.Equal(1, gateway.CleanupCalls);
        Assert.False(vm.IsCleanupSupported);
        Assert.False(vm.HasUpdateError);
        Assert.Equal(RemoteHostSettingsState.Loaded, vm.State);
    }

    [Fact]
    public async Task Config_push_flow_defaults_to_portable_sections_previews_and_applies_with_reauth_checklist()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-push-vm-").FullName;
        try
        {
            var paths = new TempAppPaths(tempDir);
            using var settingsStore = new JsonSettingsStore(paths);
            settingsStore.Load();
            var backupService = new ConfigBackupService(paths, new JsonProjectStore(paths), settingsStore, new JsonProviderStore(paths));

            var bridge = new RemoteHostSettingsBridge();
            var gateway = new FakeGateway
            {
                Hosts =
                [
                    new RemoteHostTargetInfo("cloud-1", "My Cloud", IsCloud: true, IsHeadless: true, RemoteHostState.Connected, SupportsHostSettings: true, SupportsHostConfigSync: true),
                ],
            };
            using var vm = new RemoteHostSettingsViewModel(gateway, bridge, configBackup: backupService);
            await vm.PendingLoad;

            vm.OpenConfigPushCommand.Execute(null);
            Assert.True(vm.IsConfigPushOpen);
            Assert.Equal(RemoteConfigPushStep.Select, vm.ConfigPushStep);

            // Default-checked portable sections
            Assert.True(vm.PushSettings);
            Assert.True(vm.PushProviders);
            Assert.True(vm.PushAgentDefinitions);
            Assert.True(vm.PushPlugins);
            // Default-unchecked machine-specific sections
            Assert.False(vm.PushProjects);
            Assert.False(vm.PushAccounts);
            Assert.False(vm.PushSandboxes);
            Assert.False(vm.PushBots);

            await vm.PreviewConfigPushCommand.ExecuteAsync(null);
            Assert.Equal(RemoteConfigPushStep.Preview, vm.ConfigPushStep);
            Assert.Single(vm.ConfigPushReauthItems);

            await vm.ApplyConfigPushCommand.ExecuteAsync(null);
            Assert.Equal(RemoteConfigPushStep.Done, vm.ConfigPushStep);
            Assert.NotNull(gateway.LastApplyRequest);
            Assert.True(gateway.LastApplyRequest!.PreserveHostIdentity);
            Assert.True(gateway.LastApplyRequest.Sections!.Settings);
            Assert.False(gateway.LastApplyRequest.Sections.Projects);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Settings_registers_remote_host_settings_under_General_and_in_search_catalog()
    {
        using var settings = new SettingsViewModel(AppHost.Services);
        Assert.Contains(settings.General, s => s.Key == "remote-host-settings");
        Assert.Contains(SettingsSearchCatalog.Entries, e => e.SectionKey == "remote-host-settings" && e.IsSectionOverview);

        settings.Show("remote-host-settings");
        Assert.Equal("remote-host-settings", settings.Selected.Key);
        Assert.IsType<RemoteHostSettingsViewModel>(settings.Page);
    }

    [AvaloniaFact]
    public async Task RemoteHostSettingsPageView_renders_loaded_cloud_host_and_config_push_panel_without_errors()
    {
        var bridge = new RemoteHostSettingsBridge();
        var gateway = new FakeGateway
        {
            Hosts =
            [
                new RemoteHostTargetInfo("cloud-1", "My Cloud", IsCloud: true, IsHeadless: true, RemoteHostState.Connected, SupportsHostSettings: true, SupportsHostConfigSync: true),
            ],
        };
        gateway.Snapshot.Providers.Add(new HostProviderSummaryMessage
        {
            Id = "prov-1",
            Name = "Anthropic",
            Protocol = "Anthropic",
            BaseUrl = "https://api.anthropic.com",
            Enabled = true,
            HasSecret = true,
            ModelCount = 3,
            AllowRemoteTunnel = true,
        });
        gateway.Snapshot.Plugins.Add(new HostPluginSummaryMessage
        {
            Id = "plug-1",
            Name = "Usage Monitor",
            Version = "1.0.0",
            Source = "builtin",
            Enabled = true,
            State = "running",
        });

        using var vm = new RemoteHostSettingsViewModel(gateway, bridge);
        await vm.PendingLoad;
        var view = new RemoteHostSettingsPageView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 800, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(RemoteHostSettingsState.Loaded, vm.State);
            Assert.NotNull(view.FindControl<Control>("HostSwitcherSelect"));
            Assert.NotNull(view.FindControl<Control>("RefreshHostSettingsButton"));
            Assert.NotNull(view.FindControl<Control>("PushConfigButton"));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    }

    private sealed class FakeGateway : IRemoteHostSettingsGateway
    {
        private int _inFlightUpdates;
        public int MaxConcurrentUpdates { get; private set; }
        public int UpdateDelayMs { get; set; }
        public int CleanupCalls { get; private set; }
        public Exception? FailNextGet { get; set; }
        public Exception? FailNextUpdate { get; set; }
        public Exception? CleanupException { get; set; }
        public ConfigApplyRequestMessage? LastApplyRequest { get; private set; }
        public List<RemoteHostTargetInfo> Hosts { get; set; } = [];
        public HostSettingsSnapshotMessage Snapshot { get; } = new()
        {
            DefaultAgentId = "claude",
            DefaultSurface = "gui",
            DefaultPermission = PermissionModes.Default,
            Shell = "/bin/bash",
            ScrollbackLines = 10000,
            UpdateChannel = "stable",
            Agents = [new HostAgentSettingMessage { Id = "claude", Name = "Claude Code", Installed = true, Version = "2.0.0", Enabled = true, SupportsAcp = true }],
        };

        public event Action? Changed;

        public void NotifyChanged() => Changed?.Invoke();

        public IReadOnlyList<RemoteHostTargetInfo> ListHosts() => Hosts;

        public Task ConnectHostAsync(RemoteHostTargetInfo host, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RefreshAgentsAsync(string hostId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(string hostId, CancellationToken cancellationToken = default)
        {
            if (FailNextGet is { } ex)
            {
                FailNextGet = null;
                return Task.FromException<HostSettingsSnapshotMessage>(ex);
            }
            return Task.FromResult(CloneSnapshot());
        }

        public async Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(string hostId, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default)
        {
            var concurrent = Interlocked.Increment(ref _inFlightUpdates);
            if (concurrent > MaxConcurrentUpdates) MaxConcurrentUpdates = concurrent;
            try
            {
                if (UpdateDelayMs > 0) await Task.Delay(UpdateDelayMs, cancellationToken);
                if (FailNextUpdate is { } ex)
                {
                    FailNextUpdate = null;
                    throw ex;
                }
                if (update.UseSystemProxy is { } proxy) Snapshot.UseSystemProxy = proxy;
                if (update.CollabEnabled is { } collab) Snapshot.CollabEnabled = collab;
                if (update.DefaultAgentId is { } agent) Snapshot.DefaultAgentId = string.IsNullOrWhiteSpace(agent) ? null : agent;
                return CloneSnapshot();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightUpdates);
            }
        }

        public Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(string hostId, CancellationToken cancellationToken = default)
        {
            CleanupCalls++;
            if (CleanupException is { } ex) return Task.FromException<CleanupRunResultMessage>(ex);
            return Task.FromResult(new CleanupRunResultMessage { RemovedCount = 1, SkippedCount = 0, Summary = "Removed 1" });
        }

        public Task<ConfigUploadFinishedMessage> UploadConfigSnapshotAsync(string hostId, string archivePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            progress?.Report(1.0);
            return Task.FromResult(new ConfigUploadFinishedMessage { UploadId = "upload-1", Size = new FileInfo(archivePath).Length });
        }

        public Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string hostId, string uploadId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConfigPreviewResponseMessage
            {
                IsValid = true,
                ChecksumValid = true,
                Counts = new ConfigSectionCountsMessage { Providers = 1 },
                ReauthorizationItems =
                [
                    new ConfigReauthItemMessage { Category = "Provider", Id = "p1", DisplayName = "OpenAI", Reason = "API key excluded." },
                ],
            });

        public Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(string hostId, ConfigApplyRequestMessage request, CancellationToken cancellationToken = default)
        {
            LastApplyRequest = request;
            return Task.FromResult(new ConfigApplyResponseMessage
            {
                Success = true,
                Mode = request.Mode,
                RestoredCounts = new ConfigSectionCountsMessage { Providers = 1 },
                ReauthorizationItems =
                [
                    new ConfigReauthItemMessage { Category = "Provider", Id = "p1", DisplayName = "OpenAI", Reason = "API key excluded." },
                ],
            });
        }

        private HostSettingsSnapshotMessage CloneSnapshot() => new()
        {
            Theme = Snapshot.Theme,
            Density = Snapshot.Density,
            LaunchAtLogin = Snapshot.LaunchAtLogin,
            CloseToTray = Snapshot.CloseToTray,
            TerminalFontSize = Snapshot.TerminalFontSize,
            ScrollbackLines = Snapshot.ScrollbackLines,
            Shell = Snapshot.Shell,
            UpdateChannel = Snapshot.UpdateChannel,
            RestoreItemsOnStartup = Snapshot.RestoreItemsOnStartup,
            ResumeAgentsOnRestart = Snapshot.ResumeAgentsOnRestart,
            ConfirmMultilinePaste = Snapshot.ConfirmMultilinePaste,
            DefaultAgentId = Snapshot.DefaultAgentId,
            DefaultSurface = Snapshot.DefaultSurface,
            DefaultPermission = Snapshot.DefaultPermission,
            UseSystemProxy = Snapshot.UseSystemProxy,
            CollabEnabled = Snapshot.CollabEnabled,
            AllowRemoteHosts = Snapshot.AllowRemoteHosts,
            CleanupDeleteMerged = Snapshot.CleanupDeleteMerged,
            CleanupDeleteUnchanged = Snapshot.CleanupDeleteUnchanged,
            CleanupDeleteInactive = Snapshot.CleanupDeleteInactive,
            CleanupInactiveDays = Snapshot.CleanupInactiveDays,
            CleanupCandidateCount = Snapshot.CleanupCandidateCount,
            CleanupLastSummary = Snapshot.CleanupLastSummary,
            Agents = [.. Snapshot.Agents],
            Providers = [.. Snapshot.Providers],
            Plugins = [.. Snapshot.Plugins],
        };
    }

    private sealed class FakeDialogService : IDialogService
    {
        public bool ConfirmResult { get; set; }
        public int ConfirmCalls { get; private set; }
        public bool LastConfirmIsDanger { get; private set; }

        public Task<bool> ConfirmAsync(string title, string description, string confirmText, bool isDanger = false)
        {
            ConfirmCalls++;
            LastConfirmIsDanger = isDanger;
            return Task.FromResult(ConfirmResult);
        }

        public Task<NewProjectChoice?> AskNewProjectAsync(NewProjectChoice? initial = null) => Task.FromResult<NewProjectChoice?>(null);
        public Task<Octopus.Ssh.SshHostDraft?> AskNewSshHostAsync() => Task.FromResult<Octopus.Ssh.SshHostDraft?>(null);
        public Task<Octopus.Ssh.SshHostDraft?> AskEditSshHostAsync(Octopus.Ssh.SshHost host) => Task.FromResult<Octopus.Ssh.SshHostDraft?>(null);
        public Task<Core.Projects.TunnelSpec?> AskTunnelAsync(Core.Projects.TunnelSpec? initial, string host) => Task.FromResult<Core.Projects.TunnelSpec?>(null);
        public Task<string?> AskNameAsync(string title, string label, string? initial, string confirmText) => Task.FromResult<string?>(null);
        public Task<string?> AskAccessPasswordAsync(string deviceName, string? errorText = null) => Task.FromResult<string?>(null);
        public Task<ProjectAppearanceChoice?> AskProjectAppearanceAsync(Core.Projects.Project project) => Task.FromResult<ProjectAppearanceChoice?>(null);
        public Task<ProjectAppearanceChoice?> AskDeviceAppearanceAsync(string deviceKey, string deviceName, string subtitle, Core.Projects.DeviceAppearance? current, string defaultColor, string? defaultIcon) => Task.FromResult<ProjectAppearanceChoice?>(null);
        public Task<AgentDefinition?> AskAgentDefinitionAsync(Octopus.App.Settings.Agents.AgentEditorModel model) => Task.FromResult<AgentDefinition?>(null);
        public Task<bool> RunAccountLoginAsync(string title, string description, Core.Terminals.LaunchSpec spec, bool autoCloseOnSuccess = true) => Task.FromResult(false);
        public Task<Octopus.App.Services.Workspaces.CreateWorkspaceRequest?> AskCreateWorkspaceAsync(Core.Projects.Project project, string repositoryRoot, IReadOnlyList<Git.GitBranch> branches, IReadOnlyList<Git.GitWorktree> worktrees, Octopus.App.Services.Workspaces.IGitHubTaskProvider taskProvider, Func<string, string> computePath, string homeDirectory, string? defaultAgentName, Octopus.App.Services.Workspaces.CreateWorkspaceRequest? initial = null, string? initialError = null) => Task.FromResult<Octopus.App.Services.Workspaces.CreateWorkspaceRequest?>(null);
        public Task<Octopus.App.Services.Workspaces.WorkspaceCleanupRunSummary?> ShowInspectWorkspacesAsync(Octopus.App.Services.Workspaces.IWorkspaceCleanupService cleanup, IProjectService projects, IFileOpener? fileOpener = null) => Task.FromResult<Octopus.App.Services.Workspaces.WorkspaceCleanupRunSummary?>(null);
        public Task<Octopus.App.Bots.NewBotRequest?> AskNewBotAsync(string? initialTemplateId = null, string? initialHostKey = null) => Task.FromResult<Octopus.App.Bots.NewBotRequest?>(null);
        public Task ShowConnectorCatalogAsync(Core.Bots.BotDefinition bot, Octopus.App.Bots.IBotService bots) => Task.CompletedTask;
        public Task<Octopus.App.Bots.BotAvatarChoice?> AskBotAvatarAsync(Core.Bots.BotDefinition bot) => Task.FromResult<Octopus.App.Bots.BotAvatarChoice?>(null);
        public Task ShowBotShareAsync(Core.Bots.BotDefinition bot, Octopus.App.Bots.IBotService bots) => Task.CompletedTask;
        public Task<bool> ConfirmBotImportAsync(Core.Bots.BotSharePayload payload) => Task.FromResult(false);
    }
}
