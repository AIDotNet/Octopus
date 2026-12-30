using AwA.Arc;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for GitHub Issue #511: tall context and dropdown menus must stay clamped
/// inside viewport bounds and scroll vertically instead of clipping off the top/bottom edges.
/// </summary>
public sealed class ContextMenuViewportTests
{
    [Fact]
    public void ClampAxis_clamps_overflowing_coordinates_and_preserves_in_bounds_coordinates()
    {
        // Fits comfortably inside [8, 720 - 8 - 160 = 552] -> untouched.
        Assert.Equal(220f, AwMenuViewportClamper.ClampAxis(220f, 160f, 720f, 8f));

        // Overflows top edge -> clamped to padding.
        Assert.Equal(8f, AwMenuViewportClamper.ClampAxis(-300f, 640f, 720f, 8f));

        // Overflows bottom edge -> clamped so bottom sits at viewport - padding.
        Assert.Equal(72f, AwMenuViewportClamper.ClampAxis(380f, 640f, 720f, 8f));

        // Extent matches or exceeds padded viewport -> pinned to top padding.
        Assert.Equal(8f, AwMenuViewportClamper.ClampAxis(250f, 704f, 720f, 8f));
        Assert.Equal(8f, AwMenuViewportClamper.ClampAxis(-40f, 760f, 720f, 8f));
    }

    [Fact]
    public void TryParseLastPxDeclaration_reads_last_override_from_composed_inline_style()
    {
        var style = "position: fixed; left: 0; top: 0; min-width: max-content; left: 124.5px; top: -286px;";

        Assert.True(AwMenuViewportClamper.TryParseLastPxDeclaration(style, "left", out var left));
        Assert.Equal(124.5f, left);

        Assert.True(AwMenuViewportClamper.TryParseLastPxDeclaration(style, "top", out var top));
        Assert.Equal(-286f, top);

        Assert.False(AwMenuViewportClamper.TryParseLastPxDeclaration(style, "right", out _));
    }

    [Fact]
    public void Tall_context_menu_in_short_viewport_clamps_within_bounds_and_scrolls_to_bottom_item()
    {
        using var session = AwTestApp.Fresh();
        var viewport = new Size(900f, 420f);
        string? clickedId = null;

        var items = new List<ArcMenuItem>();
        for (var i = 1; i <= 18; i++)
        {
            var id = $"item-{i}";
            items.Add(new ArcMenuItem(
                Id: id,
                Label: $"Action {i}",
                Icon: ArcIcons.FolderOpen,
                OnClick: () => clickedId = id));
            if (i % 5 == 0)
            {
                items.Add(ArcMenuItem.Separator($"sep-{i}"));
            }
        }

        var target = new Div
        {
            Style = FormattableString.Invariant($"width: {viewport.Width:0}px; height: {viewport.Height:0}px;"),
        };
        target.Attributes["data-slot"] = "ctx-target";

        var menu = new ContextMenu
        {
            Items = items,
            Children = [target],
        };

        using var mounted = session.MountNode(menu, viewport);
        session.PumpFrames(4);

        // Right-click near the vertical center of a short viewport.
        RightClick(mounted.Window, new Point(140f, 210f));
        session.PumpFrames(45);

        var content = FindOpenMenuContent(mounted.Root.RootElement);
        Assert.NotNull(content);

        var menuRect = content.BoundingRect;
        Assert.True(menuRect.Top >= AwMenuViewportClamper.ViewportPadding - 1f,
            $"Menu overflowed top edge: {menuRect} in viewport {viewport}.");
        Assert.True(menuRect.Bottom <= viewport.Height - AwMenuViewportClamper.ViewportPadding + 1f,
            $"Menu overflowed bottom edge: {menuRect} in viewport {viewport}.");
        Assert.True(menuRect.Left >= AwMenuViewportClamper.ViewportPadding - 1f,
            $"Menu overflowed left edge: {menuRect} in viewport {viewport}.");
        Assert.True(menuRect.Right <= viewport.Width - AwMenuViewportClamper.ViewportPadding + 1f,
            $"Menu overflowed right edge: {menuRect} in viewport {viewport}.");

        // Content exceeds the 404px available viewport height, so the menu surface must scroll vertically.
        Assert.True(content.ScrollController.MaxOffset.Y > 100,
            $"Expected tall menu to be vertically scrollable, got MaxOffset={content.ScrollController.MaxOffset}.");

        // Scroll to the bottom and verify the last item enters the visible menu rect and is clickable.
        content.ScrollController.JumpTo(0, content.ScrollController.MaxOffset.Y);
        session.PumpFrames(6);

        var menuItems = FindAllBySlot(content, "arc-menu-item");
        Assert.Equal(18, menuItems.Count);
        var lastItem = menuItems[^1];
        var lastRect = lastItem.GetBoundingClientRect();
        Assert.True(lastRect.Top >= menuRect.Top - 1f && lastRect.Bottom <= menuRect.Bottom + 1f,
            $"Last menu item {lastRect} was not scrolled into visible menu rect {menuRect}.");

        LeftClick(mounted.Window, new Point(lastRect.Left + (lastRect.Width * 0.5f), lastRect.Top + (lastRect.Height * 0.5f)));
        session.PumpFrames(8);

        Assert.Equal("item-18", clickedId);
    }

