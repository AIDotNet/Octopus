using Octopus.Plugins.Skills;

namespace Octopus.Plugins.Customizations;

/// <summary>
/// Tracks which custom agent's instructions an ACP session already has, and builds what to put in front of the next
/// prompt when the selection changes. CLI agents have no "custom agent" switch of their own, so the agent file's
/// instructions are handed over in the conversation, once per change, the way plugin launch instructions are.
/// </summary>
public sealed class CustomAgentPromptTracker
{
    private string? _appliedId;
    private string? _appliedName;

    /// <summary>The session is new (or restarted): it has no custom agent instructions yet.</summary>
    public void Reset()
    {
        _appliedId = null;
        _appliedName = null;
    }

    /// <summary>
    /// The text to prepend to the next prompt, or null when nothing changed. A file that cannot be read yields null
    /// without recording the agent as applied, so the next prompt tries again.
    /// </summary>
    /// <param name="readFile">Reads an agent file; returns null when it cannot.</param>
    public string? NextPreamble(string? selectedId, string? displayName, string? sourcePath, Func<string, string?> readFile)
    {
        if (selectedId is null || sourcePath is null)
        {
            if (_appliedName is null) return null;
            var ended = BuildDeactivation(_appliedName);
            Reset();
            return ended;
        }
        if (string.Equals(selectedId, _appliedId, StringComparison.Ordinal)) return null;

        var name = string.IsNullOrWhiteSpace(displayName) ? selectedId : displayName;
        var content = readFile(sourcePath);
        var activation = content is null ? null : BuildActivation(name, content);
        if (activation is null) return null;
        _appliedId = selectedId;
        _appliedName = name;
        return activation;
    }

    /// <summary>The agent file's instructions (front matter removed), or null when it has none.</summary>
    public static string? BuildActivation(string displayName, string agentFileContent)
    {
        var body = SkillMarkdownCodec.Parse(agentFileContent, displayName).Body.Trim();
        if (body.Length == 0) return null;
        var name = Attribute(displayName);
        return $"""
            <custom-agent name="{name}">
            From this message on, act as the custom agent "{name}" and follow its instructions below until told otherwise. They replace any custom agent instructions given earlier in this conversation.

            {body}
            </custom-agent>
            """;
    }

    public static string BuildDeactivation(string displayName)
    {
        var name = Attribute(displayName);
        return $"""
            <custom-agent-ended name="{name}">
            Stop following the instructions of the custom agent "{name}" and continue as yourself.
            </custom-agent-ended>
            """;
    }

    private static string Attribute(string value) => value.Replace('"', '\'').Replace('\n', ' ').Replace('\r', ' ');
}
