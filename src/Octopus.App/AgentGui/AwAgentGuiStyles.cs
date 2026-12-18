using AwAUI.UI;

namespace Octopus.App.AgentGui;

/// <summary>
/// Registers Arc-aligned CSS styles for the AgentGui workbench matching the frozen Avalonia reference 1:1:
/// slim Tahoe capsule header, bare empty state, Scheme-C work-cluster timeline, right-aligned user bubbles,
/// dark code blocks, streaming status pill, ActivityTray, frameless composer card with unified split
/// Engine/Model capsule, circular high-contrast Send CTA, composer footer strip, and elevated EnginePickerView.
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

        /* ==================== Slim IDE Conversation Header (01 & 02 PNGs) ==================== */
        .aw-agent-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            height: var(--octopus-agent-gui-header-height, 28px);
            min-height: var(--octopus-agent-gui-header-height, 28px);
            padding: 0 6px 0 10px;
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
            font-size: var(--arc-type-sm, 12.5px);
            font-weight: 600;
            color: var(--arc-foreground);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            max-width: 160px;
            flex-shrink: 0;
        }

        .aw-agent-header-dot {
            font-size: 11.5px;
            color: var(--arc-text-muted);
            opacity: 0.72;
            flex-shrink: 0;
        }

        .aw-agent-header-muted {
            font-size: var(--arc-type-xs, 11.5px);
            color: var(--arc-text-muted);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .aw-agent-header-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-shrink: 0;
        }

        /* Tahoe slim concentric pill capsules in header */
        .aw-header-capsule {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 1px;
            height: 24px;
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
            height: 20px;
            min-width: 20px;
            padding: 0 5px;
            border-radius: 999px;
            border: 0;
            background-color: transparent;
            color: var(--arc-text-secondary);
            font-size: 11px;
            font-weight: 500;
            cursor: pointer;
            white-space: nowrap;
            flex-shrink: 0;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .aw-header-icon-btn.icon-only {
            width: 20px;
            padding: 0;
        }

        .aw-header-icon-btn:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .aw-header-telemetry-chip {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: 20px;
            padding: 0 7px;
            border-radius: 999px;
            color: var(--arc-foreground);
            font-size: 11px;
            font-weight: 500;
            white-space: nowrap;
            cursor: pointer;
            transition: background-color 120ms ease;
        }

        .aw-header-telemetry-chip:hover {
            background-color: var(--arc-surface-muted);
        }

        .aw-header-telemetry-mono {
            font-family: var(--arc-font-mono);
            font-size: 10.5px;
            font-weight: 500;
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
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .aw-parent-crumb:hover {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-accent-strong);
            color: var(--arc-foreground);
        }

        .aw-acp-pill {
            display: inline-flex;
            align-items: center;
            padding: 1px 5px;
            border-radius: 4px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            font-size: 10px;
            font-weight: 600;
            letter-spacing: 0.02em;
            flex-shrink: 0;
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

        /* ==================== Empty State (01-shell-project-files.dark.png) ==================== */
        .aw-agent-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            justify-content: flex-start;
            flex: 1;
            min-height: 0;
            padding: 44px 20px 20px 20px;
            gap: 8px;
            overflow-y: auto;
        }

        .aw-agent-empty-caps {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            justify-content: center;
            gap: 6px;
            margin-top: 2px;
        }

        .aw-agent-cap-pill {
            display: inline-flex;
            align-items: center;
            padding: 2px 9px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-muted);
            font-size: 11px;
            font-weight: 500;
        }

        .aw-agent-empty-chips {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            justify-content: center;
            gap: 8px;
            max-width: 680px;
            margin-top: 6px;
        }

        .aw-prompt-chip {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            padding: 5px 12px;
            border-radius: 6px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs, 12px);
            font-weight: 500;
            cursor: pointer;
            transition: background-color 140ms ease, border-color 140ms ease, color 140ms ease, transform 100ms ease;
        }

        .aw-prompt-chip:hover {
            background-color: var(--arc-surface);
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .aw-prompt-chip:active {
            transform: scale(0.97);
        }

        /* ==================== Timeline & Scheme-C Work Cluster (02, 02b, 02c PNGs) ==================== */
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
            padding: 12px 18px 8px 18px;
        }

        .aw-timeline-item {
            display: flex;
            flex-direction: column;
            gap: 6px;
            width: 100%;
            max-width: 880px;
            margin: 0 auto;
            padding: 4px 0;
        }

        /* Right-aligned compact user turn capsule (02-agent-conversation.dark.png) */
        .aw-user-turn {
            display: flex;
            flex-direction: column;
            align-items: flex-end;
            align-self: flex-end;
            max-width: 640px;
            margin-left: 28px;
            gap: 2px;
        }

        .aw-user-bubble {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 7px 12px;
            border-radius: 9px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .aw-user-turn-actions {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            justify-content: flex-end;
            gap: 2px;
            opacity: 0;
            transition: opacity 140ms ease;
        }

        .aw-user-turn:hover .aw-user-turn-actions {
            opacity: 0.88;
        }

        .aw-assistant-block {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 2px 0 8px 0;
            width: 100%;
        }

        /* Collapsible Work / Tool-Step Group (pure-text, zero heavy card, 02 & 02b PNGs) */
        .aw-work-group {
            display: flex;
            flex-direction: column;
            gap: 3px;
            width: 100%;
        }

        .aw-work-group-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 2px 0;
            cursor: pointer;
            user-select: none;
        }

        .aw-work-group-header-left {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            min-width: 0;
            flex: 1;
            overflow: hidden;
        }

        .aw-work-group-title {
            font-size: 12.5px;
            font-weight: 500;
            color: var(--arc-text-secondary);
            white-space: nowrap;
            flex-shrink: 0;
            transition: color 120ms ease;
        }

        .aw-work-group-header:hover .aw-work-group-title {
            color: var(--arc-foreground);
        }

        .aw-work-group-counts {
            font-size: 12px;
            color: var(--arc-text-muted);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            flex: 1;
            min-width: 0;
            transition: color 120ms ease;
        }

        .aw-work-group-header:hover .aw-work-group-counts {
            color: var(--arc-text-secondary);
        }

        .aw-work-group-header-right {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-shrink: 0;
        }

        .aw-work-group-failed {
            font-size: 12px;
            font-weight: 500;
            color: var(--arc-danger);
            white-space: nowrap;
        }

        .aw-disclosure-chevron {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            color: var(--arc-text-muted);
            opacity: 0.65;
            transform: rotate(0deg);
            transition: transform 150ms ease-out, opacity 120ms ease, color 120ms ease;
        }

        .aw-disclosure-chevron.expanded {
            transform: rotate(180deg);
        }

        .aw-work-group-header:hover .aw-disclosure-chevron {
            opacity: 1;
            color: var(--arc-text-secondary);
        }

        .aw-work-steps-rail {
            display: flex;
            flex-direction: column;
            gap: 2px;
            border-left: 1.5px solid var(--arc-border-subtle);
            margin: 2px 0 4px 2px;
            padding: 1px 0 1px 12px;
        }

        .aw-work-step-row {
            display: flex;
            flex-direction: column;
            gap: 3px;
        }

        .aw-work-step-line {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 2px 0;
            cursor: pointer;
        }

        .aw-work-step-left {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 7px;
            flex: 1;
            min-width: 0;
            overflow: hidden;
        }

        .aw-work-step-mark {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 14px;
            height: 14px;
            flex-shrink: 0;
            color: var(--arc-text-muted);
        }

        .aw-work-step-mark.done {
            color: var(--arc-success);
        }

        .aw-work-step-mark.failed {
            color: var(--arc-danger);
        }

        .aw-work-step-verb {
            font-size: 12px;
            color: var(--arc-text-muted);
            white-space: nowrap;
            flex-shrink: 0;
        }

        .aw-work-step-verb.failed {
            color: var(--arc-danger);
        }

        .aw-work-step-target {
            font-family: var(--arc-font-mono);
            font-size: 11.5px;
            color: var(--arc-text-secondary);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            flex: 1;
            min-width: 0;
        }

        .aw-work-step-target.prose {
            font-family: var(--arc-font-body);
            font-size: 12px;
            color: var(--arc-text-muted);
        }

        .aw-work-step-target.failed {
            color: var(--arc-danger);
        }

        .aw-work-step-line:hover .aw-work-step-target:not(.failed) {
            color: var(--arc-foreground);
        }

        .aw-work-step-right {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-shrink: 0;
        }

        .aw-work-step-copy {
            opacity: 0;
            transition: opacity 120ms ease;
        }

        .aw-work-step-line:hover .aw-work-step-copy {
            opacity: 0.92;
        }

        .aw-tool-detail-rail {
            display: flex;
            flex-direction: column;
            gap: 5px;
            border-left: 1px solid var(--arc-border);
            margin: 2px 0 6px 16px;
            padding: 2px 0 2px 10px;
        }

        /* Assistant bottom action strip (Copy, Copy Markdown/Retry, Fork — 02 PNG) */
        .aw-assistant-actions {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            margin-top: -2px;
            opacity: 0.62;
            transition: opacity 120ms ease;
        }

        .aw-assistant-block:hover .aw-assistant-actions {
            opacity: 1;
        }

        .aw-msg-ghost-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 22px;
            height: 22px;
            border-radius: 5px;
            color: var(--arc-text-muted);
            cursor: pointer;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .aw-msg-ghost-btn:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        /* Streaming waiting status pill (02c-agent-streaming.dark.png) */
        .aw-live-status-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            align-self: flex-start;
            gap: 6px;
            padding: 4px 9px;
            border-radius: 6px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs, 12px);
            margin-top: 2px;
        }

        /* Dark Markdown code block polish (02-agent-conversation.dark.png) */
        [data-slot="timeline-markdown-body"] pre,
        [data-slot="timeline-markdown-body"] .sm-code-block {
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            border-radius: 8px;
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

        .aw-tool-output {
            padding: 8px 10px;
            border-radius: 6px;
            background-color: var(--octopus-console-background, var(--arc-surface));
            border: 1px solid var(--octopus-console-border, var(--arc-border-subtle));
            color: var(--octopus-console-foreground, var(--arc-text-secondary));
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
            padding: 10px 12px;
            border-radius: 8px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            border-left: 2.5px solid var(--arc-warning);
        }

        .aw-approval-card.url {
            border-color: var(--octopus-warning-tint-border);
            border-left: 2.5px solid var(--arc-warning);
            background-color: var(--octopus-warning-tint-background);
        }

        .aw-jump-bottom {
            position: absolute;
            right: 18px;
            bottom: 12px;
            z-index: 10;
        }

        /* ==================== Docked Bottom Trays + Composer (01, 02, 03a PNGs) ==================== */
        .aw-agent-dock {
            display: flex;
            flex-direction: column;
            gap: 5px;
            padding: 4px 12px 6px 12px;
            width: 100%;
            flex-shrink: 0;
            background-color: var(--arc-background);
        }

        /* Unified ActivityTray */
        .aw-activity-tray {
            display: flex;
            flex-direction: column;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            border-radius: 9px;
            overflow: hidden;
            flex-shrink: 0;
            transition: opacity 150ms ease, border-color 150ms ease;
        }

        .aw-activity-tray.muted {
            border-color: var(--arc-border-subtle);
            opacity: 0.78;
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
            padding: 0 9px;
            background-color: var(--arc-surface-muted);
        }

        .aw-activity-dot {
            width: 7px;
            height: 7px;
            border-radius: 999px;
            background-color: var(--arc-success);
            flex-shrink: 0;
        }

        .aw-activity-dot.warning {
            background-color: var(--arc-warning);
        }

        .aw-activity-dot.danger {
            background-color: var(--arc-danger);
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

        /* ==================== Composer Card & Unified Toolbar (01, 02, 03a PNGs) ==================== */
        .aw-composer-wrap {
            display: flex;
            flex-direction: column;
            gap: 4px;
            position: relative;
        }

        .aw-composer-card {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: var(--octopus-agent-gui-composer-padding, 10px 12px 8px 12px);
            border-radius: var(--octopus-theme-composer-corner-radius, 10px);
            background-color: var(--octopus-theme-composer-background, var(--arc-surface));
            border: 1px solid var(--octopus-theme-composer-border, var(--arc-border));
            transition: border-color 160ms ease;
        }

        .aw-composer-card:focus-within {
            border-color: var(--octopus-theme-composer-focus-border, var(--arc-border-strong));
        }

        .aw-composer-input-host {
            display: flex;
            flex-direction: column;
            width: 100%;
        }

        /* Make nested ArcTextarea frameless inside ComposerCard */
        .aw-composer-input-host textarea,
        .aw-composer-input-host .arc-textarea,
        .aw-composer-input-host .arc-textarea-field {
            background-color: transparent;
            border-width: 0;
            box-shadow: none;
            padding: 0 2px 2px 2px;
            font-size: var(--arc-type-sm, 13px);
            line-height: 1.45;
            min-height: var(--octopus-agent-gui-composer-min-height, 42px);
        }

        .aw-composer-toolbar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
        }

        .aw-composer-toolbar-left {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 5px;
            flex-wrap: wrap;
            flex: 1;
            min-width: 0;
        }

        .aw-composer-toolbar-right {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            flex-shrink: 0;
        }

        .aw-composer-icon-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 26px;
            height: 26px;
            border-radius: 999px;
            background-color: transparent;
            color: var(--arc-text-secondary);
            cursor: pointer;
            transition: background-color 120ms ease, color 120ms ease;
            flex-shrink: 0;
        }

        .aw-composer-icon-btn:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        /* Unified Split Engine / Model + Effort Capsule (01, 02, 03a PNGs) */
        .aw-split-model-capsule {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            height: var(--octopus-agent-gui-composer-control-height, 26px);
            padding: 2px;
            border-radius: 999px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            transition: border-color 150ms ease;
            flex-shrink: 0;
        }

        .aw-split-model-capsule:hover,
        .aw-split-model-capsule.open {
            border-color: var(--arc-accent);
        }

        .aw-split-capsule-part {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 5px;
            height: var(--octopus-agent-gui-composer-capsule-inner-height, 22px);
            padding: 0 7px;
            border-radius: 999px;
            background-color: transparent;
            color: var(--arc-foreground);
            font-size: var(--arc-type-xs, 12px);
            font-weight: 600;
            cursor: pointer;
            white-space: nowrap;
            transition: background-color 120ms ease, transform 100ms ease;
        }

        .aw-split-capsule-part:hover,
        .aw-split-capsule-part.open {
            background-color: var(--arc-surface-muted);
        }

        .aw-split-capsule-part:active {
            transform: scale(0.96);
        }

        .aw-split-capsule-sep {
            width: 1px;
            height: 13px;
            margin: 0 1px;
            background-color: var(--arc-border);
            flex-shrink: 0;
        }

        .aw-effort-bars {
            display: inline-flex;
            flex-direction: row;
            align-items: flex-end;
            gap: 2px;
            height: 10px;
        }

        .aw-effort-bar {
            width: 2.5px;
            border-radius: 2px;
            background-color: var(--arc-border-strong);
        }

        .aw-effort-bar.on {
            background-color: var(--arc-accent);
        }

        .aw-composer-chip {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            height: var(--octopus-agent-gui-composer-control-height, 26px);
            padding: 0 8px;
            border-radius: 999px;
            background-color: transparent;
            border: 1px solid transparent;
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs, 12px);
            font-weight: 500;
            cursor: pointer;
            white-space: nowrap;
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease, transform 100ms ease;
        }

        .aw-composer-chip:hover {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .aw-composer-chip:active {
            transform: scale(0.97);
        }

        .aw-composer-chip.active {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-accent-strong);
            color: var(--arc-accent-strong);
        }

        .aw-composer-chip.open {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .aw-composer-chip.danger {
            background-color: var(--octopus-danger-tint-background);
            border-color: var(--octopus-danger-tint-border);
            color: var(--arc-danger);
        }

        .aw-composer-inline-hint {
            font-size: 11px;
            color: var(--arc-text-muted);
            opacity: 0.62;
            white-space: nowrap;
        }

        /* 28x28 Circular high-contrast Send/Stop button (01, 02, 02c, 03a PNGs) */
        .aw-composer-send-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: var(--octopus-agent-gui-composer-send-button-size, 28px);
            height: var(--octopus-agent-gui-composer-send-button-size, 28px);
            border-radius: 999px;
            background-color: var(--arc-foreground);
            color: var(--arc-background);
            cursor: pointer;
            flex-shrink: 0;
            transition: opacity 120ms ease, transform 100ms ease, background-color 120ms ease;
        }

        .aw-composer-send-btn.disabled {
            opacity: 0.42;
            cursor: default;
        }

        .aw-composer-send-btn:not(.disabled):hover {
            opacity: 0.9;
        }

        .aw-composer-send-btn:not(.disabled):active {
            transform: scale(0.94);
        }

        .aw-composer-send-btn.stopping {
            background-color: var(--arc-danger);
            color: #FFFFFF;
            opacity: 1;
        }

        /* Composer Footer Strip (01, 02, 03a PNGs) */
        .aw-composer-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 2px 4px 2px 4px;
            min-height: 18px;
            font-size: 11px;
            color: var(--arc-text-muted);
        }

        .aw-composer-footer-metric {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            padding: 1px 4px;
            margin-left: -4px;
            border-radius: 4px;
            font-family: var(--arc-font-mono);
            font-size: 10.5px;
            color: var(--arc-text-muted);
            cursor: pointer;
        }

        .aw-composer-footer-metric:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .aw-composer-footer-right {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            margin-left: auto;
        }

        .aw-composer-footer-shortcut {
            font-size: 10.5px;
            color: var(--arc-text-muted);
            opacity: 0.56;
            white-space: nowrap;
        }

        .aw-composer-footer-gear {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 20px;
            height: 20px;
            border-radius: 4px;
            color: var(--arc-text-muted);
            opacity: 0.65;
            cursor: pointer;
            transition: opacity 120ms ease, background-color 120ms ease, color 120ms ease;
        }

        .aw-composer-footer-gear:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            opacity: 1;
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
            padding: 6px 8px;
            border-radius: 7px;
            border: 1px solid transparent;
            cursor: pointer;
            transition: background-color 100ms ease;
        }

        .aw-mention-row:hover {
            background-color: var(--octopus-engine-row-hover-bg, var(--arc-surface-muted));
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
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .aw-perm-stop:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .aw-perm-stop.selected {
            background-color: var(--octopus-permission-thumb-background, var(--arc-surface));
            border-color: var(--arc-accent-strong);
            color: var(--arc-accent-strong);
        }

        .aw-perm-stop.selected.danger {
            border-color: var(--arc-danger);
            color: var(--arc-danger);
        }

        /* Stepped Pill Slider (Effort selector with gradient track & white circular thumb) */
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
            height: 22px;
            padding: 0 3px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .aw-stepped-slider-track.sleek {
            height: 18px;
            padding: 0 2px;
        }

        .aw-stepped-slider-track.max-afterburner {
            border-color: var(--octopus-brand-accent, var(--arc-accent-strong));
        }

        .aw-stepped-slider-dot {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 16px;
            height: 16px;
            border-radius: 999px;
            cursor: pointer;
            position: relative;
            z-index: 2;
            transition: transform 120ms ease, background-color 120ms ease;
        }

        .aw-stepped-slider-dot.active {
            background-color: #FFFFFF;
            border: 2px solid var(--arc-accent-strong);
            box-shadow: 0 1px 4px rgba(0, 0, 0, 0.35);
        }

        .aw-stepped-slider-dot.active.max-afterburner {
            border-color: var(--octopus-brand-accent, var(--arc-accent-strong));
        }

        .aw-stepped-slider-labels {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 4px;
        }

        /* ==================== Unified EnginePickerView Popover (03a PNG & EnginePickerView.axaml) ==================== */
        @keyframes aw-engine-pop-in {
            from {
                opacity: 0;
                transform: translateY(4px) scale(0.985);
            }
            to {
                opacity: 1;
                transform: translateY(0) scale(1);
            }
        }

        .aw-engine-picker {
            display: flex;
            flex-direction: column;
            min-width: 388px;
            max-width: 460px;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            box-shadow: 0 10px 28px rgba(0, 0, 0, 0.4);
            overflow: hidden;
            position: relative;
            animation: aw-engine-pop-in 140ms ease-out;
        }

        .aw-engine-search-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 8px 8px 8px 12px;
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .aw-engine-search-host {
            flex: 1;
            min-width: 0;
        }

        .aw-engine-search-host input,
        .aw-engine-search-host .arc-input,
        .aw-engine-search-host .arc-search-field {
            background-color: transparent;
            border-width: 0;
            box-shadow: none;
            font-size: 13px;
        }

        .aw-engine-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            padding: 8px 8px 6px 8px;
        }

        .aw-engine-tabs {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex: 1;
            min-width: 0;
            overflow-x: auto;
        }

        .aw-engine-tab {
            position: relative;
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 34px;
            height: 34px;
            border-radius: 9px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            opacity: 0.82;
            cursor: pointer;
            flex-shrink: 0;
            transition: background-color 120ms ease, border-color 120ms ease, opacity 120ms ease;
        }

        .aw-engine-tab:hover {
            opacity: 1;
            background-color: var(--octopus-engine-row-hover-bg, var(--arc-surface-muted));
            color: var(--arc-foreground);
        }

        .aw-engine-tab.selected {
            opacity: 1;
            background-color: var(--octopus-engine-tab-selected-bg, var(--arc-accent-subtle));
            border-color: var(--octopus-engine-tab-selected-border, var(--arc-accent));
            color: var(--arc-foreground);
        }

        .aw-engine-running-dot {
            position: absolute;
            right: 4px;
            bottom: 4px;
            width: 6px;
            height: 6px;
            border-radius: 999px;
            background-color: var(--arc-success);
            border: 1px solid var(--arc-surface);
        }

        .aw-engine-icon-action {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 30px;
            height: 30px;
            border-radius: 8px;
            color: var(--arc-text-secondary);
            cursor: pointer;
            flex-shrink: 0;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .aw-engine-icon-action:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .aw-engine-model-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 6px 10px;
            border-radius: 8px;
            cursor: pointer;
            transition: background-color 100ms ease;
        }

        .aw-engine-model-row:hover {
            background-color: var(--octopus-engine-row-hover-bg, var(--arc-surface-muted));
        }

        .aw-engine-model-star {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 24px;
            height: 24px;
            border-radius: 6px;
            color: var(--arc-text-muted);
            opacity: 0;
            cursor: pointer;
            transition: opacity 100ms ease, color 100ms ease;
        }

        .aw-engine-model-star.pinned {
            opacity: 0.92;
            color: var(--arc-warning);
        }

        .aw-engine-model-row:hover .aw-engine-model-star {
            opacity: 0.9;
        }

        .aw-engine-model-star:hover {
            opacity: 1;
            color: var(--arc-warning);
        }

        .aw-engine-effort-section {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 12px 9px 12px;
            border-top: 1px solid var(--arc-border-subtle);
        }

        .aw-engine-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 8px 10px;
            border-top: 1px solid var(--arc-border-subtle);
        }

        .aw-engine-footer-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 5px;
            height: 28px;
            padding: 0 9px;
            border-radius: 8px;
            background-color: var(--octopus-engine-footer-pill-bg, var(--arc-surface-muted));
            border: 1px solid var(--octopus-engine-footer-pill-border, var(--arc-border-subtle));
            color: var(--arc-text-secondary);
            font-size: 12px;
            font-weight: 500;
            cursor: pointer;
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .aw-engine-footer-pill:hover {
            background-color: var(--octopus-engine-footer-pill-hover-bg, var(--arc-surface-muted));
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .aw-engine-footer-pill.active {
            background-color: var(--octopus-engine-tab-selected-bg, var(--arc-accent-subtle));
            border-color: var(--octopus-engine-tab-selected-border, var(--arc-accent));
            color: var(--arc-foreground);
        }

        .aw-engine-footer-pill.fast-on {
            background-color: var(--octopus-engine-fast-on-bg, var(--arc-accent-subtle));
            border-color: var(--octopus-engine-fast-on-border, var(--arc-warning));
            color: var(--octopus-engine-fast-on-fg, var(--arc-warning));
        }

        .aw-engine-perm-btn {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            height: 28px;
            padding: 0 9px;
            border-radius: 8px;
            background-color: transparent;
            border: 1px solid transparent;
            color: var(--arc-text-secondary);
            font-size: 12px;
            font-weight: 500;
            cursor: pointer;
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .aw-engine-perm-btn:hover,
        .aw-engine-perm-btn.open {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .aw-engine-perm-btn.danger {
            color: var(--arc-danger);
        }

        .aw-engine-sub-overlay {
            margin: 0 10px 8px 10px;
            padding: 10px 12px;
            border-radius: 10px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 6px 20px rgba(0, 0, 0, 0.35);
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