    [Fact]
    public void Tall_context_menu_that_fits_viewport_clamps_without_clipping_when_opened_mid_window()
    {
        using var session = AwTestApp.Fresh();
        // Tall enough to fit ~14 items without scrolling (~560px), but neither strictly above nor strictly below y=360.
        var viewport = new Size(900f, 720f);
        var items = Enumerable.Range(1, 14)
            .Select(i => new ArcMenuItem(Id: $"m-{i}", Label: $"Command {i}", Icon: ArcIcons.Play))
            .ToList();

        var root = new Div
        {
            Style = FormattableString.Invariant($"width: {viewport.Width:0}px; height: {viewport.Height:0}px;"),
        };
        using var mounted = session.MountNode(new ContextMenu { Items = items, Children = [root] }, viewport);
        session.PumpFrames(4);

        RightClick(mounted.Window, new Point(160f, 360f));
        session.PumpFrames(45);

        var content = FindOpenMenuContent(mounted.Root.RootElement);
        Assert.NotNull(content);

        var menuRect = content.BoundingRect;
        Assert.True(menuRect.Top >= AwMenuViewportClamper.ViewportPadding - 1f,
            $"Menu overflowed top edge: {menuRect} in viewport {viewport}.");
        Assert.True(menuRect.Bottom <= viewport.Height - AwMenuViewportClamper.ViewportPadding + 1f,
            $"Menu overflowed bottom edge: {menuRect} in viewport {viewport}.");

        // All 14 items fit within the 704px viewport height without clipping or needing a scrollbar.
        Assert.True(content.ScrollController.MaxOffset.Y <= 1,
            $"Expected 14-item menu to fit in 720px viewport without scrolling, got MaxOffset={content.ScrollController.MaxOffset}.");
    }

    [Fact]
    public void Inset_sidebar_project_context_and_dropdown_menus_stay_in_viewport_and_scroll_when_tall()
    {
        using var session = AwTestApp.Fresh();
        var viewport = new Size(960f, 440f);
        AwProjectChipItem? removedProject = null;

        var state = new AwSidebarState();
        var alpha = new AwProjectChipItem("p1", "Alpha", "/tmp/alpha");
        var beta = new AwProjectChipItem("p2", "Beta", "/tmp/beta");
        var gamma = new AwProjectChipItem("p3", "Gamma", "/tmp/gamma");
        state.SetProjects([alpha, beta, gamma], []);
        state.SelectProject(beta.Id);
        state.ProjectRemoveRequested += (_, project) => removedProject = project;

        var sidebar = new AwInsetSidebarView { State = state };
        var host = new Div
        {
            Style = "width: 280px; height: 100%; display: flex; flex-direction: column;",
            Children = [sidebar],
        };

        using var mounted = session.MountNode(host, viewport);
        session.PumpFrames(8);

        var betaRow = FindByAttribute(mounted.Root.RootElement, "data-project-row", beta.Id);
        Assert.NotNull(betaRow);
        var rowRect = betaRow.GetBoundingClientRect();

        // 1. Right-click the project row (opens AwLazyMenu ContextMenu with 15+ workspace/project items).
        RightClick(mounted.Window, new Point(rowRect.Left + 60f, rowRect.Top + (rowRect.Height * 0.5f)));
        session.PumpFrames(45);

        var content = FindOpenMenuContent(mounted.Root.RootElement);
        Assert.NotNull(content);

        var menuRect = content.BoundingRect;
        Assert.True(menuRect.Top >= AwMenuViewportClamper.ViewportPadding - 1f,
            $"Project context menu overflowed top edge: {menuRect} in viewport {viewport}.");
        Assert.True(menuRect.Bottom <= viewport.Height - AwMenuViewportClamper.ViewportPadding + 1f,
            $"Project context menu overflowed bottom edge: {menuRect} in viewport {viewport}.");
        Assert.True(content.ScrollController.MaxOffset.Y > 60,
            $"Expected project context menu to scroll in 440px viewport, got MaxOffset={content.ScrollController.MaxOffset}.");

        // Scroll to the bottom and click the final item ("Remove project").
        content.ScrollController.JumpTo(0, content.ScrollController.MaxOffset.Y);
        session.PumpFrames(6);

        var removeLabel = AppLangResources.Get(AppLangResourceKind.RemoveProject);
        var removeItem = FindAllBySlot(content, "arc-menu-item")
            .Single(item => string.Equals(item.TextContent.Trim(), removeLabel, StringComparison.Ordinal));
        var removeRect = removeItem.GetBoundingClientRect();
        Assert.True(removeRect.Top >= menuRect.Top - 1f && removeRect.Bottom <= menuRect.Bottom + 1f,
            $"RemoveProject item {removeRect} is not visible inside menu {menuRect}.");

        LeftClick(mounted.Window, new Point(removeRect.Left + (removeRect.Width * 0.5f), removeRect.Top + (removeRect.Height * 0.5f)));
        session.PumpFrames(10);

        Assert.Equal(beta.Id, removedProject?.Id);

        // 2. Hover the project row to reveal the "..." DropdownMenu button and verify it also clamps inside the viewport.
        MovePointer(mounted.Window, new Point(rowRect.Left + 60f, rowRect.Top + (rowRect.Height * 0.5f)));
        session.PumpFrames(6);

        var ellipsisBtn = FindBySlot(betaRow, "inset-project-menu");
        Assert.NotNull(ellipsisBtn);
        var btnRect = ellipsisBtn.GetBoundingClientRect();
        Assert.True(btnRect.Width > 0f && btnRect.Height > 0f, $"Expected ellipsis button to be visible on hover, got {btnRect}.");
        LeftClick(mounted.Window, new Point(btnRect.Left + (btnRect.Width * 0.5f), btnRect.Top + (btnRect.Height * 0.5f)));
        session.PumpFrames(45);

        var dropdownContent = FindOpenMenuContent(mounted.Root.RootElement);
        Assert.NotNull(dropdownContent);
        var dropdownRect = dropdownContent.BoundingRect;
        Assert.True(dropdownRect.Left > rowRect.Left + 100f,
            $"Expected dropdown menu anchored near the ellipsis button, got {dropdownRect} for row {rowRect}.");
        Assert.True(dropdownRect.Top >= AwMenuViewportClamper.ViewportPadding - 1f,
            $"Project dropdown menu overflowed top edge: {dropdownRect} in viewport {viewport}.");
        Assert.True(dropdownRect.Bottom <= viewport.Height - AwMenuViewportClamper.ViewportPadding + 1f,
            $"Project dropdown menu overflowed bottom edge: {dropdownRect} in viewport {viewport}.");
        Assert.True(dropdownContent.ScrollController.MaxOffset.Y > 60,
            $"Expected project dropdown menu to scroll in 440px viewport, got MaxOffset={dropdownContent.ScrollController.MaxOffset}.");
    }

