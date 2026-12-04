using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Security;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression &amp; verification suite for the cross-device experience and multi-end UI redesign (design/29):
/// P0 perspective &amp; data model invariants, P1 Desktop sidebar dual-track &amp; icon hygiene, and P2 InspectWorkspaces
/// remote worktree support.
/// </summary>
public sealed class CrossDeviceRedesignTests
{
    [Fact]
    public void CollabPerspective_enforces_zero_noise_local_no_self_origin_and_no_redundant_wt()
    {
        // 1. Initiator viewing its own Mac: suppresses self-origin ("来自 Token的Mac"), shows Cloud execution device,
        // shortens "collab/agy-8097" -> "agy-8097", and suppresses redundant "wt" chip.
        var initiator = CollabPerspective.Resolve(new CollabPerspective.Input(
            ViewingDeviceId: "dev-mac",
            ViewingDeviceName: "Token的Mac",
            ExecutionHostId: "dev-cloud",
            ExecutionHostName: "Octopus Cloud",
            ExecutionKind: ExecutionDeviceKind.Cloud,
            Parent: null,
            OriginDeviceId: "dev-mac",
            OriginDeviceName: "Token的Mac",
            OriginSession: "Antigravity · 主控",
            Isolation: "worktree",
            WorkspaceBranch: "collab/agy-8097",
            InsideWorktreeGroup: false,
            IsNestedUnderParent: true));

        Assert.True(initiator.ShowExecutionDevice);
        Assert.Equal("Octopus Cloud", initiator.ExecutionHostName);
        Assert.Equal(ExecutionDeviceKind.Cloud, initiator.ExecutionKind);
        Assert.False(initiator.ShowOrigin);
        Assert.Equal(CollabOriginKind.None, initiator.Origin.Kind);
        Assert.Equal("agy-8097", initiator.ShortBranchLabel);
        Assert.False(initiator.ShowIsolationBadge);

        // 2. Executor viewing Octopus Cloud: suppresses self-execution ("Octopus Cloud"), shows external origin from Mac.
        var executor = CollabPerspective.Resolve(new CollabPerspective.Input(
            ViewingDeviceId: "dev-cloud",
            ViewingDeviceName: "Octopus Cloud",
            ExecutionHostId: "dev-cloud",
            ExecutionHostName: "Octopus Cloud",
            ExecutionKind: ExecutionDeviceKind.Cloud,
            Parent: null,
            OriginDeviceId: "dev-mac",
            OriginDeviceName: "Token的Mac",
            OriginSession: "Antigravity · 主控",
            Isolation: "worktree",
            WorkspaceBranch: "collab/agy-8097",
            InsideWorktreeGroup: true,
            IsNestedUnderParent: false));

        Assert.False(executor.ShowExecutionDevice);
        Assert.True(executor.ShowOrigin);
        Assert.Equal(CollabOriginKind.OtherDevice, executor.Origin.Kind);
        Assert.Equal("Token的Mac", executor.Origin.Device);
        Assert.Null(executor.ShortBranchLabel); // inside worktree group: header already names branch
        Assert.False(executor.ShowIsolationBadge);

        // 3. Name-fallback self-origin suppression for legacy persisted items lacking OriginDeviceId.
        var legacySelf = CollabOrigin.Describe(
            parent: null,
            originDevice: "Token的Mac",
            originSession: "Lead",
            originDeviceId: null,
            viewingDeviceId: "dev-mac",
            viewingDeviceName: "Token的Mac");
        Assert.Equal(CollabOriginKind.None, legacySelf.Kind);

        // 4. Branch shortening keeps user branches intact and strips collab/ prefix.
        Assert.Equal("agy-8097", ProjectWorkspace.FormatShortBranchName("collab/agy-8097"));
        Assert.Equal("feat/worktree-ui", ProjectWorkspace.FormatShortBranchName("feat/worktree-ui"));

        // 5. DeviceKind.Cloud counts as a host alongside Desktop, while Phone does not.
        Assert.True(DeviceKind.Cloud.IsHost());
        Assert.True(DeviceKind.Desktop.IsHost());
        Assert.False(DeviceKind.Phone.IsHost());

        // 6. WorkspaceSyncStates round-trip.
        foreach (var state in new[] { WorkspaceSyncState.Preparing, WorkspaceSyncState.Active, WorkspaceSyncState.Unfetched, WorkspaceSyncState.Fetched, WorkspaceSyncState.Conflict, WorkspaceSyncState.Merged, WorkspaceSyncState.RemoteMissing })
        {
            var key = WorkspaceSyncStates.ToKey(state);
            Assert.False(string.IsNullOrEmpty(key));
            Assert.Equal(state, WorkspaceSyncStates.Parse(key));
        }
    }

