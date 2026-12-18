using System.Globalization;
using AwAUI.Svg;
using Octopus.App.Localization;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

/// <summary>Lucide SVG icons used across Bots views that are not part of the base ArcIcons subset.</summary>
public static class AwBotIcons
{
    public static SvgDocument Bot { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 8V4H8"/><rect width="16" height="12" x="4" y="8" rx="2"/><path d="M2 14h2"/><path d="M20 14h2"/><path d="M15 13v2"/><path d="M9 13v2"/></svg>""");

    public static SvgDocument Home { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M15 21v-8a1 1 0 0 0-1-1h-4a1 1 0 0 0-1 1v8"/><path d="M3 10a2 2 0 0 1 .709-1.528l7-5.999a2 2 0 0 1 2.582 0l7 5.999A2 2 0 0 1 21 10v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg>""");

    public static SvgDocument Radio { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4.9 19.1C1 15.2 1 8.8 4.9 4.9"/><path d="M7.8 16.2c-2.3-2.3-2.3-6.1 0-8.5"/><circle cx="12" cy="12" r="2"/><path d="M16.2 7.8c2.3 2.3 2.3 6.1 0 8.5"/><path d="M19.1 4.9C23 8.8 23 15.1 19.1 19"/></svg>""");

    public static SvgDocument Plug { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22v-5"/><path d="M9 8V2"/><path d="M15 8V2"/><path d="M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8Z"/></svg>""");

    public static SvgDocument Moon { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z"/></svg>""");

    public static SvgDocument Tags { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m15 5 6.3 6.3a2.4 2.4 0 0 1 0 3.4L17 19"/><path d="M9.586 5.586A2 2 0 0 0 8.172 5H3a1 1 0 0 0-1 1v5.172a2 2 0 0 0 .586 1.414L8.29 18.29a2.426 2.426 0 0 0 3.42 0l3.58-3.58a2.426 2.426 0 0 0 0-3.42z"/><circle cx="6.5" cy="9.5" r=".5" fill="currentColor"/></svg>""");

    public static SvgDocument GitPullRequest { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="18" cy="18" r="3"/><circle cx="6" cy="6" r="3"/><path d="M13 6h3a2 2 0 0 1 2 2v7"/><line x1="6" x2="6" y1="9" y2="21"/></svg>""");

    public static SvgDocument CalendarClock { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5"/><path d="M16 2v4"/><path d="M8 2v4"/><path d="M3 10h5"/><path d="M17.5 17.5 16 16.3V14"/><circle cx="16" cy="16" r="6"/></svg>""");

