using System.Text.Json;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PlanPreviewPopupTests
{
    [Fact]
    public async Task ExitPlanMode_approval_auto_opens_plan_preview_modal_and_approving_closes_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        using var bridge = new AwAgentTurnBridge(state);

        var request = new AcpPermissionRequest
        {
            RequestId = "req-plan-auto",
            SessionId = "sess-1",
            IsPlanApproval = true,
            PlanMarkdown = "## Implementation Plan\n\n1. Update parser\n2. Auto-open preview modal",
            ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-plan-1", Name = "ExitPlanMode", Title = "Exit Plan Mode" },
            Options =
            [
                new AcpPermissionOption { OptionId = "allow-plan", Name = "Approve", Kind = "allow_once" },
                new AcpPermissionOption { OptionId = "reject-plan", Name = "Reject", Kind = "reject_once" },
            ],
        };

        var decisionTask = bridge.HandlePermissionRequestAsync(request, ct);

        Assert.True(SpinWait.SpinUntil(() => state.IsPlanPreviewModalOpen, TimeSpan.FromSeconds(5)));
        Assert.Equal(request.PlanMarkdown, state.ExpandedPlanMarkdown);
        Assert.NotNull(state.ExpandedPlanApproval);
        var card = state.ExpandedPlanApproval!;
        Assert.Equal(AwApprovalKind.Plan, card.Kind);
        Assert.Equal(request.PlanMarkdown, card.PlanMarkdown);
        Assert.False(card.IsResolved);

        Assert.True(bridge.TryApprove("req-plan-auto"));
        var chosen = await decisionTask;
        Assert.Equal("allow-plan", chosen);
        Assert.True(card.IsResolved);
        Assert.False(state.IsPlanPreviewModalOpen);
        Assert.Null(state.ExpandedPlanApproval);
    }

    [Fact]
    public async Task ExitPlanMode_approval_reads_plan_markdown_from_tool_location_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-plan-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var planFile = Path.Combine(tempDir, "plan.md");
        const string expectedMarkdown = "# Gemini Plan\n\n- Inspect codebase\n- Apply fix\n- Verify tests";
        await File.WriteAllTextAsync(planFile, expectedMarkdown, ct);

        try
        {
            var state = new AwAgentGuiTabState { AgentId = "gemini", AgentName = "Gemini CLI" };
            using var bridge = new AwAgentTurnBridge(state);

            var request = new AcpPermissionRequest
            {
                RequestId = "req-plan-file",
                SessionId = "sess-gemini",
                IsPlanApproval = true,
                PlanMarkdown = null,
                ToolCall = new AcpToolCallUpdate
                {
                    ToolCallId = "tc-gemini-exit",
                    Name = "exit_plan_mode",
                    WorkflowAction = "exit_plan",
                    Locations = [new AcpToolLocation { Path = planFile }],
                },
                Options =
                [
                    new AcpPermissionOption { OptionId = "yes", Name = "Approve", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "no", Name = "Reject", Kind = "reject_once" },
                ],
            };

            var decisionTask = bridge.HandlePermissionRequestAsync(request, ct);

            Assert.True(SpinWait.SpinUntil(() => state.IsPlanPreviewModalOpen, TimeSpan.FromSeconds(5)));
            Assert.Equal(expectedMarkdown, state.ExpandedPlanMarkdown);
            Assert.NotNull(state.ExpandedPlanApproval);
            Assert.Equal(expectedMarkdown, state.ExpandedPlanApproval!.PlanMarkdown);

            Assert.True(bridge.TryReject("req-plan-file"));
            Assert.Equal("no", await decisionTask);
            Assert.False(state.IsPlanPreviewModalOpen);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Live_plan_event_and_exit_plan_tool_call_auto_open_preview_while_replay_and_duplicates_do_not()
    {
        var state = new AwAgentGuiTabState { AgentId = "cursor", AgentName = "Cursor" };
        using var bridge = new AwAgentTurnBridge(state);

        // Replay plan event must not pop up the modal.
        bridge.EnqueueEvent(new AcpPlanEvent([], "## Old Replayed Plan") { IsReplay = true });
        Assert.False(state.IsPlanPreviewModalOpen);

        // Live plan event with markdown pops up the preview modal.
        bridge.BeginUserTurn("Design refactor");
        bridge.EnqueueEvent(new AcpPlanEvent([], "## Cursor Live Plan\n\n1. Step A\n2. Step B"));
        Assert.True(state.IsPlanPreviewModalOpen);
        Assert.Equal("## Cursor Live Plan\n\n1. Step A\n2. Step B", state.ExpandedPlanMarkdown);
        Assert.Null(state.ExpandedPlanApproval);

        // Dismissing the modal and receiving the same plan event again must not re-open it.
        state.ClosePlanPreview();
        Assert.False(state.IsPlanPreviewModalOpen);
        bridge.EnqueueEvent(new AcpPlanEvent([], "## Cursor Live Plan\n\n1. Step A\n2. Step B"));
        Assert.False(state.IsPlanPreviewModalOpen);

        // A live exit_plan tool call with new markdown pops up the preview once per ToolCallId.
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-exit-1",
            Name = "ExitPlanMode",
            WorkflowAction = "exit_plan",
            Status = "completed",
            PlanMarkdown = "## Finalized Plan\n\n- Ready to run",
        }));
        Assert.True(state.IsPlanPreviewModalOpen);
        Assert.Equal("## Finalized Plan\n\n- Ready to run", state.ExpandedPlanMarkdown);

        state.ClosePlanPreview();
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-exit-1",
            Name = "ExitPlanMode",
            WorkflowAction = "exit_plan",
            Status = "completed",
            PlanMarkdown = "## Finalized Plan\n\n- Ready to run",
        }));
        Assert.False(state.IsPlanPreviewModalOpen);
    }

    [Fact]
    public void Parser_extracts_planFilePath_for_exit_plan_tool_calls()
    {
        using var doc = JsonDocument.Parse("""
            {
              "toolCallId": "tc-1",
              "title": "ExitPlanMode",
              "name": "ExitPlanMode",
              "rawInput": { "planFilePath": "/tmp/claude/plan-123.md" }
            }
            """);
        var parsed = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, new GenericAcpDialect());
        Assert.NotNull(parsed);
        Assert.Equal("exit_plan", parsed!.WorkflowAction);
        Assert.Contains(parsed.Locations, static l => l.Path == "/tmp/claude/plan-123.md");
    }

    [Fact]
    public void TabView_plan_preview_modal_renders_on_external_state_change_and_supports_approve_and_revisions()
    {
        using var session = AwTestApp.Fresh();

        var approved = false;
        var card = new AwApprovalCardState
        {
            Id = "plan-ui-1",
            Kind = AwApprovalKind.Plan,
            Title = "执行计划",
            PlanMarkdown = "## Plan\n\n1. Build feature\n2. Ship tests",
            OnApprove = c =>
            {
                approved = true;
                c.IsResolved = true;
                c.ResolutionText = "Done";
            },
        };
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-plan-1",
            Kind = AwTimelineItemKind.Approval,
            Approval = card,
        });

        var view = new AwAgentGuiTabView { State = state };
        using var mounted = session.MountNode(view, new Size(960, 720));
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-plan-preview-modal"));

        // External state change (as invoked by AwAgentTurnBridge) must immediately render the modal.
        state.OpenPlanPreview(card.Title, card.PlanMarkdown, card);
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-plan-preview-modal"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "plan-preview-actions"));

        // Toggling revision opens the revision input box inside the modal.
        var reviseToggle = FindBySlot(mounted.Root.RootElement, "plan-preview-revise-toggle");
        Assert.NotNull(reviseToggle);
        ClickElement(mounted, reviseToggle!);
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "plan-preview-revise-box"));

        // Approving from inside the modal resolves the card and closes the modal.
        var approveBtn = FindBySlot(mounted.Root.RootElement, "plan-preview-approve");
        Assert.NotNull(approveBtn);
        ClickElement(mounted, approveBtn!);
        session.PumpFrames(2);
        Assert.True(approved);
        Assert.True(card.IsResolved);
        Assert.False(state.IsPlanPreviewModalOpen);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-plan-preview-modal"));

        // Even after resolution, the resolved Plan card header exposes an expand button to re-open preview.
        var headerExpand = FindBySlot(mounted.Root.RootElement, "approval-plan-expand-header");
        Assert.NotNull(headerExpand);
        ClickElement(mounted, headerExpand!);
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-plan-preview-modal"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "plan-preview-actions"));
    }

    [Fact]
    public void ConversationAdapter_live_plan_approval_maps_to_plan_card_and_auto_opens_and_closes_preview()
    {
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        var endpoint = new AwDisconnectedConversationEndpoint("item-plan-remote");
        using var adapter = new AwConversationAdapter(state, endpoint);

        // Initial snapshot with an existing pending plan should not auto-pop a stale modal.
        adapter.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "item-plan-remote",
            Sequence = 1,
            State = AcpStates.Waiting,
            Entries =
            [
                new AcpEntryMessage
                {
                    Id = "e-snap-plan",
                    Kind = AcpEntryKinds.Permission,
                    Permission = new AcpPermissionMessage
                    {
                        Title = "Approve plan",
                        Detail = "## Snapshot Plan",
                        Options = [new AcpOptionMessage { Id = "allow", Label = "Approve", Detail = "allow_once" }],
                    },
                },
            ],
        });
        Assert.False(state.IsPlanPreviewModalOpen);
        var snapCard = Assert.Single(state.Messages).Approval;
        Assert.NotNull(snapCard);
        Assert.Equal(AwApprovalKind.Plan, snapCard!.Kind);
        Assert.Equal("## Snapshot Plan", snapCard.PlanMarkdown);

        // A live plan approval upsert auto-opens the plan preview modal.
        adapter.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-plan-remote",
            Sequence = 2,
            State = AcpStates.Waiting,
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "e-live-plan",
                    Kind = AcpEntryKinds.Permission,
                    Permission = new AcpPermissionMessage
                    {
                        Title = "Approve plan",
                        Detail = "## Live Remote Plan\n\n1. Update API",
                        Options =
                        [
                            new AcpOptionMessage { Id = "allow", Label = "Approve", Detail = "allow_once" },
                            new AcpOptionMessage { Id = "reject", Label = "Reject", Detail = "reject_once" },
                        ],
                    },
                },
            ],
        });
        Assert.True(state.IsPlanPreviewModalOpen);
        Assert.Equal("## Live Remote Plan\n\n1. Update API", state.ExpandedPlanMarkdown);
        Assert.NotNull(state.ExpandedPlanApproval);

        // Resolving the plan approval via update closes the modal automatically.
        adapter.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-plan-remote",
            Sequence = 3,
            State = AcpStates.Working,
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "e-live-plan",
                    Kind = AcpEntryKinds.Permission,
                    Permission = new AcpPermissionMessage
                    {
                        Title = "Approve plan",
                        Detail = "## Live Remote Plan\n\n1. Update API",
                        IsResolved = true,
                        ResolvedSummary = "Approve",
                        Options = [],
                    },
                },
            ],
        });
        Assert.False(state.IsPlanPreviewModalOpen);
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static void ClickElement(AwMountedNodeHandle mounted, Element target)
    {
        var rect = target.GetBoundingRect();
        var pt = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            pt,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            pt,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in up);
    }
}
