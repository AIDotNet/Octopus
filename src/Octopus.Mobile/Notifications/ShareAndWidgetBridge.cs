using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Deep-link builder and parser for system Share Sheet / Widgets / Control Center -> QuickDispatch
/// (<c>octopus://dispatch?text=...&amp;title=...&amp;target=...&amp;mode=voice</c>).
/// Strictly enforces the "no blind auto-send" invariant: shared or voice content is always pre-filled into the visible
/// <c>QuickDispatchSheet</c> draft for user review and target confirmation before dispatch.
/// </summary>
public static class ShareDispatchDeepLink
{
    public const int MaxSharedTextChars = 3500;
    public const int MaxTitleChars = 160;

    public static Uri BuildDispatchUri(string? sharedText, string? title = null, string? targetKey = null, bool voiceMode = false)
    {
        List<string> query = [];
        var cleanTitle = TrimTo(title, MaxTitleChars);
        var cleanText = TrimTo(sharedText, MaxSharedTextChars);
        var cleanTarget = TrimTo(targetKey, 128);

        if (!string.IsNullOrEmpty(cleanTitle))
        {
            query.Add("title=" + Uri.EscapeDataString(cleanTitle));
        }
        if (!string.IsNullOrEmpty(cleanText))
        {
            query.Add("text=" + Uri.EscapeDataString(cleanText));
        }
        if (!string.IsNullOrEmpty(cleanTarget))
        {
            query.Add("target=" + Uri.EscapeDataString(cleanTarget));
        }
        if (voiceMode)
        {
            query.Add("mode=voice");
        }

        var raw = query.Count == 0
            ? "octopus://dispatch"
            : "octopus://dispatch?" + string.Join("&", query);
        return new Uri(raw, UriKind.Absolute);
    }

    public static bool TryParse(Uri uri, out string text, out string? title, out string? targetKey) =>
        TryParse(uri, out text, out title, out targetKey, out _);

