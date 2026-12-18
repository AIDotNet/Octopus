using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Registers Arc-aligned CSS styles and cached Lucide SVG icons for the Sidebar ecosystem
/// (48px vertical icon rail, left active indicator pill, compact 28px session rows, hover actions,
/// collapsible worktree headers with dirty count pills, and status indicators).
/// </summary>
public static class AwSidebarStyles
{
    public const string SourceName = "octopus:sidebar/styles.css";

    private static int s_registered;

    /// <summary>Lucide <c>bot</c> vector icon matching Avalonia's <c>ProjectRailView</c>.</summary>
    public static SvgDocument BotIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M12 8V4H8" />
          <rect width="16" height="12" x="4" y="8" rx="2" />
          <path d="M2 14h2" />
          <path d="M20 14h2" />
          <path d="M15 13v2" />
          <path d="M9 13v2" />
        </svg>
        """);

    /// <summary>Lucide <c>blocks</c> vector icon matching Avalonia's Plugin Marketplace button.</summary>
    public static SvgDocument BlocksIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <rect width="7" height="7" x="14" y="3" rx="1" />
          <path d="M10 21V8a1 1 0 0 0-1-1H4a1 1 0 0 0-1 1v12a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-5a1 1 0 0 0-1-1H3" />
        </svg>
        """);

    public static string Css => """
        .octopus-rail-column {
            display: flex;
            flex-direction: column;
            align-items: center;
            width: var(--octopus-rail-width, 48px);
            min-width: 48px;
            max-width: 48px;
            height: 100%;
            padding: 8px 0;
            gap: 6px;
            background-color: var(--octopus-theme-activity-bar-background, var(--arc-surface-muted));
            border-right: 1px solid var(--octopus-theme-activity-bar-border, var(--arc-border-subtle));
            flex-shrink: 0;
            box-sizing: border-box;
        }

        .octopus-rail-section {
            display: flex;
            flex-direction: column;
            align-items: center;
            width: 100%;
            gap: 4px;
            flex-shrink: 0;
        }

        .octopus-rail-projects-scroll {
            display: flex;
            flex-direction: column;
            align-items: center;
            width: 100%;
            gap: 4px;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            overflow-x: hidden;
            padding: 2px 0;
        }

        .octopus-rail-bottom {
            display: flex;
            flex-direction: column;
            align-items: center;
            width: 100%;
            gap: 4px;
            margin-top: auto;
            padding-top: 6px;
            flex-shrink: 0;
        }

        .octopus-rail-divider {
            width: 24px;
            height: 1px;
            background-color: var(--arc-border-subtle);
            margin: 2px 0;
            flex-shrink: 0;
        }

        .octopus-rail-slot {
            position: relative;
            display: flex;
            align-items: center;
            justify-content: center;
            width: 48px;
            height: 36px;
            flex-shrink: 0;
        }

        .octopus-rail-active-pill {
            position: absolute;
            left: 0;
            top: 8px;
            width: 2.5px;
            height: 20px;
            border-radius: 0 3px 3px 0;
            background-color: var(--arc-accent);
            pointer-events: none;
        }

        .octopus-rail-tile {
            position: relative;
            display: flex;
            align-items: center;
            justify-content: center;
            width: 32px;
            height: 32px;
            border-radius: 8px;
            border: 1px solid transparent;
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
            cursor: pointer;
            flex-shrink: 0;
            box-sizing: border-box;
            transition: opacity 120ms ease, border-color 120ms ease, background-color 120ms ease;
        }

        .octopus-rail-tile.inactive {
            opacity: 0.85;
        }

        .octopus-rail-tile:hover {
            opacity: 1;
            border-color: var(--arc-border);
        }

        .octopus-rail-tile.active {
            opacity: 1;
            border: 2px solid var(--arc-accent);
        }

        .octopus-rail-tile.round {
            border-radius: 999px;
            border: 1.5px solid var(--arc-border);
        }

        .octopus-rail-tile.bot-chip {
            border: 1.5px dashed var(--arc-border);
            background-color: transparent;
            color: var(--arc-text-secondary);
        }

        .octopus-rail-tile.bot-chip.has-bots {
            border-style: solid;
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octopus-rail-tile.bot-chip:hover {
            border-color: var(--arc-accent);
            color: var(--arc-foreground);
            background-color: var(--arc-surface);
        }

        .octopus-rail-tile.bot-chip.active {
            border: 2px solid var(--arc-accent);
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
        }

        .octopus-rail-icon-btn {
            position: relative;
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 32px;
            height: 32px;
            border-radius: 8px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            cursor: pointer;
            flex-shrink: 0;
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .octopus-rail-icon-btn:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-surface));
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .octopus-rail-icon-btn.active {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-border-subtle);
            color: var(--arc-accent-strong);
        }

        .octopus-rail-badge-pip {
            position: absolute;
            right: -2px;
            bottom: -2px;
            width: 11px;
            height: 11px;
            border-radius: 999px;
            background-color: var(--octopus-theme-activity-bar-background, var(--arc-surface-muted));
            display: flex;
            align-items: center;
            justify-content: center;
            pointer-events: none;
        }

        .octopus-rail-count-badge {
            position: absolute;
            right: -3px;
            top: -3px;
            min-width: 15px;
            height: 15px;
            padding: 0 3px;
            border-radius: 999px;
            background-color: var(--arc-warning);
            color: var(--octopus-warning-badge-foreground, #1C1405);
            font-size: 9px;
            font-weight: 700;
            display: flex;
            align-items: center;
            justify-content: center;
            border: 1.5px solid var(--octopus-theme-activity-bar-background, var(--arc-surface-muted));
            pointer-events: none;
        }

        /* Project Panel header & compact 28px session rows */
        .octopus-panel-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 6px;
            padding: 2px 2px 2px 4px;
            min-height: 28px;
            flex-shrink: 0;
        }

        .octopus-panel-project-meta {
            display: flex;
            flex-direction: column;
            gap: 1px;
            padding: 0 4px 2px 4px;
            min-width: 0;
            flex-shrink: 0;
        }

        .octopus-panel-project-name {
            font-size: 13.5px;
            font-weight: 600;
            color: var(--arc-foreground);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .octopus-panel-project-path {
            font-size: 11px;
            font-family: var(--arc-font-mono);
            color: var(--arc-text-muted);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .octopus-panel-icon-btn {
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

        .octopus-panel-icon-btn:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-surface));
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .octopus-panel-branch-btn {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 22px;
            padding: 0 6px;
            border-radius: 5px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-accent-strong);
            font-size: 11px;
            font-weight: 600;
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-panel-branch-btn:hover {
            background-color: var(--arc-accent-subtle);
        }

        .octopus-panel-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            justify-content: center;
            text-align: center;
            gap: 8px;
            padding: 20px 12px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px dashed var(--arc-border-subtle);
        }

        .octopus-ws-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 3px;
            min-height: 28px;
        }

        .octopus-ws-dirty-pill {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            height: 16px;
            padding: 0 5px;
            border-radius: 999px;
            background-color: var(--octopus-warning-tint-background);
            border: 1px solid var(--octopus-warning-tint-border);
            color: var(--arc-warning);
            font-size: 10px;
            font-weight: 600;
            font-family: var(--arc-font-mono);
            flex-shrink: 0;
        }

        .octopus-session-row-compact {
            min-height: 28px;
            padding: 4px 6px;
            gap: 2px;
            border-radius: var(--octopus-theme-row-corner-radius, 6px);
        }

        .octopus-session-row-title {
            font-size: 12.5px;
            color: inherit;
            flex: 1;
            min-width: 0;
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .octopus-row-hover-actions {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 2px;
            opacity: 0;
            transition: opacity 120ms ease;
            flex-shrink: 0;
        }

        .octopus-session-row:hover .octopus-row-hover-actions,
        .octopus-session-row.selected .octopus-row-hover-actions {
            opacity: 0.9;
        }

        .octopus-row-action-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 5px;
            border: 0;
            background-color: transparent;
            color: var(--arc-text-muted);
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-row-action-btn:hover {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            opacity: 1;
        }

        .octopus-row-action-btn.close:hover {
            background-color: var(--octopus-danger-tint-background);
            color: var(--arc-danger);
        }

        .octopus-status-dot.working {
            background-color: var(--arc-accent);
            animation: octopus-pulse-dot 1.4s ease-in-out infinite;
        }

        .octopus-status-dot.exited {
            background-color: var(--arc-text-muted);
            opacity: 0.55;
        }

        @keyframes octopus-pulse-dot {
            0% { opacity: 1; }
            50% { opacity: 0.35; }
            100% { opacity: 1; }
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
