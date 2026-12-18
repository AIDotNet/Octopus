using AwA.Arc;
using AwAUI.Svg;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Rendering;
using StreamMark.Core.Pacing;

namespace Octopus.App.Settings;

/// <summary>
/// Resolves optional store/service parameters passed to Settings pages, falling back to <see cref="AwAppHost"/>
/// only when the host container has already been initialized (never bootstrapping disk stores in isolated unit tests).
/// </summary>
public static class AwSettingsServices
{
    public static T? Resolve<T>(T? explicitInstance) where T : class =>
        explicitInstance ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<T>() : null);
}

/// <summary>
/// Localization helpers for AwAUI Settings views. Always prefers <see cref="AppLangResources.Get(AppLangResourceKind)"/>
/// and falls back to <see cref="AppLangResources.CurrentLanguage"/> bilingual copy for catalog items without a resource key.
/// </summary>
public static class AwSettingsText
{
    public static bool IsChinese =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(AppLangResourceKind key) => AppLangResources.Get(key);

    public static string Format(AppLangResourceKind key, params object?[] args) =>
        AppLangResources.Format(key, args);

    public static string Bi(string zh, string en) => IsChinese ? zh : en;

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value:0.#} {units[unit]}";
    }
}

/// <summary>Device scope option shown in the Settings target-device switcher.</summary>
public sealed record AwSettingsDeviceOption(
    string Key,
    string Name,
    string Subtitle,
    string BadgeText,
    bool IsLocal,
    bool IsCloud,
    bool IsOnline,
    bool IsConnecting = false)
{
    public const string LocalKey = "local";

    public static string RemoteKey(string hostId) => $"remote:{hostId}";

    public BadgeVariant BadgeVariant => this switch
    {
        { IsLocal: true } => BadgeVariant.Secondary,
        { IsCloud: true, IsOnline: true } => BadgeVariant.Accent,
        { IsOnline: true } => BadgeVariant.Success,
        { IsConnecting: true } => BadgeVariant.Warning,
        _ => BadgeVariant.Outline,
    };

    public string AvatarClass => this switch
    {
        { IsCloud: true } => "octo-settings-device-avatar cloud",
        { IsLocal: true } => "octo-settings-device-avatar",
        _ => "octo-settings-device-avatar remote",
    };

    public string StatusDotClass => this switch
    {
        { IsOnline: true } => "octo-settings-device-status-dot online",
        { IsConnecting: true } => "octo-settings-device-status-dot connecting",
        _ => "octo-settings-device-status-dot",
    };
}

/// <summary>One navigation section entry in the Settings sidebar.</summary>
public sealed record AwSettingsNavItem(
    string Key,
    Func<string> TitleFactory,
    SvgDocument Icon,
    bool IsDeviceScoped,
    string Keywords)
{
    public string Title => TitleFactory();
}

/// <summary>One grouped navigation section in the Settings sidebar.</summary>
public sealed record AwSettingsNavGroup(
    string Header,
    bool IsDeviceScoped,
    IReadOnlyList<AwSettingsNavItem> Items);

/// <summary>One clickable search match returned by <see cref="AwSettingsSearchCatalog"/>.</summary>
public sealed record AwSettingsSearchResult(
    string SectionKey,
    string SectionTitle,
    string Title,
    string Description,
    SvgDocument Icon);

/// <summary>Bilingual search catalog covering all Settings Center pages and key options.</summary>
public static class AwSettingsSearchCatalog
{
    private sealed record IndexedEntry(
        string SectionKey,
        string TitleZh,
        string TitleEn,
        string DescZh,
        string DescEn,
        string Keywords);

