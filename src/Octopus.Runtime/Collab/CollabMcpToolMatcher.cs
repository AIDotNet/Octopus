using Octopus.Acp.Protocol;

namespace Octopus.App.Collab;

/// <summary>
/// Recognizes first-party MCP tool calls targeting Octopus's built-in <c>octopus-collab</c> and <c>octopus-bot</c>
/// servers so unattended collaboration and bot runs are not blocked by interactive or <c>dontAsk</c> prompts.
/// Enforces strict structural and kind boundaries so normal file edits, shell commands, plan gates, and third-party
/// MCP tools are never matched even if their titles mention <c>octopus-collab</c>.
/// </summary>
public static class CollabMcpToolMatcher
{
    public const string NormalizedCollabServerName = "octopus_collab";
    public const string BotServerName = "octopus-bot";
    public const string NormalizedBotServerName = "octopus_bot";

    private static readonly HashSet<string> DisallowedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "execute",
        "edit",
        "delete",
        "move",
        "switch_mode",
    };

    /// <summary>Authorized tool names served by the built-in <c>octopus-collab</c> MCP server.</summary>
    public static IReadOnlySet<string> AuthorizedCollabTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "list_peers",
        "read_session",
        "read_delegated_artifact",
        "send_message",
        "delegate_task",
        "prepare_source_snapshot",
        "release_source_snapshot",
        "workspace_status",
        "fetch_workspace",
        "remove_workspace",
        "cancel_task",
        "reply_thread",
        "await_events",
        "batch_open",
        "batch_seal",
        "batch_resume",
        "orchestrator_capabilities",
        "check_fleet_asset",
    };

    /// <summary>Authorized tool names served by the built-in <c>octopus-bot</c> MCP server.</summary>
    public static IReadOnlySet<string> AuthorizedBotTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "schedule_create",
        "schedule_update",
        "schedule_list",
        "schedule_delete",
        "calendar_list",
        "work_item_create",
        "work_item_list",
        "work_item_update",
        "work_item_set_status",
        "work_item_delete",
        "work_item_metrics",
        "channel_send_file",
        "channel_send_message",
        "channel_list_conversations",
        "bot_list",
        "bot_create",
        "bot_send_message",
        "bot_read_chat",
        "bot_discover_remote",
        "bot_delegate_remote",
        "bot_delegation_status",
        "bot_delegation_cancel",
        "desktop_ensure",
        "desktop_request_takeover",
    };

    /// <summary>
    /// Creates an auto-approval predicate scoped strictly to the built-in MCP servers active in the session,
    /// or <see langword="null"/> when neither built-in server is active.
    /// </summary>
    public static Func<AcpToolCallUpdate, bool>? CreatePredicate(bool collabActive, bool botActive) =>
        (collabActive, botActive) switch
        {
            (true, true) => static toolCall => IsCollabToolCall(toolCall) || IsBotToolCall(toolCall),
            (true, false) => IsCollabToolCall,
            (false, true) => IsBotToolCall,
            _ => null,
        };

    public static bool IsCollabToolCall(AcpToolCallUpdate? toolCall) =>
        IsBuiltInMcpToolCall(toolCall, CollabMcpServer.ServerName, NormalizedCollabServerName, AuthorizedCollabTools);

    public static bool IsBotToolCall(AcpToolCallUpdate? toolCall) =>
        IsBuiltInMcpToolCall(toolCall, BotServerName, NormalizedBotServerName, AuthorizedBotTools);

    private static bool IsBuiltInMcpToolCall(
        AcpToolCallUpdate? toolCall,
        string rawServerName,
        string normalizedServerName,
        IReadOnlySet<string> authorizedTools)
    {
        if (toolCall is null)
        {
            return false;
        }

        // Never match shell execution, file mutations, mode switches, or workflow/plan actions.
        if (!string.IsNullOrWhiteSpace(toolCall.Kind) && DisallowedKinds.Contains(toolCall.Kind.Trim()))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(toolCall.Command)
            || toolCall.Diffs.Count > 0
            || toolCall.Locations.Count > 0
            || !string.IsNullOrWhiteSpace(toolCall.WorkflowAction))
        {
            return false;
        }

        return MatchesStructuredToolIdentifier(toolCall.Name, rawServerName, normalizedServerName, authorizedTools)
            || MatchesStructuredToolIdentifier(toolCall.Title, rawServerName, normalizedServerName, authorizedTools);
    }

    private static bool MatchesStructuredToolIdentifier(
        string? rawValue,
        string rawServerName,
        string normalizedServerName,
        IReadOnlySet<string> authorizedTools)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var span = rawValue.AsSpan().Trim();

        // Unwrap AgY-style wrapper such as `mcp(octopus-collab/reply_thread)`.
        if (span.StartsWith("mcp(", StringComparison.OrdinalIgnoreCase) && span.EndsWith(')'))
        {
            span = span[4..^1].Trim();
        }

        // Strip optional trailing empty invocation parens `()`.
        if (span.EndsWith("()", StringComparison.Ordinal))
        {
            span = span[..^2].TrimEnd();
        }

        // Strip optional Gemini/AgY namespace prefix such as `default_api:`.
        if (span.StartsWith("default_api:", StringComparison.OrdinalIgnoreCase))
        {
            span = span["default_api:".Length..];
        }

        // Strip canonical MCP prefixes (`mcp__`, `mcp_`, `mcp:`, `mcp/`).
        var hadMcpPrefix = false;
        if (span.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            span = span[5..];
            hadMcpPrefix = true;
        }
        else if (span.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("mcp/", StringComparison.OrdinalIgnoreCase))
        {
            span = span[4..];
            hadMcpPrefix = true;
        }

        return TryMatchServerAndTool(span, rawServerName, hadMcpPrefix, authorizedTools)
            || TryMatchServerAndTool(span, normalizedServerName, hadMcpPrefix, authorizedTools);
    }

    private static bool TryMatchServerAndTool(
        ReadOnlySpan<char> span,
        string serverName,
        bool hadMcpPrefix,
        IReadOnlySet<string> authorizedTools)
    {
        if (!span.StartsWith(serverName.AsSpan(), StringComparison.Ordinal))
        {
            return false;
        }

        var rest = span[serverName.Length..];
        if (rest.Length < 2)
        {
            return false;
        }

        ReadOnlySpan<char> toolSpan;
        if (rest.StartsWith("__", StringComparison.Ordinal))
        {
            toolSpan = rest[2..];
        }
        else if (rest[0] is '/' or ':' or '.')
        {
            toolSpan = rest[1..];
        }
        else if (hadMcpPrefix && rest[0] == '_')
        {
            toolSpan = rest[1..];
        }
        else
        {
            return false;
        }

        if (toolSpan.IsEmpty)
        {
            return false;
        }

        return authorizedTools.Contains(toolSpan.ToString());
    }
}
