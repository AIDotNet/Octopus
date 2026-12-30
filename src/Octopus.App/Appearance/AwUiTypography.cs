using System.Globalization;
using System.Runtime.CompilerServices;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using Octopus.Core.Settings;

namespace Octopus.App.Appearance;

/// <summary>Normalized user typography overrides for the desktop UI (null fields follow theme/density defaults).</summary>
public sealed record AwUiTypographySpec(string? FontFamily, double? FontSize)
{
    public static AwUiTypographySpec Default { get; } = new(null, null);

    public bool HasCustomFontFamily => !string.IsNullOrWhiteSpace(FontFamily);

    public bool HasCustomFontSize => FontSize is not null;

    public bool IsDefault => !HasCustomFontFamily && !HasCustomFontSize;

    public static AwUiTypographySpec From(AppearanceSettings? appearance) =>
        appearance is null
            ? Default
            : new(
                AppearanceSettings.NormalizeFontFamily(appearance.FontFamily),
                AppearanceSettings.NormalizeFontSize(appearance.FontSize));
}

/// <summary>Derived typography ramp and text-row heights computed from a custom base UI font size (8–24).</summary>
public sealed record AwUiTypographyScale(
    double TypeXS,
    double TypeSM,
    double TypeBase,
    double TypeLG,
    double TypeXL,
    double Type2XL,
    double DockTabFontSize,
    double SidebarRowFontSize,
    double ControlSizeSM,
    double ControlSizeMD,
    double ControlSizeLG,
    double SelectOptionHeight,
    double DockTabHeight,
    double SidebarRowHeight,
    double SidebarNestedRowHeight,
    double SidebarSectionHeaderHeight)
{
    public static AwUiTypographyScale Compute(AwUiDensityMetrics metrics, double fontSize)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var clamped = AppearanceSettings.NormalizeFontSize(fontSize)
            ?? Math.Clamp(metrics.TypeBase, AppearanceSettings.MinFontSize, AppearanceSettings.MaxFontSize);
        var scale = clamped / metrics.TypeBase;
        var heightScale = Math.Max(1.0, scale);

        return new AwUiTypographyScale(
            TypeXS: Round(Math.Max(7.0, metrics.TypeXS * scale)),
            TypeSM: Round(Math.Max(7.0, metrics.TypeSM * scale)),
            TypeBase: clamped,
            TypeLG: Round(Math.Max(clamped + 1.0, metrics.TypeLG * scale)),
            TypeXL: Round(Math.Max(clamped + 2.0, metrics.TypeXL * scale)),
            Type2XL: Round(Math.Max(clamped + 4.0, 24.0 * scale)),
            DockTabFontSize: Round(Math.Max(7.0, metrics.DockTabFontSize * scale)),
            SidebarRowFontSize: Round(Math.Max(7.0, metrics.SidebarRowFontSize * scale)),
            ControlSizeSM: Round(metrics.ControlSizeSM * heightScale),
            ControlSizeMD: Round(metrics.ControlSizeMD * heightScale),
            ControlSizeLG: Round(metrics.ControlSizeLG * heightScale),
            SelectOptionHeight: Round(metrics.SelectOptionHeight * heightScale),
            DockTabHeight: Round(metrics.DockTabHeight * heightScale),
            SidebarRowHeight: Round(metrics.SidebarRowHeight * heightScale),
            SidebarNestedRowHeight: Round(metrics.SidebarNestedRowHeight * heightScale),
            SidebarSectionHeaderHeight: Round(metrics.SidebarSectionHeaderHeight * heightScale));
    }

    private static double Round(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);
}

/// <summary>Builds CSS custom property overrides for user-configured interface font and font size.</summary>
public static class AwUiTypography
{
    public const string PresetSlot = "octopus.typography";

    /// <summary>CSS variable carrying the custom agent chat font family stack.</summary>
    public const string AgentChatFontFamilyVariable = "--octopus-agent-chat-font-family";

    /// <summary>CSS variable carrying the custom agent chat font size in pixels.</summary>
    public const string AgentChatFontSizeVariable = "--octopus-agent-chat-font-size";

    /// <summary>Default agent chat Markdown font size used when no custom size is configured.</summary>
    public const double DefaultAgentChatFontSize = 14.0;

