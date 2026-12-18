using AwAUI.UI;

namespace Octopus.App.AwAUI.Account;

/// <summary>Registers Arc-aligned static CSS for Account, Sign-In, Menu, and QR Pairing views.</summary>
public static class AwAccountStyles
{
    public const string SourceName = "octopus:account/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-account-card {
            display: flex;
            flex-direction: column;
            gap: 14px;
            padding: 20px;
            width: 420px;
            max-width: 94vw;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
        }

        .octo-account-menu {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding: 12px;
            width: 280px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .octo-account-qr-panel {
            display: flex;
            flex-direction: column;
            gap: 16px;
            padding: 20px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
        }

        .octo-account-code-box {
            display: flex;
            flex-direction: column;
            align-items: center;
            gap: 8px;
            padding: 16px;
            border-radius: var(--arc-radius-control, 8px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-account-code-digits {
            font-family: var(--arc-font-mono);
            font-size: 26px;
            font-weight: 700;
            letter-spacing: 3px;
            color: var(--arc-foreground);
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