    private static readonly IndexedEntry[] Entries =
    [
        new("general", "语言与界面语言", "Language", "切换简体中文或英文界面", "Switch between Chinese and English UI", "language locale zh en 语言"),
        new("general", "开机自启动与静默托盘", "Startup & Tray", "开机自动启动、静默最小化到托盘、关闭窗口行为", "Launch at login, start in tray, close window action", "startup login tray close 托盘 自启动 关闭"),
        new("general", "通知与提示音", "Notifications", "系统通知、任务完成提醒、审批等待通知与提示音", "OS notifications, task complete, approval waiting, sound", "notifications sound alert 通知 提示音"),
        new("general", "存储、缓存与配置备份", "Cache & Backup", "清理图片与远程文件缓存、导出/导入备份与 Orca/T3 导入", "Clear disk cache, export/import backups, Orca/T3 import", "cache backup export import orca t3 缓存 备份 导入"),
        new("appearance", "主题与强调色", "Theme & Accent", "跟随系统 / 浅色 / 深色与 8 款强调色", "System, Light, Dark modes and 8 accent presets", "theme dark light accent color 主题 深色 浅色 强调色"),
        new("appearance", "字体、字号与界面风格", "Typography & Density", "紧凑 / 宽松布局密度、界面字体与字号滑块", "Compact/Comfortable density, UI font family and size", "font size density compact comfortable 字体 字号 紧凑 宽松"),
        new("appearance", "流式文字入场动效", "Streaming Text Reveal", "渐显、柔边、解码等流式输出入场动画与粒度", "Fade, soft edge, decode streaming reveal animations", "stream reveal animation fade decode 流式 动效 入场"),
        new("appearance", "工作台布局自定义", "Workbench Layout", "经典双栏、Codex 单栏树、专注模式与侧栏槽位", "Classic, Codex tree, Focus presets and sidebar slots", "layout classic codex focus sidebar 布局 双栏 单栏"),
        new("agents", "默认打开方式 (GUI / 终端)", "Default Surface (GUI / CLI)", "为支持 ACP 的智能体选择图形界面或终端模式", "Choose ACP GUI or Terminal CLI as default open surface", "agent surface gui terminal acp 智能体 界面 终端"),
        new("agents", "多智能体协作与 ACP 策略", "ACP & Multi-Agent Collab", "ACP 适配器策略、表单提问、客户端文件/终端托管与协作派活", "ACP adapter policy, elicitation, collab delegation", "acp adapter collab delegation proxy 协作 派活 代理"),
        new("providers", "模型提供商与 API 密钥", "Model Providers & API Keys", "管理 Anthropic / OpenAI / Gemini 兼容中转站与密钥", "Manage Anthropic, OpenAI, Gemini providers and secrets", "provider api key openrouter deepseek anthropic openai 提供商 密钥"),
        new("mcp", "MCP 服务与内置协作总线", "MCP Servers & Collab Bus", "配置 stdio / HTTP / SSE MCP 工具与一键常用模板", "Configure stdio/HTTP/SSE MCP servers and quick templates", "mcp stdio sse http tools collab filesystem playwright 服务"),
        new("skills", "技能库、项目记忆与同步路径", "Skills, Memory & Sync", "管理 SKILL.md 技能包、AGENTS.md 记忆与跨智能体目录同步", "Manage SKILL.md library, AGENTS.md memory, and sync locations", "skill memory agents.md claude.md locations sync 技能 记忆"),
        new("budget", "用量预算与熔断", "Usage Budget & Breaker", "配置日/周/月 USD 上限、按智能体/项目限额与超限保护", "Daily/weekly/monthly USD caps, per-agent and per-project limits", "budget spend limit usd circuit breaker 预算 熔断 上限"),
        new("workspace-cleanup", "工作区目录与自动清理", "Workspaces & Auto Cleanup", "设置 Git Worktree 根目录、手动检查与已合并/不活跃自动清理", "Configure worktree root, inspect workspaces, auto-cleanup rules", "workspace worktree git cleanup branch 工作区 清理 分支"),
    ];

    public static IReadOnlyList<AwSettingsSearchResult> Search(
        string? query,
        IReadOnlyList<AwSettingsNavItem> sections)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var needle = query.Trim();
        var sectionLookup = sections.ToDictionary(static s => s.Key, StringComparer.Ordinal);
        var results = new List<AwSettingsSearchResult>();
        var seenSections = new HashSet<string>(StringComparer.Ordinal);

