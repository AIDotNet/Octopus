using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Debug;
using Octopus.App.Explorer.Files;
using Octopus.App.Explorer.Git;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.FileSystem;
using Octopus.FileSystem.Solutions;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Ssh;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Explorer.Solution;

public sealed partial class NuGetSearchRowViewModel : ObservableObject
{
    public NuGetSearchRowViewModel(NuGetPackageSearchItem item, string? installedVersion)
    {
        Id = item.Id;
        Version = item.Version;
        Description = item.Description;
        TotalDownloads = item.TotalDownloads;
        InstalledVersion = installedVersion;
    }

    public string Id { get; }

    public string Version { get; }

    public string? Description { get; }

    public long TotalDownloads { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalled), nameof(CanUpdate), nameof(VersionDisplay))]
    public partial string? InstalledVersion { get; set; }

    public bool IsInstalled => !string.IsNullOrWhiteSpace(InstalledVersion);

    public bool CanUpdate => IsInstalled && !string.IsNullOrWhiteSpace(Version)
        && !string.Equals(InstalledVersion, Version, StringComparison.OrdinalIgnoreCase);

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public string VersionDisplay => CanUpdate
        ? $"{InstalledVersion} / {Version}"
        : Version;
}

public sealed class NuGetInstalledPackageRowViewModel(string id, string? version, bool isCentrallyManaged)
{
    public string Id { get; } = id;

    public string? Version { get; } = version;

    public bool IsCentrallyManaged { get; } = isCentrallyManaged;

    public string VersionDisplay => string.IsNullOrWhiteSpace(Version)
        ? ""
        : IsCentrallyManaged ? $"{Version} (CPM)" : Version;
}

