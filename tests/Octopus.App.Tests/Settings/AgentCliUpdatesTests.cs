using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Settings;
using Octopus.App.Settings.Agents;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;
using ArcButton = TKCode.Arc.Button;

namespace Octopus.App.Tests.Settings;

public sealed class AgentCliUpdatesTests
{
    [AvaloniaFact]
    public async Task Opening_a_notice_reveals_the_batch_action_without_scrolling()
    {
        var scanner = AppHost.Get<IAgentScanner>();
        var codex = scanner.Find("codex");
        Assert.NotNull(codex);
        codex.Version = "1.0.0";
        AppHost.Get<FakeAgentInstaller>().LatestVersions["codex"] = "2.0.0";
        var window = new MainWindow { Width = 1152, Height = 720 };
        window.Show();
        await AppHost.Get<AgentCliUpdates>().CheckCommand.ExecuteAsync(null);
        var shell = Assert.IsType<ShellView>(window.Content);
        var open = shell.FindControl<ArcButton>("OpenAgentCliUpdateNotice");
        Assert.NotNull(open?.Command);
        open.Command.Execute(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var page = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        var batch = page.FindControl<ArcButton>("UpdateAllAgentClis");
        Assert.NotNull(batch);
        Assert.True(batch.IsEffectivelyVisible && batch.IsEnabled && batch.Bounds.Height > 0);
        var bottom = batch.TranslatePoint(new Point(0, batch.Bounds.Height), window);
        Assert.NotNull(bottom);
        Assert.InRange(bottom.Value.Y, batch.Bounds.Height, window.ClientSize.Height);
    }

    [AvaloniaFact]
    public async Task Rechecking_after_an_external_downgrade_retires_the_old_success_message()
    {
        var codex = AppHost.Get<IAgentScanner>().Find("codex");
        Assert.NotNull(codex);
        codex.Version = "1.0.0";
        var installer = AppHost.Get<FakeAgentInstaller>();
        installer.LatestVersions["codex"] = "2.0.0";
        installer.OnInstalled = _ => codex.Version = "2.0.0";
        var window = new MainWindow();
        window.Show();
        AppHost.Get<ShellViewModel>().OpenSettings("agents");
        Dispatcher.UIThread.RunJobs();
        var page = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        var model = Assert.IsType<AgentsSettingsViewModel>(page.DataContext);
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        await ExecuteAsync(page, "UpdateAllAgentClis");
        Assert.True(model.Installed.Single(row => row.Id == "codex").HasUpgradeNotice);
        codex.Version = "1.0.0";
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        Assert.False(model.Installed.Single(row => row.Id == "codex").HasUpgradeNotice);
        var updates = AppHost.Get<AgentCliUpdates>();
        Assert.Equal(updates.OffersText, updates.StatusText);
    }

    [AvaloniaFact]
    public async Task Changing_the_launch_command_during_review_retires_the_offer_without_updating_the_scanned_copy()
    {
        var installer = AppHost.Get<FakeAgentInstaller>();
        var scanner = AppHost.Get<IAgentScanner>();
        var installation = scanner.Find("codex");
        Assert.NotNull(installation);
        installation.Version = "1.0.0";
        installer.LatestVersions["codex"] = "2.0.0";
        var settings = AppHost.Get<ISettingsStore>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var updates = AppHost.Get<AgentCliUpdates>();
        await updates.CheckCommand.ExecuteAsync(null);
        Assert.True(updates.CanBatchUpdate);
        dialogs.BeforeConfirmationReturns = () =>
            settings.Update(s => s.Agents.Profiles["codex"] = new AgentProfile { Command = "/another/install/codex" });

        await updates.UpdateAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, dialogs.Asked);
        Assert.Empty(installer.Installed);
        Assert.False(updates.HasOffers);
        await updates.CheckCommand.ExecuteAsync(null);
        Assert.False(updates.HasOffers);
    }

