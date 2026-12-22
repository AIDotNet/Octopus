using System.Globalization;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Sidebar;

namespace Octopus.App.Runtime;

/// <summary>Subagents under the sidebar's session rows and the right-panel subagent inspector.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private ISubagentService? _subagents;

    private void SubscribeSubagents()
    {
        _subagents = AwAppHost.TryGetExisting<ISubagentService>();
        _subagents?.Changed += OnSubagentsChanged;
        _subagents?.Tick += OnSubagentsTick;
        SidebarState.SubagentActivated += OnSidebarSubagentActivated;
        ExplorerState.Subagent.OnSelectSibling = OnSubagentSiblingSelected;
        ExplorerState.Subagent.OnCopyConclusion = OnSubagentConclusionCopied;
        ExplorerState.Subagent.OnClosed = OnSubagentPanelClosed;
    }

    private void UnsubscribeSubagents()
    {
        _subagents?.Changed -= OnSubagentsChanged;
        _subagents?.Tick -= OnSubagentsTick;
        SidebarState.SubagentActivated -= OnSidebarSubagentActivated;
        ExplorerState.Subagent.OnSelectSibling = null;
        ExplorerState.Subagent.OnCopyConclusion = null;
        ExplorerState.Subagent.OnClosed = null;
    }

    /// <summary>Mirrors the subagents of a GUI session into the shared service, which also keeps the machine awake for them.</summary>
    private void PublishSubagents(string itemId, AwAgentGuiTabState state)
    {
        if (_subagents is not { } service)
        {
            return;
        }

        state.ActivityTray.Subagents.CollectionChanged += (_, _) => Publish();
        if (state.ActivityTray.Subagents.Count > 0)
        {
            Publish();
        }

        void Publish()
        {
            if (_disposed)
            {
                return;
            }

            // The tray lists the newest first; the sidebar, like the hook tracker, the oldest.
            service.ReportExternal(itemId, [.. state.ActivityTray.Subagents.Reverse().Select(ToSubagentRun)]);
        }
    }

    private static SubagentRun ToSubagentRun(AwSubagentActivityItem item)
    {
        var state = item switch
        {
            { IsRunning: true } => SubagentState.Running,
            { IsFailed: true } => SubagentState.Failed,
            { IsInterrupted: true } => SubagentState.Interrupted,
            _ => SubagentState.Done,
        };
        return SubagentRun.CreateExternal(
            item.Id,
            item.Name,
            item.StatusText,
            state,
            item.StartedAt ?? DateTimeOffset.Now,
            item.CompletedAt,
            lastAction: item.TraceLines is { Count: > 0 } lines ? lines[^1] : null);
    }

    private List<AwSubagentItem>? BuildSubagentItems(string itemId)
    {
        var runs = _subagents?.Of(itemId) ?? [];
        if (runs.Count == 0)
        {
            return null;
        }

        var now = DateTimeOffset.Now;
        return runs.Select(run => new AwSubagentItem(
            Id: run.Id,
            Type: run.Type,
            Title: run.Description ?? string.Empty,
            Detail: run.State switch
            {
                SubagentState.Running => run.LastAction ?? AppLangResources.Get(AppLangResourceKind.SubagentStarting),
                SubagentState.Done => AppLangResources.Get(AppLangResourceKind.SubagentDone),
                SubagentState.Failed => AppLangResources.Get(AppLangResourceKind.SubagentFailed),
                _ => AppLangResources.Get(AppLangResourceKind.SubagentInterrupted),
            },
            Status: run.State switch
            {
                SubagentState.Running => AwSubagentStatus.Running,
                SubagentState.Done => AwSubagentStatus.Done,
                SubagentState.Failed => AwSubagentStatus.Failed,
                _ => AwSubagentStatus.Interrupted,
            },
            ToolCalls: run.ToolCount,
            Elapsed: FormatSubagentElapsed((run.EndedAt ?? now) - run.StartedAt))).ToList();
    }

    /// <summary><c>42s</c>, <c>1m 12s</c>, <c>1h 05m</c>.</summary>
    internal static string FormatSubagentElapsed(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes:00}m"
            : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds:00}s"
            : $"{(int)span.TotalSeconds}s";
    }

    private void OnSubagentsChanged(object? sender, string itemId) => RunOnUi(() =>
    {
        RefreshSubagentRow(itemId);
        if (ExplorerState.Subagent.HasTarget
            && string.Equals(ExplorerState.Subagent.ParentItemId, itemId, StringComparison.Ordinal)
            && ExplorerState.Subagent.SubagentId is { } activeSubagentId)
        {
            SyncSubagentInspector(itemId, activeSubagentId);
            NotifyStateChanged();
        }
    });

    private void OnSubagentsTick(object? sender, EventArgs e) => RunOnUi(() =>
    {
        // Only elapsed times move here, so a collapsed list costs no sidebar render.
        foreach (var item in _projects.Projects.SelectMany(static p => p.Items).ToList())
        {
            if (SidebarState.AreSubagentsExpanded(item.Id) && _subagents?.Of(item.Id).Any(static r => !r.IsFinished) == true)
            {
                RefreshSubagentRow(item.Id);
            }
        }

        if (ExplorerState.Subagent.HasTarget
            && ExplorerState.ActiveTab == AwExplorerTabKind.Subagent
            && ExplorerState.Subagent.ParentItemId is { } parentId
            && ExplorerState.Subagent.SubagentId is { } activeSubagentId)
        {
            SyncSubagentInspector(parentId, activeSubagentId);
            NotifyStateChanged();
        }
    });

    private void RefreshSubagentRow(string itemId)
    {
        if (!_disposed && _projects.FindProjectOf(itemId) is { } project)
        {
            _ = SidebarState.TryUpdateSessionSubagents(project.Id, itemId, BuildSubagentItems(itemId));
        }
    }

    private void OnSidebarSubagentActivated(object? sender, AwSubagentActivation activation)
    {
        if (_disposed)
        {
            return;
        }

        OnSidebarSessionActivated(sender, activation.Session);
        if (FindAgentSession(activation.Session.Id)?.State is { } state
            && state.ActivityTray.Subagents.Any(s => string.Equals(s.Id, activation.Subagent.Id, StringComparison.Ordinal)))
        {
            state.SelectedSubagentId = activation.Subagent.Id;
        }

        OpenSubagentInspector(activation.Session.Id, activation.Subagent.Id);
    }

    /// <summary>Opens the right-panel subagent inspector for either a hook-tracked terminal subagent or a GUI ACP subagent.</summary>
    public bool OpenSubagentInspector(string parentItemId, string subagentId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!SyncSubagentInspector(parentItemId, subagentId))
        {
            return false;
        }

        if (!LayoutState.ShowSecondarySidebar)
        {
            LayoutState.ToggleSecondarySidebar();
        }

        ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Subagent);
        NotifyStateChanged();
        return true;
    }

    private bool SyncSubagentInspector(string parentItemId, string subagentId)
    {
        var guiState = FindAgentSession(parentItemId)?.State;
        var guiSubagent = guiState?.ActivityTray.Subagents
            .FirstOrDefault(s => string.Equals(s.Id, subagentId, StringComparison.Ordinal));
        var serviceRuns = _subagents?.Of(parentItemId) ?? [];
        var hookRun = serviceRuns.FirstOrDefault(r => string.Equals(r.Id, subagentId, StringComparison.Ordinal));

        if (guiSubagent is null && hookRun is null)
        {
            return false;
        }

        var workingDir = guiState?.WorkingDirectory
            ?? _projects.FindItem(parentItemId)?.WorkingDirectory
            ?? _projects.Current?.Path
            ?? string.Empty;
        var now = DateTimeOffset.Now;

        var siblings = serviceRuns.Count > 0
            ? serviceRuns.Select(r => new AwSubagentSiblingRow(
                Id: r.Id,
                AgentType: r.Type,
                Title: !string.IsNullOrWhiteSpace(r.Description) ? r.Description! : r.Type,
                Status: SubagentStateKey(r.State),
                MetaText: FormatSubagentElapsed((r.EndedAt ?? now) - r.StartedAt),
                IsSelected: string.Equals(r.Id, subagentId, StringComparison.Ordinal))).ToList()
            : guiState?.ActivityTray.Subagents.Reverse().Select(s => new AwSubagentSiblingRow(
                Id: s.Id,
                AgentType: s.Name,
                Title: !string.IsNullOrWhiteSpace(s.StatusText) ? s.StatusText : s.Name,
                Status: GuiSubagentStatusKey(s),
                MetaText: s.EffectiveDurationText,
                IsSelected: string.Equals(s.Id, subagentId, StringComparison.Ordinal))).ToList()
            ?? [];

        var displayTitle = !string.IsNullOrWhiteSpace(hookRun?.Description)
            ? hookRun!.Description!
            : !string.IsNullOrWhiteSpace(guiSubagent?.StatusText)
                ? guiSubagent!.StatusText
                : hookRun?.Type ?? guiSubagent?.Name ?? subagentId;
        var agentType = hookRun?.Type ?? guiSubagent?.Name ?? "subagent";
        var status = hookRun is not null ? SubagentStateKey(hookRun.State) : GuiSubagentStatusKey(guiSubagent!);
        var elapsed = hookRun is not null
            ? FormatSubagentElapsed((hookRun.EndedAt ?? now) - hookRun.StartedAt)
            : guiSubagent!.EffectiveDurationText;
        var toolCount = hookRun?.ToolCount ?? 0;
        var toolsText = toolCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{toolCount} tools")
            : null;
        var fallbackTraces = guiSubagent?.TraceLines?.ToList();
        var fallbackSummary = !string.IsNullOrWhiteSpace(hookRun?.LastAction)
            ? hookRun.LastAction
            : guiSubagent?.StatusText;

        ExplorerState.Subagent.SetTarget(
            parentItemId: parentItemId,
            subagentId: subagentId,
            workingDirectory: workingDir,
            displayTitle: displayTitle,
            agentType: agentType,
            status: status,
            elapsedText: elapsed,
            toolsText: toolsText,
            siblings: siblings,
            transcriptPath: hookRun?.TranscriptPath,
            fallbackTraceLines: fallbackTraces,
            fallbackSummary: fallbackSummary);
        return true;
    }

    private void OnSubagentSiblingSelected(string parentItemId, string subagentId)
    {
        if (_disposed)
        {
            return;
        }

        if (FindAgentSession(parentItemId)?.State is { } state
            && state.ActivityTray.Subagents.Any(s => string.Equals(s.Id, subagentId, StringComparison.Ordinal)))
        {
            state.SelectedSubagentId = subagentId;
        }

        SyncSubagentInspector(parentItemId, subagentId);
        NotifyStateChanged();
    }

    private void OnSubagentConclusionCopied(string conclusion)
    {
        if (!_disposed && !string.IsNullOrWhiteSpace(conclusion))
        {
            _ = _platformServices.Clipboard.SetTextAsync(conclusion);
        }
    }

    private void OnSubagentPanelClosed()
    {
        if (_disposed)
        {
            return;
        }

        ExplorerState.RestoreTabAfterSubagentClose();
        NotifyStateChanged();
    }

    private static string SubagentStateKey(SubagentState state) => state switch
    {
        SubagentState.Done => "done",
        SubagentState.Failed => "failed",
        SubagentState.Interrupted => "interrupted",
        _ => "running",
    };

    private static string GuiSubagentStatusKey(AwSubagentActivityItem item) => item switch
    {
        { IsRunning: true } => "running",
        { IsFailed: true } => "failed",
        { IsInterrupted: true } => "interrupted",
        _ => "done",
    };
}
