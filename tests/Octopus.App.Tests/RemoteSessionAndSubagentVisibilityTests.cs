using System.Collections.ObjectModel;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Explorer.Subagent;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings.Remote;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for GitHub Issue #319: when paired with a remote desktop host and switched to that device,
/// active remote sessions (main workspace and git worktrees), child/subagent tasks, and live subagent status
/// must sync reliably into the local sidebar, remote GUI activity tray, and right-hand Explorer panels.
/// </summary>
public sealed class RemoteSessionAndSubagentVisibilityTests
{
    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("octopus-issue319-").FullName;
        public string DataDirectory => Path.Combine(Root, "data");
        public string CacheDirectory => Path.Combine(Root, "cache");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SettingsFile => Path.Combine(DataDirectory, "settings.json");

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class CountingHostWorkspace(IHostWorkspace inner) : IHostWorkspace
    {
        private int _listProjectsCount;
        private int _listItemsCount;
        private event Action<ItemMessage>? ManualItemChanged;

        public int ListProjectsCount => Volatile.Read(ref _listProjectsCount);
        public int ListItemsCount => Volatile.Read(ref _listItemsCount);

        public HostInfoMessage Info => inner.Info;
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync()
        {
            Interlocked.Increment(ref _listProjectsCount);
            return inner.ListProjectsAsync();
        }
        public Task<IReadOnlyList<ProjectGroupMessage>> ListProjectGroupsAsync() => inner.ListProjectGroupsAsync();
        public Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request) => inner.CreateProjectGroupAsync(request);
        public Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request) => inner.UpdateProjectGroupAsync(request);
        public Task DeleteProjectGroupAsync(string groupId) => inner.DeleteProjectGroupAsync(groupId);
        public Task SetProjectGroupAsync(string projectId, string? groupId) => inner.SetProjectGroupAsync(projectId, groupId);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => inner.CreateProjectAsync(request);
        public Task<ProjectIconMessage?> GetProjectIconAsync(string projectId) => inner.GetProjectIconAsync(projectId);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId)
        {
            Interlocked.Increment(ref _listItemsCount);
            return inner.ListItemsAsync(projectId);
        }
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => inner.CreateItemAsync(request);
        public Task RemoveItemAsync(string itemId) => inner.RemoveItemAsync(itemId);
        public Task RenameItemAsync(string itemId, string? title) => inner.RenameItemAsync(itemId, title);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => inner.ListAgentsAsync();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
            inner.AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink);
        public Task RestartAsync(string itemId) => inner.RestartAsync(itemId);
        public Task<string> ResolveAsync(string path) => inner.ResolveAsync(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => inner.ListAsync(directory);
        public Task<bool> ExistsAsync(string path) => inner.ExistsAsync(path);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => inner.ReadAsync(path, offset, length);
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => inner.WriteAsync(path, upload, data, last);
        public Task CreateFileAsync(string path) => inner.CreateFileAsync(path);
        public Task CreateDirectoryAsync(string path) => inner.CreateDirectoryAsync(path);
        public Task RenameAsync(string path, string newPath) => inner.RenameAsync(path, newPath);
        public Task DeleteAsync(string path, bool isDirectory) => inner.DeleteAsync(path, isDirectory);
        public Task<IDisposable> WatchAsync(string folder, Action changed) => inner.WatchAsync(folder, changed);
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => inner.BrowseFolderAsync(request);
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => inner.BrowseCreateDirectoryAsync(request);
        public Task<string> GitAsync(string method, string arguments) => inner.GitAsync(method, arguments);
        public event Action? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public event Action<ItemMessage>? ItemChanged
        {
            add
            {
                inner.ItemChanged += value;
                ManualItemChanged += value;
            }
            remove
            {
                inner.ItemChanged -= value;
                ManualItemChanged -= value;
            }
        }
        public void EmitItemChanged(ItemMessage message) => ManualItemChanged?.Invoke(message);
    }

    private sealed class SimulatedHost : IAsyncDisposable
    {
        public TempAppPaths Paths { get; } = new();
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectIconStore Icons { get; }
        public ProjectService Projects { get; }
        public ItemActivityService Activity { get; }
        public SubagentService Subagents { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public TabContentRegistry HostTabs { get; }
        public HostWorkspace InnerWorkspace { get; }
        public CountingHostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }

        public SimulatedHost(string name = "WinWorkstation", HelloMessage? hello = null, bool wrapCounting = true)
        {
            Icons = new ProjectIconStore(Paths);
            Projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
            Activity = new ItemActivityService(Projects, AppHost.Get<IAgentCatalog>());
            Subagents = new SubagentService(Projects);
            HostTabs = new TabContentRegistry(
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<IDialogService>(),
                AppHost.Services,
                Sessions);
            InnerWorkspace = new HostWorkspace(
                Projects,
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                Sessions,
                HostTabs,
                Activity,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<PathComparer>(),
                icons: Icons,
                subagents: Subagents);
            Workspace = new CountingHostWorkspace(InnerWorkspace);
            Service = new RemoteHostService(
                Identity,
                () => new DeviceDescription(name, DeviceKind.Desktop),
                new PairedPeerStore(null),
                wrapCounting ? Workspace : InnerWorkspace,
                hello ?? RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial(Uri address, CancellationToken cancellationToken)
        {
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            InnerWorkspace.Dispose();
            Subagents.Dispose();
            Activity.Dispose();
            await HostTabs.ReleaseAllAsync();
            await Sessions.CloseAllAsync();
            Identity.Dispose();
            Paths.Dispose();
        }
    }

    private static async Task<T> Wait<T>(Task<T> task, CancellationToken cancellationToken, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5, cancellationToken);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static Task Wait(Task task, CancellationToken cancellationToken, int milliseconds = 8000) =>
        Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }, cancellationToken), cancellationToken, milliseconds);

    private static async Task Until(Func<bool> done, string what, CancellationToken cancellationToken, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Frames.Pump();
            await Task.Delay(5, cancellationToken);
        }
        Assert.True(done(), what);
    }

    private static async Task<string> PairAsync(SimulatedHost host, CancellationToken cancellationToken)
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = host.Dial;
        using var page = ActivatorUtilities.CreateInstance<RemoteHostsSettingsViewModel>(AppHost.Services);
        host.Service.OpenPairing(TimeSpan.FromMinutes(5));
        page.Target = "192.168.1.31";
        page.PairCommand.Execute(null);
        await Until(() => host.Service.PairingRequests.Count == 1 && page.HasSas, "pairing SAS appeared", cancellationToken);
        host.Service.PairingRequests[0].Allow();
        await Wait(page.Pairing, cancellationToken);
        host.Service.ClosePairing();
        return host.Identity.Id;
    }

    private static List<ItemRowViewModel> FlattenRows(ProjectPanelViewModel panel)
    {
        var result = new List<ItemRowViewModel>();
        void Walk(IEnumerable<ItemRowViewModel> rows)
        {
            foreach (var row in rows)
            {
                result.Add(row);
                if (row.SpawnedChildren.Count > 0)
                {
                    Walk(row.SpawnedChildren);
                }
            }
        }

        Walk(panel.HasWorkspaces ? panel.WorkspaceGroups.SelectMany(g => g.Items) : panel.Items);
        return result;
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_host_sessions_worktree_child_sessions_and_live_item_pushes_appear_in_local_sidebar()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new SimulatedHost("WinDesktop");

        var projectDir = Path.Combine(host.Paths.Root, "repo");
        var worktreeDir = Path.Combine(host.Paths.Root, "repo-wt-fix");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(worktreeDir);

        var hostProject = host.Projects.AddProject(projectDir, "WinRepo");
        var worktree = new ProjectWorkspace
        {
            Id = "wt-fix-319",
            Name = "fix/issue-319",
            Branch = "fix/issue-319",
            Path = worktreeDir,
        };
        host.Projects.AddWorkspace(hostProject, worktree);

        var parentItem = new ProjectItem
        {
            Id = "remote-parent-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Main Coordinator",
            Surface = AgentSurface.Gui,
        };
        var childWorktreeItem = new ProjectItem
        {
            Id = "remote-child-wt-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Worktree Subtask",
            ParentItemId = parentItem.Id,
            WorkspaceId = worktree.Id,
            Surface = AgentSurface.Gui,
        };
        host.Projects.AddItem(hostProject, parentItem, activate: true);
        host.Projects.AddItem(hostProject, childWorktreeItem, activate: false);
        host.Activity.ReportStatus(parentItem.Id, ItemActivity.Working);
        host.Activity.ReportStatus(childWorktreeItem.Id, ItemActivity.Working);

        var hostId = await PairAsync(host, ct);
        var projects = AppHost.Get<IProjectService>();
        var remote = AppHost.Get<RemoteProjects>();
        var clientActivity = AppHost.Get<IItemActivityService>();
        var panel = AppHost.Get<ProjectPanelViewModel>();
        var devices = AppHost.Get<DeviceSwitcherViewModel>();

        await Until(() => projects.FindItem(childWorktreeItem.Id) is not null, "mirrored parent and worktree child appeared", ct);
        await Wait(remote.LastSync, ct);

        var mirroredProject = Assert.Single(projects.Projects, p => p.RemoteHost == hostId);
        projects.SetActiveDevice(DeviceKeys.Remote(hostId));
        projects.SetCurrent(mirroredProject.Id);
        Frames.Pump();

        // Both main-workspace parent and worktree child appear in the sidebar (nested under parent) with live Working activity.
        var allRows = FlattenRows(panel);
        var parentRow = Assert.Single(allRows, r => r.Id == parentItem.Id);
        Assert.True(parentRow.IsWorking);
        Assert.Equal(ItemActivity.Working, clientActivity.Of(parentItem.Id));
        Assert.Equal(ItemActivity.Working, clientActivity.Of(childWorktreeItem.Id));
        Assert.Contains(parentRow.SpawnedChildren, r => r.Id == childWorktreeItem.Id && r.IsWorking);

        // Live ItemChanged push for a brand-new child item arriving BEFORE workspace/changed is mirrored immediately.
        const string liveChildId = "remote-child-live-2";
        host.Workspace.EmitItemChanged(new ItemMessage
        {
            Id = liveChildId,
            ProjectId = hostProject.Id,
            WorkspaceId = worktree.Id,
            ParentItemId = parentItem.Id,
            Kind = ItemKinds.Agent,
            AgentId = "gemini",
            Title = "Live Pushed Child",
            Activity = ItemActivities.Working,
            IsRunning = true,
            Surface = ItemSurfaces.Gui,
        });

        await Until(() => projects.FindItem(liveChildId) is not null, "live pushed child mirrored without waiting for workspace/changed", ct);
        Frames.Pump();
        var liveMirrored = projects.FindItem(liveChildId)!;
        Assert.Equal(parentItem.Id, liveMirrored.ParentItemId);
        Assert.Equal(worktree.Id, liveMirrored.WorkspaceId);
        Assert.Equal(ItemActivity.Working, clientActivity.Of(liveChildId));
        Assert.Contains(FlattenRows(panel), r => r.Id == liveChildId && r.IsWorking);

        // An item whose WorkspaceId is not yet in project.Workspaces falls back to the main workspace group instead of disappearing.
        var orphanWorkspaceItem = new ProjectItem
        {
            Id = "remote-orphan-ws-item",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Orphaned Worktree Session",
            WorkspaceId = "wt-unknown-999",
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(mirroredProject, orphanWorkspaceItem, activate: false);
        Frames.Pump();
        Assert.Contains(FlattenRows(panel), r => r.Id == orphanWorkspaceItem.Id);

        // Switching away and back to an online remote device with ProjectCount > 0 still triggers a fresh sync.
        var localProject = projects.AddProject(Directory.CreateTempSubdirectory("octopus-issue319-local-").FullName, "Local");
        projects.SetActiveDevice(DeviceKeys.Local);
        Assert.Same(localProject, projects.Current);

        var listCallsBefore = host.Workspace.ListProjectsCount;
        var remoteEntry = Assert.Single(devices.RemoteDevices, d => d.TargetId == hostId);
        Assert.True(remoteEntry.ProjectCount > 0);
        remoteEntry.SelectCommand.Execute(null);
        await Until(() => host.Workspace.ListProjectsCount > listCallsBefore, "device switcher refreshes online remote host", ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_host_subagents_sync_to_local_sidebar_and_open_right_subagent_panel_without_transcript()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new SimulatedHost("WinDesktop");

        var projectDir = Path.Combine(host.Paths.Root, "subagent-repo");
        Directory.CreateDirectory(projectDir);
        var hostProject = host.Projects.AddProject(projectDir, "SubagentRepo");

        // Terminal agent session (e.g. Claude Code CLI hook subagents on remote host, no local transcript file).
        var terminalAgent = new ProjectItem
        {
            Id = "remote-term-agent-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Remote CLI Claude",
            Surface = AgentSurface.Terminal,
        };
        host.Projects.AddItem(hostProject, terminalAgent, activate: true);

        var started = DateTimeOffset.UtcNow.AddSeconds(-15);
        host.Subagents.ReportExternal(terminalAgent.Id,
        [
            SubagentRun.CreateExternal(
                "sub-hook-1",
                "Explore",
                "Inspect remote API",
                SubagentState.Running,
                started,
                toolCount: 3,
                lastAction: "Read HostWorkspace.cs"),
        ]);

        var hostId = await PairAsync(host, ct);
        var projects = AppHost.Get<IProjectService>();
        var clientSubagents = AppHost.Get<ISubagentService>();
        var shell = AppHost.Get<ShellViewModel>();

        await Until(() => clientSubagents.Of(terminalAgent.Id).Count == 1, "remote subagent synced from initial ItemMessage", ct);
        var mirroredProject = Assert.Single(projects.Projects, p => p.RemoteHost == hostId);
        projects.SetActiveDevice(DeviceKeys.Remote(hostId));
        projects.SetCurrent(mirroredProject.Id);
        Frames.Pump();

        // Sidebar shows the running subagent pill under the remote session even though the session tab is not open.
        var row = Assert.Single(FlattenRows(shell.Panel), r => r.Id == terminalAgent.Id);
        Assert.NotNull(row.Subagents);
        Assert.True(row.Subagents!.HasAny);
        Assert.Equal("0|1", row.Subagents.CountText);
        var card = Assert.Single(row.Subagents.Active);
        Assert.Equal("Inspect remote API", card.Title);
        Assert.Equal("Read HostWorkspace.cs", card.Detail);
        Assert.True(card.IsRunning);

        // Clicking the remote terminal subagent opens the right-hand Subagent panel even when TranscriptPath is empty.
        OpenSubagentPanelRequested? openedRequest = null;
        shell.SubagentOpenRequested += (_, req) => openedRequest = req;
        WeakReferenceMessenger.Default.Send(new FocusSubagentRequested(terminalAgent.Id, "sub-hook-1"));
        Frames.Pump();

        Assert.NotNull(openedRequest);
        Assert.Equal(terminalAgent.Id, openedRequest!.ParentItemId);
        Assert.Equal("sub-hook-1", openedRequest.SubagentId);
        Assert.True(shell.IsRightPanelOpen);

        var explorer = AppHost.Get<ExplorerPanelViewModel>();
        explorer.IsActive = true;
        await Wait(explorer.SetProjectAsync(mirroredProject.Path, mirroredProject.Name, null, hostId), ct);
        explorer.ShowSubagent(openedRequest);
        Frames.Pump();

        Assert.True(explorer.HasSubagentTab);
        Assert.True(explorer.IsSubagentTab);
        Assert.Equal("Inspect remote API", explorer.Subagent.DisplayTitle);
        Assert.False(explorer.Subagent.CanStop);

        // Live subagent update on host propagates to local sidebar without requiring a full resync.
        host.Subagents.ReportExternal(terminalAgent.Id,
        [
            SubagentRun.CreateExternal(
                "sub-hook-1",
                "Explore",
                "Inspect remote API",
                SubagentState.Done,
                started,
                endedAt: DateTimeOffset.UtcNow,
                toolCount: 4,
                lastAction: "Read HostWorkspace.cs"),
        ]);
        await Until(() => clientSubagents.Of(terminalAgent.Id) is [{ State: SubagentState.Done }], "live subagent completion synced", ct);
        Frames.Pump();
        Assert.Equal("1|1", row.Subagents.CountText);

        // Anti-loop check: local HostWorkspace must NOT broadcast subagent changes for mirrored remote items.
        var localBroadcasts = new List<ItemMessage>();
        using var localHostWorkspace = new HostWorkspace(
            projects,
            AppHost.Get<IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            new TerminalSessionRegistry(),
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IShellResolver>(),
            AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
            AppHost.Get<Octopus.Git.IGitService>(),
            AppHost.Get<PathComparer>(),
            subagents: clientSubagents);
        localHostWorkspace.ItemChanged += msg => localBroadcasts.Add(msg);

        host.Subagents.ReportExternal(terminalAgent.Id, []);
        await Until(() => clientSubagents.Of(terminalAgent.Id).Count == 0, "subagent list cleared", ct);
        Frames.Pump();
        Assert.Empty(localBroadcasts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_agent_gui_tab_syncs_live_subagents_in_activity_tray_and_opens_right_subagent_panel()
    {
        var ct = TestContext.Current.CancellationToken;
        var releasePrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, _, _, token) =>
            {
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "sub-acp-1",
                    IsSubagentLaunch = true,
                    SubagentType = "Explore",
                    Description = "Audit remote sessions",
                    SubagentModel = "sonnet",
                    SubagentPrompt = "Find why remote subagents are hidden",
                    WorktreeIsolation = "worktree",
                    Status = "in_progress",
                }));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "sub-acp-1-step-1",
                    ParentToolCallId = "sub-acp-1",
                    Name = "Read",
                    Kind = "read",
                    Title = "Read RemoteAgentGuiTabViewModel.cs",
                    Status = "completed",
                }));

                await releasePrompt.Task.WaitAsync(token);

                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "sub-acp-1",
                    IsSubagentLaunch = true,
                    SubagentType = "Explore",
                    Description = "Audit remote sessions",
                    Status = "completed",
                    TextOutputs = ["Remote subagents now sync end-to-end."],
                }));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        await using var host = new SimulatedHost("WinDesktop", wrapCounting: false);
        var projectDir = Path.Combine(host.Paths.Root, "gui-repo");
        Directory.CreateDirectory(projectDir);
        var hostProject = host.Projects.AddProject(projectDir, "GuiRepo");
        var hostItem = new ProjectItem
        {
            Id = "remote-gui-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Remote GUI Session",
            Surface = AgentSurface.Gui,
        };
        host.Projects.AddItem(hostProject, hostItem, activate: true);

        var hostId = await PairAsync(host, ct);
        var projects = AppHost.Get<IProjectService>();
        var clientSubagents = AppHost.Get<ISubagentService>();
        var tabs = AppHost.Get<ITabContentRegistry>();

        await Until(() => projects.FindItem(hostItem.Id) is not null, "remote GUI item mirrored", ct);
        var mirroredProject = Assert.Single(projects.Projects, p => p.RemoteHost == hostId);
        var mirroredItem = projects.FindItem(hostItem.Id)!;

        var content = tabs.GetOrCreate(mirroredProject, mirroredItem);
        var guiView = Assert.IsType<RemoteAgentGuiTabView>(content);
        var remoteVm = Assert.IsType<RemoteAgentGuiTabViewModel>(guiView.DataContext);

        remoteVm.EnsureStarted();
        await Until(() => remoteVm.State == AgentGuiState.Ready, "remote GUI tab connected and ready", ct);

        // Send a prompt that spawns a running ACP subagent with a nested tool step on the host.
        remoteVm.InputText = "Investigate issue #319";
        await Wait(remoteVm.SendPromptAsync(), ct);

        await Until(() => remoteVm.Subagents.Count == 1 && remoteVm.Subagents[0].Steps.Count == 1,
            "remote GUI tab received running subagent and step", ct);

        Assert.True(remoteVm.HasSubagents);
        Assert.True(remoteVm.HasRunningSubagents);
        Assert.True(remoteVm.HasActivityTray);
        var subVm = Assert.Single(remoteVm.Subagents);
        Assert.Equal("sub-acp-1", subVm.Id);
        Assert.Equal("Explore", subVm.AgentType);
        Assert.Equal("Audit remote sessions", subVm.DisplayTitle);
        Assert.Equal("Find why remote subagents are hidden", subVm.Prompt);
        Assert.Equal("worktree", subVm.WorktreeIsolation);
        Assert.True(subVm.IsRunning);
        Assert.False(subVm.CanStop);
        Assert.Single(subVm.Steps, step => step.Target.Contains("RemoteAgentGuiTabViewModel.cs", StringComparison.Ordinal));

        // Subagent is also reported into local ISubagentService for the sidebar pill.
        await Until(() => clientSubagents.Of(hostItem.Id) is [{ Id: "sub-acp-1", State: SubagentState.Running }],
            "remote GUI subagent synced into local ISubagentService", ct);

        // Clicking the subagent in the tray dispatches OpenSubagentPanelRequested and populates ExplorerPanelViewModel.Subagent.
        OpenSubagentPanelRequested? openReq = null;
        var recipient = new object();
        WeakReferenceMessenger.Default.Register<object, OpenSubagentPanelRequested>(recipient, (_, msg) => openReq = msg);
        try
        {
            remoteVm.SelectSubagentCommand.Execute(subVm);
            Frames.Pump();

            Assert.NotNull(openReq);
            Assert.Equal(hostItem.Id, openReq!.ParentItemId);
            Assert.Equal("sub-acp-1", openReq.SubagentId);
            Assert.Same(subVm, openReq.LiveRun);

            var explorer = AppHost.Get<ExplorerPanelViewModel>();
            explorer.IsActive = true;
            await Wait(explorer.SetProjectAsync(mirroredProject.Path, mirroredProject.Name, null, hostId), ct);
            explorer.ShowSubagent(openReq);
            Frames.Pump();

            Assert.True(explorer.IsSubagentTab);
            Assert.Equal("Audit remote sessions", explorer.Subagent.DisplayTitle);
            Assert.False(explorer.Subagent.CanStop);
            Assert.Contains(explorer.Subagent.Timeline.OfType<UserTurnItem>(), u => u.Text == "Find why remote subagents are hidden");

            // Complete the subagent on the host and verify live status + summary propagate.
            releasePrompt.TrySetResult();
            await Until(() => !subVm.IsRunning && subVm.IsDone, "remote subagent completed live", ct);
            Assert.Equal("Remote subagents now sync end-to-end.", subVm.Summary);
            Assert.False(remoteVm.HasRunningSubagents);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
            releasePrompt.TrySetResult();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Explorer_collab_and_subagent_tabs_work_for_remote_host_projects_while_sessions_stays_local_only()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new SimulatedHost("WinDesktop");

        var projectDir = Path.Combine(host.Paths.Root, "collab-repo");
        var wtDir = Path.Combine(host.Paths.Root, "collab-wt");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(wtDir);

        var hostProject = host.Projects.AddProject(projectDir, "CollabRepo");
        var wt = new ProjectWorkspace { Id = "wt-collab-1", Name = "collab/worker-1", Branch = "collab/worker-1", Path = wtDir };
        host.Projects.AddWorkspace(hostProject, wt);

        var lead = new ProjectItem
        {
            Id = "remote-lead-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Lead Agent",
            Surface = AgentSurface.Gui,
        };
        var child = new ProjectItem
        {
            Id = "remote-worker-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Worker Task",
            ParentItemId = lead.Id,
            WorkspaceId = wt.Id,
            Surface = AgentSurface.Gui,
        };
        host.Projects.AddItem(hostProject, lead, activate: true);
        host.Projects.AddItem(hostProject, child, activate: false);
        host.Activity.ReportStatus(child.Id, ItemActivity.Working);

        var hostId = await PairAsync(host, ct);
        var projects = AppHost.Get<IProjectService>();
        await Until(() => projects.FindItem(child.Id) is not null, "remote child item synced", ct);
        var mirroredProject = Assert.Single(projects.Projects, p => p.RemoteHost == hostId);

        var panel = AppHost.Get<ExplorerPanelViewModel>();
        panel.IsActive = true;
        await Wait(panel.SetProjectAsync(mirroredProject.Path, mirroredProject.Name, null, hostId), ct);

        Assert.True(panel.IsHostProject);

        // Local CLI Sessions history tab remains disabled for remote-host projects.
        panel.ShowSessionsCommand.Execute(null);
        Assert.False(panel.IsSessionsTab);

        // Collab panel IS enabled for remote-host projects and surfaces active remote child sessions.
        panel.ShowCollabCommand.Execute(null);
        Frames.Pump();
        Assert.True(panel.IsCollabTab);

        await Until(() => panel.Collab.StandaloneTasks.Count == 1, "remote child task appears in Explorer Collab panel", ct);
        var taskRow = Assert.Single(panel.Collab.StandaloneTasks);
        Assert.Equal("Worker Task", taskRow.Diagnostic.Title);
        Assert.Equal("collab/worker-1", taskRow.Diagnostic.WorktreeBranch);
        Assert.True(taskRow.CanFocus);
        Assert.False(taskRow.CanCancel);
        Assert.Equal(1, panel.Collab.ActiveTaskCount);

        // When the remote child finishes on the host, the Explorer Collab panel reflects the updated status.
        host.Activity.ReportStatus(child.Id, ItemActivity.Idle);
        await Until(() => panel.Collab.ActiveTaskCount == 0, "remote child task transitions out of active count", ct);

        // Dynamic Subagent tab also works on remote-host projects.
        var remoteRun = new SubagentRunViewModel("sub-r-1", "research", "Remote Researcher", DateTimeOffset.UtcNow);
        panel.ShowSubagent(new OpenSubagentPanelRequested(lead.Id, remoteRun.Id, mirroredProject.Path, remoteRun,
            new ObservableCollection<SubagentRunViewModel> { remoteRun }));
        Frames.Pump();
        Assert.True(panel.HasSubagentTab);
        Assert.True(panel.IsSubagentTab);
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_host_without_subagent_capability_remains_backward_compatible()
    {
        var ct = TestContext.Current.CancellationToken;
        var currentHello = RemoteHostRuntime.Hello;
        var legacyHello = new HelloMessage
        {
            Protocol = currentHello.Protocol,
            MinProtocol = currentHello.MinProtocol,
            MaxProtocol = currentHello.MaxProtocol,
            AppVersion = "1.0.3000",
            Capabilities = currentHello.Capabilities
                .Where(c => !string.Equals(c, RemoteMethods.CapabilitySubagents, StringComparison.Ordinal))
                .ToList(),
        };

        await using var host = new SimulatedHost("LegacyHost", hello: legacyHello);
        var projectDir = Path.Combine(host.Paths.Root, "legacy-repo");
        Directory.CreateDirectory(projectDir);
        var hostProject = host.Projects.AddProject(projectDir, "LegacyRepo");
        var hostItem = new ProjectItem
        {
            Id = "legacy-item-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Legacy Agent",
            Surface = AgentSurface.Gui,
        };
        host.Projects.AddItem(hostProject, hostItem, activate: true);

        var hostId = await PairAsync(host, ct);
        var projects = AppHost.Get<IProjectService>();
        var clientSubagents = AppHost.Get<ISubagentService>();
        var client = AppHost.Get<RemoteClientRuntime>().ClientOf(hostId);

        Assert.NotNull(client);
        Assert.False(client!.SupportsSubagents);

        await Until(() => projects.FindItem(hostItem.Id) is not null, "legacy host item mirrored", ct);

        // Unrelated local item subagents remain untouched when syncing with a legacy host.
        var localProject = projects.AddProject(Directory.CreateTempSubdirectory("octopus-issue319-legacy-local-").FullName, "Local");
        var localItem = new ProjectItem { Id = "local-keep-sub-1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Local Agent" };
        projects.AddItem(localProject, localItem, activate: false);
        clientSubagents.ReportExternal(localItem.Id, [SubagentRun.CreateExternal("local-sub", "Explore", "Local work", SubagentState.Running, DateTimeOffset.UtcNow)]);

        await Wait(AppHost.Get<RemoteProjects>().SyncHostAsync(hostId), ct);
        Assert.Single(clientSubagents.Of(localItem.Id));

        // Legacy host returning null Subagents does not wipe out a local externally reported subagent snapshot for that item.
        clientSubagents.ReportExternal(hostItem.Id, [SubagentRun.CreateExternal("preexisting", "Explore", "Preexisting", SubagentState.Running, DateTimeOffset.UtcNow)]);
        host.Workspace.EmitItemChanged(new ItemMessage
        {
            Id = hostItem.Id,
            ProjectId = hostProject.Id,
            Kind = ItemKinds.Agent,
            Title = hostItem.Title,
            Activity = ItemActivities.Working,
            Subagents = null,
        });
        await Task.Delay(80, ct);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(clientSubagents.Of(hostItem.Id));
    }
}