    public static bool TryParse(Uri uri, out string text, out string? title, out string? targetKey, out bool voiceMode)
    {
        text = "";
        title = null;
        targetKey = null;
        voiceMode = false;
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "dispatch", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = uri.Query;
        if (string.IsNullOrEmpty(query)) return true;

        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            var rawVal = eq >= 0 ? part[(eq + 1)..] : "";
            var decoded = DecodeQueryValue(rawVal);

            if (string.Equals(key, "text", StringComparison.OrdinalIgnoreCase))
            {
                text = TrimTo(decoded, MaxSharedTextChars);
            }
            else if (string.Equals(key, "title", StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = TrimTo(decoded, MaxTitleChars);
                title = trimmed.Length > 0 ? trimmed : null;
            }
            else if (string.Equals(key, "target", StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = TrimTo(decoded, 128);
                targetKey = trimmed.Length > 0 ? trimmed : null;
            }
            else if (string.Equals(key, "mode", StringComparison.OrdinalIgnoreCase))
            {
                voiceMode = string.Equals(decoded.Trim(), "voice", StringComparison.OrdinalIgnoreCase);
            }
        }

        return true;
    }

    /// <summary>Combines an optional share subject/title with shared body text without duplicating identical prefixes.</summary>
    public static string FormatDraft(string? title, string? text)
    {
        var cleanTitle = TrimTo(title, MaxTitleChars);
        var cleanText = TrimTo(text, MaxSharedTextChars);
        if (cleanTitle.Length == 0) return cleanText;
        if (cleanText.Length == 0) return cleanTitle;
        if (cleanText.Contains(cleanTitle, StringComparison.OrdinalIgnoreCase)) return cleanText;
        return $"{cleanTitle}\n{cleanText}";
    }

    private static string DecodeQueryValue(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static string TrimTo(string? raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars];
    }
}

/// <summary>One sanitized, lock-screen-safe active session row rendered on medium/4x2 widgets.</summary>
public sealed class MobileWidgetRecentItem
{
    public string Stage { get; set; } = "running";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string DeepLinkUri { get; set; } = "octopus://activity";
}

/// <summary>One sanitized quick-dispatch Bot or Project target surfaced to dynamic shortcuts and configurable cards.</summary>
public sealed class MobileWidgetQuickTarget
{
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "project";
    public string Label { get; set; } = "";
    public string HostName { get; set; } = "";
    public bool IsOnline { get; set; }
    public string DeepLinkUri { get; set; } = "octopus://dispatch";
}

/// <summary>
/// Zero-plaintext Home Screen Widget &amp; Control Center status snapshot shared by Android <c>AppWidgetProvider</c>,
/// Android <c>TileService</c>, and iOS <c>WidgetKit</c> / <c>ControlWidget</c>.
/// Contains only sanitized counts, short labels, and deep links—never code, commands, prompts, or secrets.
/// </summary>
public sealed class MobileWidgetSnapshot
{
    public const int CurrentSchemaVersion = 2;
    public const int MaxRecentItems = 3;
    public const int MaxQuickTargets = 6;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string Stage { get; set; } = "idle";
    public int RunningCount { get; set; }
    public int PendingApprovalCount { get; set; }
    public int ErrorCount { get; set; }
    public int OnlineHostCount { get; set; }
    public int TotalHostCount { get; set; }
    public bool IsMuted { get; set; }
    public string Headline { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string ShortChip { get; set; } = "";
    public string PrimaryDeepLink { get; set; } = "octopus://activity";
    public string DispatchDeepLink { get; set; } = "octopus://dispatch";
    public string VoiceDispatchDeepLink { get; set; } = "octopus://dispatch?mode=voice";
    public string ScanDeepLink { get; set; } = "octopus://scan";
    public long UpdatedAtUnixMs { get; set; }
    public List<MobileWidgetRecentItem> RecentItems { get; set; } = [];
    public List<MobileWidgetQuickTarget> QuickTargets { get; set; } = [];

    public static MobileWidgetSnapshot CreateIdle(
        DateTimeOffset? nowUtc = null,
        int onlineHostCount = 0,
        int totalHostCount = 0,
        bool isMuted = false,
        List<MobileWidgetQuickTarget>? quickTargets = null) => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Stage = "idle",
            RunningCount = 0,
            PendingApprovalCount = 0,
            ErrorCount = 0,
            OnlineHostCount = Math.Max(0, onlineHostCount),
            TotalHostCount = Math.Max(0, totalHostCount),
            IsMuted = isMuted,
            Headline = isMuted
            ? MobileLangResources.Get(MobileLangResourceKind.WidgetMutedHeadline)
            : MobileLangResources.Get(MobileLangResourceKind.WidgetIdleHeadline),
            Subtitle = isMuted
            ? MobileLangResources.Get(MobileLangResourceKind.WidgetMutedSubtitle)
            : totalHostCount > 0
                ? MobileLangResources.Format(MobileLangResourceKind.WidgetOnlineHostsFormat, Math.Max(0, onlineHostCount), Math.Max(0, totalHostCount))
                : MobileLangResources.Get(MobileLangResourceKind.WidgetIdleSubtitle),
            ShortChip = "",
            PrimaryDeepLink = "octopus://activity",
            DispatchDeepLink = "octopus://dispatch",
            VoiceDispatchDeepLink = "octopus://dispatch?mode=voice",
            ScanDeepLink = "octopus://scan",
            UpdatedAtUnixMs = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
            RecentItems = [],
            QuickTargets = quickTargets ?? [],
        };

    public static MobileWidgetSnapshot FromLiveStatus(
        MobileLiveStatusSnapshot snapshot,
        DateTimeOffset? nowUtc = null,
        int onlineHostCount = 0,
        int totalHostCount = 0,
        bool isMuted = false,
        List<MobileWidgetRecentItem>? recentItems = null,
        List<MobileWidgetQuickTarget>? quickTargets = null) => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Stage = snapshot.Stage switch
            {
                MobileLiveStatusStage.WaitingApproval => "waiting_approval",
                MobileLiveStatusStage.Error => "error",
                MobileLiveStatusStage.Completed => "completed",
                _ => "running",
            },
            RunningCount = Math.Max(0, snapshot.RunningCount),
            PendingApprovalCount = Math.Max(0, snapshot.PendingApprovalCount),
            ErrorCount = Math.Max(0, snapshot.ErrorCount),
            OnlineHostCount = Math.Max(0, onlineHostCount),
            TotalHostCount = Math.Max(0, totalHostCount),
            IsMuted = isMuted,
            Headline = BackgroundNotificationMonitor.SanitizeLockScreenText(snapshot.Headline, 48),
            Subtitle = BackgroundNotificationMonitor.SanitizeLockScreenText(snapshot.Subtitle, 64),
            ShortChip = BackgroundNotificationMonitor.SanitizeLockScreenText(snapshot.ShortChipText, 10),
            PrimaryDeepLink = !string.IsNullOrWhiteSpace(snapshot.DeepLinkUri) && snapshot.DeepLinkUri.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? snapshot.DeepLinkUri
            : "octopus://activity",
            DispatchDeepLink = "octopus://dispatch",
            VoiceDispatchDeepLink = "octopus://dispatch?mode=voice",
            ScanDeepLink = "octopus://scan",
            UpdatedAtUnixMs = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
            RecentItems = recentItems ?? [],
            QuickTargets = quickTargets ?? [],
        };

