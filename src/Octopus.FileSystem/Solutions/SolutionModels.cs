namespace Octopus.FileSystem.Solutions;

public sealed record SolutionDocument(
    string Path,
    string Name,
    IReadOnlyList<SolutionFolder> Folders,
    IReadOnlyList<SolutionProject> Projects);

public sealed record SolutionFolder(
    string Id,
    string Name,
    string? ParentId,
    IReadOnlyList<string> Items);

public sealed record SolutionProject(
    string Id,
    string Name,
    string RelativePath,
    string FullPath,
    string? FolderId,
    string TypeId);

public sealed record MsBuildProjectInfo(
    string FullPath,
    string Name,
    string? OutputType,
    IReadOnlyList<string> TargetFrameworks,
    IReadOnlyList<MsBuildPackageReference> Packages,
    IReadOnlyList<string> ProjectReferences,
    bool IsExecutable);

public sealed record MsBuildPackageReference(
    string Id,
    string? Version,
    bool IsCentrallyManaged);

public sealed record NuGetPackageSearchItem(
    string Id,
    string Version,
    string? Description,
    long TotalDownloads,
    IReadOnlyList<string> Versions);
