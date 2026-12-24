using Android.Content;
using Android.Service.QuickSettings;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

internal static class AndroidTileHelper
{
    public static void LaunchDeepLink(TileService service, string deepLinkUri, int requestCode)
    {
        var intent = new Intent(service, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);
        intent.SetData(global::Android.Net.Uri.Parse(deepLinkUri));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);

        void Open()
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                var pending = PendingIntent.GetActivity(
                    service,
                    requestCode,
                    intent,
                    PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                if (pending is not null)
                {
                    service.StartActivityAndCollapse(pending);
                }
            }
            else
            {
#pragma warning disable CA1422 // StartActivityAndCollapse(Intent) is required on Android API 24-33.
                service.StartActivityAndCollapse(intent);
#pragma warning restore CA1422
            }
        }

        if (service.IsLocked)
        {
            service.UnlockAndRun(new Java.Lang.Runnable(Open));
        }
        else
        {
            Open();
        }
    }
}

/// <summary>Quick Settings Control Center tile for 1-tap Quick Dispatch (<c>octopus://dispatch</c>).</summary>
[Service(
    Label = "@string/tile_dispatch_label",
    Icon = "@drawable/ic_tile_dispatch",
    Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
    Exported = true)]
[IntentFilter([TileService.ActionQsTile])]
public sealed class OctopusDispatchTileService : TileService
{
    public override void OnStartListening()
    {
        base.OnStartListening();
        if (QsTile is not { } tile) return;
        tile.State = TileState.Inactive;
        tile.Label = GetString(Resource.String.tile_dispatch_label);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            tile.Subtitle = MobileLangResources.Get(MobileLangResourceKind.WidgetDispatchButton);
        }
        tile.UpdateTile();
    }

    public override void OnClick()
    {
        base.OnClick();
        AndroidTileHelper.LaunchDeepLink(this, "octopus://dispatch", 0x5101);
    }
}

/// <summary>Quick Settings Control Center tile surfacing live Octopus fleet counts and jumping to Activity/Approvals.</summary>
[Service(
    Label = "@string/tile_status_label",
    Icon = "@drawable/ic_stat_octopus",
    Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
    Exported = true)]
[IntentFilter([TileService.ActionQsTile])]
public sealed class OctopusStatusTileService : TileService
{
    public override void OnStartListening()
    {
        base.OnStartListening();
        if (QsTile is not { } tile) return;

        var snapshot = AndroidWidgetRenderer.LoadSnapshot(this);
        var isActive = snapshot.PendingApprovalCount > 0 || snapshot.RunningCount > 0 || snapshot.ErrorCount > 0;
        tile.State = isActive ? TileState.Active : TileState.Inactive;
        tile.Label = GetString(Resource.String.tile_status_label);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            tile.Subtitle = !string.IsNullOrWhiteSpace(snapshot.ShortChip)
                ? snapshot.ShortChip
                : string.IsNullOrWhiteSpace(snapshot.Headline)
                    ? MobileLangResources.Get(MobileLangResourceKind.WidgetIdleHeadline)
                    : snapshot.Headline;
        }
        tile.UpdateTile();
    }

    public override void OnClick()
    {
        base.OnClick();
        var snapshot = AndroidWidgetRenderer.LoadSnapshot(this);
        var uri = !string.IsNullOrWhiteSpace(snapshot.PrimaryDeepLink) && snapshot.PrimaryDeepLink.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? snapshot.PrimaryDeepLink
            : "octopus://activity";
        AndroidTileHelper.LaunchDeepLink(this, uri, 0x5102);
    }
}

/// <summary>
/// Headless Quick Settings Control Center toggle that switches Octopus notification mute (Silent vs All)
/// without starting the UI, and immediately refreshes home-screen widgets.
/// </summary>
[Service(
    Label = "@string/tile_mute_label",
    Icon = "@drawable/ic_tile_mute",
    Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
    Exported = true)]
[IntentFilter([TileService.ActionQsTile])]
public sealed class OctopusMuteTileService : TileService
{
    public override void OnStartListening()
    {
        base.OnStartListening();
        EnsurePreferencesLoaded();
        SyncTileVisual();
    }

    public override void OnClick()
    {
        base.OnClick();
        EnsurePreferencesLoaded();

        var prefs = MobilePreferences.Current;
        var currentlyMuted = !prefs.BackgroundNotificationsEnabled || prefs.NotificationTier == MobileNotificationTier.Silent;
        if (currentlyMuted)
        {
            prefs.BackgroundNotificationsEnabled = true;
            prefs.NotificationTier = MobileNotificationTier.All;
        }
        else
        {
            prefs.NotificationTier = MobileNotificationTier.Silent;
        }

        // Persist updated mute state directly into widget-snapshot.json so home cards reflect the toggle immediately.
        var directory = Path.Combine(FilesDir!.AbsolutePath, "octopus");
        var store = new JsonMobileWidgetSnapshotStore(directory, _ => AndroidWidgetRenderer.RequestUpdateAll(this));
        var existing = store.Load() ?? MobileWidgetSnapshot.CreateIdle();
        var nextMuted = !currentlyMuted;
        existing.IsMuted = nextMuted;
        if (nextMuted)
        {
            existing.Stage = "idle";
            existing.Headline = MobileLangResources.Get(MobileLangResourceKind.WidgetMutedHeadline);
            existing.Subtitle = MobileLangResources.Get(MobileLangResourceKind.WidgetMutedSubtitle);
            existing.ShortChip = "";
        }
        else if (string.Equals(existing.Stage, "idle", StringComparison.Ordinal))
        {
            existing.Headline = MobileLangResources.Get(MobileLangResourceKind.WidgetIdleHeadline);
            existing.Subtitle = existing.TotalHostCount > 0
                ? MobileLangResources.Format(MobileLangResourceKind.WidgetOnlineHostsFormat, existing.OnlineHostCount, existing.TotalHostCount)
                : MobileLangResources.Get(MobileLangResourceKind.WidgetIdleSubtitle);
        }
        existing.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        store.Save(existing);

        SyncTileVisual();
    }

    private void EnsurePreferencesLoaded()
    {
        if (string.IsNullOrWhiteSpace(MobilePreferences.Current.DataDirectory))
        {
            var directory = Path.Combine(FilesDir!.AbsolutePath, "octopus");
            MobilePreferences.Current.Load(directory);
        }
    }

    private void SyncTileVisual()
    {
        if (QsTile is not { } tile) return;
        var prefs = MobilePreferences.Current;
        var isMuted = !prefs.BackgroundNotificationsEnabled || prefs.NotificationTier == MobileNotificationTier.Silent;
        tile.State = isMuted ? TileState.Active : TileState.Inactive;
        tile.Label = GetString(Resource.String.tile_mute_label);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            tile.Subtitle = isMuted
                ? MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierSilent)
                : MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierAll);
        }
        tile.UpdateTile();
    }
}