        // 1. Direct section matches first
        foreach (var section in sections)
        {
            var title = section.Title;
            if (title.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || section.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || section.Keywords.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new AwSettingsSearchResult(
                    section.Key,
                    title,
                    title,
                    "",
                    section.Icon));
                seenSections.Add(section.Key);
            }
        }

        // 2. Specific setting-item matches
        foreach (var entry in Entries)
        {
            if (!sectionLookup.TryGetValue(entry.SectionKey, out var sec))
            {
                continue;
            }

            if (entry.TitleZh.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.TitleEn.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.DescZh.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.DescEn.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.Keywords.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                var itemTitle = AwSettingsText.Bi(entry.TitleZh, entry.TitleEn);
                var itemDesc = AwSettingsText.Bi(entry.DescZh, entry.DescEn);
                // Avoid duplicate exact title when section itself already matched with identical label
                if (seenSections.Contains(entry.SectionKey) && string.Equals(itemTitle, sec.Title, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                results.Add(new AwSettingsSearchResult(
                    sec.Key,
                    sec.Title,
                    itemTitle,
                    itemDesc,
                    sec.Icon));
            }
        }

        return results;
    }
}

/// <summary>
/// Maps Octopus streaming text reveal settings (<see cref="StreamRevealEffectValues"/> and
/// <see cref="StreamRevealUnitValues"/>) to AwAUI <see cref="StreamRevealOptions"/> and
/// <see cref="StreamPacerOptions"/> for the Appearance three-sentence lighthouse live preview.
/// </summary>
public static class AwStreamRevealHelper
{
    public static MarkdownServices CreatePreviewServices() => new()
    {
        Plugins = [new MarkdownHighlightPlugin()],
        ContextMenu = false,
    };

    public static StreamRevealUnit ParseUnit(string? unitKey) => StreamRevealUnitValues.Normalize(unitKey) switch
    {
        StreamRevealUnitValues.Word => StreamRevealUnit.Word,
        StreamRevealUnitValues.Phrase => StreamRevealUnit.Phrase,
        _ => StreamRevealUnit.Letter,
    };

    public static StreamRevealOptions ResolveRevealOptions(string? effectKey, string? unitKey)
    {
        var unit = ParseUnit(unitKey);
        return StreamRevealEffectValues.Normalize(effectKey) switch
        {
            StreamRevealEffectValues.None => StreamRevealOptions.None,
            StreamRevealEffectValues.SoftEdge => StreamRevealOptions.SoftEdge(unit: unit),
            StreamRevealEffectValues.Decode => StreamRevealOptions.Decode(unit: unit),
            StreamRevealEffectValues.PixelTrail => StreamRevealOptions.PixelTrail(unit: unit),
            StreamRevealEffectValues.BlurIn => StreamRevealOptions.BlurIn(unit: unit),
            StreamRevealEffectValues.Rise => StreamRevealOptions.Rise(unit: unit),
            _ => StreamRevealOptions.DefaultFade with { Unit = unit },
        };
    }

    public static StreamPacerOptions ResolvePacerOptions(string? unitKey)
    {
        var unit = ParseUnit(unitKey);
        return StreamPacerOptions.Default with { Unit = unit };
    }

    public static MarkdownStream CreatePreviewStream(
        MarkdownServices services,
        string? effectKey,
        string? unitKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        var pacing = ResolvePacerOptions(unitKey);
        var reveal = ResolveRevealOptions(effectKey, unitKey);
        var stream = services.CreateStream(pacing, smooth: true);
        stream.RevealOptions = reveal;
        stream.ShowCaret = false;
        return stream;
    }

    public static string ResolveDescription(string? effectKey) => StreamRevealEffectValues.Normalize(effectKey) switch
    {
        StreamRevealEffectValues.None => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectNoneDesc),
        StreamRevealEffectValues.SoftEdge => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectSoftEdgeDesc),
        StreamRevealEffectValues.Decode => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectDecodeDesc),
        StreamRevealEffectValues.PixelTrail => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectPixelTrailDesc),
        StreamRevealEffectValues.BlurIn => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectBlurInDesc),
        StreamRevealEffectValues.Rise => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectRiseDesc),
        _ => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectFadeDesc),
    };
}