    [AvaloniaFact]
    public async Task Local_agents_review_cancels_then_reports_mixed_outcomes_and_allows_retry()
    {
        var installer = AppHost.Get<FakeAgentInstaller>();
        var scanner = AppHost.Get<IAgentScanner>();
        scanner.Find("claude")!.Version = "1.0.0";
        scanner.Find("codex")!.Version = "1.0.0";
        installer.LatestVersions["claude"] = "2.0.0";
        installer.LatestVersions["codex"] = "2.0.0";
        installer.OnInstalled = plan =>
        {
            if (plan.AgentId == "codex") scanner.Find("codex")!.Version = "2.0.0";
        };
        var dialogs = AppHost.Get<FakeDialogService>();
        var window = new MainWindow();
        window.Show();
        AppHost.Get<ShellViewModel>().OpenSettings("agents");
        Dispatcher.UIThread.RunJobs();

        var page = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        var model = Assert.IsType<AgentsSettingsViewModel>(page.DataContext);
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        var shell = Assert.IsType<ShellView>(window.Content);
        Assert.False(shell.FindControl<Border>("StatusBar")!.IsVisible);
        var notice = shell.FindControl<Control>("AgentCliUpdateNotice");
        Assert.NotNull(notice);
        Assert.True(notice.IsVisible);

        dialogs.Answer = false;
        await ExecuteAsync(page, "UpdateAllAgentClis");
        Assert.Equal(1, dialogs.Asked);
        Assert.Empty(installer.Installed);
        Assert.Contains("claude", dialogs.LastDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("codex", dialogs.LastDescription, StringComparison.OrdinalIgnoreCase);

        dialogs.Answer = true;
        await ExecuteAsync(page, "UpdateAllAgentClis");
        Assert.Equal(2, dialogs.Asked);
        Assert.Equal(2, installer.Installed.Count);
        model.Rebuild();
        await Files.FileTabHarness.WaitUntil(() => model.Installed.Single(r => r.Id == "claude").ShowUpdateButton);
        var failed = model.Installed.Single(r => r.Id == "claude");
        Assert.True(failed.HasUpgradeError);
        Assert.True(model.Installed.Single(r => r.Id == "codex").HasUpgradeNotice);

        installer.OnInstalled = plan => scanner.Find(plan.AgentId)!.Version = "2.0.0";
        await failed.RunUpdateCommand.ExecuteAsync(null);
        Assert.Equal(3, dialogs.Asked);
        Assert.True(failed.HasUpgradeNotice);
        Assert.False(notice.IsVisible);
    }

    [AvaloniaFact]
    public async Task Global_notice_dismisses_one_offer_and_a_recheck_retires_a_stale_offer()
    {
        var installer = AppHost.Get<FakeAgentInstaller>();
        AppHost.Get<IAgentScanner>().Find("codex")!.Version = "1.0.0";
        installer.LatestVersions["codex"] = "2.0.0";
        var window = new MainWindow();
        window.Show();
        AppHost.Get<ShellViewModel>().OpenSettings("agents");
        Dispatcher.UIThread.RunJobs();
        var page = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        var shell = Assert.IsType<ShellView>(window.Content);
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        var notice = shell.FindControl<Control>("AgentCliUpdateNotice");
        Assert.NotNull(notice);
        Assert.True(notice.IsVisible);

        var dismiss = shell.FindControl<ArcButton>("DismissAgentCliUpdateNotice");
        Assert.NotNull(dismiss);
        dismiss.Command!.Execute(null);
        Assert.False(notice.IsVisible);
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        Assert.False(notice.IsVisible);

        installer.LatestVersions["codex"] = "3.0.0";
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        Assert.True(notice.IsVisible);
        installer.LatestVersions.Clear();
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        var updates = AppHost.Get<AgentCliUpdates>();
        Assert.Equal(updates.OffersText, updates.StatusText);
        Assert.False(notice.IsVisible);
        Assert.False(page.FindControl<ArcButton>("UpdateAllAgentClis")!.IsEnabled);
        Assert.Empty(installer.Installed);
    }

    [AvaloniaFact]
    public async Task Startup_waits_for_a_visible_window_and_catches_up_after_being_hidden()
    {
        var clock = new ManualClock();
        var originalOverrides = AppHost.ConfigureOverrides;
        try
        {
            AppHost.ConfigureOverrides = services =>
            {
                originalOverrides?.Invoke(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            };
            TestApp.Fresh();
        }
        finally
        {
            AppHost.ConfigureOverrides = originalOverrides;
        }

        var fake = AppHost.Get<FakeAgentInstaller>();
        var scanner = AppHost.Get<IAgentScanner>();
        scanner.Current.ScannedAt = clock.GetUtcNow();
        scanner.Find("codex")!.Version = "1.0.0";
        fake.LatestVersions["codex"] = "2.0.0";
        var window = new MainWindow();
        window.Show();
        clock.Advance(TimeSpan.FromSeconds(14));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, fake.VersionChecks);

        window.Hide();
        clock.Advance(TimeSpan.FromSeconds(2));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, fake.VersionChecks);

        window.Show();
        clock.Advance(TimeSpan.Zero);
        var shell = Assert.IsType<ShellView>(window.Content);
        var notice = shell.FindControl<Control>("AgentCliUpdateNotice");
        Assert.NotNull(notice);
        await Files.FileTabHarness.WaitUntil(() => notice.IsVisible);
        Assert.Empty(window.GetVisualDescendants().OfType<SettingsView>());
        var initialChecks = fake.VersionChecks;
        Assert.True(initialChecks > 0);

        window.WindowState = WindowState.Minimized;
        clock.Advance(TimeSpan.FromHours(1));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(initialChecks, fake.VersionChecks);

        window.WindowState = WindowState.Normal;
        clock.Advance(TimeSpan.Zero);
        await Files.FileTabHarness.WaitUntil(() => fake.VersionChecks > initialChecks);
        Assert.Empty(fake.Installed);
    }

