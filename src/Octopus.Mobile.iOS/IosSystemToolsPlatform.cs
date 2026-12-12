using System.Runtime.InteropServices;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.iOS;

/// <summary>
/// iOS platform bridge for WidgetKit Home/Lock Screen widgets and iOS 18+ Control Center controls.
/// Resolves the App Group shared container (<c>group.com.aidotnet.octopus.mobile</c>) for cross-process
/// <c>widget-snapshot.json</c> sharing, triggers WidgetKit/ControlCenter reloads, and consumes headless
/// Control Center mute toggles back into <see cref="MobilePreferences"/>.
/// </summary>
internal sealed class IosSystemToolsPlatform : IMobileSystemToolsPlatform
{
    public const string AppGroupId = "group.com.aidotnet.octopus.mobile";

    public bool SupportsSettingsSection => true;

    public bool CanPinWidgets => false;

    public bool CanAddControlTiles => false;

    public bool SupportsControlCenterGuide => true;

    /// <summary>
    /// Returns the App Group shared container path when provisioned, falling back cleanly to the app's
    /// private <paramref name="fallbackDirectory"/> on unsigned simulator runs.
    /// </summary>
    public static string ResolveWidgetSnapshotDirectory(string fallbackDirectory)
    {
        try
        {
            var containerUrl = NSFileManager.DefaultManager.GetContainerUrl(AppGroupId);
            if (!string.IsNullOrWhiteSpace(containerUrl?.Path))
            {
                return containerUrl.Path;
            }
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("WIDGET", $"App Group container unavailable, using private folder: {ex.Message}");
        }

        return fallbackDirectory;
    }

    /// <summary>
    /// Consumes any headless mute toggle performed from iOS 18 Control Center while the app was suspended
    /// and reconciles it with <see cref="MobilePreferences.Current"/>.
    /// </summary>
    public void SyncControlCenterOverridesToPreferences()
    {
        try
        {
            var consumed = NativeMethods.ConsumeMuteOverride(out var isMutedInt);
            if (consumed == 0) return;

            var isMuted = isMutedInt != 0;
            var prefs = MobilePreferences.Current;
            if (isMuted)
            {
                prefs.NotificationTier = MobileNotificationTier.Silent;
            }
            else
            {
                prefs.BackgroundNotificationsEnabled = true;
                if (prefs.NotificationTier == MobileNotificationTier.Silent)
                {
                    prefs.NotificationTier = MobileNotificationTier.All;
                }
            }
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("WIDGET", $"Failed to sync iOS Control Center mute override: {ex.Message}");
        }
    }

    public void SyncPreferencesMuteToControlCenter()
    {
        try
        {
            var prefs = MobilePreferences.Current;
            var isMuted = !prefs.BackgroundNotificationsEnabled || prefs.NotificationTier == MobileNotificationTier.Silent;
            NativeMethods.SyncMuteState(isMuted ? 1 : 0);
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("WIDGET", $"Failed to push mute state to iOS Control Center: {ex.Message}");
        }
    }

    public Task<MobileSystemToolActionResult> RequestPinWidgetAsync(MobileWidgetKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);

    public Task<MobileSystemToolActionResult> RequestAddControlTileAsync(MobileControlTileKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(MobileSystemToolActionResult.ManualGuideNeeded);

    public void SyncDynamicShortcuts(IReadOnlyList<MobileWidgetQuickTarget> targets)
    {
        // iOS home-screen quick actions / widgets read directly from App Group widget-snapshot.json.
    }

    public void RefreshSystemTools()
    {
        try
        {
            NativeMethods.ReloadAll();
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("WIDGET", $"iOS WidgetKit / ControlCenter reload failed: {ex.Message}");
        }
    }

    private static class NativeMethods
    {
        [DllImport("__Internal", EntryPoint = "octopus_widgets_reload_all")]
        internal static extern void ReloadAll();

        [DllImport("__Internal", EntryPoint = "octopus_widgets_sync_mute_state")]
        internal static extern void SyncMuteState(int isMuted);

        [DllImport("__Internal", EntryPoint = "octopus_widgets_consume_mute_override")]
        internal static extern int ConsumeMuteOverride(out int isMuted);
    }
}
