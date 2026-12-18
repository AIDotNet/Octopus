using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Octopus.Agents;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;

namespace Octopus.App;

/// <summary>
/// The application. Arc needs nothing here: no base class, no App.axaml and no styles. UseArcApp() (AppSetup.cs)
/// registers the themes. Services come from <see cref="AppHost"/>.
/// </summary>
public class App : Application
{
    public App()
    {
        StartupTrace.Log("app:ctor");
        // The name the platform shows for the process: on macOS Avalonia passes it to [NSProcessInfo setProcessName:]
        // (menu bar, Dock, Activity Monitor, the app menu's Hide/Quit items). Unset, that is "Avalonia Application".
        Name = "Octopus";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        StartupTrace.Log("app:initialize:begin");
        // Created through its class, not loaded by URI: the URI lookup finds the compiled XAML by reflection, which a
        // trimmed (NativeAOT) build does not keep.
        Styles.Add(new Common.AppStyles());
        StartupTrace.Log("app:initialize:styles");
        AppHost.Get<ThemeService>().Track();
        StartupTrace.Log("app:initialize:theme");
        // The projects are read before the first frame; the agent scan runs in the background (its cached result first).
        // Task.Run: this thread has Avalonia's SynchronizationContext, so awaiting LoadAsync here would post its
        // continuation back to this (blocked) thread and deadlock before the window is ever created.
        var projects = AppHost.Get<IProjectService>();
        Task.Run(projects.LoadAsync).GetAwaiter().GetResult();
        StartupTrace.Log("app:initialize:projects-loaded", projects.Current?.Name);
        AppHost.Get<Bots.IBotService>().Load();
        StartupTrace.Log("app:initialize:bots-loaded");
        _ = StartAgentScanAsync();
        // The signal channel's private endpoint (design/plugins/11 §1.3); agents launched from now on report to it.
        if (Plugins.PluginStartup.AutoStart)
        {
            try { AppHost.Get<Octopus.Agents.Signals.ISignalHub>().Start(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                StartupTrace.LogException("app:initialize:signal-hub", e);
            }
            try
            {
                // Initialize coordinator first so the MCP server has its handler attached before accepting connections.
                _ = AppHost.Get<Collab.ICollabCoordinator>();
                AppHost.Get<Collab.CollabMcpServer>().Start();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                StartupTrace.LogException("app:initialize:collab-mcp", e);
            }
            try
            {
                // Bots' own schedules (and the look-around / memory-maintenance switches), plus the bot-only MCP tools to make them.
                AppHost.Get<Bots.BotScheduleMcpServer>().Start();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                StartupTrace.LogException("app:initialize:bot-schedule-mcp", e);
            }
        }
        StartupTrace.Log("app:initialize:signal-hub");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settingsStore = AppHost.Get<Octopus.Storage.ISettingsStore>();
            var startInTray = ShouldStartInTray(desktop.Args, settingsStore.Current);
            var promptsStarted = false;
            var quittingWithoutWindow = false;

            void StartWindowPromptsOnce()
            {
                if (promptsStarted) return;
                promptsStarted = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    StartupTrace.Log("app:background:star-prompt:begin");
                    AppHost.Get<StarPrompt.StarPromptViewModel>().Start();
                    AppHost.Get<CoWorkPrompt.CoWorkPromptViewModel>().Start();
                    AppHost.Get<Onboarding.OnboardingViewModel>().Start();
                    StartupTrace.Log("app:background:star-prompt:end");
                }, Avalonia.Threading.DispatcherPriority.Background);
            }

            Avalonia.Controls.Window EnsureMainWindow()
            {
                if (desktop.MainWindow is { } existing)
                {
                    return existing;
                }
                var created = new MainWindow();
                desktop.MainWindow = created;
                StartupTrace.Log("app:initialize:main-window", startInTray ? "lazy" : "eager");
                created.Closed += (_, _) =>
                {
                    if (created.IsShutDown && desktop.ShutdownMode == Avalonia.Controls.ShutdownMode.OnExplicitShutdown)
                    {
                        desktop.Shutdown();
                    }
                };
                StartWindowPromptsOnce();
                return created;
            }

