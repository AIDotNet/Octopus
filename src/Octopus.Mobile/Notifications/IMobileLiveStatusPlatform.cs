namespace Octopus.Mobile.Notifications;

/// <summary>High-level lifecycle stage rendered by OS live status capsules (Android 16 Live Updates / Xiaomi Super Island / iOS Live Activities).</summary>
public enum MobileLiveStatusStage
{
    Idle = 0,
    Running = 1,
    WaitingApproval = 2,
    Error = 3,
    Completed = 4,
}

/// <summary>
/// Lock-screen-safe, zero-plaintext live status snapshot rendered inside platform live capsules.
/// Never carries raw commands, code diffs, or prompts; tapping always deep-links into the Activity tab or approval card (D2).
/// </summary>
public sealed record MobileLiveStatusSnapshot(
    MobileLiveStatusStage Stage,
    int RunningCount,
    int PendingApprovalCount,
    int ErrorCount,
    string Headline,
    string Subtitle,
    string ShortChipText,
    int ProgressPercent,
    bool IsIndeterminate,
    DateTimeOffset StartedAtUtc,
    string DeepLinkUri);

/// <summary>
/// Platform abstraction for ongoing live status capsules:
/// Android 16 <c>Notification.ProgressStyle</c> (auto-mapped to Xiaomi HyperOS 3 Super Island),
/// Android &lt; 16 ongoing progress fallback, iOS ActivityKit Live Activities, and HarmonyOS Live View Kit.
/// </summary>
public interface IMobileLiveStatusPlatform
{
    /// <summary>True when the host platform renders live status capsules or ongoing progress notifications.</summary>
    bool IsSupported { get; }

    /// <summary>Creates or updates the active live status capsule with a lock-screen-safe snapshot.</summary>
    void Update(MobileLiveStatusSnapshot snapshot);

    /// <summary>Dismisses the active live status capsule when all tasks finish or notifications are muted/silenced.</summary>
    void Clear();
}

/// <summary>No-op fallback used by desktop preview and unit tests.</summary>
public sealed class NoOpMobileLiveStatusPlatform : IMobileLiveStatusPlatform
{
    public static NoOpMobileLiveStatusPlatform Instance { get; } = new();

    private NoOpMobileLiveStatusPlatform()
    {
    }

    public bool IsSupported => false;

    public void Update(MobileLiveStatusSnapshot snapshot)
    {
    }

    public void Clear()
    {
    }
}
