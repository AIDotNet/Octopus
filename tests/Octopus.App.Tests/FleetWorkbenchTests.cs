using System.Text;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Ssh;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The device workbench: the page with a made-up fleet, and its place in the real shell.</summary>
public sealed class FleetWorkbenchTests
{
    [Fact]
    public void Hive_opens_by_default_with_real_tasks_local_sessions_and_empty_device_targets()
    {
        using var page = new Page(hive: true);
        Assert.True(page.State.IsHive);
        Assert.Empty(page.State.Canvas.Zones);
        Assert.Equal(page.Host.Snapshot.Devices.Count, page.Every("fleet-hive").Count);
        Assert.Equal(9, page.Every("fleet-hive-cell").Count);
        var local = page.Card(DeviceKeys.Local);
        Assert.Single(FindAll(local, "data-task-id", "t-merge"));
        Assert.Single(FindAll(local, "data-session-id", "s-1"));
        Assert.Empty(FindAll(page.Card(FakeFleetHost.Cloud), "data-task-id", "t-merge"));

        page.Click(page.Need("fleet-hive-cell", "data-task-id", "t-ask"));
        Assert.Equal("t-ask", Assert.IsType<FleetTaskPanel>(page.State.Panel).TaskId);
        Assert.NotNull(page.Find("fleet-approval"));
        page.Press(PhysicalKey.Escape);
        page.Click(page.Need("fleet-hive-cell", "data-session-id", "s-1"));
        Assert.Equal(["session s-1"], page.Host.Calls);
        page.Click(FindAll(page.Card(FakeFleetHost.Server), "data-slot", "fleet-hive-cell").Single());
        Assert.Equal(FakeFleetHost.Server, Assert.IsType<FleetDevicePanel>(page.State.Panel).Key);
    }

    [Fact]
    public void Hive_and_cards_keep_separate_positions_and_share_live_work_and_zone_rules()
    {
        using var page = new Page(hive: true);
        var key = FakeFleetHost.Mini;
        var start = page.State.Canvas.Cards[key];
        var caption = FindAll(page.Card(key), "data-slot", "fleet-hive-caption").Single();
        var point = Center(caption);
        page.Drag(point, new Point(point.X + 40, point.Y + 32));
        var moved = page.State.Canvas.Cards[key];
        Assert.NotEqual(start, moved);
        Assert.Null(page.State.Panel);
        page.Click(page.Need("fleet-toolbar", action: "fleet-lock"));
        page.Click(page.Need("fleet-toolbar", action: "fleet-tidy"));
        Assert.Equal(moved, page.State.Canvas.Cards[key]);
        page.Click(page.Need("fleet-toolbar", action: "fleet-lock"));
        page.Click(page.Need("fleet-toolbar", action: "fleet-cards"));
        Assert.False(page.State.IsHive);
        Assert.Empty(page.Every("fleet-hive-cell"));
        Assert.Equal("t-ask", page.Need("fleet-task", "data-task-id", "t-ask").GetAttribute("data-task-id"));
        page.State.SetDeviceZone(FakeFleetHost.Windows, FleetDeviceState.ProductionZone);
        var card = page.State.Canvas.Cards[key];
        page.Host.Snapshot = page.Host.Snapshot with { Tasks = [.. page.Host.Snapshot.Tasks.Where(t => t.Id != "t-ask")] };
        page.State.Refresh();
        page.Pump();
        page.Click(page.Need("fleet-toolbar", action: "fleet-hive"));
        Assert.Equal(moved, page.State.Canvas.Cards[key]);
        Assert.True(page.State.PolicyOf(FakeFleetHost.Windows).RequireConfirmation);
        Assert.Empty(FindAll(page.Card(key), "data-task-id", "t-ask"));
        page.Click(FindAll(page.Card(key), "data-slot", "fleet-hive-cell").Single());
        Assert.Equal(key, Assert.IsType<FleetDispatchPanel>(page.State.Panel).DeviceKey);
        page.State.SetHive(false);
        Assert.Equal(card, page.State.Canvas.Cards[key]);
    }

    [Fact]
    public void Busy_hive_caps_visible_work_without_losing_access_to_the_overflow()
    {
        using var page = new Page(hive: true);
        var session = page.Host.Snapshot.Sessions[0];
        page.Host.Snapshot = page.Host.Snapshot with
        {
            Sessions = [.. Enumerable.Range(1, 15).Select(i => session with { Id = $"s-{i}" })],
        };
        page.State.Refresh();
        page.Pump();
        var cells = FindAll(page.Card(DeviceKeys.Local), "data-slot", "fleet-hive-cell").ToList();
        Assert.Equal(FleetHiveLayout.Capacity, cells.Count);
        Assert.Contains("+5", TextOf(cells[^1]), StringComparison.Ordinal);
        page.Click(cells[^1]);
        Assert.Equal(DeviceKeys.Local, Assert.IsType<FleetDevicePanel>(page.State.Panel).Key);
        Assert.Equal(FleetHiveLayout.Capacity, page.Every("fleet-hive-session").Count);
    }

    [Fact]
    public void Hive_keeps_the_task_and_session_drag_workflows()
    {
        using var page = new Page(hive: true);
        page.Drag(Center(page.Need("fleet-hive-cell", "data-task-id", "t-fetch")), Center(page.Card(DeviceKeys.Local)));
        Assert.Contains("fetch t-fetch", page.Host.Calls);
        page.Drag(Center(page.Need("fleet-hive-cell", "data-session-id", "s-1")), Center(page.Card(FakeFleetHost.Mini)));
        var panel = Assert.IsType<FleetDispatchPanel>(page.State.Panel);
        Assert.Equal("s-1", panel.SessionId);
        Assert.Equal(FakeFleetHost.Mini, panel.DeviceKey);
    }

    [Fact]
    public void Hive_filters_live_work_and_offers_reconnection_without_resending_a_failed_task()
    {
        using var page = new Page(hive: true);
        var tasks = page.Host.Snapshot.Tasks;
        var running = tasks.Single(t => t.State == FleetTaskState.Running);
        page.Host.Snapshot = page.Host.Snapshot with { Tasks = [.. tasks, running with { Id = "second" }] };
        page.State.Refresh();
        page.Pump();
        page.Click(page.Need("fleet-need", "data-state", "Running"));
        var filtered = page.Every("fleet-task");
        Assert.Equal(2, filtered.Count);
        Assert.All(filtered, row => Assert.Equal("Running", row.GetAttribute("data-state")));
        page.Click(page.Need("fleet-toolbar", action: "fleet-tasks"));
        Assert.Equal(tasks.Count + 1, page.Every("fleet-task").Count);
        page.Click(page.Need("fleet-need", "data-state", "Failed"));
        page.PressButton("fleet-task-reconnect");
        Assert.Equal([$"connect {FakeFleetHost.Nas}"], page.Host.Calls);
        Assert.Empty(page.Host.Dispatched);
    }

    [Fact]
    public void Hive_keeps_controls_reachable_in_a_narrow_window()
    {
        using var page = new Page(new Size(580, 640), hive: true);
        var start = page.Need("fleet-toolbar", action: "fleet-new");
        Assert.InRange(start.GetBoundingClientRect().Right, 10, 580);
        page.Click(start);
        Assert.IsType<FleetDispatchPanel>(page.State.Panel);
        page.Press(PhysicalKey.Escape);
        page.Click(page.Need("fleet-view", action: "fleet-hive-guide"));
        Assert.NotNull(page.Find("fleet-hive-guide"));
        page.Press(PhysicalKey.Escape);
        page.Click(page.Need("fleet-hive-cell", "data-task-id", "t-run"));
        Assert.Equal("t-run", Assert.IsType<FleetTaskPanel>(page.State.Panel).TaskId);
    }

    [Fact]
    public void Hive_animation_stops_when_hidden_disabled_or_idle()
    {
        using var page = new Page(motion: ArcMotionLevel.Full, hive: true);
        Assert.True(page.State.Pulse.IsBeating);
        page.State.SetHiveMotion(false);
        page.Pump();
        Assert.False(page.State.Pulse.IsBeating);
        Assert.Empty(page.Need("fleet-motion").Children);
        page.State.SetHiveMotion(true);
        page.State.SetHiveLinks(false);
        page.Pump();
        Assert.True(page.State.Pulse.IsBeating);
        Assert.Empty(page.Need("fleet-motion").Children);
        page.Host.Snapshot = page.Host.Snapshot with { Tasks = [] };
        page.State.Refresh();
        page.Pump();
        Assert.False(page.State.Pulse.IsBeating);
    }

