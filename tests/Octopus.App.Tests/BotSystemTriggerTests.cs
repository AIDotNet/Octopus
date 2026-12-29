using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotSystemTriggerTests
{
    private const string LookAroundWire =
        "[Octopus scheduled run: look-around]\n"
        + "Look around: check your connected apps, open work items and recent chats for anything new that needs the owner's attention.";

    private const string MemoryMaintenanceWire =
        "[Octopus scheduled run: memory maintenance]\n"
        + "Memory maintenance: tidy up MEMORY.md.";

    private const string EscalatedCustomScheduleWire =
        "[Octopus scheduled run: schedule sched-42 “PR 跟进” | Linked WorkItem #12 “发布检查” (status=working, progress=50%)]\n"
        + "[Follow-up escalation: no progress for 45m]\n"
        + "请检查 PR 评审状态并汇总阻塞点。";

    [Fact]
    public void Envelope_parses_all_system_trigger_kinds_and_ignores_regular_user_prompts()
    {
        var lookAround = BotSystemTriggerEnvelope.TryParse(LookAroundWire);
        Assert.NotNull(lookAround);
        Assert.Equal(BotSystemTriggerKind.LookAround, lookAround.Kind);
        Assert.True(lookAround.CanExpand);
        Assert.False(lookAround.HasEscalation);
        Assert.StartsWith("Look around:", lookAround.Prompt, StringComparison.Ordinal);

        var memory = BotSystemTriggerEnvelope.TryParse(MemoryMaintenanceWire);
        Assert.NotNull(memory);
        Assert.Equal(BotSystemTriggerKind.MemoryMaintenance, memory.Kind);
        Assert.True(memory.CanExpand);
        Assert.Equal("Memory maintenance: tidy up MEMORY.md.", memory.Prompt);

        var custom = BotSystemTriggerEnvelope.TryParse(EscalatedCustomScheduleWire);
        Assert.NotNull(custom);
        Assert.Equal(BotSystemTriggerKind.ScheduledTask, custom.Kind);
        Assert.Equal("sched-42", custom.ScheduleId);
        Assert.Equal("PR 跟进", custom.Title);
        Assert.Equal("#12 “发布检查” (status=working, progress=50%)", custom.LinkedWorkItem);
        Assert.Equal("no progress for 45m", custom.EscalationNotice);
        Assert.True(custom.HasEscalation);
        Assert.True(custom.HasLinkedWorkItem);
        Assert.Equal("请检查 PR 评审状态并汇总阻塞点。", custom.Prompt);

        var compact = BotSystemTriggerEnvelope.TryParse(BotSystemTriggerEnvelope.AutoCompactPrompt);
        Assert.NotNull(compact);
        Assert.Equal(BotSystemTriggerKind.AutoCompact, compact.Kind);
        Assert.False(compact.CanExpand);

        Assert.Null(BotSystemTriggerEnvelope.TryParse("帮我看看今天的日志"));
        Assert.Null(BotSystemTriggerEnvelope.TryParse("/compact"));
    }

    [Fact]
    public void Scheduled_run_renders_as_collapsible_system_trigger_divider_instead_of_user_bubble()
    {
        using var session = AwTestApp.Fresh();
        var item = new AwTimelineMessageItem
        {
            Id = "sched-1",
            Kind = AwTimelineItemKind.User,
            Text = LookAroundWire,
            TimestampText = "10:30",
        };
        var row = new AwAgentTimelineMessageRow
        {
            Item = item,
            OnEditTurn = static _ => { },
            OnReusePrompt = static _ => { },
            OnForkTurn = static _ => { },
        };

        using var mounted = session.MountNode(row, new Size(760, 260));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Assert.Null(Find(root, "data-slot", "timeline-user-message"));
        Assert.Null(Find(root, "data-action", "edit-user-message"));
        Assert.Null(Find(root, "data-action", "reuse-user-message"));
        Assert.Null(Find(root, "data-action", "fork-user-message"));

        var trigger = Find(root, "data-slot", "timeline-system-trigger");
        Assert.NotNull(trigger);
        Assert.Equal("LookAround", trigger.GetAttribute("data-trigger-kind"));
        Assert.Equal("false", trigger.GetAttribute("data-expanded"));
        Assert.Null(Find(root, "data-slot", "timeline-system-trigger-detail"));

        var pill = Find(root, "data-slot", "timeline-system-trigger-pill");
        Assert.NotNull(pill);
        Click(mounted, pill);
        session.PumpFrames(2);

        Assert.Equal("true", Find(root, "data-slot", "timeline-system-trigger")!.GetAttribute("data-expanded"));
        var prompt = Find(root, "data-slot", "timeline-system-trigger-prompt");
        Assert.NotNull(prompt);
        Assert.StartsWith("Look around:", prompt.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("[Octopus scheduled run:", prompt.TextContent, StringComparison.Ordinal);

        Click(mounted, Find(root, "data-slot", "timeline-system-trigger-pill")!);
        session.PumpFrames(2);
        Assert.Null(Find(root, "data-slot", "timeline-system-trigger-detail"));
    }

    [Fact]
    public void Escalated_custom_schedule_shows_workitem_and_escalation_when_expanded_and_autocompact_is_static()
    {
        using var session = AwTestApp.Fresh();
        var customItem = new AwTimelineMessageItem
        {
            Id = "sched-custom",
            Kind = AwTimelineItemKind.User,
            Text = EscalatedCustomScheduleWire,
        };
        using (var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = customItem }, new Size(760, 260)))
        {
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;
            Assert.Null(Find(root, "data-slot", "timeline-user-message"));
            Assert.Contains("PR 跟进", Find(root, "data-slot", "timeline-system-trigger-pill")!.TextContent, StringComparison.Ordinal);

            Click(mounted, Find(root, "data-slot", "timeline-system-trigger-pill")!);
            session.PumpFrames(2);

            Assert.Contains("#12", Find(root, "data-slot", "timeline-system-trigger-workitem")!.TextContent, StringComparison.Ordinal);
            Assert.Contains("no progress for 45m", Find(root, "data-slot", "timeline-system-trigger-escalation")!.TextContent, StringComparison.Ordinal);
            Assert.Equal("请检查 PR 评审状态并汇总阻塞点。", Find(root, "data-slot", "timeline-system-trigger-prompt")!.TextContent);
        }

        var compactItem = new AwTimelineMessageItem
        {
            Id = "sched-compact",
            Kind = AwTimelineItemKind.User,
            Text = BotSystemTriggerEnvelope.AutoCompactPrompt,
        };
        using (var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = compactItem }, new Size(760, 160)))
        {
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;
            Assert.Null(Find(root, "data-slot", "timeline-user-message"));
            var trigger = Find(root, "data-slot", "timeline-system-trigger");
            Assert.NotNull(trigger);
            Assert.Equal("AutoCompact", trigger.GetAttribute("data-trigger-kind"));
            Click(mounted, Find(root, "data-slot", "timeline-system-trigger-pill")!);
            session.PumpFrames(2);
            Assert.Null(Find(root, "data-slot", "timeline-system-trigger-detail"));
        }
    }

    [Fact]
    public void Prompt_toc_excludes_system_triggered_bot_runs()
    {
        var state = new AwAgentGuiTabState();
        state.Messages.Add(new AwTimelineMessageItem { Id = "u1", Kind = AwTimelineItemKind.User, Text = "第一条用户提问" });
        state.Messages.Add(new AwTimelineMessageItem { Id = "s1", Kind = AwTimelineItemKind.User, Text = LookAroundWire });
        state.Messages.Add(new AwTimelineMessageItem { Id = "s2", Kind = AwTimelineItemKind.User, Text = BotSystemTriggerEnvelope.AutoCompactPrompt });
        state.Messages.Add(new AwTimelineMessageItem { Id = "u2", Kind = AwTimelineItemKind.User, Text = "第二条用户提问" });

        state.IsPromptTocOpen = true;

        Assert.Equal(2, state.FilteredPromptEntries.Count);
        Assert.Equal("第一条用户提问", state.FilteredPromptEntries[0].Preview);
        Assert.Equal("第二条用户提问", state.FilteredPromptEntries[1].Preview);
    }

    private static Element? Find(Element root, string attribute, string value)
    {
        if (string.Equals(root.GetAttribute(attribute), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (Find(child, attribute, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void Click(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, pointerId: 1, center,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, pointerId: 1, center,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }
}