    [AvaloniaFact]
    public async Task The_global_update_action_returns_offline_remote_settings_to_local_agents()
    {
        var fake = AppHost.Get<FakeAgentInstaller>();
        AppHost.Get<IAgentScanner>().Find("codex")!.Version = "1.0.0";
        fake.LatestVersions["codex"] = "2.0.0";
        var window = new MainWindow();
        window.Show();
        AppHost.Get<ShellViewModel>().OpenSettings("agents");
        Dispatcher.UIThread.RunJobs();

        var settings = Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
        var model = Assert.IsType<SettingsViewModel>(settings.DataContext);
        var localPage = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        await ExecuteAsync(localPage, "CheckAgentCliUpdates");

        var remoteKey = SettingsDeviceOption.RemoteKey("offline-test");
        model.Devices.Add(new SettingsDeviceOption(remoteKey, "offline-test", SettingsDeviceKind.Peer,
            "Offline peer", "", "", false, false, false, null, _ => { }));
        model.SelectDeviceByKey(remoteKey);
        Assert.True(model.IsRemoteDeviceSelected);

        var shell = Assert.IsType<ShellView>(window.Content);
        var open = shell.FindControl<ArcButton>("OpenAgentCliUpdateNotice");
        Assert.NotNull(open);
        open.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(model.IsRemoteDeviceSelected);
        Assert.Equal("agents", model.SelectedKey);
        var reopened = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        Assert.True(reopened.FindControl<ArcButton>("UpdateAllAgentClis")!.IsEnabled);
        Assert.Empty(fake.Installed);
    }

