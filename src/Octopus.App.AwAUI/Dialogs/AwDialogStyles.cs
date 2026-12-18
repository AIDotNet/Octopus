using AwAUI.UI;

namespace Octopus.App.AwAUI.Dialogs;

/// <summary>Registers Arc-aligned static CSS styles for core modal dialogs.</summary>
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
            padding: 18px 20px;
            gap: 14px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 20px 56px #00000048;
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            overflow-y: auto;
            box-sizing: border-box;
        }

        .octo-dialog-body {
            display: flex;
            flex-direction: column;
            gap: 12px;
            width: 100%;
            outline: none;
        }

        .octo-dialog-header {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            justify-content: space-between;
            gap: 12px;
        }

        .octo-dialog-header-main {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            gap: 10px;
            flex: 1;
            min-width: 0;
        }

        .octo-dialog-icon {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 32px;
            height: 32px;
            border-radius: var(--arc-radius-control, 8px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-accent-strong);
            flex-shrink: 0;
        }

        .octo-dialog-icon.danger {
            background-color: var(--arc-danger-subtle);
            border-color: var(--arc-danger);
            color: var(--arc-danger);
        }

        .octo-dialog-title-stack {
            display: flex;
            flex-direction: column;
            gap: 3px;
            flex: 1;
            min-width: 0;
        }

        .octo-dialog-title {
            font-size: 15px;
            font-weight: 600;
            color: var(--arc-foreground);
            line-height: 1.35;
        }

        .octo-dialog-desc {
            font-size: 12px;
            color: var(--arc-text-secondary);
            line-height: 1.45;
        }

        .octo-dialog-field {
            display: flex;
            flex-direction: column;
            gap: 5px;
            min-width: 0;
        }

        .octo-dialog-label {
            font-size: 11.5px;
            font-weight: 600;
            color: var(--arc-text-secondary);
        }

        .octo-dialog-input {
            padding: 7px 10px;
            border-radius: var(--arc-radius-control, 7px);
            border: 1px solid var(--arc-border);
            background-color: var(--arc-surface);
            color: var(--arc-foreground);
            font-size: 13px;
            box-sizing: border-box;
        }

        .octo-dialog-input:focus {
            border-color: var(--arc-accent);
        }

        .octo-dialog-input-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            width: 100%;
            min-width: 0;
        }

        .octo-dialog-toggle {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 7px 10px;
            border-radius: var(--arc-radius-control, 7px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            cursor: pointer;
        }

        .octo-dialog-toggle:hover {
            border-color: var(--arc-border);
        }

        .octo-dialog-preview {
            display: flex;
            flex-direction: column;
            gap: 3px;
            padding: 9px 11px;
            border-radius: var(--arc-radius-control, 7px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-dialog-error {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 7px 10px;
            border-radius: var(--arc-radius-control, 7px);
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
            padding-top: 12px;
            border-top: 1px solid var(--arc-border-subtle);
            margin-top: 2px;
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
