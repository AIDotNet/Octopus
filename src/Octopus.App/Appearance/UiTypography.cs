using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Octopus.Core.Settings;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.Appearance;

/// <summary>Normalized user typography overrides for the desktop UI (null fields follow theme/density defaults).</summary>
public sealed record UiTypographySpec(string? FontFamily, double? FontSize)
{
    public static UiTypographySpec Default { get; } = new(null, null);

    public bool HasCustomFontFamily => !string.IsNullOrWhiteSpace(FontFamily);

    public bool HasCustomFontSize => FontSize is not null;

    public bool IsDefault => !HasCustomFontFamily && !HasCustomFontSize;

    public static UiTypographySpec From(AppearanceSettings? appearance) =>
        appearance is null
            ? Default
            : new(
                AppearanceSettings.NormalizeFontFamily(appearance.FontFamily),
                AppearanceSettings.NormalizeFontSize(appearance.FontSize));
}

/// <summary>Derived typography ramp and text-row heights computed from a custom base UI font size (8–24).</summary>
public sealed record UiTypographyScale(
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
    public static UiTypographyScale Compute(UiDensityMetrics metrics, double fontSize)
    {
        var clamped = AppearanceSettings.NormalizeFontSize(fontSize)
            ?? Math.Clamp(metrics.TypeBase, AppearanceSettings.MinFontSize, AppearanceSettings.MaxFontSize);
        var scale = clamped / metrics.TypeBase;
        var heightScale = Math.Max(1.0, scale);

        return new UiTypographyScale(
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

    // Round to whole pixels so 100% DPI (96 DPI) glyph rasterization and row heights stay on integer pixel boundaries.
    private static double Round(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);
}

/// <summary>Builds the Arc theme preset and dynamic resources for user-configured interface font and font size.</summary>
public static class UiTypography
{
    public const string PresetSlot = "octopus.typography";

    /// <summary>Validates and normalizes a font family string for Arc token overrides; invalid values fall back to null.</summary>
    public static string? TryNormalizeArcFontFamily(string? fontFamily)
    {
        var normalized = AppearanceSettings.NormalizeFontFamily(fontFamily);
        if (normalized is null)
        {
            return null;
        }
        try
        {
            var parsed = FontFamily.Parse(normalized);
            return parsed.FamilyNames.Count > 0 ? normalized : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or UriFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds an <see cref="ArcThemePreset"/> in <see cref="PresetSlot"/> for the active overrides, or returns null
    /// when both font family and font size follow the active theme/density defaults.
    /// </summary>
    public static ArcThemePreset? BuildPreset(UiDensityMetrics metrics, UiTypographySpec typography)
    {
        var validFontFamily = TryNormalizeArcFontFamily(typography.FontFamily);
        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (validFontFamily is null && fontSize is null)
        {
            return null;
        }

        void Fill(ArcThemePresetBuilder b)
        {
            if (validFontFamily is not null)
            {
                // Override UI body & display fonts only; keep MonoFontFamily and Terminal fonts independent.
                b.Token(nameof(ArcDesignTokenKind.BodyFontFamily), validFontFamily)
                 .Token(nameof(ArcDesignTokenKind.DisplayFontFamily), validFontFamily);
            }
            if (fontSize is { } size)
            {
                var s = UiTypographyScale.Compute(metrics, size);
                b.Token(nameof(ArcDesignTokenKind.TypeXS), Num(s.TypeXS))
                 .Token(nameof(ArcDesignTokenKind.TypeSM), Num(s.TypeSM))
                 .Token(nameof(ArcDesignTokenKind.TypeBase), Num(s.TypeBase))
                 .Token(nameof(ArcDesignTokenKind.TypeLG), Num(s.TypeLG))
                 .Token(nameof(ArcDesignTokenKind.TypeXL), Num(s.TypeXL))
                 .Token(nameof(ArcDesignTokenKind.Type2XL), Num(s.Type2XL))
                 .Token("DockTab", "FontSize", Num(s.DockTabFontSize))
                 .Token("Sidebar", "RowFontSize", Num(s.SidebarRowFontSize));

                if (size > metrics.TypeBase)
                {
                    b.Token("ControlSizeSM", Num(s.ControlSizeSM))
                     .Token("ControlSizeMD", Num(s.ControlSizeMD))
                     .Token("ControlSizeLG", Num(s.ControlSizeLG))
                     .Token("Select", "OptionHeight", Num(s.SelectOptionHeight))
                     .Token("DockTab", "Height", Num(s.DockTabHeight))
                     .Token("Sidebar", "RowHeight", Num(s.SidebarRowHeight))
                     .Token("Sidebar", "NestedRowHeight", Num(s.SidebarNestedRowHeight))
                     .Token("Sidebar", "SectionHeaderHeight", Num(s.SidebarSectionHeaderHeight));
                }
            }
        }

        return ArcThemePreset.Create(PresetSlot, p =>
        {
            p.ForLight(Fill);
            p.ForDark(Fill);
        }, slot: PresetSlot);
    }

    /// <summary>
    /// Computes the effective top-row / dock tab strip height so enlarged dock tabs never clip inside their strip.
    /// </summary>
    public static double ResolveTopRowHeight(UiDensityMetrics metrics, UiTypographySpec typography)
    {
        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is null || fontSize.Value <= metrics.TypeBase)
        {
            return metrics.TopRowHeight;
        }
        var s = UiTypographyScale.Compute(metrics, fontSize.Value);
        var stripPadding = Math.Max(0, metrics.TopRowHeight - metrics.DockTabHeight);
        return Math.Max(metrics.TopRowHeight, Round(s.DockTabHeight + stripPadding));
    }

    /// <summary>
    /// Scales text-bearing row heights in <paramref name="resources"/> when a custom UI font size exceeds the active
    /// density's base size, preventing vertical clipping while leaving default typography untouched.
    /// </summary>
    public static void WriteScaledResources(IResourceDictionary resources, UiDensityMetrics metrics, UiTypographySpec typography)
    {
        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is null || fontSize.Value <= metrics.TypeBase)
        {
            return;
        }
        var heightScale = fontSize.Value / metrics.TypeBase;
        resources["OctopusTopRowHeight"] = ResolveTopRowHeight(metrics, typography);
        resources["OctopusItemRowHeight"] = Round(metrics.ItemRowHeight * heightScale);
        resources["OctopusFileTreeRowHeight"] = Round(metrics.FileTreeRowHeight * heightScale);
        resources["OctopusGitGroupHeight"] = Round(metrics.GitGroupHeight * heightScale);
        resources["OctopusGitRowHeight"] = Round(metrics.GitRowHeight * heightScale);
        resources["OctopusSearchRowHeight"] = Round(metrics.SearchRowHeight * heightScale);
        resources["OctopusLauncherRowHeight"] = Round(metrics.LauncherRowHeight * heightScale);
        resources["OctopusLauncherModelRowHeight"] = Round(metrics.LauncherModelRowHeight * heightScale);
        var composerControlHeight = Round(metrics.AgentGuiComposerControlHeight * heightScale);
        resources["OctopusAgentGuiComposerControlHeight"] = composerControlHeight;
        resources["OctopusAgentGuiComposerCapsuleInnerHeight"] = Math.Max(16, composerControlHeight - 6);
        resources["OctopusAgentGuiComposerSendButtonSize"] = Round(metrics.AgentGuiComposerSendButtonSize * heightScale);
        resources["OctopusAgentGuiComposerLineHeight"] = Round(metrics.AgentGuiComposerLineHeight * heightScale);
    }

    // Keep scaled row heights on integer pixels so 100% DPI lists never accumulate sub-pixel vertical drift.
    private static double Round(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);

    private static string Num(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