    [AvaloniaFact]
    public async Task Changed_offer_needs_new_review_and_a_below_target_install_remains_retryable()
    {
        var installer = AppHost.Get<FakeAgentInstaller>();
        var scanner = AppHost.Get<IAgentScanner>();
        var codex = scanner.Find("codex")!;
        codex.Version = "1.0.0";
        installer.LatestVersions["codex"] = "2.0.0";

        var dialogs = AppHost.Get<FakeDialogService>();
        var window = new MainWindow();
        window.Show();
        AppHost.Get<ShellViewModel>().OpenSettings("agents");
        Dispatcher.UIThread.RunJobs();
        var page = Assert.Single(window.GetVisualDescendants().OfType<AgentsPageView>());
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        dialogs.BeforeConfirmationReturns = () => installer.LatestVersions["codex"] = "3.0.0";
        await ExecuteAsync(page, "UpdateAllAgentClis");
        Assert.Empty(installer.Installed);

        dialogs.BeforeConfirmationReturns = null;
        installer.OnInstalled = _ => codex.Version = "2.0.0";
        await ExecuteAsync(page, "CheckAgentCliUpdates");
        await ExecuteAsync(page, "UpdateAllAgentClis");

        var model = Assert.IsType<AgentsSettingsViewModel>(page.DataContext);
        var row = model.Installed.Single(r => r.Id == "codex");
        Assert.True(row.HasUpgradeError);
        Assert.False(row.HasUpgradeNotice);
        Assert.Equal("3.0.0", row.AvailableVersion);
        Assert.Contains("3.0.0", row.UpgradeError, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Upgrade_freshly_probes_the_unchanged_wrapper_and_keeps_other_cached_versions()
    {
        var paths = AppHost.Get<IAppPaths>();
        Directory.CreateDirectory(paths.DataDirectory);
        var tools = new WrapperTools(paths.DataDirectory);
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(paths.DataDirectory, "codex"), "stable wrapper", ct);
        await File.WriteAllTextAsync(Path.Combine(paths.DataDirectory, "claude"), "stable wrapper", ct);
        var catalog = new TwoAgentCatalog();
        var scanner = new AgentScanner(catalog, tools, tools, tools, paths, () => []);
        await scanner.ScanAsync(ct);
        var fake = new FakeAgentInstaller { OnInstalled = _ => tools.CodexVersion = "2.0.0" };

        using var page = new AgentsSettingsViewModel(
            AppHost.Get<ISettingsStore>(), catalog, scanner,
            AppHost.Get<IAgentCommandCompiler>(), AppHost.Get<IModelDiscovery>(), AppHost.Get<IFileOpener>(),
            new StoragePathPicker(), dialogs: new FakeDialogService(), installer: fake);
        var codex = page.Installed.Single(r => r.Id == "codex");
        await Files.FileTabHarness.WaitUntil(() => codex.ShowUpdateButton);
        await codex.RunUpdateCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("2.0.0", scanner.Find("codex")?.Version);
        Assert.Equal(1, tools.OtherProbes);
        Assert.True(codex.HasUpgradeNotice);
    }

    [AvaloniaTheory]
    [InlineData("0.58.0", false)]
    [InlineData("0.59.0-preview.1", false)]
    [InlineData("0.59.0", true)]
    public async Task Acp_cache_is_cleared_only_after_the_cli_version_has_increased(string after, bool expected)
    {
        var scanner = new SettingsTestSupport.FakeScanner("codex");
        var installer = new FakeAgentInstaller { OnInstalled = _ => scanner.Find("codex")!.Version = after };
        var definition = AppHost.Get<IAgentCatalog>().Find("codex")!;
        var plan = await installer.PlanAsync(definition, TestContext.Current.CancellationToken);
        Assert.NotNull(plan);
        var flow = new InstallFlow(installer, new FakeDialogService(), null, AppHost.Get<ISettingsStore>());
        var clears = 0;

        var outcome = await flow.UpgradeAgentAsync("codex", "Codex", "0.58.0", plan, false, true, scanner, () =>
        {
            clears++;
            return true;
        });

        Assert.Equal(expected ? 1 : 0, clears);
        Assert.Equal(expected, outcome.Succeeded);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ClockTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new ClockTimer(_now + dueTime, () => callback(state));
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToArray())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }
    }

    private sealed class ClockTimer(DateTimeOffset due, Action callback) : ITimer
    {
        private bool _disposed;
        public DateTimeOffset Due => due;
        public void Fire()
        {
            if (!_disposed) callback();
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() => _disposed = true;
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WrapperTools(string directory) : IExecutableLocator, IProcessRunner, ILoginEnvironment
    {
        private int _otherProbes;
        public string CodexVersion { get; set; } = "1.0.0";
        public int OtherProbes => Volatile.Read(ref _otherProbes);

        public IReadOnlyList<string> FindAll(string name, string? pathVariable) =>
            name is "codex" or "claude" ? [Path.Combine(directory, name)] : [];

        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = directory });

        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (Path.GetFileName(fileName) == "codex") return Task.FromResult(new ProcessResult(0, CodexVersion, "", false));
            Interlocked.Increment(ref _otherProbes);
            return Task.FromResult(new ProcessResult(0, "1.0.0", "", false));
        }
    }

    private sealed class TwoAgentCatalog : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions { get; } = [Definition("codex"), Definition("claude")];
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string agentId) => Definitions.FirstOrDefault(d => d.Id == agentId);
        public void Reload() { }

        private static AgentDefinition Definition(string id) => new()
        {
            Id = id,
            Name = id,
            Detect = new AgentDetect
            {
                Executables = [id],
                VersionArgs = ["--version"],
                InstallHints = [new AgentInstallHint { Kind = "npm", Command = "npm i -g " + id }],
            },
        };
    }

    private static async Task ExecuteAsync(Control view, string name)
    {
        var button = view.FindControl<ArcButton>(name);
        Assert.NotNull(button);
        var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);
        Assert.True(command.CanExecute(null));
        await command.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
    }
}
