using Octopus.Agents;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Settings;

/// <summary>What happened when the user clicked an install button.</summary>
/// <param name="Cancelled">The user declined the confirmation or closed the terminal: say nothing.</param>
/// <param name="Succeeded">The command reported success (or the user closed the terminal with Done): rescan to be sure.</param>
/// <param name="NeedsAdmin">It failed for lack of rights: offer "Install as administrator".</param>
/// <param name="Error">One line for the row when it failed; null otherwise.</param>
internal sealed record InstallOutcome(bool Cancelled, bool Succeeded, bool NeedsAdmin, string? Error);

/// <summary>What happened when an agent install was run and the machine scanned again (see <see cref="InstallFlow.InstallAgentAsync"/>).</summary>
/// <param name="Cancelled">The user declined or closed the terminal: say nothing.</param>
/// <param name="Installed">The scan now finds the agent.</param>
/// <param name="NeedsAdmin">It failed for lack of rights: offer "Install as administrator".</param>
/// <param name="Error">One line to show when it failed; null otherwise.</param>
internal sealed record AgentInstallAttempt(bool Cancelled, bool Installed, bool NeedsAdmin, string? Error);

/// <summary>What happened when an installed agent was updated and rescanned (see <see cref="InstallFlow.UpgradeAgentAsync"/>).</summary>
internal sealed record AgentUpgradeAttempt(
    bool Cancelled,
    bool Succeeded,
    bool NeedsAdmin,
    string? PreviousVersion,
    string? NewVersion,
    bool AdapterCacheCleared,
    string? Error);

