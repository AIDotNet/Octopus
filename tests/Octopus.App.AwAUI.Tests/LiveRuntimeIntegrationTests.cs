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
using Octopus.Agents;
using Octopus.App.AwAUI.AgentGui;
using Octopus.App.AwAUI.Composition;
using Octopus.App.AwAUI.Files;
using Octopus.App.AwAUI.Preview;
using Octopus.App.AwAUI.Runtime;
using Octopus.App.AwAUI.Terminals;
using Octopus.App.AwAUI.Workspace;
using Octopus.App.Localization;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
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

        public void ConfigureHost(PlatformBackend? platform = null)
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
            };
        }

        public void Dispose() => Paths.Dispose();
    }
}
