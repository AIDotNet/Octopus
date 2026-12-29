using AwAUI;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Verifies the completed-turn modified files tray and right-side split diff opening (#558).</summary>
public sealed class ImpactedFilesTrayTests
{
    [Fact]
    public void ImpactedFilesTray_appears_on_turn_completion_limits_initial_rows_and_dispatches_diff_clicks()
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
            new("src/a.cs", "a.cs", "src", "M", 3, 1, "old a", "new a"),
            new("src/b.cs", "b.cs", "src", "M", 2, 1, "old b", "new b"),
            new("src/c.cs", "c.cs", "src", "A", 4, 0, "", "new c"),
            new("src/d.cs", "d.cs", "src", "M", 2, 1, "old d", "new d"),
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

        // Clicking a row invokes OnOpenImpactedFileDiff for that exact file.
        mounted.Click(initialRows[1]);
        session.PumpFrames(2);
        Assert.Equal("src/b.cs", openedDiff?.Path);

        // Clicking "Show more" expands all 5 files.
        var moreButton = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "impacted-files-tray-more"));
        mounted.Click(moreButton);
        session.PumpFrames(4);
        var expandedRows = FindAllBySlot(mounted.Root.RootElement, "impacted-files-tray-row");
        Assert.Equal(5, expandedRows.Count);

        // Clicking "Review" opens the first modified file's diff.
        var reviewSlot = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "impacted-files-tray-review"));
        mounted.Click(reviewSlot.Children.Count > 0 ? reviewSlot.Children[0] : reviewSlot);
        session.PumpFrames(2);
        Assert.Equal("src/a.cs", openedDiff?.Path);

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
    public async Task OpenDiffTab_openOnRight_splits_beside_agent_and_reuses_right_group_for_subsequent_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "diff-split-proj");
        Directory.CreateDirectory(projectDir);
        var file1 = Path.Combine(projectDir, "first.cs");
        var file2 = Path.Combine(projectDir, "second.cs");
        await File.WriteAllTextAsync(file1, "new 1", ct);
        await File.WriteAllTextAsync(file2, "new 2", ct);

        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        await runtime.InitializeAsync(ct);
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
