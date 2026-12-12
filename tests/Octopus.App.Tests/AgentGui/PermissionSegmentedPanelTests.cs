using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Headless interaction tests for the draggable <see cref="PermissionSegmentedPanel"/> pill slider.</summary>
public sealed class PermissionSegmentedPanelTests
{
    private static AgentComposerCapabilities CreateComposer(
        string initialPermission,
        List<string>? commitLog = null)
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var codex = catalog.Find("codex")!;
        var composer = new AgentComposerCapabilities(
            codex,
            dialects.Resolve(codex.Acp?.Dialect),
            initialPermission,
            null,
            null,
            null,
            onPermissionChanged: id =>
            {
                commitLog?.Add(id);
                return Task.CompletedTask;
            });

        composer.UpdateFromRemote(new AcpComposerMessage
        {
            Permission = initialPermission,
            Permissions =
            [
                new() { Id = PermissionModes.Default, Label = "Default" },
                new() { Id = PermissionModes.AcceptEdits, Label = "Accept Edits" },
                new() { Id = PermissionModes.Plan, Label = "Plan" },
                new() { Id = PermissionModes.Auto, Label = "Auto" },
                new() { Id = PermissionModes.Full, Label = "Full Access" },
            ],
        });
        return composer;
    }

    private static (PermissionSegmentedPanel Panel, Panel TrackHost, Border TrackOuter, Window Window) MountPanel(
        AgentComposerCapabilities composer)
    {
        var panel = new PermissionSegmentedPanel
        {
            Width = 280,
            DataContext = composer,
        };
        var window = new Window
        {
            Width = 360,
            Height = 200,
            Content = new Border
            {
                Padding = new Thickness(20),
                Child = panel,
            },
        };
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var trackHost = panel.FindControl<Panel>("TrackHost")!;
        var trackOuter = panel.FindControl<Border>("TrackOuter")!;
        return (panel, trackHost, trackOuter, window);
    }

    private static Point StopWindowPoint(Panel trackHost, Window window, int index, int count)
    {
        var x = PermissionSegmentedPanel.XForFraction(
            PermissionSegmentedPanel.FractionForIndex(index, count),
            trackHost.Bounds.Width,
            count);
        var local = new Point(x, trackHost.Bounds.Height * 0.5);
        return trackHost.TranslatePoint(local, window)!.Value;
    }

    [AvaloniaFact]
    public void Dragging_thumb_previews_live_and_commits_only_once_on_release()
    {
        List<string> commits = [];
        var composer = CreateComposer(PermissionModes.Full, commits);
        var (panel, trackHost, _, window) = MountPanel(composer);
        try
        {
            string? pickedId = null;
            bool? pickedFromDrag = null;
            panel.PermissionPicked += (_, e) =>
            {
                pickedId = e.PermissionId;
                pickedFromDrag = e.FromDrag;
            };

            Assert.Equal(5, panel.StopCount);
            Assert.Equal(1.0, panel.DisplayFraction, precision: 3);

            // Grab the active thumb on the rightmost stop (Full Access).
            var fullPoint = StopWindowPoint(trackHost, window, 4, 5);
            window.MouseDown(fullPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.True(panel.IsDragging);
            Assert.Empty(commits);

            // Drag smoothly across Auto -> Plan -> Accept Edits without firing intermediate commits.
            var planPoint = StopWindowPoint(trackHost, window, 2, 5);
            window.MouseMove(planPoint);
            Dispatcher.UIThread.RunJobs();

            Assert.True(panel.IsDragging);
            Assert.Equal(0.5, panel.DisplayFraction, precision: 2);
            Assert.Equal(PermissionModes.Plan, composer.HoveredPermissionId);
            Assert.Equal("Plan", composer.DisplayedPermissionLabel);
            Assert.Equal(PermissionModes.Full, composer.SelectedPermissionId);
            Assert.Empty(commits);

            // Continue dragging to Default (leftmost stop) and release.
            var defaultPoint = StopWindowPoint(trackHost, window, 0, 5);
            window.MouseMove(defaultPoint);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PermissionModes.Default, composer.HoveredPermissionId);
            Assert.Empty(commits);

            window.MouseUp(defaultPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.False(panel.IsDragging);
            Assert.Null(composer.HoveredPermissionId);
            Assert.Equal(PermissionModes.Default, composer.SelectedPermissionId);
            Assert.Equal(PermissionModes.Default, pickedId);
            Assert.True(pickedFromDrag);
            Assert.Equal([PermissionModes.Default], commits);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Clicking_a_stop_without_dragging_commits_that_permission()
    {
        List<string> commits = [];
        var composer = CreateComposer(PermissionModes.Default, commits);
        var (panel, trackHost, _, window) = MountPanel(composer);
        try
        {
            string? pickedId = null;
            bool? pickedFromDrag = null;
            panel.PermissionPicked += (_, e) =>
            {
                pickedId = e.PermissionId;
                pickedFromDrag = e.FromDrag;
            };

            var autoPoint = StopWindowPoint(trackHost, window, 3, 5);
            window.MouseDown(autoPoint, MouseButton.Left);
            window.MouseUp(autoPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.False(panel.IsDragging);
            Assert.Equal(PermissionModes.Auto, composer.SelectedPermissionId);
            Assert.Equal(PermissionModes.Auto, pickedId);
            Assert.False(pickedFromDrag);
            Assert.Equal([PermissionModes.Auto], commits);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Pressing_away_from_thumb_then_dragging_promotes_to_drag_and_commits_drop_stop()
    {
        List<string> commits = [];
        var composer = CreateComposer(PermissionModes.Default, commits);
        var (panel, trackHost, _, window) = MountPanel(composer);
        try
        {
            bool? pickedFromDrag = null;
            panel.PermissionPicked += (_, e) => pickedFromDrag = e.FromDrag;

            var planPoint = StopWindowPoint(trackHost, window, 2, 5);
            var fullPoint = StopWindowPoint(trackHost, window, 4, 5);

            window.MouseDown(planPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(panel.IsDragging);

            window.MouseMove(fullPoint);
            Dispatcher.UIThread.RunJobs();
            Assert.True(panel.IsDragging);
            Assert.Equal(PermissionModes.Full, composer.HoveredPermissionId);
            Assert.Empty(commits);

            window.MouseUp(fullPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(PermissionModes.Full, composer.SelectedPermissionId);
            Assert.True(pickedFromDrag);
            Assert.Equal([PermissionModes.Full], commits);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Hovering_previews_permission_and_keyboard_arrows_step_selection()
    {
        var composer = CreateComposer(PermissionModes.AcceptEdits);
        var (panel, trackHost, trackOuter, window) = MountPanel(composer);
        try
        {
            // Hovering over Auto updates preview label without changing selection.
            var autoPoint = StopWindowPoint(trackHost, window, 3, 5);
            window.MouseMove(autoPoint);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(3, panel.HoveredStopIndex);
            Assert.Equal(PermissionModes.Auto, composer.HoveredPermissionId);
            Assert.Equal("Auto", composer.DisplayedPermissionLabel);
            Assert.Equal(PermissionModes.AcceptEdits, composer.SelectedPermissionId);

            // Moving outside the track clears hover preview.
            window.MouseMove(new Point(2, 2));
            Dispatcher.UIThread.RunJobs();
            Assert.Null(composer.HoveredPermissionId);
            Assert.Equal("Accept Edits", composer.DisplayedPermissionLabel);

            // Focus track and step via keyboard.
            trackOuter.Focus();
            Dispatcher.UIThread.RunJobs();

            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PermissionModes.Plan, composer.SelectedPermissionId);

            window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PermissionModes.Full, composer.SelectedPermissionId);

            window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PermissionModes.Default, composer.SelectedPermissionId);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
