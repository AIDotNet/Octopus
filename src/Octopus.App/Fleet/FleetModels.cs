using Octopus.App.Activity;
using Octopus.App.Sidebar;
using Octopus.Core.Fleet;
using Octopus.Core.Projects;

namespace Octopus.App.Fleet;

/// <summary>What a piece of work on the workbench is waiting for, most urgent first.</summary>
public enum FleetTaskState
{
    NeedsApproval,
    Failed,
    ToFetch,
    ToMerge,
    Fetching,
    Running,

    /// <summary>Only its worktree is left, which can be removed.</summary>
    Done,

    /// <summary>Done without a worktree of its own: the page only stops showing it.</summary>
    Finished,
}

/// <param name="DeviceKey">The machine it runs on.</param>
/// <param name="FromKey">The machine it was sent from; the same as <paramref name="DeviceKey"/> when it never moved.</param>
/// <param name="Since">When the present turn began; null while nothing runs, or when that is not known.</param>
/// <param name="WorkspaceId">Set when it has a worktree of its own that can be removed from here.</param>
/// <param name="IsSent">Started from the workbench, in a project of the machine it runs on.</param>
public sealed record FleetTask(
    string Id,
    string Title,
    string? AgentId,
    string DeviceKey,
    string FromKey,
    string ProjectId,
    string ProjectName,
    FleetTaskState State,
    string? WorkspaceId = null,
    string? Branch = null,
    string? FetchedBranch = null,
    DateTimeOffset? Since = null,
    bool IsSent = false)
{
    /// <summary>Fetched work waits on this computer, because that is where it is merged.</summary>
    public string HomeKey => State == FleetTaskState.ToMerge ? DeviceKeys.Local : DeviceKey;

    public bool NeedsUser => State <= FleetTaskState.ToMerge;

    public bool IsBetweenMachines => FromKey != DeviceKey && State is not (FleetTaskState.ToMerge or FleetTaskState.Done or FleetTaskState.Finished);
}

/// <summary>A session at rest on this computer; it can be dragged onto a machine.</summary>
public sealed record FleetSession(string Id, string Title, string? AgentId, string ProjectId, string ProjectName);

/// <param name="QuotaLeft">Percent; null when unknown.</param>
public sealed record FleetAgent(string Id, string Name, double? QuotaLeft);

public sealed record FleetModelOption(string Id, string Label);

public sealed record FleetAgentModels(IReadOnlyList<FleetModelOption> Models, string? DefaultModel = null)
{
    public static readonly FleetAgentModels Empty = new([]);
}

/// <param name="LocalProjectId">The project of this computer that holds the same repository.</param>
public sealed record FleetProject(string Id, string Name, string Path, int Worktrees, int Sessions, string? LocalProjectId);

public sealed record FleetDevice(
    string Key,
    string Name,
    AwDeviceKind Kind,
    AwDeviceConnectionStatus Status,
    string StatusText,
    string? Os,
    int? RttMs,
    bool IsAllowed,
    IReadOnlyList<FleetAgent> Agents,
    IReadOnlyList<FleetProject> Projects,
    double? Cpu = null,
    double? Memory = null)
{
    public bool IsLocal => Kind == AwDeviceKind.Local;

    public bool IsSsh => Kind == AwDeviceKind.Ssh;

    /// <summary>An SSH host has no connection to watch; it counts as reachable.</summary>
    public bool IsOnline => IsLocal || Status is AwDeviceConnectionStatus.Online or AwDeviceConnectionStatus.SshReady;

    /// <summary>The id the remote runtime uses; null for this computer and for SSH hosts.</summary>
    public string? HostId => Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud && Key.StartsWith(DeviceKeys.RemotePrefix, StringComparison.Ordinal)
        ? Key[DeviceKeys.RemotePrefix.Length..]
        : null;
}

public sealed record FleetSnapshot(IReadOnlyList<FleetDevice> Devices, IReadOnlyList<FleetTask> Tasks, IReadOnlyList<FleetSession> Sessions)
{
    public static readonly FleetSnapshot Empty = new([], [], []);

    /// <summary>The compiler's equality compares lists by reference, which would redraw the page for every agent token.</summary>
    public bool SameAs(FleetSnapshot other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Tasks.SequenceEqual(other.Tasks) && Sessions.SequenceEqual(other.Sessions)
            && Devices.Count == other.Devices.Count
            && Devices.Zip(other.Devices).All(static pair => Same(pair.First, pair.Second));

        static bool Same(FleetDevice a, FleetDevice b) =>
            a with { Agents = b.Agents, Projects = b.Projects } == b && a.Agents.SequenceEqual(b.Agents) && a.Projects.SequenceEqual(b.Projects);
    }
}

