using System.Text.Json.Nodes;
using Octopus.App.Activity;
using Octopus.App.Collab.Tools;
using Octopus.App.Remote;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Collab;

public sealed partial class CollabCoordinator
{
    private sealed record ResolvedDelegatedWorkspace(
        Project Project,
        ProjectWorkspace Workspace,
        CollabTaskRecord? Task);

    /// <summary>
    /// Resolves a delegated workspace target (<c>task_id</c>, <c>session_id</c>, or <c>workspace_id</c>) and enforces strict
    /// ownership boundaries: the workspace must belong to the caller's local project, be marked <see cref="ProjectWorkspace.IsDelegated"/>,
    /// and be owned by <paramref name="callerItemId"/> (directly or as an ancestor delegator).
    /// </summary>
    private bool TryResolveOwnedDelegatedWorkspace(
        string callerItemId,
        CollabWorkspaceTargetRequest target,
        out ResolvedDelegatedWorkspace? resolved,
        out string? error)
    {
        resolved = null;
        var callerProject = _index.FindProjectOf(callerItemId);
        if (callerProject is null || !ProjectLocation.IsOnThisComputer(callerProject))
        {
            error = "Workspace operations require a session in a local project on this computer.";
            return false;
        }

        var requestedSession = string.IsNullOrWhiteSpace(target.SessionId) ? null : target.SessionId;
        var requestedWorkspace = string.IsNullOrWhiteSpace(target.WorkspaceId) ? null : target.WorkspaceId;
        CollabTaskRecord? task;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(target.TaskId))
            {
                if (!_ledger.Tasks.TryGetValue(target.TaskId, out task))
                {
                    error = $"Delegated task '{target.TaskId}' was not found.";
                    return false;
                }
            }
            else
            {
                task = _ledger.Tasks.Values
                    .Where(t => requestedSession is not null
                        ? string.Equals(t.TargetItemId, requestedSession, StringComparison.Ordinal)
                        : requestedWorkspace is not null && string.Equals(t.WorkspaceId, requestedWorkspace, StringComparison.Ordinal))
                    .OrderByDescending(t => t.CreatedAt)
                    .FirstOrDefault();
            }

