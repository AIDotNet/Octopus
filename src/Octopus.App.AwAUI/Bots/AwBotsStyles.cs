using AwAUI.UI;

namespace Octopus.App.AwAUI.Bots;

/// <summary>Registers Arc-aligned static CSS for the Octopus Bots ecosystem, Calendar, Groups, and Channels.</summary>
public static class AwBotsStyles
{
    public const string SourceName = "octopus:bots/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-bots-workspace {
            display: flex;
            flex-direction: row;
            width: 100%;
            height: 100%;
            min-height: 0;
            min-width: 0;
            background-color: var(--octopus-theme-workspace-background, var(--arc-background));
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            font-size: var(--arc-type-base);
        }

        /* ==================== Left Bot Sidebar (1:1 BotPanelView) ==================== */
        .octo-bots-sidebar {
            display: flex;
            flex-direction: column;
            width: 244px;
            min-width: 220px;
            max-width: 260px;
            flex-shrink: 0;
            min-height: 0;
            background-color: var(--arc-surface-muted);
            border-right: 1px solid var(--arc-border-subtle);
            position: relative;
        }

        .octo-bots-sidebar-header {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 8px 8px 6px 10px;
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-bots-header-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 6px;
            min-height: 26px;
        }

        .octo-bots-header-title-wrap {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            min-width: 0;
        }

        .octo-bots-header-title {
            font-size: 13px;
            font-weight: 600;
            color: var(--arc-foreground);
        }

        .octo-bots-header-count {
            font-size: 11px;
            color: var(--arc-text-muted);
            padding: 0 5px;
            border-radius: 999px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-bots-icon-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 24px;
            height: 24px;
            border-radius: 6px;
            color: var(--arc-text-secondary);
            background-color: transparent;
            cursor: pointer;
            flex-shrink: 0;
        }

        .octo-bots-icon-btn:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octo-bots-icon-btn.active {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
        }

        .octo-bots-plus-menu {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 4px;
            margin-top: 4px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
        }

        .octo-bots-menu-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 6px 8px;
            border-radius: 6px;
            font-size: 12px;
            color: var(--arc-foreground);
            cursor: pointer;
        }

        .octo-bots-menu-item:hover {
            background-color: var(--arc-surface-muted);
        }

        .octo-bots-menu-item.danger {
            color: var(--arc-danger);
        }

        .octo-bots-menu-sep {
            height: 1px;
            margin: 3px 6px;
            background-color: var(--arc-border-subtle);
        }

        .octo-bots-host-pills {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
        }

        .octo-bots-host-pill {
            display: inline-flex;
            align-items: center;
            padding: 2px 8px;
            border-radius: 999px;
            font-size: 11px;
            color: var(--arc-text-secondary);
            background-color: transparent;
            border: 1px solid var(--arc-border-subtle);
            cursor: pointer;
        }

        .octo-bots-host-pill:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octo-bots-host-pill.selected {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-accent);
            color: var(--arc-accent-strong);
            font-weight: 600;
        }

        .octo-bots-tree {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 6px;
            gap: 2px;
        }

        .octo-bots-section-caption {
            font-size: 11px;
            font-weight: 600;
            color: var(--arc-text-muted);
            padding: 6px 6px 2px 6px;
        }

        .octo-bots-category-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            height: 26px;
            padding: 0 6px;
            border-radius: 6px;
            cursor: pointer;
            color: var(--arc-text-muted);
            font-size: 11px;
            font-weight: 600;
        }

        .octo-bots-category-row:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octo-bot-node {
            display: flex;
            flex-direction: column;
            gap: 1px;
            margin-bottom: 2px;
        }

        .octo-bot-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 7px;
            min-height: 30px;
            padding: 3px 6px;
            border-radius: 6px;
            cursor: pointer;
            color: var(--arc-text-secondary);
            font-size: 12.5px;
        }

        .octo-bot-row:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octo-bot-row.selected {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            font-weight: 600;
        }

        .octo-bot-row-hover-action {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 5px;
            color: var(--arc-text-muted);
            opacity: 0;
            cursor: pointer;
            flex-shrink: 0;
        }

        .octo-bot-row:hover .octo-bot-row-hover-action,
        .octo-bot-row.selected .octo-bot-row-hover-action {
            opacity: 1;
        }

        .octo-bot-row-hover-action:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        /* 24x24 Bot avatar with 7px status indicator dot */
        .octo-bot-avatar-wrap {
            position: relative;
            width: 24px;
            height: 24px;
            flex-shrink: 0;
        }

        .octo-bot-avatar {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 24px;
            height: 24px;
            border-radius: 999px;
            color: #FFFFFF;
            font-weight: 700;
            font-size: 11px;
            flex-shrink: 0;
        }

        .octo-bot-avatar-sm {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 6px;
            color: #FFFFFF;
            font-weight: 700;
            font-size: 10px;
            flex-shrink: 0;
        }

        .octo-bot-status-dot {
            position: absolute;
            right: -1px;
            bottom: -1px;
            width: 7px;
            height: 7px;
            border-radius: 999px;
            border: 1.5px solid var(--arc-surface-muted);
            background-color: var(--arc-text-muted);
        }

        .octo-bot-status-dot.running {
            background-color: var(--arc-success, #16A34A);
        }

        .octo-bot-status-dot.paused {
            background-color: var(--arc-warning, #D97706);
        }

        .octo-bot-status-dot.remote {
            background-color: var(--arc-accent, #3B82F6);
        }

        .octo-bot-status-dot.idle {
            background-color: var(--arc-text-muted);
        }

        /* 2x2 Mini Member Avatar Cluster for Bot Groups (24x24 rounded box) */
        .octo-group-avatar-cluster {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            justify-content: center;
            width: 24px;
            height: 24px;
            padding: 1px;
            gap: 1px;
            border-radius: 6px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            overflow: hidden;
            flex-shrink: 0;
        }

        .octo-group-avatar-tile {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 9px;
            height: 9px;
            border-radius: 2.5px;
            color: #FFFFFF;
            font-size: 6.5px;
            font-weight: 700;
        }

        .octo-group-avatar-tile-single {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 4.5px;
            color: #FFFFFF;
            font-size: 10px;
            font-weight: 700;
        }

        /* Indented child chats / threads with hairline guide rail */
        .octo-bot-children-rail {
            display: flex;
            flex-direction: column;
            gap: 1px;
            margin-left: 15px;
            padding-left: 7px;
            border-left: 1px solid var(--arc-border-subtle);
        }

        .octo-bot-child-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            min-height: 27px;
            padding: 3px 6px;
            border-radius: 6px;
            cursor: pointer;
            font-size: 12px;
            color: var(--arc-text-secondary);
        }

        .octo-bot-child-row:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octo-bot-child-row.selected {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            font-weight: 600;
        }

        .octo-bot-child-icon {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 18px;
            height: 18px;
            border-radius: 5px;
            background-color: var(--arc-border-subtle);
            color: var(--arc-text-secondary);
            flex-shrink: 0;
        }

        .octo-bot-child-row:hover .octo-bot-row-hover-action {
            opacity: 1;
        }

        .octo-bot-pip {
            width: 6px;
            height: 6px;
            border-radius: 999px;
            flex-shrink: 0;
        }

        .octo-bot-pip.accent {
            background-color: var(--arc-accent);
        }

        .octo-bot-pip.warning {
            background-color: var(--arc-warning, #D97706);
        }

        .octo-bot-pip.success {
            background-color: var(--arc-success, #16A34A);
        }

        .octo-bot-pip.muted {
            background-color: var(--arc-text-muted);
        }

        .octo-bot-inline-tag {
            font-size: 10px;
            padding: 1px 5px;
            border-radius: 4px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-muted);
            flex-shrink: 0;
        }

        .octo-bot-inline-tag.remote {
            background-color: var(--arc-accent-subtle);
            border-color: transparent;
            color: var(--arc-accent-strong);
        }

        .octo-bots-sidebar-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            text-align: center;
            gap: 8px;
            padding: 20px 12px;
            margin: 8px 4px;
            border-radius: 10px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-bots-empty-icon-box {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 34px;
            height: 34px;
            border-radius: 9px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
        }

        .octo-bots-sidebar-footer {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 6px;
            border-top: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        /* ==================== Center Area & Top Bar ==================== */
        .octo-bots-center {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
        }

        .octo-bots-topbar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            min-height: 40px;
            padding: 6px 14px;
            background-color: var(--arc-surface);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-bots-workspace-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            justify-content: center;
            flex: 1;
            min-height: 0;
            padding: 32px;
            gap: 12px;
            text-align: center;
        }

        /* ==================== Right Panel (1:1 BotRightPanelView) ==================== */
        .octo-bots-right-panel {
            display: flex;
            flex-direction: column;
            width: 316px;
            flex-shrink: 0;
            min-height: 0;
            background-color: var(--arc-surface);
            border-left: 1px solid var(--arc-border-subtle);
        }

        .octo-bots-right-top {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            min-height: 40px;
            padding: 5px 10px;
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-bots-right-scroll {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 12px;
            gap: 12px;
        }

        .octo-bots-identity-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 10px;
            position: relative;
        }

        /* 44x44 clickable circular avatar with hover pencil overlay */
        .octo-bot-avatar-lg-wrap {
            position: relative;
            width: 44px;
            height: 44px;
            flex-shrink: 0;
            cursor: pointer;
        }

        .octo-bot-avatar-lg {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 44px;
            height: 44px;
            border-radius: 999px;
            color: #FFFFFF;
            font-weight: 700;
            font-size: 17px;
            overflow: hidden;
            position: relative;
        }

        .octo-avatar-edit-overlay {
            position: absolute;
            inset: 0;
            display: flex;
            align-items: center;
            justify-content: center;
            border-radius: 999px;
            background-color: var(--octopus-scrim-medium, #00000070);
            color: #FFFFFF;
            opacity: 0;
        }

        .octo-bot-avatar-lg-wrap:hover .octo-avatar-edit-overlay {
            opacity: 1;
        }

        .octo-bot-status-dot-lg {
            position: absolute;
            right: 0;
            bottom: 0;
            width: 11px;
            height: 11px;
            border-radius: 999px;
            border: 2px solid var(--arc-surface);
            background-color: var(--arc-text-muted);
        }

        .octo-bot-status-dot-lg.running {
            background-color: var(--arc-success, #16A34A);
        }

        .octo-bot-status-dot-lg.paused {
            background-color: var(--arc-warning, #D97706);
        }

        .octo-bot-status-dot-lg.remote {
            background-color: var(--arc-accent, #3B82F6);
        }

        .octo-bot-card {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 11px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-bot-card-surface {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 11px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-bot-group-box {
            display: flex;
            flex-direction: column;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            overflow: hidden;
        }

        .octo-bot-group-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 8px 10px;
            border-bottom: 1px solid var(--arc-border-subtle);
            font-size: 12px;
        }

        .octo-bot-group-row:last-child {
            border-bottom-width: 0;
        }

        .octo-bot-group-row.clickable {
            cursor: pointer;
        }

        .octo-bot-group-row.clickable:hover {
            background-color: var(--arc-surface);
        }

        .octo-bot-status-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            padding: 2px 7px;
            border-radius: 999px;
            font-size: 10.5px;
            color: var(--arc-text-secondary);
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-bot-file-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 7px 9px;
            border-radius: 6px;
            cursor: pointer;
            font-size: 12px;
            color: var(--arc-foreground);
        }

        .octo-bot-file-row:hover {
            background-color: var(--arc-surface-muted);
        }

        .octo-bot-chat-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 7px 8px;
            border-radius: 6px;
            cursor: pointer;
            color: var(--arc-foreground);
        }

        .octo-bot-chat-row:hover {
            background-color: var(--arc-surface-muted);
        }

        .octo-bot-chat-row.selected {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
        }

        .octo-bot-chat-row:hover .octo-bot-row-hover-action {
            opacity: 1;
        }

        .octo-bot-right-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            justify-content: center;
            text-align: center;
            gap: 8px;
            padding: 28px 16px;
            flex: 1;
            min-height: 0;
        }

        /* ==================== Chat Stream & Composer ==================== */
        .octo-bot-chat-stream {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 16px;
            gap: 10px;
        }

        .octo-bot-bubble {
            display: flex;
            flex-direction: column;
            gap: 4px;
            padding: 10px 12px;
            border-radius: 10px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            max-width: 82%;
        }

        .octo-bot-bubble.user {
            align-self: flex-end;
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-accent);
        }

        .octo-bot-composer {
            display: flex;
            flex-direction: row;
            align-items: flex-end;
            gap: 8px;
            padding: 10px 14px;
            border-top: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
            flex-shrink: 0;
        }

        /* ==================== Calendar & Catalog ==================== */
        .octo-calendar-grid {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 14px 16px;
            gap: 10px;
        }

        .octo-calendar-week-cols {
            display: flex;
            flex-direction: row;
            gap: 8px;
            width: 100%;
        }

        .octo-calendar-day-col {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 96px;
            padding: 8px;
            gap: 6px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-timeline-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 9px 12px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            border-left: 4px solid var(--arc-accent);
            cursor: pointer;
        }

        .octo-timeline-bar.selected {
            border-color: var(--arc-accent);
            background-color: var(--arc-accent-subtle);
        }

        .octo-connector-catalog-shell {
            display: flex;
            flex-direction: row;
            gap: 14px;
            width: 100%;
            height: 100%;
            min-height: 0;
        }

        .octo-connector-cat-rail {
            display: flex;
            flex-direction: column;
            width: 176px;
            flex-shrink: 0;
            gap: 2px;
            padding-right: 10px;
            border-right: 1px solid var(--arc-border-subtle);
            overflow-y: auto;
        }

        .octo-connector-list-col {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            gap: 10px;
        }

        .octo-bot-dialog-card {
            display: flex;
            flex-direction: column;
            gap: 12px;
            padding: 18px;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            width: 520px;
            max-width: 94vw;
            max-height: 88vh;
            overflow-y: auto;
        }
        """;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.Register(Css, SourceName);
        }
    }
}
