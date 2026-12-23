namespace Octopus.Core.Agents;

/// <summary>Which of the unified <see cref="PermissionModes"/> a graphical (ACP) session of an agent offers.</summary>
public static class AgentPermissionSupport
{
    /// <summary>Levels Octopus enforces itself by answering the agent's permission requests.</summary>
    private static readonly string[] ClientEnforcedModes =
        [PermissionModes.Default, PermissionModes.AcceptEdits, PermissionModes.DontAsk, PermissionModes.Full];

    /// <summary>
    /// True when the agent's ACP mode list has no full-access mode but Octopus can still grant Full by approving
    /// every request, so the mode the agent reports back must not replace the user's Full selection.
    /// </summary>
    public static bool SupportsClientSideFull(this AgentDefinition? definition) =>
        definition?.Acp?.PermissionModes?.ContainsKey(PermissionModes.Full) != true
        && (definition?.Acp?.FullAccessArgs is { Count: > 0 }
            || definition?.Capabilities.Permission?.Modes.ContainsKey(PermissionModes.Full) == true);

    /// <summary>
    /// True when the level read back from the agent's mode (<paramref name="reported"/>) must not replace the user's
    /// <paramref name="selected"/> one, because Octopus enforces the difference and the agent cannot tell them apart.
    /// </summary>
    public static bool KeepsPermissionSelection(this AgentDefinition? definition, string selected, string reported)
    {
        // With client-side Full the agent stays in an asking mode and Octopus approves.
        if (selected == PermissionModes.Full && definition.SupportsClientSideFull())
        {
            return reported is PermissionModes.Default or PermissionModes.AcceptEdits;
        }

        // Levels registered with the same native mode, such as Ask and Codex's Don't Ask.
        return definition?.Acp?.PermissionModes is { } map
            && map.TryGetValue(selected, out var selectedMode)
            && map.TryGetValue(reported, out var reportedMode)
            && string.Equals(selectedMode, reportedMode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The registered ACP modes (plus client-side Full), in the order of <see cref="PermissionModes.All"/>;
    /// an agent without an ACP mode list only offers what Octopus enforces itself.
    /// </summary>
    public static IReadOnlyList<string> GuiPermissionModes(this AgentDefinition? definition)
    {
        if (definition?.Acp?.PermissionModes is not { Count: > 0 } map)
        {
            return ClientEnforcedModes;
        }

        var clientFull = definition.SupportsClientSideFull();
        return [.. PermissionModes.All.Where(mode => map.ContainsKey(mode) || (mode == PermissionModes.Full && clientFull))];
    }
}
