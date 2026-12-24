using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android Path A live status platform:
/// uses Android 16 (API 36+) native promoted ongoing <see cref="Notification.ProgressStyle"/> (automatically mapped by
/// Xiaomi HyperOS 3 Super Island, Pixel Live Updates, and Samsung Now Bar without vendor whitelist gates),
/// and degrades smoothly to an ongoing lock-screen progress notification on Android &lt; 16.
/// </summary>
internal sealed class AndroidLiveStatusPlatform : IMobileLiveStatusPlatform
{
    public const string LiveStatusChannelId = "octopus_live_status";
    private const string LiveStatusTag = "octopus_live_status";
    private const int LiveStatusNotificationId = 0x4F435401;
    private const string ExtraRequestPromotedOngoing = "android.requestPromotedOngoing";

    private readonly Context _context;
    private volatile bool _channelCreated;

    public AndroidLiveStatusPlatform(Context context)
    {
        _context = context.ApplicationContext ?? context;
        EnsureChannel();
    }

    public bool IsSupported => true;

    public void Update(MobileLiveStatusSnapshot snapshot)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33)
                && ContextCompat.CheckSelfPermission(_context, global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                return;
            }

            var compatManager = NotificationManagerCompat.From(_context);
            if (compatManager is null || !compatManager.AreNotificationsEnabled()) return;

            EnsureChannel();

            var pendingIntent = BuildDeepLinkIntent(snapshot.DeepLinkUri);
            var isOngoing = snapshot.Stage is MobileLiveStatusStage.Running or MobileLiveStatusStage.WaitingApproval;

            if (OperatingSystem.IsAndroidVersionAtLeast(36)
                && _context.GetSystemService(Context.NotificationService) is NotificationManager nativeManager)
            {
                var built = BuildAndroid16LiveUpdate(snapshot, pendingIntent, isOngoing);
                nativeManager.Notify(LiveStatusTag, LiveStatusNotificationId, built);
                return;
            }

            var fallback = BuildCompatOngoingNotification(snapshot, pendingIntent, isOngoing);
            if (fallback is not null)
            {
                compatManager.Notify(LiveStatusTag, LiveStatusNotificationId, fallback);
            }
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"Android live status update failed: {ex.Message}");
        }
    }

    public void Clear()
    {
        try
        {
            NotificationManagerCompat.From(_context)?.Cancel(LiveStatusTag, LiveStatusNotificationId);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"Android live status clear failed: {ex.Message}");
        }
    }

    [global::System.Runtime.Versioning.SupportedOSPlatform("android36.0")]
    private Notification BuildAndroid16LiveUpdate(
        MobileLiveStatusSnapshot snapshot,
        PendingIntent? pendingIntent,
        bool isOngoing)
    {
        var accentColor = StageColorArgb(snapshot.Stage);

        var progressStyle = new Notification.ProgressStyle()
            .SetStyledByProgress(true)
            .SetProgressIndeterminate(snapshot.IsIndeterminate)
            .SetProgress(Math.Clamp(snapshot.ProgressPercent, 0, 100));

        // 3 logical segments: execution (0-60), approval gate (60-85), completion (85-100).
        progressStyle.SetProgressSegments(
        [
            new Notification.ProgressStyle.Segment(60).SetColor(Color.ParseColor("#38BDF8")),
            new Notification.ProgressStyle.Segment(25).SetColor(Color.ParseColor("#F59E0B")),
            new Notification.ProgressStyle.Segment(15).SetColor(Color.ParseColor("#22C55E")),
        ]);

        var extras = new Bundle();
        extras.PutBoolean(ExtraRequestPromotedOngoing, true);

        var builder = new Notification.Builder(_context, LiveStatusChannelId)
            .SetSmallIcon(Resource.Drawable.ic_stat_octopus)
            .SetContentTitle(snapshot.Headline)
            .SetContentText(snapshot.Subtitle)
            .SetShortCriticalText(snapshot.ShortChipText)
            .SetColor(accentColor)
            .SetOngoing(isOngoing)
            .SetAutoCancel(!isOngoing)
            .SetOnlyAlertOnce(true)
            .SetCategory(Notification.CategoryProgress)
            .SetVisibility(NotificationVisibility.Private)
            .SetWhen(snapshot.StartedAtUtc.ToUnixTimeMilliseconds())
            .SetShowWhen(true)
            .SetUsesChronometer(isOngoing)
            .SetStyle(progressStyle)
            .AddExtras(extras);

        if (pendingIntent is not null)
        {
            builder.SetContentIntent(pendingIntent);
        }

        return builder.Build();
    }

    private Notification? BuildCompatOngoingNotification(
        MobileLiveStatusSnapshot snapshot,
        PendingIntent? pendingIntent,
        bool isOngoing)
    {
        var builder = new NotificationCompat.Builder(_context, LiveStatusChannelId);
        builder.SetSmallIcon(Resource.Drawable.ic_stat_octopus);
        builder.SetContentTitle(snapshot.Headline);
        builder.SetContentText(snapshot.Subtitle);
        builder.SetColor(StageColorArgb(snapshot.Stage));
        builder.SetOngoing(isOngoing);
        builder.SetAutoCancel(!isOngoing);
        builder.SetOnlyAlertOnce(true);
        builder.SetSilent(true);
        builder.SetCategory(NotificationCompat.CategoryProgress);
        builder.SetPriority(snapshot.Stage == MobileLiveStatusStage.WaitingApproval
            ? NotificationCompat.PriorityHigh
            : NotificationCompat.PriorityLow);
        builder.SetVisibility(NotificationCompat.VisibilityPrivate);
        builder.SetWhen(snapshot.StartedAtUtc.ToUnixTimeMilliseconds());
        builder.SetShowWhen(true);
        builder.SetUsesChronometer(isOngoing);
        builder.SetProgress(100, Math.Clamp(snapshot.ProgressPercent, 0, 100), snapshot.IsIndeterminate);

        if (pendingIntent is not null)
        {
            builder.SetContentIntent(pendingIntent);
        }

        return builder.Build();
    }

    private PendingIntent? BuildDeepLinkIntent(string deepLinkUri)
    {
        var intent = new Intent(_context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);
        intent.SetData(global::Android.Net.Uri.Parse(deepLinkUri));
        intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);

        return PendingIntent.GetActivity(
            _context,
            LiveStatusNotificationId,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    private static int StageColorArgb(MobileLiveStatusStage stage) => stage switch
    {
        MobileLiveStatusStage.WaitingApproval => Color.ParseColor("#F59E0B").ToArgb(),
        MobileLiveStatusStage.Error => Color.ParseColor("#EF4444").ToArgb(),
        MobileLiveStatusStage.Completed => Color.ParseColor("#22C55E").ToArgb(),
        _ => Color.ParseColor("#38BDF8").ToArgb(),
    };

    private void EnsureChannel()
    {
        if (_channelCreated || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        try
        {
            if (_context.GetSystemService(Context.NotificationService) is not NotificationManager manager) return;

            var channel = new NotificationChannel(LiveStatusChannelId, "Live agent activity", NotificationImportance.Default)
            {
                Description = "Ongoing status capsule for active remote agents and pending approvals",
            };
            channel.SetSound(null, null);
            channel.EnableVibration(false);
            channel.SetShowBadge(false);

            manager.CreateNotificationChannel(channel);
            _channelCreated = true;
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"Failed to create Android live status channel: {ex.Message}");
        }
    }
}
