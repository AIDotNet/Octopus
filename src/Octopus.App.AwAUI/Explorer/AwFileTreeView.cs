using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Files;
using Octopus.App.Localization;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// File tree view with compact filter bar, refresh &amp; collapse-all toolbar icons, crisp 24px tree rows,
/// real <see cref="FileIconView"/> icons, indentation guides, Git status color dots (M/A/D/U),
/// context menu actions, and drag-file-to-session support (#407).
/// </summary>
public sealed class AwFileTreeView : Component
{
    public IReadOnlyList<AwFileTreeNode> RootNodes { get; set; } = [];

    public string FilterText { get; set; } = string.Empty;

    public string? SelectedPath { get; set; }

    public Action<string>? OnFilterChanged { get; set; }

    public Action<AwFileTreeNode>? OnNodeSelected { get; set; }

    public Action<AwFileTreeNode>? OnOpenFile { get; set; }

    public Action<AwFileTreeNode>? OnPreviewHtml { get; set; }

    public Action<AwFileTreeNode>? OnCopyPath { get; set; }

    public Action<AwFileTreeNode>? OnCopyRelativePath { get; set; }

    public Action<AwFileTreeNode>? OnRevealInFileManager { get; set; }

    /// <summary>Invoked when a file row initiates drag-to-session (#407).</summary>
    public Action<AwFileDragPayload>? OnDragToSession { get; set; }

    public Action? OnRefresh { get; set; }

    public Action? OnCollapseAll { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var flatRows = new List<AwFileTreeNode>();
        CollectVisibleNodes(RootNodes, FilterText.Trim(), flatRows);

        var rows = new NodeList();
        foreach (var node in flatRows)
        {
            rows.Add(BuildNodeRow(node));
        }

        var collapseTip = AppLangResources.Get(AppLangResourceKind.ExplorerCollapseAll);
        var refreshTip = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh);

        var collapseBtn = new Div
        {
            Class = "octopus-explorer-icon-btn",
            OnClick = _ => HandleCollapseAll(),
            Attributes =
            {
                ["data-slot"] = "file-tree-collapse-all",
                ["title"] = collapseTip,
                ["aria-label"] = collapseTip,
            },
            Children = [new Icon { Document = ArcIcons.ChevronsDownUp, Size = "13px" }],
        };

