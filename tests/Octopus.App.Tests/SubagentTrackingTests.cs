using System.Text.Json;
using AwAUI;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>What an agent session reports about its subagents, down to the activity tray (ported from the Avalonia tests).</summary>
public sealed class SubagentTrackingTests
{
    private static readonly AcpDialectRegistry Dialects = new();

    [Fact]
    public void Reply_before_registration_binds_to_the_later_announcement_without_swallowing_a_shorter_answer()
    {
        const string child = "root:subagent:one";
        var (state, bridge) = Start("codex", "root");
        using var _ = bridge;
        bridge.BeginUserTurn("review");
        bridge.EnqueueEvent(Reply("first", child, "Not Done."));
        bridge.EnqueueEvent(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate { ChildSessionId = child, Title = "Tests", State = "completed" }));
        bridge.EnqueueEvent(Reply("next", child, "Done."));
        bridge.EnqueueEvent(Reply("echo", null, "Done."));

        var row = Assert.Single(state.ActivityTray.Subagents);
        Assert.Equal("Tests", row.DisplayTitle);
        Assert.True(row.IsDone);
        Assert.Equal("Not Done.\n\nDone.", row.Summary);
        Assert.DoesNotContain(state.Messages, static m => m.Kind == AwTimelineItemKind.System);
    }

    [Fact]
    public void Senderless_delivery_matches_a_whole_child_answer_but_not_an_unrelated_root_note()
    {
        var (state, bridge) = Start("codex", "root");
        using var _ = bridge;
        bridge.BeginUserTurn("review");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Files checked.", "answer") { SessionId = "root:subagent:one" });
        bridge.EnqueueEvent(Reply("echo", null, "Files checked."));
        bridge.EnqueueEvent(Reply("note", null, "checked."));

        Assert.Equal("Files checked.", Assert.Single(state.ActivityTray.Subagents).Summary);
        Assert.Equal("checked.", Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.System).Text);
    }

    [Fact]
    public void Interleaved_session_message_chunks_follow_their_headers_and_do_not_cross_sessions()
    {
        var (state, bridge) = Start("codex", "root");
        using var _ = bridge;
        bridge.BeginUserTurn("review");
        bridge.EnqueueEvent(Reply("a", "root:subagent:one", null));
        bridge.EnqueueEvent(Reply("b", "root:subagent:two", null));
        bridge.EnqueueEvent(new AcpSessionMessageEvent(new AcpSessionMessageUpdate
        {
            MessageId = "prompt",
            SenderSessionId = "root",
            RecipientSessionId = "root:subagent:two",
        })
        { SessionId = "root" });
        bridge.EnqueueEvent(Chunk("prompt", "Run"));
        bridge.EnqueueEvent(Chunk("a", "Files"));
        bridge.EnqueueEvent(Chunk("prompt", " tests"));
        bridge.EnqueueEvent(Chunk("b", "Tests"));
        bridge.EnqueueEvent(Chunk("a", " "));
        bridge.EnqueueEvent(Chunk("b", " passed."));
        bridge.EnqueueEvent(Chunk("a", "checked."));
        bridge.EnqueueEvent(Reply("full", "root:subagent:one", "Files checked."));

        Assert.Equal(["Files checked.", "Tests passed."], state.ActivityTray.Subagents.Select(static row => row.Summary));
        Assert.Equal("Run tests", state.ActivityTray.Subagents[1].Prompt);
        Assert.DoesNotContain(state.Messages, static m => m.Kind == AwTimelineItemKind.System);

        bridge.BeginSession(2);
        bridge.ApplySessionStart(new AcpSessionStartResult { SessionId = "root" });
        bridge.EnqueueEvent(Chunk("a", "A new"));
        bridge.EnqueueEvent(Chunk("a", " note"));
        Assert.Equal("A new note", Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.System).Text);

        static AcpSessionMessageEvent Chunk(string id, string text) =>
            new(new AcpSessionMessageUpdate { MessageId = id, IsChunk = true, Text = text }) { SessionId = "root" };
    }

    private static AcpSessionMessageEvent Reply(string id, string? sender, string? text) =>
        new(new AcpSessionMessageUpdate { MessageId = id, SenderSessionId = sender, RecipientSessionId = "root", Text = text })
        { SessionId = "root" };

    [Fact]
    public void Codex_replies_delivered_on_the_parent_session_stay_in_their_subagent_rows()
    {
        const string first = "root:subagent:one";
        const string second = "root:subagent:two";
        var (state, bridge) = Start("codex", "root");
        using var _ = bridge;
        var epoch = bridge.BeginUserTurn("review");
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Reviewing.", "main") { SessionId = "root" });
        bridge.EnqueueEvent(Message("root", first, "Check files"));
        bridge.EnqueueEvent(Message("root", second, "Check tests"));

        // Codex can deliver a final answer that was already streamed in the child's own session.
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "Files checked.", "answer") { SessionId = first });
        bridge.EnqueueEvent(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate { ChildSessionId = first, State = "completed" }));
        bridge.EnqueueEvent(Message(first, "root", "Files checked."));
        bridge.EnqueueEvent(Message(second, "root", "Tests passed."));
        bridge.EnqueueEvent(new AcpSessionMessageEvent(new AcpSessionMessageUpdate { Text = "Root note" }) { SessionId = "root" });

        var rows = state.ActivityTray.Subagents;
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].IsDone);
        Assert.Equal("Check files", rows[0].Prompt);
        Assert.Equal("Files checked.", rows[0].Summary);
        Assert.True(rows[1].IsRunning);
        Assert.Equal("Check tests", rows[1].Prompt);
        Assert.Equal("Tests passed.", rows[1].Summary);
        Assert.Equal("Root note", Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.System).Text);

        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        Assert.Equal("Reviewing.", Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant).MarkdownText);

        static AcpSessionMessageEvent Message(string sender, string recipient, string text) =>
            new(new AcpSessionMessageUpdate
            {
                MessageId = $"{sender}-to-{recipient}",
                SenderSessionId = sender,
                RecipientSessionId = recipient,
                Text = text,
            })
            { SessionId = "root" };
    }

    [Fact]
    public void Child_session_events_become_steps_and_never_reach_the_parent_conversation()
    {
        var (state, bridge) = Start("opencode", "ses_parent");
        using var _ = bridge;
        var epoch = bridge.BeginUserTurn("probe");

        // Real OpenCode frames: pending with empty input, in progress, then a completion that lost every subagent trait.
        bridge.EnqueueEvent(Frame("opencode", """{ "toolCallId": "task-1", "title": "task", "kind": "think", "status": "pending", "rawInput": {} }"""));
        bridge.EnqueueEvent(Frame("opencode", """{ "toolCallId": "task-1", "title": "task", "kind": "think", "status": "in_progress", "rawInput": { "subagent_type": "explore", "description": "list files probe", "prompt": "List files" } }"""));
        bridge.EnqueueEvent(Frame("opencode", """{ "toolCallId": "child-bash-1", "title": "ls -la", "kind": "execute", "status": "completed", "rawInput": { "command": "ls -la" } }""") with { SessionId = "ses_child" });
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "child secret", "m-child") { SessionId = "ses_child" });
        var running = Assert.Single(state.ActivityTray.Subagents);
        Assert.True(running.IsRunning);
        Assert.Equal("child secret", running.Summary);
        bridge.EnqueueEvent(Frame("opencode", """
            {
              "toolCallId": "task-1", "title": "list files probe", "status": "completed",
              "rawOutput": { "output": "3 files", "metadata": { "sessionId": "ses_child", "agent": "explore" } },
              "content": [{ "type": "content", "content": { "type": "text", "text": "3 files" } }]
            }
            """));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "parent summary", "m-parent"));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        var item = Assert.Single(state.ActivityTray.Subagents);
        Assert.True(item.IsDone);
        Assert.Equal("explore", item.AgentType);
        Assert.Equal("list files probe", item.DisplayTitle);
        Assert.Equal("List files", item.Prompt);
        Assert.Contains("3 files", item.Summary, StringComparison.Ordinal);
        Assert.Equal("child-bash-1", Assert.Single(item.Steps).Id);

        var parentTurns = state.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToList();
        Assert.Empty(parentTurns.SelectMany(static t => t.ToolCalls));
        var parentText = string.Concat(parentTurns.Select(static t => t.MarkdownText));
        Assert.Contains("parent summary", parentText, StringComparison.Ordinal);
        Assert.DoesNotContain("child secret", parentText, StringComparison.Ordinal);
        Assert.Empty(state.ActivityTray.BackgroundShells);
    }

    [Fact]
    public async Task Antigravity_subagents_outlive_their_launch_and_follow_their_transcripts()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Directory.CreateTempSubdirectory("octopus-agy-sub-").FullName;
        try
        {
            var state = new AwAgentGuiTabState { AgentId = "agy" };
            using var bridge = new AwAgentTurnBridge(state);
            bridge.Subagents.AntigravityDataDir = dataDir;
            bridge.BeginSession(1);
            bridge.ApplySessionStart(new AcpSessionStartResult { SessionId = "agy-parent" });
            bridge.BeginUserTurn("Continue");
            bridge.EnqueueEvent(Frame("antigravity", """{ "toolCallId": "c1", "name": "invoke_subagent", "title": "Run invoke_subagent", "status": "completed", "rawInput": { "TypeName": "self", "Role": "Bridge Engineer", "Workspace": "share" } }"""));
            bridge.EnqueueEvent(Frame("antigravity", """{ "toolCallId": "c2", "name": "invoke_subagent", "title": "Run invoke_subagent", "status": "completed", "rawInput": { "TypeName": "research", "Role": "UI Engineer", "Model": "flash_lite" } }"""));

            // The launch completes at once; the subagents are only starting, and are no background terminals.
            var tray = state.ActivityTray;
            Assert.Equal(["Bridge Engineer", "UI Engineer"], tray.Subagents.Select(static s => s.DisplayTitle));
            Assert.All(tray.Subagents, static s => Assert.True(s.IsRunning));
            Assert.Equal("share", tray.Subagents[0].WorktreeIsolation);
            Assert.Equal("flash_lite", tray.Subagents[1].Model);
            Assert.Empty(tray.BackgroundShells);
            Assert.Empty(state.Messages.SelectMany(static m => m.ToolCalls));

            var parent = CreateTranscript("agy-parent", dataDir);
            var first = CreateTranscript("agy-child-1", dataDir);
            var second = CreateTranscript("agy-child-2", dataDir);
            await File.WriteAllLinesAsync(parent, [Spawned("agy-child-1", first), Spawned("agy-child-2", second)], ct);
            await File.WriteAllLinesAsync(
                first,
                [
                    """{"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"read_file","args":{"Path":"\"/repo/Host.cs\""}},{"name":"run_command","args":{"CommandLine":"\"dotnet test\"","toolSummary":"\"Run the tests\""}}],"content":""}""",
                    """{"type":"GENERIC","status":"DONE","content":"ok"}""",
                ],
                ct);
            await bridge.Subagents.PollAsync(finalizeMissing: false);

            Assert.Equal("agy-child-1", tray.Subagents[0].ConversationId);
            Assert.Equal(first, tray.Subagents[0].TranscriptPath);
            Assert.Equal([false, true], tray.Subagents[0].Steps.Select(static s => s.IsRunning));
            Assert.Contains("Run the tests", tray.Subagents[0].LastAction, StringComparison.Ordinal);

            await File.AppendAllLinesAsync(
                parent,
                [Generic("SYSTEM_MESSAGE", "<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-24T09:33:37Z sender=agy-child-1 priority=MESSAGE_PRIORITY_HIGH content=60/60 tests passed.\n</SYSTEM_MESSAGE>")],
                ct);
            await bridge.Subagents.PollAsync(finalizeMissing: false);
            Assert.True(tray.Subagents[0].IsDone);
            Assert.Contains("60/60 tests passed", tray.Subagents[0].Summary, StringComparison.Ordinal);
            Assert.All(tray.Subagents[0].Steps, static s => Assert.False(s.IsRunning));

            bridge.EnqueueEvent(Frame("antigravity", """{ "toolCallId": "k", "name": "manage_subagents", "status": "completed", "rawInput": { "Action": "kill", "ConversationIds": ["agy-child-2"] } }"""));
            Assert.True(tray.Subagents[1].IsInterrupted);
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Reviewed the Individual quota reached. message.", "end_turn", false)]
    [InlineData("Review finished.\n⚠️ Individual quota reached. Resets in 4h5m24s.", "end_turn", true)]
    [InlineData("Review started.", "error", true)]
    [InlineData("Review started.", "cancelled", true)]
    public void Autonomous_turn_only_interrupts_active_children_on_quota_or_abnormal_stop(string text, string reason, bool interrupted)
    {
        var (state, bridge) = Start("agy", "root");
        using var _ = bridge;
        bridge.EnqueueEvent(new AcpSessionStateEvent("running", null));
        var now = DateTimeOffset.UtcNow;
        state.ActivityTray.Subagents.Add(new AwSubagentActivityItem("done", "research", "agy", now) { State = SubagentState.Done, EndedAt = now });
        state.ActivityTray.Subagents.Add(new AwSubagentActivityItem("audit", "research", "agy", now));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("message", text, "reply"));
        bridge.EnqueueEvent(new AcpSessionStateEvent("idle", reason));

        Assert.True(state.ActivityTray.Subagents[0].IsDone);
        Assert.Equal(interrupted, state.ActivityTray.Subagents[1].IsInterrupted);
        Assert.Equal(!interrupted, state.ActivityTray.HasRunning);
    }

    [Fact]
    public void Stop_settles_only_that_subagent_and_a_new_turn_clears_finished_ones()
    {
        var (state, bridge) = Start("claude", "root");
        using var _ = bridge;
        var epoch = bridge.BeginUserTurn("go");
        bridge.EnqueueEvent(Launch("a"));
        bridge.EnqueueEvent(Launch("b"));
        bridge.StopSubagent("a");
        Assert.True(state.ActivityTray.Subagents[0].IsInterrupted);
        Assert.True(state.ActivityTray.Subagents[1].IsRunning);

        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        bridge.StopSubagent("b");
        bridge.BeginUserTurn("again");
        Assert.Empty(state.ActivityTray.Subagents);

        static AcpToolCallEvent Launch(string id) => Frame("claude", $$"""
            { "toolCallId": "{{id}}", "title": "Task", "kind": "think", "status": "in_progress", "_meta": { "claudeCode": { "toolName": "Task" } },
              "rawInput": { "subagent_type": "Explore", "description": "job {{id}}", "prompt": "do {{id}}" } }
            """);
    }

    [Fact]
    public void Tray_row_opens_the_inspector_instead_of_an_inline_card()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "claude" };
        state.ActivityTray.IsExpanded = true;
        var now = DateTimeOffset.UtcNow;
        state.ActivityTray.Subagents.Add(new AwSubagentActivityItem("s1", "Explore", "claude", now) { Description = "Scan routes", LastAction = "Read Program.cs" });
        state.ActivityTray.Subagents.Add(new AwSubagentActivityItem("s2", "Plan", "claude", now) { State = SubagentState.Done, EndedAt = now });
        var opened = new List<string>();
        var view = new AwAgentGuiTabView { State = state, OnSelectSubagent = s => opened.Add(s.Id), OnStopSubagent = static _ => { } };
        using var mounted = session.MountNode(view, new Size(900, 700));
        session.PumpFrames(2);

        mounted.ClickAttribute("data-slot", "activity-subagent-details");
        session.PumpFrames(2);
        mounted.ClickAttribute("data-slot", "activity-subagent-row");
        session.PumpFrames(2);

        Assert.Equal(["s1", "s1"], opened);
        Assert.Equal("s1", state.SelectedSubagentId);
        Assert.Null(mounted.FindByAttribute("data-slot", "subagent-inspector-drawer"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "activity-subagent-stop"));
        Assert.Contains("1/2", state.ActivityTray.SummaryText, StringComparison.Ordinal);
    }

    [Fact]
    public void Copilot_subagent_chunks_on_root_envelope_and_session_notices_stay_out_of_parent_assistant()
    {
        var (state, bridge) = Start("copilot", "sess-root");
        using var _ = bridge;

        // Copilot's ACP bridge delivers session.info warnings as agent_message_chunk with no messageId; the runtime
        // converts them to session notices so they render as system notices, not as a message from the model.
        bridge.EnqueueEvent(new AcpSessionNoticeEvent(new AcpSessionNotice
        {
            Severity = "warning",
            Title = "Warning: 11 of 53 skills exceeded the 15,000-character skill prompt budget.",
        })
        { SessionId = "sess-root" });

        Assert.Contains(state.Messages, static m => m.Kind == AwTimelineItemKind.System && m.Text.Contains("skill prompt budget", StringComparison.Ordinal));
        Assert.DoesNotContain(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant);

        var epoch = bridge.BeginUserTurn("定位 agent loop");
        var taskLaunch = Frame("copilot", """
            {
              "toolCallId": "call_task1", "title": "find cron file", "kind": "other", "status": "pending",
              "rawInput": { "agent_type": "explore", "description": "find cron file", "prompt": "Find cron file" }
            }
            """) with { SessionId = "sess-root" };
        bridge.EnqueueEvent(taskLaunch);

        // Inner subagent frames arrive on the root ACP session envelope but carry _meta["github.com/copilot"].agentId,
        // which the runtime surfaces as the event's SessionId.
        bridge.EnqueueEvent(Frame("copilot", """
            {
              "toolCallId": "call_inner1", "title": "Viewing Program.cs", "kind": "read", "status": "completed",
              "rawInput": { "path": "Program.cs" },
              "_meta": { "github.com/copilot": { "agentId": "guid-sub-1" } }
            }
            """) with { SessionId = "guid-sub-1" });
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "subagent secret answer", "sub-m1") { SessionId = "guid-sub-1" });

        var searchLaunch = Frame("copilot", """
            {
              "toolCallId": "call_search1", "title": "search_code_subagent", "kind": "search", "status": "pending",
              "rawInput": { "query": "agent loop" }
            }
            """) with { SessionId = "sess-root" };
        bridge.EnqueueEvent(searchLaunch);
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "<final_answer>\nD:/repo/a.ts:1-10\n</final_answer>", null) { SessionId = "call_search1" });

        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "主对话最终回答", "m-main") { SessionId = "sess-root" });
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        Assert.Equal(2, state.ActivityTray.Subagents.Count);
        var taskRow = state.ActivityTray.Subagents.First(static s => s.AgentType == "explore");
        Assert.Equal("call_inner1", Assert.Single(taskRow.Steps).Id);
        Assert.Contains("subagent secret answer", taskRow.Summary, StringComparison.Ordinal);
        var searchRow = state.ActivityTray.Subagents.First(static s => s.AgentType == "search");
        Assert.Contains("<final_answer>", searchRow.Summary, StringComparison.Ordinal);

        var parentTurns = state.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToList();
        Assert.Equal("主对话最终回答", Assert.Single(parentTurns).MarkdownText);
        Assert.All(parentTurns, static t => Assert.Empty(t.ToolCalls));
    }

    private static (AwAgentGuiTabState State, AwAgentTurnBridge Bridge) Start(string agentId, string sessionId)
    {
        var state = new AwAgentGuiTabState { AgentId = agentId };
        var bridge = new AwAgentTurnBridge(state);
        bridge.BeginSession(1);
        bridge.ApplySessionStart(new AcpSessionStartResult { SessionId = sessionId });
        return (state, bridge);
    }

    private static AcpToolCallEvent Frame(string dialect, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new AcpToolCallEvent(AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, Dialects.Resolve(dialect)));
    }

    private static string CreateTranscript(string conversationId, string dataDir)
    {
        var path = AgySubagentTranscript.TranscriptPathFor(conversationId, dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static string Spawned(string conversationId, string transcript) => Generic(
        "GENERIC",
        $"Created the following subagent:\n{{\n  \"conversationId\": \"{conversationId}\",\n  \"logAbsoluteUri\": \"{new Uri(transcript).AbsoluteUri}\"\n}}");

    private static string Generic(string type, string content) => JsonSerializer.Serialize(new { type, status = "DONE", content });
}
