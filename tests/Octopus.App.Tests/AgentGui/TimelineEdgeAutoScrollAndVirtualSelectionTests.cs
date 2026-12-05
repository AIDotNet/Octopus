using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.Remote.Protocol;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Selection;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Unit and headless UI tests for Issue #217 (smooth viewport-edge auto-scroll during drag text selection,
/// distance-scaled velocity, immediate timer cleanup on interior return / release / capture loss,
/// Shift+Click selection extension, and model-backed selection across collapsed/virtualized turns).
/// </summary>
public sealed class TimelineEdgeAutoScrollAndVirtualSelectionTests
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

    private static async Task<(string? PlainText, string? Html)> ReadClipboardDualFormatAsync(Window window)
    {
        var clipboard = window.Clipboard!;
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return (null, null);

        string? plain = null;
        string? html = null;
        var htmlFormat = RichClipboardWriter.GetHtmlFormat(RichClipboardWriter.CurrentPlatform);

        foreach (var item in data.Items)
        {
            if (plain is null && item.Formats.Contains(DataFormat.Text))
            {
                plain = await item.TryGetRawAsync(DataFormat.Text) as string;
            }
            if (html is null && item.Formats.Contains(htmlFormat))
            {
                if (await item.TryGetRawAsync(htmlFormat) is byte[] bytes)
                {
                    html = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                }
            }
        }
        return (plain, html);
    }

    [Fact]
    public void Edge_auto_scroll_velocity_scales_monotonically_near_and_beyond_viewport_edges()
    {
        const double top = 0.0;
        const double bottom = 400.0;

        // Safe interior zone: zero velocity.
        Assert.Equal(0.0, AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(200.0, top, bottom));
        Assert.Equal(0.0, AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(AgentTimelineView.EdgeAutoScrollZonePx, top, bottom));
        Assert.Equal(0.0, AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(bottom - AgentTimelineView.EdgeAutoScrollZonePx, top, bottom));

        // Top edge: negative velocity, faster closer to and past the top edge.
        var topInner = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(30.0, top, bottom);
        var topNearBorder = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(4.0, top, bottom);
        var topOutsideNear = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(-20.0, top, bottom);
        var topOutsideFar = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(-140.0, top, bottom);
        Assert.True(topInner < 0);
        Assert.True(topNearBorder < topInner);
        Assert.True(topOutsideNear < topNearBorder);
        Assert.True(topOutsideFar < topOutsideNear);
        Assert.Equal(-AgentTimelineView.EdgeAutoScrollMaxOutsideSpeedPxPerSec, topOutsideFar, precision: 3);

        // Bottom edge: positive velocity, symmetric and strictly increasing with distance.
        var bottomInner = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(bottom - 30.0, top, bottom);
        var bottomNearBorder = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(bottom - 4.0, top, bottom);
        var bottomOutsideNear = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(bottom + 20.0, top, bottom);
        var bottomOutsideFar = AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(bottom + 140.0, top, bottom);
        Assert.Equal(-topInner, bottomInner, precision: 5);
        Assert.Equal(-topNearBorder, bottomNearBorder, precision: 5);
        Assert.Equal(-topOutsideNear, bottomOutsideNear, precision: 5);
        Assert.Equal(-topOutsideFar, bottomOutsideFar, precision: 5);

        // Degenerate viewport and delta clamping bounds.
        Assert.Equal(0.0, AgentTimelineView.ComputeEdgeScrollVelocityPxPerSec(10.0, 100.0, 100.0));
        Assert.Equal(0.0, AgentTimelineView.ComputeEdgeScrollDelta(500.0, 0.0));
        Assert.Equal(50.0, AgentTimelineView.ComputeEdgeScrollDelta(500.0, 0.5), precision: 5); // dt clamped to 0.1s
    }

    [AvaloniaFact]
    public async Task Drag_selection_near_viewport_edges_auto_scrolls_extends_selection_and_stops_cleanly()
    {
        var items = new ObservableCollection<object>();
        for (var i = 0; i < 10; i++)
        {
            items.Add(new UserTurnItem($"User turn {i:D2}: prompt text for scrolling check."));
            items.Add(CreateAssistantTurn($"a{i}", $"Assistant turn {i:D2}: **formatted** reply line 1.\n\nSecond paragraph for turn {i:D2} with enough height to force scrolling."));
        }

        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = items,
        };
        var window = new Window { Width = 640, Height = 260, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 10);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 200, "Timeline must overflow vertically for auto-scroll test");

            // Scroll to top before starting downward drag.
            scroller.Offset = new Vector(0, 0);
            Pump(window);

            var firstUser = timeline.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.Text == "User turn 00: prompt text for scrolling check.");
            var startPt = firstUser.TranslatePoint(new Point(4, firstUser.Bounds.Height / 2), window)!.Value;

            // Start drag inside turn 0 and move beyond bottom edge of viewport.
            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X + 8, startPt.Y + 6), RawInputModifiers.LeftMouseButton);
            var belowBottomPt = new Point(startPt.X + 20, window.Bounds.Height + 24);
            window.MouseMove(belowBottomPt, RawInputModifiers.LeftMouseButton);
            Pump(window);

            Assert.True(timeline.IsEdgeAutoScrolling);
            Assert.True(timeline.CurrentEdgeAutoScrollVelocity > 0);

            var initialLength = timeline.ReadSelectionPayload()?.PlainText.Length ?? 0;
            var offsetBefore = scroller.Offset.Y;

            // Step auto-scroll downward several ticks and verify offset + selected text both grow continuously.
            for (var step = 0; step < 8; step++)
            {
                timeline.StepEdgeAutoScroll(0.05);
            }
            Pump(window);

            Assert.True(scroller.Offset.Y > offsetBefore + 100, $"Expected downward auto-scroll; before={offsetBefore}, after={scroller.Offset.Y}");
            var expandedPayload = timeline.ReadSelectionPayload();
            Assert.NotNull(expandedPayload);
            Assert.True(expandedPayload.PlainText.Length > initialLength, "Selection should extend continuously as viewport scrolls");
            Assert.Contains("User turn 00:", expandedPayload.PlainText);
            Assert.Contains("Assistant turn 02:", expandedPayload.PlainText);

            // Moving pointer back inside safe interior stops edge auto-scroll immediately.
            window.MouseMove(new Point(startPt.X + 20, window.Bounds.Height / 2), RawInputModifiers.LeftMouseButton);
            Pump(window);
            Assert.False(timeline.IsEdgeAutoScrolling);
            Assert.Equal(0.0, timeline.CurrentEdgeAutoScrollVelocity);

            // Moving pointer above the top edge starts upward auto-scroll.
            window.MouseMove(new Point(startPt.X + 20, -18), RawInputModifiers.LeftMouseButton);
            Pump(window);
            Assert.True(timeline.IsEdgeAutoScrolling);
            Assert.True(timeline.CurrentEdgeAutoScrollVelocity < 0);

            var offsetBeforeUp = scroller.Offset.Y;
            timeline.StepEdgeAutoScroll(0.05);
            timeline.StepEdgeAutoScroll(0.05);
            Pump(window);
            Assert.True(scroller.Offset.Y < offsetBeforeUp, "Expected upward auto-scroll");

            // Releasing mouse stops auto-scroll immediately.
            window.MouseUp(new Point(startPt.X + 20, -18), MouseButton.Left);
            Pump(window);
            Assert.False(timeline.IsEdgeAutoScrolling);
            Assert.Equal(0.0, timeline.CurrentEdgeAutoScrollVelocity);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Pointer_capture_loss_stops_edge_auto_scroll_timer_immediately()
    {
        var items = new ObservableCollection<object>();
        for (var i = 0; i < 8; i++)
        {
            items.Add(new UserTurnItem($"User turn {i:D2}: prompt text for capture-loss check."));
            items.Add(CreateAssistantTurn($"a{i}", $"Assistant turn {i:D2}: body line 1.\n\nSecond paragraph for turn {i:D2}."));
        }

        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = items,
        };
        var window = new Window { Width = 640, Height = 260, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 8);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.Offset = new Vector(0, 0);
            Pump(window);

            var firstUser = timeline.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.Text == "User turn 00: prompt text for capture-loss check.");
            var startPt = firstUser.TranslatePoint(new Point(4, firstUser.Bounds.Height / 2), window)!.Value;
            var belowBottomPt = new Point(startPt.X + 20, window.Bounds.Height + 24);

            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X + 8, startPt.Y + 6), RawInputModifiers.LeftMouseButton);
            window.MouseMove(belowBottomPt, RawInputModifiers.LeftMouseButton);
            Pump(window);
            Assert.True(timeline.IsEdgeAutoScrolling);

            timeline.RaiseEvent(new PointerCaptureLostEventArgs(timeline, new Pointer(1, PointerType.Mouse, isPrimary: true)));
            Pump(window);
            Assert.False(timeline.IsEdgeAutoScrolling);
            Assert.Equal(0.0, timeline.CurrentEdgeAutoScrollVelocity);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Shift_click_extends_selection_from_anchor_in_both_forward_and_backward_directions()
    {
        var items = new ObservableCollection<object>();
        for (var i = 0; i < 4; i++)
        {
            items.Add(new UserTurnItem($"User message #{i}"));
            items.Add(CreateAssistantTurn($"a{i}", $"Assistant reply #{i} with **bold** marker."));
        }

        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = items,
        };
        var window = new Window { Width = 720, Height = 720, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 4);

            var user0 = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "User message #0");
            var user3 = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "User message #3");
            var user1 = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == "User message #1");

            var pt0 = user0.TranslatePoint(new Point(2, user0.Bounds.Height / 2), window)!.Value;
            var pt3End = user3.TranslatePoint(new Point(user3.Bounds.Width - 2, user3.Bounds.Height / 2), window)!.Value;
            var pt1End = user1.TranslatePoint(new Point(user1.Bounds.Width - 2, user1.Bounds.Height / 2), window)!.Value;

            // Click anchor in user0, then Shift+Click in user3 -> covers turns 0, 1, 2, and user3 in order.
            window.MouseDown(pt0, MouseButton.Left);
            window.MouseUp(pt0, MouseButton.Left);
            Pump(window);

            window.MouseDown(pt3End, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(pt3End, MouseButton.Left, RawInputModifiers.Shift);
            Pump(window);

            var forward = timeline.ReadSelectionPayload();
            Assert.NotNull(forward);
            var idx0 = forward.PlainText.IndexOf("User message #0", StringComparison.Ordinal);
            var idxA0 = forward.PlainText.IndexOf("Assistant reply #0", StringComparison.Ordinal);
            var idxU2 = forward.PlainText.IndexOf("User message #2", StringComparison.Ordinal);
            var idxU3 = forward.PlainText.IndexOf("User message #3", StringComparison.Ordinal);
            Assert.True(idx0 >= 0 && idx0 < idxA0 && idxA0 < idxU2 && idxU2 < idxU3, $"Out-of-order or missing text: {forward.PlainText}");

            // Repeated Shift+Click adjusts selection to user1 while preserving original anchor user0.
            window.MouseDown(pt1End, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(pt1End, MouseButton.Left, RawInputModifiers.Shift);
            Pump(window);

            var narrowed = timeline.ReadSelectionPayload();
            Assert.NotNull(narrowed);
            Assert.Contains("User message #0", narrowed.PlainText);
            Assert.Contains("User message #1", narrowed.PlainText);
            Assert.DoesNotContain("User message #3", narrowed.PlainText);

            // Backward Shift+Click: anchor at user3, Shift+Click at user0 -> still produces chronological order!
            window.MouseDown(pt3End, MouseButton.Left);
            window.MouseUp(pt3End, MouseButton.Left);
            Pump(window);

            window.MouseDown(pt0, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(pt0, MouseButton.Left, RawInputModifiers.Shift);
            Pump(window);

            var backward = timeline.ReadSelectionPayload();
            Assert.NotNull(backward);
            Assert.True(
                backward.PlainText.IndexOf("User message #0", StringComparison.Ordinal)
                < backward.PlainText.IndexOf("User message #3", StringComparison.Ordinal));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Selection_survives_turn_collapse_and_virtualization_copying_complete_ordered_text_from_model()
    {
        var items = new ObservableCollection<AgentTimelineItem>();
        var users = new List<UserTurnItem>();
        var assistants = new List<AssistantTurnItem>();

        for (var i = 0; i < 8; i++)
        {
            var u = new UserTurnItem($"Prompt-{i:D2}: alpha beta gamma");
            var a = CreateAssistantTurn($"a{i}", $"Reply-{i:D2} with **strong-{i:D2}** content.");
            users.Add(u);
            assistants.Add(a);
            items.Add(u);
            items.Add(a);
        }

        // Only the last 2 completed turns (6 and 7) stay expanded; turns 0..5 are collapsed (#98)!
        var timeline = new AgentTimelineView
        {
            RecentExpandedTurnCount = 2,
            AutoCollapseHistoricalTurns = true,
            ItemsSource = items,
        };
        var window = new Window { Width = 760, Height = 640, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 2);
            Assert.Equal(6, timeline.CollapsedTurnCount);

            // 1. Expand turn 1, click an anchor inside turn 1's user bubble, then collapse turn 1 again (container recycled!).
            Assert.True(timeline.ExpandTurn(1));
            Pump(window);
            var user1Block = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == users[1].VisibleText);
            var user1Pt = user1Block.TranslatePoint(new Point(4, user1Block.Bounds.Height / 2), window)!.Value;
            window.MouseDown(user1Pt, MouseButton.Left);
            window.MouseUp(user1Pt, MouseButton.Left);
            Pump(window);

            // Collapse turn 1 back so turns 1..5 have ZERO realized text/markdown controls in the visual tree.
            Assert.True(timeline.CollapseTurn(1));
            Pump(window);
            Assert.DoesNotContain(users[1], timeline.VisibleItems);
            Assert.DoesNotContain(assistants[3], timeline.VisibleItems);

            // Shift+Click in realized turn 7's user bubble -> anchor from collapsed turn 1 MUST still work!
            var user7Block = timeline.GetVisualDescendants().OfType<SelectableTextBlock>().First(t => t.Text == users[7].VisibleText);
            var user7EndPt = user7Block.TranslatePoint(new Point(user7Block.Bounds.Width - 2, user7Block.Bounds.Height / 2), window)!.Value;
            window.MouseDown(user7EndPt, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(user7EndPt, MouseButton.Left, RawInputModifiers.Shift);
            Pump(window);

            Assert.True(await timeline.CopySelectionAsync());
            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.NotNull(plain);
            Assert.NotNull(html);

            // Verify EVERY intermediate collapsed turn (1..6) and turn 7 appear in exact chronological order with no lost text!
            var lastPos = -1;
            foreach (var expected in new[]
            {
                "alpha beta gamma",
                "Reply-01 with **strong-01** content.",
                "Prompt-02: alpha beta gamma",
                "Reply-03 with **strong-03** content.",
                "Prompt-04: alpha beta gamma",
                "Reply-05 with **strong-05** content.",
                "Prompt-06: alpha beta gamma",
                "Reply-06 with **strong-06** content.",
                "Prompt-07: alpha beta gamma",
            })
            {
                var pos = plain.IndexOf(expected, StringComparison.Ordinal);
                Assert.True(pos > lastPos, $"Expected '{expected}' after index {lastPos}, got {pos}. Full text:\n{plain}");
                lastPos = pos;
            }
            Assert.Contains("<strong>strong-03</strong>", html);
            Assert.DoesNotContain("Prompt-00:", plain);

            // 2. Also verify partial slice starting inside a collapsed/unrealized MarkdownBlockViewModel!
            var startMdVm = assistants[2].Segments.OfType<MarkdownSegment>().Single().Block;
            var endMdVm = assistants[6].Segments.OfType<MarkdownSegment>().Single().Block;
            var parsedStart = MarkdownParser.Parse(startMdVm.Text, MarkdownProfile.Default);
            var startPara = Assert.IsType<ParagraphBlock>(parsedStart[0]);
            var startOffset = startPara.Content.Text.IndexOf("strong-02", StringComparison.Ordinal);
            var parsedEnd = MarkdownParser.Parse(endMdVm.Text, MarkdownProfile.Default);
            var endPara = Assert.IsType<ParagraphBlock>(parsedEnd[0]);
            var endOffset = endPara.Content.Text.IndexOf(" content", StringComparison.Ordinal);

            Assert.True(timeline.SelectModelRange(
                startMdVm,
                AgentTimelineView.TimelineTargetKind.MarkdownBlock,
                0,
                new TextPoint(0, startPara.Key, 0, startOffset),
                endMdVm,
                AgentTimelineView.TimelineTargetKind.MarkdownBlock,
                0,
                new TextPoint(0, endPara.Key, 0, endOffset)));

            var slicedPayload = timeline.ReadSelectionPayload();
            Assert.NotNull(slicedPayload);
            Assert.StartsWith("**strong-02** content.", slicedPayload.PlainText);
            Assert.Contains("Prompt-04: alpha beta gamma", slicedPayload.PlainText);
            Assert.Contains("Reply-05 with **strong-05** content.", slicedPayload.PlainText);
            Assert.EndsWith("Reply-06 with **strong-06**", slicedPayload.PlainText);
            Assert.DoesNotContain("Reply-02 with", slicedPayload.PlainText);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Cross_message_drag_from_external_focus_focuses_timeline_so_real_copy_shortcut_works()
    {
        var userTurn = new UserTurnItem("External focus user line");
        using var assistant = CreateAssistantTurn("a1", "External focus **assistant** line");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn, assistant },
        };
        var externalInput = new TextBox { Text = "composer draft", Height = 32 };
        var host = new DockPanel();
        DockPanel.SetDock(externalInput, Dock.Bottom);
        host.Children.Add(externalInput);
        host.Children.Add(timeline);

        var window = new Window { Width = 720, Height = 520, Content = host };
        window.Show();
        try
        {
            var mdView = timeline.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 1);
            mdView = timeline.GetVisualDescendants().OfType<MarkdownView>().Single();
            var userBlock = timeline.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.Text == "External focus user line");

            // Focus starts in an external TextBox (composer), NOT inside AgentTimelineView.
            externalInput.Focus();
            Pump(window);
            Assert.True(externalInput.IsFocused);
            Assert.False(timeline.IsFocused);

            var startPt = userBlock.TranslatePoint(new Point(4, userBlock.Bounds.Height / 2), window)!.Value;
            var endPt = mdView.TranslatePoint(new Point(mdView.Bounds.Width - 4, mdView.Bounds.Height - 2), window)!.Value;

            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X + 10, startPt.Y + 2), RawInputModifiers.LeftMouseButton);
            window.MouseMove(endPt, RawInputModifiers.LeftMouseButton);
            window.MouseUp(endPt, MouseButton.Left);
            Pump(window);

            // Real mouse-release routing MUST transfer focus to timeline so Cmd/Ctrl+C copies the selection instead of TextBox!
            Assert.True(timeline.IsFocused, "AgentTimelineView should receive focus after cross-message drag release");

            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.C, modifier.ToRawInputModifiers());
            Pump(window);

            var (plain, html) = await ReadClipboardDualFormatAsync(window);
            Assert.NotNull(plain);
            Assert.Contains("focus user line", plain);
            Assert.Contains("assistant", plain);
            Assert.DoesNotContain("composer draft", plain);
            Assert.NotNull(html);
            Assert.Contains("<strong>assistant</strong>", html);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Preceding_control_fallback_under_collapsed_history_does_not_select_collapsed_turns()
    {
        var items = new ObservableCollection<AgentTimelineItem>();
        for (var i = 0; i < 4; i++)
        {
            items.Add(new UserTurnItem($"CollapsedTurn-{i:D2}"));
            items.Add(CreateAssistantTurn($"c{i}", $"CollapsedReply-{i:D2}"));
        }

        // Latest turn (turn 4) starts with a collapsed collab signal (zero visible SelectableTextBlock),
        // so its expanded tool output (ControlFallback) is the VERY FIRST realized selectable control in the visual tree!
        items.Add(new UserTurnItem("[Octopus Collab Reply · Thread #t1] done"));
        var recentAssistant = new AssistantTurnItem("claude", "Claude", isReplay: false);
        recentAssistant.UpsertToolCall(new Octopus.Acp.Protocol.AcpToolCallUpdate
        {
            ToolCallId = "tc-latest",
            Kind = "execute",
            Command = "echo recent_tool",
            Status = "completed",
            Stdout = "RECENT_TOOL_STDOUT",
        });
        recentAssistant.AppendMessage("Recent visible **answer** line");
        recentAssistant.Complete(showDuration: false);
        recentAssistant.IsWorkExpanded = true;
        recentAssistant.WorkSteps.Single(s => s.IsTool).IsExpanded = true;
        items.Add(recentAssistant);

        var timeline = new AgentTimelineView
        {
            RecentExpandedTurnCount = 1,
            AutoCollapseHistoricalTurns = true,
            ItemsSource = items,
        };
        var window = new Window { Width = 760, Height = 640, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 1);
            Assert.Equal(4, timeline.CollapsedTurnCount);

            var toolStdout = timeline.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.Text == "RECENT_TOOL_STDOUT");
            var mdView = timeline.GetVisualDescendants().OfType<MarkdownView>().Single();

            var startPt = toolStdout.TranslatePoint(new Point(4, toolStdout.Bounds.Height / 2), window)!.Value;
            var endPt = mdView.TranslatePoint(new Point(mdView.Bounds.Width - 4, mdView.Bounds.Height / 2), window)!.Value;

            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X + 8, startPt.Y + 4), RawInputModifiers.LeftMouseButton);
            window.MouseMove(endPt, RawInputModifiers.LeftMouseButton);
            window.MouseUp(endPt, MouseButton.Left);
            Pump(window);

            var payload = timeline.ReadSelectionPayload();
            Assert.NotNull(payload);
            Assert.Contains("TOOL_STDOUT", payload.PlainText);
            Assert.Contains("answer", payload.PlainText);
            Assert.DoesNotContain("CollapsedTurn-00", payload.PlainText);
            Assert.DoesNotContain("CollapsedReply-03", payload.PlainText);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Dragging_near_bottom_edge_when_already_at_bottom_does_not_start_idle_auto_scroll_timer()
    {
        var items = new ObservableCollection<object>();
        for (var i = 0; i < 8; i++)
        {
            items.Add(new UserTurnItem($"Bottom check user {i:D2}"));
            items.Add(CreateAssistantTurn($"b{i}", $"Bottom check reply {i:D2}\n\nExtra spacing paragraph {i:D2}."));
        }

        var timeline = new AgentTimelineView
        {
            AutoCollapseHistoricalTurns = false,
            ItemsSource = items,
        };
        var window = new Window { Width = 640, Height = 260, Content = timeline };
        window.Show();
        try
        {
            await WaitForAllVisibleMarkdownReadyAsync(window, timeline, expectedCount: 8);
            var scroller = timeline.GetVisualDescendants().OfType<ScrollArea>().First();
            scroller.ScrollToEnd();
            Pump(window);

            var lastUser = timeline.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.Text == "Bottom check user 07");
            var startPt = lastUser.TranslatePoint(new Point(4, lastUser.Bounds.Height / 2), window)!.Value;
            var bottomEdgePt = new Point(startPt.X + 40, window.Bounds.Height - 6);

            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(new Point(startPt.X + 10, startPt.Y), RawInputModifiers.LeftMouseButton);
            window.MouseMove(bottomEdgePt, RawInputModifiers.LeftMouseButton);
            Pump(window);

            Assert.False(timeline.IsEdgeAutoScrolling, "Already at bottom: edge auto-scroll timer must not spin idly");
            Assert.Equal(0.0, timeline.CurrentEdgeAutoScrollVelocity);

            window.MouseUp(bottomEdgePt, MouseButton.Left);
            Pump(window);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Collapsed_long_user_turn_tail_selection_slices_full_prompt_text_past_preview_ellipsis()
    {
        var longPrompt = "PREFIX-START " + string.Join("\n", Enumerable.Range(0, 60).Select(i => $"Long user line {i:D2}: " + new string('k', 35))) + " FINAL-SUFFIX-END";
        var userTurn = new UserTurnItem(longPrompt);
        Assert.True(userTurn.VisibleText.Length < userTurn.DisplayText.Length);
        Assert.EndsWith("\n…", userTurn.VisibleText);

        var assistant = CreateAssistantTurn("a-tail", "Assistant answer after long prompt");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { userTurn, assistant },
        };
        var window = new Window { Width = 720, Height = 500, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var mdVm = assistant.Segments.OfType<MarkdownSegment>().Single().Block;
            var startOffset = "PREFIX-".Length; // Before the "\n…" preview cut!

            Assert.True(timeline.SelectModelRange(
                userTurn,
                AgentTimelineView.TimelineTargetKind.UserText,
                startOffset,
                null,
                mdVm,
                AgentTimelineView.TimelineTargetKind.MarkdownBlock,
                0,
                null));

            var payload = timeline.ReadSelectionPayload();
            Assert.NotNull(payload);
            Assert.StartsWith("START ", payload.PlainText);
            Assert.Contains("FINAL-SUFFIX-END", payload.PlainText);
            Assert.DoesNotContain("\n…\n", payload.PlainText);
            Assert.Contains("Assistant answer after long prompt", payload.PlainText);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