            async Task QuitWithoutWindowAsync()
            {
                if (quittingWithoutWindow) return;
                quittingWithoutWindow = true;
                try
                {
                    var registry = AppHost.Get<Workspace.ITabContentRegistry>();
                    if (await registry.AnyRunningChildAsync())
                    {
                        // Confirmation dialog needs a host window.
                        quittingWithoutWindow = false;
                        var window = EnsureMainWindow();
                        BringToFront(window);
                        window.Close();
                        return;
                    }
                    try
                    {
                        await projects.FlushAsync();
                    }
                    catch (Exception)
                    {
                        // A failed save must not keep the app open.
                    }
                    var pluginShutdown = Task.CompletedTask;
                    if (AppHost.Services.GetService(typeof(Octopus.Plugins.Runtime.PluginManager)) is Octopus.Plugins.Runtime.PluginManager plugins)
                    {
                        pluginShutdown = plugins.DisposeAsync().AsTask();
                    }
                    await Task.WhenAll(registry.ReleaseAllAsync(), pluginShutdown);
                    desktop.Shutdown();
                }
                catch (Exception)
                {
                    quittingWithoutWindow = false;
                    desktop.Shutdown();
                }
            }

            if (startInTray)
            {
                // Keep the desktop loop alive with only the tray icon until the user opens the window or quits.
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                StartupTrace.Log("app:initialize:start-in-tray");
            }
            else
            {
                _ = EnsureMainWindow();
            }

