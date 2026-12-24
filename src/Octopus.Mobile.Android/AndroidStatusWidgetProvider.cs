using Android.Appwidget;
using Android.Content;
using Android.Views;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Shared headless renderer for all Android &amp; Xiaomi HyperOS home-screen widget cards (4x1 status bar,
/// 2x2 quick tools grid, 4x2 fleet dashboard). Reads the zero-plaintext <c>widget-snapshot.json</c>
/// directly without starting the UI.
/// </summary>
internal static class AndroidWidgetRenderer
{
    public static MobileWidgetSnapshot LoadSnapshot(Context context)
    {
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "octopus");
        var store = new JsonMobileWidgetSnapshotStore(directory);
        return store.Load() ?? MobileWidgetSnapshot.CreateIdle();
    }

    public static void RequestUpdateAll(Context context)
    {
        var snapshot = LoadSnapshot(context);
        UpdateProvider(context, typeof(AndroidStatusWidgetProvider), (mgr, id) => UpdateStatusBarWidget(context, mgr, id, snapshot));
        UpdateProvider(context, typeof(AndroidQuickToolsWidgetProvider), (mgr, id) => UpdateQuickToolsWidget(context, mgr, id, snapshot));
        UpdateProvider(context, typeof(AndroidFleetDashboardWidgetProvider), (mgr, id) => UpdateFleetDashboardWidget(context, mgr, id, snapshot));
    }

    public static void UpdateStatusBarWidget(Context context, AppWidgetManager manager, int widgetId, MobileWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.octopus_status_widget);

        var headline = ResolveHeadline(snapshot);
        var subtitle = ResolveSubtitle(snapshot);

        views.SetImageViewResource(Resource.Id.widget_status_icon, StageIconDrawable(snapshot.Stage));
        views.SetTextViewText(Resource.Id.widget_headline, headline);
        views.SetTextViewText(Resource.Id.widget_subtitle, subtitle);
        views.SetTextViewText(Resource.Id.widget_voice_button, MobileLangResources.Get(MobileLangResourceKind.WidgetVoiceButton));
        views.SetTextViewText(Resource.Id.widget_dispatch_button, MobileLangResources.Get(MobileLangResourceKind.WidgetDispatchButton));

        var primaryUri = ResolveDeepLink(snapshot.PrimaryDeepLink, "octopus://activity");
        var dispatchUri = ResolveDeepLink(snapshot.DispatchDeepLink, "octopus://dispatch");
        var voiceUri = ResolveDeepLink(snapshot.VoiceDispatchDeepLink, "octopus://dispatch?mode=voice");

        var codeBase = (widgetId & 0x0FFFFFF) * 16;
        views.SetOnClickPendingIntent(Resource.Id.widget_root, CreateDeepLinkPendingIntent(context, primaryUri, codeBase + 1));
        views.SetOnClickPendingIntent(Resource.Id.widget_dispatch_button, CreateDeepLinkPendingIntent(context, dispatchUri, codeBase + 2));
        views.SetOnClickPendingIntent(Resource.Id.widget_voice_button, CreateDeepLinkPendingIntent(context, voiceUri, codeBase + 3));

        manager.UpdateAppWidget(widgetId, views);
    }

    public static void UpdateQuickToolsWidget(Context context, AppWidgetManager manager, int widgetId, MobileWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.octopus_quick_tools_widget);

        views.SetImageViewResource(Resource.Id.quick_widget_status_icon, StageIconDrawable(snapshot.Stage));
        views.SetTextViewText(Resource.Id.quick_widget_headline, ResolveHeadline(snapshot));
        views.SetTextViewText(Resource.Id.quick_widget_subtitle, ResolveSubtitle(snapshot));
        views.SetTextViewText(Resource.Id.quick_btn_dispatch, MobileLangResources.Get(MobileLangResourceKind.WidgetDispatchButton));
        views.SetTextViewText(Resource.Id.quick_btn_voice, MobileLangResources.Get(MobileLangResourceKind.WidgetVoiceButton));
        views.SetTextViewText(Resource.Id.quick_btn_scan, MobileLangResources.Get(MobileLangResourceKind.WidgetScanButton));
        views.SetTextViewText(
            Resource.Id.quick_btn_activity,
            string.IsNullOrWhiteSpace(snapshot.ShortChip)
                ? MobileLangResources.Get(MobileLangResourceKind.WidgetActivityButton)
                : snapshot.ShortChip);

        var primaryUri = ResolveDeepLink(snapshot.PrimaryDeepLink, "octopus://activity");
        var dispatchUri = ResolveDeepLink(snapshot.DispatchDeepLink, "octopus://dispatch");
        var voiceUri = ResolveDeepLink(snapshot.VoiceDispatchDeepLink, "octopus://dispatch?mode=voice");
        var scanUri = ResolveDeepLink(snapshot.ScanDeepLink, "octopus://scan");

        var codeBase = ((widgetId & 0x0FFFFFF) * 16) + 0x100000;
        views.SetOnClickPendingIntent(Resource.Id.quick_widget_header, CreateDeepLinkPendingIntent(context, primaryUri, codeBase + 1));
        views.SetOnClickPendingIntent(Resource.Id.quick_btn_dispatch, CreateDeepLinkPendingIntent(context, dispatchUri, codeBase + 2));
        views.SetOnClickPendingIntent(Resource.Id.quick_btn_voice, CreateDeepLinkPendingIntent(context, voiceUri, codeBase + 3));
        views.SetOnClickPendingIntent(Resource.Id.quick_btn_scan, CreateDeepLinkPendingIntent(context, scanUri, codeBase + 4));
        views.SetOnClickPendingIntent(Resource.Id.quick_btn_activity, CreateDeepLinkPendingIntent(context, primaryUri, codeBase + 5));

        manager.UpdateAppWidget(widgetId, views);
    }

    public static void UpdateFleetDashboardWidget(Context context, AppWidgetManager manager, int widgetId, MobileWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.octopus_fleet_dashboard_widget);

        views.SetImageViewResource(Resource.Id.dash_status_icon, StageIconDrawable(snapshot.Stage));
        views.SetTextViewText(Resource.Id.dash_headline, ResolveHeadline(snapshot));

        var hostsChip = snapshot.TotalHostCount > 0
            ? MobileLangResources.Format(MobileLangResourceKind.WidgetOnlineHostsFormat, snapshot.OnlineHostCount, snapshot.TotalHostCount)
            : snapshot.ShortChip;
        if (string.IsNullOrWhiteSpace(hostsChip))
        {
            views.SetViewVisibility(Resource.Id.dash_hosts_chip, ViewStates.Gone);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.dash_hosts_chip, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.dash_hosts_chip, hostsChip);
        }

        var codeBase = ((widgetId & 0x0FFFFFF) * 16) + 0x200000;
        var primaryUri = ResolveDeepLink(snapshot.PrimaryDeepLink, "octopus://activity");
        var dispatchUri = ResolveDeepLink(snapshot.DispatchDeepLink, "octopus://dispatch");
        var voiceUri = ResolveDeepLink(snapshot.VoiceDispatchDeepLink, "octopus://dispatch?mode=voice");
        var scanUri = ResolveDeepLink(snapshot.ScanDeepLink, "octopus://scan");

        views.SetOnClickPendingIntent(Resource.Id.dash_widget_header, CreateDeepLinkPendingIntent(context, primaryUri, codeBase + 1));
        views.SetOnClickPendingIntent(Resource.Id.dash_btn_dispatch, CreateDeepLinkPendingIntent(context, dispatchUri, codeBase + 2));
        views.SetOnClickPendingIntent(Resource.Id.dash_btn_voice, CreateDeepLinkPendingIntent(context, voiceUri, codeBase + 3));
        views.SetOnClickPendingIntent(Resource.Id.dash_btn_scan, CreateDeepLinkPendingIntent(context, scanUri, codeBase + 4));

        views.SetTextViewText(Resource.Id.dash_btn_dispatch, MobileLangResources.Get(MobileLangResourceKind.WidgetDispatchButton));
        views.SetTextViewText(Resource.Id.dash_btn_voice, MobileLangResources.Get(MobileLangResourceKind.WidgetVoiceButton));
        views.SetTextViewText(Resource.Id.dash_btn_scan, MobileLangResources.Get(MobileLangResourceKind.WidgetScanButton));

        var items = snapshot.RecentItems;
        if (items is { Count: > 0 })
        {
            views.SetViewVisibility(Resource.Id.dash_empty_subtitle, ViewStates.Gone);
            BindDashboardItem(
                context,
                views,
                Resource.Id.dash_item_0,
                Resource.Id.dash_item_0_dot,
                Resource.Id.dash_item_0_title,
                Resource.Id.dash_item_0_subtitle,
                items[0],
                codeBase + 6);

            if (items.Count > 1)
            {
                BindDashboardItem(
                    context,
                    views,
                    Resource.Id.dash_item_1,
                    Resource.Id.dash_item_1_dot,
                    Resource.Id.dash_item_1_title,
                    Resource.Id.dash_item_1_subtitle,
                    items[1],
                    codeBase + 7);
            }
            else
            {
                views.SetViewVisibility(Resource.Id.dash_item_1, ViewStates.Gone);
            }
        }
        else if (snapshot.QuickTargets is { Count: > 0 } targets)
        {
            // When idle, surface up to 2 quick-dispatch Bot/Project targets so the card stays immediately useful.
            views.SetViewVisibility(Resource.Id.dash_empty_subtitle, ViewStates.Gone);
            BindDashboardTarget(
                context,
                views,
                Resource.Id.dash_item_0,
                Resource.Id.dash_item_0_dot,
                Resource.Id.dash_item_0_title,
                Resource.Id.dash_item_0_subtitle,
                targets[0],
                codeBase + 8);

            if (targets.Count > 1)
            {
                BindDashboardTarget(
                    context,
                    views,
                    Resource.Id.dash_item_1,
                    Resource.Id.dash_item_1_dot,
                    Resource.Id.dash_item_1_title,
                    Resource.Id.dash_item_1_subtitle,
                    targets[1],
                    codeBase + 9);
            }
            else
            {
                views.SetViewVisibility(Resource.Id.dash_item_1, ViewStates.Gone);
            }
        }
        else
        {
            views.SetViewVisibility(Resource.Id.dash_item_0, ViewStates.Gone);
            views.SetViewVisibility(Resource.Id.dash_item_1, ViewStates.Gone);
            views.SetViewVisibility(Resource.Id.dash_empty_subtitle, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.dash_empty_subtitle, ResolveSubtitle(snapshot));
            views.SetOnClickPendingIntent(Resource.Id.dash_empty_subtitle, CreateDeepLinkPendingIntent(context, primaryUri, codeBase + 10));
        }

        manager.UpdateAppWidget(widgetId, views);
    }

    private static void BindDashboardItem(
        Context context,
        RemoteViews views,
        int rowId,
        int dotId,
        int titleId,
        int subtitleId,
        MobileWidgetRecentItem item,
        int requestCode)
    {
        views.SetViewVisibility(rowId, ViewStates.Visible);
        views.SetImageViewResource(dotId, StageDotDrawable(item.Stage));
        views.SetTextViewText(titleId, item.Title);
        views.SetTextViewText(subtitleId, item.Subtitle);
        var uri = ResolveDeepLink(item.DeepLinkUri, "octopus://activity");
        views.SetOnClickPendingIntent(rowId, CreateDeepLinkPendingIntent(context, uri, requestCode));
    }

    private static void BindDashboardTarget(
        Context context,
        RemoteViews views,
        int rowId,
        int dotId,
        int titleId,
        int subtitleId,
        MobileWidgetQuickTarget target,
        int requestCode)
    {
        views.SetViewVisibility(rowId, ViewStates.Visible);
        views.SetImageViewResource(dotId, target.IsOnline ? Resource.Drawable.octopus_widget_dot_completed : Resource.Drawable.octopus_widget_dot_idle);
        views.SetTextViewText(titleId, target.Label);
        views.SetTextViewText(subtitleId, target.HostName);
        var uri = ResolveDeepLink(target.DeepLinkUri, "octopus://dispatch");
        views.SetOnClickPendingIntent(rowId, CreateDeepLinkPendingIntent(context, uri, requestCode));
    }

    private static void UpdateProvider(Context context, Type providerType, Action<AppWidgetManager, int> updater)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context);
            if (manager is null) return;
            var component = new ComponentName(context, Java.Lang.Class.FromType(providerType));
            var ids = manager.GetAppWidgetIds(component);
            if (ids is null || ids.Length == 0) return;

            foreach (var widgetId in ids)
            {
                updater(manager, widgetId);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.MobileDiagnostics.Warn("WIDGET", $"Android widget refresh ({providerType.Name}) failed: {ex.Message}");
        }
    }

    /// <summary>The mascot with a stage badge, for a card's header; list rows use the plain dot.</summary>
    private static int StageIconDrawable(string? stage) => stage switch
    {
        "waiting_approval" => Resource.Drawable.octopus_status_approval,
        "error" => Resource.Drawable.octopus_status_error,
        "completed" => Resource.Drawable.octopus_status_completed,
        "running" => Resource.Drawable.octopus_status_running,
        _ => Resource.Drawable.octopus_status_idle,
    };

    private static int StageDotDrawable(string? stage) => stage switch
    {
        "waiting_approval" => Resource.Drawable.octopus_widget_dot_approval,
        "error" => Resource.Drawable.octopus_widget_dot_error,
        "completed" => Resource.Drawable.octopus_widget_dot_completed,
        "running" => Resource.Drawable.octopus_widget_dot_running,
        _ => Resource.Drawable.octopus_widget_dot_idle,
    };

    private static string ResolveHeadline(MobileWidgetSnapshot snapshot) =>
        string.IsNullOrWhiteSpace(snapshot.Headline)
            ? MobileLangResources.Get(MobileLangResourceKind.WidgetIdleHeadline)
            : snapshot.Headline;

    private static string ResolveSubtitle(MobileWidgetSnapshot snapshot) =>
        string.IsNullOrWhiteSpace(snapshot.Subtitle)
            ? MobileLangResources.Get(MobileLangResourceKind.WidgetIdleSubtitle)
            : snapshot.Subtitle;

    private static string ResolveDeepLink(string? raw, string fallback) =>
        !string.IsNullOrWhiteSpace(raw) && raw.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? raw
            : fallback;

    internal static PendingIntent? CreateDeepLinkPendingIntent(Context context, string deepLinkUri, int requestCode)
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

