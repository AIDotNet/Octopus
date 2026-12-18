using System.Diagnostics;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AwAUI.AgentGui;
using Octopus.App.AwAUI.AgentGui.Live;
using Octopus.App.AwAUI.Appearance;
using Octopus.App.AwAUI.Appearance.Overlays;
using Octopus.App.AwAUI.Bots.Live;
using Octopus.App.AwAUI.Composition;
using Octopus.App.AwAUI.Explorer;
using Octopus.App.AwAUI.Files;
using Octopus.App.AwAUI.Files.Live;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Plugins;
using Octopus.App.AwAUI.Plugins.Live;
using Octopus.App.AwAUI.Preview;
using Octopus.App.AwAUI.Remote;
using Octopus.App.AwAUI.Runtime;
using Octopus.App.AwAUI.Terminals;
using Octopus.App.AwAUI.Workspace;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Security;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;
using Xunit;

namespace Octopus.App.AwAUI.Tests;

public sealed class LiveRuntimeIntegrationTests
{
    [Fact]
    public async Task LiveRuntime_persists_projects_scans_real_git_and_files_and_opens_code_diff_and_preview_tabs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "demo-repo");

        try
        {
            env.ConfigureHost();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            // 1. Add project -> persists to isolated projects.json (never ~/.octopus) and refreshes Sidebar
            var project = await runtime.AddProjectAsync(projectDir, "Demo Repo", activate: true, ct);
            Assert.Equal("Demo Repo", project.Name);
            Assert.Single(runtime.SidebarState.Projects);
            Assert.Equal(project.Id, runtime.SidebarState.CurrentProject?.Id);
            Assert.True(File.Exists(Path.Combine(env.Paths.DataDirectory, "projects.json")));

            // 2. Explorer scans real local files and real Git repository status
            Assert.Contains(runtime.ExplorerState.RootFiles, static n => n.Name == "Program.cs");
            Assert.Contains(runtime.ExplorerState.RootFiles, static n => n.Name == "README.md");
            Assert.Contains(runtime.ExplorerState.RootFiles, static n => n.Name == "index.html");
            Assert.True(runtime.ExplorerState.HasGitRepositories);

            var repo = Assert.Single(runtime.ExplorerState.GitRepositories);
            Assert.False(string.IsNullOrWhiteSpace(repo.Branch));
            Assert.Contains(repo.UnstagedChanges, static c => c.Path == "Program.cs");
            Assert.Contains(repo.UnstagedChanges, static c => c.Path == "notes.txt");
            Assert.NotEmpty(repo.RecentCommits);

            // 3. Real content search via IFileSearchService
            await runtime.SearchInProjectAsync("HelloAwAUI", ct);
            Assert.Contains(runtime.ExplorerState.SearchResults, static g => g.RelativePath == "Program.cs");

            // 4. Open real local code file tab -> reads real disk content and saves edits back to disk
            var programPath = Path.Combine(projectDir, "Program.cs");
            var filePane = runtime.OpenFileTab(programPath);
            Assert.NotNull(filePane);
            var fileView = Assert.IsType<AwFileTabView>(filePane!.Content);
            Assert.Contains("HelloAwAUI", fileView.State.Text, StringComparison.Ordinal);
            Assert.False(fileView.State.HasUnsavedChanges);

            fileView.State.ApplyEditorText(fileView.State.Text + "\n// Saved from AwAUI\n");
            Assert.True(fileView.State.HasUnsavedChanges);
            Assert.True(await fileView.State.SaveAsync(ct));
            Assert.False(fileView.State.HasUnsavedChanges);
            Assert.Contains("Saved from AwAUI", await File.ReadAllTextAsync(programPath, ct), StringComparison.Ordinal);

            // 5. Open real Git diff tab
            var programChange = repo.UnstagedChanges.First(static c => c.Path == "Program.cs");
            var diffPane = await runtime.OpenGitDiffTabAsync(repo.RootPath, programChange, ct);
            Assert.NotNull(diffPane);
            var diffView = Assert.IsType<AwDiffTabView>(diffPane!.Content);
            Assert.Contains("InitialVersion", diffView.State.OriginalText, StringComparison.Ordinal);
            Assert.Contains("HelloAwAUI", diffView.State.ModifiedText, StringComparison.Ordinal);

            // 6. Open real HTML preview tab -> AutoFreezeOnOverlay unconditionally true
            var htmlPath = Path.Combine(projectDir, "index.html");
            var previewPane = runtime.OpenWebPreviewTab(localFilePath: htmlPath);
            Assert.NotNull(previewPane);
            var previewView = Assert.IsType<AwWebPreviewTabView>(previewPane!.Content);
            Assert.True(previewView.IsAutoFreezeOnOverlayEnabled);
            Assert.True(previewView.State.IsLocalHtmlFile);
            Assert.Equal("index.html", previewView.State.LocalFileName);

            // 7. Create a real Git branch worktree and verify sidebar updates
            var worktree = await runtime.CreateWorktreeAsync(
                project.Id,
                "feat/live-wiring",
                baseBranch: repo.Branch,
                cancellationToken: ct);
            Assert.NotNull(worktree);
            Assert.True(Directory.Exists(worktree!.Path));
            Assert.Contains(
                runtime.SidebarState.GetWorkspaces(project.Id),
                ws => string.Equals(ws.DisplayName, "feat/live-wiring", StringComparison.Ordinal));
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_wires_agent_catalog_custom_agents_terminal_minpty_and_warm_agent_docking()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "agent-project");

        try
        {
            env.ConfigureHost();
            var catalog = AwAppHost.Get<IAgentCatalog>();
            Assert.True(catalog.Definitions.Count >= 62, $"Expected >= 62 built-in agents, got {catalog.Definitions.Count}.");

            var connectionFactory = AwAppHost.Get<ITerminalConnectionFactory>();
            Assert.IsType<MiniPtyConnectionFactory>(connectionFactory);

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Agent Project", activate: true, ct);

            // 1. Open first AgentGui tab -> wired with real 62-agent catalog + project custom agent (.github/agents/reviewer.agent.md)
            var agentPane1 = runtime.OpenAgentTab("claude");
            Assert.NotNull(agentPane1);
            var agentView1 = Assert.IsType<AwAgentGuiTabView>(agentPane1!.Content);
            Assert.True(agentView1.State.Composer.EnginePicker.Engines.Count >= 62);
            Assert.Contains(
                agentView1.State.Composer.CustomAgentChoices,
                static c => string.Equals(c.Id, "reviewer", StringComparison.OrdinalIgnoreCase));

            // 2. Open second AgentGui tab and a Terminal tab (MiniPty + ITerminalLaunchPlanner)
            var agentPane2 = runtime.OpenAgentTab("codex");
            Assert.NotNull(agentPane2);
            var termPane = runtime.OpenTerminalTab();
            Assert.NotNull(termPane);
            var termView = Assert.IsType<AwTerminalTabView>(termPane!.Content);
            Assert.NotNull(termView.State.LaunchSpec);
            Assert.Same(connectionFactory, termView.State.ConnectionFactory);

            // 3. Switch back to first AgentGui tab -> AwWarmAgentDocking preserves the exact Node instance
            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            Assert.True(dock.ActivateTab(agentPane1.Id));
            Assert.Same(agentView1, agentPane1.Content);
            Assert.True(runtime.WarmDocking.Contains(agentPane1.Id));
            Assert.True(runtime.WarmDocking.Contains(agentPane2!.Id));
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_persists_theme_accent_density_language_and_projects_across_host_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "persisted-project");

        try
        {
            // Boot #1: mutate theme, accent, density, language, and add a project, then flush & reset host
            env.ConfigureHost();
            var runtime1 = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime1.InitializeAsync(ct);
            await runtime1.AddProjectAsync(projectDir, "Persisted Project", activate: true, ct);

            runtime1.SetTheme("dark");
            runtime1.SetAccent(ArcAccentPreset.Blue);
            runtime1.SetDensity("comfortable");
            runtime1.SetLanguage("en-US");

            Assert.True(runtime1.ThemeService.IsDark);
            Assert.Equal("comfortable", runtime1.ThemeService.Density);
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);

            await AwAppHost.FlushStoresAsync();
            Assert.True(File.Exists(Path.Combine(env.Paths.DataDirectory, "settings.json")));
            Assert.True(File.Exists(Path.Combine(env.Paths.DataDirectory, "projects.json")));

            runtime1.Dispose();
            AwAppHost.Reset();

            // Reset process globals so recovery must come strictly from persisted disk files
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);

            // Boot #2: fresh host pointing to the exact same isolated DataDirectory
            env.ConfigureHost();
            var runtime2 = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime2.InitializeAsync(ct);

            var restoredSettings = AwAppHost.Get<ISettingsStore>().Current.Appearance;
            Assert.Equal("dark", restoredSettings.Theme);
            Assert.Equal("comfortable", restoredSettings.Density);
            Assert.Equal("en-US", restoredSettings.Language);
            Assert.False(string.IsNullOrWhiteSpace(restoredSettings.Accent));

            Assert.True(runtime2.ThemeService.IsDark);
            Assert.Equal("comfortable", runtime2.ThemeService.Density);
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);
            Assert.Equal("blue", ArcThemeManager.Tokens.AccentPreset, StringComparer.OrdinalIgnoreCase);

            var restoredProject = Assert.Single(runtime2.ProjectService.Projects);
            Assert.Equal("Persisted Project", restoredProject.Name);
            Assert.Single(runtime2.SidebarState.Projects);
            Assert.Equal(restoredProject.Id, runtime2.SidebarState.CurrentProject?.Id);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public void LiveApplication_mounts_full_shell_with_explorer_settings_bots_account_launcher_onboarding_and_updates()
    {
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "desktop-live");
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);
        var textEngine = new DefaultTextEngine(fonts);

        try
        {
            env.ConfigureHost(platform);
            var application = OctopusAwApplication.CreateLive(
                platform: platform,
                shutdownMode: ShutdownMode.OnExplicitShutdown);

            Exception? captured = null;
            var verified = false;

            using var builder = AwAppBuilder.Create()
                .UsePlatform(platform)
                .UseRenderer(renderer)
                .UseTextEngine(textEngine)
                .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
                .ConfigureHost(host =>
                {
                    host.Root.UseArcFonts();
                    application.ThemeService?.Attach(host.Root);

                    platform.Dispatcher.Post(() =>
                    {
                        try
                        {
                            PumpFrames(platform, 2);
                            var runtime = Assert.IsType<AwWorkbenchRuntime>(application.Runtime);
                            runtime.AddProjectAsync(projectDir, "Desktop Live", activate: true).GetAwaiter().GetResult();

                            // Open secondary sidebar (Explorer)
                            runtime.LayoutState.ToggleSecondarySidebar();
                            PumpFrames(platform, 2);
                            var root = host.Root.RootElement;
                            Assert.NotNull(FindByAttr(root, "data-slot", "octopus-shell"));
                            Assert.NotNull(FindByAttr(root, "data-slot", "explorer-panel-view"));

                            // Open Settings Center (Appearance)
                            runtime.OpenSettings("appearance");
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "settings-view"));
                            Assert.NotNull(FindByAttr(root, "data-slot", "settings-appearance-page"));
                            runtime.CloseSettings();

                            // Enter Bots mode
                            runtime.SidebarState.EnterBotMode();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "bots-workspace-view"));
                            runtime.SidebarState.SelectProject(runtime.CurrentProject!.Id);

                            // Open Quick Launcher, Account QR Pairing, Onboarding, Update Card
                            runtime.OpenLauncher();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "launcher-menu-view"));
                            runtime.CloseLauncher();

                            runtime.OpenQrPairing();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "account-qr-pairing-view"));
                            runtime.CloseQrPairing();

                            runtime.OpenOnboarding();
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "onboarding-view"));
                            runtime.CloseOnboarding();

                            runtime.ShowUpdateCard("2.2.0", "available", "## Live Release Notes");
                            PumpFrames(platform, 2);
                            Assert.NotNull(FindByAttr(root, "data-slot", "update-card-view"));
                            runtime.DismissUpdateCard();

                            verified = true;
                        }
                        catch (Exception ex)
                        {
                            captured = ex;
                        }
                        finally
                        {
                            application.Lifetime?.Shutdown(0);
                        }
                    });
                });

            var exitCode = builder.RunApplication(application);
            if (captured is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
            }

            Assert.Equal(0, exitCode);
            Assert.True(verified);
            Assert.False(AwAppHost.IsInitialized);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task LiveRuntime_switches_and_removes_projects_and_registers_real_debounced_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDirA = CreateSampleGitProject(env.Root, "proj-alpha");
        var projectDirB = CreateSampleGitProject(env.Root, "proj-beta");

        try
        {
            env.ConfigureHost();

            // Verify real debounced JSON stores and platform isolation are registered in AwAppHost
            Assert.IsType<JsonPluginStateStore>(AwAppHost.Get<IPluginStateStore>());
            Assert.IsType<JsonAccountStore>(AwAppHost.Get<IAccountStore>());
            Assert.IsType<JsonProviderStore>(AwAppHost.Get<IProviderStore>());
            Assert.IsType<JsonSandboxStore>(AwAppHost.Get<ISandboxStore>());
            Assert.IsType<NoAutoStartService>(AwAppHost.Get<IAutoStartService>());

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projA = await runtime.AddProjectAsync(projectDirA, "Alpha", activate: true, ct);
            var projB = await runtime.AddProjectAsync(projectDirB, "Beta", activate: true, ct);
            Assert.Equal(2, runtime.SidebarState.Projects.Count);
            Assert.Equal(projB.Id, runtime.SidebarState.CurrentProject?.Id);

            await runtime.SelectProjectAsync(projA.Id, ct);
            Assert.Equal(projA.Id, runtime.SidebarState.CurrentProject?.Id);
            Assert.Equal(Path.GetFullPath(projectDirA), runtime.ExplorerState.ProjectPath);

            await runtime.RemoveProjectAsync(projA.Id, ct);
            Assert.Single(runtime.SidebarState.Projects);
            Assert.Equal(projB.Id, runtime.SidebarState.CurrentProject?.Id);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Wave4_live_bridges_resolve_from_AwAppHost_and_wire_into_AwWorkbenchRuntime_with_project_mode_default()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();

        try
        {
            env.ConfigureHost();

            // Resolve every Wave 4 live bridge from AwAppHost DI container
            var pluginHost = AwAppHost.Get<AwPluginRuntimeHost>();
            var botBridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var remoteHost = AwAppHost.Get<AwRemoteHostBridge>();
            var devicePairing = AwAppHost.Get<AwDevicePairingBridge>();
            var lspHost = AwAppHost.Get<AwLspHostBridge>();
            var fileWatchBridge = AwAppHost.Get<AwRemoteFileWatchBridge>();
            var collabBridge = AwAppHost.Get<AwCollabBridge>();
            var transportFactory = AwAppHost.Get<IAwAgentTransportFactory>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();

            Assert.IsType<JauntPluginRuntimeFactory>(pluginHost.RuntimeFactory);
            Assert.IsType<AwAcpAgentTransportFactory>(transportFactory);

            Assert.Same(pluginHost, runtime.PluginHost);
            Assert.Same(botBridge, runtime.BotBridge);
            Assert.Same(remoteHost, runtime.RemoteHost);
            Assert.Same(devicePairing, runtime.DevicePairing);
            Assert.Same(lspHost, runtime.LspHost);
            Assert.Same(fileWatchBridge, runtime.FileWatchBridge);
            Assert.Same(collabBridge, runtime.CollabBridge);

            // Even if Bot mode was toggled on prior to startup on an empty workspace, InitializeAsync enforces Project mode
            botBridge.SetBotMode(true);
            Assert.True(runtime.SidebarState.IsBotMode);

            await runtime.InitializeAsync(ct);

            Assert.False(runtime.SidebarState.IsBotMode);
            Assert.Empty(runtime.Bots);
            Assert.Equal(0, runtime.SidebarState.BotCount);
            Assert.False(string.IsNullOrWhiteSpace(remoteHost.LocalDeviceId));

            // Real IBotStore mutations flow through BotBridge into runtime.Bots and SidebarState.BotCount
            var created = botBridge.CreateBot(new NewBotRequest(
                Name: "Release Watcher",
                AgentId: "claude",
                Color: "#D97757",
                TemplateId: null,
                Soul: "Monitor CI builds"));
            Assert.Single(runtime.Bots);
            Assert.Equal(1, runtime.SidebarState.BotCount);
            Assert.Equal(created.Id, runtime.Bots[0].Id);

            Assert.True(botBridge.DeleteBot(created.Id));
            Assert.Empty(runtime.Bots);
            Assert.Equal(0, runtime.SidebarState.BotCount);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Wave4_agent_tab_uses_real_AwAcpSessionController_streams_turns_tracks_lifecycle_and_degrades_gracefully()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "acp-wired-project");

        try
        {
            var fakeFactory = new FakeStreamingTransportFactory();
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(fakeFactory));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "ACP Wired", activate: true, ct);

            // 1. Live streaming turn through AwAcpSessionController + AwAgentTurnBridge + AwCollabBridge
            var pane = runtime.OpenAgentTab("claude");
            Assert.NotNull(pane);
            var view = Assert.IsType<AwAgentGuiTabView>(pane!.Content);
            var controller = runtime.FindAgentSession(pane.Id);
            Assert.NotNull(controller);
            Assert.Equal(1, runtime.ActiveAgentSessionCount);
            Assert.Same(controller, runtime.CollabBridge!.FindSession(pane.Id));

            var sent = await runtime.SendAgentPromptAsync(pane.Id, CreateSendPayload("Explain AwAUI wiring"), ct);
            Assert.True(sent);
            Assert.True(controller!.IsConnected);
            Assert.Equal(2, view.State.Messages.Count);
            Assert.Equal(AwTimelineItemKind.User, view.State.Messages[0].Kind);
            Assert.Equal("Explain AwAUI wiring", view.State.Messages[0].Text);
            Assert.Equal(AwTimelineItemKind.Assistant, view.State.Messages[1].Kind);
            Assert.Contains("Streamed reply from claude", view.State.Messages[1].EffectiveSearchableText, StringComparison.Ordinal);

            // Closing the tab disposes the tracked AwAcpSessionController and unregisters it from CollabBridge
            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            Assert.True(await dock.CloseTabAsync(pane.Id, force: true));
            Assert.Equal(0, runtime.ActiveAgentSessionCount);
            Assert.Null(runtime.FindAgentSession(pane.Id));
            Assert.Null(runtime.CollabBridge.FindSession(pane.Id));

            // 2. Graceful degradation when CLI binary/transport fails to start (no crash, structured error + install hint)
            fakeFactory.FailStart = true;
            var failingPane = runtime.OpenAgentTab("codex");
            Assert.NotNull(failingPane);
            var failingView = Assert.IsType<AwAgentGuiTabView>(failingPane!.Content);

            var failedResult = await runtime.SendAgentPromptAsync(failingPane.Id, CreateSendPayload("Run build"), ct);
            Assert.False(failedResult);
            Assert.False(failingView.State.IsBusy);
            Assert.Equal(2, failingView.State.Messages.Count);
            Assert.Equal(AwTimelineItemKind.User, failingView.State.Messages[0].Kind);
            Assert.Equal(AwTimelineItemKind.Error, failingView.State.Messages[1].Kind);
            Assert.Contains("not installed", failingView.State.Messages[1].Text, StringComparison.OrdinalIgnoreCase);

            runtime.Dispose();
            Assert.Equal(0, runtime.ActiveAgentSessionCount);
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [Fact]
    public async Task Wave4_plugin_view_tab_and_file_watch_wire_into_AwWorkbenchRuntime()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = CreateSampleGitProject(env.Root, "plugin-watch-project");
        var builtinPluginsDir = Path.Combine(env.Root, "test-builtin-plugins");
        CreateSampleDeclarativeViewPlugin(builtinPluginsDir);

        try
        {
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(sp => new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
                {
                    BuiltinPluginRoots = [builtinPluginsDir],
                    Paths = sp.GetRequiredService<IAppPaths>(),
                    StateStore = sp.GetRequiredService<IPluginStateStore>(),
                    Settings = sp.GetRequiredService<ISettingsStore>(),
                    ThemeService = sp.GetRequiredService<AwThemeService>(),
                    EffectsState = sp.GetRequiredService<AwThemeEffectsState>(),
                    ExplorerState = sp.GetRequiredService<AwExplorerPanelState>(),
                    ProjectService = sp.GetRequiredService<IProjectService>(),
                    PlatformServices = sp.GetRequiredService<AwPlatformServices>(),
                })));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Plugin & Watch", activate: true, ct);

            // 1. Open plugin-contributed panel/view tab -> renders real AwPluginPanelHost backed by Jaunt JS plugin
            Assert.True(runtime.IsPluginHostStarted);
            Assert.NotNull(runtime.PluginHost!.Panels.Find("test.live-panel.panel"));

            var pluginPane = runtime.OpenPluginViewTab("test.live-panel.panel");
            Assert.NotNull(pluginPane);
            var panelHost = Assert.IsType<AwPluginPanelHost>(pluginPane!.Content);
            Assert.Equal("test.live-panel.panel", panelHost.PanelId);

            await WaitUntilAsync(() => !panelHost.IsLoading && panelHost.Tree is not null, ct);
            Assert.Null(panelHost.ErrorMessage);
            Assert.NotNull(panelHost.EventSink);
            Assert.Contains("Hello from live Jaunt plugin", panelHost.Tree!.ToJsonString(), StringComparison.Ordinal);

            // 2. File tab connects to AwRemoteFileWatchBridge: clean auto-refresh & dirty conflict protection
            var programPath = Path.Combine(projectDir, "Program.cs");
            var filePane = runtime.OpenFileTab(programPath);
            Assert.NotNull(filePane);
            var fileView = Assert.IsType<AwFileTabView>(filePane!.Content);
            Assert.Equal(1, runtime.FileWatchBridge!.WatchedFileCount);

            await File.WriteAllTextAsync(programPath, "Console.WriteLine(\"RefreshedByWatch\");\n", ct);
            runtime.FileWatchBridge.NotifyHostPathsChanged(projectDir, [programPath]);
            await runtime.FileWatchBridge.FlushNowAsync(ct);
            Assert.Contains("RefreshedByWatch", fileView.State.Text, StringComparison.Ordinal);
            Assert.False(fileView.State.HasRemoteConflict);

            // Unsaved local edits must trigger conflict banner instead of overwriting buffer
            fileView.State.ApplyEditorText("Console.WriteLine(\"UnsavedLocalEdit\");\n");
            Assert.True(fileView.State.HasUnsavedChanges);
            await File.WriteAllTextAsync(programPath, "Console.WriteLine(\"ExternalConflict\");\n", ct);
            runtime.FileWatchBridge.NotifyHostPathsChanged(projectDir, [programPath]);
            await runtime.FileWatchBridge.FlushNowAsync(ct);
            Assert.True(fileView.State.HasRemoteConflict);
            Assert.Contains("UnsavedLocalEdit", fileView.State.Text, StringComparison.Ordinal);

            // Closing the file tab disposes the watch handle cleanly
            var dock = Assert.IsType<AwProjectDockController>(runtime.ActiveProjectDock);
            Assert.True(await dock.CloseTabAsync(filePane.Id, force: true));
            Assert.Equal(0, runtime.FileWatchBridge.WatchedFileCount);

            runtime.Dispose();
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    private static string CreateSampleGitProject(string parentRoot, string name)
    {
        var dir = Path.Combine(parentRoot, name);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".github", "agents"));

        File.WriteAllText(Path.Combine(dir, "Program.cs"), "Console.WriteLine(\"InitialVersion\");\n");
        File.WriteAllText(Path.Combine(dir, "README.md"), "# Sample Project\n");
        File.WriteAllText(Path.Combine(dir, "index.html"), "<!doctype html><html><body><h1>Preview</h1></body></html>\n");
        File.WriteAllText(
            Path.Combine(dir, ".github", "agents", "reviewer.agent.md"),
            """
            ---
            name: Code Reviewer
            description: Audits C# nullability and NativeAOT safety.
            ---

            Review code carefully.
            """);

        RunGit(dir, "init");
        RunGit(dir, "config user.email test@octopus.local");
        RunGit(dir, "config user.name OctopusTest");
        RunGit(dir, "add .");
        RunGit(dir, "commit -m \"Initial commit\"");

        // Introduce both a tracked modification and an untracked file for live git status + diff checks.
        File.WriteAllText(Path.Combine(dir, "Program.cs"), "Console.WriteLine(\"HelloAwAUI\");\n");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "Untracked working note\n");

        return dir;
    }

    private static void RunGit(string workingDirectory, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.Start();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed ({process.ExitCode}): {stderr}");
        }
    }

    private static void PumpFrames(HeadlessPlatform platform, int count)
    {
        for (var i = 0; i < count; i++)
        {
            platform.RunFrame();
        }
    }

    private static Element? FindByAttr(Element root, string name, string expected)
    {
        if (string.Equals(root.GetAttribute(name), expected, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, expected) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void CleanupGlobalState()
    {
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AwAppHost.PlatformBackend = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
    }

    private sealed class IsolatedHostEnv : IDisposable
    {
        public IsolatedHostEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);

            var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
            Assert.False(Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public void ConfigureHost(PlatformBackend? platform = null, Action<IServiceCollection>? extraOverrides = null)
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
                extraOverrides?.Invoke(services);
            };
        }

        public void Dispose() => Paths.Dispose();
    }

    private static AwComposerSendPayload CreateSendPayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "claude-sonnet-4",
        PermissionId: "default",
        EffortIndex: 1,
        FastMode: false,
        ThinkingEnabled: true);

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(20, cancellationToken);
        }

        Assert.True(predicate(), "Timed out waiting for async integration condition.");
    }

    private static void CreateSampleDeclarativeViewPlugin(string builtinRoot)
    {
        var pluginDir = Path.Combine(builtinRoot, "test.live-panel");
        Directory.CreateDirectory(pluginDir);

        File.WriteAllText(
            Path.Combine(pluginDir, "plugin.json"),
            """
            {
              "schema": 1,
              "id": "test.live-panel",
              "name": "Live Panel Test",
              "version": "1.0.0",
              "description": "Integration test plugin for AwWorkbenchRuntime panel wiring.",
              "publisher": "Octopus",
              "engines": { "api": 0, "engine": ">=2.6.0" },
              "main": "main.js",
              "builtin": true,
              "activation": ["onStartup"],
              "contributes": {
                "panels": [
                  {
                    "id": "test.live-panel.panel",
                    "title": "Live Panel View",
                    "icon": "lucide:activity",
                    "scope": "global",
                    "order": 1
                  }
                ]
              }
            }
            """);

        File.WriteAllText(
            Path.Combine(pluginDir, "main.js"),
            """
            import { panels, ui } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(
                panels.register('test.live-panel.panel', {
                  open() {
                    return {
                      render() {
                        return ui.column({ gap: 2 }, [
                          ui.text('Hello from live Jaunt plugin'),
                        ]);
                      },
                    };
                  },
                })
              );
            }
            """);
    }

    private sealed class FakeStreamingTransportFactory : IAwAgentTransportFactory
    {
        public bool FailStart { get; set; }

        public IAwAgentTransport Create(string agentId) => new FakeStreamingTransport(agentId, () => FailStart);

        private sealed class FakeStreamingTransport(string agentId, Func<bool> shouldFailStart) : IAwAgentTransport
        {
            private bool _connected;

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected => _connected;

            public string? SessionId => _connected ? "sess-" + agentId : null;

            public int ProtocolVersion => 2;

            public string SourceLabel => "FakeACP";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => null;

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                if (shouldFailStart())
                {
                    return Task.FromException<AcpSessionStartResult>(
                        new FileNotFoundException($"CLI binary for '{agentId}' is not installed on PATH."));
                }

                _connected = true;
                return Task.FromResult(new AcpSessionStartResult
                {
                    SessionId = "sess-" + agentId,
                });
            }

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                onPromptWritten?.Invoke();
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", $"Streamed reply from {agentId}: {text}", "m-1"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                _connected = false;
                return ValueTask.CompletedTask;
            }
        }
    }
}