            // Defer non-first-frame startup I/O (leftover tunnel cleanup, bot scheduler & bot groups hydration)
            // until after MainWindow is constructed (or tray startup finishes) so startup stays responsive.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:tunnels-and-bots:begin");
                AppHost.Get<Octopus.App.Services.ITunnelService>().Initialize();
                StartHeadlessServices();
                StartupTrace.Log("app:background:tunnels-and-bots:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            var protocolServer = ProtocolActivation.StartServer(
                uri => HandleProtocolUri(EnsureMainWindow, uri),
                () => ActivateMainWindow(EnsureMainWindow),
                ProtocolActivation.ResolvePipeName());
            StartupTrace.Log("app:initialize:protocol-server");
            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            {
                activatable.Activated += (_, e) =>
                {
                    if (e is ProtocolActivatedEventArgs { Uri: { } uri }) HandleProtocolUri(EnsureMainWindow, uri);
                };
            }
            if (desktop.Args is { Length: > 0 } args && ProtocolActivation.TryParseProtocolUri(args) is { } startupUri)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => HandleProtocolUri(EnsureMainWindow, startupUri),
                    Avalonia.Threading.DispatcherPriority.Background);
            }
            var tray = AppHost.Get<Shell.TrayService>();
            tray.SetWindowLifecycle(EnsureMainWindow, QuitWithoutWindowAsync);
            tray.Start(this);
            StartupTrace.Log("app:initialize:tray");
            // Projects on other computers: kept in line with their hosts from now on; the host of the one on screen is
            // connected in the background.
            var remoteProjects = AppHost.Get<Remote.RemoteProjects>();
            if (projects.Current is { RemoteHost: { } remoteHost }) _ = Task.Run(() => remoteProjects.ConnectQuietlyAsync(remoteHost));
            // Keep relay refresh tokens alive at the app level so StartInTray (--background) stays signed in even
            // when MainWindow / AccountViewModel is never created.
            var relayKeepFreshCts = new CancellationTokenSource();
            var relayAccess = AppHost.Get<Remote.RelayAccess>();
            _ = Task.Run(async () =>
            {
                await relayAccess.LoadAsync().ConfigureAwait(false);
                await relayAccess.KeepFreshAsync(TimeSpan.FromHours(1), relayKeepFreshCts.Token).ConfigureAwait(false);
            });
            // Probe outbound remote connections whenever OS network path or sleep/wake changes occur,
            // without eagerly resolving RemoteHostRuntime / HostWorkspace when hosting is disabled.
            var connectivityMonitor = AppHost.Get<Octopus.Runtime.SystemConnectivityMonitor>();
            var remoteClientRuntime = AppHost.Get<Remote.RemoteClientRuntime>();
            connectivityMonitor.ConnectivityChanged += reason =>
            {
                _ = Task.Run(() => remoteClientRuntime.ProbeAndReconnectAsync());
            };
            remoteClientRuntime.StateChanged += _ => connectivityMonitor.EnsureStarted();
            // Remote access that was left on listens again from the start; off, nothing of it is even created.
            if (settingsStore.Current.Remote is { LanEnabled: true } or { RelayHostEnabled: true })
            {
                var remoteHostRuntime = AppHost.Get<Remote.RemoteHostRuntime>();
                _ = Task.Run(remoteHostRuntime.ApplyAsync);
            }
            // Defer non-first-frame background services (system notifications, sleep inhibition, cloud auto-start, team sync)
            // until after the first frame paints so their DI graphs and OS hooks stay off the startup critical path.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:services:begin");
                AppHost.Get<Activity.AgentAttentionNotifier>().Start();
                AppHost.Get<Octopus.Runtime.Services.SleepPreventionService>().Start();
                AppHost.Get<Remote.CloudAutoStartService>().Start();
                AppHost.Get<Remote.TeamSyncService>().Start();
                StartupTrace.Log("app:background:services:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // Plugins start once the window/tray is up.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:plugins:begin");
                _ = Plugins.PluginStartup.StartAsync();
                StartupTrace.Log("app:background:plugins:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // The updater starts once startup completes: its first check waits a while anyway (design/10-自动更新.md §7).
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:updates:begin");
                Updates.UpdateLifecycle.Start();
                StartupTrace.Log("app:background:updates:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // Scheduled branch workspace cleanup & activity tracking starts after startup.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartupTrace.Log("app:background:cleanup:begin");
                AppHost.Get<Octopus.App.Services.Workspaces.IWorkspaceCleanupService>().Start();
                AppHost.Get<Octopus.App.Services.Sandboxes.SandboxLifecycleCoordinator>().Start();
                StartupTrace.Log("app:background:cleanup:end");
            }, Avalonia.Threading.DispatcherPriority.Background);
            // Skill and agent files are copied into the chosen agents' folders; refresh the copies in case their sources
            // changed while Octopus was closed. Nothing runs until the user picks a sync target.
            if (settingsStore.Current.Agents.Customizations.SyncTargets.Count > 0)
            {
                var customizations = Octopus.Plugins.Customizations.AgentCustomizationService.Snapshot(settingsStore.Current.Agents.Customizations);
                _ = Task.Run(() =>
                {
                    try
                    {
                        AppHost.Get<Octopus.Plugins.Customizations.AgentCustomizationService>().Sync(customizations);
                    }
                    catch (Exception e)
                    {
                        StartupTrace.LogException("app:background:customization-sync", e);
                    }
                });
            }
            // Synchronize the OS login item with the user's LaunchAtLogin preference (enabled by default).
            _ = Task.Run(() =>
            {
                try
                {
                    var autoStart = AppHost.Get<Octopus.Platform.IAutoStartService>();
                    if (autoStart.IsSupported)
                    {
                        var enabled = settingsStore.Current.Startup.LaunchAtLogin;
                        autoStart.SetEnabled(enabled);
                    }
                }
                catch (Exception e)
                {
                    StartupTrace.LogException("app:background:autostart", e);
                }
            });
            StartupTrace.Log("app:initialize:scheduled-background-work");
            // SIGTERM (kill, logout, an installer) quits like the Quit menu item, so Exit below still runs and saves.
            StartupTrace.SetShutdownHandler(() => Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown()));
            // The window is gone and everything saved: hand a ready update to its installer, then let go of what the
            // services hold (file watchers, timers).
            desktop.Exit += (_, _) =>
            {
                StartupTrace.Log("desktop:exit");
                relayKeepFreshCts.Cancel();
                relayKeepFreshCts.Dispose();
                AppHost.TryGetExisting<Octopus.Runtime.Services.SleepPreventionService>()?.Dispose();
                protocolServer.Dispose();
                // No ssh process of a tunnel outlives the app (an installer that starts now may replace the files they run from).
                AppHost.Get<Octopus.App.Services.ITunnelService>().StopAll();
                // Settings and bots are written a moment after each change: the last ones go to disk before an installer starts.
                AppHost.Get<Octopus.Storage.ISettingsStore>().Flush();
                AppHost.Get<Octopus.Storage.IBotStore>().Flush();
                AppHost.Get<Octopus.Storage.IBotGroupStore>().Flush();
                AppHost.Get<Octopus.Storage.IBotChannelStore>().Flush();
                AppHost.Get<Octopus.Storage.IProjectScheduleStore>().Flush();
                if (AppHost.TryGetExisting<Octopus.Storage.IPluginStateStore>() is Octopus.Storage.JsonPluginStateStore pluginState)
                {
                    pluginState.Flush();
                }
                if (AppHost.TryGetExisting<Octopus.Storage.IAccountStore>() is Octopus.Storage.JsonAccountStore accountStore)
                {
                    accountStore.Flush();
                }
                if (AppHost.TryGetExisting<Octopus.Storage.IProviderStore>() is Octopus.Storage.JsonProviderStore providerStore)
                {
                    providerStore.Flush();
                }
                if (AppHost.TryGetExisting<Octopus.Storage.ISandboxStore>() is Octopus.Storage.JsonSandboxStore sandboxStore)
                {
                    sandboxStore.Flush();
                }
                Updates.UpdateLifecycle.InstallOnExit();
                AppHost.Reset();
            };
        }
        else
        {
            // Headless / windowless startup: still run bot scheduler, bot groups, plugins, and channel runtime
            // without touching Avalonia UI theme resources on a background thread.
            StartHeadlessServices();
            if (Plugins.PluginStartup.AutoStart)
            {
                _ = Plugins.PluginStartup.StartAsync(applyThemes: false);
            }
        }
        base.OnFrameworkInitializationCompleted();
        StartupTrace.Log("app:initialize:end");
    }

    private static void StartHeadlessServices()
    {
        if (!Plugins.PluginStartup.AutoStart) return;
        try
        {
            AppHost.Get<Bots.BotScheduler>().Start();
            AppHost.Get<Services.IProjectScheduler>().Start();
            var botGroups = AppHost.Get<Bots.Groups.IBotGroupService>();
            botGroups.Load();
            _ = botGroups.ResumePendingDeliveriesAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            StartupTrace.LogException("app:background:bot-scheduler", e);
        }
    }

    internal static bool HasBackgroundFlag(string[]? args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--start-hidden", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool ShouldStartInTray(string[]? args, Octopus.Core.Settings.AppSettingsModel settings)
    {
        if (!settings.Tray.Enabled) return false;
        if (args is { Length: > 0 } && ProtocolActivation.TryParseProtocolUri(args) is not null) return false;
        return HasBackgroundFlag(args) || settings.Startup.StartInTray;
    }

    private static void ActivateMainWindow(Func<Avalonia.Controls.Window> ensureMainWindow)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            BringToFront(ensureMainWindow());
            Updates.UpdateLifecycle.PresentNotes();
        });
    }

    private static void HandleProtocolUri(Func<Avalonia.Controls.Window> ensureMainWindow, Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            BringToFront(ensureMainWindow());
            DeepLinkRouter.Dispatch(uri);
        });
    }

    private static void BringToFront(Avalonia.Controls.Window? window)
    {
        if (window is null) return;
        if (!window.IsVisible) window.Show();
        // A Win32 window minimized by Show Desktop is not restored by Avalonia's Activate() when its state is misread;
        // use the native guard first, as the tray path and detached windows already do.
        WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(window);
        if (!OperatingSystem.IsMacOS())
        {
            var wasTopmost = window.Topmost;
            window.Topmost = true;
            window.Topmost = wasTopmost;
        }
    }

    private static readonly TimeSpan ScanDelayWithCache = TimeSpan.FromSeconds(4);

    private static async Task StartAgentScanAsync()
    {
        try
        {
            var scanner = AppHost.Get<IAgentScanner>();
            await scanner.LoadCacheAsync();
            // With a cached result the launcher already lists the agents: the rescan (one version run per installed agent,
            // a Node start each for most CLIs) waits until the window is up instead of competing with the first frames.
            if (scanner.Current.ScannedAt != default) await Task.Delay(ScanDelayWithCache);
            await scanner.ScanAsync();
        }
        catch
        {
            // A failed scan only means the launcher lists no agents.
        }
        finally
        {
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
            {
                AppHost.Get<BackgroundMemoryTrimService>().SchedulePostStartupCompaction();
            }
        }
    }
}
