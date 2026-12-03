using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Sidebar session ordering tests: manual drag/reorder (with nested child agents moving as one group),
/// pin / move-to-top / move-to-bottom / reset-to-auto context actions, auto-sort coexistence,
/// DropMark visual feedback, per-project persistence, and remote sync compatibility.
/// </summary>
public class ItemOrderTests
{
    [AvaloniaFact, FreshApp]
    public void Terminals_and_agents_share_one_list_that_keeps_the_dragged_order()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-order-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            ProjectItem Add(ProjectItemKind kind, string title)
            {
                var item = new ProjectItem
                {
                    Kind = kind,
                    Title = title,
                    AgentId = kind == ProjectItemKind.Agent ? "claude" : null,
                    FilePath = kind == ProjectItemKind.File ? Path.Combine(dir, title) : null,
                };
                projects.AddItem(project, item);
                return item;
            }
            var zsh = Add(ProjectItemKind.Terminal, "zsh");
            var claude = Add(ProjectItemKind.Agent, "Claude");
            var file = Add(ProjectItemKind.File, "a.txt");
            var bash = Add(ProjectItemKind.Terminal, "bash");
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            Assert.Equal(["zsh", "Claude", "bash"], panel.Items.Select(r => r.Title).ToArray());

            // Drag "bash" to the top: the list moves the row itself and reports it.
            var list = window.GetVisualDescendants().OfType<ReorderableList>().Single();
            list.MoveItem(2, 0);
            Frames.Pump();
            Assert.Equal(["bash", "zsh", "Claude"], panel.Items.Select(r => r.Title).ToArray());
            Assert.Equal([bash.Id, zsh.Id, claude.Id, file.Id], project.Items.Select(i => i.Id).ToArray());

            // And down again, one place.
            list.MoveItem(0, 1);
            Frames.Pump();
            Assert.Equal([zsh.Id, bash.Id, claude.Id, file.Id], project.Items.Select(i => i.Id).ToArray());

