using Octopus.Core.Projects;

namespace Octopus.App.Services;

public sealed class ProjectChangedEventArgs(
    ProjectChangeKind kind,
    Project? project = null,
    ProjectItem? item = null,
    string? previousPath = null) : EventArgs
{
    public ProjectChangeKind Kind { get; } = kind;
    public Project? Project { get; } = project;
    public ProjectItem? Item { get; } = item;
    /// <summary>Set when a local project was relocated to a new root directory: the path it pointed to before.</summary>
    public string? PreviousPath { get; } = previousPath;
}
