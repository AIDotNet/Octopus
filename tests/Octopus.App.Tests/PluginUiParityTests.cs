using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common.Icons;
using Octopus.App.Plugins;
using Octopus.App.Shell;
using Octopus.Core.Plugins;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PluginUiParityTests
{
    private static readonly ComposerSnowEffect Snow = new(
        Enabled: true, Density: 0.95, FallSpeed: 1.45, DriftHeight: 8.5, SkyHeight: 112, FrostIntensity: 0.92, Wind: 0.45, Opacity: 1.0);

    [Fact]
    public void Composer_draws_snow_above_its_card_and_clears_it_when_the_plugin_turns_it_off()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var effects = new AwThemeEffectsState();
        var composer = new AwAgentComposerView { State = new AwComposerState(), EffectsState = effects };
        using var mounted = session.MountNode(
            new Div { Style = "padding: 140px 24px 24px 24px; background-color: #101010; width: 100%; height: 100%;", Children = { composer } },
            new Size(720, 340));
        session.PumpFrames(3);
        var root = mounted.Root.RootElement;
        var card = FindByAttribute(root, "data-slot", "composer-card")!.GetBoundingRect();
        Assert.True(card.Y > 112, $"The card must leave room for the sky, got y={card.Y}.");
        Assert.Equal(0, CountBrightPixels(mounted, card));

        effects.SetEffects(new ThemeEffects(ComposerSnow: Snow));
        session.PumpFrames(30);
        Assert.True(CountBrightPixels(mounted, card) > 60, "Falling snow and the drift cap must be painted above the composer card.");
        var before = SkyChecksum(mounted, card);
        LetTimePass(session);
        Assert.NotEqual(before, SkyChecksum(mounted, card));

        effects.SetEffects(null);
        session.PumpFrames(3);
        Assert.Equal(0, CountBrightPixels(mounted, card));
    }

    [Fact]
    public void Composer_in_a_background_tab_does_not_animate_the_snow()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var effects = new AwThemeEffectsState();
        effects.SetEffects(new ThemeEffects(ComposerSnow: Snow));
        var composer = new AwAgentComposerView { State = new AwComposerState(), EffectsState = effects, IsHostVisible = false };
        using var mounted = session.MountNode(
            new Div { Style = "padding: 140px 24px 24px 24px; background-color: #101010; width: 100%; height: 100%;", Children = { composer } },
            new Size(720, 340));
        session.PumpFrames(5);
        var card = FindByAttribute(mounted.Root.RootElement, "data-slot", "composer-card")!.GetBoundingRect();
        var before = SkyChecksum(mounted, card);
        LetTimePass(session);
        Assert.Equal(before, SkyChecksum(mounted, card));
    }

    [Fact]
    public void Composer_hosts_every_overlay_the_theme_and_plugins_can_ask_for()
    {
        using var session = AwTestApp.Fresh();
        using var composer = session.MountNode(new AwAgentComposerView { State = new AwComposerState(), EffectsState = new AwThemeEffectsState() }, new Size(640, 240));
        var card = FindByAttribute(composer.Root.RootElement, "data-slot", "composer-card")!;
        foreach (var overlay in new[] { "input-glow", "composer-snow", "plugin-composer", "mascot" })
        {
            Assert.NotNull(FindByAttribute(card, "data-overlay", overlay));
        }

        var group = new AwBotGroupEntry("g1", "Room", string.Empty, [], string.Empty, 0);
        using var room = session.MountNode(new AwBotGroupRoomView { Group = group }, new Size(900, 600));
        foreach (var overlay in new[] { "input-glow", "composer-snow", "plugin-composer" })
        {
            Assert.NotNull(FindByAttribute(room.Root.RootElement, "data-overlay", overlay));
        }
    }

    [Theory]
    [InlineData("lucide:snowflake")]
    [InlineData("lucide:message-square-plus")]
    [InlineData("lucide:git-pull-request")]
    [InlineData("lucide:check-circle-2")]
    [InlineData("lucide:plus-circle")]
    [InlineData("lucide:container")]
    public void Plugin_icons_outside_the_arc_set_resolve_to_their_own_glyph(string name)
    {
        var icon = AwPluginIconCatalog.Resolve(name);

        Assert.NotSame(ArcIcons.Package, icon);
        Assert.Same(icon, AwPluginIconCatalog.Resolve(name));
    }

    [Fact]
    public void Unknown_plugin_icon_falls_back_to_the_package_glyph()
    {
        Assert.Null(LucideIconStore.Find("no-such-icon"));
        Assert.Null(LucideIconStore.Find(null));
        Assert.Same(ArcIcons.Package, AwPluginIconCatalog.Resolve("lucide:no-such-icon"));
    }

    [Fact]
    public void Plugin_button_with_grow_fills_the_row_and_the_popover_matches_the_snow_plugin()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var tree = JsonNode.Parse("""
        { "t": "Column", "p": { "gap": 2, "width": 320 }, "c": [
          { "t": "Row", "p": { "gap": 1.5, "align": "center" }, "c": [
            { "t": "Icon", "p": { "icon": "lucide:snowflake", "size": "md", "color": "accent" } },
            { "t": "Text", "p": { "value": "Composer Snow", "variant": "heading", "grow": 1, "truncate": true } },
            { "t": "Badge", "p": { "text": "Active", "color": "accent" } } ] },
          { "t": "Row", "p": { "gap": 1.5, "align": "center" }, "c": [
            { "t": "Button", "p": { "label": "Turn Off", "variant": "secondary", "size": "sm", "icon": "lucide:eye-off", "grow": 1 } },
            { "t": "Button", "p": { "label": "Custom", "variant": "ghost", "size": "sm", "icon": "lucide:sliders-horizontal" } } ] } ] }
        """);
        using var mounted = session.MountNode(
            new Div { Style = "padding: 16px; background-color: #161616;", Children = { new AwPluginUiRenderer(new Sink([])).Render(tree) } },
            new Size(380, 160));
        session.PumpFrames(3);

        var buttons = FindAll(mounted.Root.RootElement, "data-plugin-type", "Button");
        Assert.Equal(2, buttons.Count);
        var grown = buttons[0].GetBoundingRect();
        var custom = buttons[1].GetBoundingRect();
        Assert.InRange(grown.Width + custom.Width + 6f, 316f, 322f);
        Assert.True(grown.Width > custom.Width * 1.5f, $"grow: 1 must take the free space, got {grown.Width} and {custom.Width}.");
    }

    [Fact]
    public void Clickable_row_fires_its_own_handler_but_not_for_a_click_on_a_button_inside_it()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var fired = new List<string>();
        var tree = JsonNode.Parse("""
        { "t": "Row", "p": { "width": 300, "padding": 2, "onClick": { "$h": "row" } }, "c": [
          { "t": "Text", "p": { "value": "Session", "grow": 1 } },
          { "t": "Button", "p": { "label": "Open", "onClick": { "$h": "button" } } } ] }
        """);
        using var mounted = session.MountNode(new AwPluginUiRenderer(new Sink(fired)).Render(tree), new Size(360, 120));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Click(mounted, FindByAttribute(root, "data-plugin-type", "Text")!);
        Assert.Equal(["row"], fired);

        fired.Clear();
        Click(mounted, FindByAttribute(root, "data-plugin-type", "Button")!);
        Assert.Equal(["button"], fired);
    }

    [Fact]
    public void Plugin_link_shrinks_and_truncates_with_ellipsis_without_overlapping_right_value()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();

        const string longProcessName = "Google Chrome Helper (Renderer) — Extremely Long macOS Process Executable Name";
        var tree = JsonNode.Parse($$"""
        { "t": "Column", "p": { "gap": 2, "width": 240 }, "c": [
          { "t": "Row", "p": { "gap": 2, "align": "center", "width": 240 }, "c": [
            { "t": "Link", "p": { "label": "{{longProcessName}}", "grow": 1 } },
            { "t": "Text", "p": { "value": "98.4%", "width": 52, "align": "right" } }
          ] },
          { "t": "Row", "p": { "gap": 2, "align": "center", "width": 240 }, "c": [
            { "t": "Link", "p": { "label": "{{longProcessName}}" } },
            { "t": "Text", "p": { "value": "42.1%", "width": 52, "align": "right" } }
          ] }
        ] }
        """);

        using var mounted = session.MountNode(
            new Div { Style = "padding: 12px; background-color: #161616;", Children = { new AwPluginUiRenderer(new Sink([])).Render(tree) } },
            new Size(320, 160));
        session.PumpFrames(3);

        var rows = FindAll(mounted.Root.RootElement, "data-plugin-type", "Row");
        Assert.Equal(2, rows.Count);

        foreach (var row in rows)
        {
            var rowRect = row.GetBoundingRect();
            var link = FindByAttribute(row, "data-plugin-type", "Link");
            var rightText = FindByAttribute(row, "data-plugin-type", "Text");
            Assert.NotNull(link);
            Assert.NotNull(rightText);

            var linkRect = link!.GetBoundingRect();
            var rightRect = rightText!.GetBoundingRect();

            // Link must shrink inside the 240px row and never overlap the right-side metric value.
            Assert.True(linkRect.Width > 20f && linkRect.Width < 200f, $"Link should shrink inside row, got width={linkRect.Width}.");
            Assert.True(linkRect.Right <= rightRect.Left + 0.5f, $"Link right ({linkRect.Right}) must not overlap value left ({rightRect.Left}).");
            Assert.True(rightRect.Right <= rowRect.Right + 1.0f, $"Right value ({rightRect.Right}) must stay within row ({rowRect.Right}).");

            var label = FindByClass(link, "octopus-plugin-link-label");
            Assert.NotNull(label);
            var labelRect = label!.GetBoundingRect();
            Assert.True(labelRect.Right <= linkRect.Right + 0.5f, $"Truncated label ({labelRect.Right}) must stay inside link ({linkRect.Right}).");
            var style = label.GetAttribute("style") ?? string.Empty;
            Assert.Contains("text-overflow: ellipsis", style, StringComparison.Ordinal);
            Assert.Contains("white-space: nowrap", style, StringComparison.Ordinal);
            Assert.Contains("min-width: 0", style, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Conic_gradient_overlay_and_slider_angles_use_radians_for_smooth_per_frame_rotation()
    {
        // 1. Exact degrees-to-radians conversion checks (Issue #498).
        Assert.Equal(0f, AwPluginOverlayLayer.ComputeGradientBorderAngleRadians(elapsed: 1.5, animated: false, speed: 1.0f));
        var oneSecPluginAngle = AwPluginOverlayLayer.ComputeGradientBorderAngleRadians(elapsed: 1.0, animated: true, speed: 1.0f);
        Assert.InRange(oneSecPluginAngle, float.DegreesToRadians(74.9f), float.DegreesToRadians(75.1f));

        var pluginFrame0 = AwPluginOverlayLayer.ComputeGradientBorderAngleRadians(elapsed: 0.0, animated: true, speed: 1.0f);
        var pluginFrame1 = AwPluginOverlayLayer.ComputeGradientBorderAngleRadians(elapsed: 1.0 / 60.0, animated: true, speed: 1.0f);
        Assert.InRange(pluginFrame1 - pluginFrame0, 0.01f, 0.03f);

        var staticRimSpin = AwSteppedPillSlider.ComputeRimSpinRadians(flameTime: 0.0, dragBoost: 0.0, hasDynamicJet: false);
        Assert.InRange(staticRimSpin, float.DegreesToRadians(14.9f), float.DegreesToRadians(15.1f));

        var sliderFrame0 = AwSteppedPillSlider.ComputeRimSpinRadians(flameTime: 0.0, dragBoost: 0.0, hasDynamicJet: true);
        var sliderFrame1 = AwSteppedPillSlider.ComputeRimSpinRadians(flameTime: 1.0 / 60.0, dragBoost: 0.0, hasDynamicJet: true);
        Assert.InRange(sliderFrame1 - sliderFrame0, 0.03f, 0.06f);

        // 2. Rendered pixel continuity checks across a 1-frame step (degrees passed as radians caused ~72-120 deg jumps).
        using var session = AwTestApp.Fresh();
        var overlaySpec = new PluginOverlaySpec(
            PluginId: "demo.snow",
            OverlayId: "frost-rim",
            Anchor: OverlayAnchor.ComposerBorder,
            Layers:
            [
                new GradientBorderLayerSpec(
                    Colors: ["#FF0000", "#0000FF"],
                    Thickness: 4f,
                    Glow: 0f,
                    Animated: true,
                    Speed: 1.0f,
                    Opacity: 1.0f),
            ]);

        Color SamplePluginBorder(double elapsedSeconds)
        {
            var surface = new DrawingSurface(ctx => AwPluginOverlayLayer.RenderOverlays(
                ctx.DrawingContext,
                new Rect(10f, 10f, 100f, 100f),
                cornerRadius: 8f,
                isDark: true,
                isAgentWorking: false,
                elapsedSeconds: elapsedSeconds,
                overlays: [overlaySpec]))
            {
                Style = "width: 120px; height: 120px;",
            };
            using var handle = session.MountNode(
                new Div { Style = "width: 120px; height: 120px; background-color: #000000;", Children = { surface } },
                new Size(120, 120));
            session.PumpFrames(2);
            var fb = handle.Window.Framebuffer ?? throw new InvalidOperationException("No frame was presented.");
            var scale = (float)handle.Window.RenderScale;
            return fb.GetPixel((int)(60f * scale), (int)(10f * scale));
        }

        var c0 = SamplePluginBorder(elapsedSeconds: 0.0);
        var c1 = SamplePluginBorder(elapsedSeconds: 1.0 / 60.0);
        var maxDelta = Math.Max(Math.Abs(c1.R - c0.R), Math.Max(Math.Abs(c1.G - c0.G), Math.Abs(c1.B - c0.B)));
        Assert.True(maxDelta < 0.08f, $"Expected smooth 1-frame conic gradient step, but border color jumped by {maxDelta:F3} (c0={c0}, c1={c1}).");

        // Same check for AwThemeInputGlowOverlay.DrawConicHalo (angleDeg=0 vs angleDeg=2).
        Color SampleInputGlow(float angleDeg)
        {
            var surface = new DrawingSurface(ctx => AwThemeInputGlowOverlay.DrawConicHalo(
                ctx.DrawingContext,
                new Rect(10f, 10f, 100f, 100f),
                radius: 8f,
                palette: [Color.FromRgba(255, 0, 0, 255), Color.FromRgba(0, 255, 0, 255), Color.FromRgba(0, 0, 255, 255), Color.FromRgba(255, 255, 0, 255)],
                angleDeg: angleDeg,
                alphaScale: 1.0f,
                thicknesses: [4f],
                inflates: [0f],
                opacities: [1.0f]))
            {
                Style = "width: 120px; height: 120px;",
            };
            using var handle = session.MountNode(
                new Div { Style = "width: 120px; height: 120px; background-color: #000000;", Children = { surface } },
                new Size(120, 120));
            session.PumpFrames(2);
            var fb = handle.Window.Framebuffer ?? throw new InvalidOperationException("No frame was presented.");
            var scale = (float)handle.Window.RenderScale;
            return fb.GetPixel((int)(60f * scale), (int)(10f * scale));
        }

        var g0 = SampleInputGlow(angleDeg: 0f);
        var g1 = SampleInputGlow(angleDeg: 2f);
        var glowDelta = Math.Max(Math.Abs(g1.R - g0.R), Math.Max(Math.Abs(g1.G - g0.G), Math.Abs(g1.B - g0.B)));
        Assert.True(glowDelta < 0.12f, $"Expected smooth 2-degree input glow conic step, but border color jumped by {glowDelta:F3} (g0={g0}, g1={g1}).");
    }

    [Fact]
    public void Plugin_arc_charts_fill_card_width_render_sparklines_and_update_live_in_panel_host()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        session.ThemeService.SetTheme("dark");

        var mode = "stacked";
        var metric = "cost";
        var events = new List<(string Handler, string Args)>();

        JsonNode BuildTree()
        {
            var chartType = mode == "line" ? "LineChart" : "BarChart";
            var heading = metric == "cost" ? "Cost per day (USD, API est.)" : "Tokens per day";
            var unit = metric == "cost" ? "USD" : "";
            return JsonNode.Parse($$"""
            {
              "t": "Column",
              "p": { "gap": 3, "padding": 4 },
              "c": [
                {
                  "t": "Grid",
                  "p": { "columns": 4, "gap": 3 },
                  "c": [
                    {
                      "t": "Card",
                      "p": {},
                      "c": [
                        { "t": "Stat", "p": { "label": "7-day cost", "value": "$4,182.73" } },
                        { "t": "Sparkline", "p": { "values": [1104.26, 200.5, 934.52, 813.07, 426.68, 696.62, 567.79], "unit": "USD", "area": true, "height": 28, "interactive": false, "level": "accent" } }
                      ]
                    },
                    {
                      "t": "Card",
                      "p": {},
                      "c": [
                        { "t": "Stat", "p": { "label": "Per active day", "value": "$597.53" } },
                        { "t": "Sparkline", "p": { "values": [1104.26, 200.5, 934.52, 813.07, 426.68, 696.62, 567.79], "threshold": 597.53, "unit": "USD", "area": false, "height": 28, "interactive": false, "level": "default" } }
                      ]
                    },
                    {
                      "t": "Card",
                      "p": {},
                      "c": [
                        { "t": "Stat", "p": { "label": "Today", "value": "$567.79" } },
                        { "t": "Sparkline", "p": { "values": [1104.26, 200.5, 934.52, 813.07, 426.68, 696.62, 567.79], "unit": "USD", "area": true, "height": 28, "interactive": false, "level": "warning" } }
                      ]
                    },
                    {
                      "t": "Card",
                      "p": {},
                      "c": [
                        { "t": "Stat", "p": { "label": "7-day tokens", "value": "11.24B" } },
                        { "t": "Sparkline", "p": { "values": [2400000000, 900000000, 1800000000, 2100000000, 1300000000, 1600000000, 1140000000], "unit": "tok", "area": true, "height": 28, "interactive": false, "level": "success" } }
                      ]
                    }
                  ]
                },
                {
                  "t": "Card",
                  "p": {},
                  "c": [
                    {
                      "t": "Row",
                      "p": { "justify": "between", "align": "center", "gap": 2, "wrap": true },
                      "c": [
                        { "t": "Text", "p": { "value": "{{heading}}", "variant": "heading", "grow": 1 } },
                        {
                          "t": "Row",
                          "p": { "gap": 2, "align": "center" },
                          "c": [
                            {
                              "t": "Segmented",
                              "p": {
                                "value": "{{mode}}",
                                "options": [
                                  { "value": "stacked", "label": "Stacked" },
                                  { "value": "grouped", "label": "Grouped" },
                                  { "value": "line", "label": "Line" }
                                ],
                                "onChange": { "$h": "mode" }
                              }
                            },
                            {
                              "t": "Segmented",
                              "p": {
                                "value": "{{metric}}",
                                "options": [
                                  { "value": "cost", "label": "Cost" },
                                  { "value": "tokens", "label": "Token" }
                                ],
                                "onChange": { "$h": "metric" }
                              }
                            }
                          ]
                        }
                      ]
                    },
                    {
                      "t": "{{chartType}}",
                      "k": "{{metric}}:{{mode}}:agent",
                      "p": {
                        "categories": ["12-19", "12-20", "12-21", "12-22", "12-23", "12-24", "12-25"],
                        "series": [
                          { "name": "Claude", "color": "#D97706", "values": [647.88, 128.4, 34.72, 302.69, 324.27, 626.15, 301.76] },
                          { "name": "Antigravity", "color": "#3B82F6", "values": [456.38, 72.1, 899.8, 510.38, 102.41, 70.47, 266.03] },
                          { "name": "Devin", "color": "#8B5CF6", "values": [0, 0, 0, 0, 0, 0, 0] }
                        ],
                        "mode": "{{(mode == "grouped" ? "grouped" : "stacked")}}",
                        "plotHeight": 224,
                        "label": "{{(metric == "cost" ? "USD" : "tokens")}}",
                        "unit": "{{unit}}",
                        "averageLabel": "Daily average",
                        "valueLabel": "That day",
                        "totalLabel": "Total",
                        "showAverage": true,
                        "area": true,
                        "compact": true,
                        "showLegend": true,
                        "period": "2026-12-19 – 2026-12-25"
                      }
                    }
                  ]
                }
              ]
            }
            """)!;
        }

        AwPluginPanelHost? panelHost = null;
        var sink = new CallbackSink((handler, args) =>
        {
            events.Add((handler, args.ToJsonString()));
            var argVal = args.Count > 0 ? args[0]?.GetValue<string>() : null;
            if (handler == "mode" && argVal is not null)
            {
                mode = argVal;
            }
            else if (handler == "metric" && argVal is not null)
            {
                metric = argVal;
            }

            if (panelHost is not null)
            {
                panelHost.Tree = BuildTree();
                panelHost.NotifyUpdated();
            }
        });

        panelHost = new AwPluginPanelHost
        {
            PanelId = "octopus.agent-usage.history",
            Title = "用量历史",
            Tree = BuildTree(),
            EventSink = sink,
        };

        using var mounted = session.MountNode(panelHost, new Size(1024, 760));
        session.PumpFrames(4);

        var root = mounted.Root.RootElement;
        var barHost = FindByAttribute(root, "data-plugin-type", "BarChart");
        Assert.NotNull(barHost);
        var barRect = barHost!.GetBoundingRect();
        Assert.True(barRect.Width > 800f, $"BarChart must fill the card width responsively, got {barRect.Width}.");

        var text = CollectText(root);
        Assert.Contains("2026-12-19 – 2026-12-25", text, StringComparison.Ordinal);
        Assert.Contains("Claude", text, StringComparison.Ordinal);
        Assert.Contains("Antigravity", text, StringComparison.Ordinal);

        var sparklines = FindAll(root, "data-plugin-type", "Sparkline");
        Assert.Equal(4, sparklines.Count);
        foreach (var sp in sparklines)
        {
            var rect = sp.GetBoundingRect();
            Assert.True(rect.Width > 120f, $"Sparkline must fill its KPI card, got width={rect.Width}.");
            Assert.True(rect.Height >= 24f, $"Sparkline must keep its requested height, got height={rect.Height}.");
        }

        Assert.True(CountDistinctColorsInRect(mounted, sparklines[0].GetBoundingRect()) >= 3, "Sparkline must paint visible pixels at height=28.");

        // Click "Grouped" on the SegmentedControl and verify the mounted AwPluginPanelHost live-updates.
        var groupedButton = FindByText(root, "Grouped");
        Assert.NotNull(groupedButton);
        Click(mounted, groupedButton!);
        session.PumpFrames(4);
        Assert.Contains(events, e => e.Handler == "mode" && e.Args.Contains("grouped", StringComparison.Ordinal));
        Assert.Equal("grouped", mode);

        // Click "Line" and verify AwPluginPanelHost replaces BarChart with full-width LineChart live.
        var lineButton = FindByText(mounted.Root.RootElement, "Line");
        Assert.NotNull(lineButton);
        Click(mounted, lineButton!);
        session.PumpFrames(4);
        Assert.Equal("line", mode);
        var lineHost = FindByAttribute(mounted.Root.RootElement, "data-plugin-type", "LineChart");
        Assert.NotNull(lineHost);
        Assert.Null(FindByAttribute(mounted.Root.RootElement, "data-plugin-type", "BarChart"));
        Assert.True(lineHost!.GetBoundingRect().Width > 800f, $"LineChart must fill the card width, got {lineHost.GetBoundingRect().Width}.");

        // Click "Token" and verify metric switches live.
        var tokenButton = FindByText(mounted.Root.RootElement, "Token");
        Assert.NotNull(tokenButton);
        Click(mounted, tokenButton!);
        Assert.Equal("tokens", metric);
        Assert.Contains("Tokens per day", CollectText(mounted.Root.RootElement), StringComparison.Ordinal);
    }

    private static int CountDistinctColorsInRect(AwMountedNodeHandle handle, Rect rect)
    {
        var frame = handle.Window.Framebuffer ?? throw new InvalidOperationException("No frame was presented.");
        var scale = (float)handle.Window.RenderScale;
        var seen = new HashSet<uint>();
        var x0 = Math.Max(0, (int)(rect.X * scale));
        var y0 = Math.Max(0, (int)(rect.Y * scale));
        var x1 = Math.Min(frame.Width, (int)((rect.X + rect.Width) * scale));
        var y1 = Math.Min(frame.Height, (int)((rect.Y + rect.Height) * scale));
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var c = frame.GetPixel(x, y);
                var packed = ((uint)(c.R * 255f) << 16) | ((uint)(c.G * 255f) << 8) | (uint)(c.B * 255f);
                seen.Add(packed);
            }
        }

        return seen.Count;
    }

    private static string CollectText(Element root)
    {
        var sb = new System.Text.StringBuilder();
        Walk(root);
        return sb.ToString();

        void Walk(Element el)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                sb.Append(te.Content).Append(' ');
            }
            else if (el.Children.Count == 0 && !string.IsNullOrEmpty(el.TextContent))
            {
                sb.Append(el.TextContent).Append(' ');
            }

            foreach (var child in el.Children)
            {
                Walk(child);
            }
        }
    }

    private static Element? FindByText(Element root, string text)
    {
        if (root is TextElement te && string.Equals(te.Content?.Trim(), text, StringComparison.Ordinal))
        {
            return root.Parent ?? root;
        }

        if (root.Children.Count == 0 && string.Equals(root.TextContent?.Trim(), text, StringComparison.Ordinal))
        {
            return root.Parent ?? root;
        }

        foreach (var child in root.Children)
        {
            if (FindByText(child, text) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private sealed class CallbackSink(Action<string, JsonArray> onFire) : IAwPluginUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) => onFire(handlerId, args);

        public void ExecuteCommand(string commandId, JsonArray args) => onFire(commandId, args);

        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    /// <summary>The overlays run on the window's clock, which follows real time; stay on this thread, as the headless dispatcher does.</summary>
    private static void LetTimePass(AwTestSession session)
    {
        for (var i = 0; i < 6; i++)
        {
            Thread.Sleep(40);
            session.PumpFrames(2);
        }
    }

    private static void Click(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f);
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    /// <summary>Bright pixels in the band above the card, where only the snow can be on the dark test background.</summary>
    private static int CountBrightPixels(AwMountedNodeHandle handle, Rect card)
    {
        var count = 0;
        foreach (var color in SkyPixels(handle, card))
        {
            count += color.R + color.G + color.B > 1.2f ? 1 : 0;
        }

        return count;
    }

    private static int SkyChecksum(AwMountedNodeHandle handle, Rect card)
    {
        var hash = new HashCode();
        foreach (var color in SkyPixels(handle, card))
        {
            hash.Add(color);
        }

        return hash.ToHashCode();
    }

    private static IEnumerable<Color> SkyPixels(AwMountedNodeHandle handle, Rect card)
    {
        var frame = handle.Window.Framebuffer ?? throw new InvalidOperationException("No frame was presented.");
        var scale = (float)handle.Window.RenderScale;
        for (var y = (int)((card.Y - 110f) * scale); y < (int)((card.Y - 2f) * scale); y++)
        {
            for (var x = (int)(card.X * scale); x < (int)((card.X + card.Width) * scale); x++)
            {
                yield return frame.GetPixel(x, y);
            }
        }
    }

    private static Element? FindByAttribute(Element root, string name, string value) => FindAll(root, name, value).FirstOrDefault();

    private static Element? FindByClass(Element root, string className)
    {
        var classes = (root.GetAttribute("class") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (classes.Contains(className, StringComparer.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByClass(child, className) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAll(Element root, string name, string value)
    {
        var found = new List<Element>();
        Collect(root);
        return found;

        void Collect(Element element)
        {
            if (string.Equals(element.GetAttribute(name), value, StringComparison.Ordinal))
            {
                found.Add(element);
            }

            foreach (var child in element.Children)
            {
                Collect(child);
            }
        }
    }

    private sealed class Sink(List<string> fired) : IAwPluginUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) => fired.Add(handlerId);

        public void ExecuteCommand(string commandId, JsonArray args) => fired.Add(commandId);

        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }
}
