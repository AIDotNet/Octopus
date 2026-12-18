using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.RunConfigs;
using Octopus.Git;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// Right-side switchable Explorer panel with 1:1 Avalonia parity: borderless top tab bar
/// (Files, Git with live change count badge, Sessions, Collab, Schedules, conditional Tunnels,
/// and width-budgeted plugin tabs + overflow menu), worktree/remote-only workspace banner,
/// integrated Name/Content search inside Files, multi-Git repository view (#362), and smooth
/// tab-switch transitions.
/// </summary>
public sealed class AwExplorerPanelView : Component
{
    private AwExplorerPanelState? _subscribedState;
    private readonly List<AwGitRepositoryGroup> _subscribedRepos = [];

    public AwExplorerPanelState State { get; set; } = new();

    public Func<string, Node?>? RenderPluginPanel { get; set; }

    public Action<AwFileTreeNode>? OnOpenFile { get; set; }

    public Action<AwFileTreeNode>? OnPreviewHtml { get; set; }

    public Action<AwFileTreeNode>? OnCopyFilePath { get; set; }

    public Action<AwFileTreeNode>? OnCopyRelativePath { get; set; }

    public Action<AwFileTreeNode>? OnRevealFile { get; set; }

    public Action<AwFileDragPayload>? OnDragFileToSession { get; set; }

    public Action? OnRefreshFiles { get; set; }

    public Action? OnUploadFiles { get; set; }

    public Action? OnLocateActiveFile { get; set; }

