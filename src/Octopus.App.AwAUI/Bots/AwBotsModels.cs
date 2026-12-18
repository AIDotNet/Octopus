using System.Globalization;
using Octopus.App.Localization;
using Octopus.Core.Bots;

namespace Octopus.App.AwAUI.Bots;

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

        return IsRemote(bot)
            ? $"{status} · {FormatHostLabel(bot.HostDeviceKey)}"
            : $"{status} · {L(AppLangResourceKind.DeviceSectionLocal)}";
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
