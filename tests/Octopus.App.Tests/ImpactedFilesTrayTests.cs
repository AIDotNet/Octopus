using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Verifies the completed-turn modified files tray and right-side split diff opening (#558).</summary>
public sealed class ImpactedFilesTrayTests
{
    [Fact]
    public void ImpactedFilesTray_keeps_the_summary_on_one_line_with_or_without_line_counts()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { ImpactedFilesCount = 1 };
        state.ImpactedFiles.Add(new AwImpactedFileItem("src/a.cs", "a.cs", "src", "M", 0, 0, "", ""));
        using var mounted = session.MountNode(new AwImpactedFilesTrayView { State = state }, new Size(320, 200));

        Element Slot(string slot) => Assert.Single(FindAllBySlot(mounted.Root.RootElement, slot));

        mounted.Click(Slot("impacted-files-tray-collapse-btn"));
        session.PumpFrames(4);
        Assert.Equal("false", Slot("impacted-files-tray").GetAttribute("data-expanded"));
        Assert.Equal(Slot("impacted-files-tray-title").TextContent, Slot("impacted-files-tray-toggle").TextContent);
        var header = Slot("impacted-files-tray-header").GetBoundingRect();
        Assert.InRange(header.Height, 1f, 32f);

        state.ImpactedAdded = 12;
        state.ImpactedRemoved = 4;
        session.PumpFrames(4);
        var title = Slot("impacted-files-tray-title").GetBoundingRect();
        var totals = Slot("impacted-files-tray-totals");
        Assert.Contains("+12", totals.TextContent, StringComparison.Ordinal);
        Assert.Contains("-4", totals.TextContent, StringComparison.Ordinal);
        Assert.Equal(header.Height, Slot("impacted-files-tray-header").GetBoundingRect().Height);
        Assert.True(totals.GetBoundingRect().Left >= title.Right);
        Assert.True(totals.GetBoundingRect().Right <= Slot("impacted-files-tray-review").GetBoundingRect().Left);

        mounted.Click(Slot("impacted-files-tray-toggle"));
        session.PumpFrames(4);
        Assert.Equal("true", Slot("impacted-files-tray").GetAttribute("data-expanded"));
    }

    [Fact]
    public void ImpactedFilesTray_expands_one_file_in_place_and_reviews_the_selection()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
            ImpactedFilesCount = 5,
            ImpactedAdded = 12,
            ImpactedRemoved = 4,
        };
        state.Composer.IsTurnActive = true;

        AwImpactedFileItem[] items =
        [
            new("src/a.cs", "a.cs", "src", "M", 3, 1, "old a", "new a\nline 2\nline 3"),
            new("src/b.cs", "b.cs", "src", "M", 2, 1, "old b", "new b\nline 2"),
            new("src/c.cs", "c.cs", "src", "A", 4, 0, "", "new c\nline 2\nline 3\nline 4"),
            new("src/d.cs", "d.cs", "src", "M", 2, 1, "old d", "new d\nline 2"),
            new("src/e.cs", "e.cs", "src", "M", 1, 1, "old e", "new e"),
        ];
        foreach (var item in items)
        {
            state.ImpactedFiles.Add(item);
        }

        AwImpactedFileItem? openedDiff = null;
        var view = new AwImpactedFilesTrayView
        {
            State = state,
            OnOpenImpactedFileDiff = file => openedDiff = file,
        };

        using var mounted = session.MountNode(view, new Size(920, 640));
        session.PumpFrames(4);

        // Hidden while a turn is actively running.
        Assert.Null(FindBySlot(mounted.Root.RootElement, "impacted-files-tray"));

        // Appears automatically when the turn finishes, showing the first 3 rows + "show more" toggle.
        state.Composer.IsTurnActive = false;
        session.PumpFrames(4);

        var tray = FindBySlot(mounted.Root.RootElement, "impacted-files-tray");
        Assert.NotNull(tray);
        Assert.Equal("5", tray!.GetAttribute("data-file-count"));
        Assert.True(tray.GetBoundingRect().Height > 0);

        var initialRows = FindAllBySlot(tray, "impacted-files-tray-row");
        Assert.Equal(AwImpactedFilesTrayView.DefaultVisibleCount, initialRows.Count);
        Assert.NotNull(FindBySlot(tray, "impacted-files-tray-more"));

        Assert.Null(FindBySlot(tray, "impacted-file-preview"));
        mounted.Click(initialRows[1]);
        session.PumpFrames(4);
        var preview = Assert.Single(FindAllBySlot(tray, "impacted-file-preview"));
        Assert.Null(openedDiff);
        Assert.Equal("src/b.cs", preview.GetAttribute("data-path"));
        Assert.Contains("new b", preview.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("new a", preview.TextContent, StringComparison.Ordinal);
        Assert.True(preview.GetBoundingRect().Top >= initialRows[1].GetBoundingRect().Bottom);
        Assert.True(preview.GetBoundingRect().Bottom <= initialRows[2].GetBoundingRect().Top);

        mounted.Click(initialRows[0]);
        Assert.Equal("src/a.cs", Assert.Single(FindAllBySlot(tray, "impacted-file-preview")).GetAttribute("data-path"));
        mounted.Click(initialRows[0]);
        Assert.Null(FindBySlot(tray, "impacted-file-preview"));

        Assert.True(initialRows[2].Focus());
        mounted.Window.TypeKey(PhysicalKey.Enter, KeyModifiers.None);
        session.PumpFrames(3);
        Assert.Equal("src/c.cs", Assert.Single(FindAllBySlot(tray, "impacted-file-preview")).GetAttribute("data-path"));
        mounted.Window.TypeKey(PhysicalKey.Space, KeyModifiers.None);
        session.PumpFrames(3);
        Assert.Null(FindBySlot(tray, "impacted-file-preview"));

        var reviewSlot = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "impacted-files-tray-review"));
        mounted.Click(reviewSlot);
        Assert.Same(items[0], openedDiff);

        mounted.Click(initialRows[1]);
        mounted.Click(reviewSlot);
        Assert.Same(items[1], openedDiff);

        // Clicking "Show more" expands all 5 files.
        var moreButton = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "impacted-files-tray-more"));
        mounted.Click(moreButton);
        session.PumpFrames(4);
        var expandedRows = FindAllBySlot(mounted.Root.RootElement, "impacted-files-tray-row");
        Assert.Equal(5, expandedRows.Count);

        mounted.Click(expandedRows[4]);
        mounted.Click(reviewSlot);
        Assert.Same(items[4], openedDiff);
        mounted.Click(moreButton);
        Assert.Null(FindBySlot(tray, "impacted-file-preview"));

        // A new edit can move the previously selected third file below the visible rows.
        mounted.Click(FindAllBySlot(tray, "impacted-files-tray-row")[2]);
        state.ImpactedFiles.Move(4, 0);
        session.PumpFrames(4);
        Assert.Null(FindBySlot(tray, "impacted-file-preview"));
        mounted.Click(reviewSlot);
        Assert.Same(items[4], openedDiff);

        // Dismiss hides the tray until a new edit arrives.
        var dismissBtn = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "impacted-files-tray-dismiss"));
        mounted.Click(dismissBtn);
        session.PumpFrames(4);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "impacted-files-tray"));

        state.ImpactedFiles.Add(new AwImpactedFileItem("src/f.cs", "f.cs", "src", "M", 1, 0, "x", "y"));
        state.ImpactedFilesCount = 6;
        state.ImpactedAdded = 13;
        session.PumpFrames(4);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "impacted-files-tray"));
    }

    [Fact]
    public void PatchOnlyReview_stays_in_the_conversation_and_matches_the_selected_file()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "codex", AgentName = "Codex CLI", WorkingDirectory = session.Paths.Root };
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, markdownServices: AwMarkdownServicesFactory.Shared);
        bridge.BeginSession(protocolVersion: 2);
        var epoch = bridge.BeginUserTurn("Update both files");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "patch",
            Title = "Edit",
            Status = "completed",
            Diffs =
            [
                new AcpToolDiff { Path = "src/a.cs", GitPatch = "@@ -20 +20,2 @@\n-original a\n+change a\n+another a\n" },
                new AcpToolDiff { Path = "src/b.cs", GitPatch = "@@ -4 +4 @@\n-original b\n+change b\n" },
            ],
        }));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        string? openedPath = null;
        string? openedWorkingChanges = null;
        var view = new AwAgentGuiTabView
        {
            State = state,
            OnOpenImpactedFilePath = path => openedPath = path,
            OnOpenWorkingChanges = path => openedWorkingChanges = path,
        };
        using var mounted = session.MountNode(view, new Size(550, 820));
        session.PumpFrames(4);
        Element Slot(string slot) => Assert.Single(FindAllBySlot(mounted.Root.RootElement, slot));
        var rows = FindAllBySlot(mounted.Root.RootElement, "impacted-files-tray-row");
        Assert.Equal(2, rows.Count);
        Assert.Equal("src/a.cs", rows[1].GetAttribute("data-path"));
        Assert.Contains("+2", rows[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("-1", rows[1].TextContent, StringComparison.Ordinal);
        mounted.Click(rows[1]);
        session.PumpFrames(4);
        var inline = Slot("impacted-file-preview");
        Assert.Contains("original a", inline.TextContent, StringComparison.Ordinal);
        Assert.Contains("change a", inline.TextContent, StringComparison.Ordinal);
        Assert.Contains("another a", inline.TextContent, StringComparison.Ordinal);

        mounted.Click(Slot("impacted-files-tray-review"));
        session.PumpFrames(4);
        var review = Slot("impacted-files-review");
        Assert.Equal("src/a.cs", review.GetAttribute("data-path"));
        Assert.Contains("+2", review.TextContent, StringComparison.Ordinal);
        Assert.Contains("-1", review.TextContent, StringComparison.Ordinal);
        var full = Assert.Single(FindAllBySlot(review, "impacted-file-preview"));
        Assert.Equal(inline.TextContent, full.TextContent);
        Assert.True(full.GetBoundingRect().Height > inline.GetBoundingRect().Height);
        Assert.DoesNotContain("change b", review.TextContent, StringComparison.Ordinal);
        Assert.Null(openedWorkingChanges);
        Assert.Null(openedPath);

        mounted.Click(Slot("impacted-review-previous"));
        session.PumpFrames(4);
        Assert.Equal("src/b.cs", review.GetAttribute("data-path"));
        Assert.Contains("change b", review.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("change a", review.TextContent, StringComparison.Ordinal);
        mounted.Click(Slot("impacted-review-next"));
        Assert.Equal("src/a.cs", review.GetAttribute("data-path"));
        mounted.Click(Slot("impacted-review-close"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "impacted-files-review"));
        Assert.Same(inline, Slot("impacted-file-preview"));

        mounted.Click(Assert.Single(FindAllBySlot(rows[0], "impacted-files-tray-open-file")));
        Assert.Equal("src/b.cs", openedPath);
        Assert.Same(inline, Slot("impacted-file-preview"));
        mounted.Click(Slot("impacted-files-tray-review"));
        session.PumpFrames(4);
        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(3);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "impacted-files-review"));

        mounted.Click(Slot("impacted-files-tray-review"));
        bridge.ResetTimeline();
        session.PumpFrames(3);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "impacted-files-review"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "impacted-file-preview"));
    }

    [Fact]
    public void Review_without_recorded_changes_never_substitutes_the_working_tree_automatically()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { ImpactedFilesCount = 1 };
        state.ImpactedFiles.Add(new AwImpactedFileItem("src/example.cs", "example.cs", "src", "M", 0, 0, null, ""));
        string? workingPath = null;
        string? sourcePath = null;
        using var mounted = session.MountNode(new AwAgentGuiTabView
        {
            State = state,
            OnOpenWorkingChanges = path => workingPath = path,
            OnOpenImpactedFilePath = path => sourcePath = path,
        }, new Size(920, 680));
        session.PumpFrames(3);

        mounted.ClickAttribute("data-slot", "impacted-files-tray-review");
        session.PumpFrames(4);
        var review = Assert.Single(FindAllBySlot(mounted.Root.RootElement, "impacted-files-review"));
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.AgentGuiImpactedTrayUnavailable), review.TextContent, StringComparison.Ordinal);
        Assert.Null(workingPath);
        mounted.ClickAttribute("data-slot", "impacted-review-working-changes");
        Assert.Equal("src/example.cs", workingPath);
        mounted.ClickAttribute("data-slot", "impacted-review-close");
        mounted.ClickAttribute("data-slot", "agent-header-impacted-files");
        mounted.ClickAttribute("data-slot", "agent-impacted-file-row");
        session.PumpFrames(4);
        Assert.Null(sourcePath);
        Assert.Equal("src/example.cs", Assert.Single(FindAllBySlot(mounted.Root.RootElement, "impacted-files-review")).GetAttribute("data-path"));
    }

    [Fact]
    public void Review_combines_repeated_edits_but_replaces_duplicate_updates_from_the_same_tool()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState();
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, markdownServices: AwMarkdownServicesFactory.Shared);
        bridge.BeginSession(protocolVersion: 2);
        var epoch = bridge.BeginUserTurn("Edit the same file again");

        void Add(string id, AcpToolDiff diff) => bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = id,
            Title = "Edit",
            Status = "completed",
            Diffs = [diff],
        }));

        const string path = "src/Worker.cs";
        Add("first", new AcpToolDiff { Path = path, GitPatch = "@@ -10 +10 @@\n-before\n+stale" });
        Add("first", new AcpToolDiff { Path = path, GitPatch = "@@ -10 +10 @@\n-before\n+intermediate" });
        Add("first", new AcpToolDiff { Path = path });
        Add("second", new AcpToolDiff { Path = path, OldText = "intermediate", NewText = "final\nextra" });
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        var file = Assert.Single(state.ImpactedFiles);
        var diff = Assert.IsType<GitFileDiff>(file.GetChanges());
        Assert.Equal((3, 2), (state.ImpactedAdded, state.ImpactedRemoved));
        Assert.Equal((file.Added, file.Removed), (diff.Added, diff.Removed));
        Assert.Equal(["intermediate", "final", "extra"], diff.Lines.Where(l => l.Kind == GitDiffLineKind.Added).Select(l => l.Text));
        Assert.Equal(["before", "intermediate"], diff.Lines.Where(l => l.Kind == GitDiffLineKind.Removed).Select(l => l.Text));
        Assert.Equal(10, diff.Lines[1].OldNumber);
    }

    [Fact]
    public void Large_edits_share_one_preview_budget_and_keep_full_counts()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState();
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, markdownServices: AwMarkdownServicesFactory.Shared);
        bridge.BeginSession(protocolVersion: 2);
        var epoch = bridge.BeginUserTurn("Add long lines");
        var patch = string.Join('\n', Enumerable.Repeat("+" + new string('x', 940), 300));
        for (var i = 0; i < 2; i++)
        {
            bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = $"edit-{i}",
                Title = "Edit",
                Status = "completed",
                Diffs = [new AcpToolDiff { Path = "large.txt", GitPatch = patch }],
            }));
        }

        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        var file = Assert.Single(state.ImpactedFiles);
        var changes = Assert.IsType<GitFileDiff>(file.GetChanges());
        Assert.Equal(600, file.Added);
        Assert.Equal(600, changes.Added);
        Assert.True(changes.IsTruncated);
        Assert.InRange(changes.Lines.Sum(line => line.Text.Length), 1, 2 * AwAgentTurnBridge.MaxToolDiffTextChars);
    }

    [Fact]
    public void Saved_review_keeps_headerless_diffs_and_plain_created_files_separate()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState();
        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, markdownServices: AwMarkdownServicesFactory.Shared);
        var document = new AwSavedTimelineDocument
        {
            Entries =
            [
                new AwSavedTimelineEntry
                {
                    Kind = "assistant",
                    Tools =
                    [
                        new AwSavedToolCall { PrimaryPath = "a.cs", DiffText = "-before\n+after" },
                        new AwSavedToolCall { PrimaryPath = "b.cs", DiffText = "new file\nsecond line\n" },
                    ],
                },
            ],
        };
        Assert.Equal(1, bridge.HydrateSavedTimeline(document));
        Assert.Equal((3, 1), (state.ImpactedAdded, state.ImpactedRemoved));
        var file = Assert.Single(state.ImpactedFiles, f => f.Path == "a.cs");
        var diff = Assert.IsType<GitFileDiff>(file.GetChanges());
        Assert.Equal(["before", "after"], diff.Lines.Select(line => line.Text));
        Assert.Equal((1, 1), (file.Added, file.Removed));
    }

    [Fact]
    public async Task OpenDiffTab_openOnRight_splits_beside_agent_and_reuses_right_group_for_subsequent_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);

        var projectDir = Path.Combine(host.Root, "diff-split-proj");
        Directory.CreateDirectory(projectDir);
        var file1 = Path.Combine(projectDir, "first.cs");
        var file2 = Path.Combine(projectDir, "second.cs");
        await File.WriteAllTextAsync(file1, "new 1", ct);
        await File.WriteAllTextAsync(file2, "new 2", ct);

        var runtime = host.Runtime;
        await runtime.AddProjectAsync(projectDir, "Diff Split", activate: true, ct);

        var agentPane = runtime.OpenAgentTab("claude", projectDir);
        Assert.NotNull(agentPane);
        var dock = runtime.ActiveProjectDock;
        Assert.NotNull(dock);
        Assert.Single(dock!.Workspace.AllGroups());

        var diffPane1 = runtime.OpenDiffTab(file1, "old 1", "new 1", openOnRight: true, sourceItemId: agentPane!.Id);
        Assert.NotNull(diffPane1);
        var groupsAfterFirst = dock.Workspace.AllGroups().ToList();
        Assert.Equal(2, groupsAfterFirst.Count);
        var agentGroup = dock.Workspace.FindGroupContaining(agentPane);
        var diffGroup1 = dock.Workspace.FindGroupContaining(diffPane1!);
        Assert.NotNull(agentGroup);
        Assert.NotNull(diffGroup1);
        Assert.NotSame(agentGroup, diffGroup1);

        // Clicking a second file keeps the agent pane untouched on the left and reuses the right-side group.
        var diffPane2 = runtime.OpenDiffTab(file2, "old 2", "new 2", openOnRight: true, sourceItemId: agentPane.Id);
        Assert.NotNull(diffPane2);
        Assert.Equal(2, dock.Workspace.AllGroups().Count());
        var diffGroup2 = dock.Workspace.FindGroupContaining(diffPane2!);
        Assert.Same(diffGroup1, diffGroup2);
        Assert.Same(agentGroup, dock.Workspace.FindGroupContaining(agentPane));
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

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        Collect(root, slot, results);
        return results;
    }

    private static void Collect(Element node, string slot, List<Element> results)
    {
        if (string.Equals(node.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(node);
        }

        foreach (var child in node.Children)
        {
            Collect(child, slot, results);
        }
    }
}
