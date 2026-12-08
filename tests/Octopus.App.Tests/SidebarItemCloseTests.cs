using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Icons.Lucide;
using Xunit;
using Button = Avalonia.Controls.Button;

namespace Octopus.App.Tests;

/// <summary>Session rows expose their close action only while hovered, without activating the session.</summary>
public sealed class SidebarItemCloseTests
{
    [AvaloniaTheory, FreshApp]
    [InlineData(ArcAppearance.Light)]
    [InlineData(ArcAppearance.Dark)]
    public void Hovering_a_session_replaces_its_status_dots_with_close_and_clicking_closes_only_that_session(ArcAppearance appearance)
    {
        ArcTheme.Apply(b => b.Appearance(appearance));
        var dir = Directory.CreateTempSubdirectory("octopus-row-close-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var target = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Closable" };
            var keeper = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Keeper" };
            projects.AddItem(project, target, activate: false);
            projects.AddItem(project, keeper, activate: true);
            Frames.Pump();
            Assert.Equal(keeper.Id, project.ActiveItemId);

            var panel = AppHost.Get<ShellViewModel>().Panel;
            ItemRowView FindRow(string id) => window.GetVisualDescendants().OfType<ItemRowView>()
                .Single(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == id);
            var targetRow = FindRow(target.Id);
            var keeperRow = FindRow(keeper.Id);
            var rowButton = targetRow.FindControl<Button>("RowButton")!;
            var closeButton = targetRow.FindControl<Button>("CloseItemButton")!;
            var statusIndicators = targetRow.FindControl<StackPanel>("StatusIndicators")!;
            var keeperCloseButton = keeperRow.FindControl<Button>("CloseItemButton")!;

            // Nothing is hovered yet: the close action stays hidden behind the normal status slot.
            Assert.False(closeButton.IsVisible);
            Assert.Equal(1d, statusIndicators.Opacity);
            Assert.True(statusIndicators.IsHitTestVisible);

            window.MouseMove(CenterInWindow(rowButton, window));
            Frames.Pump();

            Assert.True(rowButton.IsPointerOver);
            Assert.True(closeButton.IsVisible);
            Assert.Equal(16, closeButton.Bounds.Width);
            Assert.Equal(18, closeButton.Bounds.Height);
            Assert.Equal(0.72, closeButton.Opacity);
            Assert.Equal(0d, statusIndicators.Opacity);
            Assert.False(statusIndicators.IsHitTestVisible);
            Assert.False(keeperCloseButton.IsVisible);

            // Match the drag grip's compact icon treatment: no label or border, with theme-aware colors.
            var dragHandle = targetRow.FindControl<Border>("DragHandle")!;
            Assert.Equal(dragHandle.Width, closeButton.Width);
            Assert.Equal(dragHandle.Height, closeButton.Height);
            Assert.Equal(dragHandle.CornerRadius, closeButton.CornerRadius);
            Assert.Equal(dragHandle.Background, closeButton.Background);
            AssertThemeColor(closeButton.Background, ArcDesignTokenKind.Surface, appearance);
            AssertThemeColor(closeButton.Foreground, ArcDesignTokenKind.TextMuted, appearance);
            var closeBackground = closeButton.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Name == "PART_CloseBackground");
            var closeIcon = Assert.Single(closeButton.GetVisualDescendants().OfType<LucideIcon>());
            Assert.Equal(LucideIconKind.X, closeIcon.Kind);
            Assert.Equal(11.5, closeIcon.Size);
            Assert.Empty(closeButton.GetVisualDescendants().OfType<TextBlock>());
            ((IPseudoClasses)closeButton.Classes).Set(":pointerover", true);
            Frames.Pump();
            Assert.Equal(1d, closeButton.Opacity);
            AssertThemeColor(closeButton.Foreground, ArcDesignTokenKind.Danger, appearance);
            AssertThemeColor(closeBackground.Background, ArcDesignTokenKind.DangerSubtle, appearance);
            Assert.Equal(0, closeBackground.BorderThickness.Left);
            Assert.Equal(LucideIconKind.GripVertical, Assert.Single(dragHandle.GetVisualDescendants().OfType<LucideIcon>()).Kind);
            Assert.Equal(closeIcon.Size, dragHandle.GetVisualDescendants().OfType<LucideIcon>().Single().Size);
            ((IPseudoClasses)closeButton.Classes).Set(":pressed", true);
            Frames.Pump();
            Assert.Equal(1d, closeButton.Opacity);
            AssertThemeColor(closeButton.Foreground, ArcDesignTokenKind.Danger, appearance);
            AssertThemeColor(closeBackground.Background, ArcDesignTokenKind.DangerSubtle, appearance);
            ((IPseudoClasses)closeButton.Classes).Set(":pressed", false);
            ((IPseudoClasses)closeButton.Classes).Set(":pointerover", false);

            // Keep visual evidence beside the test output so both themes can be inspected without a desktop session.
            var shots = Environment.GetEnvironmentVariable("OCTOPUS_SIDEBAR_CLOSE_SHOTS");
            if (!string.IsNullOrWhiteSpace(shots))
            {
                Directory.CreateDirectory(shots);
                Frames.Save(window, Path.Combine(shots, $"sidebar-close-{appearance.ToString().ToLowerInvariant()}.png"));
            }

            // Hovering another row restores this one and only reveals that row's action.
            window.MouseMove(CenterInWindow(keeperRow.FindControl<Button>("RowButton")!, window));
            Frames.Pump();
            Assert.False(closeButton.IsVisible);
            Assert.Equal(1d, statusIndicators.Opacity);
            Assert.True(statusIndicators.IsHitTestVisible);
            Assert.True(keeperCloseButton.IsVisible);

            // Coming back reveals it again; the real pointer press on the nested button must not
            // activate the row or start a drag (both are handled by ShouldIgnoreDragStart).
            window.MouseMove(CenterInWindow(rowButton, window));
            Frames.Pump();
            Assert.True(closeButton.IsVisible);
            var closeCenter = CenterInWindow(closeButton, window);
            window.MouseDown(closeCenter, MouseButton.Left);
            Frames.Pump();
            Assert.All(window.GetVisualDescendants().OfType<ItemRowView>(), row => Assert.False(row.IsDragging));
            window.MouseUp(closeCenter, MouseButton.Left);
            Frames.Pump();

            Assert.DoesNotContain(project.Items, item => item.Id == target.Id);
            Assert.Contains(project.Items, item => item.Id == keeper.Id);
            Assert.DoesNotContain(panel.Items, row => row.Id == target.Id);
            Assert.Contains(panel.Items, row => row.Id == keeper.Id);
            Assert.Equal(keeper.Id, project.ActiveItemId);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertThemeColor(IBrush? actual, ArcDesignTokenKind kind, ArcAppearance appearance)
    {
        var app = Application.Current!;
        var variant = appearance == ArcAppearance.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Assert.True(app.TryGetResource(ArcDesignTokens.Key(kind), variant, out var value));
        var expected = value is Color color ? color : Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
        Assert.Equal(expected, Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);
    }

    private static Point CenterInWindow(Control control, Window window)
    {
        window.UpdateLayout();
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(center);
        return center!.Value;
    }
}