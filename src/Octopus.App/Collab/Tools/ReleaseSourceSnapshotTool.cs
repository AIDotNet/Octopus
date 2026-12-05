using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>release_source_snapshot</c>: retire a source snapshot owned by the caller.</summary>
public sealed class ReleaseSourceSnapshotTool : ICollabTool
{
    public string Name => "release_source_snapshot";

    public string Description => "Release the caller's source snapshot when no further delegates need it. Running materializations can finish reading it. This does not remove worktrees or change the source.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["snapshot_id"] = new JsonObject { ["type"] = "string" },
        },
        ["required"] = new JsonArray("snapshot_id"),
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var id = args.Str("snapshot_id");
        return string.IsNullOrWhiteSpace(id)
            ? Task.FromResult(CollabToolResult.Error("'snapshot_id' is required."))
            : ops.ReleaseSourceSnapshotAsync(callerItemId, id, ct);
    }
}