    private static readonly string[] AgentChatMarkdownFallbackFamilies =
    [
        "Inter",
        "-apple-system",
        "SF Pro Text",
        "Segoe UI",
        "PingFang SC",
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "Hiragino Sans GB",
        "HarmonyOS Sans SC",
        "Noto Sans CJK SC",
        "Noto Sans SC",
        "Source Han Sans SC",
        "WenQuanYi Micro Hei",
        "sans-serif",
    ];

    /// <summary>
    /// Cross-platform UI body font stack with explicit Simplified Chinese sans-serif fallbacks after Geist so
    /// CJK text never falls through to English-OS mixed-font fallbacks (e.g. Yu Gothic UI + Microsoft YaHei UI).
    /// </summary>
    public const string DefaultBodyFontStack =
        "\"Geist\", Inter, -apple-system, \"SF Pro Text\", \"Segoe UI\", \"PingFang SC\", \"Microsoft YaHei UI\", \"Microsoft YaHei\", \"Hiragino Sans GB\", \"HarmonyOS Sans SC\", \"Noto Sans CJK SC\", \"Noto Sans SC\", \"Source Han Sans SC\", \"WenQuanYi Micro Hei\", sans-serif";

    /// <summary>Cross-platform monospace font stack with explicit CJK sans-serif fallbacks.</summary>
    public const string DefaultMonoFontStack =
        "\"Geist Mono\", Menlo, \"Cascadia Mono\", Consolas, \"DejaVu Sans Mono\", \"PingFang SC\", \"Microsoft YaHei UI\", \"Microsoft YaHei\", \"Noto Sans CJK SC\", \"Noto Sans SC\", monospace";

    private static readonly string[] DefaultCjkFallbackFamilies =
    [
        "PingFang SC",
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "Hiragino Sans GB",
        "HarmonyOS Sans SC",
        "Noto Sans CJK SC",
        "Noto Sans SC",
        "Source Han Sans SC",
        "WenQuanYi Micro Hei",
    ];

    private static readonly FontWeight[] CjkFallbackWeights =
    [
        FontWeight.Light,
        FontWeight.Normal,
        FontWeight.Medium,
        FontWeight.SemiBold,
        FontWeight.Bold,
    ];

    // Simplified Chinese probe characters spanning both JIS-shared Han (中/文/置) and SC-only Han (设/汉)
    // so Japanese/Korean-only or Latin-only fonts are never accepted as the Simplified Chinese fallback.
    private static readonly int[] CjkProbeCodePoints = ['中', '文', '设', '置', '汉'];

    private static readonly ConditionalWeakTable<FontCollection, StrongBox<bool>> RegisteredCjkCollections = new();

    /// <summary>
    /// Registers the platform's primary Simplified Chinese UI sans-serif family (across weights) directly into
    /// <paramref name="fonts"/> so <see cref="FontCollection.Fallback"/> resolves every Han character to one
    /// consistent family instead of falling through to English-OS native fallback (which mixes JP/SC fonts of
    /// differing glyph sizes on en-US Windows/macOS/Linux, #549). Idempotent per <see cref="FontCollection"/>.
    /// </summary>
    public static string? RegisterSystemCjkFallback(
        FontCollection fonts,
        IReadOnlyList<string>? preferredFamilies = null)
    {
        ArgumentNullException.ThrowIfNull(fonts);

        var marker = RegisteredCjkCollections.GetOrCreateValue(fonts);
        if (marker.Value)
        {
            return null;
        }

        var candidates = preferredFamilies is { Count: > 0 } ? preferredFamilies : DefaultCjkFallbackFamilies;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var normalQuery = new FontQuery([candidate], FontWeight.Normal, FontStyle.Normal, FontStretch.Normal);
            var normalFace = fonts.Match(in normalQuery);
            if (!IsMatchingCjkFace(normalFace, candidate))
            {
                continue;
            }

            // Collect every weight BEFORE calling Register() so Match() keeps querying the system provider
            // instead of short-circuiting on the first weight registered into _byFamily.
            var facesToRegister = new List<FontFace>(CjkFallbackWeights.Length);
            var seenKeys = new HashSet<(string Family, int Weight, FontStyle Style)>();
            foreach (var weight in CjkFallbackWeights)
            {
                var query = new FontQuery([candidate], weight, FontStyle.Normal, FontStretch.Normal);
                var matched = fonts.Match(in query);
                if (!IsMatchingCjkFace(matched, candidate))
                {
                    continue;
                }

                var key = (matched!.Descriptor.FamilyName, matched.Descriptor.Weight.Value, matched.Descriptor.Style);
                if (seenKeys.Add(key) && !facesToRegister.Any(existing => ReferenceEquals(existing, matched)))
                {
                    facesToRegister.Add(matched);
                }
            }

            if (facesToRegister.Count == 0)
            {
                continue;
            }

            foreach (var face in facesToRegister)
            {
                fonts.Register(face);
            }

            marker.Value = true;
            return facesToRegister[0].Descriptor.FamilyName;
        }

