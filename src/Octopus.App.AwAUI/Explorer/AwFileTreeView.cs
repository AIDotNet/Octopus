using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Files;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// File tree view with <see cref="FileIconView"/>, Git status letters, quick filter, context menu actions,
/// and drag-file-to-session support (#407).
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

    protected override Node Build()
    {
        var flatRows = new List<AwFileTreeNode>();
        CollectVisibleNodes(RootNodes, FilterText.Trim(), flatRows);

        var rows = new NodeList();
        foreach (var node in flatRows)
        {
            rows.Add(BuildNodeRow(node));
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "file-tree-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 6px; gap: 6px;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
                    Children =
                    {
                        new SearchField
                        {
                            Size = ControlSize.Small,
                            Value = FilterText,
                            Placeholder = "Filter files...",
                            ValueChanged = v => OnFilterChanged?.Invoke(v),
                            Class = "flex-1",
                            Rest = new AttributeDictionary { ["data-slot"] = "file-tree-filter" },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnRefresh?.Invoke(),
                            Rest = new AttributeDictionary { ["data-slot"] = "file-tree-refresh" },
                            Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "13px" } },
                        },
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1",
                    Children = new NodeList
                    {
                        rows.Count == 0
                            ? new EmptyState
                            {
                                Icon = ArcIcons.Folder,
                                Description = "No matching files.",
                            }
                            : new Div
                            {
                                Style = "display: flex; flex-direction: column; gap: 2px;",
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
    }

    private Node BuildNodeRow(AwFileTreeNode node)
    {
        var isSelected = string.Equals(SelectedPath, node.FullPath, StringComparison.Ordinal);
        var indentPx = Math.Max(0, node.Depth) * 14 + 6;
        var rowChildren = new NodeList();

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
            rowChildren.Add(new Span { Style = "width: 12px;" });
        }

        rowChildren.Add(new FileIconView
        {
            IconKey = FileIcons.KeyFor(node.Name, node.IsDirectory, node.IsExpanded),
            Size = 15,
        });

        rowChildren.Add(new Span
        {
            Style = "flex: 1; min-width: 0; font-size: var(--arc-type-sm); margin-left: 4px;",
            Children = { new Text(node.Name) },
        });

        if (!string.IsNullOrWhiteSpace(node.GitStatusLetter))
        {
            rowChildren.Add(new Badge
            {
                Variant = node.GitStatusLetter switch
                {
                    "A" or "U" => BadgeVariant.Success,
                    "D" => BadgeVariant.Danger,
                    _ => BadgeVariant.Warning,
                },
                Children = new NodeList { new Text(node.GitStatusLetter!) },
            });
        }

        var row = new Div
        {
            Key = node.FullPath,
            Class = isSelected ? "octopus-row selected" : "octopus-row",
            Attributes =
            {
                ["data-slot"] = "file-tree-row",
                ["data-path"] = node.RelativePath,
                ["data-draggable"] = "true",
                ["data-kind"] = node.IsDirectory ? "dir" : "file",
            },
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"padding: 3px 6px 3px {indentPx}px; gap: 4px;"),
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
                Label: "Attach to Session",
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
