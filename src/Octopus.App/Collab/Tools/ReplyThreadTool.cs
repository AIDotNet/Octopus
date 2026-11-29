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
        + "the settled 'delivery_id', and 'structured_result'. A repeated call with the same 'idempotency_key' is deduplicated and wakes nobody.";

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
                ["description"] = "Optional artifact references (paths or URLs). Stored as sent; Octopus does not open them.",
            },
            ["modified_files"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional files you changed. Stored as sent; Octopus does not open them.",
            },
            ["delivery_id"] = new JsonObject { ["type"] = "string", ["description"] = "Optional pending delivery id this reply settles (from delegate_task)." },
            ["idempotency_key"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional caller key: the same key records one reply and is deduplicated, including after a restart.",
            },
        },
    };

    public Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct) =>
        ops.ReplyThreadAsync(callerItemId, new CollabReplyRequest(args.Str("thread_id") ?? "", args.Str("message") ?? "")
        {
            Status = args.Str("status"),
            Outcome = args.Str("outcome"),
            Summary = args.Str("summary"),
            Artifacts = args.StringList("artifacts"),
            ModifiedFiles = args.StringList("modified_files"),
            DeliveryId = args.Str("delivery_id"),
            IdempotencyKey = args.Str("idempotency_key"),
        }, ct);
}
