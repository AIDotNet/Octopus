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
            background-color: var(--octopus-theme-workspace-background, var(--arc-background));
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            font-size: var(--arc-type-base);
        }

        .octo-bots-sidebar {
            display: flex;
            flex-direction: column;
            width: 268px;
            flex-shrink: 0;
            min-height: 0;
            background-color: var(--arc-surface-muted);
            border-right: 1px solid var(--arc-border-subtle);
        }

        .octo-bots-sidebar-header {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 12px 10px 8px 10px;
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .octo-bots-tree {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 8px;
            gap: 4px;
        }

        .octo-bot-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 6px 8px;
            border-radius: var(--arc-radius-control, 6px);
            cursor: pointer;
            color: var(--arc-text-secondary);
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

        .octo-bot-avatar {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 26px;
            height: 26px;
            border-radius: 7px;
            color: #FFFFFF;
            font-weight: 700;
            font-size: 12px;
            flex-shrink: 0;
        }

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
            padding: 10px 16px;
            background-color: var(--arc-surface);
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .octo-bots-right-panel {
            display: flex;
            flex-direction: column;
            width: 310px;
            flex-shrink: 0;
            min-height: 0;
            background-color: var(--arc-surface);
            border-left: 1px solid var(--arc-border-subtle);
            overflow-y: auto;
            padding: 12px;
            gap: 12px;
        }

        .octo-bot-chat-stream {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 16px;
            gap: 12px;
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
            padding: 12px 16px;
            border-top: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
        }

        .octo-calendar-grid {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 14px 16px;
            gap: 12px;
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

        .octo-bot-dialog-card {
            display: flex;
            flex-direction: column;
            gap: 14px;
            padding: 18px;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            width: 540px;
            max-width: 94vw;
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
