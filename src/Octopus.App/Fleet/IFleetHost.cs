namespace Octopus.App.Fleet;

/// <summary>What the workbench needs from the running app. Methods that can fail return the reason, or null when they worked.</summary>
public interface IFleetHost
{
    /// <summary>Something <see cref="ReadFleet"/> reports may have changed. Raised on any thread, and often.</summary>
    event EventHandler? FleetChanged;

    /// <summary>Production dispatches that wait for the user's answer.</summary>
    int WaitingDispatches { get; }

    /// <summary>Call on the UI thread.</summary>
    FleetSnapshot ReadFleet();

    /// <summary>Asks connected machines for their load, their quota and their unfetched work. Never connects one.</summary>
    Task PollFleetAsync(CancellationToken cancellationToken);

    Task<string?> DispatchAsync(FleetDispatch dispatch, CancellationToken cancellationToken);

    Task<string?> FetchWorkAsync(FleetTask task);

    Task<string?> MergeWorkAsync(FleetTask task);

    Task CleanWorkAsync(FleetTask task);

    Task<IReadOnlyList<FleetApproval>> ReadApprovalsAsync(FleetTask task, CancellationToken cancellationToken);

    Task<string?> AnswerApprovalAsync(FleetTask task, FleetApproval approval, bool allow);

    Task ReconnectDeviceAsync(FleetDevice device);

    void SetDeviceAllowed(FleetDevice device, bool allowed);

    /// <summary>Runs one command on an SSH host, as the user of the SSH configuration. Nobody can type into it while it runs.</summary>
    Task<FleetCommandResult> RunCommandAsync(FleetDevice device, string command, CancellationToken cancellationToken);

    /// <summary>Agents that can work here but are not installed on the machine.</summary>
    IReadOnlyList<FleetInstallable> ReadInstallable(FleetDevice device);

    /// <summary>The command that would install an agent on this computer, or null when none works here.</summary>
    Task<string?> PlanInstallAsync(string agentId);

    /// <summary>Installs an agent on this computer; the settings show the progress. Other machines have no message for that.</summary>
    Task<string?> InstallAgentAsync(string agentId);

    void CopyText(string text);

    void OpenSession(string itemId);

    Task OpenProjectAsync(string projectId);

    Task OpenTerminalAsync(string projectId);

    Task StartAgentAsync(string projectId, string agentId);

    /// <summary>Copies the repository of a project of this computer to a machine that lacks it.</summary>
    Task<string?> SendProjectAsync(string projectId, FleetDevice device);

    /// <summary>Opens an agent tab prepared to model a new look or room.</summary>
    Task MakeAssetAsync(string kind, string? deviceName);

    Task<string?> ExportAssetAsync(Core.Fleet.FleetAsset asset);
}