    [AvaloniaFact, FreshApp]
    public void Sidebar_folds_orphaned_delegated_worktrees_suppresses_empty_live_groups_and_uses_cloud_icon()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-redesign-sidebar-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir, "Octopus");

            // A user worktree stays as a top-level worktree group.
            var userWs = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/payment",
                Branch = "feat/payment",
                Path = Path.Combine(dir, "wt-payment"),
                IsDelegated = false,
            });

            // A delegated worktree on Octopus Cloud whose child session is nested under a live parent on Default.
            var liveDelegatedWs = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "collab/agy-8097",
                Branch = "collab/agy-8097",
                Path = "/workspace/collab/agy-8097",
                IsDelegated = true,
                SyncState = WorkspaceSyncState.Unfetched,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = "cloud-1",
                    HostName = "Octopus Cloud",
                    IsCloud = true,
                    RemoteProjectId = "rp-1",
                    RemoteWorkspaceId = "rws-1",
                },
            });

            // Two orphaned delegated worktrees (no live parent item) should fold into ONE archive group instead of spamming headers.
            var orphan1 = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "collab/agy-1001",
                Branch = "collab/agy-1001",
                Path = "/workspace/collab/agy-1001",
                IsDelegated = true,
                SyncState = WorkspaceSyncState.Fetched,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = "cloud-1",
                    HostName = "Octopus Cloud",
                    IsCloud = true,
                    RemoteProjectId = "rp-1",
                    RemoteWorkspaceId = "rws-2",
                },
            });
            var orphan2 = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "collab/agy-1002",
                Branch = "collab/agy-1002",
                Path = "/workspace/collab/agy-1002",
                IsDelegated = true,
                SyncState = WorkspaceSyncState.Unfetched,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = "cloud-1",
                    HostName = "Octopus Cloud",
                    IsCloud = true,
                    RemoteProjectId = "rp-1",
                    RemoteWorkspaceId = "rws-3",
                },
            });

            var parent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "antigravity",
                Title = "Bots 消息频道插件设计",
                Surface = AgentSurface.Gui,
            };
            projects.AddItem(project, parent);

            var child = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "antigravity",
                Title = "Bot Message Channel Audit",
                Surface = AgentSurface.Gui,
                ParentItemId = parent.Id,
                WorkspaceId = liveDelegatedWs.Id,
                CollabOriginDevice = Environment.MachineName,
                CollabOriginSession = parent.Title,
            };
            projects.AddItem(project, child, activate: false);

            var orphanItem1 = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "antigravity",
                Title = "Orphan Task 1",
                Surface = AgentSurface.Gui,
                WorkspaceId = orphan1.Id,
            };
            projects.AddItem(project, orphanItem1, activate: false);

            var orphanItem2 = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "antigravity",
                Title = "Orphan Task 2",
                Surface = AgentSurface.Gui,
                WorkspaceId = orphan2.Id,
            };
            projects.AddItem(project, orphanItem2, activate: false);

            var panel = AppHost.Get<ProjectPanelViewModel>();
            Dispatcher.UIThread.RunJobs();

            // Groups should be: Default, feat/payment (user worktree), and ONE consolidated Delegated Archive (NOT 3 separate collab/* headers).
            Assert.Equal(3, panel.WorkspaceGroups.Count);
            Assert.True(panel.WorkspaceGroups[0].IsDefault);
            Assert.Equal(userWs.Id, panel.WorkspaceGroups[1].Workspace?.Id);
            Assert.True(panel.WorkspaceGroups[2].IsDelegatedArchive);
            Assert.Equal(2, panel.WorkspaceGroups[2].Items.Count);
            Assert.DoesNotContain(panel.WorkspaceGroups, g => g.Workspace?.Id == liveDelegatedWs.Id);

            // Live child is nested under parent with Cloud icon, short branch "agy-8097", and zero self-origin clutter.
            var parentRow = Assert.Single(panel.WorkspaceGroups[0].Items, r => r.Id == parent.Id);
            var childRow = Assert.Single(parentRow.SpawnedChildren, r => r.Id == child.Id);
            Assert.True(childRow.HasHostBadge);
            Assert.True(childRow.IsCloudHost);
            Assert.Equal(LucideIconKind.Cloud, childRow.HostIconKind);
            Assert.Equal("Octopus Cloud", childRow.HostBadge);
            Assert.Equal("agy-8097", childRow.ShortBranchLabel);
            Assert.False(childRow.HasOrigin);
            Assert.True(childRow.HasMetaLine);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task InspectWorkspaces_lists_remote_device_worktrees_under_remote_filter_and_hides_reveal()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-redesign-inspect-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var cleanup = AppHost.Get<IWorkspaceCleanupService>();
            var project = projects.AddProject(dir, "InspectRemoteDemo");

            var fetchedRemote = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "collab/agy-9001",
                Branch = "collab/agy-9001",
                Path = "/workspace/collab/agy-9001",
                IsDelegated = true,
                SyncState = WorkspaceSyncState.Fetched,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = "cloud-1",
                    HostName = "Octopus Cloud",
                    IsCloud = true,
                    RemoteProjectId = "rp-1",
                    RemoteWorkspaceId = "rws-1",
                },
            });

            var unfetchedRemote = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "collab/agy-9002",
                Branch = "collab/agy-9002",
                Path = "/workspace/collab/agy-9002",
                IsDelegated = true,
                SyncState = WorkspaceSyncState.Unfetched,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = "peer-1",
                    HostName = "Workstation",
                    IsCloud = false,
                    RemoteProjectId = "rp-2",
                    RemoteWorkspaceId = "rws-2",
                },
            });

            var vm = new InspectWorkspacesViewModel(cleanup, projects, fileOpener: null, deleteMergedBranch: true);
            await vm.LoadAsync();

            vm.Filter = "remote";
            Assert.Equal(2, vm.Filtered.Count);

            var cloudRow = Assert.Single(vm.Filtered, r => r.Candidate.Workspace.Id == fetchedRemote.Id);
            Assert.True(cloudRow.IsOnOtherDevice);
            Assert.True(cloudRow.IsDeviceCloud);
            Assert.Equal(LucideIconKind.Cloud, cloudRow.DeviceIconKind);
            Assert.True(cloudRow.IsRemoteFetched);
            Assert.True(cloudRow.IsRecommended);
            Assert.False(cloudRow.CanReveal);

            var peerRow = Assert.Single(vm.Filtered, r => r.Candidate.Workspace.Id == unfetchedRemote.Id);
            Assert.True(peerRow.IsOnOtherDevice);
            Assert.False(peerRow.IsDeviceCloud);
            Assert.Equal(LucideIconKind.Monitor, peerRow.DeviceIconKind);
            Assert.True(peerRow.IsRemotePendingFetch);
            Assert.True(peerRow.RequiresForceWarning);
            Assert.False(peerRow.CanReveal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
