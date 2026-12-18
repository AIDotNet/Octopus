using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.AwAUI.RunConfigs;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.AwAUI.Explorer;

public enum AwExplorerTabKind
{
    Files,
    Git,
    Search,
    Tunnels,
    RunConfigs,
    Plugin,
}

/// <summary>Plugin-contributed panel tab displayed in the right explorer tab bar (#393).</summary>
public sealed record AwPluginPanelTabDescriptor(
    string Id,
    string Title,
    string? IconName = null,
    string? PluginId = null,
    double CollapsedWidth = 30.0,
    double ExpandedGain = 68.0);

/// <summary>Drag payload produced when dragging a file/folder from the explorer into an agent session (#407).</summary>
public sealed record AwFileDragPayload(string FullPath, string RelativePath, bool IsDirectory);

/// <summary>Tree node model rendered by <see cref="AwFileTreeView"/>.</summary>
public sealed partial class AwFileTreeNode : ObservableObject
{
    public AwFileTreeNode(
        string fullPath,
        string name,
        string relativePath,
        bool isDirectory,
        int depth = 0,
        string? gitStatusLetter = null)
    {
        FullPath = fullPath;
        Name = name;
        RelativePath = relativePath;
        IsDirectory = isDirectory;
        Depth = depth;
        GitStatusLetter = gitStatusLetter;
    }

    public string FullPath { get; }

    public string Name { get; }

    public string RelativePath { get; }

    public bool IsDirectory { get; }

    public int Depth { get; }

    public ObservableCollection<AwFileTreeNode> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial string? GitStatusLetter { get; set; }
}

/// <summary>One repository group displayed simultaneously in <see cref="AwGitRepositoriesView"/> (#362).</summary>
public sealed partial class AwGitRepositoryGroup : ObservableObject
{
    public AwGitRepositoryGroup(string repoId, string displayName, string rootPath, string branch = "main")
    {
        RepoId = repoId;
        DisplayName = displayName;
        RootPath = rootPath;
        Branch = branch;
    }

    public string RepoId { get; }

    public string DisplayName { get; }

    public string RootPath { get; }

    [ObservableProperty]
    public partial string Branch { get; set; }

    [ObservableProperty]
    public partial int Ahead { get; set; }

