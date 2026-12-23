using AwAUI.Svg;

namespace Octopus.App.AgentGui;

/// <summary>One more button in the conversation header, for something only its owner knows about.</summary>
/// <param name="Slot">Its <c>data-slot</c>.</param>
public sealed record AwAgentHeaderAction(
    string Slot,
    SvgDocument Icon,
    string Label,
    Action OnInvoke,
    bool ShowLabel = false,
    bool IsActive = false);

/// <summary>What an owner of <see cref="AwAgentGuiTabView"/> adds to its header: where the conversation runs, and buttons.</summary>
public sealed record AwAgentHeaderExtras(string? HostLabel, IReadOnlyList<AwAgentHeaderAction> Actions);
