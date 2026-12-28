using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.Core.Agents;

namespace Octopus.Acp.Client;

/// <summary>
/// Decides whether an incoming <c>session/request_permission</c> can be auto-approved under the current permission
/// mode or must be shown to the user. Modeled after Orca's <c>acp-structured-permission-handler.ts</c>:
/// any request flagged as requiring manual approval (questions, decisions, security warnings) is NEVER auto-approved.
/// </summary>
public static class AcpPermissionCoordinator
{
    public static string? TryAutoSelectOptionId(
        AcpPermissionRequest request,
        string activePermissionMode,
        AcpPermissionStrategy strategy,
        bool requireManualApproval)
    {
        if (requireManualApproval)
        {
            return null;
        }
        // Honor explicit full-access even for AgentMode agents if they still send a tool permission request
        // (e.g. switched mid-session or agent has no native bypass mode). Manual questions/warnings are blocked above.
        if (activePermissionMode == PermissionModes.Full)
        {
            return FindAllowOptionId(request.Options);
        }
        if (activePermissionMode == PermissionModes.AcceptEdits)
        {
            var kind = ResolveKind(request.ToolCall);
            if (kind is "read" or "search" or "edit" or "move" or "think")
            {
                return FindAllowOptionId(request.Options);
            }
        }
        if (activePermissionMode == PermissionModes.DontAsk)
        {
            return FindRejectOptionId(request.Options);
        }
        return null;
    }

    public static JsonNode BuildSelectedReply(string optionId) => new JsonObject
    {
        ["outcome"] = new JsonObject
        {
            ["outcome"] = "selected",
            ["optionId"] = optionId,
        },
    };

    public static JsonNode BuildCancelledReply() => new JsonObject
    {
        ["outcome"] = new JsonObject
        {
            ["outcome"] = "cancelled",
        },
    };

    /// <summary>The option that approves this request once if possible, else the standing approval, else null.</summary>
    public static string? SelectAllowOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        options.FirstOrDefault(o => o.Kind == "allow_once")?.OptionId
        ?? options.FirstOrDefault(o => o.Kind == "allow_always")?.OptionId;

    /// <summary>True when <paramref name="optionId"/> corresponds to a reject option (<c>reject_once</c> or <c>reject_always</c>).</summary>
    public static bool IsRejectOption(IReadOnlyList<AcpPermissionOption> options, string? optionId) =>
        !string.IsNullOrEmpty(optionId)
        && options.Any(o =>
            string.Equals(o.OptionId, optionId, StringComparison.Ordinal)
            && o.Kind is "reject_once" or "reject_always");

    /// <summary>
    /// The tool-call kind, falling back to the tool name or the prompt title when the agent omits it
    /// (e.g. rpi's permission gate sends only <c>title: "Allow bash?"</c>). Unknown names stay unknown and
    /// are never auto-approved under AcceptEdits.
    /// </summary>
    internal static string? ResolveKind(AcpToolCallUpdate toolCall)
    {
        if (!string.IsNullOrWhiteSpace(toolCall.Kind)) return toolCall.Kind;
        if (!string.IsNullOrWhiteSpace(toolCall.Command)) return "execute";
        if (!string.IsNullOrWhiteSpace(toolCall.Name))
        {
            return ToolNameKinds.TryGetValue(toolCall.Name.Trim(), out var byName) ? byName : null;
        }
        var title = toolCall.Title?.Trim();
        const string prefix = "Allow ";
        if (!string.IsNullOrEmpty(title)
            && title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && title.EndsWith('?'))
        {
            var name = title[prefix.Length..^1].Trim();
            if (ToolNameKinds.TryGetValue(name, out var byTitle)) return byTitle;
        }
        return null;
    }

    private static readonly Dictionary<string, string> ToolNameKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["read"] = "read",
        ["read_file"] = "read",
        ["view_file"] = "read",
        ["ls"] = "read",
        ["list_files"] = "read",
        ["list_dir"] = "read",
        ["grep"] = "search",
        ["grep_files"] = "search",
        ["grep_search"] = "search",
        ["search_files"] = "search",
        ["find_files"] = "search",
        ["find_by_name"] = "search",
        ["glob"] = "search",
        ["rg"] = "search",
        ["fd"] = "search",
        ["edit"] = "edit",
        ["write"] = "edit",
        ["multi_edit"] = "edit",
        ["multiedit"] = "edit",
        ["write_file"] = "edit",
        ["edit_file"] = "edit",
        ["str_replace"] = "edit",
        ["apply_patch"] = "edit",
        ["bash"] = "execute",
        ["shell"] = "execute",
        ["terminal"] = "execute",
        ["run_command"] = "execute",
        ["execute_command"] = "execute",
        ["exec_command"] = "execute",
    };

    private static string? FindAllowOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        SelectAllowOptionId(options);

    private static string? FindRejectOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        options.FirstOrDefault(o => o.Kind == "reject_once")?.OptionId
        ?? options.FirstOrDefault(o => o.Kind == "reject_always")?.OptionId;
}
