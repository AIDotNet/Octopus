using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Runtime;
using Octopus.Runtime.Headless;

namespace Octopus.App.Runtime;

/// <summary>Tasks the workbench starts in a project of the machine they run on, and what can be done with them without leaving it.</summary>
public sealed partial class AwWorkbenchRuntime
{
    /// <summary>Entries of a conversation that surely hold the last answer.</summary>
    private const int OutputEntries = 8;

    private static string NewTaskBranch(string agentId) => $"session/{agentId.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}";

    private static string? NormalizeModelId(string? modelId) =>
        string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();

    private static List<AwAttachmentChip> ToFleetAttachmentChips(IReadOnlyList<string>? paths)
    {
        if (paths is not { Count: > 0 })
        {
            return [];
        }

        var chips = new List<AwAttachmentChip>(paths.Count);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var label = Path.GetFileName(path);
            chips.Add(new AwAttachmentChip(
                Id: "att-" + Guid.NewGuid().ToString("N")[..8],
                Label: string.IsNullOrWhiteSpace(label) ? path : label,
                FullPath: path,
                IsImage: IsImageAttachmentPath(path)));
        }

        return chips;
    }

    private static string FirstLine(string text, IReadOnlyList<string>? attachments = null)
    {
        var line = text.Trim().Split('\n', 2)[0].Trim();
        if (line.Length == 0 && attachments is { Count: > 0 })
        {
            var first = Path.GetFileName(attachments[0]);
            line = string.IsNullOrWhiteSpace(first) ? attachments[0] : first;
        }

        return line.Length > 60 ? line[..60] + "…" : line;
    }

    /// <summary>Runs in the background on this computer. Opening the session later joins the conversation that is already going on.</summary>
    private async Task<string?> StartHereAsync(Project project, FleetDispatch dispatch, CancellationToken cancellationToken)
    {
        if (AwAppHost.TryGet<IRuntimeSessionHost>() is not { } sessions || AwAppHost.TryGet<HeadlessCollabHandler>() is not { } worktrees)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetDispatchNotStarted);
        }

        if (UsageBudget?.CheckLaunch(dispatch.AgentId, project.Path, isBackground: true) is { Allowed: false } blocked)
        {
            return AwUsageBudgetText.Reason(blocked);
        }

        ProjectWorkspace? worktree = null;
        if (!dispatch.InPlace)
        {
            if (await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false) is null
                || string.IsNullOrEmpty(await _git.GetHeadHashAsync(project.Path, cancellationToken).ConfigureAwait(false)))
            {
                return AppLangResources.Format(AppLangResourceKind.FleetDispatchNoGit, project.Name);
            }

            (worktree, var problem) = await worktrees.CreateTaskWorktreeAsync(project, NewTaskBranch(dispatch.AgentId), cancellationToken).ConfigureAwait(false);
            if (worktree is null)
            {
                return problem ?? AppLangResources.Get(AppLangResourceKind.FleetDispatchNotStarted);
            }
        }

        var modelId = NormalizeModelId(dispatch.ModelId);
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = dispatch.AgentId,
            Title = FirstLine(dispatch.Text, dispatch.Attachments),
            Surface = AgentSurface.Gui,
            TabClosed = true,
            WorkspaceId = worktree?.Id,
            WorkingDirectory = worktree?.Path,
            Launch = new AgentLaunchOptions
            {
                Permission = dispatch.Permission,
                Model = modelId,
                ModelPinned = modelId is not null,
            },
        };
        await ChangeProjectsAsync(() =>
        {
            _settings.Update(s => s.Fleet.AddSentTask(item.Id));
            _projects.AddItem(project, item, activate: false);
        }).ConfigureAwait(false);

        string? error = null;
        try
        {
            await AwPastedImages.WhenPathsSavedAsync(dispatch.Attachments, cancellationToken).ConfigureAwait(false);
            var text = worktree is null ? dispatch.Text : dispatch.Text + HeadlessCollabHandler.DescribeWorktree(worktree);
            var isTaken = sessions.GetOrCreateConversationTarget(project, item) is { } target
                && await target.DeliverPromptAsync(text, attachments: dispatch.Attachments, opId: null, dispatch.Permission, CancellationToken.None).ConfigureAwait(false);
            if (!isTaken) error = AppLangResources.Get(AppLangResourceKind.FleetDispatchNotStarted);
        }
        catch (Exception e) when (e is RemoteException or IOException or InvalidOperationException)
        {
            error = e.Message;
        }

        if (error is not null)
        {
            if (worktree is not null) await worktrees.DiscardUnusedWorktreeAsync(project, item, worktree).ConfigureAwait(false);
            // The worktree stays when git finds something in it; a session that never began is of no use either way.
            await ChangeProjectsAsync(() =>
            {
                _projects.RemoveItem(item.Id);
                _settings.Update(s => s.Fleet.SentTasks.Remove(item.Id));
            }).ConfigureAwait(false);
        }

        SyncFromProjectService();
        OnFleetSourceChanged();
        return error;
    }

    /// <summary>For a project that lives on the other machine: its own Octopus keeps the session and the branch.</summary>
    private async Task<string?> StartInRemoteProjectAsync(string hostId, Project project, FleetDispatch dispatch, CancellationToken cancellationToken)
    {
        if (FleetClients?.ClientOf(hostId) is not { } client || EnsureRemoteProjectsBridge() is not { } bridge || project.RemoteId is not { Length: > 0 } remoteId)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetReasonOffline);
        }

        if (!dispatch.InPlace && !client.SupportsWorkspaces)
        {
            return AppLangResources.Get(AppLangResourceKind.FleetDispatchOldHost);
        }

        WorkspaceMessage? worktree = null;
        ProjectItem? item = null;
        try
        {
            if (!dispatch.InPlace)
            {
                worktree = await client.CreateWorkspaceAsync(
                    new CreateWorkspaceMessage { ProjectId = remoteId, BranchName = NewTaskBranch(dispatch.AgentId), IsDelegated = true }, cancellationToken).ConfigureAwait(false);
            }

            var modelId = NormalizeModelId(dispatch.ModelId);
            item = await bridge.CreateItemAsync(
                project,
                dispatch.AgentId,
                new AgentLaunchOptions
                {
                    Permission = dispatch.Permission,
                    Model = modelId,
                    ModelPinned = modelId is not null,
                    Surface = AgentSurface.Gui,
                },
                worktree?.Id,
                FirstLine(dispatch.Text, dispatch.Attachments),
                activate: false,
                cancellationToken).ConfigureAwait(false) ?? throw new IOException(AppLangResources.Get(AppLangResourceKind.FleetReasonOffline));
            await ChangeProjectsAsync(() => _settings.Update(s => s.Fleet.AddSentTask(item.Id))).ConfigureAwait(false);
            List<string>? uploadedAttachments = null;
            if (dispatch.Attachments is { Count: > 0 })
            {
                var endpoint = new Octopus.App.AgentGui.Live.AwRemoteConversationEndpoint(
                    client, item.Id, static _ => Task.CompletedTask, static _ => Task.CompletedTask);
                var uploaded = await endpoint.UploadAttachmentsAsync(ToFleetAttachmentChips(dispatch.Attachments), cancellationToken).ConfigureAwait(false);
                if (uploaded.Count > 0) uploadedAttachments = uploaded;
            }

            // Not cancellable: from here on the agent may already be at work.
            await client.SendPromptAsync(item.Id, dispatch.Text, uploadedAttachments, CancellationToken.None).ConfigureAwait(false);
            ActivityService?.ReportRemote(item.Id, ItemActivity.Working);
            return null;
        }
        catch (Exception e) when (IsDeviceSessionFailure(e) || e is OperationCanceledException or TimeoutException)
        {
            // Once there is a session, the user can see in it what arrived.
            if (item is null && worktree is not null) await DropRemoteWorktreeAsync(client, remoteId, worktree.Id).ConfigureAwait(false);
            return e is OperationCanceledException ? AppLangResources.Get(AppLangResourceKind.SessionDeviceCancelled) : e.Message;
        }
        finally
        {
            SyncFromProjectService();
            OnFleetSourceChanged();
        }
    }

    private static async Task DropRemoteWorktreeAsync(Octopus.Remote.Client.RemoteHostClient client, string projectId, string workspaceId)
    {
        try
        {
            _ = await client.RemoveWorkspaceAsync(new RemoveWorkspaceMessage { ProjectId = projectId, WorkspaceId = workspaceId, DeleteBranch = true }).ConfigureAwait(false);
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            // The machine keeps an empty worktree, which its own cleanup finds.
        }
    }

    /// <summary>The worktree of a task on this computer.</summary>
    private (Project Project, ProjectWorkspace Workspace)? FindTaskWorktreeHere(FleetTask task) =>
        task is { IsSent: true, WorkspaceId: not null }
        && _projects.Projects.FirstOrDefault(p => p.Id == task.ProjectId) is { } project
        && ExecutionTargets.FindWorkspace(project, task.WorkspaceId) is { Device: null } workspace
            ? (project, workspace)
            : null;

    /// <summary>Finds out which finished worktrees of this computer hold work that is not merged yet. Asked once per finished turn.</summary>
    private async Task ProbeWorktreesHereAsync(CancellationToken cancellationToken)
    {
        var asked = await _platformServices.Dispatcher.InvokeAsync(
            () => Task.FromResult(ReadFleetTasks().Tasks
                .Where(static t => t.State is FleetTaskState.ToMerge or FleetTaskState.Done)
                .Select(t => (Found: FindTaskWorktreeHere(t), Item: _projects.FindItem(t.Id)))
                .Where(static x => x is { Found: not null, Item: not null })
                .Select(static x => (x.Found!.Value.Workspace, Stamp: $"{x.Item!.LastCompletedAt:O}|{x.Found.Value.Workspace.FetchedHeadSha}"))
                .Where(x => !_fleetWorktrees.TryGetValue(x.Workspace.Id, out var known) || known.Stamp != x.Stamp)
                .ToList()),
            cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(asked.Select(async x => _fleetWorktrees[x.Workspace.Id] = (x.Stamp, new FleetWorktreeFacts(await HasUnmergedWorkAsync(x.Workspace, cancellationToken).ConfigureAwait(false)))))
            .ConfigureAwait(false);
    }

    private async Task<bool> HasUnmergedWorkAsync(ProjectWorkspace workspace, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(workspace.Path))
        {
            return false;
        }

        var head = await _git.GetHeadHashAsync(workspace.Path, cancellationToken).ConfigureAwait(false);
        return head != workspace.InitialHead && head != workspace.FetchedHeadSha
            || await _git.GetStatusAsync(workspace.Path, cancellationToken).ConfigureAwait(false) is { Changes.Count: > 0 };
    }

    private async Task<string?> MergeWorktreeHereAsync(FleetTask task, Project project, ProjectWorkspace workspace)
    {
        if (await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false) is not { } root)
        {
            return AppLangResources.Format(AppLangResourceKind.FleetDispatchNoGit, project.Name);
        }

        if (!await HasUnmergedWorkAsync(workspace, CancellationToken.None).ConfigureAwait(false))
        {
            _ = _fleetWorktrees.TryRemove(workspace.Id, out _);
            await ProbeWorktreesHereAsync(CancellationToken.None).ConfigureAwait(false);
            return AppLangResources.Get(AppLangResourceKind.FleetMergeNothing);
        }

        var there = await _git.GetStatusAsync(workspace.Path).ConfigureAwait(false);
        // The agent may have switched to a branch of its own.
        var branch = there?.Branch is { Length: > 0 } current ? current : workspace.Branch;
        var into = (await _git.GetStatusAsync(root).ConfigureAwait(false))?.Branch ?? "HEAD";
        var body = AppLangResources.Format(AppLangResourceKind.FleetMergeBody, branch, into, project.Name);
        var changed = there?.Changes.Select(static c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0;
        if (changed > 0) body += "\n\n" + AppLangResources.Format(AppLangResourceKind.FleetMergeUncommitted, changed);
        if (!await Dialogs.ConfirmAsync(AppLangResources.Get(AppLangResourceKind.FleetMergeTitle), body, AppLangResources.Get(AppLangResourceKind.FleetMerge)).ConfigureAwait(false))
        {
            return null;
        }

        if (changed > 0)
        {
            var saved = await _git.StageAsync(workspace.Path, ["."]).ConfigureAwait(false);
            if (saved.Succeeded) saved = await _git.CommitAsync(workspace.Path, task.Title).ConfigureAwait(false);
            if (!saved.Succeeded) return AppLangResources.Format(AppLangResourceKind.FleetMergeFailed, saved.Error ?? "?");
        }

        var head = await _git.GetHeadHashAsync(workspace.Path).ConfigureAwait(false);
        var merged = await _git.MergeAsync(root, branch).ConfigureAwait(false);
        if (!merged.Succeeded)
        {
            return AppLangResources.Format(AppLangResourceKind.FleetMergeFailed, merged.Error ?? "?");
        }

        await ChangeProjectsAsync(() =>
        {
            workspace.FetchedHeadSha = head;
            _projects.UpdateWorkspace(project, workspace);
        }).ConfigureAwait(false);
        await ProbeWorktreesHereAsync(CancellationToken.None).ConfigureAwait(false);
        return null;
    }

    private Task ForgetSentTaskAsync(string itemId) => ChangeProjectsAsync(() =>
    {
        _settings.Update(s => s.Fleet.SentTasks.Remove(itemId));
        OnFleetSourceChanged();
    });

    public FleetTaskSessionHandle? OpenTaskSessionView(FleetTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (_disposed
            || _projects.FindProjectOf(task.Id) is not { } project
            || _projects.FindItem(task.Id) is not { Kind: ProjectItemKind.Agent } item
            || item.Surface == AgentSurface.Terminal)
        {
            return null;
        }

        var isRemote = ExecutionTargets.For(project, item).IsRemote;
        if (isRemote && EnsureRemoteProjectsBridge() is null)
        {
            return null;
        }

        var isExisting = TabRegistry.Find(item.Id) is not null;
        var isLiveHeadless = EffectiveHeadlessAcpManager?.Find(item.Id) is not null;
        // Viewing a finished idle local card should show its saved timeline without spawning a new CLI process until the user sends a prompt.
        var shouldDeferAutoConnect = !isExisting && !isLiveHeadless && !isRemote
            && task.State is FleetTaskState.Done or FleetTaskState.Finished or FleetTaskState.ToMerge or FleetTaskState.Failed;
        if (shouldDeferAutoConnect)
        {
            _deferredAutoConnectItems.Add(item.Id);
        }

        Workspace.IAwTabContent content;
        try
        {
            content = TabRegistry.GetOrCreate(project, item);
        }
        finally
        {
            _deferredAutoConnectItems.Remove(item.Id);
        }

        var view = content.CreateView();
        if (view is AwAgentGuiTabView tabView)
        {
            tabView.IsCompactCard = true;
            tabView.OnActivateCollabParent = WrapLeaveFleet(tabView.OnActivateCollabParent);
            tabView.OnOpenDiff = WrapLeaveFleet(tabView.OnOpenDiff);
            tabView.OnOpenFilePath = WrapLeaveFleet(tabView.OnOpenFilePath);
            tabView.OnFocusCollab = WrapLeaveFleet(tabView.OnFocusCollab);
            tabView.OnOpenSettings = WrapLeaveFleet(tabView.OnOpenSettings);
            tabView.OnOpenCollab = WrapLeaveFleet(tabView.OnOpenCollab);
            tabView.OnOpenPlan = WrapLeaveFleet(tabView.OnOpenPlan);
            tabView.OnOpenImpactedFileDiff = WrapLeaveFleet(tabView.OnOpenImpactedFileDiff);
            tabView.OnOpenImpactedFilePath = WrapLeaveFleet(tabView.OnOpenImpactedFilePath);
            tabView.OnFocusTaskOwner = WrapLeaveFleet(tabView.OnFocusTaskOwner);
            tabView.OnSelectSubagent = WrapLeaveFleet(tabView.OnSelectSubagent);
            tabView.OnNewSession = WrapLeaveFleet(tabView.OnNewSession);
            tabView.OnContinueInTerminal = WrapLeaveFleet(tabView.OnContinueInTerminal);
        }
        else if (view is AwRemoteAgentGuiTabView remoteView)
        {
            remoteView.IsCompactCard = true;
            remoteView.OnSwitchToHostDevice = WrapLeaveFleet(remoteView.OnSwitchToHostDevice);
            remoteView.OnJumpToParent = WrapLeaveFleet(remoteView.OnJumpToParent);
        }
        else
        {
            if (!isExisting)
            {
                TabRegistry.Detach(item.Id);
            }

            return null;
        }

        content.SetHostVisible(true);
        return new FleetTaskSessionHandle(view, onDispose: () =>
        {
            if (_disposed)
            {
                return;
            }

            var activeDockItemId = SidebarState.IsBotMode
                ? (_activeBotDock ?? ResolveActiveBotDockOrNull())?.ActivePane?.Id
                : ActiveProjectDock?.ActivePane?.Id;
            if (!IsFleetMode && string.Equals(activeDockItemId, item.Id, StringComparison.Ordinal))
            {
                return;
            }

            if (isExisting)
            {
                content.SetHostVisible(false);
                content.DetachView();
            }
            else
            {
                TabRegistry.Detach(item.Id);
            }
        });
    }

    private Action? WrapLeaveFleet(Action? action) =>
        action is null
            ? null
            : () =>
            {
                CloseFleet();
                action();
            };

    private Action<T>? WrapLeaveFleet<T>(Action<T>? action) =>
        action is null
            ? null
            : value =>
            {
                CloseFleet();
                action(value);
            };

    public async Task<string?> ReadOutputAsync(FleetTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (_agentSessions.TryGetValue(task.Id, out var controller))
        {
            return await _platformServices.Dispatcher.InvokeAsync(
                () => Task.FromResult(controller.State.Messages.LastOrDefault(static m => m.Kind == AwTimelineItemKind.Assistant)?.EffectiveSearchableText is { Length: > 0 } text ? text : null),
                cancellationToken).ConfigureAwait(false);
        }

        if (EffectiveHeadlessAcpManager?.Find(task.Id) is { } conversation)
        {
            return LastAnswer(conversation.ReadHistory(new AcpHistoryRequestMessage { ItemId = task.Id, Limit = OutputEntries }).Entries);
        }

        if (DeviceKeys.Parse(task.DeviceKey) is not (ProjectLocationKind.Remote, { } hostId) || FleetClients?.ClientOf(hostId) is not { SupportsAcpGui: true } client)
        {
            return null;
        }

        try
        {
            return LastAnswer((await client.ReadConversationHistoryAsync(task.Id, beforeId: null, OutputEntries, cancellationToken).ConfigureAwait(false)).Entries);
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            return null;
        }
    }

    /// <summary>What the agent said last. While it works that is its latest remark, because the answer comes at the end.</summary>
    internal static string? LastAnswer(IReadOnlyList<AcpEntryMessage> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries.Reverse())
        {
            if (entry.Kind == AcpEntryKinds.User)
            {
                // An older answer belongs to an older question.
                return null;
            }

            if (entry.Kind != AcpEntryKinds.Assistant)
            {
                continue;
            }

            var said = entry.Blocks?.LastOrDefault(static b => b.Kind == AcpBlockKinds.Markdown && !string.IsNullOrWhiteSpace(b.Text))?.Text;
            string?[] texts = [said, entry.Text, entry.Notes?.LastOrDefault()?.Text, entry.ErrorText];
            if (texts.FirstOrDefault(static t => !string.IsNullOrWhiteSpace(t)) is { } text) return text;
        }

        return null;
    }

    public async Task<string?> SendFollowUpAsync(FleetTask task, string text)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        try
        {
            if (DeviceKeys.Parse(task.DeviceKey) is (ProjectLocationKind.Remote, { } hostId))
            {
                if (FleetClients?.ClientOf(hostId) is not { } client)
                {
                    return AppLangResources.Get(AppLangResourceKind.FleetReasonOffline);
                }

                await client.SendPromptAsync(task.Id, text).ConfigureAwait(false);
                return null;
            }

            // An open tab owns the session; a second process would fight with it over the same conversation.
            var isTaken = _agentSessions.TryGetValue(task.Id, out var controller)
                ? await ((ICollabSessionBridge)controller).DeliverCollabPromptAsync(text).ConfigureAwait(false)
                : _projects.FindProjectOf(task.Id) is { } project && _projects.FindItem(task.Id) is { } item
                    && AwAppHost.TryGet<IRuntimeSessionHost>()?.GetOrCreateConversationTarget(project, item) is { } target
                    && await target.DeliverPromptAsync(text, attachments: null, opId: null, permissionOverride: null, CancellationToken.None).ConfigureAwait(false);
            return isTaken ? null : AppLangResources.Get(AppLangResourceKind.FleetFollowUpFailed);
        }
        catch (Exception e) when (IsFleetProbeFailure(e))
        {
            return e.Message;
        }
    }

    // Only "once": a lasting permission is chosen in the session, where its scope is shown.
    private static FleetApproval ToFleetApproval(PendingApprovalMessage approval) => new(
        approval.EntryId,
        approval.Title,
        approval.Detail ?? "",
        approval.Warning,
        approval.Kind == "permission" ? approval.Options.FirstOrDefault(static o => o.Detail == "allow_once")?.Id : null,
        approval.Kind == "permission" ? approval.Options.FirstOrDefault(static o => o.Detail == "reject_once")?.Id : null);
}
