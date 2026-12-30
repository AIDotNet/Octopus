using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PromptTocTests
{
    private const int PromptCount = 20;

    [Fact]
    public void Floating_nav_buttons_are_not_rendered()
    {
        using var session = AwTestApp.Fresh();
        using var handle = Mount(session, CreateConversation(session));

        Assert.Empty(All(handle, "prompt-toc-float"));
        Assert.Empty(All(handle, "prompt-toc-prev"));
        Assert.Empty(All(handle, "prompt-toc-next"));
        Assert.Empty(All(handle, "prompt-toc-toggle"));
    }

    [Fact]
    public void Clicking_an_entry_scrolls_to_the_prompt_and_moves_the_highlight()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateConversation(session);
        using var handle = Mount(session, state);
        OpenToc(handle);
        Assert.Equal(PromptCount, All(handle, "prompt-toc-entry").Count);

        Click(handle, All(handle, "prompt-toc-entry")[9]);
        session.PumpFrames(20);

        Assert.Equal([10], RenderedHighlight(handle));
        AssertAtJumpLine(handle, PromptId(10));

        // Far from the end, where no row has been measured yet.
        state.FilteredPromptEntries[2].Jump();
        session.PumpFrames(30);
        AssertAtJumpLine(handle, PromptId(3));
    }

    [Fact]
    public void Opening_the_toc_shows_the_current_entry_of_a_long_list()
    {
        using var session = AwTestApp.Fresh();
        using var handle = Mount(session, CreateConversation(session, promptCount: 60));
        OpenToc(handle);
        session.PumpFrames(20);

        var current = All(handle, "prompt-toc-entry")[Assert.Single(RenderedHighlight(handle)) - 1].GetBoundingRect();
        var list = Assert.Single(All(handle, "prompt-toc-list")).GetBoundingRect();
        Assert.True(current.Y >= list.Y - 1f && current.Y + current.Height <= list.Y + list.Height + 1f, $"entry {current} outside list {list}");
    }

    [Fact]
    public void An_open_toc_lists_prompts_that_arrive_while_it_is_open()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateConversation(session);
        using var handle = Mount(session, state);
        OpenToc(handle);

        state.Messages.Add(Prompt(PromptCount + 1));
        session.PumpFrames(8);

        Assert.Equal(PromptCount + 1, All(handle, "prompt-toc-entry").Count);
    }

    [Fact]
    public void Clearing_the_timeline_closes_the_toc_for_every_caller()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateConversation(session);
        using var handle = Mount(session, state);
        OpenToc(handle);

        // The way AwConversationAdapter applies a remote snapshot.
        state.BeginMessageBatch();
        state.Messages.Clear();
        state.Messages.Add(Prompt(1));
        state.EndMessageBatch();
        session.PumpFrames(8);

        Assert.False(state.IsPromptTocOpen);
        Assert.Empty(state.FilteredPromptEntries);
        Assert.Empty(All(handle, "prompt-toc-panel"));
    }

    [Fact]
    public void Jumping_to_the_newest_prompt_at_the_end_keeps_following_new_output()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateConversation(session);
        state.Messages.Add(Prompt(PromptCount + 1));
        using var handle = Mount(session, state);
        OpenToc(handle);
        Click(handle, All(handle, "prompt-toc-entry")[9]);
        session.PumpFrames(20);
        Assert.False(Timeline(handle).IsPinnedToBottom);

        for (var i = 10; i <= PromptCount; i++)
        {
            state.NextPrompt();
            session.PumpFrames(8);
        }

        session.PumpFrames(20);
        Assert.Equal([PromptCount + 1], RenderedHighlight(handle));
        Assert.True(Timeline(handle).IsPinnedToBottom);

        for (var i = 0; i < 4; i++)
        {
            state.Messages.Add(Reply($"tail-{i}"));
            session.PumpFrames(10);
        }

        var timeline = Timeline(handle);
        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY <= 2.0,
            $"Expected to stay at the end, offset={timeline.ScrollOffsetY:0.#} max={timeline.MaxScrollOffsetY:0.#}");
    }

    [Fact]
    public void Previous_and_next_start_from_what_is_on_screen()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateConversation(session);
        using var handle = Mount(session, state);
        OpenToc(handle);
        Click(handle, All(handle, "prompt-toc-entry")[9]);
        session.PumpFrames(20);
        state.ClosePromptToc();
        session.PumpFrames(4);

        // Scroll into the reply below prompt 10.
        Timeline(handle).ScrollToOffset(Timeline(handle).ScrollOffsetY + 150);
        session.PumpFrames(8);
        state.PreviousPrompt();
        session.PumpFrames(20);
        AssertAtJumpLine(handle, PromptId(10));

        state.PreviousPrompt();
        session.PumpFrames(20);
        AssertAtJumpLine(handle, PromptId(9));

        Timeline(handle).ScrollToOffset(Timeline(handle).ScrollOffsetY + 150);
        session.PumpFrames(8);
        state.NextPrompt();
        session.PumpFrames(20);
        AssertAtJumpLine(handle, PromptId(10));
    }

    [Theory]
    [InlineData(PhysicalKey.KeyO, "o", KeyModifiers.Alt, false, "Toggle")]
    [InlineData(PhysicalKey.ArrowUp, "ArrowUp", KeyModifiers.Alt, false, "Previous")]
    [InlineData(PhysicalKey.ArrowDown, "ArrowDown", KeyModifiers.Alt, false, "Next")]
    [InlineData(PhysicalKey.KeyO, "ó", KeyModifiers.Alt | KeyModifiers.AltGraph, false, "None")]
    [InlineData(PhysicalKey.KeyO, "ó", KeyModifiers.Alt | KeyModifiers.Control, false, "None")]
    [InlineData(PhysicalKey.KeyO, "ø", KeyModifiers.Alt, true, "None")]
    [InlineData(PhysicalKey.ArrowUp, "ArrowUp", KeyModifiers.Alt, true, "None")]
    [InlineData(PhysicalKey.KeyO, "ø", KeyModifiers.Alt | KeyModifiers.Meta, true, "Toggle")]
    [InlineData(PhysicalKey.ArrowDown, "ArrowDown", KeyModifiers.Alt | KeyModifiers.Meta, true, "Next")]
    public void Shortcuts_leave_typed_characters_alone(PhysicalKey physicalKey, string key, KeyModifiers modifiers, bool mac, string expected) =>
        Assert.Equal(expected, AwPromptTocShortcuts.Resolve(physicalKey, key, modifiers, mac).ToString());

    private static string PromptId(int seq) => $"prompt-{seq}";

    private static AwTimelineMessageItem Prompt(int seq) =>
        new() { Id = PromptId(seq), Kind = AwTimelineItemKind.User, Text = $"Question {seq}" };

    private static AwTimelineMessageItem Reply(string id) => new()
    {
        Id = id,
        Kind = AwTimelineItemKind.Assistant,
        MarkdownText = string.Join("\n\n", Enumerable.Range(1, 14).Select(n => $"Paragraph {n} of {id}")),
    };

    private static AwAgentGuiTabState CreateConversation(AwTestSession session, int promptCount = PromptCount)
    {
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude", WorkingDirectory = session.Paths.Root };
        state.BeginMessageBatch();
        for (var seq = 1; seq <= promptCount; seq++)
        {
            state.Messages.Add(Prompt(seq));
            state.Messages.Add(Reply($"reply-{seq}"));
        }

        state.EndMessageBatch();
        return state;
    }

    private static AwMountedNodeHandle Mount(AwTestSession session, AwAgentGuiTabState state)
    {
        var handle = session.MountNode(
            new AwAgentGuiTabView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared },
            new Size(1080, 700));
        session.PumpFrames(20);
        return handle;
    }

    private static void OpenToc(AwMountedNodeHandle handle)
    {
        var sink = Find(
            handle.Root.RootElement,
            static e => string.Equals(e.GetAttribute("class"), "aw-prompt-toc-focus-sink", StringComparison.Ordinal));
        Assert.NotNull(sink);
        Assert.True(sink!.Focus());
        var modifiers = Shortcuts.UseMacConventions ? KeyModifiers.Alt | KeyModifiers.Meta : KeyModifiers.Alt;
        handle.Window.TypeKey(PhysicalKey.KeyO, modifiers);
        handle.Session.PumpFrames(6);
        Assert.Single(All(handle, "prompt-toc-panel"));
    }

    private static int[] RenderedHighlight(AwMountedNodeHandle handle) =>
        [.. All(handle, "prompt-toc-entry")
            .Select((entry, index) => (entry, index))
            .Where(static row => (row.entry.GetAttribute("class") ?? "").Split(' ').Contains("current"))
            .Select(static row => row.index + 1)];

    private static void AssertAtJumpLine(AwMountedNodeHandle handle, string messageId)
    {
        var row = Find(handle.Root.RootElement, e => e.GetAttribute("data-item-id") == messageId);
        Assert.NotNull(row);
        var top = row!.GetBoundingRect().Y - Assert.Single(All(handle, "agent-timeline-repeater-host")).GetBoundingRect().Y;
        Assert.True(Math.Abs(top - 60.0) <= 8.0, $"Expected {messageId} at the jump line, got {top:0.#}");
    }

    private static AwAgentTimelineView Timeline(AwMountedNodeHandle handle)
    {
        var component = Find(handle.Root.RootElement, static e => e.GetAttribute("data-slot") == "agent-timeline-repeater-host")?.Owner;
        while (component is not null and not AwAgentTimelineView)
        {
            component = component.ParentComponent;
        }

        return Assert.IsType<AwAgentTimelineView>(component);
    }

    private static List<Element> All(AwMountedNodeHandle handle, string slot)
    {
        var matches = new List<Element>();
        Collect(handle.Root.RootElement);
        return matches;

        void Collect(Element element)
        {
            if (element.GetAttribute("data-slot") == slot)
            {
                matches.Add(element);
            }

            foreach (var child in element.Children)
            {
                Collect(child);
            }
        }
    }

    private static Element? Find(Element root, Func<Element, bool> match)
    {
        if (match(root))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (Find(child, match) is { } hit)
            {
                return hit;
            }
        }

        return null;
    }

    private static void Click(AwMountedNodeHandle handle, Element element, float shiftY = 0f)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f) + shiftY);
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
