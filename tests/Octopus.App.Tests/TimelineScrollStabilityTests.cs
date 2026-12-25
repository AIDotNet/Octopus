using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TimelineScrollStabilityTests
{
    private static string BuildLongMarkdown(int index)
    {
        var body = string.Join("\n\n", Enumerable.Range(1, 10).Select(n =>
            $"Paragraph {n}: Detailed explanation with **markdown** and `code`.\n\n```csharp\nvar x{n} = {n} * 42;\nConsole.WriteLine(x{n});\n```"));
        return $"### Response {index}\n\n{body}";
    }

    private static AwAgentGuiTabState CreateLongConversation(string workingDir, int messageCount)
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = workingDir,
        };

        state.BeginMessageBatch();
        try
        {
            for (var i = 0; i < messageCount; i++)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"m-{i:D2}",
                    Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                    AuthorName = i % 2 == 0 ? "You" : "Claude Code",
                    Text = i % 2 == 0 ? $"User question #{i}" : string.Empty,
                    MarkdownText = i % 2 == 0 ? string.Empty : BuildLongMarkdown(i),
                });
            }
        }
        finally
        {
            state.EndMessageBatch();
        }

        return state;
    }

    [Fact]
    public void Timeline_WheelScrollUp_AfterMeasuring_NeverJumpsBackwardsOrToTop()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        // Step through the conversation once so all rows are measured and cached.
        timeline.ScrollToOffset(0);
        session.PumpFrames(6);
        for (var y = 0.0; y <= timeline.MaxScrollOffsetY + 500; y += 400)
        {
            timeline.ScrollToOffset(Math.Min(y, timeline.MaxScrollOffsetY));
            session.PumpFrames(6);
        }

        var fullMax = timeline.MaxScrollOffsetY;
        Assert.True(fullMax > 10_000.0, $"Expected large scrollable extent, got {fullMax}");

        // Start in the middle and scroll up smoothly with trackpad wheel events.
        var startY = Math.Round(fullMax * 0.65);
        timeline.ScrollToOffset(startY);
        session.PumpFrames(10);
        Assert.True(
            Math.Abs(timeline.ScrollOffsetY - startY) <= 5.0,
            $"Expected scroll offset to stay near {startY}, got {timeline.ScrollOffsetY}");

        var center = new Point(440f, 250f);
        var ts = 100.0;
        var began = RawPointerEvent.CreateWheel(
            center, 0f, 30f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Began, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        mounted.Window.SendPointer(in began);
        session.PumpFrames(1);

        var prevOffset = timeline.ScrollOffsetY;
        for (var step = 1; step <= 60; step++)
        {
            ts += 16.0;
            var wheel = RawPointerEvent.CreateWheel(
                center, 0f, 60f, WheelDeltaMode.Pixel, precise: true,
                ScrollPhase.Changed, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                TimeSpan.FromMilliseconds(ts));
            mounted.Window.SendPointer(in wheel);
            session.PumpFrames(1);

            var currentOffset = timeline.ScrollOffsetY;
            var currentMax = timeline.MaxScrollOffsetY;
            var delta = currentOffset - prevOffset;

            Assert.True(
                Math.Abs(currentMax - fullMax) <= 2.0,
                $"Step {step}: MaxScrollOffsetY collapsed or drifted from {fullMax:0.#} to {currentMax:0.#}");
            Assert.True(
                delta <= 1.0 && delta >= -65.0,
                $"Step {step}: Expected smooth -60px step, got delta={delta:+0.#;-0.#} (off={currentOffset:0.#}, prev={prevOffset:0.#})");

            prevOffset = currentOffset;
        }

        ts += 16.0;
        var ended = RawPointerEvent.CreateWheel(
            center, 0f, 0f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Ended, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        mounted.Window.SendPointer(in ended);
        session.PumpFrames(6);

        Assert.True(
            timeline.ScrollOffsetY > 1000.0,
            $"Expected timeline to remain mid-conversation, not jump to top: OffsetY={timeline.ScrollOffsetY:0.#}");
    }

    [Fact]
    public void Timeline_FirstTimeWheelScrollUp_UnmeasuredRows_NeverDropsExtentOrTeleportsToTop()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 30);
        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        var center = new Point(440f, 250f);
        var ts = 100.0;
        var began = RawPointerEvent.CreateWheel(
            center, 0f, 30f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Began, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        mounted.Window.SendPointer(in began);
        session.PumpFrames(1);

        var prevOffset = timeline.ScrollOffsetY;
        var prevMax = timeline.MaxScrollOffsetY;
        for (var step = 1; step <= 80; step++)
        {
            ts += 16.0;
            var wheel = RawPointerEvent.CreateWheel(
                center, 0f, 45f, WheelDeltaMode.Pixel, precise: true,
                ScrollPhase.Changed, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                TimeSpan.FromMilliseconds(ts));
            mounted.Window.SendPointer(in wheel);
            session.PumpFrames(1);

            var currentOffset = timeline.ScrollOffsetY;
            var currentMax = timeline.MaxScrollOffsetY;
            var deltaOffset = currentOffset - prevOffset;
            var deltaMax = currentMax - prevMax;

            // Assistant rows must never shrink below their previous height on re-realization (no -1000px collapse).
            Assert.True(
                deltaMax >= -40.0,
                $"Step {step}: MaxScrollOffsetY dropped sharply by {deltaMax:+0.#;-0.#} (prev={prevMax:0.#}, curr={currentMax:0.#})");
            // Scrolling up by 45px must never trigger a giant negative jump toward the top.
            Assert.True(
                deltaOffset >= -120.0,
                $"Step {step}: ScrollOffsetY jumped sharply upward by {deltaOffset:+0.#;-0.#} (prev={prevOffset:0.#}, curr={currentOffset:0.#})");

            prevOffset = currentOffset;
            prevMax = currentMax;
        }
    }

    [Fact]
    public void Timeline_TogglingSearchBarAndErrorBanner_WhileScrolledUp_PreservesScrollPosition()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(tabView, new Size(960, 620));
        session.PumpFrames(16);

        var repeaterEl = FindFirstByClass(mounted.Root.RootElement, "aw-items-repeater");
        Assert.NotNull(repeaterEl);
        var sc = repeaterEl!.ScrollController;
        Assert.True(sc.MaxOffset.Y > 1000.0);

        // Scroll up into the middle of the conversation.
        var targetY = Math.Round(sc.MaxOffset.Y * 0.5);
        sc.JumpTo(0.0, targetY);
        session.PumpFrames(6);
        var beforeToggleY = sc.OffsetY;
        Assert.True(beforeToggleY > 400.0, $"Expected scrolled-up offset, got {beforeToggleY}");

        // Toggle search bar inside AwAgentTimelineView and error banner inside AwAgentGuiTabView.
        state.IsSearchBarOpen = true;
        state.ErrorBanner = "Transient stderr warning";
        session.PumpFrames(6);

        var repeaterAfter = FindFirstByClass(mounted.Root.RootElement, "aw-items-repeater");
        Assert.NotNull(repeaterAfter);
        Assert.Same(repeaterEl, repeaterAfter);
        Assert.True(
            Math.Abs(repeaterAfter!.ScrollController.OffsetY - beforeToggleY) <= 120.0,
            $"Expected scroll offset preserved across banner/search toggle: before={beforeToggleY:0.#}, after={repeaterAfter.ScrollController.OffsetY:0.#}");
    }

    [Fact]
    public void Timeline_PressAndSelectInsideReplyTallerThanViewport_KeepsScrollPosition()
    {
        using var session = AwTestApp.Fresh();
        var timeline = CreateTimeline(CreateLongConversation(session.Paths.Root, 20));
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);
        ScrollIntoMiddleOfReply(session, mounted, timeline);

        var before = timeline.ScrollOffsetY;
        SendMouse(mounted, RawPointerEventType.Down, 100f, 200f, held: true);
        session.PumpFrames(3);
        Assert.Equal(before, timeline.ScrollOffsetY, 1.0);

        for (var i = 1; i <= 10; i++)
        {
            SendMouse(mounted, RawPointerEventType.Move, 100f + (i * 10f), 200f + (i * 5f), held: true);
            session.PumpFrames(1);
        }

        SendMouse(mounted, RawPointerEventType.Up, 200f, 250f, held: false);
        session.PumpFrames(4);
        Assert.False(string.IsNullOrWhiteSpace(timeline.State.PendingSelectionQuote));
        Assert.Equal(before, timeline.ScrollOffsetY, 1.0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timeline_DragScrollbarThumbUpFromPinnedBottom_IsNotPulledBackToBottom(bool streamingAfterWheelAtEnd)
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var timeline = CreateTimeline(state);
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);
        if (streamingAfterWheelAtEnd)
        {
            var wheel = RawPointerEvent.CreateWheel(
                new Point(440f, 250f), 0f, -60f, WheelDeltaMode.Line, precise: false,
                ScrollPhase.None, ScrollPhase.None, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(50));
            mounted.Window.SendPointer(in wheel);
            session.PumpFrames(4);
            state.Messages[^1].IsStreaming = true;
            state.Messages[^1].MarkdownText += "\n\nstreamed paragraph";
            session.PumpFrames(8);
        }

        Assert.True(timeline.IsPinnedToBottom);

        SendMouse(mounted, RawPointerEventType.Move, 876f, 490f, held: false);
        session.PumpFrames(2);
        SendMouse(mounted, RawPointerEventType.Down, 876f, 490f, held: true);
        session.PumpFrames(1);
        var previous = timeline.ScrollOffsetY;
        for (var i = 1; i <= 10; i++)
        {
            SendMouse(mounted, RawPointerEventType.Move, 876f, 490f - (i * 3f), held: true);
            session.PumpFrames(1);
            Assert.True(
                timeline.ScrollOffsetY < previous - 1.0,
                $"Step {i}: thumb drag did not move the timeline up (off={timeline.ScrollOffsetY:0.#}, prev={previous:0.#})");
            previous = timeline.ScrollOffsetY;
        }

        SendMouse(mounted, RawPointerEventType.Up, 876f, 460f, held: false);
        session.PumpFrames(6);
        Assert.False(timeline.IsPinnedToBottom);
        Assert.Equal(previous, timeline.ScrollOffsetY, 1.0);
    }

    [Fact]
    public void Timeline_StreamingReplyGrows_WhileReadingItScrolledUp_KeepsScrollPosition()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var live = state.Messages[^1];
        live.IsStreaming = true;
        var timeline = CreateTimeline(state);
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);
        ScrollIntoMiddleOfReply(session, mounted, timeline);

        var before = timeline.ScrollOffsetY;
        var maxBefore = timeline.MaxScrollOffsetY;
        for (var i = 0; i < 5; i++)
        {
            live.MarkdownText += $"\n\nstreamed paragraph {i}";
            session.PumpFrames(4);
            Assert.Equal(before, timeline.ScrollOffsetY, 1.0);
        }

        Assert.True(timeline.MaxScrollOffsetY > maxBefore + 50.0, "Expected the streamed text to grow the timeline");
    }

    [Fact]
    public void Timeline_StreamingReplyGrows_WhilePointerHeldAtBottom_WaitsForReleaseThenFollows()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var live = state.Messages[^1];
        live.IsStreaming = true;
        var timeline = CreateTimeline(state);
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        SendMouse(mounted, RawPointerEventType.Down, 100f, 200f, held: true);
        session.PumpFrames(2);
        var before = timeline.ScrollOffsetY;
        for (var i = 0; i < 5; i++)
        {
            live.MarkdownText += $"\n\nstreamed paragraph {i}";
            SendMouse(mounted, RawPointerEventType.Move, 110f + (i * 10f), 205f + (i * 5f), held: true);
            session.PumpFrames(4);
            Assert.Equal(before, timeline.ScrollOffsetY, 1.0);
        }

        SendMouse(mounted, RawPointerEventType.Up, 150f, 225f, held: false);
        session.PumpFrames(8);
        Assert.True(timeline.IsPinnedToBottom);
        Assert.True(timeline.ScrollOffsetY > before + 50.0);
        Assert.Equal(timeline.MaxScrollOffsetY, timeline.ScrollOffsetY, 1.0);
    }

    [Fact]
    public void Timeline_WheelUpIntoUnmeasuredRows_VisibleRowMovesByWheelDeltaEveryFrame()
    {
        using var session = AwTestApp.Fresh();
        var timeline = CreateTimeline(CreateLongConversation(session.Paths.Root, 30));
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        SendTrackpad(mounted, 1f, ScrollPhase.Began);
        session.PumpFrames(2);
        var maxBefore = timeline.MaxScrollOffsetY;
        var tops = RowTops(mounted.Root.RootElement);
        for (var step = 1; step <= 120; step++)
        {
            SendTrackpad(mounted, 60f, ScrollPhase.Changed);
            session.PumpFrames(1);
            var next = RowTops(mounted.Root.RootElement);
            foreach (var (id, top) in next)
            {
                // Rows on screen in both frames must track the wheel exactly, even when rows above them were just measured.
                if (tops.TryGetValue(id, out var old) && old.Top < 500f && old.Bottom > 0f)
                {
                    Assert.True(
                        Math.Abs(top.Top - old.Top - 60f) <= 2f,
                        $"Step {step}: {id} moved {top.Top - old.Top:0.#}px instead of 60px");
                }
            }

            tops = next;
        }

        Assert.True(timeline.MaxScrollOffsetY > maxBefore + 500.0, "Expected unmeasured rows to be measured on the way up");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timeline_JumpToLatest_GlidesToBottomFrameByFrame(bool streaming)
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = CreateLongConversation(session.Paths.Root, 30);
        state.Messages[^1].IsStreaming = streaming;
        var timeline = CreateGlidingTimeline(state, clock, ArcMotionLevel.Full);
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);
        timeline.ScrollToOffset(0.0);
        session.PumpFrames(6);

        ClickJumpToLatest(mounted);
        session.PumpFrames(1);
        Assert.True(timeline.IsGlidingToBottom);
        Assert.True(timeline.MaxScrollOffsetY - timeline.ScrollOffsetY > 300.0, "Expected the glide to start above the end");

        var moves = 0;
        var tops = RowTops(mounted.Root.RootElement);
        for (var frame = 0; frame < 60 && timeline.IsGlidingToBottom; frame++)
        {
            if (streaming && frame % 5 == 0)
            {
                state.Messages[^1].MarkdownText += $"\n\nstreamed paragraph {frame}";
            }

            clock.Advance(TimeSpan.FromMilliseconds(16));
            session.PumpFrames(1);
            var next = RowTops(mounted.Root.RootElement);
            foreach (var (id, rect) in next)
            {
                if (tops.TryGetValue(id, out var old) && old.Top < 500f && old.Bottom > 0f)
                {
                    Assert.True(rect.Top <= old.Top + 1f, $"Frame {frame}: {id} moved back by {rect.Top - old.Top:0.#}px");
                    Assert.True(rect.Top >= old.Top - 250f, $"Frame {frame}: {id} leapt by {old.Top - rect.Top:0.#}px");
                    moves += rect.Top < old.Top - 0.5f ? 1 : 0;
                }
            }

            tops = next;
        }

        Assert.True(moves >= 10, $"Expected a gradual movement, saw {moves} moves");
        session.PumpFrames(8);
        Assert.False(timeline.IsGlidingToBottom);
        Assert.True(timeline.IsPinnedToBottom);
        Assert.Equal(timeline.MaxScrollOffsetY, timeline.ScrollOffsetY, 1.0);
        Assert.Null(FindFirstByClass(mounted.Root.RootElement, "aw-jump-bottom-btn"));
    }

    [Fact]
    public void Timeline_WheelUpDuringJumpToLatest_HandsScrollingBackToUser()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var timeline = CreateGlidingTimeline(CreateLongConversation(session.Paths.Root, 30), clock, ArcMotionLevel.Full);
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);
        timeline.ScrollToOffset(0.0);
        session.PumpFrames(6);
        ClickJumpToLatest(mounted);
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            session.PumpFrames(1);
        }

        Assert.True(timeline.IsGlidingToBottom);
        SendTrackpad(mounted, 40f, ScrollPhase.Began);
        session.PumpFrames(1);
        SendTrackpad(mounted, 0f, ScrollPhase.Ended);
        session.PumpFrames(4);
        var released = timeline.ScrollOffsetY;
        for (var i = 0; i < 40; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(16));
            session.PumpFrames(1);
        }

        Assert.False(timeline.IsGlidingToBottom);
        Assert.False(timeline.IsPinnedToBottom);
        Assert.Equal(released, timeline.ScrollOffsetY, 1.0);
        Assert.NotNull(FindFirstByClass(mounted.Root.RootElement, "aw-jump-bottom-btn"));
    }

    [Fact]
    public void Timeline_JumpToLatest_WithReducedMotion_SnapsAtOnce()
    {
        using var session = AwTestApp.Fresh();
        var timeline = CreateGlidingTimeline(CreateLongConversation(session.Paths.Root, 30), new ManualUIClock(), ArcMotionLevel.Reduced);
        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);
        timeline.ScrollToOffset(0.0);
        session.PumpFrames(6);

        ClickJumpToLatest(mounted);
        Assert.False(timeline.IsGlidingToBottom);
        session.PumpFrames(12);
        Assert.True(timeline.IsPinnedToBottom);
        Assert.Equal(timeline.MaxScrollOffsetY, timeline.ScrollOffsetY, 1.0);
    }

    private double _clock = 100.0;

    private static AwAgentTimelineView CreateGlidingTimeline(AwAgentGuiTabState state, ManualUIClock clock, ArcMotionLevel level) => new()
    {
        State = state,
        MarkdownServices = AwMarkdownServicesFactory.Shared,
        ClockOverride = clock,
        MotionLevelOverride = () => level,
    };

    private void ClickJumpToLatest(AwMountedNodeHandle mounted)
    {
        var button = FindFirstByClass(mounted.Root.RootElement, "aw-jump-bottom-btn");
        Assert.NotNull(button);
        var rect = button.GetBoundingRect();
        var (x, y) = (rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        SendMouse(mounted, RawPointerEventType.Down, x, y, held: true);
        SendMouse(mounted, RawPointerEventType.Up, x, y, held: false);
    }

    private static AwAgentTimelineView CreateTimeline(AwAgentGuiTabState state) => new()
    {
        State = state,
        MarkdownServices = AwMarkdownServicesFactory.Shared,
    };

    private void ScrollIntoMiddleOfReply(AwTestSession session, AwMountedNodeHandle mounted, AwAgentTimelineView timeline)
    {
        SendTrackpad(mounted, 300f, ScrollPhase.Began);
        session.PumpFrames(1);
        SendTrackpad(mounted, 0f, ScrollPhase.Ended);
        session.PumpFrames(10);
        Assert.False(timeline.IsPinnedToBottom);
        var last = RowTops(mounted.Root.RootElement)[timeline.State.Messages[^1].Id];
        Assert.True(last.Top < -50f && last.Bottom > 500f, $"Expected the last reply to cover the viewport, got {last}");
    }

    private void SendTrackpad(AwMountedNodeHandle mounted, float deltaY, ScrollPhase phase)
    {
        _clock += 16.0;
        var wheel = RawPointerEvent.CreateWheel(
            new Point(440f, 250f), 0f, deltaY, WheelDeltaMode.Pixel, precise: true,
            phase, ScrollPhase.None, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(_clock));
        mounted.Window.SendPointer(in wheel);
    }

    private void SendMouse(AwMountedNodeHandle mounted, RawPointerEventType type, float x, float y, bool held)
    {
        _clock += 16.0;
        var changed = type is RawPointerEventType.Down or RawPointerEventType.Up ? PointerButtons.Left : PointerButtons.None;
        var raw = new RawPointerEvent(
            type, PointerType.Mouse, 1, new Point(x, y), changed,
            held ? PointerButtons.Left : PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(_clock));
        mounted.Window.SendPointer(in raw);
    }

    private static Dictionary<string, Rect> RowTops(Element root)
    {
        var rows = new Dictionary<string, Rect>(StringComparer.Ordinal);
        Collect(root);
        return rows;

        void Collect(Element element)
        {
            var id = element.Attributes.FirstOrDefault(a => a.Key == "data-item-id").Value;
            if (id is not null)
            {
                rows[id] = element.BoundingRect;
                return;
            }

            foreach (var child in element.Children)
            {
                Collect(child);
            }
        }
    }

    private static Element? FindFirstByClass(Element el, string cls)
    {
        if (el.HasClass(cls))
        {
            return el;
        }

        foreach (var child in el.Children)
        {
            if (FindFirstByClass(child, cls) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
