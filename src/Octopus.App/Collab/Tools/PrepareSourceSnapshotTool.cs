using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>prepare_source_snapshot</c>: pin the caller's verified local git source state for delegates.</summary>
public sealed class PrepareSourceSnapshotTool : ICollabTool
{
    public string Name => "prepare_source_snapshot";

    public string Description => "Pin the caller's current local git source state for verified delegation. The host records the caller worktree HEAD, binary-safe staged and unstaged tracked patches, and every unignored untracked regular file in an immutable in-run snapshot store without adding, committing, stashing, copying ignored files, or changing the caller worktree. The returned opaque snapshot id can be passed to delegate_task(source_snapshot_id) for newly spawned local worktree or read_only delegates; each delegate receives its own verified matching worktree or the delegation is refused before any prompt. Ids are in-run only. Dirty snapshots verify and keep the raw regular-file checkout within a 4096-file and 128 MiB input limit. Use a HEAD-only pin for larger committed repositories and release unused pins with release_source_snapshot.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["include_uncommitted"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Include tracked dirty bytes and unignored untracked regular files in addition to HEAD. Default true. Ignored files and .git metadata are never copied.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var include = args.Bool("include_uncommitted");
        if (args.Has("include_uncommitted") && include is null)
        {
            return Task.FromResult(CollabToolResult.Error("'include_uncommitted' must be a boolean (true or false)."));
        }
        return ops.PrepareSourceSnapshotAsync(callerItemId, include ?? true, ct);
    }
}
