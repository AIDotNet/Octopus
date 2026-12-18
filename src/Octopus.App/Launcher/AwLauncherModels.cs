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
