using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AwAUI.AgentGui;
using Octopus.App.AwAUI.Appearance;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Dialogs;
using Octopus.App.AwAUI.Explorer;
using Octopus.App.AwAUI.Files;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Preview;
using Octopus.App.AwAUI.Shell;
using Octopus.App.AwAUI.Sidebar;
using Octopus.App.AwAUI.Terminals;
using Octopus.App.AwAUI.Workspace;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Updates;

namespace Octopus.App.AwAUI.Runtime;

/// <summary>
/// Live desktop workbench runtime coordinator for <c>Octopus.App.AwAUI</c>.
/// Connects <see cref="OctopusAwShell"/> to the real DI services (<see cref="IProjectService"/>,
/// <see cref="ISettingsStore"/>, <see cref="IAgentCatalog"/>, <see cref="AgentCustomizationService"/>,
/// <see cref="ITerminalLaunchPlanner"/>, <see cref="ITerminalConnectionFactory"/>, <see cref="IGitService"/>,
/// <see cref="IFileTreeService"/>, <see cref="IFileAccessService"/>, <see cref="IFileSearchService"/>,
/// <see cref="IBotStore"/>, and <see cref="IUpdateService"/>).
/// </summary>
public sealed class AwWorkbenchRuntime : IDisposable
{
    private const int InitialFileTreeDepth = 3;
    private const int MaxFileTreeEntriesPerDirectory = 200;
    private const int MaxSearchMatches = 120;

