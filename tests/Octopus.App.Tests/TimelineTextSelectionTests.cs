using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using StreamMark.AwAUI.Selection;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TimelineTextSelectionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Right_click_on_second_plain_path_targets_only_that_local_file(bool local)
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "codex", LocalPathActionsEnabled = local, WorkingDirectory = session.Paths.Root };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "paths",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "./first.txt    ./second.txt",
        });
        using var mounted = session.MountNode(
            new AwAgentTimelineView { State = state, PathExistsCheck = _ => true }, new Size(760, 420));
        session.PumpFrames(8);
        var body = Find(mounted.Root.RootElement, "timeline-markdown-body");
        var host = FindSelectionHost(body);
        Assert.NotNull(host);
        var segment = Assert.Single(host.RealizedSegments(), part => part.Text.Contains("second", StringComparison.Ordinal));
        Assert.NotNull(segment.Element);
        var bounds = segment.Element.GetBoundingClientRect();
        var character = segment.GetCharacterBounds(segment.Text.IndexOf("second", StringComparison.Ordinal) + 2);
        RightClickAt(mounted, new Point(bounds.X + character.X, bounds.Y + character.Y + character.Height / 2), baseMs: 120);
        session.PumpFrames(5);
        var text = mounted.Root.RootElement.TextContent;
        if (local) Assert.Contains("(second.txt)", text, StringComparison.Ordinal);
        else Assert.DoesNotContain("(second.txt)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("(first.txt)", text, StringComparison.Ordinal);
    }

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

    [Fact]
    public void Clearing_user_message_selection_by_click_or_escape_hides_floating_quote_bar()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude" };
        state.Messages.Add(new AwTimelineMessageItem { Id = "u1", Kind = AwTimelineItemKind.User, Text = "please select this user message" });
        using var mounted = session.MountNode(new AwAgentTimelineView { State = state }, new Size(760, 420));
        session.PumpFrames(4);

        var body = Find(mounted.Root.RootElement, "timeline-user-body").Children[0];
        DragAcross(mounted, body);
        session.PumpFrames(4);

        Assert.True(state.HasPendingSelectionQuote);
        Assert.NotNull(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        // Single click inside the user message (well outside the double-click window/radius) collapses Root.Selection.
        ClickAt(mounted, new Point(body.GetBoundingRect().X + 24, body.GetBoundingRect().Y + (body.GetBoundingRect().Height / 2)), 1000);
        session.PumpFrames(4);

        Assert.False(mounted.Root.Selection.HasSelection);
        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        // Select again and press Escape -> quote bar must hide.
        DragAcross(mounted, body, baseMs: 2000);
        session.PumpFrames(4);
        Assert.True(state.HasPendingSelectionQuote);
        Assert.NotNull(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(4);

        Assert.False(mounted.Root.Selection.HasSelection);
        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));
    }

    [Fact]
    public void Clicking_quote_reply_on_floating_bar_still_stages_user_message_selection()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude" };
        state.Messages.Add(new AwTimelineMessageItem { Id = "u1", Kind = AwTimelineItemKind.User, Text = "quote this user text" });
        using var mounted = session.MountNode(new AwAgentTimelineView { State = state }, new Size(760, 420));
        session.PumpFrames(4);

        var body = Find(mounted.Root.RootElement, "timeline-user-body").Children[0];
        DragAcross(mounted, body);
        session.PumpFrames(4);

        var quoteBtn = Find(mounted.Root.RootElement, "agent-timeline-quote-selection-btn");
        var rect = quoteBtn.GetBoundingRect();
        ClickAt(mounted, new Point(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2)), 120);
        session.PumpFrames(4);

        var staged = Assert.Single(state.Composer.Quotes);
        Assert.Equal("user", staged.SourceRole);
        Assert.Equal("u1", staged.MessageId);
        Assert.Equal("quote this user text", staged.Text);
        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));
    }

    [Fact]
    public void Clicking_outside_assistant_markdown_clears_selection_and_hides_floating_quote_bar()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude" };
        state.Messages.Add(new AwTimelineMessageItem { Id = "u1", Kind = AwTimelineItemKind.User, Text = "first user turn" });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "a1",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            MarkdownText = "Assistant markdown reply with selectable words.",
        });
        using var mounted = session.MountNode(
            new AwAgentTimelineView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared },
            new Size(760, 420));
        session.PumpFrames(8);

        var mdHost = Find(mounted.Root.RootElement, "timeline-markdown-body");
        var mdRect = mdHost.GetBoundingRect();
        DragBetween(
            mounted,
            new Point(mdRect.X + 4, mdRect.Y + 8),
            new Point(mdRect.X + Math.Min(180f, mdRect.Width - 4), mdRect.Y + 8),
            baseMs: 10);
        session.PumpFrames(4);

        Assert.True(state.HasPendingSelectionQuote);
        Assert.Equal("a1", state.PendingSelectionMessageId);
        Assert.NotNull(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        // Clicking outside the Markdown block (empty space below messages) clears selection and hides the quote bar.
        ClickAt(mounted, new Point(720f, 380f), 120);
        session.PumpFrames(4);

        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        // Select again and click inside the Markdown block to collapse selection -> hides the quote bar.
        DragBetween(
            mounted,
            new Point(mdRect.X + 4, mdRect.Y + 8),
            new Point(mdRect.X + Math.Min(180f, mdRect.Width - 4), mdRect.Y + 8),
            baseMs: 200);
        session.PumpFrames(4);
        Assert.True(state.HasPendingSelectionQuote);

        // Single click inside the Markdown block (beyond the 6px multi-click radius) collapses selection -> hides bar.
        ClickAt(mounted, new Point(mdRect.X + 48, mdRect.Y + 8), 1200);
        session.PumpFrames(4);

        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        // Select again and click another message -> clears selection and hides the quote bar.
        DragBetween(
            mounted,
            new Point(mdRect.X + 4, mdRect.Y + 8),
            new Point(mdRect.X + Math.Min(180f, mdRect.Width - 4), mdRect.Y + 8),
            baseMs: 420);
        session.PumpFrames(4);
        Assert.True(state.HasPendingSelectionQuote);

        var userRect = Find(mounted.Root.RootElement, "timeline-user-body").GetBoundingRect();
        ClickAt(mounted, new Point(userRect.X + 6, userRect.Y + (userRect.Height / 2)), 540);
        session.PumpFrames(4);

        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));

        // Select again and press Escape -> clears selection and hides the quote bar.
        DragBetween(
            mounted,
            new Point(mdRect.X + 4, mdRect.Y + 8),
            new Point(mdRect.X + Math.Min(180f, mdRect.Width - 4), mdRect.Y + 8),
            baseMs: 640);
        session.PumpFrames(4);
        Assert.True(state.HasPendingSelectionQuote);

        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(4);

        Assert.False(state.HasPendingSelectionQuote);
        Assert.Null(FindOrDefault(mounted.Root.RootElement, "agent-timeline-selection-quote-bar"));
    }

    [Fact]
    public void Clicking_copy_and_copy_as_markdown_in_markdown_context_menu_copies_selection_to_clipboard()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "codex", AgentName = "Codex" };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "a1",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "codex",
            MarkdownText = "Hello **world** from Codex timeline.",
        });
        using var mounted = session.MountNode(
            new AwAgentTimelineView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared },
            new Size(760, 420));
        session.PumpFrames(8);

        var mdHost = Find(mounted.Root.RootElement, "timeline-markdown-body");
        var mdRect = mdHost.GetBoundingRect();
        DragBetween(
            mounted,
            new Point(mdRect.X + 4, mdRect.Y + 8),
            new Point(mdRect.X + Math.Min(260f, mdRect.Width - 4), mdRect.Y + 8),
            baseMs: 10);
        session.PumpFrames(4);

        Assert.True(state.HasPendingSelectionQuote);
        var selectedPlain = state.PendingSelectionQuote;
        Assert.False(string.IsNullOrWhiteSpace(selectedPlain));
        Assert.Contains("world", selectedPlain, StringComparison.Ordinal);

        // Right-click inside the Markdown message to open StreamMark's context menu ("Copy", "Copy as Markdown").
        var menuTriggerPoint = new Point(mdRect.X + 40, mdRect.Y + 8);
        RightClickAt(mounted, menuTriggerPoint, baseMs: 120);
        session.PumpFrames(4);

        var copyBtn = FindButtonByText(mounted.Root.RootElement, "Copy");
        Assert.NotNull(copyBtn);
        var copyRect = copyBtn.GetBoundingRect();
        ClickAt(mounted, new Point(copyRect.X + (copyRect.Width / 2), copyRect.Y + (copyRect.Height / 2)), baseMs: 200);
        session.PumpFrames(4);

        Assert.Equal(selectedPlain, ReadClipboardText(mounted));

        // Open the context menu again and click "Copy as Markdown" -> clipboard receives raw Markdown formatting.
        RightClickAt(mounted, menuTriggerPoint, baseMs: 320);
        session.PumpFrames(4);

        var copyMarkdownBtn = FindButtonByText(mounted.Root.RootElement, "Copy as Markdown");
        Assert.NotNull(copyMarkdownBtn);
        var copyMdRect = copyMarkdownBtn.GetBoundingRect();
        ClickAt(mounted, new Point(copyMdRect.X + (copyMdRect.Width / 2), copyMdRect.Y + (copyMdRect.Height / 2)), baseMs: 400);
        session.PumpFrames(4);

        var copiedMarkdown = ReadClipboardText(mounted);
        Assert.Contains("**world**", copiedMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Clicking_copy_in_standalone_timeline_row_markdown_context_menu_preserves_selection()
    {
        using var session = AwTestApp.Fresh();
        var item = new AwTimelineMessageItem
        {
            Id = "a-standalone",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "codex",
            MarkdownText = "Standalone **Codex** reply text.",
        };
        using var mounted = session.MountNode(
            new AwAgentTimelineMessageRow { Item = item, Services = AwMarkdownServicesFactory.Shared },
            new Size(760, 220));
        session.PumpFrames(8);

        var mdHost = Find(mounted.Root.RootElement, "timeline-markdown-body");
        var mdRect = mdHost.GetBoundingRect();
        DragBetween(
            mounted,
            new Point(mdRect.X + 4, mdRect.Y + 8),
            new Point(mdRect.X + Math.Min(260f, mdRect.Width - 4), mdRect.Y + 8),
            baseMs: 10);
        session.PumpFrames(4);

        RightClickAt(mounted, new Point(mdRect.X + 40, mdRect.Y + 8), baseMs: 120);
        session.PumpFrames(4);

        var copyBtn = FindButtonByText(mounted.Root.RootElement, "Copy");
        Assert.NotNull(copyBtn);
        var copyRect = copyBtn.GetBoundingRect();
        ClickAt(mounted, new Point(copyRect.X + (copyRect.Width / 2), copyRect.Y + (copyRect.Height / 2)), baseMs: 200);
        session.PumpFrames(4);

        Assert.Contains("Codex", ReadClipboardText(mounted), StringComparison.Ordinal);
    }

    private static void DragAcross(AwMountedNodeHandle mounted, Element element, int baseMs = 10)
    {
        var rect = element.GetBoundingRect();
        var y = rect.Y + (rect.Height / 2);
        DragBetween(mounted, new Point(rect.X + 1, y), new Point(rect.X + rect.Width - 1, y), baseMs);
    }

    private static void DragBetween(AwMountedNodeHandle mounted, Point start, Point end, int baseMs)
    {
        Send(mounted, RawPointerEventType.Down, start, PointerButtons.Left, PointerButtons.Left, baseMs);
        Send(mounted, RawPointerEventType.Move, end, PointerButtons.None, PointerButtons.Left, baseMs + 20);
        Send(mounted, RawPointerEventType.Up, end, PointerButtons.Left, PointerButtons.None, baseMs + 40);
    }

    private static void ClickAt(AwMountedNodeHandle mounted, Point point, int baseMs)
    {
        Send(mounted, RawPointerEventType.Down, point, PointerButtons.Left, PointerButtons.Left, baseMs);
        Send(mounted, RawPointerEventType.Up, point, PointerButtons.Left, PointerButtons.None, baseMs + 20);
    }

    private static void RightClickAt(AwMountedNodeHandle mounted, Point point, int baseMs)
    {
        Send(mounted, RawPointerEventType.Down, point, PointerButtons.Right, PointerButtons.Right, baseMs);
        Send(mounted, RawPointerEventType.Up, point, PointerButtons.Right, PointerButtons.None, baseMs + 20);
    }

    private static string ReadClipboardText(AwMountedNodeHandle mounted)
    {
        var task = mounted.Root.Input.Clipboard!.GetTextAsync();
        Assert.True(task.IsCompleted, "Expected headless clipboard read to complete synchronously");
        return task.GetAwaiter().GetResult() ?? string.Empty;
    }

    private static Element? FindButtonByText(Element element, string label)
    {
        if (string.Equals(element.Tag, "button", StringComparison.OrdinalIgnoreCase)
            && string.Equals(CollectText(element).Trim(), label, StringComparison.Ordinal))
        {
            return element;
        }

        foreach (var child in element.Children)
        {
            if (FindButtonByText(child, label) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static ISelectionHost? FindSelectionHost(Element node)
    {
        if (node.Owner is ISelectionHost host) return host;
        foreach (var child in node.Children)
        {
            if (FindSelectionHost(child) is { } found) return found;
        }
        return null;
    }

    private static string CollectText(Element element)
    {
        if (element is TextElement textElement)
        {
            return textElement.Content ?? string.Empty;
        }

        if (element is TextNodeElement textNode)
        {
            return textNode.Text;
        }

        if (element.Children.Count == 0)
        {
            return string.Empty;
        }

        return string.Concat(element.Children.Select(CollectText));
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
