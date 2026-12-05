using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;
using StreamMark.Avalonia;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Headless UI regression tests for Issue #246 (dragging the vertical scrollbar thumb in AgentTimelineView
/// must track the pointer proportionally instead of losing pointer capture to timeline drag selection).
/// </summary>
public sealed class TimelineScrollbarDragTests
{
    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
    }

    private static AssistantTurnItem CreateAssistantTurn(string id, string markdown)
    {
        var turn = new AssistantTurnItem("opencode", "OpenCode", isReplay: false);
        turn.SyncFromRemote(new AcpEntryMessage
        {
            Id = id,
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = false,
            Blocks = [new AcpBlockMessage { Id = $"{id}-md", Kind = AcpBlockKinds.Markdown, Text = markdown, IsStreaming = false }],
        });
        return turn;
    }

    private static ObservableCollection<object> CreateOverflowingItems(int count = 12)
    {
        var items = new ObservableCollection<object>();
        for (var i = 0; i < count; i++)
        {
            items.Add(new UserTurnItem($"User turn {i:D2}: prompt text for scrollbar drag verification."));
            items.Add(CreateAssistantTurn($"a{i}", $"Assistant turn {i:D2}: paragraph 1.\n\nParagraph 2 with enough content to overflow the viewport vertically."));
        }
        return items;
    }

    private static async Task WaitForAllVisibleMarkdownReadyAsync(Window window, AgentTimelineView timeline, int expectedCount)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Pump(window);
            var views = timeline.GetVisualDescendants().OfType<MarkdownView>().ToList();
            if (views.Count >= expectedCount && views.All(v => v.Snapshot is { Count: > 0 } && v.Bounds.Height > 0))
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, $"Expected {expectedCount} ready MarkdownViews, found {views.Count}");
            await Task.Delay(20);
        }
    }

    [AvaloniaFact]
    public async Task Dragging_vertical_scrollbar_thumb_tracks_pointer_and_survives_horizontal_drift()
    {
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = CreateOverflowingItems(),
        };
        var window = new Window { Width = 640, Height = 280, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 12);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            var maxOffsetY = scroller.Extent.Height - scroller.Viewport.Height;
            Assert.True(maxOffsetY > 300, $"Expected overflowing timeline, maxOffsetY={maxOffsetY}");

            scroller.Offset = new Vector(0, 0);
            Pump(window);

            var verticalTrack = scroller.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.Name == "PART_VerticalTrack");
            Assert.True(verticalTrack.IsVisible, "Vertical scrollbar track must be visible when overflowing");
            Assert.True(verticalTrack.Bounds.Height > 40);

            // At Offset.Y == 0, the thumb sits at the top of PART_VerticalTrack (min thumb length is 28px).
            var thumbStart = verticalTrack.TranslatePoint(new Point(verticalTrack.Bounds.Width / 2, 10), window)!.Value;

            window.MouseDown(thumbStart, MouseButton.Left);
            Pump(window);

            // Drag downward by 60px (well beyond CrossDragThreshold = 4px).
            var dragMid = new Point(thumbStart.X, thumbStart.Y + 60);
            window.MouseMove(dragMid, RawInputModifiers.LeftMouseButton);
            Pump(window);

            var offsetAtMid = scroller.Offset.Y;
            Assert.True(offsetAtMid > 100, $"Expected thumb drag to scroll downward proportionally, got offset={offsetAtMid}");
            Assert.False(timeline.HasActiveModelSelection, "Dragging scrollbar thumb must not start timeline text selection");
            Assert.False(timeline.IsEdgeAutoScrolling, "Dragging scrollbar thumb must not trigger edge auto-scroll");

            // Drift 120px horizontally off the scrollbar while continuing downward: thumb must keep tracking.
            var dragDrifted = new Point(thumbStart.X - 120, thumbStart.Y + 120);
            window.MouseMove(dragDrifted, RawInputModifiers.LeftMouseButton);
            Pump(window);

            var offsetAtDrifted = scroller.Offset.Y;
            Assert.True(offsetAtDrifted > offsetAtMid + 50, $"Expected thumb drag to keep following pointer after horizontal drift: mid={offsetAtMid}, drifted={offsetAtDrifted}");
            Assert.False(timeline.HasActiveModelSelection);

            // Drag back upward while still horizontally drifted.
            var dragBackUp = new Point(thumbStart.X - 120, thumbStart.Y + 30);
            window.MouseMove(dragBackUp, RawInputModifiers.LeftMouseButton);
            Pump(window);

            var offsetBackUp = scroller.Offset.Y;
            Assert.True(offsetBackUp < offsetAtMid, $"Expected upward thumb drag to scroll back up: backUp={offsetBackUp}, mid={offsetAtMid}");

            window.MouseUp(dragBackUp, MouseButton.Left);
            Pump(window);

            // Moving after release must not move scroll offset.
            var offsetAfterRelease = scroller.Offset.Y;
            window.MouseMove(new Point(thumbStart.X - 120, thumbStart.Y + 180));
            Pump(window);
            Assert.Equal(offsetAfterRelease, scroller.Offset.Y, precision: 2);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Dragging_scrollbar_thumb_up_from_bottom_unpins_and_does_not_open_selection_bar()
    {
        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = CreateOverflowingItems(),
            QuoteSelectionCommand = new RelayCommand<string?>(_ => { }),
        };
        var window = new Window { Width = 640, Height = 280, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 12);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.ScrollToEnd();
            Pump(window);

            var maxOffsetY = scroller.Extent.Height - scroller.Viewport.Height;
            Assert.True(maxOffsetY > 300);
            Assert.True(timeline.IsPinnedToBottom);

            // Seed an existing selection in a user bubble so releasing on the scrollbar would show SelectionBar if unguarded.
            var anyUserText = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => !string.IsNullOrEmpty(t.Text));
            anyUserText.SelectionStart = 0;
            anyUserText.SelectionEnd = 5;

            var verticalTrack = scroller.GetVisualDescendants()
                .OfType<Control>()
                .First(c => c.Name == "PART_VerticalTrack");
            // At Offset.Y == maxOffsetY, the thumb sits at the bottom of PART_VerticalTrack.
            var thumbBottom = verticalTrack.TranslatePoint(
                new Point(verticalTrack.Bounds.Width / 2, verticalTrack.Bounds.Height - 10), window)!.Value;

            window.MouseDown(thumbBottom, MouseButton.Left);
            Pump(window);

            var dragUp = new Point(thumbBottom.X, thumbBottom.Y - 100);
            window.MouseMove(dragUp, RawInputModifiers.LeftMouseButton);
            Pump(window);

            Assert.True(scroller.Offset.Y < maxOffsetY - 150, $"Expected upward thumb drag from bottom to scroll up: offset={scroller.Offset.Y}, max={maxOffsetY}");
            Assert.False(timeline.IsPinnedToBottom);

            window.MouseUp(dragUp, MouseButton.Left);
            Pump(window);

            var selectionBar = timeline.FindControl<Border>("SelectionBar")!;
            Assert.False(selectionBar.IsVisible, "Releasing a scrollbar thumb drag must not show the floating selection bar");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
