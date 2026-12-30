using System.Globalization;
using AwA.Arc.Fonts;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CjkFontFallbackTests
{
    private static readonly string[] DefaultBodyFamilies =
    [
        "Geist",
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

    [Fact]
    public void WriteCssVariables_includes_cross_platform_cjk_fallbacks_in_body_display_mono_and_custom_stacks()
    {
        var metrics = AwUiDensityMetrics.For(Core.Settings.UiDensityValues.Comfortable);
        var defaultVars = new Dictionary<string, string>(StringComparer.Ordinal);
        AwUiTypography.WriteCssVariables(defaultVars, metrics, AwUiTypographySpec.Default);

        foreach (var key in new[] { "--arc-font-body", "--arc-font-display", "--arc-font-mono" })
        {
            var stack = defaultVars[key];
            Assert.Contains("PingFang SC", stack, StringComparison.Ordinal);
            Assert.Contains("Microsoft YaHei UI", stack, StringComparison.Ordinal);
            Assert.Contains("Microsoft YaHei", stack, StringComparison.Ordinal);
            Assert.Contains("Noto Sans CJK SC", stack, StringComparison.Ordinal);
        }

        var customVars = new Dictionary<string, string>(StringComparer.Ordinal);
        AwUiTypography.WriteCssVariables(customVars, metrics, new AwUiTypographySpec("Inter", null));
        Assert.StartsWith("\"Inter\", ", customVars["--arc-font-body"], StringComparison.Ordinal);
        Assert.Contains("Microsoft YaHei UI", customVars["--arc-font-body"], StringComparison.Ordinal);
        Assert.Contains("PingFang SC", customVars["--arc-font-body"], StringComparison.Ordinal);
    }

    [Fact]
    public void RegisterSystemCjkFallback_unifies_simplified_chinese_fallback_under_en_US_locale_and_keeps_geist_for_latin()
    {
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);

        var registered = AwUiTypography.RegisterSystemCjkFallback(fonts, AwPlatformRegistration.GetPreferredCjkFontFamilies());

        // Headless containers without CJK fonts may return null; when a system CJK font is available,
        // every Simplified Chinese character (both JIS-shared and SC-only) must resolve to that single family.
        if (registered is null)
        {
            return;
        }

        // Second call on the same FontCollection must be an idempotent no-op.
        Assert.Null(AwUiTypography.RegisterSystemCjkFallback(fonts, AwPlatformRegistration.GetPreferredCjkFontFamilies()));

        // Latin primary font must remain Geist.
        var latinQuery = new FontQuery(DefaultBodyFamilies, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal);
        var primary = fonts.Match(in latinQuery);
        Assert.NotNull(primary);
        Assert.Equal(ArcFonts.GeistFamily, primary!.Descriptor.FamilyName);

        // Mix of JIS-shared Han (中/文/置/字/系/统) and Simplified-only Han (设/显/体/页/关/闭) plus CJK punctuation.
        var sample = "英文操作系统下，中文字体显示设置页面关闭。";
        var resolvedFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in sample)
        {
            var face = fonts.Fallback(ch, in latinQuery, locale: "en-US");
            Assert.NotNull(face);
            resolvedFamilies.Add(face!.Descriptor.FamilyName);
        }

        var singleFamily = Assert.Single(resolvedFamilies);
        Assert.Equal(registered, singleFamily, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void RegisterSystemCjkFallback_rejects_latin_only_collections_and_unknown_families()
    {
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: false);

        var registered = AwUiTypography.RegisterSystemCjkFallback(fonts, ["NonExistentCjkFamily", "Geist"]);
        Assert.Null(registered);
    }

    [Fact]
    public void SyncProcessUiCulture_sets_valid_culture_and_ignores_invalid_values()
    {
        var previousCurrent = CultureInfo.CurrentUICulture;
        var previousDefault = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            AwUiTypography.SyncProcessUiCulture("zh-CN");
            Assert.Equal("zh-CN", CultureInfo.CurrentUICulture.Name);
            Assert.Equal("zh-CN", CultureInfo.DefaultThreadCurrentUICulture?.Name);

            AwUiTypography.SyncProcessUiCulture("   ");
            Assert.Equal("zh-CN", CultureInfo.CurrentUICulture.Name);

            AwUiTypography.SyncProcessUiCulture("invalid_not_a_culture_$$$");
            Assert.Equal("zh-CN", CultureInfo.CurrentUICulture.Name);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCurrent;
            CultureInfo.DefaultThreadCurrentUICulture = previousDefault;
        }
    }
}
