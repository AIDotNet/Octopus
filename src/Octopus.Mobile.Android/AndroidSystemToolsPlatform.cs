using Android.Appwidget;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Service.QuickSettings;
using Java.Util.Concurrent;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android &amp; Xiaomi HyperOS platform bridge for pinning home-screen widget cards, requesting Quick Settings
/// Control Center tiles (Android 13+), and syncing dynamic App Shortcuts for top Bot/Project targets.
/// </summary>
internal sealed class AndroidSystemToolsPlatform : IMobileSystemToolsPlatform
{
    private const int MaxDynamicShortcuts = 2;
    private readonly Context _context;

    public AndroidSystemToolsPlatform(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public bool SupportsSettingsSection => true;

    public bool CanPinWidgets => OperatingSystem.IsAndroidVersionAtLeast(26);

    public bool CanAddControlTiles => OperatingSystem.IsAndroidVersionAtLeast(33);

    public bool SupportsControlCenterGuide => false;

    public Task<MobileSystemToolActionResult> RequestPinWidgetAsync(MobileWidgetKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);
        }

        try
        {
            var manager = AppWidgetManager.GetInstance(_context);
            if (manager is null || !manager.IsRequestPinAppWidgetSupported)
            {
                return Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);
            }

            var providerType = kind switch
            {
                MobileWidgetKind.QuickTools2x2 => typeof(AndroidQuickToolsWidgetProvider),
                MobileWidgetKind.FleetDashboard4x2 => typeof(AndroidFleetDashboardWidgetProvider),
                _ => typeof(AndroidStatusWidgetProvider),
            };
            var component = new ComponentName(_context, Java.Lang.Class.FromType(providerType));
            var accepted = manager.RequestPinAppWidget(component, extras: null, successCallback: null);
            return Task.FromResult(accepted
                ? MobileSystemToolActionResult.Requested
                : MobileSystemToolActionResult.ManualGuideNeeded);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("WIDGET", $"RequestPinAppWidget({kind}) failed: {ex.Message}");
            return Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);
        }
    }

    public Task<MobileSystemToolActionResult> RequestAddControlTileAsync(MobileControlTileKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            return Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);
        }

        try
        {
            if (_context.GetSystemService(Context.StatusBarService) is not StatusBarManager statusBar)
            {
                return Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);
            }

            var (serviceType, labelResId, iconResId) = kind switch
            {
                MobileControlTileKind.FleetStatus => (typeof(OctopusStatusTileService), Resource.String.tile_status_label, Resource.Drawable.ic_stat_octopus),
                MobileControlTileKind.MuteToggle => (typeof(OctopusMuteTileService), Resource.String.tile_mute_label, Resource.Drawable.ic_tile_mute),
                _ => (typeof(OctopusDispatchTileService), Resource.String.tile_dispatch_label, Resource.Drawable.ic_tile_dispatch),
            };

            var component = new ComponentName(_context, Java.Lang.Class.FromType(serviceType));
            var label = _context.GetString(labelResId) ?? "Octopus";
            var icon = Icon.CreateWithResource(_context, iconResId);
            var tcs = new TaskCompletionSource<MobileSystemToolActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            statusBar.RequestAddTileService(
                component,
                label,
                icon,
                new DirectExecutor(),
                new TileAddConsumer(code =>
                {
                    // StatusBarManager.TileAddResultTileAdded (2) or TileAddResultTileAlreadyAdded (1)
                    var outcome = code is 1 or 2
                        ? MobileSystemToolActionResult.Requested
                        : MobileSystemToolActionResult.ManualGuideNeeded;
                    tcs.TrySetResult(outcome);
                }));

            return tcs.Task;
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("TILE", $"RequestAddTileService({kind}) failed: {ex.Message}");
            return Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);
        }
    }

    public void SyncDynamicShortcuts(IReadOnlyList<MobileWidgetQuickTarget> targets)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(25)) return;
        try
        {
            if (_context.GetSystemService(Context.ShortcutService) is not ShortcutManager shortcutManager) return;

            var maxAllowed = Math.Min(MaxDynamicShortcuts, Math.Max(0, shortcutManager.MaxShortcutCountPerActivity - 3));
            if (maxAllowed == 0)
            {
                shortcutManager.RemoveAllDynamicShortcuts();
                return;
            }

            List<ShortcutInfo> dynamicList = [];
            foreach (var target in targets)
            {
                if (dynamicList.Count >= maxAllowed) break;
                if (string.IsNullOrWhiteSpace(target.Key) || string.IsNullOrWhiteSpace(target.Label)) continue;

                var intent = new Intent(_context, typeof(MainActivity));
                intent.SetAction(Intent.ActionView);
                intent.SetData(global::Android.Net.Uri.Parse(target.DeepLinkUri));

                var longLabel = string.IsNullOrWhiteSpace(target.HostName)
                    ? target.Label
                    : $"{target.Label} · {target.HostName}";

                var info = new ShortcutInfo.Builder(_context, $"dyn_{SanitizeShortcutId(target.Key)}")
                    .SetShortLabel(target.Label)
                    .SetLongLabel(longLabel)
                    .SetIcon(Icon.CreateWithResource(_context, Resource.Mipmap.octopus))
                    .SetIntent(intent)
                    .Build();
                dynamicList.Add(info);
            }

            shortcutManager.SetDynamicShortcuts(dynamicList);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("SHORTCUT", $"SyncDynamicShortcuts failed: {ex.Message}");
        }
    }

    public void RefreshSystemTools()
    {
        AndroidWidgetRenderer.RequestUpdateAll(_context);
        RequestTileRefresh(typeof(OctopusDispatchTileService));
        RequestTileRefresh(typeof(OctopusStatusTileService));
        RequestTileRefresh(typeof(OctopusMuteTileService));
    }

    private void RequestTileRefresh(Type tileServiceType)
    {
        try
        {
            TileService.RequestListeningState(_context, new ComponentName(_context, Java.Lang.Class.FromType(tileServiceType)));
        }
        catch (Exception)
        {
        }
    }

    private static string SanitizeShortcutId(string raw)
    {
        Span<char> buffer = stackalloc char[Math.Min(raw.Length, 48)];
        for (var i = 0; i < buffer.Length; i++)
        {
            var c = raw[i];
            buffer[i] = char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_';
        }
        return new string(buffer);
    }

    private sealed class DirectExecutor : Java.Lang.Object, IExecutor
    {
        public void Execute(Java.Lang.IRunnable? command) => command?.Run();
    }

    private sealed class TileAddConsumer : Java.Lang.Object, Java.Util.Functions.IConsumer
    {
        private readonly Action<int> _onResult;

        public TileAddConsumer(Action<int> onResult) => _onResult = onResult;

        public void Accept(Java.Lang.Object? t)
        {
            var code = t is Java.Lang.Integer intVal ? intVal.IntValue() : 0;
            _onResult(code);
        }
    }
}