    /// <summary>
    /// Collects lock-screen-safe host counts, top active sessions, and top Bot/Project quick targets from the live workspace.
    /// </summary>
    public static (int OnlineHosts, int TotalHosts, List<MobileWidgetRecentItem> RecentItems, List<MobileWidgetQuickTarget> QuickTargets)
        CollectWorkspaceContext(IRemoteWorkspace workspace, MobilePreferences prefs)
    {
        var onlineHosts = 0;
        var totalHosts = 0;
        List<(int Priority, MobileWidgetRecentItem Item)> candidates = [];
        List<MobileWidgetQuickTarget> quickTargets = [];

        try
        {
            var pairedHosts = workspace.Hosts
                .Where(h => h.IsPaired)
                .OrderByDescending(h => h.IsOnline)
                .ToList();

            totalHosts = pairedHosts.Count;
            foreach (var host in pairedHosts)
            {
                if (host.IsOnline) onlineHosts++;

                if (host.IsOnline && !prefs.IsHostNotificationMuted(host.Id))
                {
                    foreach (var project in host.Projects)
                    {
                        foreach (var session in project.Sessions)
                        {
                            var (priority, stage, category) = session.Activity switch
                            {
                                SessionActivity.Waiting => (0, "waiting_approval", MobileNotificationCategory.Approval),
                                SessionActivity.Error => (1, "error", MobileNotificationCategory.Failed),
                                SessionActivity.Working => (2, "running", MobileNotificationCategory.Completed),
                                _ => (-1, "", MobileNotificationCategory.Completed),
                            };
                            if (priority < 0) continue;

                            var title = BackgroundNotificationMonitor.SanitizeLockScreenText(project.Name, 32);
                            var subtitle = BackgroundNotificationMonitor.SanitizeLockScreenText(host.Name, 28);
                            var deepLink = SessionDeepLink.BuildUri(host.Id, project.Id, session.Id, entryId: null, category);
                            candidates.Add((priority, new MobileWidgetRecentItem
                            {
                                Stage = stage,
                                Title = title.Length > 0 ? title : "Octopus",
                                Subtitle = subtitle,
                                DeepLinkUri = deepLink,
                            }));
                        }
                    }
                }

                if (quickTargets.Count < MaxQuickTargets)
                {
                    foreach (var bot in host.Bots)
                    {
                        if (quickTargets.Count >= MaxQuickTargets) break;
                        var key = $"bot:{host.Id}:{bot.Id}";
                        quickTargets.Add(new MobileWidgetQuickTarget
                        {
                            Key = key,
                            Kind = "bot",
                            Label = BackgroundNotificationMonitor.SanitizeLockScreenText(bot.Name, 24),
                            HostName = BackgroundNotificationMonitor.SanitizeLockScreenText(host.Name, 24),
                            IsOnline = host.IsOnline,
                            DeepLinkUri = ShareDispatchDeepLink.BuildDispatchUri(null, null, key).AbsoluteUri,
                        });
                    }
                }

                if (quickTargets.Count < MaxQuickTargets)
                {
                    foreach (var project in host.Projects)
                    {
                        if (quickTargets.Count >= MaxQuickTargets) break;
                        var key = $"proj:{host.Id}:{project.Id}";
                        quickTargets.Add(new MobileWidgetQuickTarget
                        {
                            Key = key,
                            Kind = "project",
                            Label = BackgroundNotificationMonitor.SanitizeLockScreenText(project.Name, 24),
                            HostName = BackgroundNotificationMonitor.SanitizeLockScreenText(host.Name, 24),
                            IsOnline = host.IsOnline,
                            DeepLinkUri = ShareDispatchDeepLink.BuildDispatchUri(null, null, key).AbsoluteUri,
                        });
                    }
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Collection changed concurrently on UI thread; caller will resync on the next tick.
        }

        var recent = candidates
            .OrderBy(c => c.Priority)
            .Take(MaxRecentItems)
            .Select(c => c.Item)
            .ToList();

        return (onlineHosts, totalHosts, recent, quickTargets);
    }
}

/// <summary>Supported home-screen widget card sizes/types across Android/HyperOS and iOS.</summary>
public enum MobileWidgetKind
{
    StatusBar4x1 = 0,
    QuickTools2x2 = 1,
    FleetDashboard4x2 = 2,
}

/// <summary>Supported control center / Quick Settings tile actions.</summary>
public enum MobileControlTileKind
{
    QuickDispatch = 0,
    FleetStatus = 1,
    MuteToggle = 2,
}

/// <summary>Outcome of asking the OS to pin a widget card or add a Control Center tile.</summary>
public enum MobileSystemToolActionResult
{
    Requested = 0,
    ManualGuideNeeded = 1,
    Unsupported = 2,
}

/// <summary>
/// Platform bridge for OS-level home-screen widgets, Quick Settings / Control Center controls,
/// and dynamic App Shortcuts (Android/Xiaomi HyperOS &amp; iOS 18+).
/// </summary>
public interface IMobileSystemToolsPlatform
{
    /// <summary>True on iOS and Android where Settings displays the Widgets &amp; Control Center section.</summary>
    bool SupportsSettingsSection { get; }

    /// <summary>True when the OS supports programmatic home-screen widget pinning (Android 8+).</summary>
    bool CanPinWidgets { get; }

    /// <summary>True when the OS supports requesting Quick Settings tile addition (Android 13+).</summary>
    bool CanAddControlTiles { get; }

    /// <summary>True on iOS where Control Center &amp; Home Screen widgets are added via system UI.</summary>
    bool SupportsControlCenterGuide { get; }

    Task<MobileSystemToolActionResult> RequestPinWidgetAsync(MobileWidgetKind kind, CancellationToken cancellationToken = default);

    Task<MobileSystemToolActionResult> RequestAddControlTileAsync(MobileControlTileKind kind, CancellationToken cancellationToken = default);

    void SyncDynamicShortcuts(IReadOnlyList<MobileWidgetQuickTarget> targets);

    void RefreshSystemTools();
}

public sealed class NoOpMobileSystemToolsPlatform : IMobileSystemToolsPlatform
{
    public static NoOpMobileSystemToolsPlatform Instance { get; } = new();

    private NoOpMobileSystemToolsPlatform()
    {
    }

    public bool SupportsSettingsSection => false;
    public bool CanPinWidgets => false;
    public bool CanAddControlTiles => false;
    public bool SupportsControlCenterGuide => false;

    public Task<MobileSystemToolActionResult> RequestPinWidgetAsync(MobileWidgetKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(MobileSystemToolActionResult.Unsupported);

    public Task<MobileSystemToolActionResult> RequestAddControlTileAsync(MobileControlTileKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(MobileSystemToolActionResult.Unsupported);

    public void SyncDynamicShortcuts(IReadOnlyList<MobileWidgetQuickTarget> targets) { }

    public void RefreshSystemTools() { }
}

/// <summary>Platform bridge persisting zero-plaintext widget snapshots and notifying OS home-screen widgets to redraw.</summary>
public interface IMobileWidgetSnapshotStore
{
    void Save(MobileWidgetSnapshot snapshot);
    MobileWidgetSnapshot? Load();
}

public sealed class NoOpMobileWidgetSnapshotStore : IMobileWidgetSnapshotStore
{
    public static NoOpMobileWidgetSnapshotStore Instance { get; } = new();

    private NoOpMobileWidgetSnapshotStore()
    {
    }

    public void Save(MobileWidgetSnapshot snapshot) { }
    public MobileWidgetSnapshot? Load() => null;
}

/// <summary>Atomic JSON file store (<c>widget-snapshot.json</c>) used by Android AppWidgetProvider and iOS WidgetKit App Groups.</summary>
public sealed class JsonMobileWidgetSnapshotStore : IMobileWidgetSnapshotStore
{
    public const string FileName = "widget-snapshot.json";

    private readonly string _filePath;
    private readonly Action<MobileWidgetSnapshot>? _onSaved;
    private readonly Lock _gate = new();

    public JsonMobileWidgetSnapshotStore(string directory, Action<MobileWidgetSnapshot>? onSaved = null)
    {
        _filePath = Path.Combine(directory, FileName);
        _onSaved = onSaved;
    }

    public string FilePath => _filePath;

    public void Save(MobileWidgetSnapshot snapshot)
    {
        try
        {
            var json = JsonSerializer.Serialize(snapshot, WidgetSnapshotJsonContext.Default.MobileWidgetSnapshot);
            lock (_gate)
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _filePath, overwrite: true);
            }
            _onSaved?.Invoke(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MobileDiagnostics.Warn("WIDGET", $"Failed to save widget snapshot: {ex.Message}");
        }
    }

    public MobileWidgetSnapshot? Load()
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_filePath)) return null;
                var json = File.ReadAllText(_filePath);
                return JsonSerializer.Deserialize(json, WidgetSnapshotJsonContext.Default.MobileWidgetSnapshot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(MobileWidgetSnapshot))]
[JsonSerializable(typeof(MobileWidgetRecentItem))]
[JsonSerializable(typeof(MobileWidgetQuickTarget))]
internal sealed partial class WidgetSnapshotJsonContext : JsonSerializerContext;