    [Fact]
    public void Short_context_menu_remains_anchored_near_pointer_and_does_not_scroll()
    {
        using var session = AwTestApp.Fresh();
        var viewport = new Size(900f, 700f);
        var items = new ArcMenuItem[]
        {
            new(Id: "a", Label: "Open", Icon: ArcIcons.FolderOpen),
            new(Id: "b", Label: "Rename", Icon: ArcIcons.Pencil),
            new(Id: "c", Label: "Delete", Icon: ArcIcons.Trash2, Danger: true),
        };

        var root = new Div
        {
            Style = FormattableString.Invariant($"width: {viewport.Width:0}px; height: {viewport.Height:0}px;"),
        };
        using var mounted = session.MountNode(new ContextMenu { Items = items, Children = [root] }, viewport);
        session.PumpFrames(4);

        var clickPoint = new Point(240f, 220f);
        RightClick(mounted.Window, clickPoint);
        session.PumpFrames(45);

        var content = FindOpenMenuContent(mounted.Root.RootElement);
        Assert.NotNull(content);

        var menuRect = content.BoundingRect;
        Assert.InRange(menuRect.Left, clickPoint.X - 2f, clickPoint.X + 4f);
        Assert.InRange(menuRect.Top, clickPoint.Y, clickPoint.Y + 6f);
        Assert.True(content.ScrollController.MaxOffset.Y <= 1,
            $"Short menu should not scroll, got MaxOffset={content.ScrollController.MaxOffset}.");
    }

    private static void RightClick(HeadlessWindow window, Point point)
    {
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            1,
            point,
            PointerButtons.Right,
            PointerButtons.Right,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        window.SendPointer(in down);

        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            1,
            point,
            PointerButtons.Right,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(30));
        window.SendPointer(in up);
    }

    private static void MovePointer(HeadlessWindow window, Point point)
    {
        var move = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            1,
            point,
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(35));
        window.SendPointer(in move);
    }

    private static void LeftClick(HeadlessWindow window, Point point)
    {
        var move = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            1,
            point,
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(40));
        window.SendPointer(in move);

        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(60));
        window.SendPointer(in down);

        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(80));
        window.SendPointer(in up);
    }

    private static Element? FindOpenMenuContent(Element root) =>
        FindAllBySlot(root, "arc-menu-content")
            .LastOrDefault(static e => string.Equals(e.GetAttribute("data-state"), "open", StringComparison.Ordinal));

    private static Element? FindBySlot(Element root, string slot) =>
        FindAllBySlot(root, slot).FirstOrDefault();

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        Collect(root);
        return results;

        void Collect(Element element)
        {
            if (string.Equals(element.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            {
                results.Add(element);
            }

            var children = element.ElementChildren;
            for (var i = 0; i < children.Count; i++)
            {
                Collect(children[i]);
            }
        }
    }

    private static Element? FindByAttribute(Element root, string attribute, string value)
    {
        if (string.Equals(root.GetAttribute(attribute), value, StringComparison.Ordinal))
        {
            return root;
        }

        var children = root.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            var found = FindByAttribute(children[i], attribute, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
