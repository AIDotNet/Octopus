using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteQueueActionTests
{
    [Fact]
    public void Remote_queue_send_now_is_forwarded_to_the_host()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwRemoteAgentGuiTabState();
        state.Session.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem("q1", "first", "first", 0));
        state.Session.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem("q2", "second", "second", 0));
        var calls = new List<string>();
        var view = new AwRemoteAgentGuiTabView
        {
            State = state,
            OnSendQueuedNow = id => calls.Add("sendNow:" + id),
        };

        using var mounted = session.MountNode(view, new Size(920, 620));
        session.PumpFrames(2);

        var sendNow = FindByClass(mounted.Root.RootElement, "aw-queue-send-now-chip");
        Assert.NotNull(sendNow);
        Click(mounted, sendNow);

        Assert.Equal(["sendNow:q1"], calls);
    }

    private static Element? FindByClass(Element root, string className)
    {
        if (root.GetAttribute("class") is { } classes && classes.Split(' ').Contains(className))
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

    private static void Click(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down, PointerType.Mouse, pointerId: 1, point, PointerButtons.Left, PointerButtons.Left,
            KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up, PointerType.Mouse, pointerId: 1, point, PointerButtons.Left, PointerButtons.None,
            KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }
}