/// <summary>A question an agent asks before it goes on.</summary>
/// <param name="AllowOption">Null when it can only be answered in the session itself.</param>
public sealed record FleetApproval(string Id, string Title, string Detail, string? Warning, string? AllowOption, string? RejectOption);

/// <param name="ProjectId">A project of this computer, or one of the machine itself.</param>
/// <param name="SessionId">The session the work is handed over from; null for a new task.</param>
/// <param name="InPlace">Works in the folder of the project instead of a new worktree. Only where the project already is.</param>
/// <param name="ModelId">Optional model id override; null follows the agent's default.</param>
/// <param name="Attachments">Optional local file or image paths attached to the task prompt.</param>
public sealed record FleetDispatch(
    string DeviceKey,
    string ProjectId,
    string AgentId,
    string Permission,
    string Text,
    string? SessionId,
    bool InPlace = false,
    string? ModelId = null,
    IReadOnlyList<string>? Attachments = null);

/// <summary>What a command on an SSH host gave back.</summary>
/// <param name="ExitCode">Null when it did not run to its end.</param>
/// <param name="Error">Why there is no result; null when the command ran.</param>
public sealed record FleetCommandResult(int? ExitCode, string Output, string? Error = null);

/// <summary>The last command sent to an SSH host from this page. It is kept in memory only: commands may hold secrets.</summary>
/// <param name="Result">Null while it runs.</param>
public sealed record FleetCommandRun(string DeviceKey, string Command, DateTimeOffset StartedAt, FleetCommandResult? Result = null);

/// <summary>An agent that is not on a machine yet.</summary>
/// <param name="Command">The usual way to install it there; null when there is only a download page. This computer finds out when it is asked to plan.</param>
public sealed record FleetInstallable(string Id, string Name, string? Command);

/// <summary>The state of a worktree, as it was last asked for.</summary>
/// <param name="HasNewWork">Commits or changes that are not on this computer yet or, for a worktree of this computer, not merged.</param>
public sealed record FleetWorktreeFacts(bool HasNewWork);

/// <summary>Turns the project list into the work shown on the machines.</summary>
public static class FleetTasks
{
    public static (IReadOnlyList<FleetTask> Tasks, IReadOnlyList<FleetSession> Sessions) Read(
        IEnumerable<Project> projects,
        Func<string, ItemActivity> activityOf,
        Func<ProjectWorkspace, FleetWorktreeFacts?> factsOf,
        Func<string, bool> isFetching,
        string? localDeviceId,
        Func<ProjectItem, string, bool, DateTimeOffset?>? sinceOf = null,
        Func<string, bool>? isSent = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(activityOf);
        ArgumentNullException.ThrowIfNull(factsOf);
        ArgumentNullException.ThrowIfNull(isFetching);
        var tasks = new List<FleetTask>();
        var sessions = new List<(FleetSession Session, DateTimeOffset At)>();
        foreach (var project in projects.Where(static p => !p.IsHidden))
        {
            // Several sessions can share one worktree; its result is fetched and merged once.
            var worktrees = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in project.Items.Where(static i => i.Kind == ProjectItemKind.Agent).OrderByDescending(static i => i.LastActivityAt ?? i.CreatedAt))
            {
                var workspace = ExecutionTargets.FindWorkspace(project, item.WorkspaceId);
                var target = ExecutionTargets.For(project, workspace);
                var device = target.HostId is { Length: > 0 } host ? DeviceKeys.Remote(host)
                    : target.SshHost is { Length: > 0 } ssh ? DeviceKeys.Ssh(ssh)
                    : DeviceKeys.Local;
                var from = OriginOf(project, item, device, localDeviceId);
                var activity = activityOf(item.Id);
                var sent = workspace?.Device is null && isSent?.Invoke(item.Id) == true;
                var since = sinceOf?.Invoke(item, device, activity is ItemActivity.Working or ItemActivity.Waiting);
                var state = activity switch
                {
                    ItemActivity.Waiting => FleetTaskState.NeedsApproval,
                    ItemActivity.Working => FleetTaskState.Running,
                    ItemActivity.Error => FleetTaskState.Failed,
                    _ when sent => SentAtRest(item, device == DeviceKeys.Local && workspace is not null, workspace is null ? null : factsOf(workspace)),
                    _ => workspace?.Device is null ? null : AtRest(item, workspace, factsOf(workspace), isFetching(workspace.Id)),
                };
                if (state is null || (state is not (FleetTaskState.NeedsApproval or FleetTaskState.Running) && workspace?.Device is not null && !worktrees.Add(workspace.Id)))
                {
                    if (state is null && device == DeviceKeys.Local && item.Surface == Core.Agents.AgentSurface.Gui && item.ParentItemId is null)
                    {
                        sessions.Add((new FleetSession(item.Id, item.DisplayTitle, item.AgentId, project.Id, project.Name), item.LastActivityAt ?? item.CreatedAt));
                    }

                    continue;
                }

                tasks.Add(new FleetTask(
                    item.Id, item.DisplayTitle, item.AgentId, device, from, project.Id, project.Name, state.Value,
                    workspace is not null && (workspace.Device is not null || (sent && device == DeviceKeys.Local)) ? workspace.Id : null,
                    workspace?.DisplayName, workspace?.FetchedLocalBranch, since, sent));
            }
        }

