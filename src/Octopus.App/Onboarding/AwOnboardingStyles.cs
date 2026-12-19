using AwAUI.UI;

namespace Octopus.App.Onboarding;

/// <summary>Payload emitted when the user finishes onboarding and launches their first agent session.</summary>
public sealed record AwOnboardingLaunchRequest(
    string? ProjectId,
    string ProjectPath,
    string ProjectName,
    string AgentId,
    string? BackendRef);

/// <summary>Registers Arc-aligned static CSS for the 4-step Octopus First-Run Onboarding Wizard.</summary>
public static class AwOnboardingStyles
{
    public const string SourceName = "octopus:onboarding/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-onboarding-root {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            min-height: 0;
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
        }

        .octo-onboarding-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 14px 24px;
            border-bottom: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
        }

        .octo-onboarding-body {
            display: flex;
            flex-direction: column;
            align-items: center;
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            padding: 28px 24px;
            gap: 20px;
        }

        .octo-onboarding-card {
            display: flex;
            flex-direction: column;
            gap: 16px;
            width: 100%;
            max-width: 720px;
            padding: 24px;
            border-radius: 16px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-onboarding-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 14px 24px;
            border-top: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-surface);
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
