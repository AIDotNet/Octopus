using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Shell;

namespace Octopus.App.AgentGui;

/// <summary>
/// What the conversation header shows about its surroundings: the session's title, its project, and the workbench layout,
/// which decides between the one-line toolbar (classic) and the two-line header with an overflow menu (inset).
/// </summary>
public sealed partial class AwAgentHeaderContext : ObservableObject
{
    /// <summary>The title the session has in the sidebar and on its tab. Empty where the owner has none.</summary>
    [ObservableProperty]
    private string _sessionTitle = string.Empty;

    [ObservableProperty]
    private string _projectName = string.Empty;

    /// <summary>The workbench layout the header follows. Without one the header is the classic toolbar.</summary>
    [ObservableProperty]
    private LayoutCustomizerState? _layout;
}

public sealed partial class AwAgentGuiTabState
{
    public AwAgentHeaderContext Header { get; } = new();
}
