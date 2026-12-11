using System.Collections.Concurrent;
using Octopus.Mobile.Common;
using Octopus.Mobile.Notifications;
using Octopus.Remote.Host;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for Phase 5 Step 5B client &amp; host zero-plaintext cloud push linkage:
/// <see cref="HostPushEventReporter"/> debouncing, <see cref="RemotePushSyncCoordinator"/> preference sync,
/// and headless <see cref="RemotePushPayloadHandler"/> live-capsule + notification rendering.
/// </summary>
public sealed class MobileCloudPushTests
{
    private sealed class RecordingLiveStatus : IMobileLiveStatusPlatform
    {
        public bool IsSupported => true;
        public ConcurrentQueue<MobileLiveStatusSnapshot> Updates { get; } = new();
        public int ClearCount => Volatile.Read(ref _clears);
        private int _clears;

        public void Update(MobileLiveStatusSnapshot snapshot) => Updates.Enqueue(snapshot);
        public void Clear() => Interlocked.Increment(ref _clears);
    }

    private sealed class RecordingNotifications : IMobileNotificationPlatform
    {
        public ConcurrentQueue<MobileLocalNotification> Shown { get; } = new();
        public Task<NotificationPermissionStatus> GetPermissionStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(NotificationPermissionStatus.Granted);
        public Task<NotificationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(NotificationPermissionStatus.Granted);
        public void Show(MobileLocalNotification notification) => Shown.Enqueue(notification);
        public void Cancel(string identifier) { }
        public void CancelAll() { }
    }

    private sealed class FakeTokenProvider : IMobilePushTokenProvider
    {
        public MobilePushTokenSnapshot? Current { get; set; }
        public event Action? TokenChanged;
        public void NotifyChanged() => TokenChanged?.Invoke();
    }

    private sealed class UtcClock(DateTimeOffset nowUtc) : TimeProvider
    {
        private DateTimeOffset _now = nowUtc;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Set(DateTimeOffset value) => _now = value;
    }

    [Fact]
    public async Task HostPushEventReporter_sends_urgent_events_immediately_and_coalesces_live_status()
    {
        ConcurrentQueue<HostNotifyEventPayload> sent = new();
        using var reporter = new HostPushEventReporter(
            "MacBook Pro\r\n",
            (payload, _) =>
            {
                sent.Enqueue(payload);
                return Task.FromResult<HostNotifyEventResult?>(new HostNotifyEventResult(1, 0, true));
            },
            liveStatusDebounce: TimeSpan.FromMilliseconds(30));

        var ct = TestContext.Current.CancellationToken;

        // 1. Urgent approval sends immediately with control chars stripped from host name.
        await reporter.ReportTransitionAsync("approval", "high", runningCount: 1, pendingApprovalCount: 1, errorCount: 0, projectId: "p1", itemId: "s1", entryId: "e1", cancellationToken: ct);
        var urgent = Assert.Single(sent);
        Assert.Equal("MacBook Pro", urgent.HostName);
        Assert.Equal("approval", urgent.EventKind);
        Assert.Equal("high", urgent.Risk);
        Assert.Equal("e1", urgent.EntryId);

        // 2. Burst of live_status changes coalesces into a single final payload.
        reporter.ReportLiveStatus(1, 0, 0);
        reporter.ReportLiveStatus(2, 0, 0);
        reporter.ReportLiveStatus(3, 0, 0);
        await Task.Delay(120, ct);

        Assert.Equal(2, sent.Count);
        var last = sent.Last();
        Assert.Equal("live_status", last.EventKind);
        Assert.Equal(3, last.RunningCount);
    }

    [Fact]
    public async Task RemotePushSyncCoordinator_syncs_preferences_and_deletes_when_disabled()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            var tokenProvider = new FakeTokenProvider
            {
                Current = new MobilePushTokenSnapshot("mipush", "mi-reg-001"),
            };
            List<PushTokenRegistrationPayload> registered = [];
            var deleteCount = 0;

