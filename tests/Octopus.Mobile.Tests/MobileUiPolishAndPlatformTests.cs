using System.Collections.ObjectModel;
using System.Net;
using System.Security.Cryptography;
using System.Xml.Linq;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Core.Updates;
using Octopus.Mobile.Account;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Files;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Octopus.Terminal;
using Octopus.Updates;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for global mobile UI polish, ergonomics, localization alignment,
/// in-app language switching, updater install-permission feedback, and iOS/Android platform guards.
/// </summary>
public sealed class MobileUiPolishAndPlatformTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Octopus.Mobile")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root from AppContext.BaseDirectory.");
    }

    [Fact]
    public async Task Wallet_page_hosts_toast_in_overlay_uses_icon_button_and_keeps_error_and_not_bound_mutually_exclusive()
    {
        var workspace = new FailingWalletWorkspace { FailNextStatus = new IOException("relay unreachable") };
        var account = new DemoAccount();
        var navigator = new NoopNavigator();

        using var vm = new WalletViewModel(workspace, account, navigator, openBrowser: null, TimeSpan.FromSeconds(5), autoLoad: false);
        using var screen = new Screen(new WalletPage { Vm = vm });

        // 1. Navbar trailing refresh uses IconButton and WalletToast sits inside Page.Overlay.
        Assert.NotNull(screen.Part<MIconButton>("WalletRefreshButton"));
        screen.Components<WalletPage>().Single().Toasts.Show("copied");
        Phone.Pump();
        Assert.Single(screen.Components<MToast>());
        Assert.True(screen.Shows("copied"));

        // 2. Network failure with no cached status shows error alert ONLY (never simultaneously shows NotBound card).
        await vm.RefreshAsync();
        Assert.True(vm.HasError);
        Assert.False(vm.ShowNotBound);
        Assert.False(vm.ShowLoadingPlaceholder);

        // 3. Successful active status loads wallet; subsequent refresh keeps ShowLoadingPlaceholder false (no layout jump).
        workspace.FailNextStatus = null;
        await vm.RefreshAsync();
        Assert.False(vm.HasError);
        Assert.True(vm.ShowWalletContent);
        Assert.False(vm.ShowNotBound);

        var refreshHold = new TaskCompletionSource<CoWorkIntegrationStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.PendingStatus = refreshHold;
        var refreshTask = vm.RefreshAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.ShowLoadingPlaceholder);
        refreshHold.SetResult(workspace.CachedCoWorkStatus);
        await refreshTask;

        // 4. SwitchTeamAsync catches IOException cleanly and surfaces ErrorText instead of throwing unobserved exceptions.
        workspace.PendingStatus = null;
        workspace.FailNextSelectTeam = new IOException("team switch timed out");
        var otherTeam = vm.TeamOptions.First(t => !t.IsSelected);
        otherTeam.SelectCommand.Execute(null);
        Assert.True(Phone.Until(() => !vm.IsBusy && vm.HasError));
        Assert.Contains("team switch timed out", vm.ErrorText);
    }

    [Fact]
    public void HostSearch_style_applies_globally_and_keyboard_avoidance_and_content_types_are_configured()
    {
        using var phone = new Phone();
        var project = phone.Workspace.Hosts[0].Projects[0];

        // FilesPage: AvoidKeyboard + global hostSearch style.
        phone.Shell.ShowFiles(project, project.Path);
        Phone.Settle();
        var filesPage = phone.Top<FilesPage>();
        var filesSearch = phone.Screen.Get("SearchField");
        Assert.True(filesSearch.BoundingRect.Height >= 40, $"Expected global hostSearch MinHeight >= 40, got {filesSearch.BoundingRect.Height}");
        Assert.Equal(11, filesSearch.ComputedStyle!.BorderTopLeftRadius.Horizontal.Length, 0.1);
        phone.Shell.Back();
        Phone.Settle();

        // ChangesPage: AvoidKeyboard + global hostSearch style.
        phone.Shell.ShowChanges(project);
        Phone.Settle();
        var changesPage = phone.Top<ChangesPage>();
        // It only comes up for many changes, or while something is searched.
        changesPage.Vm.SearchQuery = "cs";
        Assert.True(Phone.Until(() => phone.Screen.Find("SearchField") is not null));
        var changesSearch = phone.Screen.Get("SearchField");
        Assert.True(changesSearch.BoundingRect.Height >= 40);
        phone.Shell.Back();
        Phone.Settle();

        // DesktopSettingsPage: AvoidKeyboard + global hostSearch style.
        phone.Shell.ShowDesktopSettings();
        Phone.Settle();
        var desktopPage = phone.Top<DesktopSettingsPage>();
        var desktopSearch = phone.Screen.Get("DesktopSettingsSearchField");
        Assert.True(desktopSearch.BoundingRect.Height >= 40);
        phone.Shell.Back();
        Phone.Settle();

        // TunnelsPage: AvoidKeyboard + Digits ContentType on port inputs.
        phone.Shell.ShowTunnels();
        Phone.Settle();
        phone.Top<TunnelsPage>().Vm.IsNewOpen = true;
        Phone.Settle(400);
        Assert.Equal("numeric", phone.Screen.Field("NewTunnelListenPortField").InputMode);
        Assert.Equal("numeric", phone.Screen.Field("NewTunnelTargetPortField").InputMode);
        phone.Shell.Back();
        Phone.Settle();

        // WelcomePage: Email & Digits ContentType + >=44dp PrivacyPolicyButton.
        using var signedOutPhone = new Phone(signedIn: false);
        var welcomePage = signedOutPhone.Top<WelcomePage>();
        Assert.Equal("email", signedOutPhone.Screen.Field("EmailInput").InputType);
        var privacyBtn = signedOutPhone.Screen.Get("PrivacyPolicyButton");
        Assert.True(privacyBtn.BoundingRect.Height >= 44, $"PrivacyPolicyButton MinHeight was {privacyBtn.BoundingRect.Height}");

        welcomePage.Vm.Email = "demo@example.com";
        welcomePage.Vm.SendCodeCommand.Execute(null);
        Assert.True(Phone.Until(() => signedOutPhone.Screen.Find("CodeInput") is not null));
        Assert.Equal("numeric", signedOutPhone.Screen.Field("CodeInput").InputMode);

        // CustomServerPage & AddHostPage: Url ContentType.
        signedOutPhone.Shell.ShowCustomServer();
        Phone.Settle();
        var customPage = signedOutPhone.Top<CustomServerPage>();
        Assert.Equal("url", signedOutPhone.Screen.Field("ServerInput").InputType);
        signedOutPhone.Shell.Back();
        Phone.Settle();

        signedOutPhone.Shell.ShowAddHost();
        Phone.Settle();
        var addHostPage = signedOutPhone.Top<AddHostPage>();
        Assert.Equal("url", signedOutPhone.Screen.Field("TargetInput").InputType);
    }

    [Fact]
    public async Task Tunnels_empty_excludes_error_usage_shows_updated_at_without_refresh_jump_and_pairing_retries()
    {
        // 1. TunnelsViewModel: IsTunnelsEmpty must be false when HasError is true.
        var failingTunnelsWorkspace = new FailingPlatformWorkspace();
        using var tunnelsVm = new TunnelsViewModel(failingTunnelsWorkspace, new NoopNavigator());
        Assert.True(Phone.Until(() => !tunnelsVm.IsLoading && tunnelsVm.HasError));
        Assert.False(tunnelsVm.IsTunnelsEmpty);

        // 2. UsageViewModel & UsagePage: UpdatedAtLabel is displayed and refresh does not re-show skeleton placeholder.
        using var phone = new Phone();
        phone.Shell.ShowUsage();
        Phone.Settle();
        var usagePage = phone.Top<UsagePage>();
        var usageVm = (UsageViewModel)usagePage.Model();
        Assert.True(Phone.Until(() => !usageVm.IsLoading && usageVm.HasAgents));
        Assert.True(usageVm.HasUpdatedAt);
        Assert.Contains(usageVm.UpdatedAtText, usageVm.UpdatedAtLabel, StringComparison.Ordinal);
        Assert.True(phone.Screen.Find("UsageUpdatedAtText") is not null);
        Assert.False(usageVm.ShowLoadingPlaceholder);

        // 3. PairingViewModel: failed attempt shows RetryButton and RetryCommand restarts pairing to success.
        var pairingWorkspace = new RetryingPairingWorkspace();
        var navigator = new NoopNavigator();
        var targetHost = pairingWorkspace.Hosts[0];
        using var pairingVm = new PairingViewModel(targetHost, pairingWorkspace, navigator);
        var pairingPage = new PairingPage { Vm = pairingVm };
        using var pairingScreen = new Screen(pairingPage);

        pairingWorkspace.CurrentAttemptCompletion!.SetResult(PairingOutcome.Unreachable);
        Assert.True(Phone.Until(() => pairingVm.HasFailed && pairingVm.CanRetry && pairingScreen.Find("RetryButton") is not null));
        Assert.Equal(1, pairingWorkspace.PairingAttempts);

        pairingScreen.TapWhenReady("RetryButton");
        Assert.Equal(2, pairingWorkspace.PairingAttempts);
        Assert.True(pairingVm.IsWaiting);
        Assert.False(pairingVm.HasFailed);
        pairingWorkspace.CurrentAttemptCode!.SetResult("123456");
        Assert.True(Phone.Until(() => pairingVm.Code == "123 456"));
        pairingWorkspace.CurrentAttemptCompletion!.SetResult(PairingOutcome.Paired);
        Assert.True(Phone.Until(() => navigator.BackCalls == 1));
    }

    [Fact]
    public void Settings_language_switcher_updates_live_persists_atomically_and_resets_cleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-prefs-" + Guid.NewGuid().ToString("N"));
        try
        {
            MobilePreferences.Current.Load(tempDir);
            using var phone = new Phone();
            phone.Shell.ShowSettings();
            Phone.Settle();

            var settingsPage = phone.Top<SettingsPage>();
            var settingsVm = (SettingsViewModel)settingsPage.Model();
            var langSegmented = phone.Screen.Part<MSegmented>("LanguageSegmented");
            Assert.Equal(3, settingsVm.LanguageLabels.Count);
            Assert.Equal(0, langSegmented.SelectedIndex);

            // Switch to English -> ArcLanguage updates live, localized resources switch, prefs persisted atomically with no .tmp residue.
            settingsVm.SelectedLanguageIndex = (int)MobileLanguageMode.EnUS;
            Phone.Pump();
            Assert.Equal(MobileLanguageMode.EnUS, MobilePreferences.Current.LanguageMode);
            Assert.Equal("en-US", MobileLanguage.Current);
            Assert.Equal("Language", MobileLangResources.Get(MobileLangResourceKind.SettingsLanguage));
            Assert.Equal("System", settingsVm.LanguageLabels[0]);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            // Reload from disk preserves EnUS.
            MobilePreferences.Current.Load(tempDir);
            Assert.Equal(MobileLanguageMode.EnUS, MobilePreferences.Current.LanguageMode);
            Assert.Equal("en-US", MobileLanguage.Current);

            // Switch back to Simplified Chinese.
            settingsVm.SelectedLanguageIndex = (int)MobileLanguageMode.ZhCN;
            Phone.Pump();
            Assert.Equal("zh-CN", MobileLanguage.Current);
            Assert.Equal("语言", MobileLangResources.Get(MobileLangResourceKind.SettingsLanguage));

            // ResetDefaults returns LanguageMode to System.
            settingsVm.ResetDefaultsCommand.Execute(null);
            Phone.Pump();
            Assert.Equal(MobileLanguageMode.System, MobilePreferences.Current.LanguageMode);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MobileUpdater_shows_permission_guidance_when_platform_install_returns_false()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-mobile-upd-perm-" + Guid.NewGuid().ToString("N"));
        try
        {
            var payload = "PK\x03\x04 fake apk bytes"u8.ToArray();
            var platform = new ToggleInstallPlatform("1.3.1120", dir) { AllowInstall = false };
            var asset = new UpdateAsset
            {
                Name = "Octopus-1.4.1124-android.apk",
                Url = "https://octopus.example/Octopus-1.4.1124-android.apk",
                Size = payload.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(payload)),
            };
            var manifest = new UpdateManifest { Version = "1.4.1124" };
            manifest.Assets["android"] = asset;
            var offer = new UpdateOffer(AppVersion.Parse("1.4.1124"), manifest, asset);
            var updater = new MobileUpdater(
                platform,
                new StaticUpdateFeed(offer),
                new UpdateDownloader(new HttpClient(new StaticBytesHandler(payload))),
                _ => { });

            updater.ActCommand.Execute(null);
            Assert.True(Phone.Until(() => updater.State == MobileUpdateState.Available));

            updater.ActCommand.Execute(null);
            Assert.True(Phone.Until(() => updater.State == MobileUpdateState.Ready));
            Assert.True(updater.NeedsInstallPermission);
            var expectedHint = MobileLangResources.Get(MobileLangResourceKind.UpdateInstallPermissionNeeded);
            Assert.Equal(expectedHint, updater.StatusText);
            Assert.Equal(expectedHint, updater.BannerSubtitle);

            // Once permission is granted and user taps Install again, NeedsInstallPermission clears.
            platform.AllowInstall = true;
            updater.ActCommand.Execute(null);
            Assert.Equal(MobileUpdateState.Ready, updater.State);
            Assert.False(updater.NeedsInstallPermission);
            Assert.NotEqual(expectedHint, updater.StatusText);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Localization_catalog_and_xlf_files_are_100_percent_aligned_with_consistent_terminology()
    {
        var locDir = Path.Combine(FindRepoRoot(), "src", "Octopus.Mobile", "Localization");
        var ns = XNamespace.Get("urn:oasis:names:tc:xliff:document:2.0");

        var enDoc = XDocument.Load(Path.Combine(locDir, "en-US.xlf"));
        var zhDoc = XDocument.Load(Path.Combine(locDir, "zh-CN.xlf"));

        var enUnits = enDoc.Descendants(ns + "unit")
            .ToDictionary(u => u.Attribute("id")!.Value, u => u.Descendants(ns + "source").Single().Value);
        var zhUnits = zhDoc.Descendants(ns + "unit")
            .ToDictionary(u => u.Attribute("id")!.Value, u => (
                Source: u.Descendants(ns + "source").Single().Value,
                Target: u.Descendants(ns + "target").Single().Value));
        var enumNames = Enum.GetNames<MobileLangResourceKind>().ToHashSet(StringComparer.Ordinal);

        Assert.Equal(enumNames.Count, enUnits.Count);
        Assert.Equal(enumNames.Count, zhUnits.Count);
        Assert.Empty(enumNames.Except(enUnits.Keys));
        Assert.Empty(enUnits.Keys.Except(enumNames));
        Assert.Empty(enumNames.Except(zhUnits.Keys));
        Assert.Empty(zhUnits.Keys.Except(enumNames));

        foreach (var (id, enSource) in enUnits)
        {
            Assert.False(string.IsNullOrWhiteSpace(enSource), $"Empty en-US source for {id}");
            Assert.Equal(enSource, zhUnits[id].Source);
            Assert.False(string.IsNullOrWhiteSpace(zhUnits[id].Target), $"Empty zh-CN target for {id}");
        }

        // Terminology & punctuation checks.
        Assert.Contains("电脑", zhUnits[nameof(MobileLangResourceKind.HostEmpty)].Target, StringComparison.Ordinal);
        Assert.EndsWith("。", zhUnits[nameof(MobileLangResourceKind.UsageNoHost)].Target, StringComparison.Ordinal);
        Assert.EndsWith("。", zhUnits[nameof(MobileLangResourceKind.DesktopSettingsNoHost)].Target, StringComparison.Ordinal);
        Assert.EndsWith("。", zhUnits[nameof(MobileLangResourceKind.TunnelsNoHost)].Target, StringComparison.Ordinal);
    }

    [Fact]
    public void Platform_layer_hardening_guards_are_present_in_ios_and_android_sources()
    {
        var repo = FindRepoRoot();

        var keychain = File.ReadAllText(Path.Combine(repo, "src", "Octopus.Mobile.iOS", "KeychainMobileStore.cs"));
        var updateIdx = keychain.IndexOf("SecKeyChain.Update", StringComparison.Ordinal);
        var addIdx = keychain.IndexOf("SecKeyChain.Add", StringComparison.Ordinal);
        Assert.True(updateIdx > 0 && addIdx > updateIdx, "KeychainMobileStore must attempt SecKeyChain.Update before SecKeyChain.Add.");

        var iosAuth = File.ReadAllText(Path.Combine(repo, "src", "Octopus.Mobile.iOS", "IosAuth.cs"));
        Assert.Contains("reg.Dispose();", iosAuth, StringComparison.Ordinal);

        var iosVoice = File.ReadAllText(Path.Combine(repo, "src", "Octopus.Mobile.iOS", "IosVoice.cs"));
        Assert.Equal(2, CountOccurrences(iosVoice, "public async Task PrepareAsync(CancellationToken cancellationToken)"));

        var qrScanner = File.ReadAllText(Path.Combine(repo, "src", "Octopus.Mobile.Android", "QrScannerActivity.cs"));
        Assert.DoesNotContain("ScreenOrientation.Portrait", qrScanner, StringComparison.Ordinal);
        Assert.Contains("GetRelativeCameraRotationDegrees", qrScanner, StringComparison.Ordinal);

        var netConfig = XDocument.Load(Path.Combine(repo, "src", "Octopus.Mobile.Android", "Resources", "xml", "network_security_config.xml"));
        var baseConfig = netConfig.Root!.Element("base-config")!;
        Assert.Equal("false", baseConfig.Attribute("cleartextTrafficPermitted")?.Value);
        var domainConfig = netConfig.Root.Element("domain-config")!;
        Assert.Equal("true", domainConfig.Attribute("cleartextTrafficPermitted")?.Value);
        Assert.Contains(domainConfig.Elements("domain"), d => d.Value == "localhost");
    }

    [Fact]
    public void The_system_bars_follow_the_chosen_theme()
    {
        var previousBridge = MobileHost.PlatformBridge;
        var bars = new FakeSystemBars();
        try
        {
            using var phone = new Phone();
            using var bridge = new MobilePlatformBridge(systemBars: bars);
            MobileHost.PlatformBridge = bridge;

            MobilePreferences.Current.ThemeMode = MobileThemeMode.Dark;
            Phone.Pump();
            Assert.Equal((SystemBarStyle.LightContent, SystemBarStyle.LightContent), (bars.StatusBarStyle, bars.NavigationBarStyle));

            MobilePreferences.Current.ThemeMode = MobileThemeMode.Light;
            Phone.Pump();
            Assert.Equal((SystemBarStyle.DarkContent, SystemBarStyle.DarkContent), (bars.StatusBarStyle, bars.NavigationBarStyle));
        }
        finally
        {
            MobileHost.PlatformBridge = previousBridge;
            MobilePreferences.Current.ThemeMode = MobileThemeMode.System;
        }
    }

    private sealed class FakeSystemBars : ISystemBarsService
    {
        public SystemBarStyle StatusBarStyle { get; private set; }
        public SystemBarStyle NavigationBarStyle { get; private set; }
        public void SetStatusBarStyle(SystemBarStyle style) => StatusBarStyle = style;
        public void SetNavigationBarStyle(SystemBarStyle style) => NavigationBarStyle = style;
    }

    private static int CountOccurrences(string text, string pattern)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }
        return count;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Usage_refresh_spins_until_the_request_finishes(bool fail)
    {
        var workspace = new PendingUsageWorkspace();
        using var vm = new UsageViewModel(workspace, new NoopNavigator());
        using var screen = new Screen(new UsagePage { Vm = vm });
        const string button = "UsageRefreshButton";
        Assert.True(vm.HasAgents);
        Assert.Empty(screen.Get(button).WithClass("spinner"));
        screen.TapWhenReady(button);
        Assert.True(Phone.Until(() => vm.IsLoading && screen.Get(button).IsDisabled));
        Assert.Single(screen.Get(button).WithClass("spinner"));
        Assert.False(vm.ShowLoadingPlaceholder);
        Phone.Settle();
        Assert.True(screen.Host.Pipeline.HasRunningAnimations);

        if (fail) workspace.Pending.SetException(new IOException("Refresh failed"));
        else workspace.Pending.SetResult(RemoteUsageSummary.Empty);
        Assert.True(Phone.Until(() => !vm.IsLoading && !screen.Get(button).WithClass("spinner").Any()));
        Assert.Equal(fail, vm.HasError);
        Assert.True(Phone.Until(() => !screen.Get(button).IsDisabled));
        Assert.True(Phone.Until(() => !screen.Host.Pipeline.HasRunningAnimations));
        screen.TapWhenReady(button);
        Assert.Equal(2, workspace.RefreshCount);
    }

    private sealed class PendingUsageWorkspace : DelegatingWorkspace, IRemoteWorkspace
    {
        public int RefreshCount { get; private set; }
        public TaskCompletionSource<RemoteUsageSummary> Pending { get; } = new();

        public Task<RemoteUsageSummary> GetUsageSummaryAsync(RemoteHost host, bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            if (!forceRefresh) return Inner.GetUsageSummaryAsync(host, forceRefresh, cancellationToken);
            RefreshCount++;
            return Pending.Task;
        }
    }

    private abstract class DelegatingWorkspace : IRemoteWorkspace
    {
        protected readonly DemoWorkspace Inner = new();

        public ObservableCollection<RemoteHost> Hosts => Inner.Hosts;
        public ObservableCollection<AccountDevice> OtherDevices => Inner.OtherDevices;
        public bool MirrorsTerminals => Inner.MirrorsTerminals;
        public virtual CoWorkIntegrationStatus? CachedCoWorkStatus => Inner.CachedCoWorkStatus;

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Inner.AccessWithPasswordAsync(host, password, cancellationToken);
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            Inner.CreateSessionAsync(project, request, cancellationToken);
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => Inner.OpenTerminal(session);
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Inner.ClaimSizeAsync(session, columns, rows);
        public Task ReleaseSizeAsync(RemoteSession session) => Inner.ReleaseSizeAsync(session);
        public virtual PairingAttempt BeginPairing(RemoteHost host) => Inner.BeginPairing(host);
        public PairingAttempt AddHost(string target) => Inner.AddHost(target);
        public Task RefreshAsync() => Inner.RefreshAsync();

        public virtual Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default) =>
            Inner.GetCoWorkStatusAsync(cancellationToken);
        public virtual Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default) =>
            Inner.GetCoWorkTeamsAsync(cancellationToken);
        public virtual Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
            string teamId,
            CancellationToken cancellationToken = default) =>
            Inner.SelectCoWorkTeamAsync(teamId, cancellationToken);
        public virtual Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default) =>
            Inner.GetCoWorkRechargeOptionsAsync(cancellationToken);
        public virtual Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            Inner.ListTunnelsAsync(host, cancellationToken);
        public virtual Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            Inner.ListSshHostsAsync(host, cancellationToken);
    }

    private sealed class FailingWalletWorkspace : DelegatingWorkspace
    {
        public Exception? FailNextStatus { get; set; }
        public Exception? FailNextSelectTeam { get; set; }
        public TaskCompletionSource<CoWorkIntegrationStatus?>? PendingStatus { get; set; }
        public override CoWorkIntegrationStatus? CachedCoWorkStatus => FailNextStatus is not null ? null : base.CachedCoWorkStatus;

        public override Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default)
        {
            if (PendingStatus is { } pending) return pending.Task;
            if (FailNextStatus is { } ex) return Task.FromException<CoWorkIntegrationStatus?>(ex);
            return base.GetCoWorkStatusAsync(cancellationToken);
        }

        public override Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
            string teamId,
            CancellationToken cancellationToken = default)
        {
            if (FailNextSelectTeam is { } ex)
            {
                return Task.FromException<(bool, string?, string?, string?)>(ex);
            }
            return base.SelectCoWorkTeamAsync(teamId, cancellationToken);
        }
    }

    private sealed class FailingPlatformWorkspace : DelegatingWorkspace
    {
        public override Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<RemoteTunnel>>(new IOException("tunnel rpc failed"));
    }

    private sealed class RetryingPairingWorkspace : DelegatingWorkspace
    {
        public int PairingAttempts { get; private set; }
        public TaskCompletionSource<string>? CurrentAttemptCode { get; private set; }
        public TaskCompletionSource<PairingOutcome>? CurrentAttemptCompletion { get; private set; }

        public override PairingAttempt BeginPairing(RemoteHost host)
        {
            PairingAttempts++;
            CurrentAttemptCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            CurrentAttemptCompletion = new TaskCompletionSource<PairingOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            return new PairingAttempt(CurrentAttemptCode.Task, CurrentAttemptCompletion.Task, () => CurrentAttemptCompletion.TrySetResult(PairingOutcome.Cancelled));
        }
    }

    private sealed class ToggleInstallPlatform(string version, string folder) : IMobileUpdatePlatform
    {
        public bool AllowInstall { get; set; }
        public string Target => "android";
        public string? InstalledVersion => version;
        public string DownloadDirectory => folder;
        public bool Install(string package) => AllowInstall;
    }

    private sealed class StaticUpdateFeed(UpdateOffer offer) : IUpdateFeed
    {
        public Task<UpdateOffer?> FindAsync(AppVersion floor, UpdateChannel channel, string target, CancellationToken cancellationToken) =>
            Task.FromResult<UpdateOffer?>(offer);
    }

    private sealed class StaticBytesHandler(byte[] content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
    }

    private sealed class NoopNavigator : INavigator
    {
        public int BackCalls { get; private set; }
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() => BackCalls++;
    }

    [Fact]
    public void Badge_without_tint_uses_theme_foreground_and_touch_targets_meet_minimums_across_light_and_dark()
    {
        var preferences = MobilePreferences.Current;
        var previous = preferences.ThemeMode;
        try
        {
            preferences.ThemeMode = MobileThemeMode.Light;
            using var screen = new Screen(new Div
            {
                Class = "v",
                Children =
                [
                    new Div { Class = "badge", Children = [new Text("A")] },
                    new Div { Class = "badge tinted", Style = "background: indigo;", Children = [new Text("B")] },
                    new Div { Class = "childrenToggleBtn" },
                    new Div { Class = "projectPlusBtn" },
                    new Div { Class = "projectChevronBtn" },
                    new Div { Class = "chipBtn" },
                ],
            }, 360, 500);
            var white = Color.FromRgb(255, 255, 255);
            Assert.NotEqual(white, screen.FindText("A")?.ComputedStyle?.Color.Value);
            Assert.Equal(white, screen.FindText("B")?.ComputedStyle?.Color.Value);
            foreach (var mode in new[] { MobileThemeMode.Light, MobileThemeMode.Dark })
            {
                preferences.ThemeMode = mode;
                Phone.Pump();
                foreach (var name in new[] { "childrenToggleBtn", "projectPlusBtn", "projectChevronBtn" })
                {
                    var box = Assert.Single(screen.Root.WithClass(name)).BoundingRect;
                    Assert.True(box is { Width: >= 44, Height: >= 44 }, $"{name}: {box}");
                }
                Assert.True(Assert.Single(screen.Root.WithClass("chipBtn")).BoundingRect.Height >= 40);
            }
        }
        finally
        {
            preferences.ThemeMode = previous;
        }
    }

    [Fact]
    public void Mobile_startup_theme_halves_arc_and_mobile_component_corners_and_preserves_them_across_theme_switches()
    {
        using var phone = new Phone();
        var preferences = MobilePreferences.Current;
        var previous = preferences.ThemeMode;
        try
        {
            foreach (var mode in new[] { MobileThemeMode.System, MobileThemeMode.Dark, MobileThemeMode.Light })
            {
                preferences.ThemeMode = mode;
                Phone.Pump();
                var state = ArcThemeManager.Peek();
                Assert.Equal(0.5, state.CornerFactor);
                var tokens = state.ResolveTokens();
                var original = (state with { CornerFactor = 1 }).ResolveTokens();
                Assert.Equal(original.RadiusPanel / 2, tokens.RadiusPanel);
                Assert.Equal(original.RadiusControl / 2, tokens.RadiusControl);
                Assert.Equal(original.RadiusSurface / 2, tokens.RadiusSurface);
                Assert.Equal(original.RadiusPill, tokens.RadiusPill);
            }
        }
        finally
        {
            preferences.ThemeMode = previous;
        }
    }
}
