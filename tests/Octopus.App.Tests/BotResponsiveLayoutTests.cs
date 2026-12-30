using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Bots.Calendar;
using Octopus.App.Bots.Groups;
using Octopus.App.Shell;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotResponsiveLayoutTests
{
    [Fact]
    public void Inset_bot_panel_tracks_splitter_drags()
    {
        using var shell = new InsetLayoutTests.Workbench();
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(15);
        foreach (var delta in new[] { 300, -300 })
        {
            var splitter = shell.Need("octopus-left-splitter");
            var bounds = splitter.GetBoundingRect();
            shell.Drag(splitter, new Point(bounds.X + delta, bounds.Y + bounds.Height / 2));
            shell.Pump(10);
            var slot = shell.Need("octopus-primary-sidebar").GetBoundingRect();
            var panel = shell.Need("bot-panel-view").GetBoundingRect();
            Assert.InRange(slot.Width, delta > 0 ? 400 : 190, delta > 0 ? 420 : 210);
            Assert.InRange(panel.Width, slot.Width - 1, slot.Width + 1);
            var templates = shell.Need("bot-panel-templates").GetBoundingRect();
            Assert.InRange(templates.Width, slot.Width - 40, slot.Width);
            Assert.InRange(panel.Bottom, slot.Bottom - 1, slot.Bottom + 1);
        }
    }

    [Theory]
    [InlineData(196)]
    [InlineData(210)]
    [InlineData(420)]
    public void Primary_panel_and_cards_follow_the_slot_width(int width)
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        using var mounted = session.MountNode(new Div
        {
            Class = "octopus-primary-panel-slot",
            Children = [new AwBotPanelView()],
        }, new Size(width, 736));
        session.PumpFrames(3);
        var panel = Slot(mounted, "bot-panel-view").GetBoundingRect();
        Assert.InRange(panel.Width, width - 1, width + 1);
        foreach (var slot in new[] { "bot-panel-action-row", "bot-panel-empty", "bot-panel-templates" })
        {
            var card = Slot(mounted, slot).GetBoundingRect();
            Assert.InRange(card.Width, width - 40, width);
            Assert.InRange(card.X, 0, width - card.Width + 1);
        }

        var import = Slot(mounted, "bot-panel-import-btn").GetBoundingRect();
        var create = Slot(mounted, "bot-panel-new-bot-btn").GetBoundingRect();
        Assert.InRange(import.Right, width - 25, width);
        Assert.InRange(import.Top, create.Top - 1, create.Top + 1);
    }

    [Theory]
    [InlineData(525)]
    [InlineData(1440)]
    public void Welcome_and_empty_inspector_share_the_available_space(int width)
    {
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new AwBotsWorkspaceView(), new Size(width, 736));
        session.PumpFrames(3);
        var sidebar = Slot(mounted, "bot-panel-view").GetBoundingRect();
        var welcome = Slot(mounted, "bots-workspace-empty").GetBoundingRect();
        var inspector = Slot(mounted, "bot-right-panel").GetBoundingRect();
        Assert.InRange(welcome.Left, sidebar.Right - 1, sidebar.Right + 1);
        Assert.InRange(welcome.Width, 300, width - sidebar.Width + 1);
        Assert.InRange(inspector.Right, width - 1, width + 1);
        Assert.True(welcome.Right <= inspector.Left + 1 || welcome.Bottom <= inspector.Top + 1);
    }

    [Theory]
    [InlineData(525)]
    [InlineData(640)]
    [InlineData(800)]
    [InlineData(1280)]
    public void Workspace_reserves_room_for_chat_and_inspector(int width)
    {
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new AwBotsWorkspaceView
        {
            InitialBots = [new BotDefinition { Name = "Designer" }],
        }, new Size(width, 600));
        session.PumpFrames(3);
        var sidebar = Slot(mounted, "bot-panel-view").GetBoundingRect();
        var detail = Slot(mounted, "bot-detail-view").GetBoundingRect();
        var right = Slot(mounted, "bot-right-panel").GetBoundingRect();
        var chat = Slot(mounted, "bot-chat-empty").GetBoundingRect();
        Assert.InRange(detail.X, sidebar.Width - 1, sidebar.Width + 1);
        Assert.InRange(detail.Right, width - 1, width + 1);
        Assert.InRange(right.Right, width - 1, width + 1);
        Assert.InRange(right.Width, 280, detail.Width);
        Assert.InRange(right.Bottom, 599, 601);
        var expectedHeight = detail.Width < 640 ? detail.Height * 0.4 : detail.Height;
        Assert.InRange(right.Height, expectedHeight - 1, expectedHeight + 1);
        Assert.InRange(Slot(mounted, "bot-right-tabs").GetBoundingRect().Width, right.Width - 2, right.Width);
        Assert.InRange(chat.Width, 260, detail.Width);
        Assert.True(chat.Right <= right.Left + 1 || chat.Bottom <= right.Top + 1);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(640)]
    [InlineData(1280)]
    public void Group_and_calendar_keep_actions_and_inspectors_inside_the_pane(int width)
    {
        using var session = AwTestApp.Fresh();
        var group = new AwBotGroupRoomView { Group = new AwBotGroupEntry("g", "Room", "", [], "", 0) };
        CheckSplit(group, "bot-group-messages", "bot-group-right-panel");
        CheckSplit(new AwBotCalendarView(), "calendar-create", "bot-calendar-inspector");

        void CheckSplit(Node view, string contentSlot, string inspectorSlot)
        {
            using var mounted = session.MountNode(view, new Size(width, 600));
            session.PumpFrames(3);
            var content = Slot(mounted, contentSlot).GetBoundingRect();
            var inspector = Slot(mounted, inspectorSlot).GetBoundingRect();
            Assert.InRange(inspector.Right, width - 1, width + 1);
            Assert.InRange(inspector.Bottom, 599, 601);
            Assert.True(content.Width > 0 && content.Height > 0);
            Assert.InRange(content.Right, 1, width < 640 ? width : inspector.Left);
            Assert.InRange(content.Bottom, 1, width < 640 ? inspector.Top : 600);
        }
    }

    private static Element Slot(AwMountedNodeHandle mounted, string slot) =>
        mounted.FindByAttribute("data-slot", slot) ?? throw new InvalidOperationException(slot);
}
