using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Explorer.Files;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Explorer.Solution;

public enum SolutionNodeKind
{
    Solution,
    SolutionFolder,
    Project,
    Dependencies,
    PackagesGroup,
    Package,
    ProjectReferencesGroup,
    ProjectReference,
    Directory,
    File,
}

public sealed partial class SolutionNodeViewModel : ObservableObject
{
    public SolutionNodeViewModel(
        string name,
        string? fullPath,
        SolutionNodeKind kind,
        LucideIconKind icon,
        string? detail = null,
        bool isExecutable = false,
        string? projectPath = null,
        string? packageId = null)
    {
        Name = name;
        FullPath = fullPath;
        Kind = kind;
        Icon = icon;
        Detail = detail;
        IsExecutable = isExecutable;
        ProjectPath = projectPath;
        PackageId = packageId;
    }

    public string Name { get; }

    public string? FullPath { get; }

    public SolutionNodeKind Kind { get; }

    public string? Detail { get; }

    public LucideIconKind Icon { get; }

    public bool IsExecutable { get; }

    public string? ProjectPath { get; }

    public string? PackageId { get; }

    private readonly BatchObservableCollection<SolutionNodeViewModel> _children = [];

    public ObservableCollection<SolutionNodeViewModel> Children => _children;

    internal BatchObservableCollection<SolutionNodeViewModel> BatchChildren => _children;

    [ObservableProperty] public partial bool IsLoaded { get; set; }

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGitBadge))]
    public partial string? GitBadge { get; set; }

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    public bool HasGitBadge => !string.IsNullOrWhiteSpace(GitBadge);
}