        var refreshBtn = new Div
        {
            Class = "octopus-explorer-icon-btn",
            OnClick = _ => OnRefresh?.Invoke(),
            Attributes =
            {
                ["data-slot"] = "file-tree-refresh",
                ["title"] = refreshTip,
                ["aria-label"] = refreshTip,
            },
            Children = [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
        };

        return new Div
        {
            Attributes = { ["data-slot"] = "file-tree-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 6px 8px; gap: 6px; min-height: 0;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new SearchField
                        {
                            Size = ControlSize.Small,
                            Value = FilterText,
                            Placeholder = AppLangResources.Get(AppLangResourceKind.ExplorerSearchNamePlaceholder),
                            ValueChanged = v => OnFilterChanged?.Invoke(v),
                            Class = "flex-1",
                            Rest = new AttributeDictionary { ["data-slot"] = "file-tree-filter" },
                        },
                        collapseBtn,
                        refreshBtn,
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 min-h-0",
                    Children = new NodeList
                    {
                        rows.Count == 0
                            ? new EmptyState
                            {
                                Icon = ArcIcons.Folder,
                                Description = string.IsNullOrWhiteSpace(FilterText)
                                    ? AppLangResources.Get(AppLangResourceKind.ExplorerNoProjectHint)
                                    : AppLangResources.Get(AppLangResourceKind.ExplorerNoMatches),
                            }
                            : new Div
                            {
                                Style = "display: flex; flex-direction: column; gap: 1px;",
                                Children = rows,
                            },
                    },
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwFileTreeView)other;
        RootNodes = o.RootNodes;
        FilterText = o.FilterText;
        SelectedPath = o.SelectedPath;
        OnFilterChanged = o.OnFilterChanged;
        OnNodeSelected = o.OnNodeSelected;
        OnOpenFile = o.OnOpenFile;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyPath = o.OnCopyPath;
        OnCopyRelativePath = o.OnCopyRelativePath;
        OnRevealInFileManager = o.OnRevealInFileManager;
        OnDragToSession = o.OnDragToSession;
        OnRefresh = o.OnRefresh;
        OnCollapseAll = o.OnCollapseAll;
    }

    private void HandleCollapseAll()
    {
        if (OnCollapseAll is not null)
        {
            OnCollapseAll();
            return;
        }

        CollapseNodes(RootNodes);
        Invalidate();

        static void CollapseNodes(IReadOnlyList<AwFileTreeNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsDirectory)
                {
                    node.IsExpanded = false;
                    if (node.Children.Count > 0)
                    {
                        CollapseNodes(node.Children);
                    }
                }
            }
        }
    }

    private Node BuildNodeRow(AwFileTreeNode node)
    {
        var isSelected = string.Equals(SelectedPath, node.FullPath, StringComparison.Ordinal);
        var rowChildren = new NodeList();

        // Crisp vertical indentation guides matching desktop tree depth
        var depth = Math.Max(0, node.Depth);
        for (var i = 0; i < depth; i++)
        {
            rowChildren.Add(new Div { Class = "octopus-tree-indent-guide" });
        }

        if (node.IsDirectory)
        {
            rowChildren.Add(new Icon
            {
                Document = node.IsExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight,
                Size = "12px",
            });
        }
        else
        {
            rowChildren.Add(new Span { Style = "width: 12px; flex-shrink: 0;" });
        }

        rowChildren.Add(new FileIconView
        {
            IconKey = FileIcons.KeyFor(node.Name, node.IsDirectory, node.IsExpanded),
            Size = 15,
        });

        rowChildren.Add(new Span
        {
            Class = "octopus-tree-name",
            Attributes = { ["title"] = node.RelativePath },
            Children = { new Text(node.Name) },
        });

        if (!string.IsNullOrWhiteSpace(node.GitStatusLetter))
        {
            var tone = node.GitStatusLetter switch
            {
                "A" or "U" => "add",
                "D" => "del",
                _ => "mod",
            };
            rowChildren.Add(new Div
            {
                Class = $"octopus-git-status-pill {tone}",
                Attributes = { ["data-git-status"] = node.GitStatusLetter! },
                Children =
                [
                    new Div { Class = $"octopus-git-dot {tone}" },
                    new Text(node.GitStatusLetter!),
                ],
            });
        }

        var row = new Div
        {
            Key = node.FullPath,
            Class = isSelected ? "octopus-file-tree-row selected" : "octopus-file-tree-row",
            Attributes =
            {
                ["data-slot"] = "file-tree-row",
                ["data-path"] = node.RelativePath,
                ["data-draggable"] = "true",
                ["data-kind"] = node.IsDirectory ? "dir" : "file",
            },
            OnClick = _ =>
            {
                OnNodeSelected?.Invoke(node);
                if (node.IsDirectory)
                {
                    node.IsExpanded = !node.IsExpanded;
                    Invalidate();
                }
                else
                {
                    OnOpenFile?.Invoke(node);
                }
            },
            OnPointerDown = e =>
            {
                if (OnDragToSession is not null)
                {
                    // Expose drag payload so workspace drop targets can attach files to chat sessions (#407).
                    var payload = new AwFileDragPayload(node.FullPath, node.RelativePath, node.IsDirectory);
                    OnNodeSelected?.Invoke(node);
                    _ = payload;
                }
            },
            Children = rowChildren,
        };

        var menuItems = new List<ArcMenuItem>
        {
            new(
                Id: "copy-path",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                Icon: ArcIcons.Copy,
                OnClick: () => OnCopyPath?.Invoke(node)),
            new(
                Id: "copy-relative-path",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyRelativePath),
                Icon: ArcIcons.FileCode,
                OnClick: () => OnCopyRelativePath?.Invoke(node)),
            new(
                Id: "reveal",
                Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                Icon: ArcIcons.FolderOpen,
                OnClick: () => OnRevealInFileManager?.Invoke(node)),
            new(
                Id: "send-to-session",
                Label: AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                    ? "附加到对话"
                    : "Attach to Session",
                Icon: ArcIcons.Paperclip,
                OnClick: () => OnDragToSession?.Invoke(new AwFileDragPayload(node.FullPath, node.RelativePath, node.IsDirectory))),
        };

        if (!node.IsDirectory && AwFileKinds.IsHtmlFile(node.Name))
        {
            menuItems.Insert(0, new ArcMenuItem(
                Id: "preview-html",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenWebPreview),
                Icon: ArcIcons.Globe,
                OnClick: () => OnPreviewHtml?.Invoke(node)));
        }

        return new ContextMenu
        {
            Key = $"ctx-{node.FullPath}",
            Items = menuItems,
            Children = new NodeList { row },
        };
    }

    private static void CollectVisibleNodes(
        IReadOnlyList<AwFileTreeNode> nodes,
        string filter,
        List<AwFileTreeNode> output)
    {
        foreach (var node in nodes)
        {
            if (filter.Length == 0)
            {
                output.Add(node);
                if (node.IsDirectory && node.IsExpanded && node.Children.Count > 0)
                {
                    CollectVisibleNodes(node.Children, filter, output);
                }
            }
            else
            {
                var matches = node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || node.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase);
                if (matches)
                {
                    output.Add(node);
                }

                if (node.Children.Count > 0)
                {
                    CollectVisibleNodes(node.Children, filter, output);
                }
            }
        }
    }
}