    [ObservableProperty]
    public partial int Behind { get; set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial string CommitMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? LastStatusMessage { get; set; }

    public ObservableCollection<GitChange> StagedChanges { get; } = [];

    public ObservableCollection<GitChange> UnstagedChanges { get; } = [];

    public ObservableCollection<GitCommit> RecentCommits { get; } = [];

    public int TotalChangeCount => StagedChanges.Count + UnstagedChanges.Count;

    public bool StageChange(string relativePath)
    {
        var idx = FindIndex(UnstagedChanges, relativePath);
        if (idx < 0)
        {
            return false;
        }

        var item = UnstagedChanges[idx];
        UnstagedChanges.RemoveAt(idx);
        StagedChanges.Add(item with { IsStaged = true });
        OnPropertyChanged(nameof(TotalChangeCount));
        return true;
    }

    public bool UnstageChange(string relativePath)
    {
        var idx = FindIndex(StagedChanges, relativePath);
        if (idx < 0)
        {
            return false;
        }

        var item = StagedChanges[idx];
        StagedChanges.RemoveAt(idx);
        UnstagedChanges.Add(item with { IsStaged = false });
        OnPropertyChanged(nameof(TotalChangeCount));
        return true;
    }

    public bool DiscardChange(string relativePath)
    {
        var idx = FindIndex(UnstagedChanges, relativePath);
        if (idx < 0)
        {
            return false;
        }

        UnstagedChanges.RemoveAt(idx);
        OnPropertyChanged(nameof(TotalChangeCount));
        return true;
    }

    public void StageAll()
    {
        while (UnstagedChanges.Count > 0)
        {
            var item = UnstagedChanges[0];
            UnstagedChanges.RemoveAt(0);
            StagedChanges.Add(item with { IsStaged = true });
        }

        OnPropertyChanged(nameof(TotalChangeCount));
    }

    public void UnstageAll()
    {
        while (StagedChanges.Count > 0)
        {
            var item = StagedChanges[0];
            StagedChanges.RemoveAt(0);
            UnstagedChanges.Add(item with { IsStaged = false });
        }

        OnPropertyChanged(nameof(TotalChangeCount));
    }

    public GitCommit? CommitStaged(string author = "Developer")
    {
        var message = CommitMessage.Trim();
        if (message.Length == 0 || StagedChanges.Count == 0)
        {
            return null;
        }

        var hash = Guid.NewGuid().ToString("N");
        var commit = new GitCommit(hash, hash[..7], message, author, DateTimeOffset.UtcNow);
        RecentCommits.Insert(0, commit);
        StagedChanges.Clear();
        CommitMessage = string.Empty;
        Ahead++;
        LastStatusMessage = $"Committed {commit.ShortHash}";
        OnPropertyChanged(nameof(TotalChangeCount));
        return commit;
    }

    private static int FindIndex(ObservableCollection<GitChange> list, string relativePath)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Path, relativePath, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed record AwSearchResultMatch(
    string FilePath,
    string RelativePath,
    int LineNumber,
    int Column,
    string LineText,
    int MatchStart,
    int MatchLength);

public sealed record AwSearchResultGroup(
    string FilePath,
    string RelativePath,
    IReadOnlyList<AwSearchResultMatch> Matches);

public sealed partial class AwTunnelRow : ObservableObject
{
    public AwTunnelRow(TunnelSpec spec, bool isRunning = false, string? statusText = null)
    {
        Spec = spec;
        IsRunning = isRunning;
        StatusText = statusText ?? (isRunning ? "Connected" : "Stopped");
    }

    public TunnelSpec Spec { get; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    public string MappingLabel => $"{Spec.BindAddress}:{Spec.ListenPort} -> {Spec.TargetHost}:{Spec.TargetPort}";

    public string? LocalPreviewUrl => Spec.Kind == TunnelKind.Local && Spec.ListenPort > 0
        ? $"http://127.0.0.1:{Spec.ListenPort}"
        : null;
}

/// <summary>
/// Unified state backing <see cref="AwExplorerPanelView"/>: file tree, multi-Git repositories (#362),
/// global text search, SSH tunnels, run configs, and right-side plugin tab ordering/overflow (#393).
/// </summary>
public sealed partial class AwExplorerPanelState : ObservableObject
{
    private const double OuterChromeWidth = 16.0;
    private const double OverflowButtonReserve = 32.0;

    public AwExplorerPanelState(string? projectPath = null)
    {
        ProjectPath = projectPath ?? string.Empty;
        RunConfigs = new AwRunConfigsState(projectPath);
    }

    [ObservableProperty]
    public partial string ProjectPath { get; set; }

    [ObservableProperty]
    public partial string? WorkspaceBranchBanner { get; set; }

    [ObservableProperty]
    public partial bool IsRemoteWorkspace { get; set; }

    [ObservableProperty]
    public partial string? RemoteHostLabel { get; set; }

    [ObservableProperty]
    public partial AwExplorerTabKind ActiveTab { get; set; } = AwExplorerTabKind.Files;

    [ObservableProperty]
    public partial string? ActivePluginPanelId { get; set; }

    [ObservableProperty]
    public partial string FileFilterText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedFilePath { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchIncludeGlob { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool SearchCaseSensitive { get; set; }

    [ObservableProperty]
    public partial bool SearchWholeWord { get; set; }

    [ObservableProperty]
    public partial bool SearchUseRegex { get; set; }

    [ObservableProperty]
    public partial bool ShowTunnelsTab { get; set; }

    [ObservableProperty]
    public partial double AvailableTabBarWidth { get; set; } = 360.0;

    public ObservableCollection<AwFileTreeNode> RootFiles { get; } = [];

    public ObservableCollection<AwGitRepositoryGroup> GitRepositories { get; } = [];

    public ObservableCollection<AwSearchResultGroup> SearchResults { get; } = [];

    public ObservableCollection<AwTunnelRow> Tunnels { get; } = [];

    public ObservableCollection<AwPluginPanelTabDescriptor> PluginPanels { get; } = [];

    public List<string> SavedPluginOrder { get; private set; } = [];

    public AwRunConfigsState RunConfigs { get; }

    public bool HasGitRepositories => GitRepositories.Count > 0;

    public bool HasMultipleGitRepositories => GitRepositories.Count > 1;

    public void CollapseAllFolders()
    {
        CollapseRecursive(RootFiles);
        OnPropertyChanged(nameof(RootFiles));

        static void CollapseRecursive(IEnumerable<AwFileTreeNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsDirectory)
                {
                    node.IsExpanded = false;
                    if (node.Children.Count > 0)
                    {
                        CollapseRecursive(node.Children);
                    }
                }
            }
        }
    }

    public void SelectBuiltInTab(AwExplorerTabKind tab)
    {
        ActiveTab = tab;
        if (tab != AwExplorerTabKind.Plugin)
        {
            ActivePluginPanelId = null;
        }
    }

    public void SelectPluginPanel(string panelId)
    {
        ActivePluginPanelId = panelId;
        ActiveTab = AwExplorerTabKind.Plugin;
    }

    public void SetSavedPluginOrder(IEnumerable<string> order)
    {
        SavedPluginOrder = order.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
        OnPropertyChanged(nameof(SavedPluginOrder));
    }

    /// <summary>Returns plugin tabs sorted according to <see cref="SavedPluginOrder"/> (#393).</summary>
    public IReadOnlyList<AwPluginPanelTabDescriptor> GetOrderedPluginPanels() =>
        AwPluginPanelOverflowPolicy.Sort(PluginPanels, static p => p.Id, SavedPluginOrder);

    /// <summary>Moves a visible plugin tab to <paramref name="targetIndex"/> and updates <see cref="SavedPluginOrder"/> (#393).</summary>
    public IReadOnlyList<string> MovePluginPanel(string panelId, int targetIndex)
    {
        var orderedIds = GetOrderedPluginPanels().Select(static p => p.Id).ToList();
        SavedPluginOrder = AwPluginPanelOverflowPolicy.MoveVisiblePanel(orderedIds, SavedPluginOrder, panelId, targetIndex);
        OnPropertyChanged(nameof(SavedPluginOrder));
        return SavedPluginOrder;
    }

    /// <summary>Splits ordered plugin tabs into inline-visible tabs and overflow-menu tabs based on width budget (#393).</summary>
    public (IReadOnlyList<AwPluginPanelTabDescriptor> Inline, IReadOnlyList<AwPluginPanelTabDescriptor> Overflow) SplitPluginPanels()
    {
        var ordered = GetOrderedPluginPanels();
        if (ordered.Count == 0)
        {
            return ([], []);
        }

        var builtInCount = 3 + (HasGitRepositories ? 1 : 0) + (ShowTunnelsTab ? 1 : 0);
        var builtInCollapsedSum = builtInCount * 30.0;
        const double builtInMaxGain = 56.0;
        var collapsed = ordered.Select(static p => p.CollapsedWidth).ToArray();
        var gains = ordered.Select(static p => p.ExpandedGain).ToArray();

        var inlineCount = AwPluginPanelOverflowPolicy.ComputeInlinePluginCount(
            AvailableTabBarWidth,
            OuterChromeWidth,
            builtInCollapsedSum,
            builtInMaxGain,
            collapsed,
            gains,
            OverflowButtonReserve);

        if (inlineCount >= ordered.Count)
        {
            return (ordered, []);
        }

        return (ordered.Take(inlineCount).ToList(), ordered.Skip(inlineCount).ToList());
    }
}
