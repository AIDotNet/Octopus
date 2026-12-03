using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Octopus.Core.Settings;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Themes.Corners;

namespace Octopus.App.Appearance;

/// <summary>Keeps Arc's theme, layout style (density), UI typography and settings.json in step: applies saved choices at start-up and saves every change.</summary>
public sealed class ThemeService(ISettingsStore settings) : IDisposable
{
    private static UiDensityMetrics s_appliedMetrics = UiDensityMetrics.Compact;
    private static UiTypographySpec s_appliedTypography = UiTypographySpec.Default;

    private EventHandler<ArcThemeChangedEventArgs>? _tracker;

    /// <summary>The layout style currently applied to the application (<see cref="UiDensityMetrics.Compact"/> by default).</summary>
    public static UiDensityMetrics CurrentMetrics => s_appliedMetrics;

    /// <summary>The custom interface typography currently applied to the application.</summary>
    public static UiTypographySpec CurrentTypography => s_appliedTypography;

    /// <summary>The current layout style key (<c>compact</c> or <c>comfortable</c>).</summary>
    public string Density => UiDensityMetrics.Normalize(settings.Current.Appearance.Density);

    /// <summary>Metrics for the current layout style.</summary>
    public UiDensityMetrics Metrics => UiDensityMetrics.For(settings.Current.Appearance.Density);

    /// <summary>Custom interface font family name, or null when following the active theme's built-in font.</summary>
    public string? FontFamily => AppearanceSettings.NormalizeFontFamily(settings.Current.Appearance.FontFamily);

    /// <summary>Custom interface base font size (8–24), or null when following the active theme/density default.</summary>
    public double? FontSize => AppearanceSettings.NormalizeFontSize(settings.Current.Appearance.FontSize);

    /// <summary>The effective base UI font size currently in effect (custom size, or the active density's <see cref="UiDensityMetrics.TypeBase"/>).</summary>
    public double EffectiveFontSize => FontSize ?? Metrics.TypeBase;

    /// <summary>Current normalized interface typography settings.</summary>
    public UiTypographySpec Typography => UiTypographySpec.From(settings.Current.Appearance);

    /// <summary>Raised on the UI thread after the layout style changes.</summary>
    public event EventHandler<UiDensityMetrics>? DensityChanged;

    /// <summary>Raised on the UI thread after the custom interface font or font size changes.</summary>
    public event EventHandler<UiTypographySpec>? TypographyChanged;

    /// <summary>The theme of the first frame (passed to <c>WithTheme</c>).</summary>
    public void ApplyStartupTheme(ArcThemeBuilder theme)
    {
        var appearance = settings.Current.Appearance;
        var metrics = UiDensityMetrics.For(appearance.Density);
        var typography = UiTypographySpec.From(appearance);
        s_appliedMetrics = metrics;
        s_appliedTypography = typography;
        ConfigureWorkspace(theme, metrics, typography);
        theme.Appearance(Parse(appearance.Theme));
        if (appearance.Accent is not null && Color.TryParse(appearance.Accent, out var seed))
        {
            theme.Accent(seed);
        }
        else
        {
            theme.Accent(ArcAccentPreset.Neutral);
        }
    }

    /// <summary>
    /// Compact corners, density-appropriate Arc tokens, user typography overrides, and a dock layout that starts at the
    /// window's top edge: no padding around it, a thin gap between groups, and tab strips as tall as the top row (design 03 section 1.1).
    /// </summary>
    public static void ConfigureWorkspace(ArcThemeBuilder theme, UiDensityMetrics? metrics = null, UiTypographySpec? typography = null)
    {
        var resolved = metrics ?? UiDensityMetrics.Compact;
        var resolvedTypography = typography ?? s_appliedTypography;
        resolved.ApplyToArc(theme);
        if (Plugins.PluginThemes.ActiveComposed?.ExplicitCorners is { } themeCorners)
        {
            theme.Corners(ArcCornerStyle.Scale(themeCorners));
        }
        ApplyTypography(theme, resolved, resolvedTypography);
    }

    /// <summary>Applies user typography overrides as the final preset slot so custom fonts win over plugin themes while null falls back cleanly.</summary>
    public static void ApplyTypography(ArcThemeBuilder theme, UiDensityMetrics metrics, UiTypographySpec typography)
    {
        theme.RemovePreset(UiTypography.PresetSlot);
        if (UiTypography.BuildPreset(metrics, typography) is { } preset)
        {
            theme.Preset(preset);
        }
        var stripHeight = UiTypography.ResolveTopRowHeight(metrics, typography);
        theme.Token("DockGroupView", "StripHeight", stripHeight.ToString("0.##", CultureInfo.InvariantCulture));
    }

    /// <summary>Re-asserts the currently active user typography preset after plugin theme changes.</summary>
    internal static void ApplyCurrentTypography(ArcThemeBuilder theme) =>
        ApplyTypography(theme, s_appliedMetrics, s_appliedTypography);

    /// <summary>Writes the current layout style's and typography's dynamic resources into <see cref="Application.Current"/>.</summary>
    public void ApplyDensityResources()
    {
        var metrics = Metrics;
        var typography = Typography;
        s_appliedMetrics = metrics;
        s_appliedTypography = typography;
        WriteAppResources(metrics, typography);
    }