        marker.Value = true;
        return null;
    }

    /// <summary>
    /// Synchronizes the process UI culture with Octopus's configured UI language before AwAUI initializes
    /// text layout locale state, so native font fallback honors zh-CN on English operating systems (#549).
    /// </summary>
    public static void SyncProcessUiCulture(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        try
        {
            var culture = CultureInfo.GetCultureInfo(language.Trim());
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch (CultureNotFoundException)
        {
            // Ignore unknown custom language codes.
        }
    }

    private static bool IsMatchingCjkFace(FontFace? face, string requestedFamily)
    {
        if (face is null)
        {
            return false;
        }

        var actualFamily = face.Descriptor.FamilyName;
        if (string.IsNullOrWhiteSpace(actualFamily))
        {
            return false;
        }

        var familyMatches = string.Equals(actualFamily, requestedFamily, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(requestedFamily, "PingFang SC", StringComparison.OrdinalIgnoreCase)
                && string.Equals(actualFamily, ".PingFang UI SC", StringComparison.OrdinalIgnoreCase));
        if (!familyMatches)
        {
            return false;
        }

        foreach (var cp in CjkProbeCodePoints)
        {
            if (!face.TryGetGlyph(cp, out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Validates and normalizes a CSS font-family value; unsafe or blank values fall back to null.</summary>
    public static string? TryNormalizeCssFontFamily(string? fontFamily)
    {
        var normalized = AppearanceSettings.NormalizeFontFamily(fontFamily);
        if (normalized is null)
        {
            return null;
        }

        var doubleQuotes = 0;
        var singleQuotes = 0;
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch) || ch is ';' or '{' or '}' or '<' or '>')
            {
                return null;
            }

            if (ch == '"')
            {
                doubleQuotes++;
            }
            else if (ch == '\'')
            {
                singleQuotes++;
            }
        }

        if ((doubleQuotes & 1) != 0 || (singleQuotes & 1) != 0)
        {
            return null;
        }

        foreach (var part in normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part.Trim().Trim('"', '\'')))
            {
                return normalized;
            }
        }

        return null;
    }

    /// <summary>Computes the effective top-row / dock tab strip height so enlarged dock tabs never clip inside their strip.</summary>
    public static double ResolveTopRowHeight(AwUiDensityMetrics metrics, AwUiTypographySpec typography)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(typography);
        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is null || fontSize.Value <= metrics.TypeBase)
        {
            return metrics.TopRowHeight;
        }

        var s = AwUiTypographyScale.Compute(metrics, fontSize.Value);
        var stripPadding = Math.Max(0, metrics.TopRowHeight - metrics.DockTabHeight);
        return Math.Max(metrics.TopRowHeight, Round(s.DockTabHeight + stripPadding));
    }

    /// <summary>Writes font family, scaled typography tokens, and enlarged text-row heights into <paramref name="target"/>.</summary>
    public static void WriteCssVariables(
        IDictionary<string, string> target,
        AwUiDensityMetrics metrics,
        AwUiTypographySpec typography)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(typography);

        var validFontFamily = TryNormalizeCssFontFamily(typography.FontFamily);
        if (validFontFamily is not null)
        {
            var stack = BuildCustomFontStack(validFontFamily);
            target["--arc-font-body"] = stack;
            target["--arc-font-display"] = stack;
        }
        else
        {
            target["--arc-font-body"] = DefaultBodyFontStack;
            target["--arc-font-display"] = DefaultBodyFontStack;
        }

        target["--arc-font-mono"] = DefaultMonoFontStack;
        target["--arc-type-2xl"] = Px(24);

        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is { } size)
        {
            var s = AwUiTypographyScale.Compute(metrics, size);
            target["--arc-type-xs"] = Px(s.TypeXS);
            target["--arc-type-sm"] = Px(s.TypeSM);
            target["--arc-type-base"] = Px(s.TypeBase);
            target["--arc-type-lg"] = Px(s.TypeLG);
            target["--arc-type-xl"] = Px(s.TypeXL);
            target["--arc-type-2xl"] = Px(s.Type2XL);
            target["--arc-dock-tab-font-size"] = Px(s.DockTabFontSize);
            target["--arc-sidebar-row-font-size"] = Px(s.SidebarRowFontSize);

            if (size > metrics.TypeBase)
            {
                target["--arc-control-sm"] = Px(s.ControlSizeSM);
                target["--arc-control-md"] = Px(s.ControlSizeMD);
                target["--arc-control-lg"] = Px(s.ControlSizeLG);
                target["--arc-select-option-height"] = Px(s.SelectOptionHeight);
                target["--arc-dock-tab-height"] = Px(s.DockTabHeight);
                target["--arc-sidebar-row-height"] = Px(s.SidebarRowHeight);
                target["--arc-sidebar-nested-row-height"] = Px(s.SidebarNestedRowHeight);
                target["--arc-sidebar-section-header-height"] = Px(s.SidebarSectionHeaderHeight);

                var heightScale = size / metrics.TypeBase;
                var topRowHeight = ResolveTopRowHeight(metrics, typography);
                target["--octopus-top-row-height"] = Px(topRowHeight);
                target["--arc-dock-strip-height"] = Px(topRowHeight);
                target["--octopus-item-row-height"] = Px(Round(metrics.ItemRowHeight * heightScale));
                target["--octopus-file-tree-row-height"] = Px(Round(metrics.FileTreeRowHeight * heightScale));
                target["--octopus-git-group-height"] = Px(Round(metrics.GitGroupHeight * heightScale));
                target["--octopus-git-row-height"] = Px(Round(metrics.GitRowHeight * heightScale));
                target["--octopus-search-row-height"] = Px(Round(metrics.SearchRowHeight * heightScale));
                target["--octopus-launcher-row-height"] = Px(Round(metrics.LauncherRowHeight * heightScale));
                target["--octopus-launcher-model-row-height"] = Px(Round(metrics.LauncherModelRowHeight * heightScale));
                var composerControlHeight = Round(metrics.AgentGuiComposerControlHeight * heightScale);
                target["--octopus-agent-gui-composer-control-height"] = Px(composerControlHeight);
                target["--octopus-agent-gui-composer-capsule-inner-height"] = Px(Math.Max(16, composerControlHeight - 6));
                target["--octopus-agent-gui-composer-send-button-size"] = Px(Round(metrics.AgentGuiComposerSendButtonSize * heightScale));
                target["--octopus-agent-gui-composer-line-height"] = Px(Round(metrics.AgentGuiComposerLineHeight * heightScale));
            }
        }
        else
        {
            target["--arc-dock-strip-height"] = Px(ResolveTopRowHeight(metrics, typography));
        }
    }

    /// <summary>Writes agent chat font family and size CSS variables into <paramref name="target"/> when customized.</summary>
    public static void WriteAgentChatCssVariables(
        IDictionary<string, string> target,
        AwAgentChatTypographySpec typography)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(typography);

        var validFontFamily = TryNormalizeCssFontFamily(typography.FontFamily);
        if (validFontFamily is not null)
        {
            target[AgentChatFontFamilyVariable] = BuildCustomFontStack(validFontFamily);
        }

        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is { } size)
        {
            target[AgentChatFontSizeVariable] = Px(size);
        }
    }

    /// <summary>Builds the ordered Markdown font family list for a custom agent chat font, or null for Arc defaults.</summary>
    public static IReadOnlyList<string>? BuildAgentChatMarkdownFontFamilies(string? fontFamily)
    {
        var normalized = TryNormalizeCssFontFamily(fontFamily);
        if (normalized is null)
        {
            return null;
        }

        var families = new List<string>();
        foreach (var part in normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = part.Trim().Trim('"', '\'');
            if (!string.IsNullOrWhiteSpace(name))
            {
                families.Add(name);
            }
        }

        if (families.Count == 0)
        {
            return null;
        }

        foreach (var fallback in AgentChatMarkdownFallbackFamilies)
        {
            if (!families.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            {
                families.Add(fallback);
            }
        }

        return families;
    }

    private static string BuildCustomFontStack(string family)
    {
        if (family.Contains(',', StringComparison.Ordinal))
        {
            return family;
        }

        var quoted = family.StartsWith('"') || family.StartsWith('\'')
            ? family
            : $"\"{family.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        return $"{quoted}, {DefaultBodyFontStack}";
    }

    private static double Round(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);

    private static string Px(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
