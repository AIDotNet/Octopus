using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Unified workflow mode entry rendered inside the Mode / Custom Agent picker across Project and Bot sessions (#528).
/// </summary>
public sealed record AwUnifiedModeOption(
    string Id,
    string Label,
    string Description,
    string? MappedAcpModeId,
    string? MappedPermissionId,
    bool IsSupported,
    string? DisabledReason,
    bool IsSelected);

/// <summary>
/// Provides the consistent Ask / Plan / Multitask / Debug workflow modes and maps each mode onto the active
/// Agent's live ACP modes and supported permission levels (#528).
/// </summary>
public static class AwUnifiedModeCatalog
{
    public const string AskId = "unified:ask";
    public const string PlanId = "unified:plan";
    public const string MultitaskId = "unified:multitask";
    public const string DebugId = "unified:debug";

    private static readonly string[] AskAcpCandidates = ["ask", "chat", "qa", "read_only", "readonly", "read-only"];
    private static readonly string[] PlanAcpCandidates = ["plan", "planning", "architect"];
    private static readonly string[] MultitaskAcpCandidates = ["multitask", "agent", "code", "act", "build", "edit", "default", "bypass", "auto"];
    private static readonly string[] DebugAcpCandidates = ["debug", "troubleshoot", "diagnose", "agent", "code", "default"];

    private static readonly string[] AskPermissionCandidates = ["ask", "default", "plan"];
    private static readonly string[] PlanPermissionCandidates = ["plan"];
    private static readonly string[] MultitaskPermissionCandidates = ["acceptEdits", "auto", "bypass", "dontAsk", "default"];
    private static readonly string[] DebugPermissionCandidates = ["acceptEdits", "ask", "default"];

    private static bool IsZh =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    private static string Bi(string zh, string en) => IsZh ? zh : en;

    /// <summary>
    /// Resolves the 4 unified modes (Ask, Plan, Multitask, Debug) against the current composer's live ACP modes
    /// and supported permission stops. Modes with neither a matching ACP mode nor a matching permission stop are
    /// marked unsupported so the UI can disable them with an explanatory tooltip.
    /// </summary>
    public static IReadOnlyList<AwUnifiedModeOption> ResolveOptions(AwComposerState composer)
    {
        ArgumentNullException.ThrowIfNull(composer);

        var acpModes = composer.ModeChoices;
        var permissions = composer.PermissionStops;
        var activeUnified = composer.SelectedUnifiedModeId;
        var hasCustomAgent = !string.IsNullOrWhiteSpace(composer.SelectedCustomAgentId);

        return
        [
            BuildOption(
                AskId,
                "Ask",
                Bi("问答咨询模式：优先只读分析并在修改前确认。", "Ask mode: prioritize Q&A and confirm before making edits."),
                acpModes,
                permissions,
                AskAcpCandidates,
                AskPermissionCandidates,
                Bi("当前 Agent 不支持 Ask 模式或对应权限。", "Current agent does not support Ask mode."),
                activeUnified,
                hasCustomAgent),
            BuildOption(
                PlanId,
                "Plan",
                Bi("规划模式：先输出实施方案与步骤，再执行变更。", "Plan mode: design an implementation plan before editing files."),
                acpModes,
                permissions,
                PlanAcpCandidates,
                PlanPermissionCandidates,
                Bi("当前 Agent 不支持 Plan 规划模式。", "Current agent does not support Plan mode."),
                activeUnified,
                hasCustomAgent),
            BuildOption(
                MultitaskId,
                "Multitask",
                Bi("多任务模式：自动批准编辑并高效推进多步并行任务。", "Multitask mode: streamline multi-step edits and parallel execution."),
                acpModes,
                permissions,
                MultitaskAcpCandidates,
                MultitaskPermissionCandidates,
                Bi("当前 Agent 不支持 Multitask 执行模式。", "Current agent does not support Multitask mode."),
                activeUnified,
                hasCustomAgent),
            BuildOption(
                DebugId,
                "Debug",
                Bi("调试模式：聚焦定位根因、复现问题与验证修复。", "Debug mode: focus on root-cause analysis, repro, and verification."),
                acpModes,
                permissions,
                DebugAcpCandidates,
                DebugPermissionCandidates,
                Bi("当前 Agent 不支持 Debug 调试模式。", "Current agent does not support Debug mode."),
                activeUnified,
                hasCustomAgent),
        ];
    }

    /// <summary>
    /// Applies a unified mode selection to <paramref name="composer"/>, returning any mapped ACP mode ID and
    /// permission ID that the caller should forward to the live session transport.
    /// </summary>
    public static bool TrySelectUnifiedMode(
        AwComposerState composer,
        string unifiedModeId,
        out string? mappedAcpModeId,
        out string? mappedPermissionId)
    {
        ArgumentNullException.ThrowIfNull(composer);

        mappedAcpModeId = null;
        mappedPermissionId = null;

        var option = ResolveOptions(composer)
            .FirstOrDefault(o => string.Equals(o.Id, unifiedModeId, StringComparison.OrdinalIgnoreCase));
        if (option is null || !option.IsSupported)
        {
            return false;
        }

        mappedAcpModeId = option.MappedAcpModeId;
        mappedPermissionId = option.MappedPermissionId;

        if (!string.IsNullOrWhiteSpace(mappedAcpModeId))
        {
            composer.SelectMode(mappedAcpModeId);
        }
        else
        {
            composer.ClearCustomAgentSelection();
        }

        if (!string.IsNullOrWhiteSpace(mappedPermissionId))
        {
            composer.SelectPermission(mappedPermissionId);
        }

        composer.SelectedUnifiedModeId = option.Id;
        composer.SelectedModeLabel = option.Label;
        return true;
    }

    private static AwUnifiedModeOption BuildOption(
        string id,
        string label,
        string description,
        IReadOnlyList<AwChoiceItem> acpModes,
        IReadOnlyList<AwPermissionStop> permissions,
        string[] acpCandidates,
        string[] permissionCandidates,
        string disabledReason,
        string? activeUnifiedId,
        bool hasCustomAgent)
    {
        var mappedAcp = FindMatchingAcpMode(acpModes, acpCandidates);
        var mappedPerm = FindMatchingPermission(permissions, permissionCandidates);
        var supported = mappedAcp is not null || mappedPerm is not null;
        var isSelected = !hasCustomAgent && string.Equals(activeUnifiedId, id, StringComparison.OrdinalIgnoreCase);

        return new AwUnifiedModeOption(
            Id: id,
            Label: label,
            Description: description,
            MappedAcpModeId: mappedAcp,
            MappedPermissionId: mappedPerm,
            IsSupported: supported,
            DisabledReason: supported ? null : disabledReason,
            IsSelected: isSelected);
    }

    private static string? FindMatchingAcpMode(IReadOnlyList<AwChoiceItem> acpModes, string[] candidates)
    {
        if (acpModes.Count == 0)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            for (var i = 0; i < acpModes.Count; i++)
            {
                var mode = acpModes[i];
                if (string.Equals(mode.Id, candidate, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mode.Label, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return mode.Id;
                }
            }
        }

        return null;
    }

    private static string? FindMatchingPermission(IReadOnlyList<AwPermissionStop> permissions, string[] candidates)
    {
        if (permissions.Count == 0)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            for (var i = 0; i < permissions.Count; i++)
            {
                if (string.Equals(permissions[i].Id, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return permissions[i].Id;
                }
            }
        }

        return null;
    }
}
