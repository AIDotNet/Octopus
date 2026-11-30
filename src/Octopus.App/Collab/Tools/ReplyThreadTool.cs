using System.Text.Json.Nodes;

namespace Octopus.App.Collab.Tools;

/// <summary>MCP tool <c>reply_thread</c> of the collaboration bus: its contract (name, description, schema, arguments).</summary>
public sealed class ReplyThreadTool : ICollabTool
{
    public string Name => "reply_thread";

    public string Description =>
        "Reply explicitly to an active cross-session collaboration thread. Records the reply ('recorded': true) and reports wakeup delivery separately in 'delivery' "
        + "('delivered', 'delivered_via_await', 'failed', or 'skipped'). 'delivered' means the recipient accepted a wakeup prompt; 'delivered_via_await' means it was already "
        + "blocked in await_events and received the reply inline; 'failed' means no wakeup prompt could be accepted; 'skipped' means no wakeup was attempted or policy "
        + "disabled it. 'delivered_to' names the recipient whenever the reply reached it, through an accepted wakeup prompt or an active await_events waiter; otherwise "
        + "'recipient_session_id' (when applicable), 'delivery_error' (on failure), and 'note' report status (do not resend a duplicate). "
        + "Also returns the typed result: 'outcome' (agreed|continue|blocked|needs_input), 'summary', 'artifacts', 'modified_files', 'exit_reason', 'reply_id', "
        + "the settled 'delivery_id', and 'structured_result'. An explicit 'delivery_id' must name an open delivery on this thread.";

    public JsonObject InputSchema => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray("thread_id", "message"),
        ["properties"] = new JsonObject
        {
            ["thread_id"] = new JsonObject { ["type"] = "string", ["description"] = "The collaboration thread id from the incoming message header." },
            ["message"] = new JsonObject { ["type"] = "string", ["description"] = "Concise reply, decision, or task deliverable." },
            ["status"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("continue", "agreed", "blocked"),
                ["description"] = "Legacy thread status. Use 'agreed' once both sides have reached consensus so no unnecessary follow-up turn is triggered.",
            },
            ["outcome"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("agreed", "continue", "blocked", "needs_input"),
                ["description"] = "Typed result. 'needs_input' records the question and leaves the task open for the delegator's answer.",
            },
            ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "Optional concise result summary; defaults to the message text." },
            ["artifacts"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional artifact references (paths or URLs), stored exactly as sent and never opened. At most 64 entries of 512 characters each; a larger submission is rejected.",
            },
            ["modified_files"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional files you changed, stored exactly as sent and never opened. At most 64 entries of 512 characters each; a larger submission is rejected.",
            },
            ["delivery_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional open delivery id this reply settles (from delegate_task). Omit it to infer the open turn; an explicitly blank value is rejected.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct)
    {
        var deliveryId = args.PresentString("delivery_id", out var deliveryPresent, out var deliveryMalformed);
        if (deliveryMalformed)
        {
            return Task.FromResult(CollabToolResult.Error(
                "'delivery_id' must be a string; omit it to use the open turn or pass an open delivery id."));
        }
        if (!args.TryExactStringList("artifacts", out var artifacts, out var artifactsError))
        {
            return Task.FromResult(CollabToolResult.Error(artifactsError!));
        }
        if (!args.TryExactStringList("modified_files", out var modifiedFiles, out var modifiedError))
        {
            return Task.FromResult(CollabToolResult.Error(modifiedError!));
        }

        return ops.ReplyThreadAsync(callerItemId, new CollabReplyRequest(args.Str("thread_id") ?? "", args.Str("message") ?? "")
        {
            Status = args.Str("status"),
            Outcome = args.Str("outcome"),
            Summary = args.Str("summary"),
            Artifacts = artifacts,
            ModifiedFiles = modifiedFiles,
            DeliveryId = deliveryPresent ? deliveryId : null,
        }, ct);
    }
}
