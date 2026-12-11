using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Deep-link builder and parser for system Share Sheet -> QuickDispatch (<c>octopus://dispatch?text=...&amp;title=...&amp;target=...</c>).
/// Strictly enforces the "no blind auto-send" invariant: shared content is always pre-filled into the visible
/// <c>QuickDispatchSheet</c> draft for user review and target confirmation before dispatch.
/// </summary>
public static class ShareDispatchDeepLink
{
    public const int MaxSharedTextChars = 3500;
    public const int MaxTitleChars = 160;

    public static Uri BuildDispatchUri(string? sharedText, string? title = null, string? targetKey = null)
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

        var raw = query.Count == 0
            ? "octopus://dispatch"
            : "octopus://dispatch?" + string.Join("&", query);
        return new Uri(raw, UriKind.Absolute);
    }

    public static bool TryParse(Uri uri, out string text, out string? title, out string? targetKey)
    {
        text = "";
        title = null;
        targetKey = null;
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

/// <summary>
/// Zero-plaintext Home Screen Widget status snapshot shared by Android <c>AppWidgetProvider</c> and iOS <c>WidgetKit</c>.
/// Contains only sanitized counts, short labels, and deep links—never code, commands, prompts, or secrets.
/// </summary>
public sealed class MobileWidgetSnapshot
{
    public string Stage { get; set; } = "idle";
    public int RunningCount { get; set; }
    public int PendingApprovalCount { get; set; }
    public int ErrorCount { get; set; }
    public string Headline { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string ShortChip { get; set; } = "";
    public string PrimaryDeepLink { get; set; } = "octopus://activity";
    public string DispatchDeepLink { get; set; } = "octopus://dispatch";
    public long UpdatedAtUnixMs { get; set; }

    public static MobileWidgetSnapshot CreateIdle(DateTimeOffset? nowUtc = null) => new()
    {
        Stage = "idle",
        RunningCount = 0,
        PendingApprovalCount = 0,
        ErrorCount = 0,
        Headline = MobileLangResources.Get(MobileLangResourceKind.WidgetIdleHeadline),
        Subtitle = MobileLangResources.Get(MobileLangResourceKind.WidgetIdleSubtitle),
        ShortChip = "",
        PrimaryDeepLink = "octopus://activity",
        DispatchDeepLink = "octopus://dispatch",
        UpdatedAtUnixMs = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
    };

    public static MobileWidgetSnapshot FromLiveStatus(MobileLiveStatusSnapshot snapshot, DateTimeOffset? nowUtc = null) => new()
    {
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
        Headline = BackgroundNotificationMonitor.SanitizeLockScreenText(snapshot.Headline, 48),
        Subtitle = BackgroundNotificationMonitor.SanitizeLockScreenText(snapshot.Subtitle, 64),
        ShortChip = BackgroundNotificationMonitor.SanitizeLockScreenText(snapshot.ShortChipText, 10),
        PrimaryDeepLink = !string.IsNullOrWhiteSpace(snapshot.DeepLinkUri) && snapshot.DeepLinkUri.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? snapshot.DeepLinkUri
            : "octopus://activity",
        DispatchDeepLink = "octopus://dispatch",
        UpdatedAtUnixMs = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
    };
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
internal sealed partial class WidgetSnapshotJsonContext : JsonSerializerContext;