    public Action? OnRevealProject { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitDiff { get; set; }

    public Action<AwSearchResultMatch>? OnOpenSearchMatch { get; set; }

    public Action<string>? OnSearchSubmitted { get; set; }

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenTunnelPreview { get; set; }

    public Action? OnRefreshSessions { get; set; }

    public Action<AwSessionItemRow>? OnContinueSession { get; set; }

    public Action? OnOpenCollabFanOut { get; set; }

    public Action? OnRefreshCollab { get; set; }

    public Action? OnRefreshSchedules { get; set; }

    public Node? TopBarTrailing { get; set; }

    public Action? OnTopBarDragStart { get; set; }

    public Action? OnTopBarDoubleClick { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        SubscribeState(State);

        var activeTabKey = State.ActiveTab == AwExplorerTabKind.Plugin
            ? $"plugin:{State.ActivePluginPanelId}"
            : State.ActiveTab.ToString().ToLowerInvariant();

        var root = new Div
        {
            Class = "octopus-explorer-root",
            Attributes =
            {
                ["data-slot"] = "explorer-panel-view",
                ["data-active-tab"] = activeTabKey,
            },
            Children = { BuildTabBar() },
        };

        if (State.ShouldShowWorkspaceBanner)
        {
            root.Children.Add(BuildWorkspaceBanner());
        }

        root.Children.Add(new Div
        {
            Class = "octopus-explorer-stage",
            Attributes = { ["data-slot"] = "explorer-content-stage" },
            Children =
            {
                new Div
                {
                    Key = $"pane-{activeTabKey}",
                    Class = "octopus-explorer-stage-pane",
                    Children = { BuildActiveContent() },
                },
            },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwExplorerPanelView)other;
        State = o.State;
        RenderPluginPanel = o.RenderPluginPanel;
        OnOpenFile = o.OnOpenFile;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyFilePath = o.OnCopyFilePath;
        OnCopyRelativePath = o.OnCopyRelativePath;
        OnRevealFile = o.OnRevealFile;
        OnDragFileToSession = o.OnDragFileToSession;
        OnRefreshFiles = o.OnRefreshFiles;
        OnUploadFiles = o.OnUploadFiles;
        OnLocateActiveFile = o.OnLocateActiveFile;
        OnRevealProject = o.OnRevealProject;
        OnOpenGitDiff = o.OnOpenGitDiff;
        OnOpenSearchMatch = o.OnOpenSearchMatch;
        OnSearchSubmitted = o.OnSearchSubmitted;
        OnToggleTunnel = o.OnToggleTunnel;
        OnOpenTunnelPreview = o.OnOpenTunnelPreview;
        OnRefreshSessions = o.OnRefreshSessions;
        OnContinueSession = o.OnContinueSession;
        OnOpenCollabFanOut = o.OnOpenCollabFanOut;
        OnRefreshCollab = o.OnRefreshCollab;
        OnRefreshSchedules = o.OnRefreshSchedules;
        TopBarTrailing = o.TopBarTrailing;
        OnTopBarDragStart = o.OnTopBarDragStart;
        OnTopBarDoubleClick = o.OnTopBarDoubleClick;
        SubscribeState(State);
    }

    private Node BuildTabBar()
    {
        var tabs = new NodeList
        {
            BuildBuiltInTabButton(
                AwExplorerTabKind.Files,
                AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles),
                AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles),
                ArcIcons.FolderOpen,
                "explorer-tab-files"),
        };

        if (State.HasGitRepositories)
        {
            var gitCount = State.TotalGitChangeCount;
            tabs.Add(BuildBuiltInTabButton(
                AwExplorerTabKind.Git,
                AppLangResources.Get(AppLangResourceKind.ExplorerTabChanges),
                AppLangResources.Get(AppLangResourceKind.ExplorerTabGit),
                ArcIcons.GitBranch,
                "explorer-tab-git",
                badgeCount: gitCount > 0 ? gitCount : null));
        }

        tabs.Add(BuildBuiltInTabButton(
            AwExplorerTabKind.Sessions,
            AppLangResources.Get(AppLangResourceKind.ExplorerTabSessions),
            AppLangResources.Get(AppLangResourceKind.ExplorerTabSessions),
            AwExplorerIcons.History,
            "explorer-tab-sessions"));

        tabs.Add(BuildBuiltInTabButton(
            AwExplorerTabKind.Collab,
            AppLangResources.Get(AppLangResourceKind.ExplorerTabCollab),
            AppLangResources.Get(AppLangResourceKind.ExplorerTabCollabTip),
            ArcIcons.Activity,
            "explorer-tab-collab"));

        tabs.Add(BuildBuiltInTabButton(
            AwExplorerTabKind.Schedules,
            AppLangResources.Get(AppLangResourceKind.ExplorerTabSchedules),
            AppLangResources.Get(AppLangResourceKind.ExplorerTabSchedulesTip),
            AwExplorerIcons.CalendarClock,
            "explorer-tab-schedules"));

        if (State.ShowTunnelsTab || State.Tunnels.Count > 0)
        {
            tabs.Add(BuildBuiltInTabButton(
                AwExplorerTabKind.Tunnels,
                AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                ArcIcons.Server,
                "explorer-tab-tunnels"));
        }

        var (inlinePlugins, overflowPlugins) = State.SplitPluginPanels();
        foreach (var plugin in inlinePlugins)
        {
            var panelId = plugin.Id;
            var isActive = State.ActiveTab == AwExplorerTabKind.Plugin
                && string.Equals(State.ActivePluginPanelId, panelId, StringComparison.Ordinal);

            var buttonChildren = new NodeList
            {
                new Icon { Document = ResolvePluginIcon(plugin.IconName), Size = "13px" },
            };
            if (isActive)
            {
                buttonChildren.Add(new Text(plugin.Title));
            }

            tabs.Add(new Div
            {
                Key = $"plugin-tab-{panelId}",
                Class = isActive ? "octopus-explorer-tab-btn active" : "octopus-explorer-tab-btn",
                OnClick = _ => State.SelectPluginPanel(panelId),
                Attributes =
                {
                    ["data-slot"] = "explorer-plugin-tab",
                    ["data-plugin-panel-id"] = panelId,
                    ["title"] = plugin.Title,
                },
                Children = buttonChildren,
            });
        }

        var leftGroupChildren = new NodeList
        {
            new Div
            {
                Class = "octopus-explorer-tab-track",
                Children = tabs,
            },
        };

        if (overflowPlugins.Count > 0)
        {
            var overflowItems = new List<ArcMenuItem>();
            foreach (var plugin in overflowPlugins)
            {
                var panelId = plugin.Id;
                overflowItems.Add(new ArcMenuItem(
                    Id: $"select-{panelId}",
                    Label: plugin.Title,
                    Icon: ResolvePluginIcon(plugin.IconName),
                    OnClick: () => State.SelectPluginPanel(panelId)));
                overflowItems.Add(new ArcMenuItem(
                    Id: $"pin-first-{panelId}",
                    Label: AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                        ? $"置顶「{plugin.Title}」"
                        : $"Pin \"{plugin.Title}\" first",
                    Icon: ArcIcons.Pin,
                    OnClick: () => State.MovePluginPanel(panelId, 0)));
            }

            var overflowTip = AppLangResources.Get(AppLangResourceKind.ExplorerPluginOverflowTooltip);
            leftGroupChildren.Add(new Div
            {
                Attributes =
                {
                    ["data-slot"] = "plugin-overflow-button",
                    ["data-overflow-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
                    ["title"] = overflowTip,
                },
                Children =
                {
                    new DropdownMenu
                    {
                        Trigger = new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["aria-label"] = overflowTip,
                                ["title"] = overflowTip,
                            },
                            Children = new NodeList { new Icon { Document = ArcIcons.Ellipsis, Size = "14px" } },
                        },
                        Items = overflowItems,
                    },
                },
            });
        }