            using var coordinator = new RemotePushSyncCoordinator(
                tokenProvider,
                (payload, _) =>
                {
                    registered.Add(payload);
                    return Task.CompletedTask;
                },
                _ =>
                {
                    deleteCount++;
                    return Task.CompletedTask;
                },
                isSignedIn: () => true);

            MobilePreferences.Current.NotificationTier = MobileNotificationTier.ActionRequiredOnly;
            MobilePreferences.Current.QuietHoursEnabled = true;
            MobilePreferences.Current.QuietHoursStartHour = 22;
            MobilePreferences.Current.QuietHoursEndHour = 7;
            MobilePreferences.Current.SetHostNotificationMuted("host-test", true);

            var ct = TestContext.Current.CancellationToken;
            await coordinator.SyncNowAsync(ct);

            var latest = registered.Last();
            Assert.Equal("mipush", latest.Provider);
            Assert.Equal("mi-reg-001", latest.Token);
            Assert.Equal("action_only", latest.NotificationTier);
            Assert.True(latest.QuietHoursEnabled);
            Assert.Equal(22, latest.QuietHoursStartHour);
            Assert.Equal(7, latest.QuietHoursEndHour);
            Assert.Contains("host-test", latest.MutedHostIds!);

            // Turning master notifications off invokes DELETE /v1/devices/me/push-token.
            MobilePreferences.Current.BackgroundNotificationsEnabled = false;
            await coordinator.SyncNowAsync(ct);
            Assert.True(deleteCount >= 1);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [Fact]
    public async Task RemotePushSyncCoordinator_stays_silent_with_NoOp_token_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        using var coordinator = new RemotePushSyncCoordinator(
            NoOpMobilePushTokenProvider.Instance,
            (_, _) => { calls++; return Task.CompletedTask; },
            _ => { calls++; return Task.CompletedTask; },
            isSignedIn: () => true);

        await coordinator.SyncNowAsync(ct);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void RemotePushPayloadHandler_updates_live_capsule_and_notifications_while_enforcing_policies()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            var live = new RecordingLiveStatus();
            var notif = new RecordingNotifications();
            var clock = new UtcClock(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero));

            // 1. Approval data push updates both live status capsule and alert notification with secret redaction.
            var approvalJson = """
                {
                  "hostId": "h1",
                  "hostName": "Mac sk-1234567890abcdef",
                  "event": "approval",
                  "risk": "high",
                  "runningCount": "2",
                  "pendingApprovalCount": "1",
                  "errorCount": "0",
                  "deepLink": "octopus://session?host=h1&project=p1&item=s1&entry=e1&kind=approval"
                }
                """;
            Assert.True(RemotePushPayloadHandler.HandleJsonPayload(approvalJson, live, notif, clock));

            var capsule = Assert.Single(live.Updates);
            Assert.Equal(MobileLiveStatusStage.WaitingApproval, capsule.Stage);
            Assert.Equal(1, capsule.PendingApprovalCount);
            Assert.DoesNotContain("sk-1234567890abcdef", capsule.Subtitle, StringComparison.Ordinal);

            var alert = Assert.Single(notif.Shown);
            Assert.Equal(MobileNotificationCategory.Approval, alert.Category);
            Assert.Contains("entry=e1", alert.DeepLinkUri, StringComparison.Ordinal);

            // 2. Zero-count live_status clears the capsule without showing an alert banner.
            var clearJson = """{"hostId":"h1","hostName":"Mac","event":"live_status","runningCount":"0","pendingApprovalCount":"0","errorCount":"0","deepLink":"octopus://activity"}""";
            Assert.True(RemotePushPayloadHandler.HandleJsonPayload(clearJson, live, notif, clock));
            Assert.Equal(1, live.ClearCount);
            Assert.Single(notif.Shown);

            // 3. Muted host is suppressed and clears capsule.
            MobilePreferences.Current.SetHostNotificationMuted("h1", true);
            Assert.False(RemotePushPayloadHandler.HandleJsonPayload(approvalJson, live, notif, clock));
            Assert.Equal(2, live.ClearCount);
            Assert.Single(notif.Shown);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }
}
