using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TimelineTextSelectionTests
{
    [Fact]
    public void Dragging_over_a_user_message_selects_its_text()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude" };
        state.Messages.Add(new AwTimelineMessageItem { Id = "u1", Kind = AwTimelineItemKind.User, Text = "please select this user message" });
        using var mounted = session.MountNode(new AwAgentTimelineView { State = state }, new Size(760, 420));
        session.PumpFrames(2);

        DragAcross(mounted, Find(mounted.Root.RootElement, "timeline-user-body").Children[0]);
        session.PumpFrames(2);

        Assert.Equal("please select this user message", mounted.Root.Selection.SelectedText);
    }

    [Fact]
    public void Tool_output_is_selectable_while_the_step_header_still_only_toggles()
    {
        using var session = AwTestApp.Fresh();
        var tool = new AwToolCallStep { Id = "t1", Title = "Bash", Target = "dotnet test", Status = "done", TerminalOutput = "all tests passed" };
        var assistant = new AwTimelineMessageItem { Id = "a1", Kind = AwTimelineItemKind.Assistant, AgentId = "claude" };
        assistant.ToolCalls.Add(tool);
        assistant.IsWorkGroupExpanded = true;
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude" };
        state.Messages.Add(assistant);
        using var mounted = session.MountNode(new AwAgentTimelineView { State = state }, new Size(760, 420));
        session.PumpFrames(2);

        DragAcross(mounted, Find(mounted.Root.RootElement, "timeline-tool-step-header"));
        session.PumpFrames(2);

        Assert.Equal(string.Empty, mounted.Root.Selection.SelectedText);
        var output = Find(mounted.Root.RootElement, "timeline-tool-stdout");

        DragAcross(mounted, output);
        session.PumpFrames(2);

        Assert.Contains("all tests passed", mounted.Root.Selection.SelectedText, StringComparison.Ordinal);
    }

    private static void DragAcross(AwMountedNodeHandle mounted, Element element)
    {
        var rect = element.GetBoundingRect();
        var y = rect.Y + (rect.Height / 2);
        var start = new Point(rect.X + 1, y);
        var end = new Point(rect.X + rect.Width - 1, y);
        Send(mounted, RawPointerEventType.Down, start, PointerButtons.Left, PointerButtons.Left, 10);
        Send(mounted, RawPointerEventType.Move, end, PointerButtons.None, PointerButtons.Left, 30);
        Send(mounted, RawPointerEventType.Up, end, PointerButtons.Left, PointerButtons.None, 50);
    }

    private static void Send(AwMountedNodeHandle mounted, RawPointerEventType type, Point position, PointerButtons changed, PointerButtons held, int ms)
    {
        var raw = new RawPointerEvent(type, PointerType.Mouse, 1, position, changed, held, KeyModifiers.None, TimeSpan.FromMilliseconds(ms));
        mounted.Window.SendPointer(in raw);
    }

    private static Element Find(Element root, string slot)
    {
        var found = FindOrDefault(root, slot);
        Assert.NotNull(found);
        return found;
    }

    private static Element? FindOrDefault(Element element, string slot)
    {
        if (element.GetAttribute("data-slot") == slot)
        {
            return element;
        }

        foreach (var child in element.Children)
        {
            if (FindOrDefault(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
