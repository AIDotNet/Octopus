using AwA.Arc.Fonts;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Agents.Providers;
using Octopus.App.Shell;
using Octopus.App.Windows;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WindowClosePromptTests
{
    [Fact]
    public async Task Active_takeover_warns_on_quit_but_keeps_serving_when_hidden_in_the_tray()
    {
        using var paths = new TempAppPaths();
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        store.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = "local",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:11434",
            Models = [new ManagedModelSpec { Id = "local-model" }],
        }));
        var providers = new ModelProviderService(store, secrets);
        using var gateway = new ProviderGateway(providers);
        using var service = new AgentTakeoverService(providers, gateway, paths, secrets, new EmptyLogin(), paths.Home);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(TakeoverResult.Applied, await service.ApplyAsync("claude", "local", cancellationToken: ct));
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Quit;
            s.Tray.CloseToTray = false;
        });
        var exitCode = session.RunDesktop(ctx =>
        {
            ctx.Application.TakeoversOverride = service;
            Assert.True(ctx.Application.AttachTray(ctx.Lifetime));
            var window = ctx.Lifetime.MainWindow ?? throw new InvalidOperationException();
            var headless = Assert.IsType<HeadlessWindow>(ctx.MainHost.Window);
            window.Close();
            WaitUntil(ctx.Session, () => FindByAttr(ctx.MainHost.Root.RootElement, "data-dialog-choice", "tray") is not null);
            Assert.NotNull(FindByAttr(ctx.MainHost.Root.RootElement, "data-dialog-choice", "restore"));
            Assert.NotNull(FindByAttr(ctx.MainHost.Root.RootElement, "data-dialog-choice", "quit"));
            ClickByAttr(headless, ctx.MainHost.Root.RootElement, "data-dialog-choice", "tray");
            WaitUntil(ctx.Session, () => !window.IsVisible);
            Assert.False(window.IsClosed);
            Assert.True(service.HasTakeovers);
            ctx.Application.TakeoversOverride = null;
        });
        Assert.Equal(0, exitCode);
    }

    private sealed class EmptyLogin : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    }

    [Fact]
    public void Closing_with_ask_action_opens_close_prompt_handles_cancel_minimize_and_remember()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Ask;
            s.Tray.CloseToTray = false;
        });

        var exitCode = session.RunDesktop(ctx =>
        {
            var mainWindow = ctx.Lifetime.MainWindow!;
            var headlessWindow = Assert.IsType<HeadlessWindow>(ctx.MainHost.Window);
            Assert.True(ctx.Application.AttachTray(ctx.Lifetime));
            Assert.True(ctx.Application.IsTrayAttached);

            // First close request must open the close-window prompt instead of closing.
            mainWindow.Close();
            ctx.Session.PumpFrames(2);
            Assert.False(mainWindow.IsClosed);
            Assert.True(mainWindow.IsVisible);
            Assert.NotNull(FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "close-window-action-dialog-body"));

            // Repeated close while the prompt is open must remain cancelled without closing.
            mainWindow.Close();
            ctx.Session.PumpFrames(2);
            Assert.False(mainWindow.IsClosed);
            Assert.NotNull(FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "close-window-action-dialog-body"));

            // Cancel dismisses the prompt, leaves the window open, and keeps Ask configured.
            ClickByAttr(headlessWindow, ctx.MainHost.Root.RootElement, "data-dialog-action", "cancel");
            WaitUntil(ctx.Session, () => FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "close-window-action-dialog-body") is null);
            Assert.False(mainWindow.IsClosed);
            Assert.True(mainWindow.IsVisible);
            Assert.Equal(TrayCloseActions.Ask, session.Settings.Current.Tray.EffectiveCloseAction());

            // Minimize without Remember hides to tray and preserves Ask.
            mainWindow.Close();
            WaitUntil(ctx.Session, () => FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "close-window-action-dialog-body") is not null);
            ClickByAttr(headlessWindow, ctx.MainHost.Root.RootElement, "data-dialog-action", "minimize");
            WaitUntil(ctx.Session, () => !mainWindow.IsVisible);
            Assert.False(mainWindow.IsClosed);
            Assert.Equal(TrayCloseActions.Ask, session.Settings.Current.Tray.EffectiveCloseAction());

            // Reopen and close again: prompt appears again; checking Remember + Minimize persists MinimizeToTray.
            mainWindow.Show();
            ctx.Session.PumpFrames(2);
            Assert.True(mainWindow.IsVisible);

            mainWindow.Close();
            WaitUntil(ctx.Session, () => FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "close-window-action-dialog-body") is not null);
            ClickByAttr(headlessWindow, ctx.MainHost.Root.RootElement, "data-dialog-toggle", "remember-close-action");
            ctx.Session.PumpFrames(2);
            var toggle = FindByAttr(ctx.MainHost.Root.RootElement, "data-dialog-toggle", "remember-close-action");
            Assert.Equal("true", toggle?.GetAttribute("data-checked"));

            ClickByAttr(headlessWindow, ctx.MainHost.Root.RootElement, "data-dialog-action", "minimize");
            WaitUntil(ctx.Session, () => !mainWindow.IsVisible);
            Assert.False(mainWindow.IsClosed);
            Assert.Equal(TrayCloseActions.MinimizeToTray, session.Settings.Current.Tray.CloseAction);
            Assert.True(session.Settings.Current.Tray.CloseToTray);

            // Subsequent close hides directly without showing the prompt again.
            mainWindow.Show();
            ctx.Session.PumpFrames(2);
            mainWindow.Close();
            ctx.Session.PumpFrames(2);
            Assert.False(mainWindow.IsVisible);
            Assert.False(mainWindow.IsClosed);
            Assert.Null(FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "close-window-action-dialog-body"));
        });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Closing_with_ask_action_and_choosing_quit_remembers_and_exits_cleanly()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Ask;
            s.Tray.CloseToTray = false;
        });

        var application = new OctopusAwApplication(
            settings: settings,
            platform: platform,
            shellFactory: theme => new OctopusAwShell { ThemeService = theme },
            shutdownMode: ShutdownMode.OnLastWindowClose);

        Exception? captured = null;
        var promptOpened = false;

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(platform, 2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        var headlessWindow = Assert.IsType<HeadlessWindow>(host.Window);
                        Assert.True(application.AttachTray(desktop));

                        mainWindow.Close();
                        PumpFrames(platform, 2);
                        Assert.False(mainWindow.IsClosed);
                        Assert.NotNull(FindByAttr(host.Root.RootElement, "data-slot", "close-window-action-dialog-body"));
                        promptOpened = true;

                        ClickByAttr(headlessWindow, host.Root.RootElement, "data-dialog-toggle", "remember-close-action");
                        PumpFrames(platform, 2);
                        ClickByAttr(headlessWindow, host.Root.RootElement, "data-dialog-action", "quit");
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        application.RequestExplicitQuit(1);
                    }
                });
            });

        var exitCode = builder.RunApplication(application, []);
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.Equal(0, exitCode);
        Assert.True(promptOpened);
        Assert.Equal(TrayCloseActions.Quit, settings.Current.Tray.CloseAction);
        Assert.False(settings.Current.Tray.CloseToTray);
    }

    [Fact]
    public void Closing_with_quit_action_closes_directly_without_prompt()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Quit;
            s.Tray.CloseToTray = false;
        });

        var exitCode = session.RunDesktop(ctx =>
        {
            var mainWindow = ctx.Lifetime.MainWindow!;
            Assert.True(ctx.Application.AttachTray(ctx.Lifetime));

            mainWindow.Close();
            ctx.Session.PumpFrames(2);
            Assert.True(mainWindow.IsClosed);
        });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void RequestExplicitQuit_bypasses_open_close_prompt_and_exits_cleanly()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Ask;
            s.Tray.CloseToTray = false;
        });

        var application = new OctopusAwApplication(
            settings: settings,
            platform: platform,
            shellFactory: theme => new OctopusAwShell { ThemeService = theme },
            shutdownMode: ShutdownMode.OnLastWindowClose);

        Exception? captured = null;
        var promptOpened = false;

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(platform, 2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        Assert.True(application.AttachTray(desktop));

                        mainWindow.Close();
                        PumpFrames(platform, 2);
                        Assert.NotNull(FindByAttr(host.Root.RootElement, "data-slot", "close-window-action-dialog-body"));
                        promptOpened = true;

                        Assert.True(application.RequestExplicitQuit(0));
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        application.RequestExplicitQuit(1);
                    }
                });
            });

        var exitCode = builder.RunApplication(application, []);
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.Equal(0, exitCode);
        Assert.True(promptOpened);
    }

    [Fact]
    public void Closing_with_quit_action_runs_confirm_quit_and_blocks_when_cancelled()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Quit;
            s.Tray.CloseToTray = false;
        });

        var confirmCalls = 0;
        var firstDecision = new TaskCompletionSource<bool>();
        var secondDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var application = new OctopusAwApplication(
            settings: settings,
            platform: platform,
            shellFactory: theme => new OctopusAwShell { ThemeService = theme },
            shutdownMode: ShutdownMode.OnLastWindowClose)
        {
            ConfirmQuitOverride = () =>
            {
                confirmCalls++;
                return confirmCalls == 1 ? firstDecision.Task : secondDecision.Task;
            },
        };

        Exception? captured = null;
        var verified = false;
        var timedOut = false;

        using var watchdog = new Timer(
            _ =>
            {
                timedOut = true;
                platform.Exit();
            },
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(platform, 2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        Assert.True(application.AttachTray(desktop));

                        // First close enters quit confirmation and guards against re-entrant closes.
                        mainWindow.Close();
                        PumpFrames(platform, 2);
                        Assert.Equal(1, confirmCalls);
                        Assert.False(mainWindow.IsClosed);

                        mainWindow.Close();
                        PumpFrames(platform, 2);
                        Assert.Equal(1, confirmCalls);
                        Assert.False(mainWindow.IsClosed);

                        // Cancelling quit confirmation keeps the window open and clears the guard.
                        firstDecision.SetResult(false);
                        PumpFrames(platform, 2);
                        Assert.False(mainWindow.IsClosed);
                        Assert.True(mainWindow.IsVisible);

                        // Confirming on a subsequent close exits cleanly.
                        mainWindow.Close();
                        PumpFrames(platform, 2);
                        Assert.Equal(2, confirmCalls);
                        Assert.False(mainWindow.IsClosed);

                        secondDecision.SetResult(true);
                        WaitUntil(platform, () => mainWindow.IsClosed);
                        Assert.True(mainWindow.IsClosed);
                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        application.RequestExplicitQuit(1);
                    }
                });
            });

        var exitCode = builder.RunApplication(application, []);
        Assert.False(timedOut, "Application hung after confirming quit.");
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.True(verified);
        Assert.Equal(0, exitCode);
        Assert.Equal(2, confirmCalls);
    }

    [Fact]
    public void Closing_with_ask_action_choosing_quit_runs_confirm_quit_before_exiting()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Ask;
            s.Tray.CloseToTray = false;
        });

        var confirmCalls = 0;
        var firstDecision = new TaskCompletionSource<bool>();
        var secondDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var application = new OctopusAwApplication(
            settings: settings,
            platform: platform,
            shellFactory: theme => new OctopusAwShell { ThemeService = theme },
            shutdownMode: ShutdownMode.OnLastWindowClose)
        {
            ConfirmQuitOverride = () =>
            {
                confirmCalls++;
                return confirmCalls == 1 ? firstDecision.Task : secondDecision.Task;
            },
        };

        Exception? captured = null;
        var verified = false;
        var timedOut = false;

        using var watchdog = new Timer(
            _ =>
            {
                timedOut = true;
                platform.Exit();
            },
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(platform, 2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        var headlessWindow = Assert.IsType<HeadlessWindow>(host.Window);
                        Assert.True(application.AttachTray(desktop));

                        // Ask dialog opens first; quit confirmation must not run until Quit is chosen.
                        mainWindow.Close();
                        WaitUntil(platform, () => FindByAttr(host.Root.RootElement, "data-slot", "close-window-action-dialog-body") is not null);
                        Assert.Equal(0, confirmCalls);

                        ClickByAttr(headlessWindow, host.Root.RootElement, "data-dialog-action", "quit");
                        WaitUntil(platform, () => confirmCalls == 1);
                        PumpFrames(platform, 2);
                        Assert.False(mainWindow.IsClosed);

                        // Cancelling quit confirmation keeps the app open.
                        firstDecision.SetResult(false);
                        PumpFrames(platform, 2);
                        Assert.False(mainWindow.IsClosed);
                        Assert.True(mainWindow.IsVisible);

                        // Choosing Quit a second time and confirming exits cleanly.
                        mainWindow.Close();
                        WaitUntil(platform, () => FindByAttr(host.Root.RootElement, "data-slot", "close-window-action-dialog-body") is not null);
                        ClickByAttr(headlessWindow, host.Root.RootElement, "data-dialog-action", "quit");
                        WaitUntil(platform, () => confirmCalls == 2);
                        Assert.False(mainWindow.IsClosed);

                        secondDecision.SetResult(true);
                        WaitUntil(platform, () => mainWindow.IsClosed);
                        Assert.True(mainWindow.IsClosed);
                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        application.RequestExplicitQuit(1);
                    }
                });
            });

        var exitCode = builder.RunApplication(application, []);
        Assert.False(timedOut, "Application hung after Ask -> Quit confirmation.");
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.True(verified);
        Assert.Equal(0, exitCode);
        Assert.Equal(2, confirmCalls);
    }

    [Fact]
    public void StartInTray_then_switching_to_quit_exits_cleanly_instead_of_hanging_in_explicit_shutdown_mode()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.MinimizeToTray;
            s.Tray.CloseToTray = true;
            s.Startup.StartInTray = true;
        });

        var reopen = new FakeAppReopenHandler();
        var application = new OctopusAwApplication(
            settings: settings,
            platform: null,
            shellFactory: _ => new Div(),
            shutdownMode: ShutdownMode.OnLastWindowClose)
        {
            AppReopenHandlerOverride = reopen,
            IsHeadlessOverride = false,
        };

        Exception? captured = null;
        var verified = false;
        var timedOut = false;

        using var watchdog = new Timer(
            _ =>
            {
                timedOut = true;
                platform.Exit();
            },
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose);

        platform.Dispatcher.Post(() =>
        {
            try
            {
                var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                Assert.True(application.IsTrayAttached);
                Assert.Null(desktop.MainWindow);
                Assert.Equal(ShutdownMode.OnExplicitShutdown, desktop.ShutdownMode);

                // Open the main window lazily via reopen handler.
                reopen.Trigger();
                platform.RunFrame();
                Assert.NotNull(desktop.MainWindow);
                var mainWindow = desktop.MainWindow!;
                Assert.True(mainWindow.IsVisible);

                // Switch close action to Quit while tray remains enabled (ShutdownMode stays OnExplicitShutdown).
                settings.Update(s =>
                {
                    s.Tray.CloseAction = TrayCloseActions.Quit;
                    s.Tray.CloseToTray = false;
                });
                PumpFrames(platform, 2);
                Assert.Equal(ShutdownMode.OnExplicitShutdown, desktop.ShutdownMode);

                // Closing the main window must trigger explicit shutdown instead of leaving a zombie loop.
                mainWindow.Close();
                WaitUntil(platform, () => mainWindow.IsClosed);
                Assert.True(mainWindow.IsClosed);
                verified = true;
            }
            catch (Exception ex)
            {
                captured = ex;
                application.RequestExplicitQuit(1);
            }
        });

        var exitCode = builder.RunApplication(application, []);
        Assert.False(timedOut, "Application hung in ShutdownMode.OnExplicitShutdown after closing main window with Quit.");
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.True(verified);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Disabling_tray_while_window_is_hidden_restores_main_window()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.MinimizeToTray;
            s.Tray.CloseToTray = true;
        });

        var exitCode = session.RunDesktop(ctx =>
        {
            var mainWindow = ctx.Lifetime.MainWindow!;
            Assert.True(ctx.Application.AttachTray(ctx.Lifetime));
            Assert.True(ctx.Application.IsTrayAttached);

            // Hide main window to tray.
            mainWindow.Close();
            ctx.Session.PumpFrames(2);
            Assert.False(mainWindow.IsClosed);
            Assert.False(mainWindow.IsVisible);

            // Disabling tray while hidden must detach tray and restore the main window.
            session.Settings.Update(s => s.Tray.Enabled = false);
            WaitUntil(ctx.Session, () => !ctx.Application.IsTrayAttached && mainWindow.IsVisible);

            Assert.False(ctx.Application.IsTrayAttached);
            Assert.False(mainWindow.IsClosed);
            Assert.True(mainWindow.IsVisible);
        });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Closing_main_window_with_detached_window_and_quit_action_shuts_down_all_windows()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.Quit;
            s.Tray.CloseToTray = false;
        });

        var application = new OctopusAwApplication(
            settings: settings,
            platform: platform,
            shellFactory: _ => new Div(),
            shutdownMode: ShutdownMode.OnLastWindowClose);

        Exception? captured = null;
        Window? detachedWindow = null;
        var started = false;
        var verified = false;
        var timedOut = false;

        using var watchdog = new Timer(
            _ =>
            {
                timedOut = true;
                platform.Exit();
            },
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                if (started)
                {
                    return;
                }

                started = true;
                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(platform, 2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        var manager = application.DetachedWindows!;
                        Assert.True(application.AttachTray(desktop));

                        var model = new DetachedSessionWindowModel(
                            "detached-quit-1",
                            DetachedSessionKind.ProjectAgent,
                            "Claude",
                            "Octopus",
                            agentId: "claude");
                        Assert.True(manager.Detach(
                            model,
                            _ => new Div(),
                            _ => { },
                            owner: null));

                        var foundDetached = manager.FindWindow("detached-quit-1");
                        Assert.NotNull(foundDetached);
                        var detached = foundDetached!;
                        detachedWindow = detached;
                        Assert.True(detached.IsShown);
                        Assert.Equal(1, manager.ActiveCount);
                        PumpFrames(platform, 2);

                        // Closing the main window with Quit must close the detached window and shut down cleanly.
                        mainWindow.Close();
                        WaitUntil(platform, () => mainWindow.IsClosed && detached.IsClosed);
                        Assert.True(mainWindow.IsClosed);
                        Assert.True(detached.IsClosed);
                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        application.RequestExplicitQuit(1);
                    }
                });
            });

        var exitCode = builder.RunApplication(application, []);
        Assert.False(timedOut, "Application hung with orphaned detached window after closing main window.");
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.True(verified);
        Assert.Equal(0, exitCode);
        Assert.NotNull(detachedWindow);
        Assert.True(detachedWindow!.IsClosed);
    }

    [Fact]
    public void Tray_quit_menu_restores_hidden_window_and_runs_confirm_quit()
    {
        var platform = new HeadlessPlatform();
        using var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);
        var textEngine = new DefaultTextEngine(fonts);
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            s.Tray.Enabled = true;
            s.Tray.CloseAction = TrayCloseActions.MinimizeToTray;
            s.Tray.CloseToTray = true;
        });

        var confirmCalls = 0;
        var firstDecision = new TaskCompletionSource<bool>();
        var secondDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var application = new OctopusAwApplication(
            settings: settings,
            platform: platform,
            shellFactory: theme => new OctopusAwShell { ThemeService = theme },
            shutdownMode: ShutdownMode.OnLastWindowClose)
        {
            ConfirmQuitOverride = () =>
            {
                confirmCalls++;
                return confirmCalls == 1 ? firstDecision.Task : secondDecision.Task;
            },
        };

        Exception? captured = null;
        var verified = false;
        var timedOut = false;

        using var watchdog = new Timer(
            _ =>
            {
                timedOut = true;
                platform.Exit();
            },
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);

        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseRenderer(renderer)
            .UseTextEngine(textEngine)
            .UseShutdownMode(ShutdownMode.OnLastWindowClose)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(platform, 2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        Assert.True(application.AttachTray(desktop));

                        // Hide window to tray first.
                        mainWindow.Close();
                        PumpFrames(platform, 2);
                        Assert.False(mainWindow.IsVisible);
                        Assert.Equal(0, confirmCalls);

                        var trayMenu = application.PlatformServices!.Tray.CurrentIcon!.Menu!;
                        var quitItem = trayMenu.Items[^1];

                        // Tray Quit restores the hidden window and invokes quit confirmation directly (no Ask prompt).
                        quitItem.RaiseClick();
                        PumpFrames(platform, 2);
                        Assert.Equal(1, confirmCalls);
                        Assert.True(mainWindow.IsVisible);
                        Assert.False(mainWindow.IsClosed);
                        Assert.Null(FindByAttr(host.Root.RootElement, "data-slot", "close-window-action-dialog-body"));

                        firstDecision.SetResult(false);
                        PumpFrames(platform, 2);
                        Assert.False(mainWindow.IsClosed);

                        quitItem.RaiseClick();
                        PumpFrames(platform, 2);
                        Assert.Equal(2, confirmCalls);

                        secondDecision.SetResult(true);
                        WaitUntil(platform, () => mainWindow.IsClosed);
                        Assert.True(mainWindow.IsClosed);
                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        application.RequestExplicitQuit(1);
                    }
                });
            });

        var exitCode = builder.RunApplication(application, []);
        Assert.False(timedOut, "Application hung after confirming quit from tray menu.");
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.True(verified);
        Assert.Equal(0, exitCode);
        Assert.Equal(2, confirmCalls);
    }

    private static void PumpFrames(HeadlessPlatform platform, int count)
    {
        for (var i = 0; i < count; i++)
        {
            platform.RunFrame();
        }
    }

    private static void WaitUntil(AwTestSession session, Func<bool> condition, int maxAttempts = 200)
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            session.PumpFrames(1);
            if (condition())
            {
                return;
            }

            Thread.Sleep(5);
        }

        Assert.True(condition(), "Expected condition did not become true within the timeout.");
    }

    private static void WaitUntil(HeadlessPlatform platform, Func<bool> condition, int maxAttempts = 200)
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            platform.RunFrame();
            if (condition())
            {
                return;
            }

            Thread.Sleep(5);
        }

        Assert.True(condition(), "Expected condition did not become true within the timeout.");
    }

    private sealed class FakeAppReopenHandler : IAppReopenHandler
    {
        private Action? _callback;

        public IDisposable Attach(Action onReopen)
        {
            _callback = onReopen;
            return new DetachHandle(this);
        }

        public void Trigger() => _callback?.Invoke();

        private sealed class DetachHandle(FakeAppReopenHandler owner) : IDisposable
        {
            public void Dispose() => owner._callback = null;
        }
    }

    private static void ClickByAttr(HeadlessWindow window, Element root, string attr, string value)
    {
        var element = FindByAttr(root, attr, value);
        Assert.NotNull(element);
        var rect = element!.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        window.SendPointer(in down);
        window.SendPointer(in up);
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attr, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
