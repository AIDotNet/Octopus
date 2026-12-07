using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Ticker;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regression tests for the macOS long-running memory footprint root causes.</summary>
public sealed class MemoryRootCauseRegressionTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), $"Condition did not become true within {timeoutMs} ms.");
    }

    private static void PumpRender()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static (Project Project, ProjectItem Item, AgentGuiTabView View, AgentGuiTabViewModel Model) CreateAgentGuiTab(
        string directory,
        string title,
        bool activate = true)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(directory);
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = title,
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(project, item, activate);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        return (project, item, view, model);
    }

    private static ProjectItem AddAgentItem(Project project, string title)
    {
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = title,
            Surface = AgentSurface.Gui,
        };
        AppHost.Get<IProjectService>().AddItem(project, item);
        return item;
    }

    [AvaloniaFact, FreshApp]
    public void Inactive_window_trim_detaches_hidden_and_inactive_agent_views_but_keeps_active_front_view()
    {
        var dirInactive = Directory.CreateTempSubdirectory("octopus-inactive-a-").FullName;
        var dirActive = Directory.CreateTempSubdirectory("octopus-inactive-b-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var workspace = AppHost.Get<WorkspaceViewModel>();
            var tabs = AppHost.Get<ITabContentRegistry>();

            var inactiveProject = projects.AddProject(dirInactive);
            var inactiveItem = AddAgentItem(inactiveProject, "inactive-project-agent");
            projects.SetCurrent(inactiveProject.Id);
            projects.ActivateItem(inactiveItem.Id);
            Dispatcher.UIThread.RunJobs();
            var inactiveView = Assert.IsType<AgentGuiTabView>(tabs.Find(inactiveItem.Id));

            var activeProject = projects.AddProject(dirActive);
            var hiddenItem = AddAgentItem(activeProject, "hidden-agent");
            var frontItem = AddAgentItem(activeProject, "front-agent");
            projects.SetCurrent(activeProject.Id);
            projects.ActivateItem(hiddenItem.Id);
            Dispatcher.UIThread.RunJobs();
            var hiddenView = Assert.IsType<AgentGuiTabView>(tabs.Find(hiddenItem.Id));
            projects.ActivateItem(frontItem.Id);
            Dispatcher.UIThread.RunJobs();
            var frontView = Assert.IsType<AgentGuiTabView>(tabs.Find(frontItem.Id));

            var skiaPurges = new List<bool>();
            var nativeTrimCalls = 0;
            var trimmer = new CountingMemoryTrimmer(() => nativeTrimCalls++);
            using var service = new BackgroundMemoryTrimService(
                workspace,
                tabs,
                AppHost.Get<MarkdownImageCacheService>(),
                null,
                trimmer,
                TimeSpan.FromHours(1),
                TimeSpan.FromHours(2),
                purgeSkia: aggressive => skiaPurges.Add(aggressive),
                collectAndTrimNative: () => trimmer.TrimProcessMemory(),
                inactiveTrimDelay: TimeSpan.FromHours(1));

            Assert.True(service.IsWindowActive);
            service.NotifyWindowActive(false);
            Assert.False(service.IsWindowActive);
            service.RunInactiveTrimNow(runCompactionSynchronously: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, service.InactiveTrimCount);
            Assert.Equal(0, service.PostDetachCompactionCount);
            Assert.Equal(1, nativeTrimCalls);
            Assert.Contains(false, skiaPurges);
            Assert.Equal(dirActive, workspace.CurrentProjectPath);
            Assert.Same(frontView, tabs.Find(frontItem.Id));
            Assert.IsNotType<AgentGuiTabView>(tabs.Find(hiddenItem.Id));
            Assert.IsNotType<AgentGuiTabView>(tabs.Find(inactiveItem.Id));

            // Activation is orthogonal to visibility: reactivation cancels any queued inactive compaction and
            // immediate inactive trim is a no-op while the foreground window is active.
            nativeTrimCalls = 0;
            service.NotifyWindowActive(false);
            service.NotifyWindowActive(true);
            service.RunInactiveTrimNow(runCompactionSynchronously: true);
            Assert.Equal(1, service.InactiveTrimCount);
            Assert.Equal(0, nativeTrimCalls);
        }
        finally
        {
            try { Directory.Delete(dirInactive, recursive: true); } catch (IOException) { }
            try { Directory.Delete(dirActive, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void SkiaGpuCachePurger_emits_only_requested_one_shot_draw_operations_and_is_safe_headless()
    {
        var purger = new SkiaGpuCachePurger();
        var window = new Window { Width = 100, Height = 100, Content = purger };
        window.Show();
        try
        {
            PumpRender();
            Assert.Equal(0, purger.GpuPurgeOperationCountForTests);

            purger.RequestPurge(aggressive: false);
            PumpRender();
            Assert.Equal(1, purger.GpuPurgeOperationCountForTests);

            // No new request means no recurring custom draw operation (and no GPU lease is required in headless tests).
            PumpRender();
            Assert.Equal(1, purger.GpuPurgeOperationCountForTests);

            purger.RequestPurge(aggressive: true);
            purger.RequestPurge(aggressive: false);
            PumpRender();
            Assert.Equal(2, purger.GpuPurgeOperationCountForTests);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Fact]
    public void SkiaGpuCachePurger_draw_operation_executes_at_most_once_across_retained_compositor_replays()
    {
        var executions = 0;
        var op = SkiaGpuCachePurger.CreateOperationForTests(aggressive: false, onExecute: _ => executions++);
        op.ExecuteForTests();
        op.ExecuteForTests();
        op.ExecuteForTests();
        Assert.Equal(1, executions);
    }

    [AvaloniaFact]
    public void Ticker_shimmer_pauses_while_window_is_inactive_or_hidden_and_resumes_when_active()
    {
        var target = new TickerTargetText
        {
            Width = 240,
            Text = "Investigating memory retention",
            AnimateUpdates = true,
        };
        var window = new Window { Width = 320, Height = 80, Content = target };
        window.Show();
        try
        {
            WorkTickerViewport.SetWindowState(visible: true, active: true);
            PumpRender();
            Assert.True(target.IsShimmering);

            WorkTickerViewport.SetWindowState(visible: true, active: false);
            PumpRender();
            Assert.False(target.IsShimmering);

            WorkTickerViewport.SetWindowState(visible: true, active: true);
            PumpRender();
            Assert.True(target.IsShimmering);

            WorkTickerViewport.SetWindowState(visible: false, active: true);
            PumpRender();
            Assert.False(target.IsShimmering);
        }
        finally
        {
            WorkTickerViewport.SetWindowState(visible: true, active: true);
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Registry_detach_and_release_raise_ViewReleased_and_schedule_compacting_native_trim()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-view-released-").FullName;
        try
        {
            var workspace = AppHost.Get<WorkspaceViewModel>();
            var tabs = AppHost.Get<ITabContentRegistry>();
            var backgroundCollections = 0;
            var nativeTrimCalls = 0;
            var skiaPurges = 0;
            var trimmer = new CountingMemoryTrimmer(() => Interlocked.Increment(ref nativeTrimCalls));
            using var service = new BackgroundMemoryTrimService(
                workspace,
                tabs,
                AppHost.Get<MarkdownImageCacheService>(),
                null,
                trimmer,
                TimeSpan.FromHours(1),
                TimeSpan.FromHours(2),
                purgeSkia: _ => Interlocked.Increment(ref skiaPurges),
                collectBackground: () =>
                {
                    Interlocked.Increment(ref backgroundCollections);
                    trimmer.TrimProcessMemory();
                },
                postDetachDelay: TimeSpan.Zero,
                postDetachCooldown: TimeSpan.Zero);

            var (_, firstItem, _, _) = CreateAgentGuiTab(dir, "detach-me");
            tabs.Detach(firstItem.Id);
            await WaitUntilAsync(() => Volatile.Read(ref backgroundCollections) >= 1);
            await WaitUntilAsync(() => Volatile.Read(ref skiaPurges) >= 1);
            Assert.True(Volatile.Read(ref nativeTrimCalls) >= 1);

            var secondDir = Directory.CreateTempSubdirectory("octopus-view-release-").FullName;
            try
            {
                var (_, secondItem, _, _) = CreateAgentGuiTab(secondDir, "release-me");
                var before = Volatile.Read(ref backgroundCollections);
                await tabs.ReleaseAsync(secondItem.Id);
                await WaitUntilAsync(() => Volatile.Read(ref backgroundCollections) > before);
            }
            finally
            {
                try { Directory.Delete(secondDir, recursive: true); } catch (IOException) { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Detached_agent_view_is_collectible_while_model_survives_and_release_collects_both()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-agent-weakref-").FullName;
        try
        {
            var (viewRef, modelRef, itemId) = CreateAndDetachAgentTab(dir);
            await AssertWeakReferenceCollectedAsync(viewRef);
            Assert.True(modelRef.IsAlive, "the detached view model must remain alive while its session is running");

            await AppHost.Get<ITabContentRegistry>().ReleaseAsync(itemId);
            await AssertWeakReferenceCollectedAsync(modelRef);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference View, WeakReference Model, string ItemId) CreateAndDetachAgentTab(string dir)
    {
        var (_, item, view, model) = CreateAgentGuiTab(dir, "weak-ref-agent");
        var viewRef = new WeakReference(view);
        var modelRef = new WeakReference(model);

        // Exercise a real visual-tree attach/detach cycle without starting the underlying ACP process.
        view.IsVisible = false;
        var window = new Window { Width = 320, Height = 240, Content = view };
        window.Show();
        PumpRender();
        window.Content = null;
        window.Close();
        Dispatcher.UIThread.RunJobs();

        AppHost.Get<ITabContentRegistry>().Detach(item.Id);
        Assert.Null(view.DataContext);
        return (viewRef, modelRef, item.Id);
    }

    private static async Task AssertWeakReferenceCollectedAsync(WeakReference reference)
    {
        for (var i = 0; i < 30 && reference.IsAlive; i++)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Assert.False(reference.IsAlive, "object remained strongly reachable after repeated compacting GCs");
    }

    [Fact]
    public void FreezeForHistory_spills_large_outputs_and_raw_diffs_without_losing_full_readers()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-history-spill-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        var turn = new AssistantTurnItem("opencode", "OpenCode", spillStore: spill);
        turn.AppendMessage("Historical response");
        var largeOutput = string.Concat(Enumerable.Range(0, 700).Select(i => $"output line {i:D4}: abcdefghijklmnopqrstuvwxyz\n"));
        var oldText = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"old line {i}")) + "\n";
        var newText = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"new line {i}")) + "\n";
        turn.UpsertToolCall(new AcpToolCallUpdate
        {
            ToolCallId = "large-tool",
            Kind = "execute",
            Title = "large output",
            Status = "completed",
            ExitCode = 0,
            Stdout = largeOutput,
            Diffs = [new AcpToolDiff { Path = "big.txt", OldText = oldText, NewText = newText }],
        });
        turn.Complete(showDuration: false);

        var tool = Assert.Single(turn.ToolCalls);
        var fullDiffBefore = tool.ReadFullDiff();
        tool.IsExpanded = true;
        turn.FreezeForHistory();

        Assert.True(turn.IsFrozen);
        Assert.False(tool.IsExpanded);
        Assert.NotNull(tool.Stdout);
        Assert.True(tool.Stdout!.Length <= ToolCallItemViewModel.HistoryPreviewChars,
            $"expected compacted inline output <= {ToolCallItemViewModel.HistoryPreviewChars}, got {tool.Stdout.Length}");
        Assert.NotNull(tool.FullOutputPath);
        Assert.Equal(largeOutput, tool.ReadFullOutput());
        Assert.NotNull(tool.FullDiffPath);
        Assert.Equal(fullDiffBefore, tool.ReadFullDiff());
        var compactDiffLines = tool.GetRemoteDiffLines(10_000);
        Assert.NotNull(compactDiffLines);
        Assert.True(compactDiffLines!.Count <= ToolCallItemViewModel.MaxDiffLines);
    }

    [AvaloniaFact, FreshApp]
    public async Task AgentGuiTrimBackgroundMemory_freezes_only_old_turns_and_clears_closed_popover_caches()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-vm-trim-").FullName;
        try
        {
            var (_, item, _, vm) = CreateAgentGuiTab(dir, "trim-vm");
            for (var i = 0; i < AgentTimelineView.DefaultRecentExpandedTurns + 2; i++)
            {
                var turn = new AssistantTurnItem("opencode", "OpenCode");
                turn.AppendMessage($"completed turn {i}");
                turn.Complete(showDuration: false);
                vm.Timeline.Add(turn);
            }
            var activeTurn = new AssistantTurnItem("opencode", "OpenCode")
            {
                IsStreaming = true,
            };
            vm.Timeline.Add(activeTurn);

            var entry = new AcpSessionListEntryViewModel(
                new AcpSessionInfo { SessionId = "session-trim", Title = "trim cache", Cwd = dir },
                isCurrent: false,
                canDelete: false,
                onLoad: _ => Task.CompletedTask,
                onDelete: _ => Task.CompletedTask);
            vm.RemoteSessions.Add(entry);
            vm.FilteredSessionGroups.Add(new AcpSessionWorkspaceGroupViewModel(dir, "trim-vm", dir, true, [entry]));
            vm.FilteredCommands.Add(new SlashCommandSuggestion("help", "help", null, false));
            vm.FilteredFiles.Add(new FileMentionSuggestion("a.txt", Path.Combine(dir, "a.txt")));
            SetPrivateProperty(vm, nameof(AgentGuiTabViewModel.SessionHistoryRefreshedAt), DateTimeOffset.UtcNow);
            var metadataCache = GetPrivateField<System.Collections.IDictionary>(vm, "_sessionMetadataCache");
            metadataCache[(AgentId: "opencode", SessionId: "session-trim")] = new AgentSessionInfo("opencode", "", "session-trim", "trim cache", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, null, null, "session.jsonl");

            var frozenCount = vm.TrimBackgroundMemory();

            Assert.Equal(2, frozenCount);
            Assert.True(vm.Timeline.OfType<AssistantTurnItem>().Take(2).All(t => t.IsFrozen));
            Assert.True(vm.Timeline.OfType<AssistantTurnItem>().Skip(2).All(t => !t.IsFrozen));
            Assert.Empty(vm.RemoteSessions);
            Assert.Empty(vm.FilteredSessionGroups);
            Assert.Empty(metadataCache);
            Assert.Null(vm.SessionHistoryRefreshedAt);
            Assert.Empty(vm.FilteredCommands);
            Assert.Empty(vm.FilteredFiles);
            Assert.False(activeTurn.IsFrozen);
            Assert.Equal(AgentTimelineView.DefaultRecentExpandedTurns + 3, vm.Timeline.Count);

            await AppHost.Get<ITabContentRegistry>().ReleaseAsync(item.Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static void SetPrivateProperty<T>(object owner, string propertyName, T value)
    {
        var property = owner.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        property!.GetSetMethod(nonPublic: true)!.Invoke(owner, [value]);
    }

    private static T GetPrivateField<T>(object owner, string fieldName) where T : class
    {
        var field = owner.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(owner));
    }

    private sealed class CountingMemoryTrimmer(Action onTrim) : IMemoryTrimmer
    {
        public void TrimProcessMemory() => onTrim();
    }
}
