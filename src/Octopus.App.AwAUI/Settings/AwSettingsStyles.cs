using AwAUI.UI;

namespace Octopus.App.AwAUI.Settings;

/// <summary>
/// Registers Arc-aligned static CSS styles for Octopus Settings Center pages, rows, groups, cards,
/// and modals. Registered lazily on first access so it never requires touching <c>OctopusAwApplication.cs</c>.
/// </summary>
public static class AwSettingsStyles
{
    public const string SourceName = "octopus:settings/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-settings-shell {
            display: flex;
            flex-direction: row;
            width: 100%;
            height: 100%;
            min-width: 0;
            min-height: 0;
            overflow: hidden;
            background-color: var(--octopus-theme-settings-background, var(--arc-background));
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            font-size: var(--arc-type-base);
        }

        .octo-settings-sidebar {
            display: flex;
            flex-direction: column;
            width: var(--octopus-settings-nav-width, 220px);
            min-width: 220px;
            flex-shrink: 0;
            min-height: 0;
            overflow: hidden;
            background-color: var(--octopus-theme-settings-sidebar-background, var(--arc-surface-muted));
            border-right: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-settings-sidebar-header {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 10px 8px 10px;
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-settings-nav-scroll {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            overflow-x: hidden;
            padding: 8px 8px 16px 8px;
            gap: 10px;
        }

        .octo-settings-nav-group {
            display: flex;
            flex-direction: column;
            gap: 2px;
        }

        .octo-settings-nav-group-header {
            font-size: 11px;
            font-weight: 600;
            color: var(--arc-text-muted);
            padding: 4px 8px 2px 8px;
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .octo-settings-nav-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            min-height: 30px;
            padding: 5px 9px;
            border-radius: 7px;
            color: var(--arc-text-secondary);
            background-color: transparent;
            cursor: pointer;
            font-size: var(--arc-type-sm);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .octo-settings-nav-item:hover {
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
        }

        .octo-settings-nav-item.active {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            font-weight: 600;
        }

        .octo-settings-device-card {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 7px 8px;
            border-radius: 10px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            cursor: pointer;
        }

        .octo-settings-device-card:hover {
            background-color: var(--arc-surface-raised);
        }

        .octo-settings-main {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            overflow: hidden;
        }

        .octo-settings-context-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 9px 22px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-settings-content-scroll {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            overflow-y: auto;
            overflow-x: hidden;
        }

        .octo-settings-content-inner {
            display: flex;
            flex-direction: column;
            width: 100%;
            max-width: 760px;
            margin: 0 auto;
            padding: 24px 28px 44px 28px;
            gap: 18px;
            box-sizing: border-box;
        }

        .octo-settings-page {
            display: flex;
            flex-direction: column;
            gap: 16px;
            width: 100%;
            min-width: 0;
            min-height: 0;
        }

        .octo-settings-empty {
            display: flex;
            flex-direction: column;
            align-items: center;
            justify-content: center;
            text-align: center;
            gap: 8px;
            padding: 26px 18px;
            color: var(--arc-text-secondary);
        }

        .octo-settings-page-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 12px;
        }

        .octo-settings-title-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
        }

        .octo-settings-title {
            font-size: var(--arc-type-xl);
            font-weight: 600;
            color: var(--arc-foreground);
        }

        .octo-settings-subtitle {
            font-size: var(--arc-type-sm);
            color: var(--arc-text-secondary);
        }

        .octo-settings-group {
            display: flex;
            flex-direction: column;
            gap: 6px;
            width: 100%;
        }

        .octo-settings-group-header {
            font-size: var(--arc-type-xs);
            font-weight: 600;
            color: var(--arc-text-secondary);
            padding-left: 2px;
        }

        .octo-settings-group-body {
            display: flex;
            flex-direction: column;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 8px);
            overflow: hidden;
        }

        .octo-settings-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            min-height: 44px;
            gap: 16px;
            padding: 10px 14px;
            border-bottom: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-settings-row:last-child {
            border-bottom-width: 0;
        }

        .octo-settings-row-info {
            display: flex;
            flex-direction: column;
            gap: 2px;
            flex: 1;
            min-width: 0;
        }

        .octo-settings-row-title {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            font-size: var(--arc-type-sm);
            font-weight: 500;
            color: var(--arc-foreground);
        }

        .octo-settings-row-desc {
            font-size: var(--arc-type-xs);
            color: var(--arc-text-secondary);
        }

        .octo-settings-row-control {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            flex-shrink: 0;
        }

        .octo-settings-card {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding: 14px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 8px);
        }

        .octo-settings-card-muted {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding: 14px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 8px);
        }

        .octo-settings-swatch-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            flex-wrap: wrap;
        }

        .octo-settings-swatch {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 30px;
            height: 30px;
            border-radius: 999px;
            border: 2px solid transparent;
            cursor: pointer;
            padding: 2px;
        }

        .octo-settings-swatch.selected {
            border-color: var(--arc-foreground);
        }

        .octo-settings-swatch-dot {
            width: 20px;
            height: 20px;
            border-radius: 999px;
        }

        .octo-settings-option-grid {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 8px;
        }

        .octo-settings-option-card {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            gap: 10px;
            padding: 10px 12px;
            min-width: 220px;
            flex: 1;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 8px);
            cursor: pointer;
        }

        .octo-settings-option-card.selected {
            border-color: var(--arc-accent);
            background-color: var(--arc-accent-subtle);
        }

        .octo-settings-mono {
            font-family: var(--arc-font-mono);
            font-size: var(--arc-type-xs);
            color: var(--arc-text-secondary);
        }

        .octo-settings-help-tip {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 18px;
            height: 18px;
            border-radius: 999px;
            color: var(--arc-text-muted);
            cursor: pointer;
        }

        .octo-settings-help-tip:hover {
            color: var(--arc-foreground);
            background-color: var(--arc-surface-muted);
        }

        .octo-settings-modal-backdrop {
            position: fixed;
            inset: 0;
            display: flex;
            align-items: center;
            justify-content: center;
            background-color: var(--octopus-scrim-medium, #00000078);
            z-index: 900;
        }

        .octo-settings-modal {
            display: flex;
            flex-direction: column;
            gap: 14px;
            width: 480px;
            max-width: 92vw;
            max-height: 86vh;
            overflow-y: auto;
            padding: 20px;
            border-radius: 14px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-settings-dialog-surface {
            max-height: 86vh;
            overflow-y: auto;
            border-radius: 14px;
            box-sizing: border-box;
        }

        .octo-row-between {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
        }

        .octo-row-inline {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
        }

        .octo-col {
            display: flex;
            flex-direction: column;
            gap: 6px;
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
