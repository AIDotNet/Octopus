using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

internal static class WorkspaceToolArgs
{
    public static JsonObject TargetProperties() => new()
    {
        ["task_id"] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Delegated task_id returned by delegate_task (preferred selector).",
        },
        ["session_id"] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Session id of the delegated agent running in that workspace.",
        },
        ["workspace_id"] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Workspace id returned by delegate_task or await_events.",
        },
    };

    public static bool TryReadTarget(CollabToolArgs args, out CollabWorkspaceTargetRequest target, out string? error)
    {
        var taskId = args.Str("task_id");
        var sessionId = args.Str("session_id");
        var workspaceId = args.Str("workspace_id");
        if (taskId is null && sessionId is null && workspaceId is null)
        {
            target = new CollabWorkspaceTargetRequest(null, null, null);
            error = "Provide at least one of 'task_id', 'session_id', or 'workspace_id'.";
            return false;
        }
        target = new CollabWorkspaceTargetRequest(taskId, sessionId, workspaceId);
        error = null;
        return true;
    }
}

/// <summary>MCP tool <c>workspace_status</c>: read-only status of a delegated workspace (remote device or local worktree).</summary>
public sealed class WorkspaceStatusTool : ICollabTool
{
    public string Name => "workspace_status";

    public string Description =>
        "Inspect the live git and session status of a delegated worktree workspace you own (on another computer or locally). "
        + "Reports reachability, existence, remote head_sha, changed_files, running_items, ahead commits, and whether head_sha is already fetched into your local repository. Read-only.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = WorkspaceToolArgs.TargetProperties(),
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!WorkspaceToolArgs.TryReadTarget(args, out var target, out var error))
        {
            return Task.FromResult(CollabToolResult.Error(error!));
        }
        return ops.GetWorkspaceStatusAsync(callerItemId, target, ct);
    }
}

/// <summary>MCP tool <c>fetch_workspace</c>: fetches a remote delegated worktree into local refs/heads/octopus/device/...</summary>
public sealed class FetchWorkspaceTool : ICollabTool
{
    public string Name => "fetch_workspace";

    public string Description =>
        "Fetch commits from a delegated worktree on another computer into a local branch (refs/heads/octopus/device/<host>/<branch>) without touching your current branch or working tree. "
        + "Nothing is merged automatically: inspect, test, or merge the returned local_branch with your own git tools. Idempotent; for a local delegated worktree returns already_local=true.";

    public JsonObject InputSchema
    {
        get
        {
            var props = WorkspaceToolArgs.TargetProperties();
            props["commit_dirty"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "When true, asks the remote computer to commit uncommitted changes as a WIP commit before bundling. Default false (fetches committed work only and reports left_uncommitted).",
            };
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
            };
        }
    }

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!WorkspaceToolArgs.TryReadTarget(args, out var target, out var error))
        {
            return Task.FromResult(CollabToolResult.Error(error!));
        }
        var commitDirty = args.Bool("commit_dirty");
        if (args.Has("commit_dirty") && commitDirty is null)
        {
            return Task.FromResult(CollabToolResult.Error("'commit_dirty' must be a boolean (true or false)."));
        }
        return ops.FetchWorkspaceAsync(
            callerItemId,
            new CollabWorkspaceFetchRequest(target.TaskId, target.SessionId, target.WorkspaceId, commitDirty ?? false),
            ct);
    }
}

/// <summary>MCP tool <c>remove_workspace</c>: safely removes a delegated worktree, remote branch, and local sidebar record.</summary>
public sealed class RemoveWorkspaceTool : ICollabTool
{
    public string Name => "remove_workspace";

    public string Description =>
        "Remove a delegated worktree workspace you own (remote worktree + branch + local sidebar record, or local delegated worktree). "
        + "Refuses with kept=true when force=false if sessions are still running, uncommitted changes exist, or remote commits have not yet been fetched locally. "
        + "Never removes non-delegated user workspaces or workspaces owned by other sessions.";

    public JsonObject InputSchema
    {
        get
        {
            var props = WorkspaceToolArgs.TargetProperties();
            props["delete_branch"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Also delete the delegated collab/* branch on the host running the worktree. Default true.",
            };
            props["delete_local_fetched_branch"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Also delete the local octopus/device/<host>/<branch> branch if it is already merged into HEAD (safe git branch -d only). Default false.",
            };
            props["force"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Override running-session, dirty-file, and unfetched-commit safety checks. Default false.",
            };
            props["forget_if_offline"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "When the remote computer is unreachable, remove only the local sidebar record (remote worktree stays intact). Default false.",
            };
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
            };
        }
    }

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        if (!WorkspaceToolArgs.TryReadTarget(args, out var target, out var error))
        {
            return Task.FromResult(CollabToolResult.Error(error!));
        }
        var deleteBranch = args.Bool("delete_branch");
        if (args.Has("delete_branch") && deleteBranch is null)
        {
            return Task.FromResult(CollabToolResult.Error("'delete_branch' must be a boolean (true or false)."));
        }
        var deleteLocalFetched = args.Bool("delete_local_fetched_branch");
        if (args.Has("delete_local_fetched_branch") && deleteLocalFetched is null)
        {
            return Task.FromResult(CollabToolResult.Error("'delete_local_fetched_branch' must be a boolean (true or false)."));
        }
        var force = args.Bool("force");
        if (args.Has("force") && force is null)
        {
            return Task.FromResult(CollabToolResult.Error("'force' must be a boolean (true or false)."));
        }
        var forgetIfOffline = args.Bool("forget_if_offline");
        if (args.Has("forget_if_offline") && forgetIfOffline is null)
        {
            return Task.FromResult(CollabToolResult.Error("'forget_if_offline' must be a boolean (true or false)."));
        }
        return ops.RemoveWorkspaceAsync(
            callerItemId,
            new CollabWorkspaceRemoveRequest(
                target.TaskId,
                target.SessionId,
                target.WorkspaceId,
                DeleteBranch: deleteBranch ?? true,
                DeleteLocalFetchedBranch: deleteLocalFetched ?? false,
                Force: force ?? false,
                ForgetIfOffline: forgetIfOffline ?? false),
            ct);
    }
}