    [Fact]
    public void Workbench_opens_directly_on_the_canvas_with_only_device_looks_in_the_library()
    {
        using var page = new Page();
        Assert.All(page.State.Snapshot.Devices, device => Assert.NotNull(page.TryCard(device.Key)));
        var toolbar = page.Need("fleet-toolbar");
        Assert.DoesNotContain(All(toolbar), static element =>
            element.GetAttribute("data-action") is "fleet-scene-canvas" or "fleet-scene-room" or "office-toggle");
        Assert.Single(FindAll(toolbar, "data-action", "fleet-zones"));
        Assert.Single(FindAll(toolbar, "data-action", "fleet-tidy"));
        Assert.Single(FindAll(toolbar, "data-action", "fleet-lock"));

        page.Click(page.Need("fleet-toolbar", action: "fleet-library"));
        Assert.Empty(FindAll(page.Need("fleet-panel"), "role", "tab"));
        var gallery = page.Need("fleet-gallery");
        Assert.Single(FindAll(gallery, "data-asset", FleetAssetCatalog.DefaultDevice));
        Assert.All(FleetAssetCatalog.Builtin, entry =>
        {
            Assert.Equal(FleetAsset.DeviceKind, entry.Asset?.Kind);
            Assert.Single(FindAll(gallery, "data-asset", entry.Key));
        });
    }

    [Fact]
    public void Clicking_a_machine_opens_its_panel_and_a_click_beside_it_closes_the_panel()
    {
        using var page = new Page();
        Assert.Null(page.Find("fleet-panel"));

        page.ClickAt(Head(page.Card(FakeFleetHost.Mini)));
        Assert.Equal(new FleetDevicePanel(FakeFleetHost.Mini, FleetDeviceTab.Overview), page.State.Panel);
        Assert.Contains("Mac mini", TextOf(page.Need("fleet-panel")), StringComparison.Ordinal);

        page.ClickAt(new Point(700, 830));
        Assert.Null(page.State.Panel);
        Assert.Null(page.Find("fleet-panel"));
    }

    [Fact]
    public void Panels_stay_inside_the_window_next_to_every_machine()
    {
        using var page = new Page(new Size(900, 600));
        foreach (var device in page.State.Snapshot.Devices)
        {
            page.State.OpenDevice(device.Key);
            page.Pump();
            var box = page.Need("fleet-panel").GetBoundingClientRect();
            Assert.InRange(box.Left, 0, 900 - box.Width);
            Assert.InRange(box.Top, 0, 600 - box.Height);
            Assert.True(box.Height > 300);
        }
    }

    [Fact]
    public void Escape_goes_back_from_a_task_to_the_machine_and_then_closes()
    {
        using var page = new Page();
        page.State.OpenDevice(FakeFleetHost.Mini);
        page.State.OpenTask("t-ask");
        page.Pump();

        page.Press(PhysicalKey.Escape);
        Assert.IsType<FleetDevicePanel>(page.State.Panel);
        page.Press(PhysicalKey.Escape);
        Assert.Null(page.State.Panel);
    }

    [Fact]
    public void The_only_task_that_needs_an_answer_opens_from_the_toolbar_and_is_answered_there()
    {
        using var page = new Page();
        page.Click(page.Need("fleet-need", "data-state", "NeedsApproval"));
        Assert.Equal("t-ask", Assert.IsType<FleetTaskPanel>(page.State.Panel).TaskId);
        var question = page.Need("fleet-approval");
        Assert.Contains("rm -rf ./dist", TextOf(question), StringComparison.Ordinal);

        page.Click(ButtonWith(question, AppLangResources.Get(AppLangResourceKind.FleetReject)));
        Assert.Equal(["reject a1"], page.Host.Calls);
    }

    [Fact]
    public void Failed_action_is_told_and_nothing_else_happens()
    {
        using var page = new Page();
        page.Host.Error = "The branch is gone.";
        page.Click(page.Need("fleet-task", "data-task-id", "t-fetch", "fleet-task-action"));
        Assert.Equal(["fetch t-fetch"], page.Host.Calls);
        Assert.Contains("The branch is gone.", TextOf(page.Need("fleet-notice")), StringComparison.Ordinal);
        Assert.Null(page.State.Panel);
    }

