using AwAUI;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SubagentPanelParityTests
{
    [Fact]
    public void SubagentPanelState_incrementally_tails_jsonl_transcript_and_tracks_conclusion()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-sa-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var transcript = Path.Combine(tempDir, "agent-sub1.jsonl");
            File.WriteAllText(
                transcript,
                """
                {"type":"user","message":{"role":"user","content":"Audit the auth middleware"}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"thinking","thinking":"Inspecting auth files"},{"type":"tool_use","id":"tu-1","name":"Read","input":{"file_path":"src/Auth.cs"}}]}}
                {"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tu-1","content":"public class Auth {}"}]}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Auth middleware looks solid."}]}}
                """.Trim() + "\n");

            var state = new AwSubagentPanelState();
            state.SetTarget(
                parentItemId: "item-1",
                subagentId: "sub1",
                workingDirectory: tempDir,
                displayTitle: "Audit auth",
                agentType: "Explore",
                status: "done",
                elapsedText: "12s",
                toolsText: "1 tools",
                siblings: [new AwSubagentSiblingRow("sub1", "Explore", "Audit auth", "done", "12s", true)],
                transcriptPath: transcript);

            Assert.True(state.HasTarget);
            Assert.Equal(2, state.Messages.Count);
            Assert.Equal("Audit the auth middleware", state.Messages[0].Text);
            Assert.Contains("Inspecting auth files", state.Messages[1].ThinkingText, StringComparison.Ordinal);
            var tool = Assert.Single(state.Messages[1].ToolCalls);
            Assert.Equal("Read", tool.Title);
            Assert.Equal("completed", tool.Status);
            Assert.Contains("public class Auth", tool.TerminalOutput, StringComparison.Ordinal);
            Assert.Equal("Auth middleware looks solid.", state.CopyableConclusion);

            // Appending a new line incrementally updates the timeline without duplicating earlier messages.
            File.AppendAllText(
                transcript,
                """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Added follow-up recommendation."}]}}""" + "\n");
            Assert.True(state.PollTranscript());
            Assert.Equal(2, state.Messages.Count);
            Assert.Equal("Added follow-up recommendation.", state.CopyableConclusion);
            Assert.Contains("Added follow-up recommendation.", state.Messages[1].MarkdownText, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SubagentPanelView_switches_siblings_copies_conclusion_and_closes()
    {
        using var session = AwTestApp.Fresh();
        string? selectedSibling = null;
        string? copiedText = null;
        var closed = 0;

        var state = new AwSubagentPanelState
        {
            OnSelectSibling = (_, id) => selectedSibling = id,
            OnCopyConclusion = text => copiedText = text,
            OnClosed = () => closed++,
        };
        state.SetTarget(
            parentItemId: "item-1",
            subagentId: "sub-a",
            workingDirectory: "/tmp",
            displayTitle: "First helper",
            agentType: "Explore",
            status: "done",
            elapsedText: "8s",
            toolsText: "3 tools",
            siblings:
            [
                new AwSubagentSiblingRow("sub-a", "Explore", "First helper", "done", "8s", true),
                new AwSubagentSiblingRow("sub-b", "Plan", "Second helper", "running", "3s", false),
            ],
            fallbackSummary: "All checks green.");

        using var h = session.MountNode(new AwSubagentPanelView { State = state }, new Size(340, 520));
        Assert.NotNull(h.FindByAttribute("data-slot", "subagent-panel-view"));
        Assert.Null(h.FindByAttribute("data-slot", "subagent-switcher-menu"));

        // Open sibling switcher dropdown and select sibling B.
        h.ClickAttribute("data-action", "subagent-switcher-toggle");
        Assert.NotNull(h.FindByAttribute("data-slot", "subagent-switcher-menu"));
        h.ClickAttribute("data-subagent-sibling", "sub-b");
        Assert.Equal("sub-b", selectedSibling);

        // Copy conclusion.
        h.ClickAttribute("data-action", "subagent-copy-conclusion");
        Assert.Equal("All checks green.", copiedText);

        // Close clears state and invokes OnClosed.
        h.ClickAttribute("data-action", "subagent-panel-close");
        Assert.Equal(1, closed);
        Assert.False(state.HasTarget);
    }

    [Fact]
    public async Task Runtime_opens_right_panel_subagent_inspector_for_hook_subagent_and_restores_tab_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);

        var projectDir = await host.AddGitProjectAsync("subagent-panel-repo", ct);
        var pane = host.Runtime.OpenTerminalTab(projectDir);
        Assert.NotNull(pane);

        var subagentService = AwAppHost.Get<ISubagentService>();
        subagentService.ReportExternal(
            pane!.Id,
            [
                SubagentRun.CreateExternal("hook-1", "Explore", "Scan routes", SubagentState.Running, DateTimeOffset.Now.AddSeconds(-5), toolCount: 2, lastAction: "Read Program.cs"),
                SubagentRun.CreateExternal("hook-2", "Plan", "Draft plan", SubagentState.Done, DateTimeOffset.Now.AddSeconds(-15), DateTimeOffset.Now.AddSeconds(-2), toolCount: 4, lastAction: "Finished plan"),
            ]);

        host.Runtime.ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Git);
        Assert.True(host.Runtime.OpenSubagentInspector(pane.Id, "hook-1"));
        Assert.True(host.Runtime.LayoutState.ShowSecondarySidebar);
        Assert.Equal(AwExplorerTabKind.Subagent, host.Runtime.ExplorerState.ActiveTab);
        Assert.Equal("Scan routes", host.Runtime.ExplorerState.Subagent.DisplayTitle);
        Assert.Equal(2, host.Runtime.ExplorerState.Subagent.Siblings.Count);

        // Switch to sibling via state action.
        host.Runtime.ExplorerState.Subagent.SelectSibling("hook-2");
        Assert.Equal("hook-2", host.Runtime.ExplorerState.Subagent.SubagentId);
        Assert.Equal("Draft plan", host.Runtime.ExplorerState.Subagent.DisplayTitle);
        Assert.Equal("done", host.Runtime.ExplorerState.Subagent.Status);

        // Closing the subagent inspector restores the previous Explorer tab (Git).
        host.Runtime.ExplorerState.Subagent.Close();
        Assert.False(host.Runtime.ExplorerState.Subagent.HasTarget);
        Assert.Equal(AwExplorerTabKind.Git, host.Runtime.ExplorerState.ActiveTab);
    }
}
