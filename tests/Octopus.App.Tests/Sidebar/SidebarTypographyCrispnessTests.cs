using System.Globalization;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Settings;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Sidebar;

/// <summary>
/// Regression tests for GitHub Issue #338 ("左侧边栏字体模糊" on 100% DPI / 96 DPI Windows):
/// verifies integer typography tokens, integer sidebar XAML font sizes, explicit layout rounding,
/// zero opacity-mask ScrollArea fades on sidebar lists, clean rest transforms, and platform-safe text options.
/// </summary>
public sealed class SidebarTypographyCrispnessTests
{
    private static string FindDesktopSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.App");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate src/Octopus.App from AppContext.BaseDirectory.");
    }

    [Fact]
    public void Sidebar_axaml_uses_integer_font_sizes_layout_rounding_and_no_scroll_opacity_mask_fade()
    {
        var root = FindDesktopSourceRoot();
        var files = Directory.GetFiles(Path.Combine(root, "Sidebar"), "*.axaml", SearchOption.AllDirectories)
            .Concat(
            [
                Path.Combine(root, "Bots", "BotPanelView.axaml"),
                Path.Combine(root, "Plugins", "Marketplace", "PluginMarketplaceSidebarView.axaml"),
            ])
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(files);

        var fractionalFonts = new List<string>();
        var missingLayoutRounding = new List<string>();
        var fadeEnabledScrollAreas = new List<string>();

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var doc = XDocument.Load(file);
            var rootElem = doc.Root;
            Assert.NotNull(rootElem);

            if (!string.Equals(rootElem.Attribute("UseLayoutRounding")?.Value, "True", StringComparison.Ordinal))
            {
                missingLayoutRounding.Add(rel);
            }

            foreach (var elem in doc.Descendants())
            {
                if (elem.Attribute("FontSize")?.Value is { Length: > 0 } rawFontSize
                    && !rawFontSize.StartsWith('{')
                    && double.TryParse(rawFontSize, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    && Math.Abs(parsed - Math.Round(parsed)) > 0.0001)
                {
                    fractionalFonts.Add($"{rel}:{elem.Name.LocalName}[FontSize=\"{rawFontSize}\"]");
                }

                if (elem.Name.LocalName == "ScrollArea")
                {
                    var fadeAttr = elem.Attribute("FadeLength")?.Value;
                    if (!double.TryParse(fadeAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out var fadeLength)
                        || fadeLength > 0)
                    {
                        fadeEnabledScrollAreas.Add($"{rel}:ScrollArea[FadeLength=\"{fadeAttr ?? "<default>"}\"]");
                    }
                }
            }
        }

        Assert.Empty(fractionalFonts);
        Assert.Empty(missingLayoutRounding);
        Assert.Empty(fadeEnabledScrollAreas);
    }

    [Fact]
    public void Density_metrics_and_typography_scale_keep_integer_pixel_sizes_for_crisp_100_dpi_rendering()
    {
        foreach (var metrics in new[] { UiDensityMetrics.Compact, UiDensityMetrics.Comfortable })
        {
            AssertWholeNumber(metrics.TypeXS, $"{metrics.Key}.TypeXS");
            AssertWholeNumber(metrics.TypeSM, $"{metrics.Key}.TypeSM");
            AssertWholeNumber(metrics.TypeBase, $"{metrics.Key}.TypeBase");
            AssertWholeNumber(metrics.TypeLG, $"{metrics.Key}.TypeLG");
            AssertWholeNumber(metrics.TypeXL, $"{metrics.Key}.TypeXL");
            AssertWholeNumber(metrics.DockTabFontSize, $"{metrics.Key}.DockTabFontSize");
            AssertWholeNumber(metrics.SidebarRowFontSize, $"{metrics.Key}.SidebarRowFontSize");

            for (var size = (int)AppearanceSettings.MinFontSize; size <= (int)AppearanceSettings.MaxFontSize; size++)
            {
                var scale = UiTypographyScale.Compute(metrics, size);
                AssertWholeNumber(scale.TypeXS, $"{metrics.Key}@{size}.TypeXS");
                AssertWholeNumber(scale.TypeSM, $"{metrics.Key}@{size}.TypeSM");
                AssertWholeNumber(scale.TypeBase, $"{metrics.Key}@{size}.TypeBase");
                AssertWholeNumber(scale.TypeLG, $"{metrics.Key}@{size}.TypeLG");
                AssertWholeNumber(scale.TypeXL, $"{metrics.Key}@{size}.TypeXL");
                AssertWholeNumber(scale.Type2XL, $"{metrics.Key}@{size}.Type2XL");
                AssertWholeNumber(scale.DockTabFontSize, $"{metrics.Key}@{size}.DockTabFontSize");
                AssertWholeNumber(scale.SidebarRowFontSize, $"{metrics.Key}@{size}.SidebarRowFontSize");
                AssertWholeNumber(scale.SidebarRowHeight, $"{metrics.Key}@{size}.SidebarRowHeight");
                Assert.True(scale.TypeSM < scale.TypeBase, $"Expected TypeSM ({scale.TypeSM}) < TypeBase ({scale.TypeBase}) for {metrics.Key}@{size}.");
            }
        }
    }

    [Fact]
    public void Window_text_rendering_enables_subpixel_clear_type_only_on_opaque_windows_surfaces()
    {
        var windowsOpaque = WindowTextRendering.Resolve(isWindows: true, hasNativeTransparency: false);
        Assert.Equal(TextRenderingMode.SubpixelAntialias, windowsOpaque.TextRenderingMode);
        Assert.Equal(TextHintingMode.Strong, windowsOpaque.TextHintingMode);
        Assert.Equal(BaselinePixelAlignment.Aligned, windowsOpaque.BaselinePixelAlignment);

        var windowsGlass = WindowTextRendering.Resolve(isWindows: true, hasNativeTransparency: true);
        Assert.Equal(TextRenderingMode.Antialias, windowsGlass.TextRenderingMode);
        Assert.Equal(TextHintingMode.Strong, windowsGlass.TextHintingMode);
        Assert.Equal(BaselinePixelAlignment.Aligned, windowsGlass.BaselinePixelAlignment);

        var nonWindowsOpaque = WindowTextRendering.Resolve(isWindows: false, hasNativeTransparency: false);
        Assert.Equal(default, nonWindowsOpaque);

        var nonWindowsGlass = WindowTextRendering.Resolve(isWindows: false, hasNativeTransparency: true);
        Assert.Equal(default, nonWindowsGlass);
    }

    [AvaloniaFact]
    public void Sidebar_views_use_layout_rounding_zero_scroll_fade_and_no_idle_render_transforms()
    {
        var panel = new ProjectPanelView();
        var codex = new CodexSidebarView();
        var itemRow = new ItemRowView();
        var deviceSwitcher = new DeviceSwitcherView();
        var teamSpace = new TeamSpaceBarView();
        var rail = new ProjectRailView();

        Assert.True(panel.UseLayoutRounding);
        Assert.True(codex.UseLayoutRounding);
        Assert.True(itemRow.UseLayoutRounding);
        Assert.True(deviceSwitcher.UseLayoutRounding);
        Assert.True(teamSpace.UseLayoutRounding);
        Assert.True(rail.UseLayoutRounding);

        var host = new StackPanel { Children = { panel, codex, itemRow, deviceSwitcher, teamSpace, rail } };
        var window = new Window { Width = 800, Height = 600, Content = host };
        window.Show();
        try
        {
            var scrollAreas = panel.GetVisualDescendants().OfType<ScrollArea>().ToList();
            Assert.NotEmpty(scrollAreas);
            Assert.All(scrollAreas, area => Assert.Equal(0, area.FadeLength));

            // Drag lift and release must settle with no lingering RenderTransform on the row container.
            var rowRoot = itemRow.FindControl<Panel>("RowRoot");
            Assert.NotNull(rowRoot);
            Assert.Null(rowRoot.RenderTransform);
            itemRow.SetDragging(true);
            itemRow.SetDragging(false);
            Assert.True(Frames.Until(() => rowRoot.RenderTransform is null));

            // Overflow drawer content must carry no idle RenderTransform at rest.
            var overflowContent = rail.FindControl<StackPanel>("OverflowDrawerContent");
            Assert.NotNull(overflowContent);
            Assert.Null(overflowContent.RenderTransform);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Shell_viewmodel_rounds_committed_panel_width_to_integer_pixels()
    {
        var shell = AppHost.Get<ShellViewModel>();
        shell.CommitPanelWidth(263.4);
        Assert.Equal(263, shell.PanelWidth);

        shell.CommitPanelWidth(263.6);
        Assert.Equal(264, shell.PanelWidth);
    }

    private static void AssertWholeNumber(double value, string label) =>
        Assert.True(Math.Abs(value - Math.Round(value)) < 0.0001, $"Expected integer pixel value for {label}, got {value}.");
}