    public static SvgDocument CalendarRange { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect width="18" height="18" x="3" y="4" rx="2"/><path d="M16 2v4"/><path d="M3 10h18"/><path d="M8 2v4"/><path d="M17 14h-6"/><path d="M13 18H7"/><path d="M7 14h.01"/><path d="M17 18h.01"/></svg>""");
}

/// <summary>Authorized root directory entry granted to a local or remote Bot.</summary>
public sealed record AwBotAuthorizedRoot(string Path, string Scope, bool ReadOnly, bool Exists);

/// <summary>IM messaging channel binding summary displayed in Bot Channels &amp; #406 setup flows.</summary>
public sealed record AwBotChannelEntry(
    string Id,
    string Platform,
    string DisplayName,
    string DeliveryMode,
    string GroupPolicy,
    string PermissionMode,
    bool IsConnected,
    bool IsRemoteHost,
    string StatusText);

/// <summary>Multi-bot group room summary.</summary>
public sealed record AwBotGroupEntry(
    string Id,
    string Name,
    string HostDeviceKey,
    IReadOnlyList<string> MemberBotIds,
    string SharedDirectory,
    int PendingApprovals);

/// <summary>One message bubble rendered in Bot or Group conversation views.</summary>
public sealed record AwBotMessageItem(
    string Id,
    string SenderName,
    string Role,
    string Content,
    string Timestamp);

/// <summary>Workspace file entry displayed in the Bot right panel Files tab.</summary>
public sealed record AwBotWorkspaceFileEntry(
    string Name,
    string FullPath,
    string Kind,
    bool Exists);

/// <summary>
/// Compatibility shim retained for legacy test callers; returns empty collections so no fake demo Bots,
/// Groups, Channels, or Authorized Roots are ever fabricated in production or preview UI.
/// </summary>
public static class AwBotSampleData
{
    public static List<BotDefinition> CreateDefaultBots() => [];

    public static List<AwBotGroupEntry> CreateDefaultGroups() => [];

    public static List<AwBotChannelEntry> CreateDefaultChannels() => [];

    public static List<AwBotAuthorizedRoot> CreateDefaultAuthorizedRoots() => [];
}

/// <summary>Shared localization, avatar, and status formatting helpers for AwAUI Bots views.</summary>
public static class AwBotUiHelpers
{
    public const string DefaultAvatarColor = "#5B5BD6";

    public static bool IsZh =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string L(AppLangResourceKind key) => AppLangResources.Get(key);

    public static string Format(AppLangResourceKind key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, AppLangResources.Get(key), args);

    public static string GetInitial(string? name, string fallback = "B")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var trimmed = name.Trim();
        return trimmed.Length > 0 ? trimmed[..1].ToUpperInvariant() : fallback;
    }

    public static string NormalizeColor(string? color) =>
        string.IsNullOrWhiteSpace(color) ? DefaultAvatarColor : color.Trim();

    public static bool IsRemote(BotDefinition? bot) =>
        bot is not null && !string.Equals(bot.HostDeviceKey, "local", StringComparison.Ordinal);

    public static string FormatHostLabel(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey) || string.Equals(hostDeviceKey, "local", StringComparison.Ordinal))
        {
            return L(AppLangResourceKind.DeviceSectionLocal);
        }

        var colon = hostDeviceKey.IndexOf(':');
        return colon >= 0 && colon + 1 < hostDeviceKey.Length
            ? hostDeviceKey[(colon + 1)..]
            : hostDeviceKey;
    }

    public static string GetBotStatusKind(BotDefinition bot)
    {
        if (bot.IsPaused)
        {
            return "paused";
        }

        if (bot.Chats.Any(c => c.Status == BotChatStatus.Working))
        {
            return "running";
        }

        if (IsRemote(bot))
        {
            return "remote";
        }

        return "idle";
    }

    public static string FormatBotStatusSubtitle(BotDefinition bot)
    {
        var status = bot.IsPaused
            ? L(AppLangResourceKind.BotStatusPaused)
            : bot.Chats.Any(c => c.Status == BotChatStatus.Working)
                ? L(AppLangResourceKind.BotStatusWorking)
                : L(AppLangResourceKind.BotStatusIdle);

        if (IsRemote(bot))
        {
            return $"{status} · {FormatHostLabel(bot.HostDeviceKey)}";
        }

        if (!bot.IsPaused && bot.LookAroundEnabled)
        {
            return IsZh
                ? $"{status} · {L(AppLangResourceKind.BotSettingsLookAround)} ({bot.LookAroundIntervalHours}h)"
                : $"{status} · {L(AppLangResourceKind.BotSettingsLookAround)} ({bot.LookAroundIntervalHours}h)";
        }

        return $"{status} · {L(AppLangResourceKind.DeviceSectionLocal)}";
    }

    public static string FormatWorkItemStatus(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Planned => L(AppLangResourceKind.BotWorkItemStatusPlanned),
        BotWorkItemStatus.Working => L(AppLangResourceKind.BotWorkItemStatusWorking),
        BotWorkItemStatus.NeedsYou => L(AppLangResourceKind.BotWorkItemStatusNeedsYou),
        BotWorkItemStatus.Done => L(AppLangResourceKind.BotWorkItemStatusDone),
        BotWorkItemStatus.Canceled => L(AppLangResourceKind.BotWorkItemStatusCanceled),
        _ => status.ToString(),
    };

    public static string FormatPermissionMode(string? mode) => mode switch
    {
        "ask" => L(AppLangResourceKind.BotSettingsPermissionAsk),
        "read_only" => L(AppLangResourceKind.BotSettingsPermissionReadOnly),
        "auto" => L(AppLangResourceKind.BotSettingsPermissionAuto),
        _ => L(AppLangResourceKind.BotSettingsPermissionSameAsChat),
    };

    public static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp;
        if (delta.TotalMinutes < 1)
        {
            return IsZh ? "刚刚" : "now";
        }

        if (delta.TotalHours < 1)
        {
            var mins = Math.Max(1, (int)delta.TotalMinutes);
            return $"{mins}m";
        }

        if (delta.TotalDays < 1)
        {
            var hrs = Math.Max(1, (int)delta.TotalHours);
            return $"{hrs}h";
        }

        return timestamp.LocalDateTime.ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    public static IReadOnlyList<AwBotWorkspaceFileEntry> BuildBotWorkspaceFiles(BotDefinition bot, string? homeRoot = null)
    {
        var baseDir = !string.IsNullOrWhiteSpace(homeRoot)
            ? homeRoot!
            : !string.IsNullOrWhiteSpace(bot.WorkingDirectory)
                ? bot.WorkingDirectory!
                : bot.Slug;

        var entries = new List<AwBotWorkspaceFileEntry>();
        string[] coreFiles = ["SOUL.md", "MEMORY.md", "BOT.md", "AGENTS.md"];
        foreach (var fileName in coreFiles)
        {
            var fullPath = Path.Combine(baseDir, fileName);
            var exists = !string.IsNullOrWhiteSpace(homeRoot) && File.Exists(fullPath);
            entries.Add(new AwBotWorkspaceFileEntry(fileName, fullPath, "core", exists));
        }

        if (!string.IsNullOrWhiteSpace(homeRoot) && Directory.Exists(homeRoot))
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(homeRoot).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).Take(20))
                {
                    var name = Path.GetFileName(path);
                    if (coreFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
                        || string.Equals(name, "bot.json", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    entries.Add(new AwBotWorkspaceFileEntry(name, path, "workspace", Exists: true));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore inaccessible workspace directory during UI projection.
            }
        }

        return entries;
    }
}