            if (task is not null && !IsCallerAuthorizedForTaskLocked(callerProject, callerItemId, task))
            {
                error = "Forbidden: that delegation is owned by another session.";
                return false;
            }
        }

        const string selectorMismatch = "The task_id, session_id, and workspace_id selectors must identify the same delegation.";
        if (task is not null && requestedSession is not null
            && !string.Equals(requestedSession, task.TargetItemId, StringComparison.Ordinal))
        {
            error = selectorMismatch;
            return false;
        }

        var sessionId = task?.TargetItemId ?? requestedSession;
        var targetItem = sessionId is null ? null : callerProject.Items.FirstOrDefault(item =>
            string.Equals(item.Id, sessionId, StringComparison.Ordinal));
        var recordedWorkspace = task?.WorkspaceId;
        ProjectWorkspace? workspace;
        if (!string.IsNullOrWhiteSpace(recordedWorkspace))
        {
            workspace = _index.FindWorkspace(callerProject, recordedWorkspace);
        }
        else if (task?.WorktreeBranch is { Length: > 0 } branch)
        {
            // Older tasks can lack a workspace id. Derive the match from recorded Git identity without
            // letting request selectors choose a different workspace. Require an unambiguous match.
            var matches = callerProject.Workspaces.Where(candidate =>
                candidate.IsDelegated && string.Equals(candidate.Branch, branch, StringComparison.Ordinal)
                && (task.RemoteHostId is null
                    ? !candidate.IsOnOtherDevice()
                        && (task.WorktreePath is null || SameFilesystemPath(candidate.Path, task.WorktreePath))
                    : string.Equals(candidate.Device?.HostId, task.RemoteHostId, StringComparison.Ordinal)))
                .Take(2)
                .ToArray();
            workspace = matches.Length == 1 ? matches[0] : null;
        }
        else
        {
            // A task for a shared or reused session supplies no workspace authority of its own.
            // When a session was selected, resolve from its project item, never a separate request id.
            var workspaceId = sessionId is null ? requestedWorkspace : targetItem?.WorkspaceId;
            workspace = workspaceId is null ? null : _index.FindWorkspace(callerProject, workspaceId);
        }

        if (workspace is null)
        {
            error = "No delegated branch workspace was found for that target in your project (it may have been shared or already removed).";
            return false;
        }
        if ((requestedWorkspace is not null && !string.Equals(requestedWorkspace, workspace.Id, StringComparison.Ordinal))
            || (requestedSession is not null && targetItem is not null
                && !string.Equals(targetItem.WorkspaceId, workspace.Id, StringComparison.Ordinal)))
        {
            error = selectorMismatch;
            return false;
        }
        if (!workspace.IsDelegated)
        {
            error = $"Forbidden: workspace '{workspace.DisplayName}' is a user-managed workspace, not a delegated workspace.";
            return false;
        }

        // Only a task bound to this workspace can confer its authorization. Old and reused sessions can
        // fall back to structural lineage, but only through items that actually belong to this workspace.
        var taskOwnsWorkspace = task is not null
            && (!string.IsNullOrWhiteSpace(recordedWorkspace)
                || (task.WorktreeBranch is { Length: > 0 }
                    && string.Equals(targetItem?.WorkspaceId, workspace.Id, StringComparison.Ordinal)));
        if (!taskOwnsWorkspace && !callerProject.Items.Any(item =>
                string.Equals(item.WorkspaceId, workspace.Id, StringComparison.Ordinal)
                && IsStructuralAncestor(callerProject, callerItemId, item.Id)))
        {
            error = $"Forbidden: workspace '{workspace.DisplayName}' does not belong to your session's delegation tree.";
            return false;
        }

        resolved = new ResolvedDelegatedWorkspace(callerProject, workspace, taskOwnsWorkspace ? task : null);
        error = null;
        return true;
    }

    private bool IsCallerAuthorizedForTaskLocked(Project project, string callerItemId, CollabTaskRecord task)
    {
        var current = task;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(current.TaskId))
        {
            if (string.Equals(current.CallerItemId, callerItemId, StringComparison.Ordinal)
                || IsStructuralAncestor(project, callerItemId, current.CallerItemId))
            {
                return true;
            }
            // Only the recorded parent delivery may confer authority. A later task reusing the same
            // session is not part of this task's ancestry.
            if (_ledger.GetParentTaskId(current.TaskId) is not { } parentId
                || !_ledger.Tasks.TryGetValue(parentId, out var parent)
                || !string.Equals(parent.TargetItemId, current.CallerItemId, StringComparison.Ordinal))
            {
                break;
            }
            current = parent;
        }
        return false;
    }

    private static bool IsStructuralAncestor(Project project, string ancestorId, string itemId)
    {
        if (string.Equals(ancestorId, itemId, StringComparison.Ordinal)) return false;
        var current = project.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal))?.ParentItemId;
        HashSet<string> visited = [with(StringComparer.Ordinal), itemId];
        while (!string.IsNullOrEmpty(current) && visited.Add(current))
        {
            if (string.Equals(current, ancestorId, StringComparison.Ordinal)) return true;
            current = project.Items.FirstOrDefault(i => string.Equals(i.Id, current, StringComparison.Ordinal))?.ParentItemId;
        }
        return false;
    }

    public async Task<JsonObject> GetWorkspaceStatusAsync(string callerItemId, CollabWorkspaceTargetRequest request, CancellationToken ct)
    {
        if (!TryResolveOwnedDelegatedWorkspace(callerItemId, request, out var resolved, out var error))
        {
            return ToolError(error!);
        }

        var project = resolved!.Project;
        var workspace = resolved.Workspace;
        var task = resolved.Task;

        if (workspace.IsOnOtherDevice())
        {
            if (RemoteHosts is not { } remotes)
            {
                return ToolError("Other computers are not available in this build of Octopus.");
            }
            var device = workspace.Device!;
            DeviceWorkspaceStatus status;
            try
            {
                status = await remotes.GetDeviceWorkspaceStatusAsync(project, workspace, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return ToolError($"Could not query workspace status on {remotes.HostName(device.HostId)}: {e.Message}");
            }

            var hostName = string.IsNullOrWhiteSpace(device.HostName) ? remotes.HostName(device.HostId) : device.HostName;
            var remoteBranch = status.Branch ?? workspace.Branch;
            var expectedLocalBranch = ExpectedLocalFetchedBranch(hostName, remoteBranch, task);
            var (localHeadSha, isHeadFetchedLocally) = await CheckLocalFetchStateAsync(
                project.Path,
                expectedLocalBranch,
                status.HeadSha,
                task?.FetchedHeadSha,
                ct).ConfigureAwait(false);

            var payload = new JsonObject
            {
                ["workspace_id"] = workspace.Id,
                ["task_id"] = task?.TaskId,
                ["location"] = "device",
                ["device_id"] = device.HostId,
                ["host"] = hostName,
                ["remote_branch"] = remoteBranch,
                ["base_commit"] = workspace.InitialHead ?? task?.BaseCommit,
                ["reachable"] = status.Reachable,
                ["exists"] = status.Exists,
                ["head_sha"] = status.HeadSha,
                ["changed_files"] = status.ChangedFiles,
                ["running_items"] = status.RunningItems,
                ["ahead"] = status.Ahead,
                ["local_branch"] = localHeadSha is not null ? expectedLocalBranch : task?.FetchedLocalBranch,
                ["local_head_sha"] = localHeadSha ?? task?.FetchedHeadSha,
                ["is_head_fetched_locally"] = isHeadFetchedLocally,
            };
            if (!string.IsNullOrWhiteSpace(status.Error)) payload["error"] = status.Error;
            return ToolOk(payload);
        }
        else
        {
            var exists = Directory.Exists(workspace.Path);
            string? headSha = null;
            var changedFiles = 0;
            var ahead = -1;
            if (exists && _git is not null)
            {
                headSha = await _git.GetHeadHashAsync(workspace.Path, ct).ConfigureAwait(false);
                var gitStatus = await _git.GetStatusAsync(workspace.Path, ct).ConfigureAwait(false);
                changedFiles = gitStatus?.Changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0;
                ahead = gitStatus is { Upstream.Length: > 0 } ? gitStatus.Ahead : -1;
            }
            var runningItems = CountRunningItemsInWorkspace(project, workspace.Id);
            return ToolOk(new JsonObject
            {
                ["workspace_id"] = workspace.Id,
                ["task_id"] = task?.TaskId,
                ["location"] = "local",
                ["local_branch"] = workspace.Branch,
                ["working_directory"] = workspace.Path,
                ["base_commit"] = workspace.InitialHead ?? task?.BaseCommit,
                ["reachable"] = true,
                ["exists"] = exists,
                ["head_sha"] = headSha,
                ["changed_files"] = changedFiles,
                ["running_items"] = runningItems,
                ["ahead"] = ahead,
                ["is_head_fetched_locally"] = true,
            });
        }
    }

    public async Task<JsonObject> FetchWorkspaceAsync(string callerItemId, CollabWorkspaceFetchRequest request, CancellationToken ct)
    {
        if (!TryResolveOwnedDelegatedWorkspace(
                callerItemId,
                new CollabWorkspaceTargetRequest(request.TaskId, request.SessionId, request.WorkspaceId),
                out var resolved,
                out var error))
        {
            return ToolError(error!);
        }

        var project = resolved!.Project;
        var workspace = resolved.Workspace;
        var task = resolved.Task;

        if (!workspace.IsOnOtherDevice())
        {
            string? headSha = null;
            if (Directory.Exists(workspace.Path) && _git is not null)
            {
                headSha = await _git.GetHeadHashAsync(workspace.Path, ct).ConfigureAwait(false);
            }
            return ToolOk(new JsonObject
            {
                ["fetched"] = true,
                ["already_local"] = true,
                ["workspace_id"] = workspace.Id,
                ["task_id"] = task?.TaskId,
                ["local_branch"] = workspace.Branch,
                ["working_directory"] = workspace.Path,
                ["head_sha"] = headSha,
                ["base_commit"] = workspace.InitialHead ?? task?.BaseCommit,
                ["note"] = $"Branch '{workspace.Branch}' is already on this computer.",
            });
        }

        if (RemoteHosts is not { } remotes)
        {
            return ToolError("Other computers are not available in this build of Octopus.");
        }

        var device = workspace.Device!;
        var hostName = string.IsNullOrWhiteSpace(device.HostName) ? remotes.HostName(device.HostId) : device.HostName;
        DeviceFetchResult fetched;
        try
        {
            fetched = await remotes.FetchDeviceWorkspaceAsync(project, workspace, request.CommitDirty, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"Could not fetch workspace from {hostName}: {e.Message}");
        }

        if (!fetched.Succeeded || string.IsNullOrWhiteSpace(fetched.LocalBranch))
        {
            return ToolError(fetched.Error ?? $"Fetching workspace from {hostName} failed.");
        }

        if (task is not null)
        {
            RecordTaskFetchResult(task, fetched);
        }

        var payload = new JsonObject
        {
            ["fetched"] = true,
            ["already_local"] = false,
            ["workspace_id"] = workspace.Id,
            ["task_id"] = task?.TaskId,
            ["device_id"] = device.HostId,
            ["host"] = hostName,
            ["remote_branch"] = workspace.Branch,
            ["local_branch"] = fetched.LocalBranch,
            ["head_sha"] = fetched.HeadSha,
            ["base_commit"] = workspace.InitialHead ?? task?.BaseCommit,
            ["diff_stat"] = fetched.DiffStat,
            ["committed_dirty"] = fetched.Committed,
            ["left_uncommitted"] = fetched.LeftUncommitted,
            ["note"] = fetched.LeftUncommitted > 0
                ? $"Fetched committed work into local branch '{fetched.LocalBranch}'. {fetched.LeftUncommitted} uncommitted file(s) remain on {hostName}; pass commit_dirty=true to include them. Nothing was merged into your current branch."
                : $"Commits are now on local branch '{fetched.LocalBranch}'. Inspect, test, or merge with your local git tools; nothing was merged into your current branch.",
        };
        return ToolOk(payload);
    }

    public async Task<JsonObject> RemoveWorkspaceAsync(string callerItemId, CollabWorkspaceRemoveRequest request, CancellationToken ct)
    {
        if (!TryResolveOwnedDelegatedWorkspace(
                callerItemId,
                new CollabWorkspaceTargetRequest(request.TaskId, request.SessionId, request.WorkspaceId),
                out var resolved,
                out var error))
        {
            return ToolError(error!);
        }

        var project = resolved!.Project;
        var workspace = resolved.Workspace;
        var task = resolved.Task;

        if (workspace.IsOnOtherDevice())
        {
            if (RemoteHosts is not { } remotes)
            {
                return ToolError("Other computers are not available in this build of Octopus.");
            }
            var device = workspace.Device!;
            var hostName = string.IsNullOrWhiteSpace(device.HostName) ? remotes.HostName(device.HostId) : device.HostName;

            DeviceWorkspaceStatus status;
            try
            {
                status = await remotes.GetDeviceWorkspaceStatusAsync(project, workspace, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                status = new DeviceWorkspaceStatus(false, true, 0, 0, -1, e.Message);
            }

            if (!status.Reachable)
            {
                if (!request.ForgetIfOffline)
                {
                    return ToolOk(new JsonObject
                    {
                        ["removed"] = false,
                        ["kept"] = true,
                        ["reason"] = "host_unreachable",
                        ["workspace_id"] = workspace.Id,
                        ["task_id"] = task?.TaskId,
                        ["device_id"] = device.HostId,
                        ["host"] = hostName,
                        ["error"] = status.Error ?? $"{hostName} is unreachable right now.",
                        ["note"] = "Retry when the host is online, or pass forget_if_offline=true to remove only the local sidebar record.",
                    });
                }

                await remotes.ForgetDeviceWorkspaceAsync(project, workspace).ConfigureAwait(false);
                RaiseChanged(callerItemId);
                return ToolOk(new JsonObject
                {
                    ["removed"] = false,
                    ["remote_removed"] = false,
                    ["local_record_removed"] = true,
                    ["workspace_id"] = workspace.Id,
                    ["task_id"] = task?.TaskId,
                    ["device_id"] = device.HostId,
                    ["host"] = hostName,
                    ["note"] = $"Removed the local sidebar record only; the worktree on {hostName} was not touched because the host was unreachable.",
                });
            }

            var remoteBranch = status.Branch ?? workspace.Branch;
            var expectedLocalBranch = ExpectedLocalFetchedBranch(hostName, remoteBranch, task);
            var (_, isHeadFetchedLocally) = await CheckLocalFetchStateAsync(
                project.Path,
                expectedLocalBranch,
                status.HeadSha,
                task?.FetchedHeadSha,
                ct).ConfigureAwait(false);

            var hasUnfetchedCommits = status.Exists
                && !string.IsNullOrWhiteSpace(status.HeadSha)
                && !string.Equals(status.HeadSha, workspace.InitialHead ?? task?.BaseCommit, StringComparison.OrdinalIgnoreCase)
                && !isHeadFetchedLocally;

            if (!request.Force && status.Exists)
            {
                if (status.RunningItems > 0)
                {
                    return ToolOk(new JsonObject
                    {
                        ["removed"] = false,
                        ["kept"] = true,
                        ["reason"] = "running_sessions",
                        ["workspace_id"] = workspace.Id,
                        ["task_id"] = task?.TaskId,
                        ["running_items"] = status.RunningItems,
                        ["changed_files"] = status.ChangedFiles,
                        ["note"] = $"Kept workspace on {hostName} because {status.RunningItems} session(s) are still running. Wait/cancel them first or pass force=true.",
                    });
                }
                if (status.ChangedFiles > 0)
                {
                    return ToolOk(new JsonObject
                    {
                        ["removed"] = false,
                        ["kept"] = true,
                        ["reason"] = "uncommitted_changes",
                        ["workspace_id"] = workspace.Id,
                        ["task_id"] = task?.TaskId,
                        ["changed_files"] = status.ChangedFiles,
                        ["note"] = $"Kept workspace on {hostName} because {status.ChangedFiles} uncommitted file(s) exist. Call fetch_workspace(commit_dirty=true) first or pass force=true to discard them.",
                    });
                }
                if (hasUnfetchedCommits)
                {
                    return ToolOk(new JsonObject
                    {
                        ["removed"] = false,
                        ["kept"] = true,
                        ["reason"] = "unfetched_commits",
                        ["workspace_id"] = workspace.Id,
                        ["task_id"] = task?.TaskId,
                        ["head_sha"] = status.HeadSha,
                        ["base_commit"] = workspace.InitialHead ?? task?.BaseCommit,
                        ["note"] = $"Kept workspace on {hostName} because commit {ShortSha(status.HeadSha!)} has not been fetched to this computer yet. Call fetch_workspace first or pass force=true to abandon it.",
                    });
                }
            }

            // Remote branches created for delegated worktrees are merged on the controller, never on the remote host;
            // once verified fetched locally (or forced), pass forceDeleteBranch=true so collab/* does not linger there.
            var forceDeleteRemoteBranch = request.DeleteBranch && (request.Force || isHeadFetchedLocally || !hasUnfetchedCommits);
            DeviceWorkspaceRemoval removal;
            try
            {
                removal = await remotes.RemoveDeviceWorkspaceAsync(
                    project,
                    workspace,
                    request.Force,
                    request.DeleteBranch,
                    forceDeleteRemoteBranch,
                    ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return ToolError($"Could not remove workspace on {hostName}: {e.Message}");
            }

            if (!removal.Removed)
            {
                return ToolOk(new JsonObject
                {
                    ["removed"] = false,
                    ["kept"] = removal.Kept,
                    ["reason"] = removal.Kept ? "host_kept" : "remove_failed",
                    ["workspace_id"] = workspace.Id,
                    ["task_id"] = task?.TaskId,
                    ["error"] = removal.Error,
                });
            }

            var localBranchDeleted = false;
            string? localBranchKeptReason = null;
            if (request.DeleteLocalFetchedBranch && !string.IsNullOrWhiteSpace(expectedLocalBranch))
            {
                (localBranchDeleted, localBranchKeptReason) = await TryDeleteMergedLocalBranchAsync(project.Path, expectedLocalBranch, ct).ConfigureAwait(false);
            }

            RaiseChanged(callerItemId);
            var ok = new JsonObject
            {
                ["removed"] = true,
                ["kept"] = false,
                ["workspace_id"] = workspace.Id,
                ["task_id"] = task?.TaskId,
                ["device_id"] = device.HostId,
                ["host"] = hostName,
                ["remote_branch"] = remoteBranch,
                ["remote_branch_deleted"] = removal.BranchDeleted,
                ["local_record_removed"] = true,
                ["local_branch_deleted"] = localBranchDeleted,
            };
            if (localBranchKeptReason is not null) ok["local_branch_kept_reason"] = localBranchKeptReason;
            return ToolOk(ok);
        }
        else
        {
            if (_workspaceManagerFactory?.Invoke() is not { } manager)
            {
                return ToolError("Local workspace manager is not available.");
            }
            var running = CountRunningItemsInWorkspace(project, workspace.Id);
            if (!request.Force && running > 0)
            {
                return ToolOk(new JsonObject
                {
                    ["removed"] = false,
                    ["kept"] = true,
                    ["reason"] = "running_sessions",
                    ["workspace_id"] = workspace.Id,
                    ["task_id"] = task?.TaskId,
                    ["running_items"] = running,
                });
            }
            if (!request.Force && Directory.Exists(workspace.Path) && _git is not null)
            {
                var st = await _git.GetStatusAsync(workspace.Path, ct).ConfigureAwait(false);
                var dirty = st?.Changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0;
                if (dirty > 0)
                {
                    return ToolOk(new JsonObject
                    {
                        ["removed"] = false,
                        ["kept"] = true,
                        ["reason"] = "uncommitted_changes",
                        ["workspace_id"] = workspace.Id,
                        ["task_id"] = task?.TaskId,
                        ["changed_files"] = dirty,
                    });
                }
            }
            var result = await manager.RemoveWorkspaceAsync(
                project,
                workspace,
                force: request.Force,
                deleteBranch: request.DeleteBranch,
                forceDeleteBranch: request.Force && request.DeleteBranch,
                cancellationToken: ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return ToolError(result.Error ?? $"Could not remove local workspace '{workspace.DisplayName}'.");
            }
            RaiseChanged(callerItemId);
            return ToolOk(new JsonObject
            {
                ["removed"] = true,
                ["kept"] = false,
                ["workspace_id"] = workspace.Id,
                ["task_id"] = task?.TaskId,
                ["local_branch"] = workspace.Branch,
                ["branch_deleted"] = result.BranchDeleted,
                ["local_record_removed"] = true,
            });
        }
    }

    private async Task TryAutoFetchCompletedTasksAsync(IReadOnlyList<string> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0 || RemoteHosts is not { } remotes) return;

        foreach (var taskId in taskIds)
        {
            CollabTaskRecord? task;
            lock (_ledger.Gate)
            {
                if (!_ledger.Tasks.TryGetValue(taskId, out task)
                    || !task.AutoFetch
                    || task.Status != CollabTaskStatus.Completed
                    || string.IsNullOrWhiteSpace(task.RemoteHostId)
                    || string.IsNullOrWhiteSpace(task.WorkspaceId))
                {
                    continue;
                }
            }

            var project = _index.FindProjectOf(task.CallerItemId);
            if (project is null || !ProjectLocation.IsOnThisComputer(project)) continue;
            var workspace = _index.FindWorkspace(project, task.WorkspaceId);
            if (workspace is null || !workspace.IsOnOtherDevice() || !workspace.IsDelegated) continue;

            try
            {
                var fetched = await remotes.FetchDeviceWorkspaceAsync(project, workspace, commitDirty: false, ct).ConfigureAwait(false);
                if (fetched.Succeeded && !string.IsNullOrWhiteSpace(fetched.LocalBranch))
                {
                    RecordTaskFetchResult(task, fetched);
                }
                else
                {
                    lock (_ledger.Gate)
                    {
                        task.AutoFetchError = fetched.Error ?? "auto_fetch_failed";
                        _ledger.Touch(task);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                lock (_ledger.Gate)
                {
                    task.AutoFetchError = e.Message;
                    _ledger.Touch(task);
                }
            }
        }
    }

    private void RecordTaskFetchResult(CollabTaskRecord task, DeviceFetchResult fetched)
    {
        lock (_ledger.Gate)
        {
            task.FetchedLocalBranch = fetched.LocalBranch;
            task.FetchedHeadSha = fetched.HeadSha;
            task.FetchedDiffStat = fetched.DiffStat;
            task.FetchedLeftUncommitted = fetched.LeftUncommitted;
            task.AutoFetchError = null;
            _ledger.Touch(task);
        }
        if (!string.IsNullOrWhiteSpace(task.WorkspaceId)
            && _index.FindProjectOf(task.CallerItemId) is { } project
            && _index.FindWorkspace(project, task.WorkspaceId) is { } workspace)
        {
            _ = InvokeOnUiAsync(() =>
            {
                workspace.SyncState = WorkspaceSyncState.Fetched;
                workspace.FetchedLocalBranch = fetched.LocalBranch;
                workspace.FetchedHeadSha = fetched.HeadSha;
                _projects.UpdateWorkspace(project, workspace);
            });
        }
        RaiseChangedForItems(CollabChangeKind.Topology, task.CallerItemId, task.TargetItemId);
    }

    private static string ExpectedLocalFetchedBranch(string hostName, string remoteBranch, CollabTaskRecord? task)
    {
        if (!string.IsNullOrWhiteSpace(task?.FetchedLocalBranch)) return task.FetchedLocalBranch;
        return $"octopus/device/{DeviceWorkspaces.Slug(hostName)}/{remoteBranch}";
    }

    private async Task<(string? LocalHeadSha, bool IsHeadFetchedLocally)> CheckLocalFetchStateAsync(
        string projectPath,
        string localBranch,
        string? remoteHeadSha,
        string? recordedFetchedHeadSha,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(remoteHeadSha))
        {
            return (recordedFetchedHeadSha, false);
        }
        if (string.Equals(recordedFetchedHeadSha, remoteHeadSha, StringComparison.OrdinalIgnoreCase))
        {
            return (recordedFetchedHeadSha, true);
        }
        if (_git is null)
        {
            return (recordedFetchedHeadSha, false);
        }

        try
        {
            var repoRoot = await _git.FindRepositoryRootAsync(projectPath, ct).ConfigureAwait(false);
            if (repoRoot is null) return (recordedFetchedHeadSha, false);
            var hasRemoteHead = await _git.HasCommitAsync(repoRoot, remoteHeadSha, ct).ConfigureAwait(false);
            string? branchHead = null;
            if (hasRemoteHead)
            {
                var refs = await _git.GetRefTipsAsync(repoRoot, ct).ConfigureAwait(false);
                var expectedRef = "refs/heads/" + localBranch;
                branchHead = refs.FirstOrDefault(r => string.Equals(r.Name, expectedRef, StringComparison.Ordinal))?.Sha;
            }
            return (branchHead ?? recordedFetchedHeadSha, hasRemoteHead);
        }
        catch (Exception)
        {
            return (recordedFetchedHeadSha, false);
        }
    }

    private async Task<(bool Deleted, string? KeptReason)> TryDeleteMergedLocalBranchAsync(
        string projectPath,
        string localBranch,
        CancellationToken ct)
    {
        if (_git is null) return (false, "git_unavailable");
        try
        {
            var repoRoot = await _git.FindRepositoryRootAsync(projectPath, ct).ConfigureAwait(false);
            if (repoRoot is null) return (false, "not_a_git_repo");
            // Safe delete only (-d): refuses if commits are not yet merged into HEAD.
            var result = await _git.DeleteBranchAsync(repoRoot, localBranch, force: false, ct).ConfigureAwait(false);
            return result.Succeeded ? (true, null) : (false, "not_merged");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (false, e.Message);
        }
    }

    private int CountRunningItemsInWorkspace(Project project, string workspaceId)
    {
        var count = 0;
        foreach (var item in project.Items)
        {
            if (!string.Equals(item.WorkspaceId, workspaceId, StringComparison.Ordinal)) continue;
            if (_activity?.Of(item.Id) is ItemActivity.Working or ItemActivity.Waiting)
            {
                count++;
            }
        }
        return count;
    }

    private static string? ValidateOptionalPermission(string? requested, out string? error)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            error = null;
            return null;
        }
        var trimmed = requested.Trim();
        var canonical = PermissionModes.All.FirstOrDefault(m => string.Equals(m, trimmed, StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
        {
            error = $"Unknown permission mode '{trimmed}'. Supported values: {string.Join(", ", PermissionModes.All)}.";
            return null;
        }
        error = null;
        return canonical;
    }

    private string? BuildWakeupWorkspaceNotice(IReadOnlyList<(string TaskId, long Seq)> matchingTasks)
    {
        if (matchingTasks.Count == 0) return null;
        var lines = new List<string>();
        lock (_ledger.Gate)
        {
            foreach (var (taskId, _) in matchingTasks)
            {
                if (!_ledger.Tasks.TryGetValue(taskId, out var t)) continue;
                if (!string.IsNullOrWhiteSpace(t.FetchedLocalBranch))
                {
                    var headPart = !string.IsNullOrWhiteSpace(t.FetchedHeadSha) ? $" (head {ShortSha(t.FetchedHeadSha)})" : "";
                    var statPart = !string.IsNullOrWhiteSpace(t.FetchedDiffStat) ? $": {t.FetchedDiffStat.Trim()}" : "";
                    var dirtyPart = t.FetchedLeftUncommitted is > 0 ? $" [{t.FetchedLeftUncommitted} uncommitted file(s) remain on host]" : "";
                    lines.Add($"[Workspace auto-fetched] Task #{t.TaskId} → local branch '{t.FetchedLocalBranch}'{headPart}{statPart}{dirtyPart}. Use workspace_status / fetch_workspace / remove_workspace via octopus-collab MCP to inspect or clean up.");
                }
                else if (!string.IsNullOrWhiteSpace(t.AutoFetchError))
                {
                    lines.Add($"[Workspace auto-fetch failed] Task #{t.TaskId}: {t.AutoFetchError}. Call fetch_workspace(task_id=\"{t.TaskId}\") via octopus-collab MCP to retry.");
                }
            }
        }
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    private string? ResolveRemoteDelegationPermission(CollabDelegateRequest request, CollabIsolationMode isolation)
    {
        if (!string.IsNullOrWhiteSpace(request.Permission))
        {
            return PermissionModes.All.FirstOrDefault(m => string.Equals(m, request.Permission.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        if (isolation == CollabIsolationMode.ReadOnly)
        {
            return PermissionModes.Plan;
        }
        var configured = _settings.Current.Agents.Collab.DefaultRemotePermission;
        return PermissionModes.All.FirstOrDefault(m => string.Equals(m, configured, StringComparison.OrdinalIgnoreCase))
            ?? PermissionModes.Full;
    }
}