    /// <summary>Switches the interface layout style (<c>compact</c> or <c>comfortable</c>), applies it live and persists it.</summary>
    public void SetDensity(string? density)
    {
        var normalized = UiDensityMetrics.Normalize(density);
        var metrics = UiDensityMetrics.For(normalized);
        var typography = Typography;
        var savedChanged = !string.Equals(settings.Current.Appearance.Density, normalized, StringComparison.Ordinal);
        if (savedChanged)
        {
            settings.Update(s => s.Appearance.Density = normalized);
        }
        var appliedChanged = !ReferenceEquals(s_appliedMetrics, metrics) || s_appliedTypography != typography;
        s_appliedMetrics = metrics;
        s_appliedTypography = typography;
        if (appliedChanged || savedChanged)
        {
            WriteAppResources(metrics, typography);
            ArcTheme.Apply(t => ConfigureWorkspace(t, metrics, typography));
            DensityChanged?.Invoke(this, metrics);
        }
    }

    /// <summary>Sets the custom interface font family (null or blank restores theme default), applies it live and persists it.</summary>
    public void SetFontFamily(string? fontFamily)
    {
        var normalized = AppearanceSettings.NormalizeFontFamily(fontFamily);
        var savedChanged = !string.Equals(settings.Current.Appearance.FontFamily, normalized, StringComparison.Ordinal);
        if (savedChanged)
        {
            settings.Update(s => s.Appearance.FontFamily = normalized);
        }
        ApplyTypographyLive(savedChanged);
    }

    /// <summary>Sets the custom interface base font size (clamped to 8–24; null restores theme/density default), applies it live and persists it.</summary>
    public void SetFontSize(double? fontSize)
    {
        var normalized = AppearanceSettings.NormalizeFontSize(fontSize);
        var savedChanged = settings.Current.Appearance.FontSize != normalized;
        if (savedChanged)
        {
            settings.Update(s => s.Appearance.FontSize = normalized);
        }
        ApplyTypographyLive(savedChanged);
    }

    /// <summary>Restores both interface font family and font size to their theme/density defaults.</summary>
    public void ResetTypography()
    {
        var savedChanged = settings.Current.Appearance.FontFamily is not null
            || settings.Current.Appearance.FontSize is not null;
        if (savedChanged)
        {
            settings.Update(s =>
            {
                s.Appearance.FontFamily = null;
                s.Appearance.FontSize = null;
            });
        }
        ApplyTypographyLive(savedChanged);
    }

    private void ApplyTypographyLive(bool savedChanged)
    {
        var metrics = Metrics;
        var typography = Typography;
        var appliedChanged = !ReferenceEquals(s_appliedMetrics, metrics) || s_appliedTypography != typography;
        s_appliedMetrics = metrics;
        s_appliedTypography = typography;
        if (appliedChanged || savedChanged)
        {
            WriteAppResources(metrics, typography);
            ArcTheme.Apply(t => ApplyTypography(t, metrics, typography));
            TypographyChanged?.Invoke(this, typography);
        }
    }

    private static void WriteAppResources(UiDensityMetrics metrics, UiTypographySpec typography)
    {
        if (Application.Current is { } app)
        {
            metrics.WriteResources(app.Resources);
            UiTypography.WriteScaledResources(app.Resources, metrics, typography);
            WorkbenchThemeResources.Apply(app, Plugins.PluginThemes.ActiveComposed);
        }
    }

    /// <summary>Saves the appearance and accent whenever the theme changes, and ensures density and typography resources match settings. Safe to call twice.</summary>
    public void Track()
    {
        var metrics = Metrics;
        var typography = Typography;
        var needsArcSync = !ReferenceEquals(s_appliedMetrics, metrics) || s_appliedTypography != typography;
        s_appliedMetrics = metrics;
        s_appliedTypography = typography;
        WriteAppResources(metrics, typography);
        if (needsArcSync)
        {
            ArcTheme.Apply(t => ConfigureWorkspace(t, metrics, typography));
        }

        if (_tracker is not null)
        {
            return;
        }
        _tracker = (_, e) =>
        {
            var theme = Format(e.NewState.Appearance);
            var accent = e.NewState.Accent?.ToString();
            var current = settings.Current.Appearance;
            if (current.Theme == theme && current.Accent == accent)
            {
                return;
            }
            settings.Update(s =>
            {
                s.Appearance.Theme = theme;
                s.Appearance.Accent = accent;
            });
        };
        ArcTheme.Manager.StateChanged += _tracker;
    }

    /// <summary>Stops saving (the container that owns this service is gone).</summary>
    public void Dispose()
    {
        if (_tracker is not null)
        {
            ArcTheme.Manager.StateChanged -= _tracker;
            _tracker = null;
        }
    }

    public static ArcAppearance Parse(string? theme) => theme switch
    {
        "light" => ArcAppearance.Light,
        "dark" => ArcAppearance.Dark,
        _ => ArcAppearance.System
    };

    public static string Format(ArcAppearance appearance) => appearance switch
    {
        ArcAppearance.Light => "light",
        ArcAppearance.Dark => "dark",
        _ => "system"
    };
}
