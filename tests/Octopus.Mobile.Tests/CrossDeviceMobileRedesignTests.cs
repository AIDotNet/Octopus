using AwA.Arc;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression &amp; verification suite for P3 mobile cross-device UI redesign (design/29 §5):
/// self-origin suppression, hibernated Cloud in DeviceSwitcher, approval safety headers, delegated worktree chip
/// consolidation, 1-level parent-child nesting, transparent cross-host session jump, and Context Strip + safe removal.
/// </summary>
public sealed class CrossDeviceMobileRedesignTests
{
    [Fact]
    public void SessionRow_suppresses_self_origin_and_exposes_cloud_execution_and_short_branch()
    {
        var mac = new RemoteHost("dev-mac", "Token的Mac", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(mac, "p1", "Octopus", "~/code/Octopus");
        var mirrored = new RemoteSession(project, "s-remote", SessionKind.Agent, "Bot Audit")
        {
            IsGui = true,
            WorkspaceId = "ws-1",
            WorkspaceBranch = "collab/agy-8097",
            OriginDeviceId = "dev-mac",
            OriginDevice = "Token的Mac",
            OriginSession = "主控",
            ExecutionHostId = "dev-cloud",
            ExecutionHostName = "Octopus Cloud",
            ExecutionHostIsCloud = true,
        };
        project.Sessions.Add(mirrored);

        using var row = new SessionRowViewModel(mirrored, _ => { });
        Assert.False(row.HasOrigin);
        Assert.True(row.HasExecutionDevice);
        Assert.Equal("Octopus Cloud", row.ExecutionDeviceName);
        Assert.True(row.ExecutionIsCloud);
        Assert.Equal(ArcIcons.Cloud, row.ExecutionDeviceIcon);
        Assert.Equal("agy-8097", row.ShortBranchLabel);
        Assert.Equal("agy-8097", row.WorkspaceBadgeText);
    }

    [Fact]
    public void DeviceSwitcher_includes_hibernated_cloud_with_cloud_icon_and_wake_pill()
    {
        using var phone = new Phone();
        var cloud = new RemoteHost("dev-cloud", "Octopus Cloud", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "cm-1",
            CloudState = "hibernated",
        };
        phone.Workspace.Hosts.Add(cloud);
        Phone.Pump();

        var hosts = (HostsViewModel)phone.Top<HostsPage>().Model();
        var cloudRow = Assert.Single(hosts.DeviceSwitcherRows, r => r.Host.Id == "dev-cloud");
        Assert.True(cloudRow.IsCloud);
        Assert.True(cloudRow.IsHibernated);
        Assert.True(cloudRow.ShowWakePill);
        Assert.Equal(ArcIcons.Cloud, cloudRow.RowIcon);
    }

    [Fact]
    public void Approval_card_surfaces_execution_host_branch_and_origin_for_safety()
    {
        var cloud = new RemoteHost("dev-cloud", "Octopus Cloud", HostLink.Relay, isPaired: true) { IsCloud = true };
        var project = new RemoteProject(cloud, "p1", "Octopus", "/workspace/Octopus") { DefaultBranch = "main" };
        var session = new RemoteSession(project, "s-1", SessionKind.Agent, "Deploy Fix")
        {
            IsGui = true,
            WorkspaceBranch = "collab/agy-8097",
            OriginDeviceId = "dev-mac",
            OriginDevice = "Token的Mac",
            OriginSession = "Lead",
        };
        project.Sessions.Add(session);
        cloud.Projects.Add(project);

        var approval = new RemotePendingApproval(
            Host: cloud,
            ItemId: session.Id,
            ProjectId: project.Id,
            ProjectName: project.Name,
            SessionTitle: session.Title,
            AgentId: "antigravity",
            EntryId: "e-1",
            Kind: "permission",
            Title: "Run git push",
            Detail: "git push origin collab/agy-8097",
            Warning: null,
            Options: [new RemoteApprovalOption("allow", "Allow", "allow_once")]);

        var card = new InboxApprovalCardViewModel(approval, (_, _) => Task.CompletedTask, _ => { });
        Assert.Equal("Octopus Cloud", card.ExecutionHostName);
        Assert.True(card.ExecutionIsCloud);
        Assert.Equal(ArcIcons.Cloud, card.ExecutionHostIcon);
        Assert.True(card.HasBranch);
        Assert.Equal("agy-8097", card.BranchName);
        Assert.True(card.HasOrigin);
        Assert.Contains("Token的Mac", card.OriginText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2, "ungrouped")]
    [InlineData(13, "grouped")]
    [InlineData(13, "flat")]
    public void HostPage_consolidates_delegated_worktree_chips_and_nests_children_under_parent(int childCount, string layout)
    {
        using var phone = new Phone();
        var host = phone.Workspace.Hosts[0];
        var project = new RemoteProject(host, "p-collab", "CollabRepo", "~/code/CollabRepo")
        {
            IsGitRepository = true,
            DefaultBranch = "main",
        };
        project.Workspaces.Add(new RemoteBranchWorkspace("ws-user", "feat/ui", "feat/ui", "~/wt/ui", IsDelegated: false));
        project.Workspaces.Add(new RemoteBranchWorkspace("ws-d1", "collab/agy-1", "collab/agy-1", "/cloud/1", IsDelegated: true, DeviceHostId: "cloud-1", DeviceHostName: "Octopus Cloud", DeviceIsCloud: true));
        project.Workspaces.Add(new RemoteBranchWorkspace("ws-d2", "collab/agy-2", "collab/agy-2", "/cloud/2", IsDelegated: true, DeviceHostId: "cloud-1", DeviceHostName: "Octopus Cloud", DeviceIsCloud: true));

        var parent = new RemoteSession(project, "s-parent", SessionKind.Agent, "Lead Orchestrator") { IsGui = true, Activity = SessionActivity.Idle };
        var child1 = new RemoteSession(project, "s-c1", SessionKind.Agent, "Worker 1") { IsGui = true, ParentItemId = parent.Id, WorkspaceId = "ws-d1", WorkspaceBranch = "collab/agy-1", Activity = SessionActivity.Idle };
        var child2 = new RemoteSession(project, "s-c2", SessionKind.Agent, "Worker 2") { IsGui = true, ParentItemId = parent.Id, WorkspaceId = "ws-d2", WorkspaceBranch = "collab/agy-2", Activity = SessionActivity.Idle };
        project.Sessions.Add(parent);
        project.Sessions.Add(child1);
        project.Sessions.Add(child2);
        for (var i = 3; i <= childCount; i++)
        {
            project.Sessions.Add(new RemoteSession(project, $"s-c{i}", SessionKind.Agent, $"Worker {i}")
            {
                IsGui = true,
                ParentItemId = parent.Id,
                Activity = SessionActivity.Idle,
            });
        }
        if (layout == "flat") host.ProjectGroups.Clear();
        if (layout == "grouped") project.GroupId = Assert.Single(host.ProjectGroups).Id;
        host.Projects.Clear();
        host.Projects.Add(project);

        phone.Shell.ShowHost(host);
        Phone.Settle();
        var hostVm = (HostViewModel)phone.Top<HostPage>().Model();
        if (layout == "grouped")
        {
            var group = Assert.Single(hostVm.VisibleProjectGroups);
            if (!group.IsExpanded) group.ToggleExpandedCommand.Execute(null);
            Phone.Settle();
        }
        var section = Assert.Single(hostVm.Sections, s => s.Project.Id == "p-collab");

        // WorkspaceTabs: All, Default, feat/ui, and ONE consolidated Delegated chip (not 2 separate collab/* tabs).
        Assert.Equal(4, section.WorkspaceTabs.Count);
        Assert.Contains(section.WorkspaceTabs, t => t.Key == ProjectSectionViewModel.DelegatedWorkspaceKey);
        Assert.DoesNotContain(section.WorkspaceTabs, t => t.Key == "ws-d1" || t.Key == "ws-d2");

        // All children idle -> parent starts collapsed with a count toggle; tapping expands indented child rows.
        Assert.Single(section.DisplayedSessions);
        var parentRow = section.DisplayedSessions[0];
        Assert.Equal("s-parent", parentRow.Session.Id);
        Assert.True(parentRow.HasChildren);
        Assert.Equal(childCount, parentRow.ChildCount);

        var toggle = Assert.Single(phone.Screen.Root.WithClass("childrenToggleBtn"), Screen.IsShown);
        phone.Screen.Tap(toggle);
        Phone.Settle();
        Assert.Same(hostVm, phone.Top<HostPage>().Model());
        Assert.Equal(childCount + 1, section.DisplayedSessions.Count);
        Assert.False(section.DisplayedSessions[0].IsChildRow);
        Assert.All(section.DisplayedSessions.Skip(1), row => Assert.True(row.IsChildRow));
        Assert.True(phone.Screen.Shows(child1.Title));

        phone.Screen.Tap(Assert.Single(phone.Screen.Root.WithClass("childrenToggleBtn"), Screen.IsShown));
        Phone.Settle();
        Assert.Same(hostVm, phone.Top<HostPage>().Model());
        Assert.Single(section.DisplayedSessions);
        Assert.False(phone.Screen.Shows(child1.Title));

        var title = phone.Screen.FindText(parent.Title);
        Assert.NotNull(title);
        phone.Screen.Tap(title);
        Assert.True(Phone.Until(() => phone.Shell.Top is Conversations.ConversationPage));
    }

    [Fact]
    public void MobileShell_transparently_routes_mirrored_session_to_real_execution_host()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        var cloud = new RemoteHost("dev-cloud", "Octopus Cloud", HostLink.Relay, isPaired: true) { IsCloud = true };
        var cloudProject = new RemoteProject(cloud, "cp-1", "Octopus", "/workspace/Octopus");
        var realSession = new RemoteSession(cloudProject, "shared-item-id", SessionKind.Agent, "Real Cloud Task") { IsGui = true };
        cloudProject.Sessions.Add(realSession);
        cloud.Projects.Add(cloudProject);
        phone.Workspace.Hosts.Add(cloud);

        var macProject = mac.Projects[0];
        var mirrored = new RemoteSession(macProject, "shared-item-id", SessionKind.Agent, "Real Cloud Task")
        {
            IsGui = true,
            ExecutionHostId = cloud.Id,
            ExecutionHostName = cloud.Name,
            ExecutionHostIsCloud = true,
        };
        macProject.Sessions.Add(mirrored);

        var resolved = phone.Shell.ResolveExecutableSession(mirrored);
        Assert.Same(realSession, resolved);
    }