        return ([.. tasks.OrderBy(static t => t.State)], [.. sessions.OrderByDescending(static s => s.At).Select(static s => s.Session)]);
    }

    /// <summary>The state shown on the line between two machines, and in which direction the work goes.</summary>
    public static IReadOnlyList<(string From, string To, FleetTaskState State)> Lines(IEnumerable<FleetTask> tasks) =>
    [
        .. tasks.Where(static t => t.IsBetweenMachines)
            .GroupBy(static t => string.CompareOrdinal(t.FromKey, t.DeviceKey) < 0 ? (t.FromKey, t.DeviceKey) : (t.DeviceKey, t.FromKey))
            .Select(static g => g.MinBy(static t => t.State)!)
            // Finished work travels back.
            .Select(static t => t.State is FleetTaskState.ToFetch or FleetTaskState.Fetching ? (t.DeviceKey, t.FromKey, t.State) : (t.FromKey, t.DeviceKey, t.State)),
    ];

    public static FleetActivity ActivityOf(IEnumerable<FleetTask> tasks)
    {
        var states = tasks.Select(static t => t.State).ToHashSet();
        return states.Contains(FleetTaskState.Failed) ? FleetActivity.Failed
            : states.Contains(FleetTaskState.NeedsApproval) ? FleetActivity.NeedsApproval
            : states.Contains(FleetTaskState.Running) || states.Contains(FleetTaskState.Fetching) ? FleetActivity.Running
            : FleetActivity.Idle;
    }

    private static string OriginOf(Project project, ProjectItem item, string device, string? localDeviceId)
    {
        if (item.CollabOriginDeviceId is { Length: > 0 } origin)
        {
            return string.Equals(origin, localDeviceId, StringComparison.Ordinal) ? DeviceKeys.Local : DeviceKeys.Remote(origin);
        }

        // A worktree on another machine that a project of this computer owns was sent from here.
        return DeviceKeys.Of(project) == DeviceKeys.Local ? DeviceKeys.Local : device;
    }

    private static FleetTaskState? AtRest(ProjectItem item, ProjectWorkspace workspace, FleetWorktreeFacts? facts, bool isFetching) =>
        isFetching ? FleetTaskState.Fetching
        : workspace.SyncState == WorkspaceSyncState.Conflict || item.LastOutcome == SessionOutcome.Error ? FleetTaskState.Failed
        : facts?.HasNewWork == true || workspace.SyncState == WorkspaceSyncState.Unfetched ? FleetTaskState.ToFetch
        : workspace.SyncState == WorkspaceSyncState.Fetched ? FleetTaskState.ToMerge
        : FleetTaskState.Done;

    // Until git was asked, work in a worktree counts as unmerged: calling it done would offer to delete it.
    private static FleetTaskState SentAtRest(ProjectItem item, bool hasWorktreeHere, FleetWorktreeFacts? facts) =>
        item.LastOutcome == SessionOutcome.Error ? FleetTaskState.Failed
        : !hasWorktreeHere ? FleetTaskState.Finished
        : facts?.HasNewWork == false ? FleetTaskState.Done
        : FleetTaskState.ToMerge;
}
