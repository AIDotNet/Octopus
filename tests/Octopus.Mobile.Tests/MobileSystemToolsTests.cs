using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for cross-platform system tools:
/// v2 widget snapshots, voice/scan/tab deep links, dynamic shortcut targets, and Settings pinning/tile commands.
/// </summary>
public sealed class MobileSystemToolsTests
{
    private sealed class CapturingNavigator : INavigator
    {
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowProject(RemoteProject project) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFirst() { }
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
        public void ShowSettings() { }
        public void Back() { }
    }

    private sealed class RecordingSystemToolsPlatform : IMobileSystemToolsPlatform
    {
        public bool SupportsSettingsSection { get; set; } = true;
        public bool CanPinWidgets { get; set; } = true;
        public bool CanAddControlTiles { get; set; } = true;
        public bool SupportsControlCenterGuide { get; set; }
        public MobileSystemToolActionResult PinResult { get; set; } = MobileSystemToolActionResult.Requested;
        public MobileSystemToolActionResult TileResult { get; set; } = MobileSystemToolActionResult.Requested;
        public List<MobileWidgetKind> PinnedWidgets { get; } = [];
        public List<MobileControlTileKind> AddedTiles { get; } = [];
        public List<IReadOnlyList<MobileWidgetQuickTarget>> SyncedShortcuts { get; } = [];
        public int RefreshCount { get; private set; }

        public Task<MobileSystemToolActionResult> RequestPinWidgetAsync(MobileWidgetKind kind, CancellationToken cancellationToken = default)
        {
            PinnedWidgets.Add(kind);
            return Task.FromResult(PinResult);
        }

        public Task<MobileSystemToolActionResult> RequestAddControlTileAsync(MobileControlTileKind kind, CancellationToken cancellationToken = default)
        {
            AddedTiles.Add(kind);
            return Task.FromResult(TileResult);
        }

        public void SyncDynamicShortcuts(IReadOnlyList<MobileWidgetQuickTarget> targets) => SyncedShortcuts.Add(targets);

        public void RefreshSystemTools() => RefreshCount++;
    }

    [Fact]
    public void ShareDispatchDeepLink_roundtrips_voice_mode_and_target()
    {
        var uri = ShareDispatchDeepLink.BuildDispatchUri(
            sharedText: null,
            title: null,
            targetKey: "proj:h1:p1",
            voiceMode: true);

        Assert.Contains("mode=voice", uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.True(ShareDispatchDeepLink.TryParse(uri, out var text, out var title, out var targetKey, out var voiceMode));
        Assert.Equal("", text);
        Assert.Null(title);
        Assert.Equal("proj:h1:p1", targetKey);
        Assert.True(voiceMode);
    }

    [Fact]
    public void LiveStatusCoordinator_persists_v2_widget_snapshot_and_syncs_shortcuts_even_without_live_capsule_support()
    {
        MobilePreferences.Current.ResetToDefaults();
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-tools-test-{Guid.NewGuid():N}");
        var prevStore = MobileHost.WidgetSnapshot;
        var prevTools = MobileHost.SystemTools;
        try
        {
            var store = new JsonMobileWidgetSnapshotStore(tempDir);
            var tools = new RecordingSystemToolsPlatform();
            MobileHost.WidgetSnapshot = store;
            MobileHost.SystemTools = tools;

            var workspace = new DemoWorkspace();
            foreach (var h in workspace.Hosts)
            {
                foreach (var p in h.Projects)
                {
                    foreach (var s in p.Sessions) s.Activity = SessionActivity.Idle;
                }
            }

            var host = workspace.Hosts.First();
            var session = host.Projects.First().Sessions.First();
            session.Activity = SessionActivity.Waiting;

            using var coordinator = new LiveStatusCoordinator(
                workspace,
                NoOpMobileLiveStatusPlatform.Instance,
                completedLinger: TimeSpan.Zero);
            coordinator.RefreshFromWorkspace();

            var loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Equal(MobileWidgetSnapshot.CurrentSchemaVersion, loaded!.SchemaVersion);
            Assert.Equal("waiting_approval", loaded.Stage);
            Assert.True(loaded.OnlineHostCount >= 1);
            Assert.True(loaded.TotalHostCount >= loaded.OnlineHostCount);
            Assert.False(loaded.IsMuted);
            Assert.Equal("octopus://dispatch?mode=voice", loaded.VoiceDispatchDeepLink);
            Assert.Equal("octopus://scan", loaded.ScanDeepLink);
            Assert.NotEmpty(loaded.RecentItems);
            Assert.NotEmpty(loaded.QuickTargets);
            Assert.NotEmpty(tools.SyncedShortcuts);

            // Switching to Silent updates widget snapshot mute state cleanly.
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.Silent;
            coordinator.RefreshFromWorkspace();

            var muted = store.Load();
            Assert.NotNull(muted);
            Assert.True(muted!.IsMuted);
            Assert.Equal("idle", muted.Stage);
        }
        finally
        {
            MobileHost.WidgetSnapshot = prevStore;
            MobileHost.SystemTools = prevTools;
            MobilePreferences.Current.ResetToDefaults();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MobileHost_HandleDeepLink_forwards_scan_bots_and_devices_links()
    {
        MobileHost.ResetDeepLinkDeduplicationForTests();
        List<Uri> received = [];
        void Handler(Uri uri) => received.Add(uri);
        MobileHost.DeepLinkReceived += Handler;
        try
        {
            MobileHost.HandleDeepLink(new Uri("octopus://scan"));
            MobileHost.HandleDeepLink(new Uri("octopus://bots"));
            MobileHost.HandleDeepLink(new Uri("octopus://devices"));

            Assert.Equal(3, received.Count);
            Assert.Equal("scan", received[0].Host);
            Assert.Equal("bots", received[1].Host);
            Assert.Equal("devices", received[2].Host);
        }
        finally
        {
            MobileHost.DeepLinkReceived -= Handler;
            MobileHost.ResetDeepLinkDeduplicationForTests();
        }
    }

    [Fact]
    public async Task SettingsViewModel_pins_widgets_adds_tiles_and_falls_back_to_manual_guide()
    {
        var prevTools = MobileHost.SystemTools;
        try
        {
            var tools = new RecordingSystemToolsPlatform
            {
                PinResult = MobileSystemToolActionResult.ManualGuideNeeded,
                TileResult = MobileSystemToolActionResult.Requested,
            };
            MobileHost.SystemTools = tools;

            var workspace = new DemoWorkspace();
            var account = new DemoAccount();
            var nav = new CapturingNavigator();
            using var vm = new SettingsViewModel(workspace, account, nav);

            List<string> toasts = [];
            vm.ToastRequested += msg => toasts.Add(msg);

            Assert.True(vm.ShowSystemToolsSection);
            Assert.True(vm.CanPinWidgets);
            Assert.True(vm.CanAddControlTiles);

            await vm.PinQuickToolsWidgetCommand.ExecuteAsync(null);
            await vm.PinDashboardWidgetCommand.ExecuteAsync(null);
            await vm.AddDispatchTileCommand.ExecuteAsync(null);
            vm.RefreshSystemToolsCommand.Execute(null);

            Assert.Equal([MobileWidgetKind.QuickTools2x2, MobileWidgetKind.FleetDashboard4x2], tools.PinnedWidgets);
            Assert.Equal([MobileControlTileKind.QuickDispatch], tools.AddedTiles);
            Assert.Equal(1, tools.RefreshCount);
            Assert.Equal(4, toasts.Count);
        }
        finally
        {
            MobileHost.SystemTools = prevTools;
        }
    }
}
