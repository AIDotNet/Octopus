using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>A live compact conversation view rented by a task card; disposing detaches it without stopping the session.</summary>
public sealed class FleetTaskSessionHandle(Node view, Action? onDispose = null) : IDisposable
{
    private Action? _onDispose = onDispose;

    public Node View { get; } = view ?? throw new ArgumentNullException(nameof(view));

    public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
}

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

    /// <summary>Models that can be chosen for <paramref name="agentId"/> on <paramref name="deviceKey"/>.</summary>
    FleetAgentModels ReadAgentModels(string deviceKey, string agentId, string? projectId = null);

    /// <summary>Opens the system file picker for task attachments and returns the selected local paths.</summary>
    Task<IReadOnlyList<string>> PickAttachmentsAsync(CancellationToken cancellationToken);

    Task<string?> FetchWorkAsync(FleetTask task);

    Task<string?> MergeWorkAsync(FleetTask task);

    /// <summary>Removes the worktree after asking, or only stops showing work that has none.</summary>
    Task CleanWorkAsync(FleetTask task);

    /// <summary>Rents a live compact conversation view for a task, or null when the task has no embeddable GUI session.</summary>
    FleetTaskSessionHandle? OpenTaskSessionView(FleetTask task);

    /// <summary>What the agent said last, as Markdown; null when that is not known here.</summary>
    Task<string?> ReadOutputAsync(FleetTask task, CancellationToken cancellationToken);

    /// <summary>Gives the agent the next message. It waits its turn while the agent still works.</summary>
    Task<string?> SendFollowUpAsync(FleetTask task, string text);

    Task<IReadOnlyList<FleetApproval>> ReadApprovalsAsync(FleetTask task, CancellationToken cancellationToken);

    Task<string?> AnswerApprovalAsync(FleetTask task, FleetApproval approval, bool allow);

    Task ReconnectDeviceAsync(FleetDevice device);

    /// <summary>Ends the connection to a paired machine; the pairing stays. Work that runs there goes on.</summary>
    Task<string?> DisconnectDeviceAsync(FleetDevice device);

    /// <summary>Whether this app keeps the entry of the machine. This computer and the machines of the account are not its to remove.</summary>
    bool CanRemoveDevice(FleetDevice device);

    /// <summary>Asks the user, then forgets the pairing or deletes the SSH entry. Nothing on the machine itself changes.</summary>
    /// <param name="name">The name the user knows the machine by.</param>
    Task<string?> RemoveDeviceAsync(FleetDevice device, string name);

    /// <summary>Asks for a new name. Null when the user cancels; empty for the machine's own name.</summary>
    Task<string?> AskDeviceNameAsync(string name);

    void OpenDeviceSettings(FleetDevice device);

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

    /// <summary>Copies the repository of a project of this computer to a machine that lacks it.</summary>
    Task<string?> SendProjectAsync(string projectId, FleetDevice device);

    /// <summary>Opens an agent tab prepared to model a new look or room.</summary>
    Task MakeAssetAsync(string kind, string? deviceName);

    Task<string?> ExportAssetAsync(Core.Fleet.FleetAsset asset);
}
