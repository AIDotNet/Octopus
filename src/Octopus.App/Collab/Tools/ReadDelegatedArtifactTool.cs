using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>read_delegated_artifact</c>: bounded verified evidence from a delegated child workspace.</summary>
public sealed class ReadDelegatedArtifactTool : ICollabTool
{
    public string Name => "read_delegated_artifact";

    public string Description => "Read a small artifact produced by a delegated child task so the coordinator can compare it or quote it to a judge. The host enforces ownership, relative-path, symlink, .git and size boundaries and returns bytes plus a sha256 proof on macOS arm64/x64 and Linux x64. Other platforms return artifact_unavailable. This does not grant the judge direct filesystem access.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("task_id", "path"),
        ["properties"] = new JsonObject
        {
            ["task_id"] = new JsonObject { ["type"] = "string", ["description"] = "A task id this caller delegated." },
            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Artifact path relative to that delegate's workspace. Nested relative paths are allowed; absolute paths, '..', '.git', and symlink components are refused." },
            ["max_bytes"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional byte cap, default 65536 and maximum 262144." },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct) =>
        ops.ReadDelegatedArtifactAsync(callerItemId, args.Str("task_id") ?? "", args.Str("path") ?? "", args.Int("max_bytes"), ct);
}