        var tabBarChildren = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; min-width: 0; overflow: hidden;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = leftGroupChildren,
            },
            new Div
            {
                Style = "flex: 1; height: 100%; min-width: 8px;",
                Attributes = { ["data-window-region"] = "caption" },
            },
        };

        if (TopBarTrailing is not null)
        {
            tabBarChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 3px; flex-shrink: 0;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = { TopBarTrailing },
            });
        }

        return new Div
        {
            Class = "octopus-explorer-tabbar",
            Attributes =
            {
                ["data-slot"] = "explorer-tab-bar",
                ["data-window-region"] = "caption",
                ["data-inline-plugin-count"] = inlinePlugins.Count.ToString(CultureInfo.InvariantCulture),
                ["data-overflow-plugin-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
            },
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    OnTopBarDragStart?.Invoke();
                }
            },
            OnDoubleTap = _ => OnTopBarDoubleClick?.Invoke(),
            Children = tabBarChildren,
        };
    }

    private Node BuildBuiltInTabButton(
        AwExplorerTabKind tab,
        string label,
        string tooltip,
        SvgDocument icon,
        string slot,
        int? badgeCount = null)
    {
        var isActive = State.ActiveTab == tab;
        var children = new NodeList { new Icon { Document = icon, Size = "13px" } };

        if (isActive)
        {
            children.Add(new Text(label));
        }

        if (badgeCount is > 0)
        {
            children.Add(new Span
            {
                Class = "octopus-explorer-tab-count",
                Attributes = { ["data-slot"] = $"{slot}-count" },
                Children = { new Text(badgeCount.Value.ToString(CultureInfo.InvariantCulture)) },
            });
        }

        return new Div
        {
            Key = slot,
            Class = isActive ? "octopus-explorer-tab-btn active" : "octopus-explorer-tab-btn",
            OnClick = _ => State.SelectBuiltInTab(tab),
            Attributes =
            {
                ["data-slot"] = slot,
                ["title"] = tooltip,
                ["aria-label"] = tooltip,
            },
            Children = children,
        };
    }

    private Node BuildWorkspaceBanner()
    {
        var bannerClass = State.IsCloudWorkspace
            ? "octopus-ws-banner cloud"
            : State.IsRemoteWorkspace
                ? "octopus-ws-banner peer"
                : "octopus-ws-banner";

        var bannerChildren = new NodeList();
        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.RemoteHostLabel))
        {
            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 5px;",
                Children =
                {
                    new Icon
                    {
                        Document = State.IsCloudWorkspace ? ArcIcons.Cloud : ArcIcons.Server,
                        Size = "12px",
                    },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs, 11px); font-weight: 700; color: var(--arc-accent-strong); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                        Children = { new Text(State.RemoteHostLabel!) },
                    },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(State.WorkspaceBranchBanner))
        {
            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 5px;",
                Children =
                {
                    new Icon { Document = ArcIcons.GitBranch, Size = "12px" },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs, 11px); font-weight: 600; color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                        Children = { new Text(State.WorkspaceBranchBanner!) },
                    },
                },
            });
        }

        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.ProjectPath))
        {
            bannerChildren.Add(new Span
            {
                Style = "font-family: var(--arc-font-mono); font-size: 10px; color: var(--arc-text-muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                Children = { new Text(State.ProjectPath) },
            });
        }

        return new Div
        {
            Class = bannerClass,
            Attributes =
            {
                ["data-slot"] = "explorer-workspace-banner",
                ["title"] = State.ProjectPath,
            },
            Children = bannerChildren,
        };
    }

    private Node BuildActiveContent()
    {
        return State.ActiveTab switch
        {
            AwExplorerTabKind.Files => new AwFileTreeView
            {
                RootNodes = State.RootFiles,
                ProjectName = State.ResolvedProjectName,
                ProjectPath = State.ProjectPath,
                IsGitRepository = State.HasGitRepositories,
                ShowGitStatus = State.ShowGitStatus,
                ShowHiddenFiles = State.ShowHiddenFiles,
                CanLocateActiveFile = !string.IsNullOrWhiteSpace(State.SelectedFilePath) || OnLocateActiveFile is not null,
                SearchMode = State.SearchMode,
                FilterText = State.FileFilterText,
                ContentQuery = State.SearchQuery,
                ContentIncludeGlob = State.SearchIncludeGlob,
                ContentExcludeGlob = State.SearchExcludeGlob,
                ContentReplaceText = State.SearchReplaceText,
                ContentCaseSensitive = State.SearchCaseSensitive,
                ContentWholeWord = State.SearchWholeWord,
                ContentUseRegex = State.SearchUseRegex,
                ShowContentFilters = State.ShowSearchFilters,
                ShowContentReplace = State.ShowSearchReplace,
                ContentResults = State.SearchResults,
                SelectedPath = State.SelectedFilePath,
                OnSearchModeChanged = mode => State.SearchMode = mode,
                OnToggleGitStatus = show => State.ShowGitStatus = show,
                OnToggleHiddenFiles = show => State.ShowHiddenFiles = show,
                OnUploadFiles = OnUploadFiles,
                OnLocateActiveFile = OnLocateActiveFile,
                OnRevealProject = OnRevealProject,
                OnFilterChanged = v => State.FileFilterText = v,
                OnContentQueryChanged = v => State.SearchQuery = v,
                OnContentIncludeGlobChanged = v => State.SearchIncludeGlob = v,
                OnContentExcludeGlobChanged = v => State.SearchExcludeGlob = v,
                OnContentReplaceTextChanged = v => State.SearchReplaceText = v,
                OnContentShowFiltersChanged = v => State.ShowSearchFilters = v,
                OnContentShowReplaceChanged = v => State.ShowSearchReplace = v,
                OnContentCaseSensitiveChanged = v => State.SearchCaseSensitive = v,
                OnContentWholeWordChanged = v => State.SearchWholeWord = v,
                OnContentUseRegexChanged = v => State.SearchUseRegex = v,
                OnContentSearchSubmitted = OnSearchSubmitted,
                OnContentMatchClicked = OnOpenSearchMatch,
                OnNodeSelected = n => State.SelectedFilePath = n.FullPath,
                OnOpenFile = OnOpenFile,
                OnPreviewHtml = OnPreviewHtml,
                OnCopyPath = OnCopyFilePath,
                OnCopyRelativePath = OnCopyRelativePath,
                OnRevealInFileManager = OnRevealFile,
                OnDragToSession = OnDragFileToSession,
                OnRefresh = OnRefreshFiles,
                OnCollapseAll = () =>
                {
                    State.CollapseAllFolders();
                    Invalidate();
                },
            },
            AwExplorerTabKind.Git => new AwGitRepositoriesView
            {
                Repositories = State.GitRepositories,
                OnOpenDiff = OnOpenGitDiff,
            },
            AwExplorerTabKind.Sessions => new AwSessionsPanelView
            {
                State = State.Sessions,
                OnRefresh = OnRefreshSessions,
                OnContinueSession = OnContinueSession,
            },
            AwExplorerTabKind.Collab => new AwCollabPanelView
            {
                State = State.Collab,
                OnOpenFanOut = OnOpenCollabFanOut,
                OnRefresh = OnRefreshCollab,
            },
            AwExplorerTabKind.Schedules => new AwSchedulesPanelView
            {
                State = State.Schedules,
                OnRefresh = OnRefreshSchedules,
            },
            AwExplorerTabKind.Search => new AwSearchPanelView
            {
                Query = State.SearchQuery,
                IncludeGlob = State.SearchIncludeGlob,
                ExcludeGlob = State.SearchExcludeGlob,
                ReplaceText = State.SearchReplaceText,
                ShowFilters = State.ShowSearchFilters,
                ShowReplace = State.ShowSearchReplace,
                CaseSensitive = State.SearchCaseSensitive,
                WholeWord = State.SearchWholeWord,
                UseRegex = State.SearchUseRegex,
                Results = State.SearchResults,
                OnQueryChanged = v => State.SearchQuery = v,
                OnIncludeGlobChanged = v => State.SearchIncludeGlob = v,
                OnExcludeGlobChanged = v => State.SearchExcludeGlob = v,
                OnReplaceTextChanged = v => State.SearchReplaceText = v,
                OnShowFiltersChanged = v => State.ShowSearchFilters = v,
                OnShowReplaceChanged = v => State.ShowSearchReplace = v,
                OnCaseSensitiveChanged = v => State.SearchCaseSensitive = v,
                OnWholeWordChanged = v => State.SearchWholeWord = v,
                OnUseRegexChanged = v => State.SearchUseRegex = v,
                OnSearchSubmitted = OnSearchSubmitted,
                OnMatchClicked = OnOpenSearchMatch,
            },
            AwExplorerTabKind.Tunnels => new AwTunnelsPanelView
            {
                Tunnels = State.Tunnels,
                OnToggleTunnel = OnToggleTunnel,
                OnOpenPreviewUrl = OnOpenTunnelPreview,
            },
            AwExplorerTabKind.RunConfigs => new AwRunConfigsView
            {
                State = State.RunConfigs,
            },
            AwExplorerTabKind.Plugin => BuildPluginPanelContent(),
            _ => new EmptyState { Icon = ArcIcons.Folder, Description = "Select a tab." },
        };
    }

    private Node BuildPluginPanelContent()
    {
        if (!string.IsNullOrWhiteSpace(State.ActivePluginPanelId)
            && RenderPluginPanel?.Invoke(State.ActivePluginPanelId!) is { } panelNode)
        {
            return new Div
            {
                Attributes =
                {
                    ["data-slot"] = "explorer-plugin-panel-slot",
                    ["data-plugin-panel-id"] = State.ActivePluginPanelId!,
                },
                Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
                Children = { panelNode },
            };
        }

        return new EmptyState
        {
            Icon = AwExplorerIcons.Blocks,
            Title = "Plugin Panel",
            Description = State.ActivePluginPanelId ?? "No plugin panel selected.",
        };
    }

    private static SvgDocument ResolvePluginIcon(string? iconName) => iconName?.Trim().ToLowerInvariant() switch
    {
        "activity" => ArcIcons.Activity,
        "bar-chart" or "chartbar" => ArcIcons.ChartBar,
        "line-chart" or "chartline" => ArcIcons.ChartLine,
        "blocks" => AwExplorerIcons.Blocks,
        "bug" => ArcIcons.Bug,
        "cpu" => ArcIcons.Cpu,
        "database" => ArcIcons.Database,
        "globe" => ArcIcons.Globe,
        "layers" => ArcIcons.Layers,
        "sparkles" => ArcIcons.Sparkles,
        "terminal" => ArcIcons.Terminal,
        "wrench" => ArcIcons.Wrench,
        _ => AwExplorerIcons.Blocks,
    };

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    private void HandleGitRepositoriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncGitRepositorySubscriptions();
        Invalidate();
    }

    private void SyncGitRepositorySubscriptions()
    {
        foreach (var repo in _subscribedRepos)
        {
            repo.PropertyChanged -= HandleStateChanged;
            repo.StagedChanges.CollectionChanged -= HandleCollectionChanged;
            repo.UnstagedChanges.CollectionChanged -= HandleCollectionChanged;
        }

        _subscribedRepos.Clear();
        if (_subscribedState is null)
        {
            return;
        }

        foreach (var repo in _subscribedState.GitRepositories)
        {
            repo.PropertyChanged += HandleStateChanged;
            repo.StagedChanges.CollectionChanged += HandleCollectionChanged;
            repo.UnstagedChanges.CollectionChanged += HandleCollectionChanged;
            _subscribedRepos.Add(repo);
        }
    }

    private void SubscribeState(AwExplorerPanelState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStateChanged;
        _subscribedState.RootFiles.CollectionChanged += HandleCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged += HandleGitRepositoriesChanged;
        _subscribedState.SearchResults.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Tunnels.CollectionChanged += HandleCollectionChanged;
        _subscribedState.PluginPanels.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Sessions.PropertyChanged += HandleStateChanged;
        _subscribedState.Sessions.Agents.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Collab.PropertyChanged += HandleStateChanged;
        _subscribedState.Collab.PendingApprovals.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Collab.Batches.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Collab.StandaloneTasks.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Schedules.PropertyChanged += HandleStateChanged;
        _subscribedState.Schedules.Schedules.CollectionChanged += HandleCollectionChanged;
        SyncGitRepositorySubscriptions();
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState.RootFiles.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged -= HandleGitRepositoriesChanged;
        _subscribedState.SearchResults.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Tunnels.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.PluginPanels.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Sessions.PropertyChanged -= HandleStateChanged;
        _subscribedState.Sessions.Agents.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Collab.PropertyChanged -= HandleStateChanged;
        _subscribedState.Collab.PendingApprovals.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Collab.Batches.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Collab.StandaloneTasks.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Schedules.PropertyChanged -= HandleStateChanged;
        _subscribedState.Schedules.Schedules.CollectionChanged -= HandleCollectionChanged;
        _subscribedState = null;
        SyncGitRepositorySubscriptions();
    }
}
