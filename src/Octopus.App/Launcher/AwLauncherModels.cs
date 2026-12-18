using Octopus.Core.Agents;

namespace Octopus.App.AgentLauncher;

/// <summary>One installed agent row shown in the first-level launcher menu.</summary>
public sealed record AwLauncherAgentItem(
    string Id,
    string Name,
    bool SupportsAcp,
    bool IsDefault = false,
    string? SourceBadge = null);

/// <summary>One plugin-contributed view entry shown in the launcher menu (e.g. Usage History).</summary>
public sealed record AwLauncherPluginViewItem(
    string ViewId,
    string Title,
    string? IconName = null,
    string? PluginName = null);

/// <summary>One selectable model row shown in <c>AwAgentLaunchPanel</c>.</summary>
public sealed record AwLauncherModelOption(
    string Id,
    string Label,
    string? IconKey = null,
    string? Badge = null,
    string? Note = null,
    bool IsDefault = false,
    bool IsCustom = false);

/// <summary>One selectable effort choice shown in <c>AwAgentLaunchPanel</c>.</summary>
public sealed record AwLauncherEffortOption(
    string Id,
    string Label);

/// <summary>Full launch configuration emitted by <c>AwAgentLaunchPanel</c> when starting a session.</summary>
public sealed record AwAgentLaunchSpec(
    string ProjectId,
    string AgentId,
    string? ModelId,
    string? Effort,
    bool? Fast,
    string? Permission,
    string? BackendRef,
    string? AccountId,
    string? Prompt,
    AgentSurface Surface);