    [Fact]
    public void Dragging_a_machine_into_the_production_box_makes_the_rule_and_a_locked_layout_does_not()
    {
        using var page = new Page();
        var start = new Point(Center(page.Card(FakeFleetHost.Mini)).X, page.Card(FakeFleetHost.Mini).GetBoundingClientRect().Top + 12);
        var into = page.Screen(page.State.Canvas.Production.X + 150, page.State.Canvas.Production.Y + 70);

        page.State.SetLocked(true);
        page.Drag(start, into);
        Assert.Equal(FleetZone.Standard, page.State.ZoneOf(FakeFleetHost.Mini));

        page.State.SetLocked(false);
        page.Click(page.Need("fleet-zoom", action: "fleet-zoom-fit"));
        page.Drag(start, into);
        Assert.Equal(FleetZone.Production, page.State.ZoneOf(FakeFleetHost.Mini));
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.FleetZoneProductionRule), TextOf(page.Need("fleet-notice")), StringComparison.Ordinal);
        // Dropped, not clicked.
        Assert.Null(page.State.Panel);
    }

    [Fact]
    public void Session_dropped_on_a_machine_is_sent_with_what_the_user_writes()
    {
        using var page = new Page();
        page.Drag(Center(page.Need("fleet-session", "data-session-id", "s-1")), Center(page.Card(FakeFleetHost.Cloud)));
        Assert.Equal((FakeFleetHost.Cloud, "s-1"), page.State.Panel is FleetDispatchPanel p ? (p.DeviceKey, p.SessionId) : default);

        page.Click(page.Need("fleet-dispatch-text"));
        page.Mounted.Root.Input.DispatchTextInput("Finish it");
        page.Pump();
        page.Click(page.Need("fleet-dispatch", action: "fleet-dispatch-send"));

        Assert.Equal(new FleetDispatch(FakeFleetHost.Cloud, "p-octopus", "claude", PermissionModes.Default, "Finish it", "s-1"), Assert.Single(page.Host.Dispatched));
        Assert.Null(page.State.Panel);
    }

    [Fact]
    public void Floating_panels_can_be_dragged_by_header_and_header_buttons_still_work()
    {
        using var page = new Page();
        page.State.OpenDispatch(DeviceKeys.Local);
        page.Pump();

        var panel = page.Need("fleet-panel");
        var head = page.Need("fleet-panel-head");
        var before = panel.GetBoundingClientRect();
        var headRect = head.GetBoundingClientRect();
        var dragFrom = new Point(headRect.Left + 40, headRect.Top + (headRect.Height / 2));
        var dx = before.Left > 220 ? -120f : 120f;
        var dy = before.Top > 180 ? -60f : 60f;

        page.Drag(dragFrom, new Point(dragFrom.X + dx, dragFrom.Y + dy));
        var after = page.Need("fleet-panel").GetBoundingClientRect();
        Assert.InRange(after.Left - before.Left, dx - 2, dx + 2);
        Assert.InRange(after.Top - before.Top, dy - 2, dy + 2);

        // Clicking close inside the draggable header still closes the card.
        page.Click(page.Need("fleet-panel", action: "fleet-panel-close"));
        Assert.Null(page.State.Panel);

        // Task cards are also draggable and stay clamped inside the view.
        page.State.OpenTask("t-run");
        page.Pump();
        var taskBefore = page.Need("fleet-panel").GetBoundingClientRect();
        var taskHead = page.Need("fleet-panel-head").GetBoundingClientRect();
        var taskStart = new Point(taskHead.Left + 40, taskHead.Top + (taskHead.Height / 2));
        page.Drag(taskStart, new Point(taskStart.X - 2000, taskStart.Y - 2000));
        var taskAfter = page.Need("fleet-panel").GetBoundingClientRect();
        var viewRect = page.Need("fleet-view").GetBoundingClientRect();
        Assert.NotEqual(taskBefore.Left, taskAfter.Left);
        Assert.InRange(taskAfter.Left, viewRect.Left, viewRect.Right - taskAfter.Width);
        Assert.InRange(taskAfter.Top, viewRect.Top, viewRect.Bottom - taskAfter.Height);
    }

    [Fact]
    public void Dispatch_panel_supports_image_attachments_and_model_selection()
    {
        var tempImage = Path.Combine(Path.GetTempPath(), $"fleet-dispatch-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(tempImage, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        try
        {
            using var page = new Page();
            page.Host.PickedAttachments = [tempImage];
            page.State.OpenDispatch(DeviceKeys.Local);
            page.Pump();

            // Pick an image attachment via the dispatch toolbar button.
            page.Click(page.Need("fleet-dispatch", action: "fleet-dispatch-attach"));
            Assert.True(page.WaitFor(() => page.Find("fleet-dispatch-attachments") is not null));
            Assert.Contains("pick-attachments", page.Host.Calls);

            // Pick a model from the model dropdown.
            var modelBox = page.Need("fleet-dispatch-model");
            page.Click(modelBox);
            page.Pump();
            var opusOption = All(page.Mounted.Root.RootElement)
                .First(static e => e.GetAttribute("role") == "option" && TextOf(e).Contains("Claude Opus 4.6", StringComparison.Ordinal));
            page.Click(opusOption);
            page.Pump();

            // Image-only dispatch is allowed and includes both model and attachment path.
            page.Click(page.Need("fleet-dispatch", action: "fleet-dispatch-send"));
            var dispatched = Assert.Single(page.Host.Dispatched);
            Assert.Equal("claude-opus-4-6", dispatched.ModelId);
            Assert.Equal([tempImage], dispatched.Attachments);
            Assert.Null(page.State.Panel);
        }
        finally
        {
            if (File.Exists(tempImage)) File.Delete(tempImage);
        }
    }

    [Fact]
    public void Session_dropped_on_a_machine_that_cannot_take_it_goes_nowhere()
    {
        using var page = new Page();
        page.Drag(Center(page.Need("fleet-session", "data-session-id", "s-1")), Center(page.Card(FakeFleetHost.Server)));
        Assert.Null(page.State.Panel);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.FleetReasonNoOctopus), TextOf(page.Need("fleet-notice")), StringComparison.Ordinal);
    }

    [Fact]
    public void Production_shows_the_warning_and_the_lab_runs_without_asking()
    {
        using var page = new Page();
        page.State.SetZone(FakeFleetHost.Mini, FleetZone.Production);
        page.State.SetZone(FakeFleetHost.Cloud, FleetZone.Lab);

        page.State.OpenDispatch(FakeFleetHost.Mini);
        page.Pump();
        Assert.NotNull(page.Find("fleet-production-warning"));

        page.State.OpenDispatch(FakeFleetHost.Cloud);
        page.Pump();
        Assert.Null(page.Find("fleet-production-warning"));
        page.Click(page.Need("fleet-dispatch-text"));
        page.Mounted.Root.Input.DispatchTextInput("Build");
        page.Pump();
        page.Click(page.Need("fleet-dispatch", action: "fleet-dispatch-send"));
        Assert.Equal(PermissionModes.Full, Assert.Single(page.Host.Dispatched).Permission);
    }

    [Fact]
    public void Panning_moves_the_cards_and_a_click_still_finds_them()
    {
        using var page = new Page();
        var before = page.Card(FakeFleetHost.Mini).GetBoundingClientRect();
        var local = page.Card(DeviceKeys.Local).GetBoundingClientRect();
        page.Drag(new Point(700, 830), new Point(660, 800));

        var after = page.Card(FakeFleetHost.Mini).GetBoundingClientRect();
        Assert.Equal((-40f, -30f), (MathF.Round(after.Left - before.Left), MathF.Round(after.Top - before.Top)));
        Assert.Equal(local.Width, page.Card(DeviceKeys.Local).GetBoundingClientRect().Width, 1f);

        page.ClickAt(Head(page.Card(FakeFleetHost.Mini)));
        Assert.Equal(FakeFleetHost.Mini, Assert.IsType<FleetDevicePanel>(page.State.Panel).Key);
    }

    [Fact]
    public void Pinching_zooms_around_the_pointer_and_two_fingers_move_the_page()
    {
        using var page = new Page();
        var at = new Point(720, 700);
        // Only the number: a test beside this one may change the language in between.
        string Zoom() => TextOf(page.Need("fleet-zoom")).Split('%')[0];
        var before = Zoom();

        page.Wheel(at, 0, -40, KeyModifiers.Control);
        var zoomed = Zoom();
        Assert.NotEqual(before, zoomed);

        page.Wheel(at, 30, 20, KeyModifiers.None);
        Assert.Equal(zoomed, Zoom());

        page.Wheel(at, 0, 40, KeyModifiers.Control);
        Assert.Equal(before, Zoom());
    }

    [Fact]
    public void Icon_of_a_running_task_turns_and_the_others_rest()
    {
        using var page = new Page(motion: ArcMotionLevel.Full);
        VisualProps LookOf(string task) => FindAll(page.Need("fleet-task", "data-task-id", task), "data-slot", "fleet-state-icon").Single().VisualOverride;

        var angles = new HashSet<float>();
        for (var i = 0; i < 20; i++)
        {
            // The clock of the animations is the real one.
            Thread.Sleep(40);
            page.Pump();
            _ = angles.Add(LookOf("t-run").RotationRad);
        }

        Assert.True(angles.Count > 3, $"Only {angles.Count} positions.");
        Assert.True(LookOf("t-fail").IsIdentity);
    }

    [Fact]
    public void Lights_blink_on_a_patch_of_their_own_and_stand_still_without_animations()
    {
        using (var page = new Page(motion: ArcMotionLevel.Full))
        {
            // Without running work the lights are all that moves.
            page.Host.Snapshot = page.Host.Snapshot with { Tasks = [] };
            page.State.Refresh();
            Assert.True(page.WaitFor(() => page.Every("fleet-part").Count > 3), "Nothing moves.");
            Assert.True(page.State.Pulse.IsBeating);
            page.Run(900);

            var pictures = new HashSet<string>();
            for (var until = Environment.TickCount64 + 6000; pictures.Count < 4 && Environment.TickCount64 < until;)
            {
                page.Run(100);
                _ = pictures.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(page.Shot("fleet-view"))));
            }

            Assert.True(pictures.Count > 3, $"Only {pictures.Count} pictures.");
        }

        using var still = new Page();
        still.Run(400);
        Assert.Empty(still.Every("fleet-part"));
        // The time of the running task is news, not decoration.
        Assert.False(still.State.Pulse.IsBeating);
    }

    [Fact]
    public void Screen_is_dark_before_the_first_line_is_written()
    {
        using var page = new Page(motion: ArcMotionLevel.Full);
        var tasks = page.Host.Snapshot.Tasks;
        page.Host.Snapshot = page.Host.Snapshot with { Tasks = [tasks.Single(static t => t.State == FleetTaskState.Running) with { DeviceKey = DeviceKeys.Local }] };
        page.State.Refresh();
        Assert.True(page.WaitFor(() => page.Every("fleet-part").Count > 3), "Nothing moves.");
        page.Run(900);

        // The patch without the first line lies on the others, which still show the lines before their own.
        var orders = new List<int>();
        foreach (var part in FindAll(page.Card(DeviceKeys.Local), "data-slot", "fleet-part"))
        {
            if (part.GetAttribute("data-part") is { } name && name.StartsWith("Type", StringComparison.Ordinal))
            {
                orders.Add(int.Parse(name["Type".Length..], System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        Assert.True(orders.Count > 1);
        Assert.Equal(orders.OrderDescending(), orders);
    }

    [Fact]
    public void Machine_slides_to_its_new_place_and_a_click_finds_it_there_at_once()
    {
        using var page = new Page(motion: ArcMotionLevel.Full);
        page.Run(500);
        var before = page.Card(FakeFleetHost.Mini).GetBoundingClientRect();
        // Below everything: the others stay where they are now, so a spot among them would be covered.
        var bounds = page.State.Canvas.Bounds;
        page.State.Place(FakeFleetHost.Mini, new System.Numerics.Vector2(page.State.Canvas.Cards[FakeFleetHost.Mini].X, (float)bounds.Bottom + 60));

        var offset = page.Card(FakeFleetHost.Mini).VisualOverride;
        Assert.False(offset.IsIdentity);
        page.Run(700);
        Assert.True(page.Card(FakeFleetHost.Mini).VisualOverride.IsIdentity);
        Assert.NotEqual(before, page.Card(FakeFleetHost.Mini).GetBoundingClientRect());
        page.ClickAt(Head(page.Card(FakeFleetHost.Mini)));
        Assert.Equal(FakeFleetHost.Mini, Assert.IsType<FleetDevicePanel>(page.State.Panel).Key);
    }

    [Fact]
    public void Panel_fades_in_once_and_the_camera_flies_until_the_user_takes_over()
    {
        using var page = new Page(motion: ArcMotionLevel.Full);
        page.Run(500);
        page.State.OpenDevice(FakeFleetHost.Mini);
        // Frame by frame: on a busy computer a movement is over after a few slow frames.
        var faded = false;
        page.Run(100, () => faded |= page.Find("fleet-panel")?.HasVisualOverride == true);
        Assert.True(faded);
        page.Run(500);
        Assert.False(page.Need("fleet-panel").HasVisualOverride);
        page.State.OpenDevice(FakeFleetHost.Mini, FleetDeviceTab.Agents);
        page.Pump();
        Assert.False(page.Need("fleet-panel").HasVisualOverride);
        page.State.ClosePanel();
        page.Pump();

        var zooms = new HashSet<string>();
        _ = page.Mounted.Root.Input.Activate(page.Need("fleet-zoom", action: "fleet-zoom-in"));
        page.Run(600, () => zooms.Add(TextOf(page.Need("fleet-zoom"))));
        Assert.True(zooms.Count > 3, $"Only {zooms.Count} steps.");

        page.Click(page.Need("fleet-zoom", action: "fleet-zoom-fit"));
        page.Wheel(new Point(720, 700), 0, -10, KeyModifiers.Control);
        var held = TextOf(page.Need("fleet-zoom")).Split('%')[0];
        page.Run(400);
        Assert.Equal(held, TextOf(page.Need("fleet-zoom")).Split('%')[0]);
    }

    [Fact]
    public void New_work_lights_up_once_and_old_work_does_not()
    {
        using var page = new Page(motion: ArcMotionLevel.Full);
        Assert.Empty(page.Every("fleet-fresh"));
        var task = page.Host.Snapshot.Tasks.Single(static t => t.Id == "t-run");
        page.Host.Snapshot = page.Host.Snapshot with { Tasks = [.. page.Host.Snapshot.Tasks, task with { Id = "t-new" }] };
        page.State.Refresh();
        page.Pump();
        Assert.Single(page.Every("fleet-fresh"));
        Assert.False(page.State.TakeFresh("t-new"));
        Assert.False(page.State.TakeFresh("t-run"));
    }

    [Fact]
    public void Large_picture_has_the_same_pixels_and_is_gone_after_its_release()
    {
        using var dc = new DrawingContext();
        dc.FillRect(new Rect(3.5f, 2, 20, 9.25f), Color.FromRgba(0xd9, 0x77, 0x57, 0x90));
        dc.DrawDisplayList(FleetPainterList());
        var list = dc.Finish();
        var size = new PixelSize(61, 47);

        using var expected = FleetPainter.Render(list, size, default);
        var large = FleetPixels.Render(list, size, default);
        Assert.Contains(expected.ToRgbaUnpremultiplied(), static b => b != 0);
        Assert.Equal(expected.ToRgbaUnpremultiplied(), large.ToRgbaUnpremultiplied());

        FleetPixels.Release(large);
        Assert.True(large.IsDisposed);
        FleetPixels.Release(large);
        FleetPixels.Release(null);

        static DisplayList FleetPainterList()
        {
            using var inner = new DrawingContext();
            inner.Translate(30, 40);
            FleetPainter.Device(FleetAssetCatalog.Builtin[0].Asset!, null, new FleetDrawState(true)).Draw(inner);
            return inner.Finish();
        }
    }

    [Fact]
    public void Finished_work_is_fetched_by_dropping_it_on_this_computer_and_only_there()
    {
        using var page = new Page();
        Point Row(string id) => Center(page.Need("fleet-task", "data-task-id", id));

        page.Drag(Row("t-fetch"), Center(page.Card(FakeFleetHost.Mini)));
        Assert.Empty(page.Host.Calls);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.FleetDropFetchFirst), TextOf(page.Need("fleet-notice")), StringComparison.Ordinal);

        page.Drag(Row("t-run"), Head(page.Card(DeviceKeys.Local)));
        Assert.Empty(page.Host.Calls);

        page.Drag(Row("t-fetch"), Head(page.Card(DeviceKeys.Local)));
        Assert.Equal(["fetch t-fetch"], page.Host.Calls);

        page.ClickAt(Row("t-fetch"));
        Assert.Equal("t-fetch", Assert.IsType<FleetTaskPanel>(page.State.Panel).TaskId);
    }

    [Fact]
    public void Command_runs_on_an_ssh_host_and_shows_on_its_line()
    {
        using var page = new Page();
        page.State.OpenDevice(FakeFleetHost.Server);
        page.Pump();
        var lines = page.State.Lines().Count;
        page.Click(page.Need("fleet-command"));
        page.Mounted.Root.Input.DispatchTextInput("df -h");
        page.Pump();
        page.Click(page.Need("fleet-panel", action: "fleet-command-run"));
        Assert.Equal([$"run {FakeFleetHost.Server} df -h"], page.Host.Calls);
        Assert.Contains((DeviceKeys.Local, FakeFleetHost.Server, FleetTaskState.Running), page.State.Lines());

        page.Host.Command.SetResult(new FleetCommandResult(1, "disk full"));
        Assert.True(page.WaitFor(() => page.Find("fleet-command-output") is not null));
        Assert.Contains("disk full", TextOf(page.Need("fleet-command-output")), StringComparison.Ordinal);
        Assert.Contains("1", TextOf(page.Need("fleet-command-exit")), StringComparison.Ordinal);
        Assert.Equal(lines, page.State.Lines().Count);
    }

    [Fact]
    public void Command_on_a_production_host_is_asked_for_twice_and_can_be_stopped()
    {
        using var page = new Page();
        page.State.SetZone(FakeFleetHost.Server, FleetZone.Production);
        page.State.OpenDevice(FakeFleetHost.Server);
        page.Pump();
        page.Click(page.Need("fleet-command"));
        page.Mounted.Root.Input.DispatchTextInput("reboot");
        page.Pump();
        page.Click(page.Need("fleet-panel", action: "fleet-command-run"));
        Assert.Empty(page.Host.Calls);
        Assert.NotNull(page.Find("fleet-production-warning"));

        page.Click(page.Need("fleet-panel", action: "fleet-command-run"));
        Assert.Single(page.Host.Calls);
        page.Click(page.Need("fleet-panel", action: "fleet-command-stop"));
        Assert.True(page.WaitFor(() => page.State.CommandOn(FakeFleetHost.Server)?.Result is { ExitCode: null, Error: not null }));
    }

    [Fact]
    public void Agent_is_installed_here_and_its_command_copied_for_another_machine()
    {
        using var page = new Page();
        page.State.OpenDevice(DeviceKeys.Local, FleetDeviceTab.Agents);
        page.Pump();
        page.PressButton("fleet-add-agent");
        Assert.Contains("brew install gemini", TextOf(page.Need("fleet-install-command")), StringComparison.Ordinal);
        page.PressButton("fleet-install");
        Assert.Equal(["install gemini"], page.Host.Calls);

        page.State.OpenDevice(FakeFleetHost.Mini, FleetDeviceTab.Agents);
        page.Pump();
        page.PressButton("fleet-add-agent");
        page.PressButton("fleet-copy-install");
        Assert.Equal("copy npm i -g gemini", page.Host.Calls[^1]);
    }

    [Fact]
    public void Turn_has_a_start_only_when_somebody_saw_it_begin()
    {
        var time = new FakeClock();
        var clock = new FleetTurnClock(time);
        var old = time.GetUtcNow() - TimeSpan.FromDays(1);
        clock.SeeDevice("here", isOnline: true);
        Assert.Null(clock.Since("busy at start", "here", true, old));
        Assert.Null(clock.Since("a", "here", false, old));

        time.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(time.Now, clock.Since("a", "here", true, old));
        var began = time.Now;
        time.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(began, clock.Since("a", "here", true, old));
        Assert.Null(clock.Since("busy at start", "here", true, old));

        // A machine that has just connected reports what it has been doing for a while.
        Assert.Null(clock.Since("far", "there", false, old));
        clock.SeeDevice("there", isOnline: true);
        time.Now += TimeSpan.FromSeconds(2);
        Assert.Null(clock.Since("far", "there", true, old));
        Assert.Equal(time.Now, clock.Since("new", "there", true, time.Now));
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Report_that_changes_nothing_leaves_the_page_alone()
    {
        using var page = new Page();
        var changes = 0;
        page.State.Changed += (_, _) => changes++;

        page.State.Refresh();
        Assert.Equal(0, changes);

        page.Host.WaitingDispatches = 1;
        page.State.Refresh();
        Assert.Equal(1, changes);
        page.Host.Snapshot = page.Host.Snapshot with { Sessions = [] };
        page.State.Refresh();
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Moving_one_machine_leaves_every_other_one_where_it_was_on_the_canvas()
    {
        using var page = new Page();
        var mover = FakeFleetHost.Mini;

        var cards = page.State.Canvas.Cards.Where(c => c.Key != mover).ToDictionary();
        page.State.Place(mover, page.State.Canvas.Cards[mover] + new System.Numerics.Vector2(0, 300));
        Assert.All(cards, c => Assert.Equal(c.Value, page.State.Canvas.Cards[c.Key]));
    }

    [Fact]
    public void Look_and_name_change_only_the_chosen_machine()
    {
        using var page = new Page();
        page.State.SetLook(FakeFleetHost.Mini, static l => l.AssetId = "rack");
        page.State.SetLabel(FakeFleetHost.Mini, "  A name that is much too long for a card  ");
        Assert.Equal("rack", page.State.AssetOf(FakeFleetHost.Mini).Id);
        Assert.Equal(24, page.State.NameOf(FakeFleetHost.Mini).Length);
        Assert.Equal("tower", page.State.AssetOf(FakeFleetHost.Windows).Id);

        page.State.ResetLook(FakeFleetHost.Mini);
        page.State.SetLabel(FakeFleetHost.Mini, "Mac mini");
        Assert.Equal("mini", page.State.AssetOf(FakeFleetHost.Mini).Id);
        Assert.Null(page.State.Settings.Devices[FakeFleetHost.Mini].Label);
    }

    [Fact]
    public void Machine_that_disappears_takes_its_panel_along()
    {
        using var page = new Page();
        page.State.OpenDevice(FakeFleetHost.Mini);
        page.Host.Snapshot = page.Host.Snapshot with { Devices = [.. page.Host.Snapshot.Devices.Where(static d => d.Key != FakeFleetHost.Mini)], Tasks = [] };
        page.State.Refresh();
        page.Pump();
        Assert.Null(page.State.Panel);
        Assert.Null(page.TryCard(FakeFleetHost.Mini));
    }

    [Fact]
    public void Tasks_are_read_from_the_project_list()
    {
        var remote = new ProjectWorkspace { Id = "w1", Device = new WorkspaceDeviceBinding { HostId = "mini" }, SyncState = WorkspaceSyncState.Fetched };
        var project = new Project { Id = "p", Name = "Octopus" };
        project.Workspaces.Add(remote);
        project.Items.Add(new ProjectItem { Id = "there", Kind = ProjectItemKind.Agent, AgentId = "claude", WorkspaceId = "w1", Surface = AgentSurface.Gui });
        project.Items.Add(new ProjectItem { Id = "busy", Kind = ProjectItemKind.Agent, AgentId = "claude", Surface = AgentSurface.Gui });
        project.Items.Add(new ProjectItem { Id = "rest", Kind = ProjectItemKind.Agent, AgentId = "claude", Surface = AgentSurface.Gui });

        (IReadOnlyList<FleetTask> Tasks, IReadOnlyList<FleetSession> Sessions) Read(FleetWorktreeFacts? facts, bool isFetching = false) =>
            FleetTasks.Read([project], static id => id == "busy" ? ItemActivity.Working : ItemActivity.Idle, _ => facts, _ => isFetching, "me");

        var (tasks, sessions) = Read(null);
        Assert.Equal(["rest"], sessions.Select(static s => s.Id));
        Assert.Equal([("there", FleetTaskState.ToMerge), ("busy", FleetTaskState.Running)], tasks.Select(static t => (t.Id, t.State)));
        Assert.Equal(DeviceKeys.Local, tasks[0].HomeKey);
        Assert.Equal(DeviceKeys.Remote("mini"), tasks[0].DeviceKey);
        Assert.Empty(FleetTasks.Lines(tasks));

        var toFetch = Read(new FleetWorktreeFacts(HasNewWork: true)).Tasks;
        Assert.Equal(FleetTaskState.ToFetch, toFetch[0].State);
        Assert.Equal((DeviceKeys.Remote("mini"), DeviceKeys.Local, FleetTaskState.ToFetch), Assert.Single(FleetTasks.Lines(toFetch)));
        Assert.Equal(FleetTaskState.Fetching, Read(null, isFetching: true).Tasks[0].State);
    }

    [Fact]
    public void The_rail_button_opens_the_page_over_the_whole_window_and_a_project_closes_it()
    {
        var language = AppLangResources.CurrentLanguage;
        using var env = new IsolatedHostEnv();
        using var session = AwTestApp.Fresh();
        try
        {
            env.ConfigureHost(extraOverrides: services => services.Replace(ServiceDescriptor.Singleton(session.PlatformServices)));
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            // Only a runtime that has started listens to the sidebar.
            var started = runtime.InitializeAsync(TestContext.Current.CancellationToken);
            for (var i = 0; i < 500 && !started.IsCompleted; i++)
            {
                Thread.Sleep(10);
                session.PumpFrames(1);
            }

            Assert.True(started.IsCompletedSuccessfully);
            runtime.LayoutState.ApplyPreset(WorkbenchLayoutPresets.Classic);
            // The window buttons of macOS lie on top of the page: above the rail and a little further.
            var window = new Window(new WindowOptions { Size = new Size(1280, 800), Decorations = WindowDecorations.ExtendClientArea });
            using var chrome = new AwWindowChromeController(captionStyleOverride: WindowCaptionStyle.MacOS);
            chrome.Attach(window, WindowDecorations.ExtendClientArea);
            using var mounted = session.MountNode(new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService, ChromeController = chrome }, new Size(1280, 800));
            session.PumpFrames(4);
            var root = mounted.Root.RootElement;
            Assert.Null(FindAll(root, "data-slot", "fleet-workbench").FirstOrDefault());

            Click(mounted, FindAll(root, "data-slot", "rail-fleet-chip").Single());
            session.PumpFrames(30);

            Assert.True(runtime.IsFleetMode);
            var page = FindAll(root, "data-slot", "fleet-workbench").Single().GetBoundingClientRect();
            Assert.True(page.Width > 1150, $"The page is {page.Width} wide.");
            Assert.True(page.Right <= 1280 && page.Bottom <= 800);
            Assert.Equal(DeviceKeys.Local, FindAll(root, "data-slot", "fleet-card").Single().GetAttribute("data-device"));
            // Above the rail there is only room for the window buttons.
            var lead = FindAll(root, "data-slot", "octopus-sidebar-lead").Single();
            Assert.Empty(FindAll(lead, "data-action", "toggle-sidebar"));
            Assert.Empty(FindAll(lead, "data-slot", "panel-device-echo"));
            var title = All(FindAll(root, "data-slot", "fleet-topbar").Single()).Last(static e => e.TextContent == AppLangResources.Get(AppLangResourceKind.Fleet));
            Assert.InRange(title.GetBoundingClientRect().Left, chrome.LeftTrafficLightInset + 14, chrome.LeftTrafficLightInset + 60);
            if (Environment.GetEnvironmentVariable("OCTOPUS_FLEET_SHOT") is { Length: > 0 } path)
            {
                using var bitmap = root.CaptureSnapshot(1)!;
                File.WriteAllBytes($"{path}-{bitmap.Width}x{bitmap.Height}.rgba", bitmap.ToRgbaUnpremultiplied());
            }

            Click(mounted, FindAll(root, "data-action", "fleet-close").Single());
            session.PumpFrames(30);
            Assert.False(runtime.IsFleetMode);
            Assert.Empty(FindAll(root, "data-slot", "fleet-workbench"));

            runtime.OpenFleet();
            runtime.SidebarState.EnterBotMode();
            session.PumpFrames(4);
            Assert.False(runtime.SidebarState.IsFleetActive);
            Assert.Empty(FindAll(root, "data-slot", "fleet-workbench"));
            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AppLangResources.SetLanguage(language);
        }
    }

    [Fact]
    public async Task Session_that_cannot_be_handed_over_reports_why()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        _ = await host.AddGitProjectAsync("sample", ct);
        var projects = AwAppHost.Get<IProjectService>();
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(projects.Current!, item);

        var error = await host.Runtime.DispatchAsync(
            new FleetDispatch(DeviceKeys.Remote("ghost"), projects.Current!.Id, "claude", PermissionModes.Default, "Finish it", item.Id), ct);

        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Empty(projects.Current!.Workspaces);
    }

    [Fact]
    public void Project_on_a_card_takes_a_task_without_leaving_the_page()
    {
        using var page = new Page();
        page.Click(page.CardProject(DeviceKeys.Local, "p-server"));
        Assert.Equal((DeviceKeys.Local, "p-server"), page.State.Panel is FleetDispatchPanel p ? (p.DeviceKey, p.ProjectId) : default);
        // The machine is known, so the list of machines would only be in the way.
        Assert.Null(page.Find("fleet-target"));
        Assert.Contains("until you merge", TextOf(page.Need("fleet-dispatch-note")), StringComparison.Ordinal);

        page.Write("fleet-dispatch-text", "Fix the reconnect");
        page.PressButton("fleet-dispatch-send");
        Assert.Equal(new FleetDispatch(DeviceKeys.Local, "p-server", "claude", PermissionModes.Default, "Fix the reconnect", null), Assert.Single(page.Host.Dispatched));
        Assert.Null(page.State.Panel);
        Assert.Equal(["dispatch"], page.Host.Calls);

        page.Click(page.CardProject(DeviceKeys.Local, "p-server"));
        page.PressButton("fleet-work-in-folder");
        Assert.Contains("directly", TextOf(page.Need("fleet-dispatch-note")), StringComparison.Ordinal);
        page.Write("fleet-dispatch-text", "Look around");
        page.PressButton("fleet-dispatch-send");
        Assert.True(page.Host.Dispatched[^1].InPlace);
    }

    [Fact]
    public void Project_that_only_the_other_machine_has_stays_there_and_a_shared_one_is_sent_from_here()
    {
        using var page = new Page();
        page.Host.Snapshot = page.Host.Snapshot with
        {
            Devices = [.. page.Host.Snapshot.Devices.Select(static d => d.Key != FakeFleetHost.Mini ? d
                : d with { Projects = [.. d.Projects, new FleetProject("r-only", "Only there", "~/only", 0, 0, null)] })],
        };
        page.State.Refresh();
        page.Pump();

        page.Click(page.CardProject(FakeFleetHost.Mini, "r-octopus"));
        Assert.Equal("p-octopus", Assert.IsType<FleetDispatchPanel>(page.State.Panel).ProjectId);
        // Its folder there may be somebody's work in progress; the copy sent from here is always a worktree.
        Assert.Null(page.TryButton("fleet-work-in-folder"));

        page.Click(page.CardProject(FakeFleetHost.Mini, "r-only"));
        Assert.NotNull(page.TryButton("fleet-work-in-folder"));
        page.Write("fleet-dispatch-text", "Go");
        page.PressButton("fleet-dispatch-send");
        Assert.Equal((FakeFleetHost.Mini, "r-only"), (page.Host.Dispatched[0].DeviceKey, page.Host.Dispatched[0].ProjectId));

        // Another machine does not have it, so the task is about a project of this computer again.
        page.Click(page.CardProject(FakeFleetHost.Mini, "r-only"));
        page.PressButton("fleet-other-machine");
        page.Click(page.Need("fleet-target", "data-device", FakeFleetHost.Cloud));
        page.Write("fleet-dispatch-text", "Go");
        page.PressButton("fleet-dispatch-send");
        Assert.Equal((FakeFleetHost.Cloud, "p-octopus"), (page.Host.Dispatched[1].DeviceKey, page.Host.Dispatched[1].ProjectId));
    }

    [Fact]
    public void Agent_in_the_panel_of_a_machine_is_given_a_task_and_not_only_started()
    {
        using var page = new Page();
        page.State.OpenDevice(FakeFleetHost.Mini, FleetDeviceTab.Projects);
        page.Pump();
        _ = page.Mounted.Root.Input.Activate(FindAll(page.Need("fleet-project", "data-project", "r-octopus"), "data-agent", "claude").Single());
        page.Pump();
        Assert.Equal((FakeFleetHost.Mini, "p-octopus", "claude"), page.State.Panel is FleetDispatchPanel p ? (p.DeviceKey, p.ProjectId, p.AgentId) : default);
        Assert.Empty(page.Host.Calls);
    }

    [Fact]
    public void New_task_can_stay_on_this_computer_and_a_session_cannot()
    {
        using var page = new Page();
        Assert.True(page.State.Fits(null, isSession: false).Single(static f => f.Key == DeviceKeys.Local).CanTake);
        Assert.DoesNotContain(page.State.Fits(null, isSession: true), static f => f.Key == DeviceKeys.Local);

        page.State.BeginWorkDrag("s-1", default);
        page.State.MoveDrag(new System.Numerics.Vector2(0, (float)page.State.BoxOf(DeviceKeys.Local).Y + 10));
        page.State.Drop();
        Assert.Null(page.State.Panel);
        Assert.Null(page.State.Notice);
    }

    [Fact]
    public void Task_shows_its_last_answer_and_takes_the_next_message()
    {
        using var page = new Page();
        page.State.OpenTask("t-run");
        Assert.True(page.WaitFor(() => page.Find("fleet-output") is { } output && output.GetBoundingClientRect().Height > 20));

        page.Host.Error = "It is gone.";
        page.Write("fleet-follow-up", "Now the docs");
        page.PressButton("fleet-follow-up-send");
        Assert.Equal(["tell t-run Now the docs"], page.Host.Calls);
        // Nothing arrived, so nothing typed is lost.
        page.PressButton("fleet-follow-up-send");
        Assert.Equal(["tell t-run Now the docs", "tell t-run Now the docs"], page.Host.Calls);

        page.Host.Error = null;
        page.PressButton("fleet-follow-up-send");
        page.PressButton("fleet-follow-up-send");
        Assert.Equal(3, page.Host.Calls.Count);
        Assert.IsType<FleetTaskPanel>(page.State.Panel);
    }

    [Fact]
    public void Task_started_here_stays_on_its_machine_until_it_is_dismissed()
    {
        var project = new Project { Id = "p", Name = "Octopus" };
        project.Workspaces.Add(new ProjectWorkspace { Id = "w", Branch = "session/x" });
        project.Items.Add(new ProjectItem { Id = "branch", Kind = ProjectItemKind.Agent, WorkspaceId = "w", Surface = AgentSurface.Gui });
        project.Items.Add(new ProjectItem { Id = "folder", Kind = ProjectItemKind.Agent, Surface = AgentSurface.Gui });
        project.Items.Add(new ProjectItem { Id = "broken", Kind = ProjectItemKind.Agent, Surface = AgentSurface.Gui, LastOutcome = SessionOutcome.Error });
        project.Items.Add(new ProjectItem { Id = "own", Kind = ProjectItemKind.Agent, Surface = AgentSurface.Gui });

        Dictionary<string, FleetTaskState> Read(FleetWorktreeFacts? facts) => FleetTasks.Read(
            [project], static _ => ItemActivity.Idle, _ => facts, static _ => false, "me", isSent: static id => id != "own").Tasks.ToDictionary(static t => t.Id, static t => t.State);

        // Not asked yet is not the same as nothing there.
        Assert.Equal(FleetTaskState.ToMerge, Read(null)["branch"]);
        Assert.Equal(FleetTaskState.ToMerge, Read(new FleetWorktreeFacts(true))["branch"]);
        var tasks = Read(new FleetWorktreeFacts(false));
        Assert.Equal(FleetTaskState.Done, tasks["branch"]);
        Assert.Equal(FleetTaskState.Finished, tasks["folder"]);
        Assert.Equal(FleetTaskState.Failed, tasks["broken"]);
        Assert.False(tasks.ContainsKey("own"));
    }

    [Fact]
    public void Right_click_on_any_machine_opens_its_menu()
    {
        using var page = new Page();
        foreach (var device in page.State.Snapshot.Devices)
        {
            page.OpenMenu(device.Key);
            Assert.Null(page.State.Panel);
            page.Choose(page.Menu()[0]);
            Assert.Equal(new FleetDevicePanel(device.Key, FleetDeviceTab.Overview), page.State.Panel);
            page.State.ClosePanel();
            page.Pump();
        }
    }

    [Fact]
    public void Right_click_distinguishes_a_task_on_a_card_from_the_canvas_beside_it()
    {
        using var page = new Page();
        page.RightClick(Center(page.Card(FakeFleetHost.Mini).Children[1].Children[0]));
        Assert.Contains("Disconnect", page.Menu());
        page.Mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        Assert.True(page.WaitFor(() => page.Menu().Count == 0));

        page.RightClick(new Point(700, 830));
        Assert.Contains("Manage zones…", page.Menu());
        page.Mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        Assert.True(page.WaitFor(() => page.Menu().Count == 0));
    }

    [Fact]
    public void Menu_offers_what_the_kind_of_machine_can_do()
    {
        using var page = new Page();
        string[] Labels(string key) => [.. FleetDeviceMenu.Items(page.State, page.State.Device(key)!).Where(static i => !i.IsSeparator).Select(static i => i.Label)];

        Assert.Equal(["Details", "New task", "Open terminal", "Add an agent", "Rename…", "Change look…", "Device settings…"], Labels(DeviceKeys.Local));
        Assert.Equal(
            ["Details", "Send a task here", "Open terminal", "Add an agent", "Rename…", "Change look…", "Move to Lab", "Move to Production",
                "Stop agents from sending tasks here", "Disconnect", "Device settings…", "Remove device…"],
            Labels(FakeFleetHost.Mini));
        Assert.DoesNotContain("Remove device…", Labels(FakeFleetHost.Cloud));
        Assert.Contains("Reconnect", Labels(FakeFleetHost.Nas));
        Assert.DoesNotContain("Disconnect", Labels(FakeFleetHost.Nas));
        Assert.Equal(
            ["Details", "Install Octopus on this host", "Rename…", "Change look…", "Move to Lab", "Move to Production", "Manage SSH hosts…", "Remove device…"],
            Labels(FakeFleetHost.Server));

        page.State.SetZone(FakeFleetHost.Server, FleetZone.Production);
        Assert.Contains("Take out of Production", Labels(FakeFleetHost.Server));
        Assert.DoesNotContain("Move to Production", Labels(FakeFleetHost.Server));
    }

    [Fact]
    public void Menu_manages_the_machine_it_was_opened_on()
    {
        using var page = new Page();
        void Pick(string key, string label)
        {
            page.OpenMenu(key);
            page.Choose(label);
        }

        Pick(FakeFleetHost.Mini, "Disconnect");
        Pick(FakeFleetHost.Mini, "Stop agents from sending tasks here");
        Pick(FakeFleetHost.Windows, "Device settings…");
        Pick(FakeFleetHost.Server, "Remove device…");
        Assert.Equal(
            [$"disconnect {FakeFleetHost.Mini}", $"allowed {FakeFleetHost.Mini} False", $"settings {FakeFleetHost.Windows}", $"remove {FakeFleetHost.Server} prod-api"],
            page.Host.Calls);

        Pick(FakeFleetHost.Mini, "Move to Production");
        Assert.Equal(FleetZone.Production, page.State.ZoneOf(FakeFleetHost.Mini));

        Pick(FakeFleetHost.Mini, "Rename…");
        Assert.Equal("Mac mini", page.State.NameOf(FakeFleetHost.Mini));
        page.Host.NewName = "Builder";
        Pick(FakeFleetHost.Mini, "Rename…");
        Assert.Equal("Builder", page.State.NameOf(FakeFleetHost.Mini));
        page.Host.NewName = "";
        Pick(FakeFleetHost.Mini, "Rename…");
        Assert.Equal("Mac mini", page.State.NameOf(FakeFleetHost.Mini));

        Pick(FakeFleetHost.Nas, "Reconnect");
        Assert.Contains($"connect {FakeFleetHost.Nas}", page.Host.Calls);
        Assert.Equal("nas: could not connect", page.State.Notice);
        Assert.True(page.State.IsNoticeError);
    }

    [Fact]
    public void Zones_can_be_created_moved_resized_collapsed_configured_and_batch_operated()
    {
        using var page = new Page();

        // Create a custom Read-Only zone in clear canvas space and move Mini into it.
        var zone = page.State.CreateZone(FleetZonePreset.ReadOnly, "Inspect Cluster", x: 580, y: -180);
        page.State.SetDeviceZone(FakeFleetHost.Mini, zone.Id);
        page.Pump();
        Assert.Equal(zone.Id, page.State.ZoneIdOf(FakeFleetHost.Mini));
        Assert.True(page.State.PolicyOf(FakeFleetHost.Mini).IsReadOnly);

        // Dispatch to read-only zone forces Plan permission.
        page.State.OpenDispatch(FakeFleetHost.Mini);
        page.Pump();
        page.Click(page.Need("fleet-dispatch-text"));
        page.Mounted.Root.Input.DispatchTextInput("Check logs");
        page.Pump();
        page.Click(page.Need("fleet-dispatch", action: "fleet-dispatch-send"));
        Assert.Equal(PermissionModes.Plan, Assert.Single(page.Host.Dispatched).Permission);

        // Move and resize the zone (widening into 2 columns).
        page.State.MoveZone(zone.Id, 600, -140);
        page.State.ResizeZone(zone.Id, FleetLayout.WidthForColumns(2), 340);
        page.Pump();
        var layoutZone = page.State.Canvas.FindZone(zone.Id)!;
        Assert.Equal((600, -140), (layoutZone.Rect.X, layoutZone.Rect.Y));
        Assert.Equal(2, layoutZone.Columns);

        // Locked zone cannot be moved.
        page.State.ToggleZoneLocked(zone.Id);
        page.State.MoveZone(zone.Id, 100, 100);
        Assert.Equal(600, page.State.Canvas.FindZone(zone.Id)!.Rect.X);
        page.State.ToggleZoneLocked(zone.Id);

        // Collapsing hides member cards on the canvas while keeping the zone header visible.
        page.State.ToggleZoneCollapsed(zone.Id);
        page.Pump();
        Assert.True(page.State.IsInCollapsedZone(FakeFleetHost.Mini));
        Assert.Null(page.Every("fleet-card").FirstOrDefault(e => e.GetAttribute("data-device") == FakeFleetHost.Mini));
        Assert.NotNull(page.Need("fleet-zone", "data-zone", zone.Id));
        page.State.ToggleZoneCollapsed(zone.Id);
        page.Pump();
        Assert.NotNull(page.Every("fleet-card").FirstOrDefault(e => e.GetAttribute("data-device") == FakeFleetHost.Mini));

        // Fit camera so the zone header is on screen, then open zone list & zone inspector panel via UI clicks.
        page.Click(page.Need("fleet-zoom", action: "fleet-zoom-fit"));
        page.Click(page.Need("fleet-toolbar", action: "fleet-zones"));
        Assert.IsType<FleetZoneListPanel>(page.State.Panel);
        Assert.NotNull(page.Find("fleet-zone-list"));

        var zoneHead = page.Need("fleet-zone", "data-zone", zone.Id).GetBoundingClientRect();
        page.ClickAt(new Point(zoneHead.Left + 40, zoneHead.Top + (zoneHead.Height / 2)));
        Assert.Equal(zone.Id, Assert.IsType<FleetZonePanel>(page.State.Panel).ZoneId);
        Assert.NotNull(page.Find("fleet-zone-panel"));

        // Right-clicking a zone header opens the zone context menu.
        page.RightClick(new Point(zoneHead.Left + 40, zoneHead.Top + (zoneHead.Height / 2)));
        Assert.Contains("Edit zone…", page.Menu());
        page.Mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        Assert.True(page.WaitFor(() => page.Menu().Count == 0));

        // Batch actions: reconnect offline, toggle allow agents, batch dispatch, broadcast SSH command.
        page.State.SetDeviceZone(FakeFleetHost.Nas, zone.Id);
        page.State.SetDeviceZone(FakeFleetHost.Server, zone.Id);
        var reconnectTask = page.State.ReconnectZoneAsync(zone.Id);
        Assert.True(page.WaitFor(() => reconnectTask.IsCompletedSuccessfully));
        Assert.Contains($"connect {FakeFleetHost.Nas}", page.Host.Calls);

        page.State.SetZoneDevicesAllowed(zone.Id, false);
        Assert.Contains($"allowed {FakeFleetHost.Mini} False", page.Host.Calls);

        var dispatchedBefore = page.Host.Dispatched.Count;
        var dispatchTask = page.State.DispatchToZoneAsync(zone.Id, "p-octopus", null, PermissionModes.Default, "Audit", inPlace: false);
        Assert.True(page.WaitFor(() => dispatchTask.IsCompletedSuccessfully));
        Assert.Equal(dispatchedBefore + 1, page.Host.Dispatched.Count);

        var sshTask = page.State.BroadcastCommandToZoneAsync(zone.Id, "uptime");
        page.Host.Command.SetResult(new FleetCommandResult(0, "up 5 days", null));
        Assert.True(page.WaitFor(() => sshTask.IsCompletedSuccessfully));
        Assert.Equal("up 5 days", page.State.CommandOn(FakeFleetHost.Server)?.Result?.Output);

        // Paused zone blocks dispatch.
        page.State.UpdateZone(zone.Id, z => z.DispatchPaused = true);
        var dispatchedBeforePause = page.Host.Dispatched.Count;
        var blockedTask = page.State.DispatchToZoneAsync(zone.Id, "p-octopus", null, PermissionModes.Default, "Blocked", inPlace: false);
        Assert.True(page.WaitFor(() => blockedTask.IsCompletedSuccessfully));
        Assert.Equal(dispatchedBeforePause, page.Host.Dispatched.Count);

        // Deleting a zone releases members without losing them; restoring defaults brings built-ins back.
        page.State.DeleteZone(zone.Id);
        Assert.Null(page.State.ZoneIdOf(FakeFleetHost.Mini));
        Assert.Null(page.State.FindZone(zone.Id));

        page.State.DeleteZone(FleetDeviceState.LabZone);
        Assert.Null(page.State.FindZone(FleetDeviceState.LabZone));
        page.State.ResetDefaultZones();
        Assert.NotNull(page.State.FindZone(FleetDeviceState.LabZone));
        Assert.NotNull(page.State.FindZone(FleetDeviceState.ProductionZone));
    }

    [Fact]
    public async Task Removing_an_ssh_host_is_asked_for_and_deletes_only_its_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var catalog = AwAppHost.Get<ISshHostCatalog>();
        catalog.Add(new SshHostDraft("prod-api", "10.0.0.8"));
        catalog.Add(new SshHostDraft("staging", "10.0.0.9"));
        var device = new FleetDevice(DeviceKeys.Ssh("prod-api"), "prod-api", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady, "SSH", null, null, false, [], []);
        var dialogs = host.Runtime.Dialogs;
        Assert.True(host.Runtime.CanRemoveDevice(device));
        Assert.False(host.Runtime.CanRemoveDevice(device with { Key = DeviceKeys.Local, Kind = AwDeviceKind.Local }));

        var cancelled = host.Runtime.RemoveDeviceAsync(device, "API");
        Assert.Equal(AwDialogKind.Confirm, dialogs.ActiveKind);
        dialogs.Cancel();
        Assert.Null(await cancelled);
        Assert.Equal(2, catalog.Current.Hosts.Count);

        AwAppHost.Get<IProjectService>().SetActiveDevice(device.Key);
        var removed = host.Runtime.RemoveDeviceAsync(device, "API");
        dialogs.Complete(true);
        Assert.Null(await removed);
        Assert.Equal("staging", Assert.Single(catalog.Current.Hosts).Alias);
        Assert.False(host.Runtime.CanRemoveDevice(device));
        Assert.Equal(DeviceKeys.Local, AwAppHost.Get<IProjectService>().ActiveDeviceKey);
    }

    [Fact]
    public void Settings_page_starts_with_the_machine_it_was_opened_for()
    {
        using var session = AwTestApp.Fresh();
        var machine = new AwSettingsDeviceOption(AwSettingsDeviceOption.RemoteKey("mini"), "Mac mini", "LAN", "Desktop", IsLocal: false, IsCloud: false, IsOnline: true);
        var here = new AwSettingsDeviceOption(AwSettingsDeviceOption.LocalKey, "MacBook Air", "", "Local", IsLocal: true, IsCloud: false, IsOnline: true);
        using var mounted = session.MountNode(new AwSettingsView { Settings = session.Settings, Devices = [here, machine], InitialHostId = "mini" }, new Size(1200, 800));
        session.PumpFrames(4);
        Assert.NotEmpty(FindAll(mounted.Root.RootElement, "data-slot", "settings-remote-context-bar"));
    }

    [Fact]
    public async Task Settings_open_for_the_chosen_machine_and_the_next_time_for_this_computer()
    {
        using var host = await LiveRuntimeTestHost.StartAsync(TestContext.Current.CancellationToken);
        var fleet = new FakeFleetHost().Snapshot.Devices;

        host.Runtime.OpenDeviceSettings(fleet.Single(static d => d.Key == FakeFleetHost.Mini));
        Assert.True(host.Runtime.IsSettingsOpen);
        Assert.Equal(("general", "mini"), (host.Runtime.SettingsSection, host.Runtime.SettingsHostId));

        host.Runtime.OpenDeviceSettings(fleet.Single(static d => d.IsSsh));
        Assert.Equal(("ssh", null), (host.Runtime.SettingsSection, host.Runtime.SettingsHostId));

        host.Runtime.OpenDeviceSettings(fleet.Single(static d => d.Key == FakeFleetHost.Mini));
        host.Runtime.OpenSettings();
        Assert.Null(host.Runtime.SettingsHostId);
    }

    private static Point Center(Element element)
    {
        var box = element.GetBoundingClientRect();
        Assert.True(box.Width > 0 && box.Height > 0);
        return new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
    }

    /// <summary>The top of a card. Its middle may be a task, which opens something else.</summary>
    private static Point Head(Element card)
    {
        var box = card.GetBoundingClientRect();
        return new Point(box.Left + (box.Width / 2), box.Top + 14);
    }

    private static IEnumerable<Element> FindAll(Element root, string attribute, string value) =>
        (root.GetAttribute(attribute) == value ? new[] { root } : []).Concat(root.Children.SelectMany(c => FindAll(c, attribute, value)));

    private static IEnumerable<Element> All(Element root) => root.Children.SelectMany(All).Prepend(root);

    private static Element ButtonWith(Element root, string text) => All(root).Last(e => TextOf(e).Trim() == text);

    private static string TextOf(Element root)
    {
        var text = new StringBuilder();
        foreach (var element in All(root)) _ = text.Append(element.TextContent).Append(' ');
        return text.ToString();
    }

    private static void Click(AwMountedNodeHandle mounted, Element element) => Send(mounted, Center(element), Center(element));

    private static void Send(AwMountedNodeHandle mounted, Point from, Point to)
    {
        void Pointer(RawPointerEventType type, Point at, PointerButtons held, int ms)
        {
            var e = new RawPointerEvent(type, PointerType.Mouse, 1, at, PointerButtons.Left, held, KeyModifiers.None, TimeSpan.FromMilliseconds(ms));
            mounted.Window.SendPointer(in e);
        }

        Pointer(RawPointerEventType.Down, from, PointerButtons.Left, 10);
        if (from != to)
        {
            for (var i = 1; i <= 4; i++)
            {
                Pointer(RawPointerEventType.Move, new Point(from.X + ((to.X - from.X) * i / 4), from.Y + ((to.Y - from.Y) * i / 4)), PointerButtons.Left, 10 + (i * 10));
                mounted.Session.PumpFrames(1);
            }
        }

        Pointer(RawPointerEventType.Up, to, PointerButtons.None, 80);
        mounted.Session.PumpFrames(4);
    }

    private sealed class Page : IDisposable
    {
        private readonly AwTestSession _session = AwTestApp.Fresh();

        public Page(Size? size = null, ArcMotionLevel motion = ArcMotionLevel.Off, bool hive = false)
        {
            AppLangResources.SetLanguage("en-US");
            if (!hive) _session.Settings.Update(s => s.Fleet.ShowCards = true);
            // Most tests look at where things end up, not at how they get there.
            Move(motion);
            State = new FleetWorkbenchState(Host, _session.Settings, new FleetAssetCatalog(_session.Paths.DataDirectory), new AwHostDispatcherAdapter(_session.PlatformServices.Dispatcher));
            Mounted = _session.MountNode(new AwFleetWorkbenchView { State = State }, size ?? new Size(1440, 860));
            // The app applies its own theme when it starts.
            Move(motion);
            Pump();
        }

        public FakeFleetHost Host { get; } = new();

        public FleetWorkbenchState State { get; }

        public AwMountedNodeHandle Mounted { get; }

        private Element Root => Mounted.Root.RootElement;

        public void Pump() => _session.PumpFrames(6);

        /// <summary>Lets real time pass; the clock of the animations is the real one.</summary>
        public void Run(int milliseconds, Action? each = null)
        {
            // An animation moves on by 50 ms at most with every frame, so a busy computer needs this many to finish it.
            var frames = (milliseconds / 50) + 1;
            for (var until = Environment.TickCount64 + milliseconds; frames > 0 || Environment.TickCount64 < until; frames--)
            {
                Thread.Sleep(15);
                _session.PumpFrames(1);
                each?.Invoke();
            }
        }

        public IReadOnlyList<Element> Every(string slot) => [.. FindAll(Root, "data-slot", slot)];

        public Element CardProject(string device, string project) => FindAll(Card(device), "data-project", project).Single();

        public Element? TryButton(string action) => FindAll(Need("fleet-panel"), "data-action", action).FirstOrDefault();

        public void Write(string slot, string text)
        {
            _ = Need(slot).Focus();
            Mounted.Root.Input.DispatchTextInput(text);
            Pump();
        }

        private static void Move(ArcMotionLevel level) => ArcThemeManager.Apply(b => b.Motion(level));

        public Element? Find(string slot) => FindAll(Root, "data-slot", slot).FirstOrDefault();

        public Element Need(string slot, string? attribute = null, string? value = null, string? action = null)
        {
            var found = FindAll(Root, "data-slot", slot).First(e => attribute is null || e.GetAttribute(attribute) == value);
            return action is null ? found : FindAll(found, "data-action", action).First();
        }

        public Element? TryCard(string key) => FindAll(Root, "data-slot", "fleet-card").FirstOrDefault(e => e.GetAttribute("data-device") == key);

        public Element Card(string key) => TryCard(key)!;

        public bool WaitFor(Func<bool> condition, int attempts = 200)
        {
            for (var i = 0; i < attempts; i++)
            {
                if (condition()) return true;
                Thread.Sleep(20);
                Pump();
            }

            return false;
        }

        public byte[] Shot(string slot)
        {
            using var bitmap = Need(slot).CaptureSnapshot(1)!;
            return bitmap.ToRgbaUnpremultiplied();
        }

        /// <summary>A point on the canvas in window coordinates, relative to a known card.</summary>
        public Point Screen(double x, double y)
        {
            var card = Card(DeviceKeys.Local).GetBoundingClientRect();
            var box = State.BoxOf(DeviceKeys.Local);
            var zoom = card.Width / box.Width;
            return new Point((float)(card.Left + ((x - box.X) * zoom)), (float)(card.Top + ((y - box.Y) * zoom)));
        }

        public void Click(Element element) => FleetWorkbenchTests.Click(Mounted, element);

        /// <summary>Presses a button that may lie further down in a panel, as the keyboard does.</summary>
        public void PressButton(string action)
        {
            _ = Mounted.Root.Input.Activate(Need("fleet-panel", action: action));
            Pump();
        }

        public void ClickAt(Point point) => Send(Mounted, point, point);

        public void RightClick(Point at)
        {
            foreach (var (type, held) in new[] { (RawPointerEventType.Down, PointerButtons.Right), (RawPointerEventType.Up, PointerButtons.None) })
            {
                var e = new RawPointerEvent(type, PointerType.Mouse, 1, at, PointerButtons.Right, held, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
                Mounted.Window.SendPointer(in e);
            }

            Pump();
        }

        public void OpenMenu(string key) => RightClick(Head(Card(key)));

        // Arc can retain the closed popup's cached children after it stops accepting input.
        private IEnumerable<Element> MenuItems => FindAll(Root, "data-slot", "arc-menu-content")
            .Where(static popup => popup.GetAttribute("data-state") == "open" && popup.GetAttribute("aria-hidden") != "true")
            .SelectMany(static popup => FindAll(popup, "role", "menuitem"));

        public IReadOnlyList<string> Menu() => [.. MenuItems.Select(static e => e.TextContent?.Trim() ?? "")];

        public void Choose(string label)
        {
            FleetWorkbenchTests.Click(Mounted, MenuItems.Single(e => e.TextContent?.Trim() == label));
            // Wait for the menu to stop accepting input before the next gesture.
            Assert.True(WaitFor(() => Menu().Count == 0));
        }

        public void Drag(Point from, Point to) => Send(Mounted, from, to);

        public void Wheel(Point at, float dx, float dy, KeyModifiers modifiers)
        {
            var e = new RawPointerEvent(
                RawPointerEventType.Wheel, PointerType.Mouse, 1, at, PointerButtons.None, PointerButtons.None, modifiers, TimeSpan.FromMilliseconds(500), 0, dx, dy, true);
            Mounted.Window.SendPointer(in e);
            Pump();
        }

        public void Press(PhysicalKey key)
        {
            _ = Need("fleet-view").Focus();
            Mounted.Window.TypeKey(key, KeyModifiers.None);
            Pump();
        }

        public void Dispose()
        {
            Mounted.Dispose();
            State.Dispose();
            _session.Dispose();
            Move(ArcMotionLevel.Full);
            AppLangResources.SetLanguage("zh-CN");
        }
    }
}