    private readonly IProjectService _projects;
    private readonly ISettingsStore _settings;
    private readonly IAgentCatalog _agentCatalog;
    private readonly AgentCustomizationService _customizations;
    private readonly ITerminalLaunchPlanner _terminalPlanner;
    private readonly ITerminalConnectionFactory _terminalConnections;
    private readonly IGitService _git;
    private readonly IFileTreeService _fileTree;
    private readonly IFileAccessService _fileAccess;
    private readonly IFileSearchService _fileSearch;
    private readonly IAppPaths _paths;
    private readonly AwThemeService _themeService;
    private readonly AwPlatformServices _platformServices;
    private readonly IBotStore? _botStore;
    private readonly IUpdateService? _updateService;
    private readonly IAgentScanner? _agentScanner;
    private readonly Dictionary<string, AwProjectDockController> _projectDocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string OriginalText, string ModifiedText, bool CanEdit)> _pendingDiffPayloads = new(StringComparer.Ordinal);
    private readonly List<AwTerminalTabState> _terminalStates = [];
    private bool _initialized;
    private bool _syncingSidebar;
    private bool _disposed;

    public AwWorkbenchRuntime(
        IProjectService projects,
        ISettingsStore settings,
        IAgentCatalog agentCatalog,
        AgentCustomizationService customizations,
        ITerminalLaunchPlanner terminalPlanner,
        ITerminalConnectionFactory terminalConnections,
        IGitService git,
        IFileTreeService fileTree,
        IFileAccessService fileAccess,
        IFileSearchService fileSearch,
        IAppPaths paths,
        AwThemeService themeService,
        AwPlatformServices platformServices,
        AwSidebarState? sidebarState = null,
        LayoutCustomizerState? layoutState = null,
        QuickJumpPaletteState? quickJumpState = null,
        AwDialogCoordinator? dialogs = null,
        AwExplorerPanelState? explorerState = null,
        AwWarmAgentDocking? warmDocking = null,
        IBotStore? botStore = null,
        IUpdateService? updateService = null,
        IAgentScanner? agentScanner = null)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _agentCatalog = agentCatalog ?? throw new ArgumentNullException(nameof(agentCatalog));
        _customizations = customizations ?? throw new ArgumentNullException(nameof(customizations));
        _terminalPlanner = terminalPlanner ?? throw new ArgumentNullException(nameof(terminalPlanner));
        _terminalConnections = terminalConnections ?? throw new ArgumentNullException(nameof(terminalConnections));
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _fileTree = fileTree ?? throw new ArgumentNullException(nameof(fileTree));
        _fileAccess = fileAccess ?? throw new ArgumentNullException(nameof(fileAccess));
        _fileSearch = fileSearch ?? throw new ArgumentNullException(nameof(fileSearch));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _platformServices = platformServices ?? throw new ArgumentNullException(nameof(platformServices));
        _botStore = botStore;
        _updateService = updateService;
        _agentScanner = agentScanner;

        SidebarState = sidebarState ?? new AwSidebarState();
        LayoutState = layoutState ?? new LayoutCustomizerState(_settings);
        QuickJumpState = quickJumpState ?? new QuickJumpPaletteState();
        Dialogs = dialogs ?? new AwDialogCoordinator();
        ExplorerState = explorerState ?? new AwExplorerPanelState();
        WarmDocking = warmDocking ?? new AwWarmAgentDocking();
        TabRegistry = new AwTabContentRegistry(CreateTabContent);
        CloseConfirmation = new AwCloseConfirmation(TabRegistry, Dialogs);
        BotDock = new AwBotDockController("default-bot", "Octopus Bot", Path.Combine(_paths.DataDirectory, "bots"), TabRegistry, CloseConfirmation, warmDocking: WarmDocking);
    }

    public IProjectService ProjectService => _projects;

    public ISettingsStore Settings => _settings;

    public IAgentCatalog AgentCatalog => _agentCatalog;

    public AgentCustomizationService CustomizationService => _customizations;

    public AwThemeService ThemeService => _themeService;

    public AwPlatformServices PlatformServices => _platformServices;

    public AwSidebarState SidebarState { get; }

    public LayoutCustomizerState LayoutState { get; }

    public QuickJumpPaletteState QuickJumpState { get; }

    public AwDialogCoordinator Dialogs { get; }

    public AwExplorerPanelState ExplorerState { get; }

    public AwWarmAgentDocking WarmDocking { get; }

    public IAwTabContentRegistry TabRegistry { get; }

    public AwCloseConfirmation CloseConfirmation { get; }

    public AwBotDockController BotDock { get; }

    public AwProjectDockController? ActiveProjectDock { get; private set; }

    public Project? CurrentProject => _projects.Current;

    public IReadOnlyList<BotDefinition> Bots => _botStore?.Current.Bots ?? [];

    public bool IsInitialized => _initialized;

    public bool IsSettingsOpen { get; private set; }

    public string SettingsSection { get; private set; } = "general";

    public bool IsLauncherOpen { get; private set; }

    public bool IsAgentLaunchPanelOpen { get; private set; }

    public string LauncherAgentId { get; private set; } = "claude";

    public bool IsOnboardingOpen { get; private set; }

    public bool IsAccountMenuOpen { get; private set; }

    public bool IsQrPairingOpen { get; private set; }

    public bool IsUpdateCardOpen { get; private set; }

    public bool IsUpdateNotesOpen { get; private set; }

    public string UpdateVersion { get; private set; } = string.Empty;

    public string UpdateCardState { get; private set; } = "available";

    public string UpdateReleaseNotes { get; private set; } = string.Empty;

    /// <summary>Raised whenever shell-visible runtime state changes (active project, overlays, explorer, theme, language).</summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Loads persisted projects, bots, settings, and language, subscribes to runtime events,
    /// and synchronizes the sidebar, active workspace dock, Explorer, and Quick Jump palette.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        if (!string.IsNullOrWhiteSpace(_settings.Current.Appearance.Language))
        {
            AppLangResources.TrySetLanguage(_settings.Current.Appearance.Language);
        }

        _themeService.ApplyCurrent();

        await _projects.LoadAsync().ConfigureAwait(false);
        _botStore?.Load();

        SubscribeEvents();
        SyncFromProjectService();
        SyncUpdateSnapshot();

        if (_projects.Current is { } current)
        {
            await RefreshExplorerAsync(current.Path, cancellationToken).ConfigureAwait(false);
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    /// <summary>Adds a local project to <see cref="IProjectService"/>, persists it, and activates its dock &amp; explorer.</summary>
    public async Task<Project> AddProjectAsync(
        string path,
        string? name = null,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var project = _projects.AddProject(path, name, sshHost: null, activate: activate);
        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);

        if (activate)
        {
            await RefreshExplorerAsync(project.Path, cancellationToken).ConfigureAwait(false);
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
        return project;
    }

    /// <summary>Switches the active project and refreshes the Explorer tree and Git repository status.</summary>
    public async Task SelectProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        _projects.SetCurrent(projectId);
        SyncFromProjectService();

        if (_projects.Current is { } current)
        {
            await RefreshExplorerAsync(current.Path, cancellationToken).ConfigureAwait(false);
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    /// <summary>Removes a project from <see cref="IProjectService"/> and releases its dock controller.</summary>
    public async Task RemoveProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        if (_projectDocks.Remove(projectId, out var dock))
        {
            if (ReferenceEquals(ActiveProjectDock, dock))
            {
                ActiveProjectDock = null;
            }

            dock.Dispose();
        }

        _projects.RemoveProject(projectId);
        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);

        if (_projects.Current is { } current)
        {
            await RefreshExplorerAsync(current.Path, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ClearExplorer();
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    /// <summary>
    /// Creates a real Git branch worktree for <paramref name="projectId"/> using <see cref="IGitService"/>,
    /// persists the <see cref="ProjectWorkspace"/>, and refreshes the sidebar tree.
    /// </summary>
    public async Task<ProjectWorkspace?> CreateWorktreeAsync(
        string projectId,
        string branchName,
        string? baseBranch = null,
        bool useExistingBranch = false,
        string? worktreesRoot = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);

        var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (project is null || string.IsNullOrWhiteSpace(project.Path))
        {
            return null;
        }

        var repoRoot = await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            return null;
        }

        var baseRoot = string.IsNullOrWhiteSpace(worktreesRoot)
            ? Path.Combine(_paths.DataDirectory, "workspaces")
            : worktreesRoot;
        var targetPath = WorkspacePaths.BuildWorkspacePath(
            project.Name,
            project.Path,
            branchName,
            rootDirectory: baseRoot);
        var parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var result = await _git.AddWorktreeAsync(
            repoRoot,
            targetPath,
            branchName,
            baseRef: string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch,
            createBranch: !useExistingBranch,
            isRemote: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return null;
        }

        var headHash = await _git.GetHeadHashAsync(targetPath, cancellationToken).ConfigureAwait(false);
        var workspace = _projects.AddWorkspace(project, new ProjectWorkspace
        {
            Name = branchName,
            Branch = branchName,
            BaseRef = baseBranch,
            Path = targetPath,
            InitialHead = headHash,
        });

        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);
        NotifyStateChanged();
        return workspace;
    }

    /// <summary>Opens a new real MiniPty-backed terminal tab in the active project dock.</summary>
    public DockPane? OpenTerminalTab(string? workingDirectory = null, string? workspaceId = null, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var effectiveCwd = ResolveWorkingDirectory(project, workspaceId, workingDirectory);
        var item = new ProjectItem
        {
            Id = "term-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Terminal,
            Title = string.IsNullOrWhiteSpace(title) ? AppLangResources.Get(AppLangResourceKind.Terminals) : title,
            WorkingDirectory = effectiveCwd,
            WorkspaceId = workspaceId,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens a new AgentGui tab wired to <see cref="IAgentCatalog"/> and <see cref="AgentCustomizationService"/>.</summary>
    public DockPane? OpenAgentTab(
        string agentId = "claude",
        string? workingDirectory = null,
        string? workspaceId = null,
        string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var resolvedId = string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId;
        var def = _agentCatalog.Find(resolvedId);
        var effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (def?.Name ?? resolvedId);
        var effectiveCwd = ResolveWorkingDirectory(project, workspaceId, workingDirectory);

        var item = new ProjectItem
        {
            Id = "agent-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Agent,
            Title = effectiveTitle,
            AgentId = def?.Id ?? resolvedId,
            Surface = AgentSurface.Gui,
            WorkingDirectory = effectiveCwd,
            WorkspaceId = workspaceId,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens a real local file tab (CodeEditor, Markdown, Image, SVG, or Media) reading content from disk.</summary>
    public DockPane? OpenFileTab(string filePath, int? line = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var fullPath = Path.GetFullPath(filePath);
        var existing = project.Items.FirstOrDefault(i =>
            i.Kind == ProjectItemKind.File
            && !string.Equals(i.ViewId, "diff", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(i.FilePath)
            && string.Equals(Path.GetFullPath(i.FilePath), fullPath, StringComparison.OrdinalIgnoreCase));

        DockPane? pane;
        if (existing is not null)
        {
            pane = OpenProjectItem(project, existing);
        }
        else
        {
            var item = new ProjectItem
            {
                Id = "file-" + Guid.NewGuid().ToString("N")[..8],
                Kind = ProjectItemKind.File,
                Title = Path.GetFileName(fullPath),
                FilePath = fullPath,
                WorkingDirectory = project.Path,
            };
            pane = OpenProjectItem(project, item);
        }

        if (line is { } targetLine && pane?.Content is AwFileTabView fileView)
        {
            fileView.State.RequestGoToLine(targetLine);
        }

        return pane;
    }

    /// <summary>Opens a real Git diff tab backed by <see cref="IGitService.GetFileDiffPairAsync"/>.</summary>
    public async Task<DockPane?> OpenGitDiffTabAsync(
        string repositoryRoot,
        GitChange change,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(change);

        var pair = await _git.GetFileDiffPairAsync(
            repositoryRoot,
            change.Path,
            change.IsStaged,
            change.OriginalPath,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string original;
        string modified;
        var canEdit = !change.IsStaged;
        if (pair is not null)
        {
            original = pair.OriginalText;
            modified = pair.ModifiedText;
            canEdit = pair.CanEditModified;
        }
        else
        {
            var baseObj = await _git.ReadObjectTextAsync(repositoryRoot, "HEAD", change.OriginalPath ?? change.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
            original = baseObj.Status == GitObjectReadStatus.Found ? baseObj.Text ?? string.Empty : string.Empty;
            modified = File.Exists(change.FullPath)
                ? SafeReadText(change.FullPath)
                : string.Empty;
        }

        return OpenDiffTab(change.FullPath, original, modified, canEdit);
    }

    /// <summary>Opens an interactive <see cref="AwDiffTabView"/> for explicit original/modified texts.</summary>
    public DockPane? OpenDiffTab(string filePath, string originalText, string modifiedText, bool canEditModified = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var fullPath = Path.GetFullPath(filePath);
        var id = "diff-" + Guid.NewGuid().ToString("N")[..8];
        _pendingDiffPayloads[id] = (originalText ?? string.Empty, modifiedText ?? string.Empty, canEditModified);

        var item = new ProjectItem
        {
            Id = id,
            Kind = ProjectItemKind.File,
            Title = $"{Path.GetFileName(fullPath)} (Diff)",
            FilePath = fullPath,
            ViewId = "diff",
            WorkingDirectory = project.Path,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens an <see cref="AwWebPreviewTabView"/> with <c>AutoFreezeOnOverlay = true</c>.</summary>
    public DockPane? OpenWebPreviewTab(string? url = null, string? localFilePath = null, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : !string.IsNullOrWhiteSpace(localFilePath)
                ? Path.GetFileName(localFilePath)
                : (!string.IsNullOrWhiteSpace(url) ? url : AppLangResources.Get(AppLangResourceKind.WebPreviewEmptyTitle));

        var item = new ProjectItem
        {
            Id = "preview-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.WebPreview,
            Title = effectiveTitle,
            PreviewUrl = url,
            PreviewFilePath = localFilePath,
            WorkingDirectory = project.Path,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>
    /// Refreshes <see cref="ExplorerState"/> from the real local file system (<see cref="IFileTreeService"/>)
    /// and discovers all Git repositories (<see cref="IGitService"/>) under <paramref name="rootPath"/>.
    /// </summary>
    public async Task RefreshExplorerAsync(string? rootPath = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var effectiveRoot = string.IsNullOrWhiteSpace(rootPath) ? _projects.Current?.Path : rootPath;
        if (string.IsNullOrWhiteSpace(effectiveRoot) || !Directory.Exists(effectiveRoot))
        {
            ClearExplorer();
            return;
        }

        var fullRoot = Path.GetFullPath(effectiveRoot);
        ExplorerState.ProjectPath = fullRoot;

        // 1. Discover Git repositories (root repo + immediate nested child repos for multi-repo support #362).
        var repoRoots = await DiscoverGitRepositoryRootsAsync(fullRoot, cancellationToken).ConfigureAwait(false);
        var statusByFullPath = new Dictionary<string, string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var groups = new List<AwGitRepositoryGroup>(repoRoots.Count);

        foreach (var repoRoot in repoRoots)
        {
            var status = await _git.GetStatusAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            var commits = await _git.GetLogAsync(repoRoot, count: 10, cancellationToken).ConfigureAwait(false);
            var repoName = Path.GetFileName(repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var group = new AwGitRepositoryGroup(
                repoId: repoRoot,
                displayName: string.IsNullOrWhiteSpace(repoName) ? repoRoot : repoName,
                rootPath: repoRoot,
                branch: status?.Branch ?? "HEAD")
            {
                Ahead = status?.Ahead ?? 0,
                Behind = status?.Behind ?? 0,
            };

            if (status is not null)
            {
                foreach (var change in status.Changes)
                {
                    if (change.IsStaged)
                    {
                        group.StagedChanges.Add(change);
                    }
                    else
                    {
                        group.UnstagedChanges.Add(change);
                    }

                    statusByFullPath[Path.GetFullPath(change.FullPath)] = GitChangeLetter(change.Kind);
                }
            }

            foreach (var commit in commits)
            {
                group.RecentCommits.Add(commit);
            }

            groups.Add(group);
        }

        ExplorerState.GitRepositories.Clear();
        foreach (var group in groups)
        {
            ExplorerState.GitRepositories.Add(group);
        }

        ExplorerState.WorkspaceBranchBanner = groups.FirstOrDefault()?.Branch;

        // 2. Scan real local file tree via IFileTreeService.
        var nodes = BuildFileTreeNodes(fullRoot, fullRoot, depth: 0, statusByFullPath);
        ExplorerState.RootFiles.Clear();
        foreach (var node in nodes)
        {
            ExplorerState.RootFiles.Add(node);
        }

        NotifyStateChanged();
    }

    /// <summary>Executes real full-text project search via <see cref="IFileSearchService"/> into <see cref="ExplorerState"/>.</summary>
    public async Task SearchInProjectAsync(string query, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ExplorerState.SearchQuery = query ?? string.Empty;
        ExplorerState.SearchResults.Clear();

        var root = ExplorerState.ProjectPath;
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            NotifyStateChanged();
            return;
        }

        var options = new ContentSearchOptions(
            CaseSensitive: ExplorerState.SearchCaseSensitive,
            WholeWord: ExplorerState.SearchWholeWord,
            UseRegex: ExplorerState.SearchUseRegex,
            IncludeGlob: string.IsNullOrWhiteSpace(ExplorerState.SearchIncludeGlob) ? null : ExplorerState.SearchIncludeGlob);

        var byFile = new Dictionary<string, List<AwSearchResultMatch>>(StringComparer.OrdinalIgnoreCase);
        var count = 0;

        await foreach (var match in _fileSearch.SearchContentAsync(root, query, options, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var rel = Path.GetRelativePath(root, match.FilePath).Replace('\\', '/');
            var matchLen = match.MatchLength > 0 ? match.MatchLength : query.Length;
            if (!byFile.TryGetValue(match.FilePath, out var list))
            {
                list = [];
                byFile[match.FilePath] = list;
            }

            list.Add(new AwSearchResultMatch(match.FilePath, rel, match.Line, match.Column, match.LineText, match.Column, matchLen));
            if (++count >= MaxSearchMatches)
            {
                break;
            }
        }

        foreach (var (filePath, matches) in byFile)
        {
            var rel = Path.GetRelativePath(root, filePath).Replace('\\', '/');
            ExplorerState.SearchResults.Add(new AwSearchResultGroup(filePath, rel, matches));
        }

        NotifyStateChanged();
    }

    /// <summary>Persists language to <see cref="ISettingsStore"/> and updates <see cref="AppLangResources"/> immediately.</summary>
    public void SetLanguage(string language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        AppLangResources.SetLanguage(language);
        var resolved = AppLangResources.CurrentLanguage;
        if (!string.Equals(_settings.Current.Appearance.Language, resolved, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.Language = resolved);
        }

        NotifyStateChanged();
    }

    /// <summary>Persists theme mode (<c>system</c> / <c>light</c> / <c>dark</c>) via <see cref="AwThemeService"/> &amp; <see cref="ISettingsStore"/>.</summary>
    public void SetTheme(string theme)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _themeService.SetTheme(theme);
        SyncTerminalTheme();
        NotifyStateChanged();
    }

    /// <summary>Persists accent preset via <see cref="AwThemeService"/> &amp; <see cref="ISettingsStore"/>.</summary>
    public void SetAccent(ArcAccentPreset preset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _themeService.SetAccent(preset);
        NotifyStateChanged();
    }

    /// <summary>Persists UI density (<c>compact</c> / <c>comfortable</c>) via <see cref="AwThemeService"/> &amp; <see cref="ISettingsStore"/>.</summary>
    public void SetDensity(string density)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _themeService.SetDensity(density);
        NotifyStateChanged();
    }

    public void OpenSettings(string section = "general")
    {
        SettingsSection = string.IsNullOrWhiteSpace(section) ? "general" : section;
        IsSettingsOpen = true;
        CloseTransientPopovers();
        NotifyStateChanged();
    }

    public void CloseSettings()
    {
        if (!IsSettingsOpen)
        {
            return;
        }

        IsSettingsOpen = false;
        NotifyStateChanged();
    }

    public void OpenLauncher()
    {
        IsLauncherOpen = true;
        IsAccountMenuOpen = false;
        NotifyStateChanged();
    }

    public void CloseLauncher()
    {
        if (!IsLauncherOpen && !IsAgentLaunchPanelOpen)
        {
            return;
        }

        IsLauncherOpen = false;
        IsAgentLaunchPanelOpen = false;
        NotifyStateChanged();
    }

    public void OpenAgentLaunchPanel(string agentId)
    {
        LauncherAgentId = string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId;
        IsLauncherOpen = false;
        IsAgentLaunchPanelOpen = true;
        NotifyStateChanged();
    }

    public void OpenAccountMenu()
    {
        IsAccountMenuOpen = !IsAccountMenuOpen;
        IsLauncherOpen = false;
        NotifyStateChanged();
    }

    public void CloseAccountMenu()
    {
        if (!IsAccountMenuOpen)
        {
            return;
        }

        IsAccountMenuOpen = false;
        NotifyStateChanged();
    }

    public void OpenQrPairing()
    {
        IsAccountMenuOpen = false;
        IsQrPairingOpen = true;
        NotifyStateChanged();
    }

    public void CloseQrPairing()
    {
        if (!IsQrPairingOpen)
        {
            return;
        }

        IsQrPairingOpen = false;
        NotifyStateChanged();
    }

    public void OpenOnboarding()
    {
        IsOnboardingOpen = true;
        CloseTransientPopovers();
        NotifyStateChanged();
    }

    public void CloseOnboarding()
    {
        if (!IsOnboardingOpen)
        {
            return;
        }

        IsOnboardingOpen = false;
        NotifyStateChanged();
    }

    public void ShowUpdateCard(string version, string state = "available", string? releaseNotes = null)
    {
        UpdateVersion = version;
        UpdateCardState = state;
        if (releaseNotes is not null)
        {
            UpdateReleaseNotes = releaseNotes;
        }

        IsUpdateCardOpen = true;
        NotifyStateChanged();
    }

    public void DismissUpdateCard()
    {
        if (!IsUpdateCardOpen)
        {
            return;
        }

        IsUpdateCardOpen = false;
        NotifyStateChanged();
    }

    public void OpenUpdateNotes()
    {
        IsUpdateNotesOpen = true;
        NotifyStateChanged();
    }

    public void CloseUpdateNotes()
    {
        if (!IsUpdateNotesOpen)
        {
            return;
        }

        IsUpdateNotesOpen = false;
        NotifyStateChanged();
    }

    /// <summary>Prompts for a new project via <see cref="AwDialogCoordinator"/> and adds it to <see cref="IProjectService"/>.</summary>
    public async Task<Project?> PromptAndAddProjectAsync(string? initialPath = null, CancellationToken cancellationToken = default)
    {
        var result = await Dialogs.ShowNewProjectAsync(initialPath, cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.Path))
        {
            return null;
        }

        return await AddProjectAsync(result.Path, result.Name, activate: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Prompts for a new branch worktree via <see cref="AwDialogCoordinator"/> and creates it.</summary>
    public async Task<ProjectWorkspace?> PromptAndCreateWorktreeAsync(CancellationToken cancellationToken = default)
    {
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        IReadOnlyList<string>? baseBranches = null;
        if (await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false) is { } repoRoot)
        {
            var branches = await _git.GetBranchesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            if (branches.Count > 0)
            {
                baseBranches = branches.Where(static b => !b.IsRemote).Select(static b => b.Name).ToList();
            }
        }

        var result = await Dialogs.ShowCreateWorkspaceAsync(project.Path, baseBranches, cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.BranchName))
        {
            return null;
        }

        return await CreateWorktreeAsync(
            project.Id,
            result.BranchName,
            result.BaseBranch,
            result.UseExistingBranch,
            result.CustomBaseDirectory,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rebuilds the Quick Jump palette items from real projects, sessions, files, bots, and workbench commands.</summary>
    public void RefreshQuickJumpSources()
    {
        var items = new List<QuickJumpItem>();

        foreach (var project in SidebarState.Projects)
        {
            items.Add(new QuickJumpItem(
                "project:" + project.Id,
                project.Name,
                project.Path,
                "Project",
                QuickJumpItemKind.Project,
                Execute: () => _ = SelectProjectAsync(project.Id)));

            foreach (var session in SidebarState.GetAllSessions(project.Id))
            {
                items.Add(new QuickJumpItem(
                    "session:" + session.Id,
                    session.Title,
                    project.Name,
                    "Session",
                    QuickJumpItemKind.Session,
                    Badge: session.Activity == AwSessionActivity.Waiting ? "Waiting" : null,
                    IsAttention: session.Activity == AwSessionActivity.Waiting,
                    Execute: () => SidebarState.ActivateSession(session)));
            }
        }

        CollectQuickJumpFiles(ExplorerState.RootFiles, items);

        foreach (var bot in Bots)
        {
            items.Add(new QuickJumpItem(
                "bot:" + bot.Id,
                bot.Name,
                bot.AgentId,
                "Bot",
                QuickJumpItemKind.Bot,
                Execute: () => SidebarState.EnterBotMode()));
        }

        items.Add(new QuickJumpItem(
            "cmd:toggle-sidebar",
            AppLangResources.Get(AppLangResourceKind.ToggleSidebar),
            "View",
            "Command",
            QuickJumpItemKind.Command,
            Badge: "⌘B",
            Keywords: "sidebar collapse expand",
            Execute: () => SidebarState.ToggleSidebarCollapsed()));
        items.Add(new QuickJumpItem(
            "cmd:layout-customizer",
            "Customize Layout",
            "View",
            "Command",
            QuickJumpItemKind.Command,
            Keywords: "layout preset codex classic focus",
            Execute: () => LayoutState.Open()));
        items.Add(new QuickJumpItem(
            "cmd:new-project",
            AppLangResources.Get(AppLangResourceKind.NewProject),
            "Project",
            "Command",
            QuickJumpItemKind.Command,
            Keywords: "project folder add",
            Execute: () => _ = PromptAndAddProjectAsync()));
        items.Add(new QuickJumpItem(
            "cmd:settings",
            AppLangResources.Get(AppLangResourceKind.Settings),
            "App",
            "Command",
            QuickJumpItemKind.Command,
            Keywords: "settings appearance theme language agents",
            Execute: () => OpenSettings()));
        items.Add(new QuickJumpItem(
            "cmd:launcher",
            AppLangResources.Get(AppLangResourceKind.NewAgent),
            "Agent",
            "Command",
            QuickJumpItemKind.Command,
            Keywords: "launcher agent claude codex gemini",
            Execute: OpenLauncher));
        items.Add(new QuickJumpItem(
            "cmd:qr-pairing",
            AppLangResources.Get(AppLangResourceKind.SettingsRemotePairing),
            "Account",
            "Command",
            QuickJumpItemKind.Command,
            Keywords: "account qr pair mobile remote",
            Execute: OpenQrPairing));
        items.Add(new QuickJumpItem(
            "cmd:onboarding",
            AppLangResources.Get(AppLangResourceKind.OnboardingWelcomeBadge),
            "App",
            "Command",
            QuickJumpItemKind.Command,
            Keywords: "onboarding setup wizard welcome",
            Execute: OpenOnboarding));

        QuickJumpState.SetItems(items);
    }

    /// <summary>Flushes all persisted stores managed by this runtime.</summary>
    public async Task FlushAsync()
    {
        await _projects.FlushAsync().ConfigureAwait(false);
        _settings.Flush();
        _botStore?.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnsubscribeEvents();

        try
        {
            _projects.FlushAsync().GetAwaiter().GetResult();
            _settings.Flush();
            _botStore?.Flush();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var dock in _projectDocks.Values)
        {
            dock.Dispose();
        }

        _projectDocks.Clear();
        ActiveProjectDock = null;
        BotDock.Dispose();
        _terminalStates.Clear();
        _pendingDiffPayloads.Clear();
    }

    private DockPane OpenProjectItem(Project project, ProjectItem item)
    {
        var dock = GetOrCreateProjectDock(project);
        if (_projects.FindItem(item.Id) is null)
        {
            _projects.AddItem(project, item, activate: true);
        }
        else
        {
            _projects.ActivateItem(item.Id);
        }

        var pane = dock.OpenItem(item, activate: true);
        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
        return pane;
    }

    private AwProjectDockController GetOrCreateProjectDock(Project project)
    {
        if (_projectDocks.TryGetValue(project.Id, out var existing))
        {
            return existing;
        }

        var dock = new AwProjectDockController(
            project,
            TabRegistry,
            CloseConfirmation,
            newTerminalFactory: () => new ProjectItem
            {
                Id = "term-" + Guid.NewGuid().ToString("N")[..8],
                Kind = ProjectItemKind.Terminal,
                Title = AppLangResources.Get(AppLangResourceKind.Terminals),
                WorkingDirectory = project.Path,
            },
            warmDocking: WarmDocking);

        dock.ActivePaneChanged += (_, pane) =>
        {
            if (pane is not null)
            {
                SidebarState.ActiveSessionId = pane.Id;
            }

            NotifyStateChanged();
        };

        _projectDocks[project.Id] = dock;
        return dock;
    }

    private IAwTabContent CreateTabContent(Project project, ProjectItem item) => item.Kind switch
    {
        ProjectItemKind.Terminal => CreateTerminalTabContent(project, item),
        ProjectItemKind.Agent => CreateAgentTabContent(project, item),
        ProjectItemKind.File => CreateFileOrDiffTabContent(project, item),
        ProjectItemKind.WebPreview => CreateWebPreviewTabContent(project, item),
        _ => CreatePluginTabContent(project, item),
    };

    private IAwTabContent CreateTerminalTabContent(Project project, ProjectItem item)
    {
        var workingDir = ResolveWorkingDirectory(project, item.WorkspaceId, item.WorkingDirectory);
        var state = new AwTerminalTabState
        {
            TabId = item.Id,
            Title = item.DisplayTitle,
            IsDarkTheme = _themeService.IsDark,
            ConnectionFactory = _terminalConnections,
        };
        state.ApplySettings(_settings);

        if (!string.IsNullOrWhiteSpace(item.RunCommand))
        {
            state.LaunchSpec = _terminalPlanner.PlanCommand(
                item.RunCommand,
                workingDir,
                item.RunEnvironment,
                _settings.Current.Terminal.Shell);
        }
        else
        {
            var scriptRoot = Path.Combine(_paths.CacheDirectory, "shell-integration");
            state.LaunchSpec = _terminalPlanner.PlanShell(
                workingDir,
                _settings.Current.Terminal.Shell,
                _settings.Current.Terminal.EnableShellIntegration,
                scriptRoot);
        }

        if (_projects.FindWorkspace(project, item.WorkspaceId) is { } workspace)
        {
            state.HasWorkspaceContext = true;
            state.WorkspaceBranch = workspace.ShortBranchName;
            state.WorkspaceShortPath = WorkspacePaths.FormatHomePath(workspace.Path);
            if (workspace.Task is { } task)
            {
                state.TaskKey = task.Key;
                state.TaskTitle = task.Title;
                state.TaskUrl = task.Url ?? string.Empty;
            }
        }

        _terminalStates.Add(state);

        var view = new AwTerminalTabView
        {
            State = state,
            ReadClipboardTextAsync = () => _platformServices.Clipboard.GetTextAsync(),
            OnSplitRightRequested = () => ActiveProjectDock?.SplitRight(item.Id),
            OnOpenSandboxPort = url => OpenWebPreviewTab(url: url),
            OnOpenTaskUrl = url =>
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    _ = _platformServices.Launcher.LaunchUriAsync(uri);
                }
            },
        };

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Terminal,
            view,
            hasRunningChild: () => view.Terminal.HasRunningChildAsync(),
            onRelease: async () =>
            {
                _terminalStates.Remove(state);
                await view.Terminal.CloseAsync().ConfigureAwait(false);
            });
    }

    private IAwTabContent CreateAgentTabContent(Project project, ProjectItem item)
    {
        var workingDir = ResolveWorkingDirectory(project, item.WorkspaceId, item.WorkingDirectory);
        var requestedAgentId = string.IsNullOrWhiteSpace(item.AgentId) ? "claude" : item.AgentId;
        var definition = _agentCatalog.Find(requestedAgentId);

        var state = new AwAgentGuiTabState
        {
            AgentId = definition?.Id ?? requestedAgentId,
            AgentName = definition?.Name ?? item.DisplayTitle,
            AcpProtocolBadgeText = definition?.SupportsAcp == true ? "ACP" : "CLI",
            SourceLabel = definition?.OriginName ?? (definition?.IsCustom == true ? "Custom" : "Built-in"),
            WorkingDirectory = workingDir,
            LocalPathActionsEnabled = string.IsNullOrWhiteSpace(project.RemoteHost) && string.IsNullOrWhiteSpace(project.SshHost),
            StreamRevealEffect = _themeService.StreamRevealEffect,
            StreamRevealUnit = _themeService.StreamRevealUnit,
        };

        PopulateAgentCatalogEngines(state, definition);
        PopulateCustomAgents(state, workingDir);
        PopulateMentionSources(state, project);

        var view = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnCopyMessageText = text => _ = _platformServices.Clipboard.SetTextAsync(text),
            OnCopyFilePath = reference => _ = _platformServices.Clipboard.SetTextAsync(reference.Path),
            OnOpenFilePath = reference => OpenFileTab(reference.Path, reference.Line),
            OnOpenDiff = step =>
            {
                if (!string.IsNullOrWhiteSpace(step.DiffFilePath)
                    && step.DiffOriginal is not null
                    && step.DiffModified is not null)
                {
                    OpenDiffTab(step.DiffFilePath, step.DiffOriginal, step.DiffModified);
                }
            },
            OnNewSession = () => OpenAgentTab(state.AgentId, workingDir, item.WorkspaceId),
            OnContinueInTerminal = () => OpenTerminalTab(workingDir, item.WorkspaceId),
            OnConfigureCustomAgents = () => OpenSettings("skills-locations"),
            OnSend = payload =>
            {
                if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
                {
                    return;
                }

                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.User,
                    AuthorName = "You",
                    Text = payload.Text,
                    TimestampText = DateTimeOffset.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                });
                state.Composer.InputText = string.Empty;
            },
        };

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Agent,
            view,
            hasRunningChild: () => Task.FromResult(state.IsBusy));
    }

    private IAwTabContent CreateFileOrDiffTabContent(Project project, ProjectItem item)
    {
        var filePath = !string.IsNullOrWhiteSpace(item.FilePath)
            ? item.FilePath
            : Path.Combine(project.Path, item.Title);

        if (string.Equals(item.ViewId, "diff", StringComparison.Ordinal))
        {
            var payload = _pendingDiffPayloads.Remove(item.Id, out var pending)
                ? pending
                : (OriginalText: string.Empty, ModifiedText: File.Exists(filePath) ? SafeReadText(filePath) : string.Empty, CanEdit: false);
            var diffState = new AwDiffTabState(AwFileLocation.Of(filePath, project.Path), payload.OriginalText, payload.ModifiedText)
            {
                IsReadOnly = !payload.CanEdit,
            };
            if (payload.CanEdit)
            {
                diffState.SaveHandler = (content, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    _fileAccess.WriteText(filePath, content, WriteOptions.Default);
                    return Task.CompletedTask;
                };
            }

            var diffView = new AwDiffTabView
            {
                State = diffState,
                OnCopyPath = () => _ = _platformServices.Clipboard.SetTextAsync(filePath),
            };
            return new AwTabContentHandle(
                item.Id,
                ProjectItemKind.File,
                diffView,
                hasUnsavedChanges: () => Task.FromResult(diffState.HasUnsavedChanges));
        }

        var location = AwFileLocation.Of(filePath, project.Path);
        var fileState = new AwFileTabState(location)
        {
            SaveHandler = (content, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                _fileAccess.WriteText(filePath, content, WriteOptions.Default);
                return Task.CompletedTask;
            },
        };

        LoadLocalFileIntoState(filePath, fileState);

        var fileView = new AwFileTabView
        {
            State = fileState,
            OnCopyPath = () => _ = _platformServices.Clipboard.SetTextAsync(filePath),
            OnPreviewHtml = () => OpenWebPreviewTab(localFilePath: filePath),
            OnOpenExternal = () =>
            {
                if (Uri.TryCreate(Path.GetFullPath(filePath), UriKind.Absolute, out var uri))
                {
                    _ = _platformServices.Launcher.LaunchUriAsync(uri);
                }
            },
        };

        // Populate Git gutter markers asynchronously when inside a repository.
        if (fileState.Kind is AwFileKind.Code or AwFileKind.Markdown && File.Exists(filePath))
        {
            _ = PopulateFileGitGutterAsync(project.Path, filePath, fileState);
        }

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.File,
            fileView,
            hasUnsavedChanges: () => Task.FromResult(fileState.HasUnsavedChanges),
            onRelease: () =>
            {
                fileState.Dispose();
                return Task.CompletedTask;
            });
    }

    private IAwTabContent CreateWebPreviewTabContent(Project project, ProjectItem item)
    {
        var previewState = new AwWebPreviewTabState(
            initialUrl: item.PreviewUrl,
            localFilePath: item.PreviewFilePath,
            projectRoot: project.Path,
            clipboard: _platformServices.Clipboard,
            launcher: _platformServices.Launcher);
        previewState.Controller.AutoFreezeOnOverlay = true;

        var previewView = new AwWebPreviewTabView
        {
            State = previewState,
        };

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.WebPreview,
            previewView,
            onRelease: () =>
            {
                previewState.Dispose();
                return Task.CompletedTask;
            });
    }

    private static IAwTabContent CreatePluginTabContent(Project project, ProjectItem item)
    {
        var root = new Div
        {
            Style = "display:flex;flex-direction:column;width:100%;height:100%;padding:16px;gap:8px;background-color:var(--arc-background);",
            Children =
            [
                new Text(item.DisplayTitle) { Style = "font-size:15px;font-weight:600;color:var(--arc-foreground);" },
                new Text($"{project.Name} · {item.ViewId ?? item.Kind.ToString()}")
                {
                    Style = "font-size:12px;color:var(--arc-text-muted);",
                },
            ],
        };
        root.Attributes["data-tab-item"] = item.Id;
        root.Attributes["data-tab-kind"] = item.Kind.ToString();
        return new AwTabContentHandle(item.Id, item.Kind, root);
    }

    private void PopulateAgentCatalogEngines(AwAgentGuiTabState state, AgentDefinition? activeDefinition)
    {
        state.Composer.EnginePicker.Engines.Clear();
        state.Composer.EnginePicker.Models.Clear();
        state.Composer.ModeChoices.Clear();

        var activeDefaultModel = activeDefinition?.Capabilities.Model?.Options.FirstOrDefault()?.Id;
        foreach (var def in _agentCatalog.Definitions)
        {
            state.Composer.EnginePicker.Engines.Add(new AwEngineTabItem(
                Id: def.Id,
                Name: def.Name,
                AgentId: def.Id,
                IsRunning: _agentScanner?.Find(def.Id) is not null));

            if (def.Capabilities.Model?.Options is { Count: > 0 } models)
            {
                foreach (var opt in models)
                {
                    state.Composer.EnginePicker.Models.Add(new AwEngineModelItem(
                        Id: opt.Id,
                        EngineId: def.Id,
                        Label: opt.Label ?? opt.Id,
                        Description: opt.Note,
                        ModelIconKey: ModelIcons.KeyFor(opt.Id),
                        IsSelected: activeDefinition is not null
                            && string.Equals(def.Id, activeDefinition.Id, StringComparison.Ordinal)
                            && string.Equals(opt.Id, activeDefaultModel, StringComparison.Ordinal)));
                }
            }
        }

        state.Composer.EnginePicker.SelectedEngineId = state.AgentId;
        if (!string.IsNullOrWhiteSpace(activeDefaultModel))
        {
            state.Composer.SelectedModelId = activeDefaultModel;
            state.Composer.SelectedModelLabel = activeDefinition?.Capabilities.Model?.Options
                .FirstOrDefault(o => string.Equals(o.Id, activeDefaultModel, StringComparison.Ordinal))?.Label ?? activeDefaultModel;
            state.Composer.SelectedModelIconKey = ModelIcons.KeyFor(activeDefaultModel) ?? string.Empty;
            state.Composer.EnginePicker.SelectModel(activeDefaultModel);
        }

        state.Composer.ModeChoices.Add(new AwChoiceItem("default", "Agent", "Default agent mode", IsSelected: true));
        state.Composer.ModeChoices.Add(new AwChoiceItem("plan", "Plan", "Read-only planning mode"));
    }

    private void PopulateCustomAgents(AwAgentGuiTabState state, string workingDirectory)
    {
        state.Composer.CustomAgentChoices.Clear();
        var enabledLocations = _settings.Current.Agents.Customizations.AgentFileLocations
            .Where(static l => l.Enabled)
            .Select(static l => l.Path)
            .ToList();

        if (enabledLocations.Count == 0)
        {
            enabledLocations = [.. AgentCustomizationSettings.DefaultAgentFileLocations];
        }

        var discovered = _customizations.Discover(CustomizationKind.AgentFile, enabledLocations, workingDirectory);
        foreach (var item in discovered)
        {
            state.Composer.CustomAgentChoices.Add(new AwChoiceItem(
                Id: item.Name,
                Label: item.DisplayName,
                Description: item.Description,
                Meta: item.Scope.ToString(),
                IsCustomAgent: true));
        }
    }

    private void PopulateMentionSources(AwAgentGuiTabState state, Project project)
    {
        var picker = state.Composer.MentionPicker;
        picker.AllItems.Clear();

        foreach (var def in _agentCatalog.Definitions.Take(20))
        {
            picker.AllItems.Add(new AwMentionRow(
                Id: "agent:" + def.Id,
                Title: def.Name,
                InsertText: "@" + def.Id,
                Category: AwMentionCategory.Agents,
                Subtitle: def.SupportsAcp ? "ACP" : "CLI",
                AgentId: def.Id));
        }

        foreach (var item in project.Items)
        {
            picker.AllItems.Add(new AwMentionRow(
                Id: "session:" + item.Id,
                Title: item.DisplayTitle,
                InsertText: "@" + item.Id,
                Category: AwMentionCategory.Sessions,
                Subtitle: item.Kind.ToString(),
                AgentId: item.AgentId));
        }
    }

    private void LoadLocalFileIntoState(string filePath, AwFileTabState fileState)
    {
        if (!File.Exists(filePath))
        {
            fileState.Notice = $"File not found: {filePath}";
            return;
        }

        try
        {
            if (fileState.Kind == AwFileKind.Image)
            {
                fileState.ImageBytes = _fileAccess.ReadBytes(filePath);
                return;
            }

            if (fileState.Kind is AwFileKind.Video or AwFileKind.Audio)
            {
                return;
            }

            if (_fileAccess.IsBinary(filePath))
            {
                fileState.IsReadOnly = true;
                fileState.Notice = "Binary file cannot be displayed as text.";
                return;
            }

            var text = _fileAccess.ReadText(filePath);
            fileState.LoadCleanText(text.Text);
        }
        catch (Exception e) when (e is FileAccessException or IOException or UnauthorizedAccessException)
        {
            fileState.IsReadOnly = true;
            fileState.Notice = e.Message;
        }
    }

    private async Task PopulateFileGitGutterAsync(string projectPath, string filePath, AwFileTabState fileState)
    {
        try
        {
            var repoRoot = await _git.FindRepositoryRootAsync(projectPath).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                return;
            }

            var rel = Path.GetRelativePath(repoRoot, filePath).Replace('\\', '/');
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            {
                return;
            }

            var baseObj = await _git.ReadObjectTextAsync(repoRoot, "HEAD", rel).ConfigureAwait(false);
            var baseText = baseObj.Status == GitObjectReadStatus.Found ? baseObj.Text : null;
            var hunks = GitLineDiff.ComputeHunks(baseText, fileState.Text);
            var changes = new List<CodeEditorGitLineChange>(hunks.Count);
            foreach (var hunk in hunks)
            {
                var kind = hunk.Kind switch
                {
                    GitLineHunkKind.Added => CodeEditorGitChangeKind.Added,
                    GitLineHunkKind.Deleted => CodeEditorGitChangeKind.Deleted,
                    _ => CodeEditorGitChangeKind.Modified,
                };
                changes.Add(new CodeEditorGitLineChange(Math.Max(1, hunk.StartLine), Math.Max(1, hunk.EndLine), kind));
            }

            fileState.GitLineChanges = changes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Git gutter markers are best-effort; file editing must keep working if git fails.
        }
    }

    private async Task<List<string>> DiscoverGitRepositoryRootsAsync(string rootPath, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        if (await _git.FindRepositoryRootAsync(rootPath, cancellationToken).ConfigureAwait(false) is { } primary)
        {
            var normalized = Path.GetFullPath(primary);
            if (seen.Add(normalized))
            {
                results.Add(normalized);
            }
        }

        // Also scan immediate child folders for nested repositories (multi-repo workspace #362).
        foreach (var entry in _fileTree.List(rootPath))
        {
            if (!entry.IsDirectory)
            {
                continue;
            }

            var gitMarker = Path.Combine(entry.FullPath, ".git");
            if (!Directory.Exists(gitMarker) && !File.Exists(gitMarker))
            {
                continue;
            }

            if (await _git.FindRepositoryRootAsync(entry.FullPath, cancellationToken).ConfigureAwait(false) is { } nested)
            {
                var normalized = Path.GetFullPath(nested);
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }
        }

        return results;
    }

    private List<AwFileTreeNode> BuildFileTreeNodes(
        string rootPath,
        string directory,
        int depth,
        Dictionary<string, string> statusByFullPath)
    {
        var entries = _fileTree.List(directory);
        var list = new List<AwFileTreeNode>(Math.Min(entries.Count, MaxFileTreeEntriesPerDirectory));
        var count = 0;

        foreach (var entry in entries)
        {
            if (++count > MaxFileTreeEntriesPerDirectory)
            {
                break;
            }

            var full = Path.GetFullPath(entry.FullPath);
            var rel = Path.GetRelativePath(rootPath, full).Replace('\\', '/');
            statusByFullPath.TryGetValue(full, out var statusLetter);
            var node = new AwFileTreeNode(full, entry.Name, rel, entry.IsDirectory, depth, statusLetter);

            if (entry.IsDirectory && depth + 1 < InitialFileTreeDepth)
            {
                var children = BuildFileTreeNodes(rootPath, full, depth + 1, statusByFullPath);
                foreach (var child in children)
                {
                    node.Children.Add(child);
                }
            }

            list.Add(node);
        }

        return list;
    }

    private void ClearExplorer()
    {
        ExplorerState.ProjectPath = string.Empty;
        ExplorerState.WorkspaceBranchBanner = null;
        ExplorerState.RootFiles.Clear();
        ExplorerState.GitRepositories.Clear();
        ExplorerState.SearchResults.Clear();
    }

    private void SyncFromProjectService()
    {
        if (_disposed)
        {
            return;
        }

        _syncingSidebar = true;
        try
        {
            var defaultPixel = PixelIcons.All.Count > 0 ? PixelIcons.All[0].Id : null;
            var localProjectCount = _projects.Projects.Count(static p => string.IsNullOrWhiteSpace(p.RemoteHost));

            SidebarState.SetDevices(
                [
                    new AwDeviceEntry(
                        Id: "local",
                        Name: Environment.MachineName,
                        Subtitle: AppLangResources.Get(AppLangResourceKind.WelcomeTitle),
                        Kind: AwDeviceKind.Local,
                        Status: AwDeviceConnectionStatus.Online,
                        BackgroundHex: "#3B82F6",
                        PixelIconId: defaultPixel,
                        ProjectCount: localProjectCount),
                ],
                activeDeviceId: "local");

            var chips = new List<AwProjectChipItem>(_projects.Projects.Count);
            foreach (var project in _projects.Projects)
            {
                var deviceId = string.IsNullOrWhiteSpace(project.RemoteHost) ? "local" : project.RemoteHost;
                chips.Add(new AwProjectChipItem(
                    Id: project.Id,
                    Name: project.Name,
                    Path: project.Path,
                    DeviceId: deviceId,
                    BackgroundHex: string.IsNullOrWhiteSpace(project.Color) ? "#4F46E5" : project.Color,
                    PixelIconId: project.Icon ?? defaultPixel,
                    GroupId: project.GroupId,
                    IsHidden: project.IsHidden));

                var workspaces = new List<AwWorkspaceGroupItem>();
                if (project.Workspaces.Count > 0)
                {
                    workspaces.Add(new AwWorkspaceGroupItem("default:" + project.Id, "Default", IsDefault: true));
                    foreach (var ws in project.Workspaces)
                    {
                        workspaces.Add(new AwWorkspaceGroupItem(
                            Id: ws.Id,
                            DisplayName: ws.DisplayName,
                            IsDefault: false,
                            IsPinned: ws.IsPinned,
                            TaskKey: ws.Task?.Key,
                            DeviceName: ws.Device?.HostName,
                            IsDeviceCloud: ws.Device?.IsCloud ?? false,
                            IsExpanded: !ws.IsCollapsed));
                    }
                }

                SidebarState.SetProjectWorkspaces(project.Id, workspaces);

                var sessions = new List<AwSessionRowItem>(project.Items.Count);
                foreach (var item in project.Items)
                {
                    var ws = _projects.FindWorkspace(project, item.WorkspaceId);
                    sessions.Add(new AwSessionRowItem(
                        Id: item.Id,
                        ProjectId: project.Id,
                        Title: item.DisplayTitle,
                        Kind: item.Kind,
                        AgentId: item.AgentId,
                        WorkspaceId: item.WorkspaceId,
                        IsPinned: project.PinnedItemIds.Contains(item.Id),
                        BranchLabel: ws?.ShortBranchName));
                }

                SidebarState.SetProjectSessions(project.Id, sessions);
            }

            var groups = _projects.Groups
                .Select(g => new AwProjectGroupItem(
                    g.Id,
                    g.Name,
                    string.IsNullOrWhiteSpace(g.Color) ? "#6366F1" : g.Color,
                    IsExpanded: string.Equals(_projects.ExpandedGroupId, g.Id, StringComparison.Ordinal),
                    IsMergedWorkspaces: g.MergeWorkspaces))
                .ToList();

            SidebarState.SetProjects(chips, groups);
            SidebarState.BotCount = Bots.Count;

            if (_projects.Current is { } current)
            {
                SidebarState.ActiveProjectId = current.Id;
                SidebarState.ActiveSessionId = current.ActiveItemId;
                ActiveProjectDock = GetOrCreateProjectDock(current);
            }
            else
            {
                ActiveProjectDock = null;
            }
        }
        finally
        {
            _syncingSidebar = false;
        }
    }

    private void SubscribeEvents()
    {
        _projects.Changed += OnProjectsChanged;
        _settings.Changed += OnSettingsChanged;
        AppLangResources.LanguageChanged += OnGlobalLanguageChanged;
        SidebarState.ProjectSelected += OnSidebarProjectSelected;
        SidebarState.SessionActivated += OnSidebarSessionActivated;
        SidebarState.SessionClosed += OnSidebarSessionClosed;
        SidebarState.NewProjectRequested += OnSidebarNewProjectRequested;
        SidebarState.NewWorkspaceRequested += OnSidebarNewWorkspaceRequested;
        SidebarState.NewSessionRequested += OnSidebarNewSessionRequested;
        SidebarState.SettingsRequested += OnSidebarSettingsRequested;

        _updateService?.Changed += OnUpdateServiceChanged;
    }

    private void UnsubscribeEvents()
    {
        _projects.Changed -= OnProjectsChanged;
        _settings.Changed -= OnSettingsChanged;
        AppLangResources.LanguageChanged -= OnGlobalLanguageChanged;
        SidebarState.ProjectSelected -= OnSidebarProjectSelected;
        SidebarState.SessionActivated -= OnSidebarSessionActivated;
        SidebarState.SessionClosed -= OnSidebarSessionClosed;
        SidebarState.NewProjectRequested -= OnSidebarNewProjectRequested;
        SidebarState.NewWorkspaceRequested -= OnSidebarNewWorkspaceRequested;
        SidebarState.NewSessionRequested -= OnSidebarNewSessionRequested;
        SidebarState.SettingsRequested -= OnSidebarSettingsRequested;

        _updateService?.Changed -= OnUpdateServiceChanged;
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var savedLang = _settings.Current.Appearance.Language;
        if (!string.IsNullOrWhiteSpace(savedLang)
            && !string.Equals(savedLang, AppLangResources.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
        {
            AppLangResources.TrySetLanguage(savedLang);
        }

        SyncTerminalTheme();
        NotifyStateChanged();
    }

    private void OnGlobalLanguageChanged(object? sender, string language)
    {
        if (_disposed)
        {
            return;
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSidebarProjectSelected(object? sender, AwProjectChipItem chip)
    {
        if (_syncingSidebar || _disposed)
        {
            return;
        }

        _ = SelectProjectAsync(chip.Id);
    }

    private void OnSidebarSessionActivated(object? sender, AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        if (_projects.FindProjectOf(session.Id) is { } project
            && _projects.FindItem(session.Id) is { } item)
        {
            OpenProjectItem(project, item);
        }
    }

    private void OnSidebarSessionClosed(object? sender, AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        if (ActiveProjectDock is not null)
        {
            _ = ActiveProjectDock.CloseTabAsync(session.Id, force: true);
        }

        _projects.RemoveItem(session.Id);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarNewProjectRequested(object? sender, EventArgs e) => _ = PromptAndAddProjectAsync();

    private void OnSidebarNewWorkspaceRequested(object? sender, EventArgs e) => _ = PromptAndCreateWorktreeAsync();

    private void OnSidebarNewSessionRequested(object? sender, string? workspaceId) =>
        OpenAgentTab(workspaceId: workspaceId);

    private void OnSidebarSettingsRequested(object? sender, EventArgs e) => OpenSettings();

    private void OnUpdateServiceChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncUpdateSnapshot();
        NotifyStateChanged();
    }

    private void SyncUpdateSnapshot()
    {
        if (_updateService is null)
        {
            return;
        }

        var snapshot = _updateService.Current;
        if (snapshot.Offer is { } offer)
        {
            UpdateVersion = offer.Version.ToString();
            UpdateReleaseNotes = offer.Notes ?? string.Empty;
        }

        UpdateCardState = snapshot.Status switch
        {
            UpdateStatus.Downloading => "downloading",
            UpdateStatus.Ready => "ready",
            UpdateStatus.Failed => "failed",
            _ => "available",
        };

        if (snapshot.Status is UpdateStatus.Available or UpdateStatus.Downloading or UpdateStatus.Ready)
        {
            IsUpdateCardOpen = true;
        }
    }

    private void SyncTerminalTheme()
    {
        var dark = _themeService.IsDark;
        foreach (var state in _terminalStates)
        {
            state.IsDarkTheme = dark;
            state.ApplySettings(_settings);
        }
    }

    private void CloseTransientPopovers()
    {
        IsLauncherOpen = false;
        IsAgentLaunchPanelOpen = false;
        IsAccountMenuOpen = false;
    }

    private string ResolveWorkingDirectory(Project project, string? workspaceId, string? explicitWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitWorkingDirectory))
        {
            return explicitWorkingDirectory;
        }

        if (_projects.FindWorkspace(project, workspaceId) is { } workspace && !string.IsNullOrWhiteSpace(workspace.Path))
        {
            return workspace.Path;
        }

        return project.Path;
    }

    private string SafeReadText(string filePath)
    {
        try
        {
            return _fileAccess.ReadText(filePath).Text;
        }
        catch (Exception e) when (e is FileAccessException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private void CollectQuickJumpFiles(IReadOnlyList<AwFileTreeNode> nodes, List<QuickJumpItem> output, int limit = 60)
    {
        foreach (var node in nodes)
        {
            if (output.Count >= limit)
            {
                return;
            }

            if (!node.IsDirectory)
            {
                var capturedPath = node.FullPath;
                output.Add(new QuickJumpItem(
                    "file:" + capturedPath,
                    node.Name,
                    node.RelativePath,
                    "File",
                    QuickJumpItemKind.File,
                    Execute: () => OpenFileTab(capturedPath)));
            }
            else if (node.Children.Count > 0)
            {
                CollectQuickJumpFiles(node.Children, output, limit);
            }
        }
    }

    private static string GitChangeLetter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => "A",
        GitChangeKind.Untracked => "U",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        GitChangeKind.Conflicted => "!",
        _ => "M",
    };

    private void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
