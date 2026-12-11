using Android.Appwidget;
using Android.Content;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android Home Screen Widget (Phase 5 Step 5D): renders the zero-plaintext <c>widget-snapshot.json</c>
/// without booting Avalonia, offering 1-tap jump to the Activity/Approval screen and 1-tap "+ Dispatch" entry.
/// </summary>
[BroadcastReceiver(Label = "Octopus Fleet", Exported = true)]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/octopus_status_widget_info")]
public sealed class AndroidStatusWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetManager is null || appWidgetIds is null || appWidgetIds.Length == 0)
        {
            return;
        }

        var snapshot = LoadSnapshot(context);
        foreach (var widgetId in appWidgetIds)
        {
            UpdateSingleWidget(context, appWidgetManager, widgetId, snapshot);
        }
    }

    /// <summary>Refreshes every pinned Octopus home-screen widget immediately after snapshot updates.</summary>
    public static void RequestUpdate(Context context)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context);
            if (manager is null) return;
            var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(AndroidStatusWidgetProvider)));
            var ids = manager.GetAppWidgetIds(component);
            if (ids is null || ids.Length == 0) return;

            var snapshot = LoadSnapshot(context);
            foreach (var widgetId in ids)
            {
                UpdateSingleWidget(context, manager, widgetId, snapshot);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.MobileDiagnostics.Warn("WIDGET", $"Android widget refresh failed: {ex.Message}");
        }
    }

    private static MobileWidgetSnapshot LoadSnapshot(Context context)
    {
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "octopus");
        var store = new JsonMobileWidgetSnapshotStore(directory);
        return store.Load() ?? MobileWidgetSnapshot.CreateIdle();
    }

    private static void UpdateSingleWidget(Context context, AppWidgetManager manager, int widgetId, MobileWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.octopus_status_widget);

        var headline = string.IsNullOrWhiteSpace(snapshot.Headline)
            ? MobileLangResources.Get(MobileLangResourceKind.WidgetIdleHeadline)
            : snapshot.Headline;
        var subtitle = string.IsNullOrWhiteSpace(snapshot.Subtitle)
            ? MobileLangResources.Get(MobileLangResourceKind.WidgetIdleSubtitle)
            : snapshot.Subtitle;

        views.SetTextViewText(Resource.Id.widget_headline, headline);
        views.SetTextViewText(Resource.Id.widget_subtitle, subtitle);
        views.SetTextViewText(Resource.Id.widget_dispatch_button, MobileLangResources.Get(MobileLangResourceKind.WidgetDispatchButton));

        var primaryUri = !string.IsNullOrWhiteSpace(snapshot.PrimaryDeepLink)
            ? snapshot.PrimaryDeepLink
            : "octopus://activity";
        var dispatchUri = !string.IsNullOrWhiteSpace(snapshot.DispatchDeepLink)
            ? snapshot.DispatchDeepLink
            : "octopus://dispatch";

        views.SetOnClickPendingIntent(Resource.Id.widget_root, CreateDeepLinkPendingIntent(context, primaryUri, widgetId * 2));
        views.SetOnClickPendingIntent(Resource.Id.widget_dispatch_button, CreateDeepLinkPendingIntent(context, dispatchUri, widgetId * 2 + 1));

        manager.UpdateAppWidget(widgetId, views);
    }

    private static PendingIntent? CreateDeepLinkPendingIntent(Context context, string deepLinkUri, int requestCode)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);
        intent.SetData(global::Android.Net.Uri.Parse(deepLinkUri));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        return PendingIntent.GetActivity(
            context,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }
}
