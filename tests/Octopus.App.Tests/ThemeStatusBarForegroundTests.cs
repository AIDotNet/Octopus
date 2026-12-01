using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Shell;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;
using Xunit;
using Button = Avalonia.Controls.Button;

namespace Octopus.App.Tests;

public sealed class ThemeStatusBarForegroundTests
{
    private static readonly ArcDesignTokenKind[] GlobalColors =
    [ArcDesignTokenKind.Foreground, ArcDesignTokenKind.TextMuted, ArcDesignTokenKind.TextSecondary,
        ArcDesignTokenKind.AccentStrong, ArcDesignTokenKind.SurfaceMuted];

    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color Token(ArcDesignTokenKind kind)
    {
        var app = Application.Current!;
        Assert.True(app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value));
        return value is Color color ? color : ColorOf(Assert.IsAssignableFrom<IBrush>(value));
    }

    private static void ApplyWhiteForeground()
    {
        var theme = ThemeReader.Parse("""{"workbench":{"statusBar.background":"#642CC2","statusBar.foreground":"#FFFFFF"}}""").Theme;
        WorkbenchThemeResources.Apply(Application.Current,
            ThemeComposer.Compose(ThemeAppearance.Light, theme, UserAppearance.FollowTheme));
        Frames.Pump();
    }

    [AvaloniaFact]
    public void Status_bar_foreground_updates_text_icons_and_all_button_states_without_changing_global_tokens()
    {
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
        var window = new MainWindow();
        window.Show();
        Frames.Pump();
        try
        {
            var before = GlobalColors.Select(Token).ToArray();
            var bar = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StatusBar");
            ApplyWhiteForeground();
            Assert.Equal(Color.Parse("#642CC2"), ColorOf(bar.Background));
            foreach (var text in bar.GetVisualDescendants().OfType<TextBlock>())
                Assert.Equal(Colors.White, ColorOf(text.Foreground));
            foreach (var icon in bar.GetVisualDescendants().OfType<LucideIcon>())
                Assert.Equal(Colors.White, ColorOf(icon.Foreground));
            foreach (var button in bar.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("status-bar-btn")))
            {
                button.Classes.Remove("active");
                Assert.Equal(Colors.White, ColorOf(button.Foreground));
                ((IPseudoClasses)button.Classes).Set(":pointerover", true);
                Assert.Equal(Colors.White, ColorOf(button.Foreground));
                var hover = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bg");
                var fill = ColorOf(hover.Background);
                Assert.InRange(fill.A, (byte)1, (byte)63);
                Assert.Equal(Colors.White.R, fill.R);
                Assert.Equal(Colors.White.G, fill.G);
                Assert.Equal(Colors.White.B, fill.B);
                button.Classes.Add("active");
                Assert.Equal(Colors.White, ColorOf(button.Foreground));
                ((IPseudoClasses)button.Classes).Set(":pointerover", false);
            }
            // Tooltip/popover styles must continue resolving the global Arc colors.
            Assert.Equal(before, GlobalColors.Select(Token).ToArray());
        }
        finally
        {
            window.Close();
            WorkbenchThemeResources.Apply(Application.Current, null);
        }
    }

    [AvaloniaTheory]
    [InlineData(ArcAppearance.Light)]
    [InlineData(ArcAppearance.Dark)]
    public void Removing_the_override_restores_each_original_role_and_button_state(ArcAppearance appearance)
    {
        ArcTheme.Apply(b => b.Appearance(appearance));
        var window = new MainWindow();
        window.Show();
        Frames.Pump();
        try
        {
            var bar = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StatusBar");
            ApplyWhiteForeground();
            WorkbenchThemeResources.Apply(Application.Current, null);
            Frames.Pump();
            Assert.Equal(Token(ArcDesignTokenKind.SurfaceMuted), ColorOf(bar.Background));
            var shell = AppHost.Get<ShellViewModel>();
            var device = bar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == shell.StatusDeviceName);
            Assert.Equal(Token(ArcDesignTokenKind.TextMuted), ColorOf(device.Foreground));
            var laptop = bar.GetVisualDescendants().OfType<LucideIcon>().Single(i => i.Kind == LucideIconKind.Laptop);
            Assert.Equal(Token(ArcDesignTokenKind.TextMuted), ColorOf(laptop.Foreground));
            var branch = bar.GetVisualDescendants().OfType<LucideIcon>().Single(i => i.Kind == LucideIconKind.GitBranch);
            Assert.Equal(Token(ArcDesignTokenKind.AccentStrong), ColorOf(branch.Foreground));
            foreach (var button in bar.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("status-bar-btn")))
            {
                button.Classes.Remove("active");
                Assert.Equal(Token(ArcDesignTokenKind.TextMuted), ColorOf(button.Foreground));
                ((IPseudoClasses)button.Classes).Set(":pointerover", true);
                Assert.Equal(Token(ArcDesignTokenKind.Foreground), ColorOf(button.Foreground));
                var hover = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bg");
                Assert.Equal(Token(ArcDesignTokenKind.BorderSubtle), ColorOf(hover.Background));
                ((IPseudoClasses)button.Classes).Set(":pointerover", false);
                button.Classes.Add("active");
                Assert.Equal(Token(ArcDesignTokenKind.TextSecondary), ColorOf(button.Foreground));
            }
        }
        finally
        {
            window.Close();
            WorkbenchThemeResources.Apply(Application.Current, null);
        }
    }
}
