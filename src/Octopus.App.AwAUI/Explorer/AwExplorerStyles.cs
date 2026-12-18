using AwAUI.UI;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// Registers Arc-aligned CSS styles for the right Explorer panel: 40px top tab strip,
/// 24px file tree rows with indentation guides &amp; Git status indicators, multi-repo Git cards,
/// and grouped search results with match highlighting.
/// </summary>
public static class AwExplorerStyles
{
    public const string SourceName = "octopus:explorer/styles.css";

    private static int s_registered;

    public static string Css => """
        .octopus-explorer-root {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            min-width: 0;
            min-height: 0;
            background-color: var(--octopus-theme-panel-background, var(--arc-surface-muted));
            color: var(--arc-foreground);
        }

        .octopus-explorer-tabbar {
            display: flex;
            flex-direction: row;
            align-items: center;
            height: 40px;
            min-height: 40px;
            padding: 0 8px;
            gap: 3px;
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-wrap: nowrap;
            overflow: hidden;
            flex-shrink: 0;
            box-sizing: border-box;
        }

        .octopus-explorer-tab-btn {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            gap: 5px;
            height: 26px;
            padding: 0 8px;
            border-radius: 6px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            font-size: 12px;
            font-weight: 500;
            white-space: nowrap;
            cursor: pointer;
            flex-shrink: 0;
            transition: background-color 120ms ease, color 120ms ease, border-color 120ms ease;
        }

        .octopus-explorer-tab-btn:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-surface));
            color: var(--arc-foreground);
        }

        .octopus-explorer-tab-btn.active {
            background-color: var(--arc-surface);
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
            font-weight: 600;
        }

        .octopus-explorer-icon-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 24px;
            height: 24px;
            min-width: 24px;
            min-height: 24px;
            padding: 0;
            border-radius: 6px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-explorer-icon-btn:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-surface));
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        /* File Tree 24px rows & indentation guides */
        .octopus-file-tree-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            height: 24px;
            min-height: 24px;
            padding: 0 6px;
            gap: 4px;
            border-radius: 5px;
            cursor: pointer;
            color: var(--arc-text-secondary);
            user-select: none;
        }

        .octopus-file-tree-row:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
            color: var(--arc-foreground);
        }

        .octopus-file-tree-row.selected {
            background-color: var(--octopus-theme-list-active-background, var(--arc-accent-subtle));
            color: var(--octopus-theme-list-active-foreground, var(--arc-foreground));
        }

        .octopus-tree-indent-guide {
            width: 12px;
            height: 24px;
            border-left: 1px solid var(--arc-border-subtle);
            margin-left: 5px;
            opacity: 0.65;
            flex-shrink: 0;
        }

        .octopus-tree-name {
            flex: 1;
            min-width: 0;
            font-size: 12.5px;
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .octopus-git-status-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            font-family: var(--arc-font-mono);
            font-size: 10.5px;
            font-weight: 700;
            flex-shrink: 0;
        }

        .octopus-git-status-pill.mod { color: var(--arc-warning); }
        .octopus-git-status-pill.add { color: var(--arc-success); }
        .octopus-git-status-pill.del { color: var(--arc-danger); }

        .octopus-git-dot {
            width: 6px;
            height: 6px;
            border-radius: 999px;
            flex-shrink: 0;
        }

        .octopus-git-dot.mod { background-color: var(--arc-warning); }
        .octopus-git-dot.add { background-color: var(--arc-success); }
        .octopus-git-dot.del { background-color: var(--arc-danger); }

        /* Git multi-repo cards */
        .octopus-git-card {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 8px 10px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octopus-git-change-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            height: 24px;
            min-height: 24px;
            padding: 0 5px;
            gap: 5px;
            border-radius: 5px;
            cursor: pointer;
            color: var(--arc-text-secondary);
        }

        .octopus-git-change-row:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
            color: var(--arc-foreground);
        }

        .octopus-git-row-actions {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 2px;
            opacity: 0.72;
            flex-shrink: 0;
        }

        .octopus-git-change-row:hover .octopus-git-row-actions {
            opacity: 1;
        }

        .octopus-git-inline-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 19px;
            height: 19px;
            border-radius: 4px;
            border: 0;
            background-color: transparent;
            color: var(--arc-text-muted);
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-git-inline-btn:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .octopus-git-inline-btn.danger:hover {
            background-color: var(--octopus-danger-tint-background);
            color: var(--arc-danger);
        }

        /* Search panel */
        .octopus-search-toggle {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            height: 24px;
            min-width: 26px;
            padding: 0 6px;
            border-radius: 5px;
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
            color: var(--arc-text-secondary);
            font-family: var(--arc-font-mono);
            font-size: 11px;
            font-weight: 600;
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-search-toggle:hover {
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .octopus-search-toggle.active {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-accent);
            color: var(--arc-accent-strong);
        }

        .octopus-search-line-badge {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            min-width: 26px;
            height: 17px;
            padding: 0 4px;
            border-radius: 4px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            font-family: var(--arc-font-mono);
            font-size: 10px;
            color: var(--arc-text-muted);
            flex-shrink: 0;
        }

        .octopus-search-highlight {
            padding: 0 2px;
            border-radius: 3px;
            background-color: var(--octopus-warning-tint-background);
            color: var(--arc-warning);
            font-weight: 600;
        }
        """;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
