using System.Runtime.InteropServices;
using System.Text;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Native iOS Dynamic Island &amp; Lock Screen Live Activities bridge (Phase 5 Step 5A/5E).
/// Calls into <c>libOctopusLiveActivityBridge.a</c> (Swift ActivityKit) and renders via the embedded
/// <c>PlugIns/OctopusLiveActivity.appex</c> SwiftUI Widget Extension.
/// Strictly zero-plaintext and D2-safe (tapping opens Activity/Approval in-app, never blind-approves).
/// </summary>
public sealed class IosLiveStatusPlatform : IMobileLiveStatusPlatform
{
    public bool IsSupported
    {
        get
        {
            if (!OperatingSystem.IsIOSVersionAtLeast(16, 2)) return false;
            try
            {
                return NativeMethods.IsSupported() != 0;
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Warn("LIVE_STATUS", $"iOS Live Activity support probe failed: {ex.Message}");
                return false;
            }
        }
    }

    public void Update(MobileLiveStatusSnapshot snapshot)
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(16, 2)) return;
        try
        {
            var stage = snapshot.Stage switch
            {
                MobileLiveStatusStage.WaitingApproval => "waiting_approval",
                MobileLiveStatusStage.Error => "error",
                MobileLiveStatusStage.Completed => "completed",
                _ => "running",
            };
            var startedUnixSec = snapshot.StartedAtUtc.ToUnixTimeMilliseconds() / 1000.0;
            var deepLink = string.IsNullOrWhiteSpace(snapshot.DeepLinkUri)
                ? "octopus://activity"
                : snapshot.DeepLinkUri;

            NativeMethods.Upsert(
                ToUtf8Z(stage),
                snapshot.RunningCount,
                snapshot.PendingApprovalCount,
                snapshot.ErrorCount,
                ToUtf8Z(snapshot.Headline ?? "Octopus"),
                ToUtf8Z(snapshot.Subtitle ?? ""),
                ToUtf8Z(snapshot.ShortChipText ?? ""),
                snapshot.ProgressPercent,
                snapshot.IsIndeterminate ? 1 : 0,
                startedUnixSec,
                ToUtf8Z(deepLink));
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"iOS Live Activity update failed: {ex.Message}");
        }
    }

    public void Clear()
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(16, 2)) return;
        try
        {
            NativeMethods.Clear();
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LIVE_STATUS", $"iOS Live Activity clear failed: {ex.Message}");
        }
    }

    private static byte[] ToUtf8Z(string value)
    {
        var count = Encoding.UTF8.GetByteCount(value);
        var bytes = new byte[count + 1];
        Encoding.UTF8.GetBytes(value, bytes);
        bytes[count] = 0;
        return bytes;
    }

    private static class NativeMethods
    {
        [DllImport("__Internal", EntryPoint = "octopus_live_activity_is_supported")]
        internal static extern int IsSupported();

        [DllImport("__Internal", EntryPoint = "octopus_live_activity_upsert")]
        internal static extern void Upsert(
            byte[] stage,
            int runningCount,
            int pendingApprovalCount,
            int errorCount,
            byte[] headline,
            byte[] subtitle,
            byte[] shortChipText,
            int progressPercent,
            int isIndeterminate,
            double startedAtUnixSec,
            byte[] deepLinkUri);

        [DllImport("__Internal", EntryPoint = "octopus_live_activity_clear")]
        internal static extern void Clear();
    }
}