    [Fact]
    public void SessionWorkspace_declutters_subtitle_shows_context_strip_with_cross_host_parent_and_confirms_removal()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        var macParent = mac.Projects[0].Sessions[0];

        var cloud = new RemoteHost("dev-cloud", "Octopus Cloud", HostLink.Relay, isPaired: true) { IsCloud = true };
        var cloudProject = new RemoteProject(cloud, "cp-1", "Octopus", "/workspace/Octopus");
        var ws = new RemoteBranchWorkspace("ws-1", "collab/agy-8097", "collab/agy-8097", "/workspace/wt", IsDelegated: true, SyncState: "fetched");
        cloudProject.Workspaces.Add(ws);
        var child = new RemoteSession(cloudProject, "child-1", SessionKind.Agent, "Audit Task")
        {
            IsGui = true,
            WorkspaceId = ws.Id,
            WorkspaceBranch = ws.Branch,
            OriginDeviceId = mac.Id,
            OriginDevice = mac.Name,
            OriginSession = macParent.Title,
            OriginSessionId = macParent.Id,
        };
        cloudProject.Sessions.Add(child);
        cloud.Projects.Add(cloudProject);
        phone.Workspace.Hosts.Add(cloud);

        var actions = new SessionActionsViewModel(phone.Workspace, phone.Shell, child);
        using var wsVm = new SessionWorkspaceViewModel(child, phone.Workspace, phone.Shell, actions, backCommand: new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));

        // Subtitle is concise (Cloud + Project / short branch) and does not embed OriginText.
        Assert.Contains("Octopus Cloud", wsVm.Subtitle, StringComparison.Ordinal);
        Assert.Contains("agy-8097", wsVm.Subtitle, StringComparison.Ordinal);
        Assert.DoesNotContain(mac.Name, wsVm.Subtitle, StringComparison.Ordinal);

        // Context strip surfaces origin and resolves cross-host parent session for 1-tap jump back.
        Assert.True(wsVm.ShowCrossDeviceStrip);
        Assert.True(wsVm.HasOrigin);
        Assert.True(wsVm.HasParentSession);
        Assert.Same(macParent, wsVm.ParentSession);

        // Destructive workspace removal opens confirmation dialog instead of deleting immediately.
        wsVm.OpenBranchesCommand.Execute(null);
        var branchRow = Assert.Single(wsVm.WorkspaceBranches, b => !b.IsDefault);
        Assert.True(branchRow.CanRemove);
        branchRow.RemoveCommand.Execute(null);
        Assert.True(wsVm.IsRemoveWorkspaceConfirmOpen);
        Assert.Single(cloudProject.Workspaces);
    }
}
