using AwAUI.UI;

namespace Octopus.App.AwAUI.Shell;

/// <summary>
/// Registers the Arc-aligned workbench shell, overlay, sidebar, dock workspace, detached capsule,
/// Quick Jump palette, layout customizer, and modal dialog stylesheets once into AwAUI's <see cref="AppStyleSheets"/>.
/// </summary>
public static class AwShellStyles
{
    public const string SourceName = "octopus:shell/workbench.css";
    private static int s_registered;

    public static string Css => """
        .octopus-overlay-layer {
            position: absolute;
            top: 0;
            right: 0;
            bottom: 0;
            left: 0;
            width: 100%;
            height: 100%;
            pointer-events: none;
        }

        .octopus-shell-root {
            position: relative;
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            overflow: hidden;
            background-color: var(--octopus-theme-window-background, var(--arc-surface-muted));
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            font-size: var(--arc-type-base);
        }

        .octopus-titlebar {
            position: relative;
            z-index: 20;
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: var(--octopus-top-row-height, 38px);
            min-height: 36px;
            padding: 0 12px;
            gap: 8px;
            background-color: var(--octopus-theme-title-bar-background, var(--arc-surface-muted));
            border-bottom: 1px solid var(--octopus-theme-workspace-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .octopus-titlebar-drag {
            display: flex;
            flex-direction: row;
            align-items: center;
            flex: 1;
            min-width: 0;
            height: 100%;
            gap: 6px;
        }

        .octopus-titlebar-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 100%;
            flex-shrink: 0;
        }

        .octopus-traffic-lights {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: 100%;
            padding-left: 2px;
            padding-right: 6px;
            flex-shrink: 0;
        }

        .octopus-win-captions {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: 100%;
            margin-left: 4px;
            flex-shrink: 0;
        }

        .octopus-titlebar-brand {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 7px;
            padding: 2px 6px 2px 2px;
            border-radius: 6px;
            flex-shrink: 0;
        }

        .octopus-brand-logo {
            width: 18px;
            height: 18px;
            border-radius: 4px;
            flex-shrink: 0;
        }

        .octopus-titlebar-brand-text {
            font-size: 13px;
            font-weight: 600;
            color: var(--arc-foreground);
            white-space: nowrap;
            flex-shrink: 0;
        }

        .octopus-titlebar-divider {
            width: 1px;
            height: 14px;
            background-color: var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octopus-titlebar-icon-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 26px;
            height: 26px;
            min-width: 26px;
            min-height: 26px;
            padding: 0;
            border-radius: 6px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-titlebar-icon-btn:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .octopus-titlebar-back-btn {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: 26px;
            padding: 0 8px;
            gap: 5px;
            border-radius: 6px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            font-size: 12px;
            font-weight: 500;
            white-space: nowrap;
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-titlebar-back-btn:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .octopus-titlebar-search {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: 26px;
            padding: 0 8px;
            gap: 6px;
            border-radius: 7px;
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
            color: var(--arc-text-secondary);
            font-size: 12px;
            white-space: nowrap;
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-titlebar-search:hover {
            background-color: var(--arc-surface-raised, var(--arc-surface));
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .octopus-titlebar-kbd {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            padding: 1px 5px;
            border-radius: 4px;
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-muted);
            font-size: 10.5px;
            font-family: var(--arc-font-mono);
            flex-shrink: 0;
        }

        .octopus-collapsed-capsule {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: 26px;
            gap: 6px;
            padding: 2px 10px 2px 3px;
            border-radius: 999px;
            background-color: var(--octopus-theme-capsule-background, var(--arc-surface));
            border: 1px solid var(--octopus-theme-capsule-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .octopus-collapsed-expand {
            width: 20px;
            height: 20px;
            min-width: 20px;
            min-height: 20px;
            border-radius: 999px;
        }

        .octopus-chrome-island {
            position: relative;
            display: flex;
            flex-direction: column;
            min-width: 0;
            min-height: 0;
            border-radius: var(--octopus-theme-island-corner-radius, 0px);
            border: var(--octopus-theme-island-border-width, 0px) solid var(--octopus-theme-side-bar-border, var(--arc-border-subtle));
            overflow: hidden;
        }

        .octopus-settings-overlay {
            display: flex;
            flex-direction: column;
            flex: 1;
            width: 100%;
            height: 100%;
            min-width: 0;
            min-height: 0;
            overflow: hidden;
            background-color: var(--octopus-theme-settings-background, var(--arc-background));
        }

        .octopus-settings-toprow {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: var(--octopus-top-row-height, 40px);
            min-height: 40px;
            padding: 0 8px 0 0;
            gap: 8px;
            background-color: var(--octopus-theme-side-bar-background, var(--arc-surface-muted));
            border-bottom: 1px solid var(--octopus-theme-workspace-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .octopus-sidebar-island {
            display: flex;
            flex-direction: column;
            height: 100%;
            flex-shrink: 0;
            background-color: var(--octopus-theme-side-bar-background, var(--arc-surface-muted));
            border-right: 1px solid var(--octopus-theme-side-bar-border, var(--arc-border-subtle));
        }

        .octopus-sidebar-lead {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: var(--octopus-top-row-height, 40px);
            min-height: 40px;
            padding: 0 6px 0 0;
            gap: 4px;
            flex-shrink: 0;
            border-bottom: 1px solid var(--octopus-theme-side-bar-border, var(--arc-border-subtle));
        }

        .octopus-sidebar-body {
            display: flex;
            flex-direction: row;
            flex: 1;
            min-height: 0;
            min-width: 0;
            overflow: hidden;
        }

        .octopus-primary-panel-slot {
            display: flex;
            flex-direction: column;
            width: 248px;
            min-width: 196px;
            height: 100%;
            flex: 1;
            min-height: 0;
            overflow: hidden;
        }

        .octopus-primary-panel-slot .octo-bots-sidebar {
            width: 100%;
            height: 100%;
            border-right: none;
            background-color: transparent;
        }

        .octopus-account-capsule {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: 28px;
            padding: 0 6px;
            margin-left: 4px;
            gap: 6px;
            border-radius: 7px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-foreground);
            cursor: pointer;
            flex-shrink: 1;
            min-width: 0;
        }

        .octopus-account-capsule:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
            border-color: var(--arc-border-subtle);
        }

        .octopus-account-avatar-badge {
            position: relative;
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 999px;
            background-color: var(--arc-accent);
            color: #FFFFFF;
            font-size: 10.5px;
            font-weight: 700;
            flex-shrink: 0;
        }

        .octopus-account-relay-dot {
            position: absolute;
            right: -1px;
            bottom: -1px;
            width: 7px;
            height: 7px;
            border-radius: 999px;
            border: 1.5px solid var(--arc-surface);
        }

        .octopus-account-relay-dot.online { background-color: var(--arc-success); }
        .octopus-account-relay-dot.connecting { background-color: var(--arc-warning); }
        .octopus-account-relay-dot.offline { background-color: var(--arc-text-muted); }

        .octopus-workspace-island {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            background-color: var(--octopus-theme-workspace-background, var(--arc-background));
        }

        .octopus-workspace-toprow {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: var(--octopus-top-row-height, 40px);
            min-height: 40px;
            padding: 0 8px 0 6px;
            gap: 6px;
            background-color: var(--octopus-theme-title-bar-background, var(--arc-surface-muted));
            border-bottom: 1px solid var(--octopus-theme-workspace-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .octopus-right-toprow {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: var(--octopus-top-row-height, 40px);
            min-height: 40px;
            padding: 0 6px 0 10px;
            gap: 6px;
            background-color: var(--octopus-theme-panel-background, var(--arc-surface-muted));
            border-bottom: 1px solid var(--octopus-theme-panel-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .octopus-right-content {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            overflow: hidden;
        }

        .octopus-right-content .octo-bots-right-panel {
            width: 100%;
            flex: 1;
            border-left: none;
            background-color: transparent;
        }

        .octopus-trust-banner {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 4px 10px;
            background-color: var(--arc-warning-subtle);
            border-top: 1px solid var(--arc-warning);
            color: var(--arc-foreground);
            font-size: 12px;
            flex-shrink: 0;
        }

        .octopus-budget-banner {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 4px 10px;
            background-color: var(--arc-danger-subtle);
            border-top: 1px solid var(--arc-danger);
            color: var(--arc-danger);
            font-size: 12px;
            flex-shrink: 0;
        }

        .octopus-settings-back-btn {
            width: 100%;
            justify-content: flex-start;
            gap: 8px;
        }

        .octopus-sidebar-host {
            display: flex;
            flex-direction: row;
            height: 100%;
            flex-shrink: 0;
            background-color: var(--octopus-theme-side-bar-background, var(--arc-surface-muted));
            border-right: 1px solid var(--octopus-theme-side-bar-border, var(--arc-border-subtle));
        }

        .octopus-right-host {
            display: flex;
            flex-direction: column;
            width: 268px;
            min-width: 210px;
            height: 100%;
            flex-shrink: 0;
            background-color: var(--octopus-theme-panel-background, var(--arc-surface-muted));
            border-left: 1px solid var(--octopus-theme-panel-border, var(--arc-border-subtle));
            overflow: hidden;
        }

        .octopus-sidebar-panel {
            display: flex;
            flex-direction: column;
            width: 248px;
            min-width: 196px;
            height: 100%;
            padding: 8px;
            gap: 6px;
            background-color: var(--octopus-theme-side-bar-background, var(--arc-surface-muted));
            overflow: hidden;
        }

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

        .octopus-rail-chip {
            position: relative;
            display: flex;
            align-items: center;
            justify-content: center;
            width: 34px;
            height: 34px;
            border-radius: 9px;
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
            cursor: pointer;
            flex-shrink: 0;
        }

        .octopus-rail-chip.round {
            border-radius: 999px;
        }

        .octopus-rail-chip.active {
            border: 2px solid var(--arc-accent);
        }

        .octopus-rail-group-capsule {
            display: flex;
            flex-direction: column;
            align-items: center;
            padding: 3px;
            gap: 4px;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octopus-status-dot {
            width: 7px;
            height: 7px;
            border-radius: 999px;
            flex-shrink: 0;
        }

        .octopus-status-dot.online { background-color: var(--arc-success); }
        .octopus-status-dot.working { background-color: var(--arc-accent); }
        .octopus-status-dot.waiting { background-color: var(--arc-warning); }
        .octopus-status-dot.danger { background-color: var(--arc-danger); }
        .octopus-status-dot.offline { background-color: var(--arc-text-muted); }

        .octopus-status-filter-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 2px;
            padding: 2px;
            border-radius: var(--arc-radius-control, 6px);
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octopus-status-filter-pill {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            flex: 1;
            gap: 4px;
            padding: 3px 6px;
            border-radius: 5px;
            font-size: var(--arc-type-xs, 11px);
            color: var(--arc-text-secondary);
            cursor: pointer;
        }

        .octopus-status-filter-pill.active {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            font-weight: 600;
        }

        .octopus-session-row {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 5px 8px;
            border-radius: var(--octopus-theme-row-corner-radius, 6px);
            cursor: pointer;
            color: var(--arc-text-secondary);
        }

        .octopus-session-row:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
        }

        .octopus-session-row.selected {
            background-color: var(--octopus-theme-list-active-background, var(--arc-accent-subtle));
            color: var(--octopus-theme-list-active-foreground, var(--arc-foreground));
        }

        .octopus-session-row.waiting {
            background-color: var(--arc-warning-subtle);
        }

        .octopus-workspace-host {
            position: relative;
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            background-color: var(--octopus-theme-workspace-background, var(--arc-background));
        }

        .octopus-workspace-strip {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: 32px;
            padding: 0 8px;
            gap: 6px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octopus-workspace-dock {
            flex: 1;
            min-width: 0;
            min-height: 0;
            display: flex;
            flex-direction: column;
        }

        .octopus-statusbar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: 24px;
            padding: 0 10px;
            font-size: 11px;
            background-color: var(--octopus-theme-status-bar-background, var(--arc-surface-muted));
            color: var(--octopus-theme-status-bar-foreground, var(--arc-text-secondary));
            border-top: 1px solid var(--octopus-theme-status-bar-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .octopus-modal-scrim {
            position: absolute;
            top: 0;
            right: 0;
            bottom: 0;
            left: 0;
            z-index: 60;
            display: flex;
            align-items: flex-start;
            justify-content: center;
            padding-top: 64px;
            background-color: var(--octopus-scrim-medium, #00000078);
        }

        .octopus-modal-scrim.centered {
            align-items: center;
            padding-top: 0;
        }

        .octopus-modal-card {
            display: flex;
            flex-direction: column;
            width: 560px;
            max-width: 92%;
            max-height: 82%;
            border-radius: var(--arc-radius-panel, 10px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            overflow: hidden;
        }

        .octopus-qj-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 7px 10px;
            gap: 8px;
            border-radius: 7px;
            cursor: pointer;
        }

        .octopus-qj-row:hover {
            background-color: var(--arc-surface-muted);
        }

        .octopus-qj-row.selected {
            background-color: var(--arc-accent-subtle);
        }

        .octopus-detached-capsule {
            position: relative;
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 6px 12px;
            border-radius: 24px;
            background-color: var(--octopus-theme-side-bar-background, var(--arc-surface));
            border: 1px solid var(--arc-border);
            width: 100%;
            height: 100%;
        }

        .octopus-detached-capsule.waiting {
            border-color: var(--arc-warning);
        }

        .octopus-detached-capsule.working {
            border-color: var(--arc-accent);
        }

        .octopus-resize-grip-n { position: absolute; top: 0; left: 6px; right: 6px; height: 6px; z-index: 80; }
        .octopus-resize-grip-s { position: absolute; bottom: 0; left: 6px; right: 6px; height: 6px; z-index: 80; }
        .octopus-resize-grip-w { position: absolute; top: 6px; bottom: 6px; left: 0; width: 6px; z-index: 80; }
        .octopus-resize-grip-e { position: absolute; top: 6px; bottom: 6px; right: 0; width: 6px; z-index: 80; }
        .octopus-resize-grip-nw { position: absolute; top: 0; left: 0; width: 6px; height: 6px; z-index: 81; }
        .octopus-resize-grip-ne { position: absolute; top: 0; right: 0; width: 6px; height: 6px; z-index: 81; }
        .octopus-resize-grip-sw { position: absolute; bottom: 0; left: 0; width: 6px; height: 6px; z-index: 81; }
        .octopus-resize-grip-se { position: absolute; bottom: 0; right: 0; width: 6px; height: 6px; z-index: 81; }
        """;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