/// <summary>
/// 4x1 compact status bar desktop widget (Android &amp; Xiaomi HyperOS):
/// renders zero-plaintext fleet status with 1-tap Activity, Voice, and Dispatch entries.
/// </summary>
[BroadcastReceiver(Label = "@string/widget_status_label", Exported = true)]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/octopus_status_widget_info")]
public sealed class AndroidStatusWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetManager is null || appWidgetIds is null || appWidgetIds.Length == 0) return;
        var snapshot = AndroidWidgetRenderer.LoadSnapshot(context);
        foreach (var widgetId in appWidgetIds)
        {
            AndroidWidgetRenderer.UpdateStatusBarWidget(context, appWidgetManager, widgetId, snapshot);
        }
    }

    public static void RequestUpdate(Context context) => AndroidWidgetRenderer.RequestUpdateAll(context);
}

/// <summary>
/// 2x2 Quick Tools desktop card (Android &amp; Xiaomi HyperOS):
/// live status icon + 2x2 launcher grid for Dispatch, Voice Dispatch, QR Scan, and Activity/Approvals.
/// </summary>
[BroadcastReceiver(Label = "@string/widget_quick_tools_label", Exported = true)]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/octopus_quick_tools_widget_info")]
public sealed class AndroidQuickToolsWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetManager is null || appWidgetIds is null || appWidgetIds.Length == 0) return;
        var snapshot = AndroidWidgetRenderer.LoadSnapshot(context);
        foreach (var widgetId in appWidgetIds)
        {
            AndroidWidgetRenderer.UpdateQuickToolsWidget(context, appWidgetManager, widgetId, snapshot);
        }
    }
}

/// <summary>
/// 4x2 Fleet Dashboard desktop card (Android &amp; Xiaomi HyperOS):
/// online hosts badge, up to 2 sanitized active session or quick-target rows, and bottom quick action strip.
/// </summary>
[BroadcastReceiver(Label = "@string/widget_dashboard_label", Exported = true)]
[IntentFilter(["android.appwidget.action.APPWIDGET_UPDATE"])]
[MetaData("android.appwidget.provider", Resource = "@xml/octopus_fleet_dashboard_widget_info")]
public sealed class AndroidFleetDashboardWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetManager is null || appWidgetIds is null || appWidgetIds.Length == 0) return;
        var snapshot = AndroidWidgetRenderer.LoadSnapshot(context);
        foreach (var widgetId in appWidgetIds)
        {
            AndroidWidgetRenderer.UpdateFleetDashboardWidget(context, appWidgetManager, widgetId, snapshot);
        }
    }
}
