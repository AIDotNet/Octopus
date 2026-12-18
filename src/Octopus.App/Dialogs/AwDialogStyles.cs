using AwAUI.UI;

namespace Octopus.App.Dialogs;

/// <summary>Registers Arc-aligned static CSS styles for core modal dialogs (1:1 parity with Avalonia dialogs 09l–09r).</summary>
public static class AwDialogStyles
{
    public const string SourceName = "octopus:dialogs/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-dialog-card {
            display: flex;
            flex-direction: column;
            width: 480px;
            max-width: 92vw;
            max-height: 86vh;
            padding: 0;
            gap: 0;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            box-shadow: 0 24px 64px rgba(0, 0, 0, 0.56);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            overflow-y: auto;
            box-sizing: border-box;
            animation: octopus-popover-in 120ms ease-out;
        }

        .octo-dialog-card.compact {
            width: 430px;
        }

        .octo-dialog-card.wide {
            width: 540px;
        }

        .octo-dialog-body {
            display: flex;
            flex-direction: column;
            width: 100%;
            outline: none;
            box-sizing: border-box;
        }

        .octo-dialog-header {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            justify-content: space-between;
            gap: 12px;
            padding: 18px 20px 14px 20px;
            border-bottom: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-dialog-header-main {
            display: flex;
            flex-direction: column;
            gap: 4px;
            flex: 1;
            min-width: 0;
        }

        .octo-dialog-title {
            font-size: 16px;
            font-weight: 600;
            color: var(--arc-foreground);
            line-height: 1.35;
        }

        .octo-dialog-desc {
            font-size: 12px;
            color: var(--arc-text-secondary);
            line-height: 1.45;
        }

        .octo-dialog-close-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 28px;
            height: 28px;
            border-radius: 7px;
            border: 1px solid var(--arc-border-subtle);
            background-color: transparent;
            color: var(--arc-text-secondary);
            cursor: pointer;
            flex-shrink: 0;
            box-sizing: border-box;
            transition: background-color 120ms ease, color 120ms ease, border-color 120ms ease;
        }

        .octo-dialog-close-btn:hover {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-border);
            color: var(--arc-foreground);
        }

        .octo-dialog-content {
            display: flex;
            flex-direction: column;
            gap: 14px;
            padding: 18px 20px 16px 20px;
            box-sizing: border-box;
        }

        .octo-dialog-field {
            display: flex;
            flex-direction: column;
            gap: 6px;
            min-width: 0;
            width: 100%;
            box-sizing: border-box;
        }

        .octo-dialog-label {
            font-size: 12px;
            font-weight: 500;
            color: var(--arc-foreground);
        }

        .octo-dialog-hint {
            font-size: 11px;
            color: var(--arc-text-muted);
            line-height: 1.4;
        }

        .octo-dialog-input {
            width: 100%;
            padding: 8px 11px;
            border-radius: 7px;
            border: 1px solid var(--arc-border);
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-size: 13px;
            outline: none;
            box-sizing: border-box;
            transition: border-color 120ms ease;
        }

        .octo-dialog-input:focus {
            border-color: var(--arc-foreground);
        }

        .octo-dialog-input-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            width: 100%;
            min-width: 0;
        }

        .octo-dialog-segmented {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            padding: 2px;
            gap: 2px;
            border-radius: 7px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-dialog-segment-btn {
            padding: 4px 10px;
            border-radius: 5px;
            font-size: 11.5px;
            font-weight: 500;
            color: var(--arc-text-secondary);
            background-color: transparent;
            cursor: pointer;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .octo-dialog-segment-btn:hover {
            color: var(--arc-foreground);
        }

        .octo-dialog-segment-btn.active {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            font-weight: 600;
        }

        .octo-dialog-toggle {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 8px 11px;
            border-radius: 7px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            cursor: pointer;
            box-sizing: border-box;
        }

        .octo-dialog-toggle:hover {
            border-color: var(--arc-border);
        }

        .octo-dialog-preview {
            display: flex;
            flex-direction: column;
            gap: 4px;
            padding: 10px 12px;
            border-radius: 8px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-dialog-error {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 8px 11px;
            border-radius: 7px;
            background-color: var(--arc-danger-subtle);
            border: 1px solid var(--arc-danger);
            color: var(--arc-danger);
            font-size: 12px;
        }

        .octo-dialog-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: flex-end;
            gap: 8px;
            padding: 12px 20px 18px 20px;
            box-sizing: border-box;
        }

        .octo-dialog-btn-cancel {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            height: 32px;
            padding: 0 14px;
            border-radius: 7px;
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-size: 12.5px;
            font-weight: 500;
            cursor: pointer;
            box-sizing: border-box;
            transition: background-color 120ms ease, border-color 120ms ease;
        }

        .octo-dialog-btn-cancel:hover {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-border);
        }

        .octo-dialog-btn-primary {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            height: 32px;
            padding: 0 16px;
            border-radius: 7px;
            border: 1px solid transparent;
            background-color: var(--arc-foreground);
            color: var(--arc-background);
            font-size: 12.5px;
            font-weight: 600;
            cursor: pointer;
            box-sizing: border-box;
            transition: opacity 120ms ease;
        }

        .octo-dialog-btn-primary:hover {
            opacity: 0.9;
        }

        .octo-dialog-btn-primary.disabled {
            opacity: 0.45;
            cursor: default;
        }

        .octo-dialog-btn-danger {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            height: 32px;
            padding: 0 16px;
            border-radius: 7px;
            border: 1px solid rgba(239, 68, 68, 0.38);
            background-color: var(--arc-danger-subtle);
            color: var(--arc-danger);
            font-size: 12.5px;
            font-weight: 600;
            cursor: pointer;
            box-sizing: border-box;
            transition: background-color 120ms ease, border-color 120ms ease;
        }

        .octo-dialog-btn-danger:hover {
            border-color: var(--arc-danger);
        }

        /* Project / Device Appearance Dialog (09p) */
        .octo-appearance-preview-tile {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 56px;
            height: 56px;
            border-radius: 10px;
            overflow: hidden;
            flex-shrink: 0;
        }

        .octo-appearance-preview-tile.round {
            border-radius: 999px;
        }

        .octo-appearance-swatch-ring {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 30px;
            height: 30px;
            padding: 2px;
            border-radius: 8px;
            border: 2px solid transparent;
            cursor: pointer;
            box-sizing: border-box;
        }

        .octo-appearance-swatch-ring.selected {
            border-color: var(--arc-foreground);
        }

        .octo-appearance-swatch {
            width: 22px;
            height: 22px;
            border-radius: 5px;
        }

        .octo-appearance-cat-pill {
            padding: 3px 8px;
            border-radius: 6px;
            font-size: 11.5px;
            font-weight: 500;
            color: var(--arc-text-secondary);
            background-color: transparent;
            cursor: pointer;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .octo-appearance-cat-pill:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .octo-appearance-cat-pill.active {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            font-weight: 600;
        }

        .octo-appearance-icon-grid {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 4px;
            max-height: 184px;
            overflow-y: auto;
            padding: 2px 0;
        }

        .octo-appearance-icon-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 32px;
            height: 32px;
            border-radius: 7px;
            border: 1px solid transparent;
            background-color: transparent;
            color: var(--arc-text-secondary);
            cursor: pointer;
            box-sizing: border-box;
            transition: background-color 120ms ease, border-color 120ms ease, color 120ms ease;
        }

        .octo-appearance-icon-btn:hover {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
        }

        .octo-appearance-icon-btn.selected {
            background-color: var(--arc-surface-muted);
            border-color: var(--arc-foreground);
            color: var(--arc-foreground);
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
