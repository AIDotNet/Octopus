using AwAUI.UI;

namespace Octopus.App.AwAUI.AgentGui;

/// <summary>
/// Registers Arc-aligned CSS styles for the AgentGui workbench, timeline, ActivityTray (commit 314d7392),
/// composer, mention picker, engine picker, permission segmented bar, stepped pill slider, task list,
/// queued prompts tray, and remote conversation shell.
/// </summary>
public static class AwAgentGuiStyles
{
    public const string SourceName = "octopus:agentgui/styles.css";

    private static int s_registered;

    public static string Css => """
        .aw-agent-tab {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            min-width: 0;
            min-height: 0;
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            position: relative;
        }

        .aw-agent-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            height: var(--octopus-agent-gui-header-height, 38px);
            min-height: 36px;
            padding: 0 12px;
            background-color: var(--arc-background);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .aw-agent-header-left {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            min-width: 0;
            flex: 1;
            overflow: hidden;
        }

        .aw-agent-header-title {
            font-size: var(--arc-type-sm);
            font-weight: 600;
            color: var(--arc-foreground);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .aw-header-branch-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 20px;
            padding: 0 7px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-secondary);
            font-size: 11px;
            font-family: var(--arc-font-mono);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            max-width: 180px;
            flex-shrink: 1;
        }

        .aw-agent-header-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex-shrink: 0;
        }

        .aw-header-capsule {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 2px;
            height: 26px;
            padding: 2px;
            border-radius: 999px;
            background-color: var(--octopus-theme-capsule-background, var(--arc-surface));
            border: 1px solid var(--octopus-theme-capsule-border, var(--arc-border-subtle));
            flex-shrink: 0;
        }

        .aw-header-capsule-sep {
            width: 1px;
            height: 12px;
            margin: 0 2px;
            background-color: var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .aw-header-icon-btn {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            gap: 4px;
            height: 22px;
            min-width: 22px;
            padding: 0 6px;
            border-radius: 999px;
            border: 0;
            background-color: transparent;
            color: var(--arc-text-secondary);
            font-size: 11px;
            font-weight: 500;
            cursor: pointer;
            white-space: nowrap;
            flex-shrink: 0;
        }

        .aw-header-icon-btn:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .aw-parent-crumb {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 22px;
            padding: 0 7px;
            border-radius: 6px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-secondary);
            font-size: 11px;
            cursor: pointer;
        }

        .aw-acp-pill {
            display: inline-flex;
            align-items: center;
            padding: 1px 6px;
            border-radius: 4px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-accent-strong);
            font-size: 10px;
            font-weight: 600;
        }

        .aw-remote-host-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 20px;
            padding: 0 6px;
            border-radius: 5px;
            border: 1px solid var(--arc-border);
            font-size: 10.5px;
            font-weight: 600;
            cursor: pointer;
        }

        .aw-remote-host-pill.cloud {
            background-color: var(--octopus-cloud-subtle);
            border-color: var(--octopus-cloud-border);
            color: var(--octopus-cloud-foreground);
        }

        .aw-remote-host-pill.peer {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-border);
            color: var(--arc-accent-strong);
        }

        .aw-remote-lifecycle-strip {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 6px 12px;
            border-bottom: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
            flex-shrink: 0;
        }

        .aw-remote-lifecycle-strip.cloud {
            background-color: var(--octopus-cloud-strip-background);
            border-bottom-color: var(--octopus-cloud-strip-border);
        }

        .aw-agent-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            justify-content: center;
            flex: 1;
            min-height: 0;
            padding: 32px 20px 20px 20px;
            gap: 10px;
        }

        .aw-empty-logo-ring {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 54px;
            height: 54px;
            border-radius: 14px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            box-shadow: 0 4px 16px rgba(0, 0, 0, 0.08);
            flex-shrink: 0;
        }

        .aw-agent-empty-chips {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            justify-content: center;
            gap: 8px;
            max-width: 680px;
        }

        .aw-prompt-chip {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 6px 12px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs);
            font-weight: 500;
            cursor: pointer;
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .aw-prompt-chip:hover {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .aw-agent-body {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            position: relative;
            overflow: hidden;
        }

        .aw-agent-timeline {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            position: relative;
            overflow: hidden;
        }

        .aw-timeline-scroll {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 14px 18px;
        }

        .aw-timeline-item {
            display: flex;
            flex-direction: column;
            gap: 6px;
            width: 100%;
            max-width: 860px;
            margin: 0 auto;
            padding: 6px 0;
        }

        .aw-user-bubble {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 10px 14px;
            border-radius: 12px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .aw-assistant-block {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 4px 2px;
        }

        .aw-msg-hover-actions {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 2px;
            opacity: 0.45;
            transition: opacity 120ms ease;
        }

        .aw-user-bubble:hover .aw-msg-hover-actions,
        .aw-assistant-block:hover .aw-msg-hover-actions {
            opacity: 1;
        }

        .aw-mention-inline {
            display: inline-flex;
            align-items: center;
            padding: 0 5px;
            margin: 0 1px;
            border-radius: 4px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            font-weight: 600;
            font-size: var(--arc-type-xs);
        }

        .aw-thinking-card {
            display: flex;
            flex-direction: column;
            gap: 4px;
            padding: 6px 10px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            border-left: 2px solid var(--arc-accent);
        }

        .aw-tool-card {
            display: flex;
            flex-direction: column;
            gap: 4px;
            padding: 6px 10px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            transition: border-color 120ms ease;
        }

        .aw-tool-card:hover {
            border-color: var(--arc-border);
        }

        .aw-tool-card.failed {
            border-color: var(--octopus-danger-tint-border);
            background-color: var(--octopus-danger-tint-background);
        }

        .aw-tool-output {
            padding: 8px 10px;
            border-radius: 6px;
            background-color: var(--octopus-console-background);
            border: 1px solid var(--octopus-console-border);
            color: var(--octopus-console-foreground);
            font-family: var(--arc-font-mono);
            font-size: 11.5px;
            white-space: pre-wrap;
        }

        .aw-diff-box {
            display: flex;
            flex-direction: column;
            border-radius: 6px;
            border: 1px solid var(--arc-border-subtle);
            overflow: hidden;
            font-family: var(--arc-font-mono);
            font-size: 11.5px;
        }

        .aw-diff-line {
            padding: 1px 8px;
            white-space: pre;
        }

        .aw-diff-line.add {
            background-color: var(--octopus-success-tint-background);
            color: var(--arc-success);
        }

        .aw-diff-line.remove {
            background-color: var(--octopus-danger-tint-background);
            color: var(--arc-danger);
        }

        .aw-approval-card {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 11px 14px;
            border-radius: 10px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            border-left: 3px solid var(--arc-accent);
        }

        .aw-approval-card.url {
            border-color: var(--octopus-warning-tint-border);
            border-left: 3px solid var(--arc-warning);
            background-color: var(--octopus-warning-tint-background);
        }

        .aw-jump-bottom {
            position: absolute;
            right: 18px;
            bottom: 12px;
            z-index: 10;
        }

        /* Docked bottom trays + composer */
        .aw-agent-dock {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 0 14px 12px 14px;
            width: 100%;
            max-width: 908px;
            margin: 0 auto;
            flex-shrink: 0;
        }

        /* Unified ActivityTray (1:1 commit 314d7392) — compact 1-line docked header above Composer, bounded scroll body */
        .aw-activity-tray {
            display: flex;
            flex-direction: column;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            border-radius: 9px;
            overflow: hidden;
            flex-shrink: 0;
        }

        .aw-activity-tray.muted {
            border-color: var(--arc-border-subtle);
            opacity: 0.84;
        }

        .aw-activity-tray.muted:hover {
            border-color: var(--arc-border);
            opacity: 1;
        }

        .aw-activity-tray.failed {
            border-color: var(--octopus-danger-tint-border);
        }

        .aw-activity-tray-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 6px;
            height: 30px;
            min-height: 30px;
            padding: 0 10px;
            background-color: var(--arc-surface-muted);
        }

        .aw-activity-tray-body {
            display: flex;
            flex-direction: column;
            max-height: 220px;
            overflow-y: auto;
        }

        .aw-activity-row {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            justify-content: space-between;
            gap: 8px;
            padding: 6px 9px;
            border-top: 1px solid var(--arc-border-subtle);
        }

        .aw-activity-row:hover {
            background-color: var(--arc-surface-muted);
        }

        .aw-activity-row.failed {
            background-color: var(--octopus-danger-tint-background);
        }

        .aw-activity-row.muted {
            opacity: 0.82;
        }

        .aw-activity-row.muted:hover {
            opacity: 1;
        }

        .aw-bg-activity-badge {
            display: inline-flex;
            align-items: center;
            padding: 1px 6px;
            border-radius: 4px;
            font-size: 10px;
            font-weight: 600;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            flex-shrink: 0;
        }

        .aw-bg-activity-badge.completed {
            background-color: var(--octopus-success-tint-background);
            color: var(--arc-success);
        }

        .aw-bg-activity-badge.failed {
            background-color: var(--octopus-danger-tint-background);
            border: 1px solid var(--octopus-danger-tint-border);
            color: var(--arc-danger);
        }

        .aw-bg-activity-badge.stopped {
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-muted);
        }

        /* Task List */
        .aw-task-list {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 5px 6px 6px 6px;
        }

        .aw-task-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 7px;
            padding: 4px 6px;
            border-radius: 6px;
        }

        .aw-task-rail {
            width: 2.5px;
            height: 16px;
            border-radius: 2px;
            background-color: var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .aw-task-rail.active {
            background-color: var(--arc-accent-strong);
        }

        .aw-task-rail.done {
            background-color: var(--arc-success);
        }

        .aw-task-rail.failed {
            background-color: var(--arc-danger);
        }

        /* Queued Prompts Tray */
        .aw-queue-tray {
            display: flex;
            flex-direction: column;
            border-radius: 9px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            overflow: hidden;
        }

        .aw-queue-tray.paused {
            border-color: var(--octopus-warning-tint-border);
        }

        .aw-queue-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 4px 6px;
            border-radius: 6px;
        }

        .aw-queue-item:hover {
            background-color: var(--arc-surface-muted);
        }

        .aw-queue-index {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 18px;
            height: 18px;
            border-radius: 4px;
            background-color: var(--arc-surface-muted);
            font-family: var(--arc-font-mono);
            font-size: 10.5px;
            font-weight: 600;
            flex-shrink: 0;
        }

        .aw-queue-index.next {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
        }

        /* Composer */
        .aw-composer-wrap {
            display: flex;
            flex-direction: column;
            gap: 5px;
            position: relative;
        }

        .aw-composer-card {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 12px 8px 12px;
            border-radius: var(--octopus-theme-composer-radius, 12px);
            background-color: var(--octopus-theme-composer-background, var(--arc-surface));
            border: 1px solid var(--octopus-theme-composer-border, var(--arc-border));
            box-shadow: 0 2px 10px rgba(0, 0, 0, 0.06);
            transition: border-color 150ms ease, box-shadow 150ms ease;
        }

        .aw-composer-card:focus-within {
            border-color: var(--octopus-theme-composer-focus-border, var(--arc-accent));
            box-shadow: 0 0 0 2px var(--arc-accent-subtle);
        }

        .aw-composer-context-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 22px;
            padding: 0 7px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-muted);
            font-size: 10.5px;
            font-family: var(--arc-font-mono);
            white-space: nowrap;
            flex-shrink: 0;
        }

        .aw-composer-toolbar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            flex-wrap: wrap;
        }

        .aw-composer-toolbar-left {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex-wrap: wrap;
            flex: 1;
        }

        .aw-composer-toolbar-right {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-shrink: 0;
        }

        .aw-composer-chip {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 24px;
            padding: 0 8px;
            border-radius: 6px;
            background-color: transparent;
            border: 1px solid transparent;
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs);
            font-weight: 500;
            cursor: pointer;
        }

        .aw-composer-chip:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .aw-composer-chip.active {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-border-subtle);
            color: var(--arc-accent-strong);
        }

        .aw-composer-chip.danger {
            background-color: var(--octopus-danger-tint-background);
            border-color: var(--octopus-danger-tint-border);
            color: var(--arc-danger);
        }

        .aw-voice-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 4px 10px;
            border-radius: 999px;
            background-color: var(--octopus-danger-tint-background);
            border: 1px solid var(--octopus-danger-tint-border);
            color: var(--arc-danger);
            font-size: var(--arc-type-xs);
            font-weight: 600;
        }

        /* Attachment Thumbnail Card */
        .aw-attachment-thumb {
            position: relative;
            width: 58px;
            height: 58px;
            border-radius: 6px;
            overflow: hidden;
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface-muted);
            display: flex;
            align-items: center;
            justify-content: center;
            flex-shrink: 0;
        }

        .aw-attachment-thumb-caption {
            position: absolute;
            left: 0;
            right: 0;
            bottom: 0;
            padding: 1px 3px;
            background-color: var(--octopus-scrim-strong);
            color: #FFFFFF;
            font-size: 9px;
            overflow: hidden;
        }

        /* Mention Picker */
        .aw-mention-card {
            display: flex;
            flex-direction: column;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            border-radius: 10px;
            overflow: hidden;
        }

        .aw-mention-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 6px 10px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .aw-mention-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 5px 8px;
            border-radius: 7px;
            border: 1px solid transparent;
            cursor: pointer;
        }

        .aw-mention-row:hover {
            background-color: var(--arc-surface-muted);
        }

        .aw-mention-row.selected {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-border-subtle);
        }

        .aw-mention-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 4px 10px;
            background-color: var(--arc-surface-muted);
            border-top: 1px solid var(--arc-border-subtle);
            font-size: 10px;
            color: var(--arc-text-muted);
        }

        /* Permission Segmented Panel */
        .aw-perm-track {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 3px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            gap: 4px;
        }

        .aw-perm-stop {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 34px;
            height: 34px;
            border-radius: 999px;
            background-color: transparent;
            border: 1.5px solid transparent;
            color: var(--arc-text-muted);
            cursor: pointer;
        }

        .aw-perm-stop:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .aw-perm-stop.selected {
            background-color: var(--octopus-permission-thumb-background);
            border-color: var(--arc-accent-strong);
            color: var(--arc-accent-strong);
        }

        .aw-perm-stop.selected.danger {
            border-color: var(--arc-danger);
            color: var(--arc-danger);
        }

        /* Stepped Pill Slider */
        .aw-stepped-slider {
            display: flex;
            flex-direction: column;
            gap: 6px;
            width: 100%;
        }

        .aw-stepped-slider-track {
            position: relative;
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: 24px;
            padding: 0 4px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .aw-stepped-slider-track.max-afterburner {
            border-color: var(--octopus-brand-accent);
        }

        .aw-stepped-slider-dot {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 999px;
            cursor: pointer;
            position: relative;
            z-index: 2;
        }

        .aw-stepped-slider-dot.active {
            background-color: var(--octopus-permission-thumb-background);
            border: 2px solid var(--arc-accent-strong);
        }

        .aw-stepped-slider-dot.active.max-afterburner {
            border-color: var(--octopus-brand-accent);
        }

        .aw-stepped-slider-labels {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 4px;
        }

        /* Engine Picker */
        .aw-engine-picker {
            display: flex;
            flex-direction: column;
            gap: 8px;
            width: 360px;
            padding: 8px;
        }

        .aw-engine-tabs {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex-wrap: wrap;
        }

        .aw-engine-tab {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 32px;
            height: 32px;
            border-radius: 8px;
            border: 1px solid transparent;
            cursor: pointer;
        }

        .aw-engine-tab:hover {
            background-color: var(--octopus-engine-row-hover-bg);
        }

        .aw-engine-tab.selected {
            background-color: var(--octopus-engine-tab-selected-bg);
            border-color: var(--octopus-engine-tab-selected-border);
        }

        /* Script Preview Modal */
        .aw-script-modal-scrim {
            position: absolute;
            top: 0;
            left: 0;
            right: 0;
            bottom: 0;
            background-color: var(--octopus-scrim-medium);
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 24px;
            z-index: 40;
        }

        .aw-script-modal {
            display: flex;
            flex-direction: column;
            width: 720px;
            max-width: 100%;
            max-height: 540px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            border-radius: 12px;
            overflow: hidden;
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
