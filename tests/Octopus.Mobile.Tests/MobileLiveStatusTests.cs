using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Unit tests for Phase 5 Step 5A cross-platform live status capsule coordinator
/// (Android 16 Live Updates / Xiaomi Super Island Path A, iOS Live Activities).
/// </summary>
public sealed class MobileLiveStatusTests
{
    private sealed class RecordingLiveStatusPlatform : IMobileLiveStatusPlatform
    {
        public bool IsSupported { get; set; } = true;
        public ConcurrentQueue<MobileLiveStatusSnapshot> Updates { get; } = new();
        public int ClearCount => Volatile.Read(ref _clearCount);
        private int _clearCount;

        public void Update(MobileLiveStatusSnapshot snapshot) => Updates.Enqueue(snapshot);

        public void Clear() => Interlocked.Increment(ref _clearCount);
    }

    private sealed class UtcManualClock(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void SetUtcNow(DateTimeOffset value) => _utcNow = value;
    }

    private sealed class TestWorkspace : IRemoteWorkspace
    {
        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;

        public event Action<BackgroundSessionActivityEvent>? BackgroundActivityChanged;

        public void EmitActivity(BackgroundSessionActivityEvent evt) => BackgroundActivityChanged?.Invoke(evt);

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessOutcome.Granted);

        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
            new DemoTerminalFactory(() => new DemoTerminalConnection("ready\r\n$ ", _ => null));

        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
    }

    [Fact]
    public void LiveStatusCoordinator_tracks_running_approval_error_and_auto_clears_after_completed_linger()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            var workspace = new TestWorkspace();
            var host = new RemoteHost("h1", "MacBook Pro", HostLink.Lan, isPaired: true);
            var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
            var session = new RemoteSession(project, "s1", SessionKind.Agent, "BuildFix") { Activity = SessionActivity.Idle };
            project.Sessions.Add(session);
            host.Projects.Add(project);
            workspace.Hosts.Add(host);

            var platform = new RecordingLiveStatusPlatform();
            using var coordinator = new LiveStatusCoordinator(
                workspace,
                platform,
                completedLinger: TimeSpan.FromMilliseconds(40));

            // 1. Idle -> nothing posted.
            coordinator.RefreshFromWorkspace(0);
            Assert.Empty(platform.Updates);

            // 2. Running -> Running stage, indeterminate progress, non-empty short chip.
            session.Activity = SessionActivity.Working;
            coordinator.RefreshFromWorkspace(0);
            var running = Assert.Single(platform.Updates);
            Assert.Equal(MobileLiveStatusStage.Running, running.Stage);
            Assert.Equal(1, running.RunningCount);
            Assert.True(running.IsIndeterminate);
            Assert.False(string.IsNullOrWhiteSpace(running.ShortChipText));
            Assert.StartsWith("octopus://", running.DeepLinkUri, StringComparison.Ordinal);

            // 3. Pending approval arrives -> escalates to WaitingApproval.
            session.Activity = SessionActivity.Waiting;
            coordinator.RefreshFromWorkspace(1);
            var approval = platform.Updates.Last();
            Assert.Equal(MobileLiveStatusStage.WaitingApproval, approval.Stage);
            Assert.Equal(1, approval.PendingApprovalCount);
            Assert.False(approval.IsIndeterminate);

            // 4. Error -> Error stage.
            session.Activity = SessionActivity.Error;
            coordinator.RefreshFromWorkspace(0);
            var error = platform.Updates.Last();
            Assert.Equal(MobileLiveStatusStage.Error, error.Stage);
            Assert.Equal(1, error.ErrorCount);

            // 5. All tasks finish -> brief Completed stage, then auto-clears after linger.
            session.Activity = SessionActivity.Idle;
            coordinator.RefreshFromWorkspace(0);
            var completed = platform.Updates.Last();
            Assert.Equal(MobileLiveStatusStage.Completed, completed.Stage);
            Assert.Equal(100, completed.ProgressPercent);

            Assert.True(WaitUntil(() => platform.ClearCount >= 1));
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [Fact]
    public void LiveStatusCoordinator_respects_tiers_quiet_hours_and_per_host_mute_and_sanitizes_secrets()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            var workspace = new TestWorkspace();
            var host1 = new RemoteHost("h1", "Mac sk-1234567890abcdef", HostLink.Lan, isPaired: true);
            var project1 = new RemoteProject(host1, "p1", "App", "~/app");
            var session1 = new RemoteSession(project1, "s1", SessionKind.Agent, "Worker") { Activity = SessionActivity.Working };
            project1.Sessions.Add(session1);
            host1.Projects.Add(project1);
            workspace.Hosts.Add(host1);

            var host2 = new RemoteHost("h2", "Cloud", HostLink.Relay, isPaired: true);
            var project2 = new RemoteProject(host2, "p2", "Api", "~/api");
            var session2 = new RemoteSession(project2, "s2", SessionKind.Agent, "ApiBot") { Activity = SessionActivity.Working };
            project2.Sessions.Add(session2);
            host2.Projects.Add(project2);
            workspace.Hosts.Add(host2);

            var clock = new UtcManualClock(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero));
            var platform = new RecordingLiveStatusPlatform();
            using var coordinator = new LiveStatusCoordinator(
                workspace,
                platform,
                completedLinger: TimeSpan.FromMilliseconds(20),
                timeProvider: clock);

            // 1. Secret token shapes in host names are redacted on lock-screen capsules.
            coordinator.RefreshFromWorkspace(0);
            var first = Assert.Single(platform.Updates);
            Assert.Equal(2, first.RunningCount);
            Assert.DoesNotContain("sk-1234567890abcdef", first.Subtitle, StringComparison.Ordinal);

            // 2. Per-host mute excludes host1, leaving only host2's running count.
            MobilePreferences.Current.SetHostNotificationMuted("h1", true);
            var afterMute = platform.Updates.Last();
            Assert.Equal(1, afterMute.RunningCount);

            // 3. ActionRequiredOnly suppresses pure Running capsules -> clears.
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.ActionRequiredOnly;
            Assert.True(platform.ClearCount >= 1);

            // 4. WaitingApproval still surfaces under ActionRequiredOnly.
            session2.Activity = SessionActivity.Waiting;
            coordinator.RefreshFromWorkspace(1);
            Assert.Equal(MobileLiveStatusStage.WaitingApproval, platform.Updates.Last().Stage);

            // 5. QuietHours clears active capsule immediately during night window.
            var clearsBeforeQuiet = platform.ClearCount;
            clock.SetUtcNow(new DateTimeOffset(2026, 6, 1, 23, 30, 0, TimeSpan.Zero));
            MobilePreferences.Current.QuietHoursEnabled = true;
            Assert.True(platform.ClearCount > clearsBeforeQuiet);

            // 6. Silent tier suppresses everything even outside quiet hours.
            MobilePreferences.Current.QuietHoursEnabled = false;
            MobilePreferences.Current.NotificationTier = MobileNotificationTier.Silent;
            var countBeforeSilent = platform.Updates.Count;
            coordinator.RefreshFromWorkspace(1);
            Assert.Equal(countBeforeSilent, platform.Updates.Count);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    private static bool WaitUntil(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            Thread.Sleep(15);
        }
        return predicate();
    }
}