/// <summary>
/// The install button of the Agents and Language server pages. Asks first (showing the exact command), then runs it:
/// in the background when no rights are needed; through UAC on Windows when they are; in an embedded terminal on
/// macOS/Linux for <c>sudo</c> (so the user types the password there, never into Octopus) and for install scripts
/// (which may call sudo or ask questions themselves).
/// </summary>
internal sealed class InstallFlow(
    IAgentInstaller installer,
    IDialogService? dialogs,
    ITerminalLaunchPlanner? launchPlanner,
    ISettingsStore settings)
{
    private bool CanUseTerminal => dialogs is not null && launchPlanner is not null;

    /// <param name="name">Shown in the dialogs ("Install Codex?").</param>
    /// <param name="asAdmin">The user clicked "Install as administrator" after a permission failure.</param>
    public Task<InstallOutcome> RunAsync(string name, AgentInstallPlan plan, bool asAdmin) =>
        RunCoreAsync(name, plan, asAdmin, isUpgrade: false, extraNote: null);

    private async Task<InstallOutcome> RunCoreAsync(
        string name, AgentInstallPlan plan, bool asAdmin, bool isUpgrade, string? extraNote,
        bool reviewed = false, Func<Task<bool>>? validate = null, CancellationToken cancellationToken = default)
    {
        var elevate = asAdmin || plan.Elevation == InstallElevation.Required;
        var inTerminal = !installer.CanElevateInBackground && (elevate || plan.IsScript) && CanUseTerminal;

        if (elevate && !installer.CanElevateInBackground && !CanUseTerminal)
        {
            // No way to ask for the password here: tell the user what to run themselves.
            return new InstallOutcome(false, false, true,
                AppLangResources.Format(AppLangResourceKind.SettingsInstallRunWithSudo, installer.BuildTerminalCommand(plan, elevated: true).Arguments[^1]));
        }

        var shownCommand = inTerminal ? installer.BuildTerminalCommand(plan, elevate).Arguments[^1] : plan.CommandLine;
        if (dialogs is not null && !reviewed)
        {
            var description = (elevate, inTerminal, plan.IsScript) switch
            {
                (true, true, _) => AppLangResources.Format(AppLangResourceKind.SettingsInstallSudoDescription, shownCommand),
                (true, false, _) => AppLangResources.Format(AppLangResourceKind.SettingsInstallUacDescription, shownCommand),
                (false, true, true) => AppLangResources.Format(AppLangResourceKind.SettingsInstallScriptTerminalDescription, shownCommand),
                (false, false, true) => AppLangResources.Format(AppLangResourceKind.SettingsInstallAgentScriptDescription, shownCommand),
                _ when plan.Elevation == InstallElevation.Possible =>
                    AppLangResources.Format(AppLangResourceKind.SettingsInstallMayPromptDescription, shownCommand),
                _ => AppLangResources.Format(AppLangResourceKind.SettingsInstallAgentDescription, shownCommand),
            };
            if (!string.IsNullOrWhiteSpace(extraNote))
            {
                description = description + "\n\n" + extraNote;
            }
            var title = AppLangResources.Format(
                isUpgrade ? AppLangResourceKind.SettingsUpdateAgentTitle : AppLangResourceKind.SettingsInstallAgentTitle,
                name);
            var confirmButton = AppLangResources.Get(isUpgrade
                ? (elevate ? AppLangResourceKind.SettingsUpdateAsAdmin : AppLangResourceKind.SettingsUpdateAgent)
                : (elevate ? AppLangResourceKind.SettingsInstallAsAdmin : AppLangResourceKind.SettingsInstallAgent));
            var confirmed = await dialogs.ConfirmAsync(title, description, confirmButton);
            if (!confirmed) return new InstallOutcome(true, false, false, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (validate is not null && !await validate())
        {
            return new InstallOutcome(false, false, false, AppLangResources.Get(AppLangResourceKind.AgentCliUpdateChanged));
        }

        if (inTerminal)
        {
            var command = installer.BuildTerminalCommand(plan, elevate);
            var spec = launchPlanner!.PlanAgent(command, null, settings.Current.Terminal.Shell);
            var done = await dialogs!.RunAccountLoginAsync(
                AppLangResources.Format(
                    isUpgrade ? AppLangResourceKind.SettingsUpdateTerminalTitle : AppLangResourceKind.SettingsInstallTerminalTitle,
                    name),
                AppLangResources.Get(elevate
                    ? AppLangResourceKind.SettingsInstallTerminalSudoHint
                    : AppLangResourceKind.SettingsInstallTerminalHint),
                spec,
                autoCloseOnSuccess: true);
            return done ? new InstallOutcome(false, true, false, null) : new InstallOutcome(true, false, false, null);
        }

        var result = elevate
            ? await installer.InstallElevatedAsync(plan, cancellationToken)
            : await installer.InstallAsync(plan, cancellationToken);
        if (result.Succeeded) return new InstallOutcome(false, true, false, null);
        var needsAdmin = result.NeedsAdmin && !elevate;
        var error = needsAdmin
            ? AppLangResources.Get(AppLangResourceKind.SettingsInstallNeedsAdmin)
            : AppLangResources.Format(
                isUpgrade ? AppLangResourceKind.SettingsUpdateAgentFailed : AppLangResourceKind.SettingsInstallAgentFailed,
                LastLine(result.Output));
        return new InstallOutcome(false, false, needsAdmin, error);
    }

    /// <summary>
    /// Installs an agent (asking first, see <see cref="RunAsync"/>), then scans so the agent shows as installed. Shared by
    /// the Agents settings page and the first-run guide. Never throws for a failing installer.
    /// </summary>
    public async Task<AgentInstallAttempt> InstallAgentAsync(
        string agentId, string name, AgentInstallPlan plan, bool asAdmin, IAgentScanner scanner, Func<bool>? isCancelled = null)
    {
        try
        {
            var outcome = await RunAsync(name, plan, asAdmin);
            if (outcome.Cancelled || isCancelled?.Invoke() == true) return new AgentInstallAttempt(true, false, false, null);
            if (!outcome.Succeeded) return new AgentInstallAttempt(false, false, outcome.NeedsAdmin, outcome.Error);
            await scanner.ScanAsync();
            if (isCancelled?.Invoke() == true) return new AgentInstallAttempt(true, false, false, null);
            return scanner.Find(agentId) is null
                ? new AgentInstallAttempt(false, false, false, AppLangResources.Get(AppLangResourceKind.SettingsInstallAgentNotFound))
                : new AgentInstallAttempt(false, true, false, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AgentInstallAttempt(false, false, false, AppLangResources.Format(AppLangResourceKind.SettingsInstallAgentFailed, ex.Message));
        }
    }

    /// <summary>
    /// Updates an already-installed agent without disrupting active sessions, optionally clears its cached ACP adapter
    /// so new GUI sessions fetch a matching adapter, and rescans to refresh the detected version.
    /// </summary>
    public async Task<AgentUpgradeAttempt> UpgradeAgentAsync(
        string agentId,
        string name,
        string? previousVersion,
        AgentInstallPlan plan,
        bool asAdmin,
        bool usesAcpAdapter,
        IAgentScanner scanner,
        Func<bool>? clearAdapterCache = null,
        string? expectedPath = null,
        string? targetVersion = null,
        bool reviewed = false,
        Func<Task<bool>>? validate = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var note = AppLangResources.Get(usesAcpAdapter
                ? AppLangResourceKind.SettingsUpdateSessionsAndAdapterNote
                : AppLangResourceKind.SettingsUpdateSessionsNote);
            var outcome = await RunCoreAsync(name, plan, asAdmin, isUpgrade: true, extraNote: note, reviewed, validate, cancellationToken);
            if (outcome.Cancelled)
            {
                return new AgentUpgradeAttempt(true, false, false, previousVersion, null, false, null);
            }
            if (!outcome.Succeeded)
            {
                return new AgentUpgradeAttempt(false, false, outcome.NeedsAdmin, previousVersion, null, false, outcome.Error);
            }
            var scan = await Task.Run(() => scanner.ScanForUpgradeAsync(agentId, cancellationToken), cancellationToken);
            var updated = scan.Installations.FirstOrDefault(item => string.Equals(item.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
            var version = expectedPath is null || updated?.Path == expectedPath ? updated?.Version : null;
            var error = AgentUpgradePlanner.GetVerificationFailure(previousVersion, version, targetVersion) switch
            {
                AgentUpgradeVerification.VersionUnavailable => AppLangResources.Get(AppLangResourceKind.AgentCliUpdateVersionUnavailable),
                AgentUpgradeVerification.NoIncrease => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateNoIncrease, previousVersion),
                AgentUpgradeVerification.BelowTarget => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateBelowTarget, version, targetVersion),
                _ => null,
            };
            if (error is not null)
            {
                return new AgentUpgradeAttempt(false, false, false, previousVersion, version, false, error);
            }
            var adapterCleared = clearAdapterCache is not null && await Task.Run(clearAdapterCache, cancellationToken);
            return new AgentUpgradeAttempt(false, true, false, previousVersion, version, adapterCleared, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AgentUpgradeAttempt(true, false, false, previousVersion, null, false, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Agent CLI update failed for {0} ({1}).", agentId, ex.GetType().Name);
            return new AgentUpgradeAttempt(false, false, false, previousVersion, null, false,
                AppLangResources.Format(AppLangResourceKind.SettingsUpdateAgentFailed, LastLine(ex.Message)));
        }
    }

    internal static string LastLine(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "" : lines[^1];
    }
}