public sealed partial class SolutionPanelViewModel : ObservableObject, IDisposable
{
    private const long MaxSolutionReadBytes = 2 * 1024 * 1024;
    private const int MaxProjectParseConcurrency = 4;
    private const int MaxReadAheadFolders = 64;
    private const int ReadAheadParallelism = 4;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        "node_modules",
        "dist",
        "build",
        "target",
        ".next",
        ".nuxt",
        ".venv",
        "venv",
        "__pycache__",
        "packages",
        ".idea",
        ".vscode",
    };

    private readonly IFileTreeService _localTree;
    private readonly IProcessRunner? _processRunner;
    private readonly RemoteClientRuntime? _remoteRuntime;
    private readonly IDebugSessionManager? _debugSessions;
    private readonly NuGetSearchClient _nugetClient = new();
    private readonly Dictionary<string, MsBuildProjectInfo> _projectsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _gitBadgesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<SolutionNodeViewModel>> _nodesByNormalizedPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<SolutionNodeViewModel> _decoratedNodes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SolutionNodeViewModel> _loadingNodes = new(ReferenceEqualityComparer.Instance);
    private readonly BatchObservableCollection<SolutionNodeViewModel> _roots = [];
    private readonly BatchObservableCollection<NuGetSearchRowViewModel> _nugetSearchResults = [];
    private readonly BatchObservableCollection<NuGetInstalledPackageRowViewModel> _installedPackages = [];

    private IFileTreeService _activeTree;
    private string? _rootPath;
    private string? _remoteHostId;
    private string? _loadedSolutionPath;
    private bool _isSolutionContentLoaded;
    private GitStatus? _pendingGitStatus;
    private string? _pendingGitRoot;
    private bool _gitBadgesApplied;
    private CancellationTokenSource? _nugetSearchCts;
    private CancellationTokenSource? _commandCts;
    private int _generation;
    private bool _suppressSelectionLoad;
    private bool _disposed;

    public SolutionPanelViewModel(
        IFileTreeService localTree,
        IProcessRunner? processRunner = null,
        RemoteClientRuntime? remoteRuntime = null,
        IDebugSessionManager? debugSessions = null)
    {
        ArgumentNullException.ThrowIfNull(localTree);
        _localTree = localTree;
        _activeTree = localTree;
        _processRunner = processRunner;
        _remoteRuntime = remoteRuntime;
        _debugSessions = debugSessions;
    }

    public ObservableCollection<SolutionNodeViewModel> Roots => _roots;

    public ObservableCollection<NuGetSearchRowViewModel> NuGetSearchResults => _nugetSearchResults;

    public ObservableCollection<NuGetInstalledPackageRowViewModel> InstalledPackages => _installedPackages;

    internal bool IsSolutionContentLoaded =>
        _isSolutionContentLoaded && string.Equals(_loadedSolutionPath, SelectedSolutionPath, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMultipleSolutions), nameof(HasSingleSolution))]
    public partial IReadOnlyList<SelectOption> SolutionOptions { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMultipleSolutions), nameof(HasSingleSolution))]
    public partial bool HasSolutions { get; private set; }

    [ObservableProperty] public partial string? SelectedSolutionPath { get; set; }

    [ObservableProperty] public partial string ActiveSolutionName { get; private set; } = "";

    [ObservableProperty] public partial SolutionNodeViewModel? SelectedNode { get; set; }

    [ObservableProperty] public partial SolutionNodeViewModel? ContextNode { get; set; }

    [ObservableProperty] public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommandStatus))]
    public partial bool IsRunningCommand { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommandStatus))]
    public partial string? CommandStatusText { get; private set; }

    [ObservableProperty] public partial bool IsCommandError { get; private set; }

    [ObservableProperty] public partial bool IsNuGetManagerOpen { get; set; }

    [ObservableProperty] public partial string? NuGetTargetProjectPath { get; private set; }

    [ObservableProperty] public partial string NuGetTargetProjectName { get; private set; } = "";

    [ObservableProperty] public partial string NuGetSearchQuery { get; set; } = "";

    [ObservableProperty] public partial bool IsSearchingNuGet { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNuGetSearchError))]
    public partial string? NuGetSearchError { get; private set; }

    [ObservableProperty] public partial bool HasNuGetSearchResults { get; private set; }

    [ObservableProperty] public partial bool HasInstalledPackages { get; private set; }

    public bool HasMultipleSolutions => SolutionOptions.Count > 1;

    public bool HasSingleSolution => SolutionOptions.Count == 1;

    public bool HasCommandStatus => IsRunningCommand || !string.IsNullOrWhiteSpace(CommandStatusText);

    public bool HasNuGetSearchError => !string.IsNullOrWhiteSpace(NuGetSearchError);

    public event EventHandler<string>? OpenRequested;

    public event EventHandler<SolutionNodeViewModel>? ExpandRootRequested;

    private SolutionNodeViewModel? TargetNode => ContextNode ?? SelectedNode;

    partial void OnSelectedSolutionPathChanged(string? value)
    {
        NotifyCommandStates();
        if (_suppressSelectionLoad || string.IsNullOrWhiteSpace(value)) return;
        ActiveSolutionName = GetPathFileName(value);
        var generation = Interlocked.Increment(ref _generation);
        _ = LoadSelectedSolutionAsync(value, generation, CancellationToken.None);
    }

    partial void OnSelectedNodeChanged(SolutionNodeViewModel? value) => NotifyCommandStates();

    partial void OnContextNodeChanged(SolutionNodeViewModel? value) => NotifyCommandStates();

    partial void OnIsRunningCommandChanged(bool value) => NotifyCommandStates();

    partial void OnNuGetTargetProjectPathChanged(string? value) => NotifyCommandStates();

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _rootPath = null;
        _remoteHostId = null;
        _activeTree = _localTree;
        _loadedSolutionPath = null;
        _isSolutionContentLoaded = false;
        _pendingGitStatus = null;
        _pendingGitRoot = null;
        _gitBadgesApplied = false;
        _projectsByPath.Clear();
        _gitBadgesByPath.Clear();
        _nodesByNormalizedPath.Clear();
        _decoratedNodes.Clear();
        _loadingNodes.Clear();
        if (_roots.Count > 0) _roots.Clear();
        SolutionOptions = [];
        HasSolutions = false;
        ActiveSolutionName = "";
        _suppressSelectionLoad = true;
        SelectedSolutionPath = null;
        _suppressSelectionLoad = false;
        SelectedNode = null;
        ContextNode = null;
        IsLoading = false;
        CloseNuGetManager();
        NotifyCommandStates();
    }

    internal sealed class SolutionSnapshot(
        string rootPath,
        IReadOnlyList<SelectOption> solutionOptions,
        bool hasSolutions,
        string? selectedSolutionPath,
        string activeSolutionName,
        bool isSolutionContentLoaded,
        string? loadedSolutionPath,
        List<SolutionNodeViewModel> roots,
        Dictionary<string, MsBuildProjectInfo> projectsByPath,
        Dictionary<string, List<SolutionNodeViewModel>> nodesByNormalizedPath,
        HashSet<SolutionNodeViewModel> decoratedNodes,
        Dictionary<string, string> gitBadgesByPath,
        bool gitBadgesApplied)
    {
        public string RootPath { get; } = rootPath;
        public IReadOnlyList<SelectOption> SolutionOptions { get; } = solutionOptions;
        public bool HasSolutions { get; } = hasSolutions;
        public string? SelectedSolutionPath { get; } = selectedSolutionPath;
        public string ActiveSolutionName { get; } = activeSolutionName;
        public bool IsSolutionContentLoaded { get; } = isSolutionContentLoaded;
        public string? LoadedSolutionPath { get; } = loadedSolutionPath;
        public List<SolutionNodeViewModel> Roots { get; } = roots;
        public Dictionary<string, MsBuildProjectInfo> ProjectsByPath { get; } = projectsByPath;
        public Dictionary<string, List<SolutionNodeViewModel>> NodesByNormalizedPath { get; } = nodesByNormalizedPath;
        public HashSet<SolutionNodeViewModel> DecoratedNodes { get; } = decoratedNodes;
        public Dictionary<string, string> GitBadgesByPath { get; } = gitBadgesByPath;
        public bool GitBadgesApplied { get; } = gitBadgesApplied;
    }

    internal SolutionSnapshot? CaptureSnapshot()
    {
        if (string.IsNullOrWhiteSpace(_rootPath) || !string.IsNullOrWhiteSpace(_remoteHostId) || _activeTree is IRemoteFileTree)
        {
            return null;
        }
        var nodesCopy = new Dictionary<string, List<SolutionNodeViewModel>>(_nodesByNormalizedPath.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, list) in _nodesByNormalizedPath)
        {
            nodesCopy[key] = [.. list];
        }
        return new SolutionSnapshot(
            _rootPath,
            SolutionOptions,
            HasSolutions,
            SelectedSolutionPath,
            ActiveSolutionName,
            _isSolutionContentLoaded,
            _loadedSolutionPath,
            [.. _roots],
            new Dictionary<string, MsBuildProjectInfo>(_projectsByPath, StringComparer.OrdinalIgnoreCase),
            nodesCopy,
            new HashSet<SolutionNodeViewModel>(_decoratedNodes, ReferenceEqualityComparer.Instance),
            new Dictionary<string, string>(_gitBadgesByPath, StringComparer.OrdinalIgnoreCase),
            _gitBadgesApplied);
    }

    internal bool RestoreSnapshot(SolutionSnapshot snapshot)
    {
        if (_disposed || snapshot is null) return false;
        Interlocked.Increment(ref _generation);
        _rootPath = snapshot.RootPath;
        _remoteHostId = null;
        _activeTree = _localTree;
        _loadingNodes.Clear();
        _projectsByPath.Clear();
        foreach (var (k, v) in snapshot.ProjectsByPath) _projectsByPath[k] = v;
        _nodesByNormalizedPath.Clear();
        foreach (var (k, v) in snapshot.NodesByNormalizedPath) _nodesByNormalizedPath[k] = [.. v];
        _decoratedNodes.Clear();
        foreach (var n in snapshot.DecoratedNodes) _decoratedNodes.Add(n);
        _gitBadgesByPath.Clear();
        foreach (var (k, v) in snapshot.GitBadgesByPath) _gitBadgesByPath[k] = v;
        _gitBadgesApplied = snapshot.GitBadgesApplied;
        _isSolutionContentLoaded = snapshot.IsSolutionContentLoaded;
        _loadedSolutionPath = snapshot.LoadedSolutionPath;

        SolutionOptions = snapshot.SolutionOptions;
        HasSolutions = snapshot.HasSolutions;
        ActiveSolutionName = snapshot.ActiveSolutionName;
        _suppressSelectionLoad = true;
        SelectedSolutionPath = snapshot.SelectedSolutionPath;
        _suppressSelectionLoad = false;
        SelectedNode = null;
        ContextNode = null;
        IsLoading = false;
        CloseNuGetManager();

        if (snapshot.Roots.Count > 0 || _roots.Count > 0)
        {
            _roots.ReplaceAll(snapshot.Roots);
        }
        if (_roots.Count > 0)
        {
            ExpandRootRequested?.Invoke(this, _roots[0]);
        }
        NotifyCommandStates();
        return true;
    }

    /// <summary>
    /// Detects <c>.slnx</c>/<c>.sln</c> availability from already-listed root nodes without reading or parsing any
    /// solution or project files. Parsing is deferred until <see cref="EnsureSolutionLoadedAsync"/> is called.
    /// </summary>
    internal void DetectSolutionsFromRootNodes(
        string? rootPath,
        IReadOnlyList<FileNodeViewModel> rootNodes,
        IFileTreeService? treeService = null,
        string? remoteHostId = null)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            Clear();
            return;
        }

        List<FileNodeViewModel>? solutions = null;
        for (var i = 0; i < rootNodes.Count; i++)
        {
            var node = rootNodes[i];
            if (node.IsDirectory) continue;
            if (node.Name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                || node.Name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
            {
                (solutions ??= []).Add(node);
            }
        }

        SelectOption[] options;
        if (solutions is null)
        {
            options = [];
        }
        else
        {
            solutions.Sort(static (a, b) =>
            {
                var aSlnx = a.Name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                var bSlnx = b.Name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                var cmp = aSlnx.CompareTo(bSlnx);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });
            options = new SelectOption[solutions.Count];
            for (var i = 0; i < solutions.Count; i++)
            {
                options[i] = new SelectOption(solutions[i].FullPath, solutions[i].Name);
            }
        }

        var nextTree = treeService ?? _localTree;
        // If we are already configured for this exact root and the solution list is unchanged, preserve loaded state.
        if (string.Equals(_rootPath, rootPath, StringComparison.Ordinal)
            && string.Equals(_remoteHostId, remoteHostId, StringComparison.Ordinal)
            && ReferenceEquals(_activeTree, nextTree)
            && SameSolutionOptions(SolutionOptions, options))
        {
            return;
        }

        Interlocked.Increment(ref _generation);
        _rootPath = rootPath;
        _activeTree = nextTree;
        _remoteHostId = remoteHostId;
        _loadedSolutionPath = null;
        _isSolutionContentLoaded = false;
        _gitBadgesApplied = false;
        _loadingNodes.Clear();
        _projectsByPath.Clear();
        _gitBadgesByPath.Clear();
        _nodesByNormalizedPath.Clear();
        _decoratedNodes.Clear();
        if (_roots.Count > 0) _roots.Clear();
        SelectedNode = null;
        ContextNode = null;
        IsLoading = false;

        SolutionOptions = options;
        HasSolutions = options.Length > 0;

        if (solutions is null || solutions.Count == 0)
        {
            ActiveSolutionName = "";
            _suppressSelectionLoad = true;
            SelectedSolutionPath = null;
            _suppressSelectionLoad = false;
            CloseNuGetManager();
            NotifyCommandStates();
            return;
        }

        var targetPath = solutions[0].FullPath;
        for (var i = 0; i < solutions.Count; i++)
        {
            if (string.Equals(solutions[i].FullPath, SelectedSolutionPath, StringComparison.OrdinalIgnoreCase))
            {
                targetPath = solutions[i].FullPath;
                break;
            }
        }

        ActiveSolutionName = GetPathFileName(targetPath);
        _suppressSelectionLoad = true;
        SelectedSolutionPath = targetPath;
        _suppressSelectionLoad = false;
        CloseNuGetManager();
        NotifyCommandStates();
    }

    private static bool SameSolutionOptions(IReadOnlyList<SelectOption> a, SelectOption[] b)
    {
        if (a.Count != b.Length) return false;
        for (var i = 0; i < b.Length; i++)
        {
            if (!string.Equals(a[i].Value as string, b[i].Value as string, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Loads and parses the currently selected solution on demand if it has not been parsed yet.</summary>
    public Task EnsureSolutionLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !HasSolutions || string.IsNullOrWhiteSpace(SelectedSolutionPath) || IsSolutionContentLoaded)
        {
            return Task.CompletedTask;
        }
        var generation = Interlocked.Increment(ref _generation);
        return LoadSelectedSolutionAsync(SelectedSolutionPath, generation, cancellationToken);
    }

    public async Task LoadAsync(
        string? rootPath,
        IFileTreeService? treeService = null,
        string? remoteHostId = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        var generation = Interlocked.Increment(ref _generation);
        _rootPath = rootPath;
        _activeTree = treeService ?? _localTree;
        _remoteHostId = remoteHostId;
        _loadingNodes.Clear();

        if (string.IsNullOrWhiteSpace(rootPath))
        {
            Clear();
            return;
        }

        IsLoading = true;
        try
        {
            var entries = await ListEntriesAsync(_activeTree, rootPath, cancellationToken);
            if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var solutions = entries
                .Where(e => !e.IsDirectory
                    && (e.Name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                        || e.Name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(e => e.Name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var options = solutions
                .Select(s => new SelectOption(s.FullPath, s.Name))
                .ToArray();

            SolutionOptions = options;
            HasSolutions = options.Length > 0;

            if (solutions.Count == 0)
            {
                _loadedSolutionPath = null;
                _isSolutionContentLoaded = false;
                _projectsByPath.Clear();
                _nodesByNormalizedPath.Clear();
                _decoratedNodes.Clear();
                if (_roots.Count > 0) _roots.Clear();
                ActiveSolutionName = "";
                _suppressSelectionLoad = true;
                SelectedSolutionPath = null;
                _suppressSelectionLoad = false;
                CloseNuGetManager();
                NotifyCommandStates();
                return;
            }

            var targetPath = solutions.Any(s => string.Equals(s.FullPath, SelectedSolutionPath, StringComparison.OrdinalIgnoreCase))
                ? SelectedSolutionPath!
                : solutions[0].FullPath;

            ActiveSolutionName = GetPathFileName(targetPath);
            _suppressSelectionLoad = true;
            SelectedSolutionPath = targetPath;
            _suppressSelectionLoad = false;

            await LoadSelectedSolutionAsync(targetPath, generation, cancellationToken);
        }
        finally
        {
            if (generation == Volatile.Read(ref _generation))
            {
                IsLoading = false;
            }
        }
    }

    private sealed record ParsedSolutionResult(
        SolutionDocument? Document,
        Dictionary<string, MsBuildProjectInfo>? Projects,
        string? Error,
        bool Missing);

    private async Task LoadSelectedSolutionAsync(string solutionPath, int generation, CancellationToken cancellationToken)
    {
        IsLoading = true;
        try
        {
            var tree = _activeTree;
            var parsed = await Task.Run(async () =>
            {
                var content = await ReadTextAsync(tree, solutionPath, cancellationToken).ConfigureAwait(false);
                if (content is null || _disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
                {
                    return new ParsedSolutionResult(null, null, null, content is null);
                }

                SolutionDocument document;
                try
                {
                    document = SolutionParser.Parse(solutionPath, content);
                }
                catch (Exception ex) when (ex is XmlException or FormatException or InvalidOperationException)
                {
                    return new ParsedSolutionResult(null, null, ex.Message, false);
                }

                var centralPackages = await LoadCentralPackagesAsync(tree, solutionPath, cancellationToken).ConfigureAwait(false);
                if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
                {
                    return new ParsedSolutionResult(null, null, null, false);
                }

                var projectInfos = await ParseProjectsAsync(tree, document.Projects, centralPackages, cancellationToken).ConfigureAwait(false);
                return new ParsedSolutionResult(document, projectInfos, null, false);
            }, cancellationToken);

            if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (parsed.Error is not null)
            {
                _loadedSolutionPath = null;
                _isSolutionContentLoaded = false;
                _projectsByPath.Clear();
                _nodesByNormalizedPath.Clear();
                _decoratedNodes.Clear();
                if (_roots.Count > 0) _roots.Clear();
                IsCommandError = true;
                CommandStatusText = parsed.Error;
                NotifyCommandStates();
                return;
            }

            if (parsed.Missing || parsed.Document is null || parsed.Projects is null)
            {
                _loadedSolutionPath = null;
                _isSolutionContentLoaded = false;
                _projectsByPath.Clear();
                _nodesByNormalizedPath.Clear();
                _decoratedNodes.Clear();
                if (_roots.Count > 0) _roots.Clear();
                NotifyCommandStates();
                return;
            }

            _projectsByPath.Clear();
            foreach (var (path, info) in parsed.Projects)
            {
                _projectsByPath[path] = info;
            }

            var rootNode = BuildSolutionTree(parsed.Document, parsed.Projects);

            _nodesByNormalizedPath.Clear();
            _decoratedNodes.Clear();
            RegisterTreeIndex(rootNode);
            _loadedSolutionPath = solutionPath;
            _isSolutionContentLoaded = true;
            _roots.ReplaceAll([rootNode]);

            if (!_gitBadgesApplied && _pendingGitStatus is not null)
            {
                ApplyGitStatusCore(_pendingGitStatus, _pendingGitRoot);
            }
            else if (_gitBadgesByPath.Count > 0)
            {
                ApplyGitBadgesToIndexedNodes();
            }

            if (IsNuGetManagerOpen && !string.IsNullOrWhiteSpace(NuGetTargetProjectPath))
            {
                RefreshInstalledPackagesForTarget(NuGetTargetProjectPath);
            }

            ExpandRootRequested?.Invoke(this, rootNode);
            NotifyCommandStates();
        }
        finally
        {
            if (generation == Volatile.Read(ref _generation))
            {
                IsLoading = false;
            }
        }
    }

    public async Task EnsureLoadedAsync(SolutionNodeViewModel node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_disposed) return;
        if (node.Kind is not (SolutionNodeKind.Project or SolutionNodeKind.Directory)) return;

        var generation = Volatile.Read(ref _generation);
        if (!_loadingNodes.Add(node)) return;

        try
        {
            if (!node.IsLoaded)
            {
                await LoadDirectDirectoryChildrenAsync(node, generation, cancellationToken);
            }

            if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Read one level ahead for child directories (bounded & parallel off UI thread) so Arc TreeView draws expand chevrons immediately.
            var childDirs = node.BatchChildren
                .Where(c => c.Kind == SolutionNodeKind.Directory && !c.IsLoaded)
                .Take(MaxReadAheadFolders)
                .ToArray();

            if (childDirs.Length > 0)
            {
                var tree = _activeTree;
                var entriesByIndex = new IReadOnlyList<FileEntry>?[childDirs.Length];
                await Task.Run(async () =>
                {
                    using var gate = new SemaphoreSlim(ReadAheadParallelism, ReadAheadParallelism);
                    var tasks = new Task[childDirs.Length];
                    for (var i = 0; i < childDirs.Length; i++)
                    {
                        var index = i;
                        var dirPath = childDirs[index].FullPath;
                        tasks[index] = Task.Run(async () =>
                        {
                            if (string.IsNullOrWhiteSpace(dirPath)) return;
                            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
                                {
                                    return;
                                }
                                entriesByIndex[index] = await ListEntriesAsync(tree, dirPath, cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }, cancellationToken);
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }, cancellationToken);

                if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                for (var i = 0; i < childDirs.Length; i++)
                {
                    var childDir = childDirs[i];
                    if (childDir.IsLoaded) continue;
                    ApplyDirectoryEntries(childDir, entriesByIndex[i]);
                }
            }
        }
        finally
        {
            _loadingNodes.Remove(node);
        }
    }

    private async Task LoadDirectDirectoryChildrenAsync(SolutionNodeViewModel node, int generation, CancellationToken cancellationToken)
    {
        var directoryPath = node.Kind == SolutionNodeKind.Project
            ? GetDirectoryName(node.FullPath)
            : node.FullPath;

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            node.IsLoaded = true;
            return;
        }

        var entries = await ListEntriesAsync(_activeTree, directoryPath, cancellationToken);
        if (_disposed || generation != Volatile.Read(ref _generation) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        ApplyDirectoryEntries(node, entries);
    }

    private void ApplyDirectoryEntries(SolutionNodeViewModel node, IReadOnlyList<FileEntry>? entries)
    {
        if (entries is null || entries.Count == 0)
        {
            node.IsLoaded = true;
            return;
        }

        var projectFilePath = node.Kind == SolutionNodeKind.Project ? node.FullPath : null;
        var projectFileName = projectFilePath is not null ? GetPathFileName(projectFilePath) : null;

        var filtered = new List<FileEntry>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.IsDirectory && SkippedDirectories.Contains(entry.Name)) continue;
            if (projectFileName is not null && !entry.IsDirectory
                && string.Equals(entry.Name, projectFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            filtered.Add(entry);
        }

        filtered.Sort(static (a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        var newChildren = new List<SolutionNodeViewModel>(filtered.Count);
        for (var i = 0; i < filtered.Count; i++)
        {
            var entry = filtered[i];
            var child = entry.IsDirectory
                ? new SolutionNodeViewModel(
                    entry.Name,
                    entry.FullPath,
                    SolutionNodeKind.Directory,
                    LucideIconKind.Folder,
                    projectPath: node.ProjectPath)
                : new SolutionNodeViewModel(
                    entry.Name,
                    entry.FullPath,
                    SolutionNodeKind.File,
                    FileIcons.For(entry.Name, isDirectory: false, isExpanded: false),
                    projectPath: node.ProjectPath)
                {
                    IsLoaded = true,
                };

            RegisterNodeIndex(child);
            ApplyGitBadgeToNode(child);
            newChildren.Add(child);
        }

        node.BatchChildren.AddRange(newChildren);
        node.IsLoaded = true;
    }

    public void ApplyGitSnapshot(GitRepositorySnapshot? snapshot) =>
        ApplyGitStatus(snapshot?.Status, snapshot?.Root);

    internal void ApplyGitStatus(GitStatus? status, string? repositoryRoot)
    {
        _pendingGitStatus = status;
        _pendingGitRoot = repositoryRoot;

        if (!HasSolutions || _roots.Count == 0)
        {
            _gitBadgesByPath.Clear();
            _decoratedNodes.Clear();
            _gitBadgesApplied = false;
            return;
        }

        ApplyGitStatusCore(status, repositoryRoot);
    }

    private void ApplyGitStatusCore(GitStatus? status, string? repositoryRoot)
    {
        _gitBadgesByPath.Clear();

        if (status is not null)
        {
            for (var pass = 0; pass < 2; pass++)
            {
                var wantStaged = pass == 0;
                for (var i = 0; i < status.Changes.Count; i++)
                {
                    var change = status.Changes[i];
                    if (change.IsDirectory || change.IsStaged != wantStaged) continue;
                    var letter = GitKindInfo.Letter(change.Kind);
                    if (!string.IsNullOrWhiteSpace(change.FullPath))
                    {
                        _gitBadgesByPath[NormalizePathKey(change.FullPath)] = letter;
                    }

                    if (!string.IsNullOrWhiteSpace(repositoryRoot) && !string.IsNullOrWhiteSpace(change.Path))
                    {
                        var combined = CombinePath(repositoryRoot, change.Path);
                        _gitBadgesByPath[NormalizePathKey(combined)] = letter;
                    }
                }
            }
        }

        ApplyGitBadgesToIndexedNodes();
        _gitBadgesApplied = true;
    }

    private void ApplyGitBadgesToIndexedNodes()
    {
        // Incremental decoration: only touch previously decorated nodes and newly affected paths — O(changed), not O(all nodes).
        var affected = new HashSet<SolutionNodeViewModel>(_decoratedNodes, ReferenceEqualityComparer.Instance);
        foreach (var path in _gitBadgesByPath.Keys)
        {
            if (_nodesByNormalizedPath.TryGetValue(path, out var nodes))
            {
                for (var i = 0; i < nodes.Count; i++) affected.Add(nodes[i]);
            }
        }
        _decoratedNodes.Clear();
        foreach (var node in affected)
        {
            ApplyGitBadgeToNode(node);
        }
    }

    private void RegisterTreeIndex(SolutionNodeViewModel node)
    {
        RegisterNodeIndex(node);
        var children = node.BatchChildren;
        for (var i = 0; i < children.Count; i++)
        {
            RegisterTreeIndex(children[i]);
        }
    }

    private void RegisterNodeIndex(SolutionNodeViewModel node)
    {
        if (node.Kind is not (SolutionNodeKind.File or SolutionNodeKind.Project or SolutionNodeKind.Solution)
            || string.IsNullOrWhiteSpace(node.FullPath))
        {
            return;
        }
        var key = NormalizePathKey(node.FullPath);
        if (!_nodesByNormalizedPath.TryGetValue(key, out var list))
        {
            list = [];
            _nodesByNormalizedPath[key] = list;
        }
        list.Add(node);
    }

    public void RequestOpen(SolutionNodeViewModel? node)
    {
        if (node is null || string.IsNullOrWhiteSpace(node.FullPath)) return;
        if (node.Kind is SolutionNodeKind.File or SolutionNodeKind.ProjectReference)
        {
            OpenRequested?.Invoke(this, node.FullPath);
        }
    }

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_rootPath)) return;
        await LoadAsync(_rootPath, _activeTree, _remoteHostId, cancellationToken);
    }

    private bool CanOpenContext() =>
        TargetNode is { FullPath.Length: > 0, Kind: SolutionNodeKind.File or SolutionNodeKind.Project or SolutionNodeKind.ProjectReference or SolutionNodeKind.Solution };

    [RelayCommand(CanExecute = nameof(CanOpenContext))]
    public void OpenContext()
    {
        if (TargetNode is { FullPath: { Length: > 0 } path })
        {
            OpenRequested?.Invoke(this, path);
        }
    }

    private bool CanEditProjectFile() => ResolveEditProjectPath() is not null;

    [RelayCommand(CanExecute = nameof(CanEditProjectFile))]
    public void EditProjectFile()
    {
        if (ResolveEditProjectPath() is { } path)
        {
            OpenRequested?.Invoke(this, path);
        }
    }

    private bool CanRunBuildAction() => !IsRunningCommand && ResolveDotNetTargetPath() is not null;

    [RelayCommand(CanExecute = nameof(CanRunBuildAction))]
    public Task BuildAsync(CancellationToken cancellationToken = default)
    {
        if (ResolveDotNetTargetPath() is not { } target) return Task.CompletedTask;
        return RunDotNetAsync(
            AppLangResources.Get(AppLangResourceKind.SolutionBuild),
            ["build", target],
            GetDirectoryName(target),
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanRunBuildAction))]
    public Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        if (ResolveDotNetTargetPath() is not { } target) return Task.CompletedTask;
        return RunDotNetAsync(
            AppLangResources.Get(AppLangResourceKind.SolutionRebuild),
            ["build", "--no-incremental", target],
            GetDirectoryName(target),
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanRunBuildAction))]
    public Task CleanAsync(CancellationToken cancellationToken = default)
    {
        if (ResolveDotNetTargetPath() is not { } target) return Task.CompletedTask;
        return RunDotNetAsync(
            AppLangResources.Get(AppLangResourceKind.SolutionClean),
            ["clean", target],
            GetDirectoryName(target),
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanRunBuildAction))]
    public Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        if (ResolveDotNetTargetPath() is not { } target) return Task.CompletedTask;
        return RunDotNetAsync(
            AppLangResources.Get(AppLangResourceKind.SolutionRestore),
            ["restore", target],
            GetDirectoryName(target),
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanRunBuildAction))]
    public Task PublishAsync(CancellationToken cancellationToken = default)
    {
        if (ResolveDotNetTargetPath() is not { } target) return Task.CompletedTask;
        return RunDotNetAsync(
            AppLangResources.Get(AppLangResourceKind.SolutionPublish),
            ["publish", target],
            GetDirectoryName(target),
            cancellationToken);
    }

    private bool CanDebugProject()
    {
        if (IsRunningCommand) return false;
        var projectPath = TargetNode?.ProjectPath;
        if (string.IsNullOrWhiteSpace(projectPath)) return false;
        if (_projectsByPath.TryGetValue(projectPath, out var info))
        {
            return info.IsExecutable;
        }
        return TargetNode?.IsExecutable == true;
    }

    [RelayCommand(CanExecute = nameof(CanDebugProject))]
    public async Task DebugProjectAsync(CancellationToken cancellationToken = default)
    {
        var projectPath = TargetNode?.ProjectPath;
        if (string.IsNullOrWhiteSpace(projectPath)) return;

        var isLocal = string.IsNullOrWhiteSpace(_remoteHostId) && _activeTree is not IRemoteFileTree;
        var projectDir = GetDirectoryName(projectPath);

        if (isLocal && _debugSessions is not null && _projectsByPath.TryGetValue(projectPath, out var info) && info.IsExecutable)
        {
            IsRunningCommand = true;
            IsCommandError = false;
            CommandStatusText = $"{AppLangResources.Get(AppLangResourceKind.SolutionDebug)}: {info.Name}";
            try
            {
                var tfm = info.TargetFrameworks.FirstOrDefault();
                var programPath = string.IsNullOrWhiteSpace(tfm)
                    ? Path.Combine(projectDir, "bin", "Debug", $"{info.Name}.dll")
                    : Path.Combine(projectDir, "bin", "Debug", tfm, $"{info.Name}.dll");

                var config = new DebugLaunchConfig(
                    ProjectRoot: _rootPath ?? projectDir,
                    Program: programPath,
                    Cwd: projectDir,
                    BuildBeforeLaunch: true,
                    BuildCommand: $"dotnet build \"{projectPath}\"",
                    Name: info.Name);

                var snapshot = await _debugSessions.StartAsync(config, cancellationToken);
                if (snapshot.Status == DebugSessionStatus.Error)
                {
                    IsCommandError = true;
                    CommandStatusText = snapshot.ErrorMessage ?? $"{AppLangResources.Get(AppLangResourceKind.SolutionDebug)} failed";
                }
                else
                {
                    IsCommandError = false;
                    CommandStatusText = $"{AppLangResources.Get(AppLangResourceKind.SolutionDebug)}: {info.Name}";
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                IsCommandError = true;
                CommandStatusText = ex.Message;
            }
            finally
            {
                IsRunningCommand = false;
            }

            return;
        }

        await RunDotNetAsync(
            AppLangResources.Get(AppLangResourceKind.SolutionDebug),
            ["run", "--project", projectPath],
            projectDir,
            cancellationToken);
    }

    private bool CanOpenNuGetManager() => ResolveNuGetTargetProjectPath() is not null;

    [RelayCommand(CanExecute = nameof(CanOpenNuGetManager))]
    public void OpenNuGetManager()
    {
        var projectPath = ResolveNuGetTargetProjectPath();
        if (string.IsNullOrWhiteSpace(projectPath)) return;

        NuGetTargetProjectPath = projectPath;
        NuGetTargetProjectName = _projectsByPath.TryGetValue(projectPath, out var info)
            ? info.Name
            : GetFileNameWithoutExtension(projectPath);
        NuGetSearchError = null;
        RefreshInstalledPackagesForTarget(projectPath);
        IsNuGetManagerOpen = true;
    }

    [RelayCommand]
    public void CloseNuGetManager()
    {
        CancelNuGetSearch();
        IsNuGetManagerOpen = false;
        NuGetSearchError = null;
    }

    [RelayCommand]
    public async Task SearchNuGetAsync(CancellationToken cancellationToken = default)
    {
        var query = NuGetSearchQuery.Trim();
        CancelNuGetSearch();

        if (string.IsNullOrWhiteSpace(query))
        {
            NuGetSearchResults.Clear();
            HasNuGetSearchResults = false;
            NuGetSearchError = null;
            return;
        }

        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _nugetSearchCts = linked;
        IsSearchingNuGet = true;
        NuGetSearchError = null;

        try
        {
            var items = await _nugetClient.SearchAsync(query, includePrerelease: false, take: 20, linked.Token);
            if (_disposed || linked.IsCancellationRequested) return;

            var installedLookup = BuildInstalledPackageVersionLookup();
            var rows = new List<NuGetSearchRowViewModel>(items.Count);
            foreach (var item in items)
            {
                installedLookup.TryGetValue(item.Id, out var installedVersion);
                rows.Add(new NuGetSearchRowViewModel(item, installedVersion));
            }
            _nugetSearchResults.ReplaceAll(rows);

            HasNuGetSearchResults = _nugetSearchResults.Count > 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            NuGetSearchError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_nugetSearchCts, linked))
            {
                IsSearchingNuGet = false;
            }
        }
    }

    private bool CanMutateNuGet() => !IsRunningCommand && !string.IsNullOrWhiteSpace(ResolveActiveNuGetProjectPath());

    [RelayCommand(CanExecute = nameof(CanMutateNuGet))]
    public async Task InstallNuGetPackageAsync(object? parameter, CancellationToken cancellationToken = default)
    {
        var projectPath = ResolveActiveNuGetProjectPath();
        var (packageId, version) = ExtractPackageSpec(parameter);
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(packageId)) return;

        var args = new List<string> { "add", projectPath, "package", packageId };
        if (!string.IsNullOrWhiteSpace(version))
        {
            args.Add("--version");
            args.Add(version);
        }

        var succeeded = await RunDotNetAsync(
            $"{AppLangResources.Get(AppLangResourceKind.SolutionNuGetInstall)} {packageId}",
            args,
            GetDirectoryName(projectPath),
            cancellationToken);

        if (succeeded)
        {
            await ReloadCurrentSolutionAfterMutationAsync(cancellationToken);
        }
    }

    [RelayCommand(CanExecute = nameof(CanMutateNuGet))]
    public async Task UpdateNuGetPackageAsync(object? parameter, CancellationToken cancellationToken = default)
    {
        var projectPath = ResolveActiveNuGetProjectPath();
        var (packageId, version) = ExtractPackageSpec(parameter);
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(packageId)) return;

        var args = new List<string> { "add", projectPath, "package", packageId };
        if (!string.IsNullOrWhiteSpace(version) && parameter is NuGetSearchRowViewModel or NuGetPackageSearchItem)
        {
            args.Add("--version");
            args.Add(version);
        }

        var succeeded = await RunDotNetAsync(
            $"{AppLangResources.Get(AppLangResourceKind.SolutionNuGetUpdate)} {packageId}",
            args,
            GetDirectoryName(projectPath),
            cancellationToken);

        if (succeeded)
        {
            await ReloadCurrentSolutionAfterMutationAsync(cancellationToken);
        }
    }

    [RelayCommand(CanExecute = nameof(CanMutateNuGet))]
    public async Task RemoveNuGetPackageAsync(object? parameter, CancellationToken cancellationToken = default)
    {
        var projectPath = ResolveActiveNuGetProjectPath();
        var (packageId, _) = ExtractPackageSpec(parameter);
        if (string.IsNullOrWhiteSpace(packageId) && TargetNode is { Kind: SolutionNodeKind.Package, PackageId: { Length: > 0 } nodePkg })
        {
            packageId = nodePkg;
        }

        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(packageId)) return;

        var succeeded = await RunDotNetAsync(
            $"{AppLangResources.Get(AppLangResourceKind.SolutionNuGetRemove)} {packageId}",
            ["remove", projectPath, "package", packageId],
            GetDirectoryName(projectPath),
            cancellationToken);

        if (succeeded)
        {
            await ReloadCurrentSolutionAfterMutationAsync(cancellationToken);
        }
    }

    private async Task ReloadCurrentSolutionAfterMutationAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(SelectedSolutionPath)) return;
        var generation = Interlocked.Increment(ref _generation);
        await LoadSelectedSolutionAsync(SelectedSolutionPath, generation, cancellationToken);
    }

    private async Task<bool> RunDotNetAsync(
        string actionLabel,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        if (_disposed) return false;

        CancelActiveCommand();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _commandCts = linked;

        IsRunningCommand = true;
        IsCommandError = false;
        CommandStatusText = $"{actionLabel}…";

        try
        {
            ProcessResult result;
            var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? _rootPath : workingDirectory;

            if (!string.IsNullOrWhiteSpace(_remoteHostId) && _remoteRuntime is not null)
            {
                var client = _remoteRuntime.ClientOf(_remoteHostId);
                if (client is null || !client.SupportsProcessRun)
                {
                    IsCommandError = true;
                    CommandStatusText = "Remote host is unavailable or does not support process execution.";
                    return false;
                }

                var remoteResult = await client.RunProcessAsync(
                    new RemoteProcessRunMessage
                    {
                        Command = "dotnet",
                        Args = [.. arguments],
                        Cwd = cwd,
                        TimeoutMs = 180_000,
                    },
                    linked.Token);
                result = new ProcessResult(remoteResult.ExitCode, remoteResult.StandardOutput, remoteResult.StandardError, remoteResult.TimedOut);
            }
            else if (_activeTree is IRemoteFileTree)
            {
                IsCommandError = true;
                CommandStatusText = "Cannot run dotnet commands on an SSH-only project.";
                return false;
            }
            else if (_processRunner is not null)
            {
                result = await _processRunner.RunAsync(
                    "dotnet",
                    arguments,
                    workingDirectory: cwd,
                    timeout: TimeSpan.FromMinutes(3),
                    cancellationToken: linked.Token);
            }
            else
            {
                result = await RunLocalProcessFallbackAsync("dotnet", arguments, cwd, linked.Token);
            }

            if (result.Succeeded)
            {
                IsCommandError = false;
                CommandStatusText = $"{actionLabel} OK";
                return true;
            }

            IsCommandError = true;
            CommandStatusText = FormatProcessFailure(actionLabel, result);
            return false;
        }
        catch (OperationCanceledException)
        {
            CommandStatusText = null;
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            IsCommandError = true;
            CommandStatusText = ex.Message;
            return false;
        }
        finally
        {
            if (ReferenceEquals(_commandCts, linked))
            {
                IsRunningCommand = false;
            }
        }
    }

    private static async Task<ProcessResult> RunLocalProcessFallbackAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        var startInfo = ProcessCommand.Create(fileName, arguments);
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, stdout, stderr, TimedOut: false);
    }

    private static string FormatProcessFailure(string actionLabel, ProcessResult result)
    {
        if (result.TimedOut)
        {
            return $"{actionLabel} timed out";
        }

        var detail = FirstNonEmptyLine(result.StandardError) ?? FirstNonEmptyLine(result.StandardOutput);
        if (string.IsNullOrWhiteSpace(detail))
        {
            return $"{actionLabel} failed (exit {result.ExitCode})";
        }

        const int maxLength = 140;
        var trimmed = detail.Length > maxLength ? $"{detail[..maxLength]}…" : detail;
        return $"{actionLabel}: {trimmed}";
    }

    private static string? FirstNonEmptyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return null;
    }

    private static async Task<IReadOnlyList<FileEntry>> ListEntriesAsync(
        IFileTreeService tree,
        string directory,
        CancellationToken cancellationToken)
    {
        var asyncEntries = await tree.ListDirectoryAsync(directory, cancellationToken);
        if (asyncEntries is not null)
        {
            return asyncEntries;
        }

        return await Task.Run(() => tree.List(directory), cancellationToken);
    }

    private static async Task<string?> ReadTextAsync(
        IFileTreeService tree,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            if (tree is IRemoteFileTree remote)
            {
                var bytes = await remote.ReadAsync(path, MaxSolutionReadBytes, cancellationToken);
                return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            }

            if (!File.Exists(path)) return null;
            return await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshCommandException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyDictionary<string, string>?> LoadCentralPackagesAsync(
        IFileTreeService tree,
        string solutionPath,
        CancellationToken cancellationToken)
    {
        var solutionDir = GetDirectoryName(solutionPath);
        string? propsPath = null;

        if (tree is not IRemoteFileTree)
        {
            propsPath = MsBuildProjectParser.FindNearestDirectoryPackagesProps(solutionDir);
        }
        else if (!string.IsNullOrWhiteSpace(solutionDir))
        {
            propsPath = CombinePath(solutionDir, MsBuildProjectParser.DirectoryPackagesPropsFileName);
        }

        if (string.IsNullOrWhiteSpace(propsPath)) return null;

        var xml = await ReadTextAsync(tree, propsPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(xml)) return null;

        try
        {
            return MsBuildProjectParser.ParseDirectoryPackagesProps(xml);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, MsBuildProjectInfo>> ParseProjectsAsync(
        IFileTreeService tree,
        IReadOnlyList<SolutionProject> projects,
        IReadOnlyDictionary<string, string>? centralPackages,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, MsBuildProjectInfo>(StringComparer.OrdinalIgnoreCase);
        if (projects.Count == 0) return results;

        using var gate = new SemaphoreSlim(MaxProjectParseConcurrency, MaxProjectParseConcurrency);
        var tasks = projects.Select<SolutionProject, Task<(string Path, MsBuildProjectInfo? Info)>>(async project =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var xml = await ReadTextAsync(tree, project.FullPath, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(xml)) return (project.FullPath, null);
                try
                {
                    var parsed = MsBuildProjectParser.Parse(project.FullPath, xml, centralPackages);
                    return (project.FullPath, parsed);
                }
                catch (XmlException)
                {
                    return (project.FullPath, null);
                }
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var parsedList = await Task.WhenAll(tasks);
        foreach (var (path, info) in parsedList)
        {
            if (info is not null)
            {
                results[path] = info;
            }
        }

        return results;
    }

    private static SolutionNodeViewModel BuildSolutionTree(
        SolutionDocument document,
        IReadOnlyDictionary<string, MsBuildProjectInfo> projectInfos)
    {
        var solutionDetail = document.Projects.Count > 0
            ? document.Projects.Count.ToString(CultureInfo.CurrentCulture)
            : null;

        var root = new SolutionNodeViewModel(
            document.Name,
            document.Path,
            SolutionNodeKind.Solution,
            LucideIconKind.Boxes,
            detail: solutionDetail)
        {
            IsExpanded = true,
            IsLoaded = true,
        };

        var folderNodes = new Dictionary<string, SolutionNodeViewModel>(StringComparer.OrdinalIgnoreCase);
        var folderChildrenFolders = new Dictionary<string, List<SolutionNodeViewModel>>(StringComparer.OrdinalIgnoreCase);
        var folderChildrenProjects = new Dictionary<string, List<SolutionNodeViewModel>>(StringComparer.OrdinalIgnoreCase);
        var folderItems = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in document.Folders)
        {
            var folderNode = new SolutionNodeViewModel(
                folder.Name,
                fullPath: null,
                SolutionNodeKind.SolutionFolder,
                LucideIconKind.Folder)
            {
                IsLoaded = true,
            };
            folderNodes[folder.Id] = folderNode;
            folderChildrenFolders[folder.Id] = [];
            folderChildrenProjects[folder.Id] = [];
            folderItems[folder.Id] = folder.Items;
        }

        var rootFolders = new List<SolutionNodeViewModel>();
        var rootProjects = new List<SolutionNodeViewModel>();

        foreach (var folder in document.Folders)
        {
            var node = folderNodes[folder.Id];
            if (!string.IsNullOrWhiteSpace(folder.ParentId)
                && !string.Equals(folder.ParentId, folder.Id, StringComparison.OrdinalIgnoreCase)
                && folderChildrenFolders.TryGetValue(folder.ParentId, out var parentList))
            {
                parentList.Add(node);
            }
            else
            {
                rootFolders.Add(node);
            }
        }

        foreach (var project in document.Projects)
        {
            projectInfos.TryGetValue(project.FullPath, out var info);
            var projectNode = BuildProjectNode(project, info);
            if (!string.IsNullOrWhiteSpace(project.FolderId)
                && folderChildrenProjects.TryGetValue(project.FolderId, out var parentProjects))
            {
                parentProjects.Add(projectNode);
            }
            else
            {
                rootProjects.Add(projectNode);
            }
        }

        foreach (var folder in document.Folders)
        {
            var folderNode = folderNodes[folder.Id];
            foreach (var childFolder in folderChildrenFolders[folder.Id].OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
            {
                folderNode.Children.Add(childFolder);
            }

            foreach (var childProject in folderChildrenProjects[folder.Id].OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
            {
                folderNode.Children.Add(childProject);
            }

            foreach (var itemPath in folderItems[folder.Id].OrderBy(GetPathFileName, StringComparer.OrdinalIgnoreCase))
            {
                var itemName = GetPathFileName(itemPath);
                folderNode.Children.Add(new SolutionNodeViewModel(
                    itemName,
                    itemPath,
                    SolutionNodeKind.File,
                    FileIcons.For(itemName, isDirectory: false, isExpanded: false))
                {
                    IsLoaded = true,
                });
            }
        }

        foreach (var folderNode in rootFolders.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            root.Children.Add(folderNode);
        }

        foreach (var projectNode in rootProjects.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            root.Children.Add(projectNode);
        }

        return root;
    }

    private static SolutionNodeViewModel BuildProjectNode(SolutionProject project, MsBuildProjectInfo? info)
    {
        var isExecutable = info?.IsExecutable == true;
        var detail = FormatProjectDetail(info);
        var icon = isExecutable ? LucideIconKind.SquareTerminal : LucideIconKind.Box;

        var projectNode = new SolutionNodeViewModel(
            project.Name,
            project.FullPath,
            SolutionNodeKind.Project,
            icon,
            detail: detail,
            isExecutable: isExecutable,
            projectPath: project.FullPath)
        {
            IsLoaded = false,
        };

        var dependenciesNode = new SolutionNodeViewModel(
            "Dependencies",
            fullPath: null,
            SolutionNodeKind.Dependencies,
            LucideIconKind.Blocks,
            projectPath: project.FullPath)
        {
            IsLoaded = true,
        };

        if (info is not null && info.Packages.Count > 0)
        {
            var packagesGroup = new SolutionNodeViewModel(
                "Packages",
                fullPath: null,
                SolutionNodeKind.PackagesGroup,
                LucideIconKind.Package,
                detail: info.Packages.Count.ToString(CultureInfo.CurrentCulture),
                projectPath: project.FullPath)
            {
                IsLoaded = true,
            };

            foreach (var pkg in info.Packages.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            {
                var pkgDetail = string.IsNullOrWhiteSpace(pkg.Version)
                    ? null
                    : pkg.IsCentrallyManaged ? $"{pkg.Version} (CPM)" : pkg.Version;

                packagesGroup.Children.Add(new SolutionNodeViewModel(
                    pkg.Id,
                    fullPath: null,
                    SolutionNodeKind.Package,
                    LucideIconKind.Package,
                    detail: pkgDetail,
                    projectPath: project.FullPath,
                    packageId: pkg.Id)
                {
                    IsLoaded = true,
                });
            }

            dependenciesNode.Children.Add(packagesGroup);
        }

        if (info is not null && info.ProjectReferences.Count > 0)
        {
            var projectsGroup = new SolutionNodeViewModel(
                "Projects",
                fullPath: null,
                SolutionNodeKind.ProjectReferencesGroup,
                LucideIconKind.Cable,
                detail: info.ProjectReferences.Count.ToString(CultureInfo.CurrentCulture),
                projectPath: project.FullPath)
            {
                IsLoaded = true,
            };

            foreach (var refPath in info.ProjectReferences.OrderBy(GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase))
            {
                projectsGroup.Children.Add(new SolutionNodeViewModel(
                    GetFileNameWithoutExtension(refPath),
                    refPath,
                    SolutionNodeKind.ProjectReference,
                    LucideIconKind.Box,
                    projectPath: project.FullPath)
                {
                    IsLoaded = true,
                });
            }

            dependenciesNode.Children.Add(projectsGroup);
        }

        projectNode.Children.Add(dependenciesNode);
        return projectNode;
    }

    private static string? FormatProjectDetail(MsBuildProjectInfo? info)
    {
        if (info is null) return null;
        var parts = new List<string>(2);
        if (info.TargetFrameworks.Count > 0)
        {
            parts.Add(string.Join(", ", info.TargetFrameworks));
        }

        if (!string.IsNullOrWhiteSpace(info.OutputType))
        {
            parts.Add(info.OutputType);
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    private void ApplyGitBadgeToNode(SolutionNodeViewModel node)
    {
        if (node.Kind is not (SolutionNodeKind.File or SolutionNodeKind.Project or SolutionNodeKind.Solution)
            || string.IsNullOrWhiteSpace(node.FullPath))
        {
            node.GitBadge = null;
            return;
        }

        var badge = _gitBadgesByPath.TryGetValue(NormalizePathKey(node.FullPath), out var found)
            ? found
            : null;
        node.GitBadge = badge;
        if (badge is not null)
        {
            _decoratedNodes.Add(node);
        }
    }

    private void RefreshInstalledPackagesForTarget(string projectPath)
    {
        var rows = new List<NuGetInstalledPackageRowViewModel>();
        if (_projectsByPath.TryGetValue(projectPath, out var info))
        {
            foreach (var pkg in info.Packages.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            {
                rows.Add(new NuGetInstalledPackageRowViewModel(pkg.Id, pkg.Version, pkg.IsCentrallyManaged));
            }
        }
        _installedPackages.ReplaceAll(rows);

        HasInstalledPackages = _installedPackages.Count > 0;
        var lookup = BuildInstalledPackageVersionLookup();
        foreach (var row in _nugetSearchResults)
        {
            row.InstalledVersion = lookup.TryGetValue(row.Id, out var version) ? version : null;
        }
    }

    private Dictionary<string, string> BuildInstalledPackageVersionLookup()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var installed in InstalledPackages)
        {
            map[installed.Id] = installed.Version ?? "";
        }
        return map;
    }

    private string? ResolveDotNetTargetPath() =>
        TargetNode?.ProjectPath ?? SelectedSolutionPath;

    private string? ResolveEditProjectPath()
    {
        if (!string.IsNullOrWhiteSpace(TargetNode?.ProjectPath))
        {
            return TargetNode.ProjectPath;
        }

        if (TargetNode is { Kind: SolutionNodeKind.Solution, FullPath.Length: > 0 })
        {
            return TargetNode.FullPath;
        }

        return SelectedSolutionPath;
    }

    private string? ResolveNuGetTargetProjectPath()
    {
        if (!string.IsNullOrWhiteSpace(TargetNode?.ProjectPath))
        {
            return TargetNode.ProjectPath;
        }

        return _projectsByPath.Keys.FirstOrDefault();
    }

    private string? ResolveActiveNuGetProjectPath() =>
        !string.IsNullOrWhiteSpace(NuGetTargetProjectPath)
            ? NuGetTargetProjectPath
            : ResolveNuGetTargetProjectPath();

    private static (string? PackageId, string? Version) ExtractPackageSpec(object? parameter) =>
        parameter switch
        {
            NuGetSearchRowViewModel searchRow => (searchRow.Id, searchRow.Version),
            NuGetInstalledPackageRowViewModel installedRow => (installedRow.Id, installedRow.Version),
            NuGetPackageSearchItem searchItem => (searchItem.Id, searchItem.Version),
            SolutionNodeViewModel node => (node.PackageId, null),
            string id => (id, null),
            _ => (null, null),
        };

    private void NotifyCommandStates()
    {
        OpenContextCommand.NotifyCanExecuteChanged();
        EditProjectFileCommand.NotifyCanExecuteChanged();
        BuildCommand.NotifyCanExecuteChanged();
        RebuildCommand.NotifyCanExecuteChanged();
        CleanCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        PublishCommand.NotifyCanExecuteChanged();
        DebugProjectCommand.NotifyCanExecuteChanged();
        OpenNuGetManagerCommand.NotifyCanExecuteChanged();
        InstallNuGetPackageCommand.NotifyCanExecuteChanged();
        UpdateNuGetPackageCommand.NotifyCanExecuteChanged();
        RemoveNuGetPackageCommand.NotifyCanExecuteChanged();
    }

    private void CancelNuGetSearch()
    {
        if (_nugetSearchCts is null) return;
        _nugetSearchCts.Cancel();
        _nugetSearchCts.Dispose();
        _nugetSearchCts = null;
        IsSearchingNuGet = false;
    }

    private void CancelActiveCommand()
    {
        if (_commandCts is null) return;
        _commandCts.Cancel();
        _commandCts.Dispose();
        _commandCts = null;
    }

    private static string NormalizePathKey(string path) =>
        path.Trim().Replace('\\', '/').TrimEnd('/');

    private static string GetDirectoryName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.Trim().TrimEnd('/', '\\');
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        if (slash < 0) return string.Empty;
        if (slash == 0) return trimmed[..1];
        if (slash == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':') return trimmed[..3];
        return trimmed[..slash];
    }

    private static string GetPathFileName(string path)
    {
        var trimmed = path.Trim().TrimEnd('/', '\\');
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    private static string GetFileNameWithoutExtension(string path)
    {
        var name = GetPathFileName(path);
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    private static string CombinePath(string directory, string relative)
    {
        var separator = directory.Contains('\\') && !directory.Contains('/') ? '\\' : '/';
        var cleanDir = directory.TrimEnd('/', '\\');
        var cleanRel = relative.Replace('/', separator).Replace('\\', separator).TrimStart(separator);
        return $"{cleanDir}{separator}{cleanRel}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _generation);
        CancelNuGetSearch();
        CancelActiveCommand();
        _nugetClient.Dispose();
    }
}
