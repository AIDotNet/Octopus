using Octopus.App.Fleet;
using Octopus.App.Sidebar;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;

namespace Octopus.App.Tests;

/// <summary>Six machines with work in every state, and a record of what the page asked for.</summary>
internal sealed class FakeFleetHost : IFleetHost
{
    public static readonly string Mini = DeviceKeys.Remote("mini");
    public static readonly string Cloud = DeviceKeys.Remote("cloud");
    public static readonly string Windows = DeviceKeys.Remote("win");
    public static readonly string Nas = DeviceKeys.Remote("nas");
    public static readonly string Server = DeviceKeys.Ssh("prod-api");

    private static readonly IReadOnlyList<FleetAgent> Agents = [new("claude", "Claude Code", 62), new("codex", "Codex", 4)];
    private static readonly IReadOnlyList<FleetProject> Remote = [new("r-octopus", "Octopus", "~/code/Octopus", 2, 3, "p-octopus")];

    public event EventHandler? FleetChanged;

    public List<string> Calls { get; } = [];

    public List<FleetDispatch> Dispatched { get; } = [];

    public string? Error { get; set; }

    public int WaitingDispatches { get; set; }

    public IReadOnlyList<FleetApproval> Approvals { get; set; } = [new("a1", "Run a command", "rm -rf ./dist && dotnet publish", null, "allow", "reject")];