            // The saved order is what a rebuild shows.
            projects.RenameItem(claude.Id, "Reviewer");
            Frames.Pump();
            Assert.Equal(["zsh", "bash", "Reviewer"], panel.Items.Select(r => r.Title).ToArray());
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Moving_main_session_moves_child_agents_together_and_preserves_expand_state_and_selection()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-order-group-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var t0 = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero);

            ProjectItem AddAgent(string title, int secondsOffset, string? parentId = null)
            {
                var item = new ProjectItem
                {
                    Kind = ProjectItemKind.Agent,
                    AgentId = "claude",
                    Title = title,
                    ParentItemId = parentId,
                    CreatedAt = t0.AddSeconds(secondsOffset),
                };
                projects.AddItem(project, item);
                return item;
            }

            var leadA = AddAgent("Lead A", 1);
            var childA1 = AddAgent("Child A1", 2, leadA.Id);
            var childA2 = AddAgent("Child A2", 3, leadA.Id);
            var termB = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Terminal B", CreatedAt = t0.AddSeconds(4) };
            projects.AddItem(project, termB);
            var leadC = AddAgent("Lead C", 5);
            var childC1 = AddAgent("Child C1", 6, leadC.Id);
            projects.ActivateItem(childA1.Id);
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            Assert.Equal(["Lead A", "Terminal B", "Lead C"], panel.Items.Select(r => r.Title).ToArray());

            // Collapse Lead A's children while keeping Lead C expanded.
            var leadARow = panel.Items.Single(r => r.Id == leadA.Id);
            Assert.True(leadARow.IsTopLevel);
            Assert.True(leadARow.CanReorder);
            Assert.True(leadARow.IsChildrenExpanded);
            Assert.All(leadARow.SpawnedChildren, c =>
            {
                Assert.False(c.IsTopLevel);
                Assert.False(c.CanReorder);
            });
            leadARow.ToggleChildrenExpandedCommand.Execute(null);
            Frames.Pump();
            Assert.False(leadARow.IsChildrenExpanded);

            // Drag Lead A (with its children) after Lead C.
            panel.MoveItemRelative(leadA.Id, leadC.Id, after: true);
            Frames.Pump();

            Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
            Assert.Equal(["Terminal B", "Lead C", "Lead A"], panel.Items.Select(r => r.Title).ToArray());

            // Underlying project.Items keeps each parent contiguous with its children.
            Assert.Equal(
                [termB.Id, leadC.Id, childC1.Id, leadA.Id, childA1.Id, childA2.Id],
                project.Items.Select(i => i.Id).ToArray());

            // Expand/collapse states and active child selection are preserved.
            var movedLeadA = panel.Items.Single(r => r.Id == leadA.Id);
            var keptLeadC = panel.Items.Single(r => r.Id == leadC.Id);
            Assert.False(movedLeadA.IsChildrenExpanded);
            Assert.True(keptLeadC.IsChildrenExpanded);
            Assert.Equal([childA1.Id, childA2.Id], movedLeadA.SpawnedChildren.Select(c => c.Id).ToArray());
            Assert.True(movedLeadA.SpawnedChildren.Single(c => c.Id == childA1.Id).IsActive);
            Assert.Equal(childA1.Id, project.ActiveItemId);

            // Verify visual drag handles & DropMark lines: top-level rows show DropMark and drag handle, child rows do not.
            var rowViews = window.GetVisualDescendants().OfType<ItemRowView>().ToList();
            var topView = rowViews.First(v => v.DataContext is ItemRowViewModel vm && vm.Id == leadC.Id);
            var childView = rowViews.First(v => v.DataContext is ItemRowViewModel vm && vm.Id == childC1.Id);
            Assert.True(topView.FindControl<Border>("DragHandle")!.IsVisible);
            Assert.False(childView.FindControl<Border>("DragHandle")!.IsVisible);

            topView.ShowDropMark(DropMark.Before);
            Assert.True(topView.FindControl<Border>("BeforeLine")!.IsVisible);
            Assert.False(topView.FindControl<Border>("AfterLine")!.IsVisible);
            topView.ShowDropMark(DropMark.After);
            Assert.False(topView.FindControl<Border>("BeforeLine")!.IsVisible);
            Assert.True(topView.FindControl<Border>("AfterLine")!.IsVisible);
            topView.ShowDropMark(DropMark.None);
            Assert.False(topView.FindControl<Border>("BeforeLine")!.IsVisible);
            Assert.False(topView.FindControl<Border>("AfterLine")!.IsVisible);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Context_menu_pin_move_edges_and_reset_auto_order_work_and_omit_child_rows()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-order-menu-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var t0 = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

        var a = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Alpha", CreatedAt = t0.AddSeconds(1) };
        var aChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Alpha Child", ParentItemId = a.Id, CreatedAt = t0.AddSeconds(2) };
        var b = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Beta", CreatedAt = t0.AddSeconds(3) };
        var c = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Gamma", CreatedAt = t0.AddSeconds(4) };
        projects.AddItem(project, a);
        projects.AddItem(project, aChild);
        projects.AddItem(project, b);
        projects.AddItem(project, c);

        var panel = AppHost.Get<ProjectPanelViewModel>();
        Dispatcher.UIThread.RunJobs();
        ItemRowViewModel Top(string id) => panel.Items.Single(r => r.Id == id);

        // Child row context menu has no top-level reorder actions.
        var childMenuHeaders = ItemRowView.MenuOf(Top(a.Id).SpawnedChildren.Single()).Select(e => e.Header).ToList();
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.PinItem), childMenuHeaders);
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), childMenuHeaders);
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), childMenuHeaders);

        // Top-level row context menu exposes Pin, Move to top, Move to bottom, and Reset to auto sort.
        var gammaMenu = ItemRowView.MenuOf(Top(c.Id)).Select(e => e.Header).ToList();
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.PinItem), gammaMenu);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), gammaMenu);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MoveItemToBottom), gammaMenu);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), gammaMenu);
        Assert.False(Top(c.Id).ResetAutoOrderCommand.CanExecute(null));

        // Move Gamma to top via context menu command -> switches to Manual mode.
        Assert.True(Top(c.Id).MoveToTopCommand.CanExecute(null));
        Top(c.Id).MoveToTopCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([c.Id, a.Id, b.Id], panel.Items.Select(r => r.Id).ToArray());
        Assert.True(panel.IsManualOrder);
        Assert.True(Top(c.Id).ResetAutoOrderCommand.CanExecute(null));

        // Move Gamma to bottom -> [Alpha, Beta, Gamma].
        Top(c.Id).MoveToBottomCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([a.Id, b.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());

        // Pin Beta -> Beta moves to very top and menu switches to Unpin.
        Top(b.Id).TogglePinCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([b.Id, a.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());
        Assert.True(Top(b.Id).IsPinned);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.UnpinItem), ItemRowView.MenuOf(Top(b.Id)).Select(e => e.Header));

        // Move Gamma to top -> goes to top of unpinned section (right below pinned Beta).
        Top(c.Id).MoveToTopCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([b.Id, c.Id, a.Id], panel.Items.Select(r => r.Id).ToArray());

        // Reset to auto sort -> switches back to Auto, keeps Beta pinned, restores Alpha before Gamma.
        Top(c.Id).ResetAutoOrderCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(panel.IsManualOrder);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        Assert.Equal([b.Id, a.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());

        // Unpin Beta -> returns to its natural Auto spot between Alpha and Gamma.
        Top(b.Id).TogglePinCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([a.Id, b.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task Auto_sort_follows_recent_activity_until_manual_reorder_and_resets_cleanly()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();

        var project = service.AddProject("/tmp/octopus-auto-manual");
        var t0 = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);

        var a = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "A", CreatedAt = t0.AddMinutes(1) };
        var aChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "A-child", ParentItemId = a.Id, CreatedAt = t0.AddMinutes(2) };
        var b = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "B", CreatedAt = t0.AddMinutes(3) };
        var c = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "C", CreatedAt = t0.AddMinutes(4) };
        service.AddItem(project, a);
        service.AddItem(project, aChild);
        service.AddItem(project, b);
        service.AddItem(project, c);

        // Auto mode with no activity yet keeps creation order.
        Assert.Equal([a.Id, b.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Live activity on C bubbles C to the top in Auto mode.
        service.TouchItemActivity(c.Id, t0.AddMinutes(10));
        Assert.Equal([c.Id, a.Id, b.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Live activity on A's child bubbles parent A (with its child) above C in Auto mode.
        service.TouchItemActivity(aChild.Id, t0.AddMinutes(12));
        Assert.Equal([a.Id, c.Id, b.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());
        Assert.Equal([a.Id, aChild.Id, c.Id, b.Id], project.Items.Select(i => i.Id).ToArray());

        // User manually moves B to top -> switches to Manual mode.
        service.MoveItemToEdge(b.Id, toTop: true);
        Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
        Assert.Equal([b.Id, a.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Activity on C in Manual mode does NOT jump C above B.
        service.TouchItemActivity(c.Id, t0.AddMinutes(20));
        Assert.Equal([b.Id, a.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // New top-level session added in Manual mode goes to the top of unpinned items while preserving manual order.
        var d = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "D", CreatedAt = t0.AddMinutes(21) };
        service.AddItem(project, d);
        Assert.Equal(d.Id, project.Items[^1].Id);
        Assert.Equal([d.Id, b.Id, a.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Reset back to Auto -> C (most recent activity at t0+20) comes first, then A (t0+12), then B and D by creation order.
        service.ResetItemOrder(project.Id);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        Assert.Empty(project.ManualItemOrder);
        Assert.Equal([c.Id, a.Id, b.Id, d.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());
    }

    [Fact]
    public async Task Manual_order_and_pins_persist_per_project_across_restart()
    {
        var store = new InMemoryProjectStore();
        var settings = new InMemorySettingsStore();
        var service1 = new ProjectService(store, new PathComparer(ignoreCase: false), settings);
        await service1.LoadAsync();

        var p1 = service1.AddProject("/tmp/octopus-persist-1");
        var p2 = service1.AddProject("/tmp/octopus-persist-2");

        var lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead" };
        var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Sub", ParentItemId = lead.Id };
        var second = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Second" };
        var third = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Third" };
        var transientTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
        service1.AddItem(p1, lead);
        service1.AddItem(p1, child);
        service1.AddItem(p1, second);
        service1.AddItem(p1, third);
        service1.AddItem(p1, transientTerm);

        var p2Agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "P2 Agent" };
        service1.AddItem(p2, p2Agent);

        // Pin Third and manually reorder Lead after Second in p1; leave p2 in Auto mode.
        service1.SetItemPinned(third.Id, true);
        service1.MoveItem(lead.Id, second.Id, after: true);
        await service1.FlushAsync();

        // Reload in a brand-new ProjectService instance (simulating app restart).
        var service2 = new ProjectService(store, new PathComparer(ignoreCase: false), settings);
        await service2.LoadAsync();

        var restored1 = service2.Projects.Single(p => p.Id == p1.Id);
        var restored2 = service2.Projects.Single(p => p.Id == p2.Id);

        Assert.Equal(ProjectItemSortMode.Manual, restored1.ItemSortMode);
        Assert.Equal([third.Id], restored1.PinnedItemIds);
        Assert.Equal([third.Id, second.Id, lead.Id], ProjectItemOrder.OrderTopLevelSessions(restored1).Select(i => i.Id).ToArray());
        Assert.Equal([third.Id, second.Id, lead.Id, child.Id], restored1.Items.Select(i => i.Id).ToArray());

        Assert.Equal(ProjectItemSortMode.Auto, restored2.ItemSortMode);
        Assert.Empty(restored2.PinnedItemIds);
        Assert.Empty(restored2.ManualItemOrder);
    }

    [Fact]
    public async Task Workspace_groups_reorder_within_scope_and_block_cross_workspace_moves()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();

        var project = service.AddProject("/tmp/octopus-ws-order");
        var ws = service.AddWorkspace(project, new ProjectWorkspace
        {
            Id = "ws-feat",
            Name = "feat/sort",
            Branch = "feat/sort",
            Path = "/tmp/octopus-ws-order-wt",
        });

        var def1 = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Def 1" };
        var def2 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Def 2" };
        var wt1 = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "WT 1", WorkspaceId = ws.Id };
        var wt2 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "WT 2", WorkspaceId = ws.Id };
        service.AddItem(project, def1);
        service.AddItem(project, def2);
        service.AddItem(project, wt1);
        service.AddItem(project, wt2);

        // Cross-workspace move is ignored.
        service.MoveItem(wt2.Id, def1.Id, after: false);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);

        // Reordering within the worktree group succeeds without disturbing default group order.
        service.MoveItem(wt2.Id, wt1.Id, after: false);
        Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
        var ordered = ProjectItemOrder.OrderTopLevelSessions(project);
        Assert.Equal([def1.Id, def2.Id], ordered.Where(i => i.WorkspaceId is null).Select(i => i.Id).ToArray());
        Assert.Equal([wt2.Id, wt1.Id], ordered.Where(i => i.WorkspaceId == ws.Id).Select(i => i.Id).ToArray());
    }

    [Fact]
    public async Task Remote_host_sync_preserves_sort_mode_pins_and_host_item_order()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();

        var result = service.SyncRemoteHost(
            "host-1",
            [
                new RemoteProjectSnapshot(
                    RemoteId: "rp-1",
                    Path: "/srv/demo",
                    Name: "Demo",
                    Color: null,
                    Icon: null,
                    RemoteImage: null,
                    CachedImage: null,
                    RemoteGroupId: null,
                    Workspaces: null,
                    ItemSortMode: ProjectItemSortMode.Manual,
                    PinnedItemIds: ["item-b"],
                    ManualItemOrder: ["item-b", "item-a"]),
            ]);

        var mirrored = result.ProjectsByRemoteId["rp-1"];
        Assert.Equal(ProjectItemSortMode.Manual, mirrored.ItemSortMode);
        Assert.Equal(["item-b"], mirrored.PinnedItemIds);
        Assert.Equal(["item-b", "item-a"], mirrored.ManualItemOrder);

        var itemA = new ProjectItem { Id = "item-a", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "A" };
        var itemB = new ProjectItem { Id = "item-b", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "B" };
        service.AddItem(mirrored, itemA, activate: false);
        service.AddItem(mirrored, itemB, activate: false);
        service.ReconcileRemoteItemOrder(mirrored, ["item-b", "item-a"]);

        Assert.Equal(["item-b", "item-a"], mirrored.Items.Select(i => i.Id).ToArray());
    }
}
