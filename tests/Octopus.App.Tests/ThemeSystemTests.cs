using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Appearance;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Plugins.Themes;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ThemeSystemTests
{
    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void Dock_actions_and_settings_cards_follow_control_and_panel_radii(string theme)
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        AwSettingsStyles.EnsureRegistered();
        var action = new Ref<Element>();
        var card = new Ref<Element>();
        var controlToken = new Ref<Element>();
        var panelToken = new Ref<Element>();
        using var mounted = session.MountNode(new Div
        {
            Children =
            {
                new Div { Ref = action, Class = "octopus-dock-tab-close" },
                new Div { Ref = card, Class = "octo-settings-group-body card" },
                new Div { Ref = controlToken, Style = "border-radius: var(--arc-radius-control, 6px);" },
                new Div { Ref = panelToken, Style = "border-radius: var(--arc-radius-panel, 8px);" },
            },
        });
        session.ThemeService.SetTheme(theme);
        session.PumpFrames(2);

        static float Radius(Ref<Element> element)
        {
            var style = element.Current?.ComputedStyle;
            Assert.NotNull(style);
            return style.BorderTopLeftRadius.Horizontal.Resolve(16);
        }

        Assert.True(Radius(action) > 0);
        Assert.Equal(Radius(controlToken), Radius(action));
        Assert.Equal(Radius(panelToken), Radius(card));
    }

    [Fact]
    public void Switching_light_and_dark_themes_updates_root_attributes_and_arc_css_variables()
    {
        using var session = AwTestApp.Fresh();
        session.UseClassicLayout();
        using var handle = session.AttachSingleView();
        var theme = handle.Application.ThemeService!;
        var rootEl = handle.Root.RootElement;

        theme.SetTheme("light");
        session.PumpFrames();
        Assert.False(theme.IsDark);
        Assert.Equal("light", rootEl.GetAttribute("data-arc-theme"));
        var lightVars = theme.BuildCurrentCssVariables();
        Assert.Equal("#ffffff", lightVars["--arc-background"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("#0b0b0b", lightVars["--arc-foreground"], StringComparer.OrdinalIgnoreCase);

        theme.SetTheme("dark");
        session.PumpFrames();
        Assert.True(theme.IsDark);
        Assert.Equal("dark", rootEl.GetAttribute("data-arc-theme"));
        var darkVars = theme.BuildCurrentCssVariables();
        Assert.Equal("#141414", darkVars["--arc-background"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("#f2f2f2", darkVars["--arc-foreground"], StringComparer.OrdinalIgnoreCase);

        // System mode tracks HeadlessPlatform.AppearancePreference.PrefersDark live.
        theme.SetTheme("system");
        session.Platform.AppearancePreference.PrefersDark = false;
        Assert.False(theme.IsDark);
        Assert.Equal("light", rootEl.GetAttribute("data-arc-theme"));

        session.Platform.AppearancePreference.PrefersDark = true;
        Assert.True(theme.IsDark);
        Assert.Equal("dark", rootEl.GetAttribute("data-arc-theme"));
    }

    [Theory]
    [InlineData(ArcAccentPreset.Neutral, "neutral")]
    [InlineData(ArcAccentPreset.Violet, "violet")]
    [InlineData(ArcAccentPreset.Blue, "blue")]
    [InlineData(ArcAccentPreset.Green, "green")]
    [InlineData(ArcAccentPreset.Amber, "amber")]
    [InlineData(ArcAccentPreset.Orange, "orange")]
    [InlineData(ArcAccentPreset.Coral, "coral")]
    [InlineData(ArcAccentPreset.Rose, "rose")]
    public void All_accent_presets_generate_expected_css_tokens_in_light_and_dark(ArcAccentPreset preset, string expectedName)
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.AttachSingleView();
        var theme = handle.Application.ThemeService!;
        var rootEl = handle.Root.RootElement;

        foreach (var mode in new[] { "light", "dark" })
        {
            var isDark = mode == "dark";
            theme.SetTheme(mode);
            theme.SetAccent(preset);
            session.PumpFrames();

            var expected = ArcPalette.Resolve(preset, isDark);
            var vars = theme.BuildCurrentCssVariables();

            Assert.Equal(expectedName, rootEl.GetAttribute("data-arc-accent"));
            Assert.Equal(AwThemeChoices.ToCssHex(expected.Accent), vars["--arc-accent"]);
            Assert.Equal(AwThemeChoices.ToCssHex(expected.AccentStrong), vars["--arc-accent-strong"]);
            Assert.Equal(AwThemeChoices.ToCssHex(expected.AccentSubtle), vars["--arc-accent-subtle"]);
            Assert.Equal(AwThemeChoices.ToCssHex(expected.AccentForeground), vars["--arc-accent-foreground"]);
        }
    }

    [Fact]
    public void Persisted_avalonia_argb_and_css_rgb_accent_hex_values_both_parse_cleanly()
    {
        Assert.True(AwThemeChoices.TryParseAccent("#FF7747FF", out var avaloniaViolet));
        Assert.Equal("Violet", AwThemeChoices.AccentName(avaloniaViolet));

        Assert.True(AwThemeChoices.TryParseAccent("#0562EF", out var cssBlue));
        Assert.Equal("Blue", AwThemeChoices.AccentName(cssBlue));

        Assert.True(AwThemeChoices.TryParseAccent("Rose", out var byName));
        Assert.Equal("Rose", AwThemeChoices.AccentName(byName));
        Assert.Equal("#FFED4E9D", AwThemeChoices.FormatSettingsAccent(byName));
    }

    [Fact]
    public void Switching_density_updates_corner_scale_and_octopus_layout_css_variables()
    {
        using var session = AwTestApp.Fresh();
        session.UseClassicLayout();
        using var handle = session.AttachSingleView();
        var theme = handle.Application.ThemeService!;
        var rootEl = handle.Root.RootElement;

        theme.SetDensity(UiDensityValues.Compact);
        session.PumpFrames();
        Assert.Equal("compact", rootEl.GetAttribute("data-arc-density"));
        Assert.Equal(0.5, theme.BuildThemeState().CornerFactor);
        var compactVars = theme.BuildCurrentCssVariables();
        Assert.Equal("34px", compactVars["--octopus-top-row-height"]);
        Assert.Equal("46px", compactVars["--octopus-rail-width"]);
        Assert.Equal("24px", compactVars["--octopus-item-row-height"]);
        Assert.Equal("5px", compactVars["--arc-radius-control"]);
        Assert.Equal("8px", compactVars["--arc-radius-panel"]);
        Assert.Equal("10px", compactVars["--arc-radius-surface"]);
        Assert.Equal("9999px", compactVars["--arc-radius-pill"]);

        theme.SetDensity(UiDensityValues.Comfortable);
        session.PumpFrames();
        Assert.Equal("comfortable", rootEl.GetAttribute("data-arc-density"));
        Assert.Equal(0.5, theme.BuildThemeState().CornerFactor);
        var comfortableVars = theme.BuildCurrentCssVariables();
        Assert.Equal("40px", comfortableVars["--octopus-top-row-height"]);
        Assert.Equal("54px", comfortableVars["--octopus-rail-width"]);
        Assert.Equal("30px", comfortableVars["--octopus-item-row-height"]);
        Assert.Equal("9px", comfortableVars["--arc-radius-control"]);
        Assert.Equal("13px", comfortableVars["--arc-radius-panel"]);
        Assert.Equal("17px", comfortableVars["--arc-radius-surface"]);
        Assert.Equal("9999px", comfortableVars["--arc-radius-pill"]);
    }

    [Fact]
    public void Custom_typography_scales_type_ramp_and_row_heights_and_resets_cleanly()
    {
        using var session = AwTestApp.Fresh();
        session.UseClassicLayout();
        var theme = session.ThemeService;

        theme.SetDensity(UiDensityValues.Compact);
        theme.SetFontFamily("Inter");
        theme.SetFontSize(18);

        var scaledVars = theme.BuildCurrentCssVariables();
        Assert.StartsWith("\"Inter\",", scaledVars["--arc-font-body"], StringComparison.Ordinal);
        Assert.StartsWith("\"Inter\",", scaledVars["--arc-font-display"], StringComparison.Ordinal);
        Assert.Equal("18px", scaledVars["--arc-type-base"]);
        Assert.NotEqual("34px", scaledVars["--octopus-top-row-height"]);
        Assert.NotEqual("24px", scaledVars["--octopus-item-row-height"]);

        theme.ResetTypography();
        var defaultVars = theme.BuildCurrentCssVariables();
        Assert.Equal("13px", defaultVars["--arc-type-base"]);
        Assert.Equal("34px", defaultVars["--octopus-top-row-height"]);
        Assert.Equal("24px", defaultVars["--octopus-item-row-height"]);
    }

    [Fact]
    public void Agent_chat_typography_applies_css_variables_live_and_resets_independently()
    {
        using var session = AwTestApp.Fresh();
        var theme = session.ThemeService;

        theme.SetFontFamily("Inter");
        theme.SetFontSize(18);
        theme.SetAgentChatFontFamily("  Noto Sans SC  ");
        theme.SetAgentChatFontSize(20);

        Assert.Equal("Noto Sans SC", theme.AgentChatFontFamily);
        Assert.Equal(20d, theme.AgentChatFontSize);
        Assert.Equal("Noto Sans SC", AwAgentChatTypographyRuntime.Current.FontFamily);
        Assert.Equal(20d, AwAgentChatTypographyRuntime.Current.FontSize);

        var vars = theme.BuildCurrentCssVariables();
        Assert.StartsWith("\"Noto Sans SC\",", vars[AwUiTypography.AgentChatFontFamilyVariable], StringComparison.Ordinal);
        Assert.Equal("20px", vars[AwUiTypography.AgentChatFontSizeVariable]);
        Assert.Equal("18px", vars["--arc-type-base"]);
        Assert.StartsWith("\"Inter\",", vars["--arc-font-body"], StringComparison.Ordinal);

        theme.SetAgentChatFontSize(99);
        Assert.Equal(AppearanceSettings.MaxFontSize, theme.AgentChatFontSize);
        Assert.Equal("24px", theme.BuildCurrentCssVariables()[AwUiTypography.AgentChatFontSizeVariable]);

        theme.SetAgentChatFontSize(2);
        Assert.Equal(AppearanceSettings.MinFontSize, theme.AgentChatFontSize);

        theme.SetAgentChatFontSize(null);
        Assert.Null(theme.AgentChatFontSize);
        Assert.Equal("Noto Sans SC", theme.AgentChatFontFamily);
        var afterSizeReset = theme.BuildCurrentCssVariables();
        Assert.False(afterSizeReset.ContainsKey(AwUiTypography.AgentChatFontSizeVariable));
        Assert.True(afterSizeReset.ContainsKey(AwUiTypography.AgentChatFontFamilyVariable));
        Assert.Equal("18px", afterSizeReset["--arc-type-base"]);
        Assert.StartsWith("\"Inter\",", afterSizeReset["--arc-font-body"], StringComparison.Ordinal);

        theme.SetAgentChatFontFamily("   ");
        Assert.Null(theme.AgentChatFontFamily);
        Assert.Equal("Inter", theme.FontFamily);
        var afterReset = theme.BuildCurrentCssVariables();
        Assert.False(afterReset.ContainsKey(AwUiTypography.AgentChatFontFamilyVariable));
        Assert.False(afterReset.ContainsKey(AwUiTypography.AgentChatFontSizeVariable));
        Assert.True(AwAgentChatTypographyRuntime.Current.IsDefault);
        Assert.Equal(18d, theme.FontSize);
        Assert.Equal("18px", afterReset["--arc-type-base"]);
    }

    [Fact]
    public void Plugin_composed_theme_projects_workbench_colors_floating_islands_and_reduce_transparency()
    {
        using var session = AwTestApp.Fresh();
        var theme = session.ThemeService;

        var chrome = new ThemeChrome(
            Layout: ThemeChromeLayout.FloatingIslands,
            IslandMargin: 6,
            IslandRadius: 14,
            TabStyle: ThemeTabStyle.Pill,
            ComposerRadius: 18,
            RowRadius: 8,
            InputStyle: ThemeInputStyle.Pill,
            StatusBarStyle: ThemeStatusBarStyle.Floating);

        var lightPlugin = new ComposedTheme(
            ThemeAppearance.Light,
            Accent: null,
            Corners: 0.75,
            Density: ThemeDensity.Comfortable,
            FontScale: 1.0,
            Colors: new Dictionary<string, string>(),
            Controls: new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            Terminal: null,
            Syntax: new Dictionary<string, string>(),
            App: new Dictionary<string, string>(),
            UiFont: null,
            MonoFont: null,
            Problems: [],
            ExplicitCorners: 0.75,
            Workbench: new Dictionary<string, string> { ["input.background"] = "#0000000B" },
            Chrome: chrome);

        var darkPlugin = new ComposedTheme(
            ThemeAppearance.Dark,
            Accent: null,
            Corners: 0.75,
            Density: ThemeDensity.Comfortable,
            FontScale: 1.0,
            Colors: new Dictionary<string, string>(),
            Controls: new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            Terminal: null,
            Syntax: new Dictionary<string, string>(),
            App: new Dictionary<string, string>(),
            UiFont: null,
            MonoFont: null,
            Problems: [],
            ExplicitCorners: 0.75,
            Workbench: new Dictionary<string, string> { ["input.background"] = "#FFFFFF14" },
            Chrome: chrome);

        theme.SetPluginComposedThemes(lightPlugin, darkPlugin);
        theme.SetTheme("light");

        var islandVars = theme.BuildCurrentCssVariables();
        Assert.Equal("14px", islandVars["--octopus-theme-island-corner-radius"]);
        Assert.Equal("1px", islandVars["--octopus-theme-island-border-width"]);
        Assert.Equal("999px", islandVars["--octopus-theme-tab-corner-radius"]);
        Assert.Equal("18px", islandVars["--octopus-theme-composer-corner-radius"]);
        Assert.Equal("8px", islandVars["--octopus-theme-row-corner-radius"]);
        Assert.Equal("0px", islandVars["--octopus-theme-status-bar-border-width"]);

        // Reduce transparency composites translucent tints over backdrop so light stays light and dark stays dark.
        theme.UpdateWindowGlassRuntime(new AwWindowGlassRuntime(
            NativeBackdropActive: false,
            WindowActive: true,
            ReduceTransparency: true,
            ReduceMotion: false));

        var lightReduced = theme.BuildCurrentCssVariables()["--octopus-theme-input-background"];
        Assert.True(Color.TryParse(lightReduced, out var lightColor));
        Assert.True(lightColor.R > 0.75f, $"Expected light input background under reduceTransparency, got {lightReduced}");

        theme.SetTheme("dark");
        var darkReduced = theme.BuildCurrentCssVariables()["--octopus-theme-input-background"];
        Assert.True(Color.TryParse(darkReduced, out var darkColor));
        Assert.True(darkColor.R < 0.35f, $"Expected dark input background under reduceTransparency, got {darkReduced}");
    }

    [Fact]
    public void Global_scrollbar_uses_overlay_mode_and_theme_aware_translucent_colors()
    {
        using var session = AwTestApp.Fresh();
        var scrollRef = new Ref<Element>();
        var node = new Div
        {
            Ref = scrollRef,
            Style = "width: 240px; height: 120px; overflow-y: auto;",
            Children =
            {
                new Div { Style = "height: 600px;" },
            },
        };

        using var mounted = session.MountNode(node, new Size(400, 300));
        var pipeline = Assert.IsType<RenderPipeline>(mounted.Root.Pipeline);

        // Simulate Windows/Linux classic default before attaching the theme service.
        pipeline.ScrollbarStyle = ScrollbarStyle.Classic;
        session.ThemeService.Attach(mounted.Root);
        Assert.Equal(ScrollbarStyle.Overlay, pipeline.ScrollbarStyle);

        // Dark mode: inherited scrollbar-color resolves to translucent light thumb + transparent track.
        session.ThemeService.SetTheme("dark");
        session.PumpFrames(2);
        var darkStyle = scrollRef.Current!.ComputedStyle!;
        Assert.False(darkStyle.ScrollbarColor.IsAuto);
        var darkThumb = darkStyle.ResolveColor(darkStyle.ScrollbarColor.Thumb);
        var darkTrack = darkStyle.ResolveColor(darkStyle.ScrollbarColor.Track);
        Assert.True(darkThumb.R > 0.8f && darkThumb.G > 0.8f && darkThumb.B > 0.8f, $"Expected light thumb in dark mode, got {darkThumb}");
        Assert.InRange(darkThumb.A, 0.15f, 0.4f);
        Assert.Equal(0f, darkTrack.A, 0.01f);

        // Light mode: inherited scrollbar-color resolves to translucent dark thumb + transparent track.
        session.ThemeService.SetTheme("light");
        session.PumpFrames(2);
        var lightStyle = scrollRef.Current!.ComputedStyle!;
        Assert.False(lightStyle.ScrollbarColor.IsAuto);
        var lightThumb = lightStyle.ResolveColor(lightStyle.ScrollbarColor.Thumb);
        var lightTrack = lightStyle.ResolveColor(lightStyle.ScrollbarColor.Track);
        Assert.True(lightThumb.R < 0.25f && lightThumb.G < 0.25f && lightThumb.B < 0.25f, $"Expected dark thumb in light mode, got {lightThumb}");
        Assert.InRange(lightThumb.A, 0.15f, 0.4f);
        Assert.Equal(0f, lightTrack.A, 0.01f);

        // Plugin workbench keys override the scrollbar tokens when provided.
        var customPlugin = new ComposedTheme(
            ThemeAppearance.Dark,
            Accent: null,
            Corners: 0.5,
            Density: ThemeDensity.Compact,
            FontScale: 1.0,
            Colors: new Dictionary<string, string>(),
            Controls: new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            Terminal: null,
            Syntax: new Dictionary<string, string>(),
            App: new Dictionary<string, string>(),
            UiFont: null,
            MonoFont: null,
            Problems: [],
            ExplicitCorners: null,
            Workbench: new Dictionary<string, string>
            {
                ["scrollbarSlider.background"] = "#38BDF866",
                ["scrollbar.background"] = "#10182040",
            },
            Chrome: null);

        session.ThemeService.SetPluginComposedThemes(null, customPlugin);
        session.ThemeService.SetTheme("dark");
        session.PumpFrames(2);
        var pluginVars = session.ThemeService.BuildCurrentCssVariables();
        Assert.Equal("#38BDF866", pluginVars["--octopus-theme-scrollbar-thumb"]);
        Assert.Equal("#10182040", pluginVars["--octopus-theme-scrollbar-track"]);
    }
}