    public FleetSnapshot Snapshot { get; set; } = new(
    [
        new(DeviceKeys.Local, "MacBook Air", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "", "macos", null, true, Agents,
            [new("p-octopus", "Octopus", "~/code/Octopus", 4, 6, null), new("p-server", "Octopus-Server", "~/code/Octopus-Server", 1, 2, null)], 64, 71),
        new(Mini, "Mac mini", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online, "LAN", "macos", 4, true, Agents, Remote, 58, 40),
        new(Cloud, "Octopus Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, "Cloud", "linux", 61, true, Agents, Remote, 35, 52),
        new(Nas, "nas", AwDeviceKind.Remote, AwDeviceConnectionStatus.Offline, "Offline", "linux", null, true, [], []),
        new(Windows, "Windows PC", AwDeviceKind.Remote, AwDeviceConnectionStatus.Online, "Relay", "windows", 38, true, Agents, Remote, 22, 30),
        new(Server, "prod-api", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady, "SSH", "linux", null, false, [], []),
    ],
    [
        Task("t-ask", "Reproduce the tab drag bug", "claude", Mini, FleetTaskState.NeedsApproval),
        Task("t-fail", "Back up the build output", "codex", Nas, FleetTaskState.Failed),
        Task("t-fetch", "Build the Linux package", "codex", Cloud, FleetTaskState.ToFetch),
        Task("t-merge", "Fix the settings page jump", "claude", Cloud, FleetTaskState.ToMerge),
        Task("t-run", "Run all tests and fix failures", "claude", Windows, FleetTaskState.Running),
        Task("t-done", "Document the relay protocol", "claude", Cloud, FleetTaskState.Done),
    ],
    [
        new("s-1", "Design the device workbench", "claude", "p-octopus", "Octopus"),
        new("s-2", "Relay reconnect", "codex", "p-server", "Octopus-Server"),
    ]);

    private static FleetTask Task(string id, string title, string agent, string device, FleetTaskState state) =>
        new(id, title, agent, device, DeviceKeys.Local, "p-octopus", "Octopus", state, "w-" + id, "collab/" + id, state == FleetTaskState.ToMerge ? "octopus/device/cloud/fix" : null);

    public void Raise() => FleetChanged?.Invoke(this, EventArgs.Empty);

    public FleetSnapshot ReadFleet() => Snapshot;

    public Task PollFleetAsync(CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;

    public Task<string?> DispatchAsync(FleetDispatch dispatch, CancellationToken cancellationToken)
    {
        Dispatched.Add(dispatch);
        return Done("dispatch");
    }

    public Func<string, string, FleetAgentModels>? AgentModelsFactory { get; set; }

    public IReadOnlyList<string> PickedAttachments { get; set; } = [];

    public FleetAgentModels ReadAgentModels(string deviceKey, string agentId, string? projectId = null) =>
        AgentModelsFactory?.Invoke(deviceKey, agentId) ?? agentId switch
        {
            "claude" => new FleetAgentModels([new("claude-sonnet-4-6", "Claude Sonnet 4.6"), new("claude-opus-4-6", "Claude Opus 4.6")], "claude-sonnet-4-6"),
            "codex" => new FleetAgentModels([new("gpt-5.4", "GPT-5.4"), new("gpt-5.4-mini", "GPT-5.4 Mini")], "gpt-5.4"),
            _ => FleetAgentModels.Empty,
        };

    public Task<IReadOnlyList<string>> PickAttachmentsAsync(CancellationToken cancellationToken)
    {
        Calls.Add("pick-attachments");
        return System.Threading.Tasks.Task.FromResult(PickedAttachments);
    }

    public Task<string?> FetchWorkAsync(FleetTask task) => Done("fetch " + task.Id);

    public Task<string?> MergeWorkAsync(FleetTask task) => Done("merge " + task.Id);

    public Task CleanWorkAsync(FleetTask task) => Done("clean " + task.Id);

    public string? Output { get; set; } = "All **tests** pass.";

    public Func<FleetTask, FleetTaskSessionHandle?>? TaskSessionViewFactory { get; set; }

    public FleetTaskSessionHandle? OpenTaskSessionView(FleetTask task) => TaskSessionViewFactory?.Invoke(task);

    public Task<string?> ReadOutputAsync(FleetTask task, CancellationToken cancellationToken) => System.Threading.Tasks.Task.FromResult(Output);

    public Task<string?> SendFollowUpAsync(FleetTask task, string text) => Done($"tell {task.Id} {text}");

    public Task<IReadOnlyList<FleetApproval>> ReadApprovalsAsync(FleetTask task, CancellationToken cancellationToken) => System.Threading.Tasks.Task.FromResult(Approvals);

    public Task<string?> AnswerApprovalAsync(FleetTask task, FleetApproval approval, bool allow) => Done($"{(allow ? "allow" : "reject")} {approval.Id}");

    public Task ReconnectDeviceAsync(FleetDevice device) => Done("connect " + device.Key);

    public Task<string?> DisconnectDeviceAsync(FleetDevice device) => Done("disconnect " + device.Key);

    public bool CanRemoveDevice(FleetDevice device) => device.Kind is AwDeviceKind.Remote or AwDeviceKind.Ssh;

    public Task<string?> RemoveDeviceAsync(FleetDevice device, string name) => Done($"remove {device.Key} {name}");

    /// <summary>What the user types when asked for a name; null cancels.</summary>
    public string? NewName { get; set; }

    public Task<string?> AskDeviceNameAsync(string name)
    {
        Calls.Add("name " + name);
        return System.Threading.Tasks.Task.FromResult(NewName);
    }

    public void OpenDeviceSettings(FleetDevice device) => Calls.Add("settings " + device.Key);

    public void SetDeviceAllowed(FleetDevice device, bool allowed) => Calls.Add($"allowed {device.Key} {allowed}");

    /// <summary>What the next command gives back; it waits for this.</summary>
    public TaskCompletionSource<FleetCommandResult> Command { get; set; } = new();

    public async Task<FleetCommandResult> RunCommandAsync(FleetDevice device, string command, CancellationToken cancellationToken)
    {
        Calls.Add($"run {device.Key} {command}");
        return await Command.Task.WaitAsync(cancellationToken);
    }

    public IReadOnlyList<FleetInstallable> ReadInstallable(FleetDevice device) => [new("gemini", "Gemini CLI", "npm i -g gemini")];

    public Task<string?> PlanInstallAsync(string agentId) => System.Threading.Tasks.Task.FromResult<string?>("brew install " + agentId);

    public Task<string?> InstallAgentAsync(string agentId) => Done("install " + agentId);

    public void CopyText(string text) => Calls.Add("copy " + text);

    public void OpenSession(string itemId) => Calls.Add("session " + itemId);

    public Task OpenProjectAsync(string projectId) => Done("project " + projectId);

    public Task OpenTerminalAsync(string projectId) => Done("terminal " + projectId);

    public Task<string?> SendProjectAsync(string projectId, FleetDevice device) => Done($"send {projectId} {device.Key}");

    public Task MakeAssetAsync(string kind, string? deviceName) => Done($"make {kind} {deviceName}");

    public Task<string?> ExportAssetAsync(FleetAsset asset) => Done("export " + asset.Id);

    private Task<string?> Done(string call)
    {
        Calls.Add(call);
        return System.Threading.Tasks.Task.FromResult(Error);
    }
}
