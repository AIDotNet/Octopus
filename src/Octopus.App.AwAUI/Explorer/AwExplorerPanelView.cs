using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.AwAUI.RunConfigs;
using Octopus.App.Localization;
using Octopus.Git;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// Right-side switchable Explorer panel hosting the File Tree (with #407 drag-to-session), multi-Git
/// repository view (#362), global text search, SSH tunnels, Run Configurations, and plugin-contributed
/// panels with customizable ordering and width-budgeted overflow menu (#393).
/// </summary>
public sealed class AwExplorerPanelView : Component
{
    private AwExplorerPanelState? _subscribedState;

    public AwExplorerPanelState State { get; set; } = new();

    public Func<string, Node?>? RenderPluginPanel { get; set; }

    public Action<AwFileTreeNode>? OnOpenFile { get; set; }

    public Action<AwFileTreeNode>? OnPreviewHtml { get; set; }

    public Action<AwFileTreeNode>? OnCopyFilePath { get; set; }

    public Action<AwFileTreeNode>? OnCopyRelativePath { get; set; }

    public Action<AwFileTreeNode>? OnRevealFile { get; set; }

    public Action<AwFileDragPayload>? OnDragFileToSession { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitDiff { get; set; }

    public Action<AwSearchResultMatch>? OnOpenSearchMatch { get; set; }

    public Action<string>? OnSearchSubmitted { get; set; }

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenTunnelPreview { get; set; }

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

        var root = new Div
        {
            Class = "octopus-explorer-root",
            Attributes =
            {
                ["data-slot"] = "explorer-panel-view",
                ["data-active-tab"] = State.ActiveTab == AwExplorerTabKind.Plugin
                    ? $"plugin:{State.ActivePluginPanelId}"
                    : State.ActiveTab.ToString().ToLowerInvariant(),
            },
            Children = { BuildTabBar() },
        };

        if (!string.IsNullOrWhiteSpace(State.WorkspaceBranchBanner) || State.IsRemoteWorkspace)
        {
            root.Children.Add(BuildWorkspaceBanner());
        }

        root.Children.Add(new Div
        {
            Attributes = { ["data-slot"] = "explorer-content-stage" },
            Style = "display: flex; flex-direction: column; flex: 1; min-height: 0; width: 100%;",
            Children = { BuildActiveContent() },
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
        OnOpenGitDiff = o.OnOpenGitDiff;
        OnOpenSearchMatch = o.OnOpenSearchMatch;
        OnSearchSubmitted = o.OnSearchSubmitted;
        OnToggleTunnel = o.OnToggleTunnel;
        OnOpenTunnelPreview = o.OnOpenTunnelPreview;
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
                ArcIcons.Folder,
                "explorer-tab-files"),
        };

        if (State.HasGitRepositories)
        {
            tabs.Add(BuildBuiltInTabButton(
                AwExplorerTabKind.Git,
                AppLangResources.Get(AppLangResourceKind.ExplorerTabGit),
                ArcIcons.GitBranch,
                "explorer-tab-git"));
        }

        tabs.Add(BuildBuiltInTabButton(
            AwExplorerTabKind.Search,
            AppLangResources.Get(AppLangResourceKind.ExplorerSearchByContent),
            ArcIcons.Search,
            "explorer-tab-search"));

        if (State.ShowTunnelsTab || State.Tunnels.Count > 0)
        {
            tabs.Add(BuildBuiltInTabButton(
                AwExplorerTabKind.Tunnels,
                AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                ArcIcons.Server,
                "explorer-tab-tunnels"));
        }

        tabs.Add(BuildBuiltInTabButton(
            AwExplorerTabKind.RunConfigs,
            AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "运行" : "Run",
            ArcIcons.Play,
            "explorer-tab-runconfigs"));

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

            var pluginBtn = new Div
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
            };
            tabs.Add(pluginBtn);
        }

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

            tabs.Add(new Div
            {
                Attributes =
                {
                    ["data-slot"] = "plugin-overflow-button",
                    ["data-overflow-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
                    ["title"] = AppLangResources.Get(AppLangResourceKind.ExplorerPluginOverflowTooltip),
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
                                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ExplorerPluginOverflowTooltip),
                                ["title"] = AppLangResources.Get(AppLangResourceKind.ExplorerPluginOverflowTooltip),
                            },
                            Children = new NodeList { new Text("»") { Style = "font-size: 13px; font-weight: 700;" } },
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
                Style = "display: flex; flex-direction: row; align-items: center; gap: 3px; min-width: 0; overflow: hidden;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = tabs,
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

    private Node BuildBuiltInTabButton(AwExplorerTabKind tab, string label, SvgDocument icon, string slot)
    {
        var isActive = State.ActiveTab == tab;
        var children = new NodeList { new Icon { Document = icon, Size = "13px" } };
        if (isActive)
        {
            children.Add(new Text(label));
        }

        return new Div
        {
            Key = slot,
            Class = isActive ? "octopus-explorer-tab-btn active" : "octopus-explorer-tab-btn",
            OnClick = _ => State.SelectBuiltInTab(tab),
            Attributes =
            {
                ["data-slot"] = slot,
                ["title"] = label,
                ["aria-label"] = label,
            },
            Children = children,
        };
    }

    private Node BuildWorkspaceBanner()
    {
        var bannerChildren = new NodeList();
        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.RemoteHostLabel))
        {
            bannerChildren.Add(new Badge
            {
                Variant = BadgeVariant.Accent,
                Children = new NodeList { new Text(State.RemoteHostLabel!) },
            });
        }

        if (!string.IsNullOrWhiteSpace(State.WorkspaceBranchBanner))
        {
            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
                Children =
                {
                    new Icon { Document = ArcIcons.GitBranch, Size = "12px" },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); font-weight: 600;",
                        Children = { new Text(State.WorkspaceBranchBanner!) },
                    },
                },
            });
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "explorer-workspace-banner" },
            Style = "display: flex; flex-direction: row; align-items: center; gap: 8px; margin: 6px 8px 0 8px; "
                + "padding: 5px 8px; border-radius: var(--arc-radius-control); background-color: var(--arc-accent-subtle);",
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
                FilterText = State.FileFilterText,
                SelectedPath = State.SelectedFilePath,
                OnFilterChanged = v => State.FileFilterText = v,
                OnNodeSelected = n => State.SelectedFilePath = n.FullPath,
                OnOpenFile = OnOpenFile,
                OnPreviewHtml = OnPreviewHtml,
                OnCopyPath = OnCopyFilePath,
                OnCopyRelativePath = OnCopyRelativePath,
                OnRevealInFileManager = OnRevealFile,
                OnDragToSession = OnDragFileToSession,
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
            AwExplorerTabKind.Search => new AwSearchPanelView
            {
                Query = State.SearchQuery,
                IncludeGlob = State.SearchIncludeGlob,
                CaseSensitive = State.SearchCaseSensitive,
                WholeWord = State.SearchWholeWord,
                UseRegex = State.SearchUseRegex,
                Results = State.SearchResults,
                OnQueryChanged = v => State.SearchQuery = v,
                OnIncludeGlobChanged = v => State.SearchIncludeGlob = v,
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
            Icon = ArcIcons.Package,
            Title = "Plugin Panel",
            Description = State.ActivePluginPanelId ?? "No plugin panel selected.",
        };
    }

    private static SvgDocument ResolvePluginIcon(string? iconName) => iconName?.Trim().ToLowerInvariant() switch
    {
        "activity" => ArcIcons.Activity,
        "bar-chart" or "chartbar" => ArcIcons.ChartBar,
        "line-chart" or "chartline" => ArcIcons.ChartLine,
        "bug" => ArcIcons.Bug,
        "cpu" => ArcIcons.Cpu,
        "database" => ArcIcons.Database,
        "globe" => ArcIcons.Globe,
        "layers" => ArcIcons.Layers,
        "sparkles" => ArcIcons.Sparkles,
        "terminal" => ArcIcons.Terminal,
        "wrench" => ArcIcons.Wrench,
        _ => ArcIcons.Package,
    };

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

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
        _subscribedState.GitRepositories.CollectionChanged += HandleCollectionChanged;
        _subscribedState.SearchResults.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Tunnels.CollectionChanged += HandleCollectionChanged;
        _subscribedState.PluginPanels.CollectionChanged += HandleCollectionChanged;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState.RootFiles.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.SearchResults.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Tunnels.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.PluginPanels.CollectionChanged -= HandleCollectionChanged;
        _subscribedState = null;
    }
}
