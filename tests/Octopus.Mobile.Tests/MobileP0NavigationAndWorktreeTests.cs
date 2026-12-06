using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Account;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Terminal;
using TKCode.Arc.Mobile;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression suite for Task 2/5 (P0 bleeding fixes &amp; P1 navigation/lifecycle polish):
/// delete-account dialog mount, safe worktree preflight/removal, hibernated Cloud switcher &amp; error feedback,
/// cross-device worktree routing, mirrored Cloud session auto-wake, signed-out deep links, and navigation polish.
/// </summary>
public sealed class MobileP0NavigationAndWorktreeTests
{
    [AvaloniaFact]
    public void DeleteAccount_confirm_dialog_mounts_from_me_tab_and_from_account_sheet()
    {
        using var phone = new Phone();
        var page = phone.Top<HostsPage>();
        var vm = (HostsViewModel)page.DataContext!;
        var activeHost = page.FindControl<Panel>("ActiveOverlayHost")!;
        var dialog = page.FindControl<Dialog>("DeleteAccountConfirmDialog")!;

        Assert.Null(dialog.Parent);

        // Path 1: From Me tab button -> RequestDeleteAccountCommand
        vm.SelectedTab = HostsViewModel.TabAccount;
        Phone.Pump();
        vm.RequestDeleteAccountCommand.Execute(null);
        Phone.Pump();

        Assert.True(vm.IsDeleteAccountConfirmOpen);
        Assert.Same(activeHost, dialog.Parent);
        Assert.True(dialog.IsOpen);

        // Close and test Path 2: From AccountSheet -> RequestDeleteAccountCommand
        vm.IsDeleteAccountConfirmOpen = false;
        vm.OpenAccountCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsAccountOpen);

        vm.RequestDeleteAccountCommand.Execute(null);
        Phone.Pump();
        Assert.False(vm.IsAccountOpen);
        Assert.True(vm.IsDeleteAccountConfirmOpen);
        Assert.Same(activeHost, dialog.Parent);
        Assert.True(dialog.IsOpen);
    }

    [Fact]
    public void MobileRemote_hello_declares_workspaces_v2_capability()
    {
        Assert.Contains(RemoteMethods.CapabilityWorkspaces, MobileRemote.Hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityWorkspacesV2, MobileRemote.Hello.Capabilities);
    }

    [AvaloniaFact]
    public async Task ProjectHub_workspace_removal_preflights_defaults_to_non_force_and_requires_second_confirm_when_blocked()
    {
        var host = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus") { IsGitRepository = true, DefaultBranch = "main" };
        var cleanWs = new RemoteBranchWorkspace("ws-clean", "feat/clean", "feat/clean", "~/wt/clean");
        var dirtyWs = new RemoteBranchWorkspace("ws-dirty", "feat/dirty", "feat/dirty", "~/wt/dirty", IsDelegated: true);
        var unfetchedWs = new RemoteBranchWorkspace("ws-remote", "collab/agy-1", "collab/agy-1", "/cloud/wt", IsDelegated: true, DeviceHostId: "cloud", DeviceHostName: "Octopus Cloud", DeviceIsCloud: true, SyncState: "unfetched");
        project.Workspaces.Add(cleanWs);
        project.Workspaces.Add(dirtyWs);
        project.Workspaces.Add(unfetchedWs);
        host.Projects.Add(project);

        var workspace = new StubWorkspace(host)
        {
            StatusHandler = (_, ws) => Task.FromResult<RemoteWorkspaceStatus?>(ws.Id switch
            {
                "ws-dirty" => new RemoteWorkspaceStatus(true, ws.Branch, ChangedFiles: 3, Ahead: 0, RunningItems: 1),
                "ws-remote" => new RemoteWorkspaceStatus(true, ws.Branch, ChangedFiles: 0, Ahead: 2, RunningItems: 0),
                _ => new RemoteWorkspaceStatus(true, ws.Branch, ChangedFiles: 0, Ahead: 0, RunningItems: 0),
            }),
            RemoveHandler = (p, ws, force, _) =>
            {
                if (!force && ws.Id == "ws-dirty")
                {
                    var st = new RemoteWorkspaceStatus(true, ws.Branch, ChangedFiles: 3, RunningItems: 1);
                    throw new WorkspaceRemovalBlockedException(RemoteWorkspace.DescribeBlockedRemoval(ws, st), st);
                }
                p.Workspaces.Remove(ws);
                return Task.CompletedTask;
            },
        };
        var nav = new RecordingNavigator();
        using var hub = new ProjectHubViewModel(project, workspace, nav, ProjectHubViewModel.TabWorkspaces);

        // 1. Clean workspace -> single confirm calls force: false and removes it.
        hub.Workspaces.Single(w => w.Workspace.Id == "ws-clean").RemoveCommand.Execute(null);
        await hub.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Equal([("ws-clean", false)], workspace.RemoveCalls);
        Assert.False(hub.IsRemoveWorkspaceConfirmOpen);
        Assert.DoesNotContain(project.Workspaces, w => w.Id == "ws-clean");

        // 2. Dirty workspace -> first confirm sends force: false, host rejects, dialog stays open requiring explicit 2nd confirm.
        workspace.RemoveCalls.Clear();
        hub.Workspaces.Single(w => w.Workspace.Id == "ws-dirty").RemoveCommand.Execute(null);
        await hub.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Equal([("ws-dirty", false)], workspace.RemoveCalls);
        Assert.True(hub.IsRemoveWorkspaceConfirmOpen);
        Assert.True(hub.IsForceRemoveWorkspaceRequired);
        Assert.Contains("3", hub.RemoveWorkspaceConfirmBody, StringComparison.Ordinal);
        Assert.Contains(project.Workspaces, w => w.Id == "ws-dirty");

        // Explicit second confirm -> sends force: true and removes.
        await hub.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Equal([("ws-dirty", false), ("ws-dirty", true)], workspace.RemoveCalls);
        Assert.False(hub.IsRemoveWorkspaceConfirmOpen);
        Assert.False(hub.IsForceRemoveWorkspaceRequired);
        Assert.DoesNotContain(project.Workspaces, w => w.Id == "ws-dirty");

        // 3. Unfetched cross-device / ahead workspace -> preflight blocks BEFORE calling RemoveWorkspaceAsync at all!
        workspace.RemoveCalls.Clear();
        hub.Workspaces.Single(w => w.Workspace.Id == "ws-remote").RemoveCommand.Execute(null);
        await hub.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Empty(workspace.RemoveCalls);
        Assert.True(hub.IsRemoveWorkspaceConfirmOpen);
        Assert.True(hub.IsForceRemoveWorkspaceRequired);
        Assert.True(hub.HasWorkspaceNotice);

        // Explicit second confirm -> force: true removes it.
        await hub.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Equal([("ws-remote", true)], workspace.RemoveCalls);
        Assert.DoesNotContain(project.Workspaces, w => w.Id == "ws-remote");
    }

    [AvaloniaFact]
    public async Task SessionWorkspace_removal_defaults_to_non_force_and_localizes_fetch_back_failure()
    {
        var host = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus") { IsGitRepository = true, DefaultBranch = "main" };
        var ws = new RemoteBranchWorkspace("ws-1", "collab/agy-9", "collab/agy-9", "/cloud/wt", IsDelegated: true, DeviceHostId: "cloud", DeviceHostName: "Octopus Cloud", DeviceIsCloud: true, SyncState: "fetched");
        project.Workspaces.Add(ws);
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Worker");
        project.Sessions.Add(session);
        host.Projects.Add(project);

        var workspace = new StubWorkspace(host)
        {
            StatusHandler = (_, _) => Task.FromResult<RemoteWorkspaceStatus?>(new RemoteWorkspaceStatus(true, ws.Branch, ChangedFiles: 2, RunningItems: 0)),
            RemoveHandler = (p, target, force, _) =>
            {
                if (!force)
                {
                    var st = new RemoteWorkspaceStatus(true, target.Branch, ChangedFiles: 2);
                    throw new WorkspaceRemovalBlockedException(RemoteWorkspace.DescribeBlockedRemoval(target, st), st);
                }
                p.Workspaces.Remove(target);
                return Task.CompletedTask;
            },
            FetchBackHandler = (_, _, _) => Task.FromResult(new RemoteWorkspaceFetchResult(false, Error: null)),
        };
        var nav = new RecordingNavigator();
        var actions = new SessionActionsViewModel(workspace, nav, session);
        using var vm = new SessionWorkspaceViewModel(session, workspace, nav, actions, new RelayCommand(() => { }));

        vm.OpenBranchesCommand.Execute(null);
        var row = Assert.Single(vm.WorkspaceBranches, b => !b.IsDefault);

        // FetchBack failure with null error does not use hardcoded English "Fetch back failed."
        await row.FetchBackCommand.ExecuteAsync(null);
        Assert.True(vm.HasBranchesNotice);
        Assert.DoesNotContain("Fetch back failed.", vm.BranchesNotice!, StringComparison.Ordinal);

        // Remove blocked on first confirm -> stays open and asks for explicit force confirm.
        row.RemoveCommand.Execute(null);
        await vm.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Equal([("ws-1", false)], workspace.RemoveCalls);
        Assert.True(vm.IsRemoveWorkspaceConfirmOpen);
        Assert.True(vm.IsForceRemoveWorkspaceRequired);

        // Second confirm -> force: true removes it.
        await vm.ConfirmRemoveWorkspaceCommand.ExecuteAsync(null);
        Assert.Equal([("ws-1", false), ("ws-1", true)], workspace.RemoveCalls);
        Assert.False(vm.IsRemoveWorkspaceConfirmOpen);
        Assert.Empty(project.Workspaces);
    }

    [AvaloniaFact]
    public async Task ProjectHub_shows_unsupported_errors_and_guards_IsChangesClean_until_loaded()
    {
        var host = new RemoteHost("old", "Legacy Host", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus") { IsGitRepository = true };
        host.Projects.Add(project);

        var unsupported = new StubWorkspace(host) { FilesSupported = false, GitSupported = false };
        using var hubUnsupported = new ProjectHubViewModel(project, unsupported, new RecordingNavigator(), ProjectHubViewModel.TabFiles);
        Assert.True(hubUnsupported.HasFilesError);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.FilesUnsupportedHost), hubUnsupported.FilesError);

        hubUnsupported.SelectedTab = ProjectHubViewModel.TabChanges;
        Assert.True(hubUnsupported.HasChangesError);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.ChangesUnsupportedHost), hubUnsupported.ChangesError);
        Assert.False(hubUnsupported.IsChangesClean);

        // When git IS supported, IsChangesClean must be false before LoadChangesAsync finishes.
        var gate = new TaskCompletionSource<RemoteChanges>();
        var supported = new StubWorkspace(host)
        {
            FilesSupported = true,
            GitSupported = true,
            ChangesHandler = (_, _) => gate.Task,
        };
        using var hubSupported = new ProjectHubViewModel(project, supported, new RecordingNavigator(), ProjectHubViewModel.TabSessions);
        Assert.False(hubSupported.IsChangesClean);

        hubSupported.SelectedTab = ProjectHubViewModel.TabChanges;
        Assert.True(hubSupported.IsLoadingChanges);
        Assert.False(hubSupported.IsChangesClean);

        gate.SetResult(new RemoteChanges(true, "main", []));
        await Task.Yield();
        Phone.Pump();
        Assert.True(hubSupported.IsChangesClean);
    }

    [AvaloniaFact]
    public void HostsViewModel_opens_device_switcher_for_one_online_host_and_one_hibernated_cloud()
    {
        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var cloud = new RemoteHost("cloud", "Octopus Cloud", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "cm-1",
            CloudState = "hibernated",
        };
        var workspace = new StubWorkspace(mac, cloud);
        var nav = new RecordingNavigator();
        using var vm = new HostsViewModel(workspace, new DemoAccount(), nav);

        Assert.Single(vm.Online);
        Assert.Equal(2, vm.DeviceSwitcherRows.Count);
        Assert.True(vm.CanSwitchDevices);

        vm.OpenDeviceSwitcherCommand.Execute(null);
        Assert.True(vm.IsDeviceSwitcherOpen);
        Assert.Empty(nav.OpenedHosts);
    }

    [AvaloniaFact]
    public async Task HostViewModel_cloud_switch_exposes_loading_state_and_surfaces_wake_errors()
    {
        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var cloud = new RemoteHost("cloud", "Octopus Cloud", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "cm-1",
            CloudState = "hibernated",
        };
        var wakeGate = new TaskCompletionSource<RemoteHost?>();
        var workspace = new StubWorkspace(mac, cloud)
        {
            WakeCloudHandler = _ => wakeGate.Task,
        };
        var nav = new RecordingNavigator();
        using var vm = new HostViewModel(mac, workspace, nav);
        var notices = new List<string>();
        vm.Actions.Notice += notices.Add;

        var cloudRow = Assert.Single(vm.SwitcherDevices, r => r.Host.Id == "cloud");
        cloudRow.SelectCommand.Execute(null);

        Assert.True(vm.IsSwitchingHost);
        Assert.NotEmpty(notices);

        wakeGate.SetException(new IOException("cloud unreachable"));
        await Task.Yield();
        Phone.Pump();

        Assert.False(vm.IsSwitchingHost);
        Assert.True(vm.HasHostSwitchError);
        Assert.Contains("cloud unreachable", vm.HostSwitchError!, StringComparison.Ordinal);
        Assert.True(notices.Count >= 2);
    }

    [AvaloniaFact]
    public async Task HostsViewModel_approval_IOException_surfaces_error_on_card_and_keeps_card_for_retry()
    {
        var host = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Worker");
        project.Sessions.Add(session);
        host.Projects.Add(project);

        var approval = new RemotePendingApproval(
            Host: host,
            ItemId: session.Id,
            ProjectId: project.Id,
            ProjectName: project.Name,
            SessionTitle: session.Title,
            AgentId: "claude",
            EntryId: "e1",
            Kind: "permission",
            Title: "Run command",
            Detail: "dotnet test",
            Warning: null,
            Options: [new RemoteApprovalOption("allow", "Allow", "allow_once")]);

        var workspace = new StubWorkspace(host)
        {
            AcpInboxSupported = true,
            PendingApprovals = [approval],
            RespondApprovalHandler = (_, _) => throw new IOException("approval rpc timed out"),
        };
        using var vm = new HostsViewModel(workspace, new DemoAccount(), new RecordingNavigator());
        await vm.RefreshPendingApprovalsAsync();

        var card = Assert.Single(vm.PendingApprovals);
        await card.Options[0].ChooseCommand.ExecuteAsync(null);

        Assert.Single(vm.PendingApprovals);
        Assert.True(vm.HasApprovalError);
        Assert.Contains("approval rpc timed out", vm.ApprovalErrorText!, StringComparison.Ordinal);
        Assert.True(card.HasError);
        Assert.True(card.HasWarning);
        Assert.Contains("approval rpc timed out", card.Warning!, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void CrossDevice_worktree_routes_files_and_changes_to_execution_host_or_warns_when_offline()
    {
        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var cloud = new RemoteHost("cloud", "Octopus Cloud", HostLink.Relay, isPaired: true) { IsCloud = true };
        var cloudProject = new RemoteProject(cloud, "cp-1", "Octopus", "/home/octo/Octopus") { IsGitRepository = true };
        cloud.Projects.Add(cloudProject);

        var macProject = new RemoteProject(mac, "mp-1", "Octopus", "~/code/Octopus") { IsGitRepository = true };
        var remoteWs = new RemoteBranchWorkspace(
            "ws-cloud", "collab/agy-1", "collab/agy-1", "/home/octo/.octopus/workspaces/Octopus/collab-agy-1",
            IsDelegated: true, DeviceHostId: "cloud", DeviceHostName: "Octopus Cloud", DeviceIsCloud: true);
        macProject.Workspaces.Add(remoteWs);
        var macSession = new RemoteSession(macProject, "s1", SessionKind.Agent, "Lead") { WorkspaceId = remoteWs.Id };
        macProject.Sessions.Add(macSession);
        mac.Projects.Add(macProject);

        var workspace = new StubWorkspace(mac, cloud);
        var nav = new RecordingNavigator();
        using var hub = new ProjectHubViewModel(macProject, workspace, nav, ProjectHubViewModel.TabWorkspaces);

        // Online target host -> routes to cloudProject (NOT macProject) with remote path.
        var row = Assert.Single(hub.Workspaces);
        row.OpenFilesCommand.Execute(null);
        row.OpenChangesCommand.Execute(null);
        Assert.Single(nav.FilesCalls);
        Assert.Same(cloud, nav.FilesCalls[0].Project.Host);
        Assert.Equal(remoteWs.Path, nav.FilesCalls[0].Folder);
        Assert.Single(nav.ChangesCalls);
        Assert.Same(cloud, nav.ChangesCalls[0].Project.Host);
        Assert.Equal(remoteWs.Path, nav.ChangesCalls[0].WorkspacePath);

        // SessionWorkspaceViewModel popover & branches sheet also route to execution host.
        var actions = new SessionActionsViewModel(workspace, nav, macSession);
        using var sessionWs = new SessionWorkspaceViewModel(macSession, workspace, nav, actions, new RelayCommand(() => { }));
        sessionWs.BrowseFilesCommand.Execute(null);
        Assert.Equal(2, nav.FilesCalls.Count);
        Assert.Same(cloud, nav.FilesCalls[1].Project.Host);

        // Now hibernate Cloud -> must NOT call ShowFiles/ShowChanges and must surface a clear notice.
        cloud.Link = HostLink.Offline;
        cloud.CloudState = "hibernated";
        nav.FilesCalls.Clear();
        nav.ChangesCalls.Clear();

        row.OpenFilesCommand.Execute(null);
        row.OpenChangesCommand.Execute(null);
        Assert.Empty(nav.FilesCalls);
        Assert.Empty(nav.ChangesCalls);
        Assert.True(hub.HasWorkspaceNotice);
        Assert.Contains("Octopus Cloud", hub.WorkspaceNotice!, StringComparison.Ordinal);

        var toastMessages = new List<string>();
        actions.Notice += toastMessages.Add;
        sessionWs.ViewChangesCommand.Execute(null);
        Assert.Empty(nav.ChangesCalls);
        Assert.Single(toastMessages);
        Assert.Contains("Octopus Cloud", toastMessages[0], StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task MobileShell_wakes_hibernated_cloud_when_opening_mirrored_session()
    {
        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var macProject = new RemoteProject(mac, "mp-1", "Octopus", "~/code/Octopus");
        var cloud = new RemoteHost("cloud", "Octopus Cloud", HostLink.Offline, isPaired: true)
        {
            IsCloud = true,
            CloudMachineId = "cm-1",
            CloudState = "hibernated",
        };
        var cloudProject = new RemoteProject(cloud, "cp-1", "Octopus", "/workspace/Octopus");
        var realSession = new RemoteSession(cloudProject, "shared-id", SessionKind.Agent, "Cloud Task") { IsGui = true };
        cloud.Projects.Add(cloudProject);

        var mirrored = new RemoteSession(macProject, "shared-id", SessionKind.Agent, "Cloud Task")
        {
            IsGui = true,
            ExecutionHostId = cloud.Id,
            ExecutionHostName = cloud.Name,
            ExecutionHostIsCloud = true,
        };
        macProject.Sessions.Add(mirrored);
        mac.Projects.Add(macProject);

        var wakeCalled = 0;
        var workspace = new StubWorkspace(mac, cloud)
        {
            WakeCloudHandler = target =>
            {
                wakeCalled++;
                target!.Link = HostLink.Relay;
                target.CloudState = "running";
                cloudProject.Sessions.Add(realSession);
                return Task.FromResult<RemoteHost?>(target);
            },
        };
        var shell = new MobileShell(workspace, new DemoAccount(), useBotHomeRoot: false);
        var window = new Window { Width = 390, Height = 844, Content = shell };
        window.Show();
        try
        {
            Phone.Settle();
            shell.ShowSession(mirrored);
            Assert.NotNull(shell.PendingMirroredWakeTask);
            await shell.PendingMirroredWakeTask!;
            Phone.Settle();

            Assert.Equal(1, wakeCalled);
            var detail = Assert.IsType<SessionDetailPage>(shell.Top);
            Assert.Same(realSession, ((SessionDetailViewModel)detail.DataContext!).Session);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SignedOut_deep_links_open_relay_immediately_and_defer_pair_and_bot_import_until_signed_in()
    {
        // 1. Relay deep link works while signed out -> opens CustomServerPage immediately.
        using (var phone = new Phone(signedIn: false))
        {
            phone.Top<WelcomePage>();
            phone.Shell.HandleDeepLink(new Uri("octopus://relay?url=https%3A%2F%2Frelay.example.com"));
            Phone.Settle();
            Assert.IsType<CustomServerPage>(phone.Shell.Top);
        }

        // 2. Pair deep link while signed out -> deferred until sign-in completes, then opens AddHostPage.
        using (var phone = new Phone(signedIn: false))
        {
            phone.Shell.HandleDeepLink(new Uri("octopus://pair?host=192.168.1.9:7420"));
            Phone.Settle();
            Assert.IsType<WelcomePage>(phone.Shell.Top);

            phone.Account.VerifyEmailSignInAsync("ada@example.com", "123456").GetAwaiter().GetResult();
            Phone.Settle();
            Assert.IsType<AddHostPage>(phone.Shell.Top);
        }

        // 3. Bot import deep link while signed out -> deferred until sign-in completes, then switches to Bots tab & opens import sheet.
        using (var phone = new Phone(signedIn: false))
        {
            const string botUri = "octopus://bot/import?name=Helper";
            phone.Shell.HandleDeepLink(new Uri(botUri));
            Phone.Settle();
            Assert.IsType<WelcomePage>(phone.Shell.Top);

            phone.Account.VerifyEmailSignInAsync("ada@example.com", "123456").GetAwaiter().GetResult();
            Phone.Settle();
            var hostsPage = phone.Top<HostsPage>();
            var hostsVm = (HostsViewModel)hostsPage.DataContext!;
            Assert.Equal(HostsViewModel.TabBots, hostsVm.SelectedTab);
            Assert.True(hostsVm.Bots.IsImportOpen);
            Assert.Equal(botUri, hostsVm.Bots.ImportLink);
        }
    }

    [AvaloniaFact]
    public void NavigationStack_defers_OnClosed_until_after_detach_and_respects_system_back_gesture_flag()
    {
        var stack = new MobileNavigationStack();
        var root = new Border();
        var page = new ClosableProbePage();
        stack.Root = root;
        stack.Push(page);

        var prev = MobileNavigationStack.UsesSystemBackGesture;
        try
        {
            MobileNavigationStack.UsesSystemBackGesture = true;
            Assert.False(stack.CanStartSwipeAt(4));

            MobileNavigationStack.UsesSystemBackGesture = false;
            Assert.True(stack.CanStartSwipeAt(4));
        }
        finally
        {
            MobileNavigationStack.UsesSystemBackGesture = prev;
        }

        Assert.Equal(0, page.ClosedCount);
        Assert.True(stack.Pop());
        Assert.Equal(1, page.ClosedCount);
        Assert.True(page.WasDetachedWhenClosed);

        // When attached to a live window with Full motion, OnClosed must wait until Pop animation finishes and detaches.
        var animatedStack = new MobileNavigationStack();
        var animatedRoot = new Border();
        var animatedPage = new ClosableProbePage();
        animatedStack.Root = animatedRoot;
        var window = new Window { Width = 390, Height = 844, Content = animatedStack };
        window.Show();
        try
        {
            Phone.Pump();
            animatedStack.Push(animatedPage);
            Phone.Settle();
            Assert.Equal(0, animatedPage.ClosedCount);

            Assert.True(animatedStack.Pop());
            // Immediately after Pop starts animating, page is still attached and not closed (no flicker).
            Assert.Equal(0, animatedPage.ClosedCount);
            Assert.NotNull(animatedPage.Parent);

            Assert.True(Phone.Until(() => animatedPage.ClosedCount == 1));
            Assert.True(animatedPage.WasDetachedWhenClosed);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FolderPicker_closes_safely_and_does_not_pop_parent_if_closed_during_ChooseAsync()
    {
        var host = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true);
        var createGate = new TaskCompletionSource<RemoteProject>();
        var workspace = new StubWorkspace(host)
        {
            BrowseFolderHandler = (_, _) => Task.FromResult(new RemoteFolderListing("/Users/demo/code", "/Users/demo", "/", "/Users/demo", [], [])),
            CreateProjectHandler = (_, _) => createGate.Task,
        };
        var nav = new RecordingNavigator();
        var createdCalled = false;
        var vm = new FolderPickerViewModel(host, workspace, nav, _ => createdCalled = true);
        var page = new FolderPickerPage(vm);
        Assert.IsAssignableFrom<IClosablePage>(page);

        await vm.LoadAsync();
        Assert.True(vm.CanChoose);

        var chooseTask = vm.ChooseCommand.ExecuteAsync(null);
        // Simulate user pressing back before CreateProjectAsync returns.
        page.OnClosed();
        createGate.SetResult(new RemoteProject(host, "p-new", "code", "/Users/demo/code"));
        await chooseTask;

        Assert.Equal(0, nav.BackCount);
        Assert.False(createdCalled);
    }

    [AvaloniaFact]
    public void MobileShell_prevents_duplicate_pushes_and_same_session_replaces()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        var project = mac.Projects[0];
        var session = project.Sessions[0];

        phone.Shell.ShowFiles(project, project.Path);
        var depthAfterFiles = phone.Shell.Stack!.Depth;
        phone.Shell.ShowFiles(project, project.Path);
        Assert.Equal(depthAfterFiles, phone.Shell.Stack.Depth);

        phone.Shell.ShowChanges(project, null);
        var depthAfterChanges = phone.Shell.Stack.Depth;
        phone.Shell.ShowChanges(project, null);
        Assert.Equal(depthAfterChanges, phone.Shell.Stack.Depth);

        phone.Shell.ShowFolderPicker(mac);
        var depthAfterFolder = phone.Shell.Stack.Depth;
        phone.Shell.ShowFolderPicker(mac);
        Assert.Equal(depthAfterFolder, phone.Shell.Stack.Depth);

        phone.Shell.ShowAddHost();
        var depthAfterAdd = phone.Shell.Stack.Depth;
        phone.Shell.ShowAddHost();
        Assert.Equal(depthAfterAdd, phone.Shell.Stack.Depth);

        phone.Shell.ShowSession(session);
        Phone.Settle();
        var firstSessionPage = phone.Shell.Top;
        phone.Shell.ReplaceSession(session);
        Assert.Same(firstSessionPage, phone.Shell.Top);
    }

    [AvaloniaFact]
    public void SessionWorkspaceOverlay_preserves_canonical_z_order_regardless_of_mount_order()
    {
        using var phone = new Phone();
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[0];
        var actions = new SessionActionsViewModel(phone.Workspace, phone.Shell, session);
        using var vm = new SessionWorkspaceViewModel(session, phone.Workspace, phone.Shell, actions, new RelayCommand(() => { }));

        var overlay = new SessionWorkspaceOverlay { DataContext = vm };
        var activeHost = overlay.FindControl<Panel>("ActiveOverlayHost")!;
        var branchesSheet = overlay.FindControl<Sheet>("BranchesSheet")!;
        var removeDialog = overlay.FindControl<Dialog>("RemoveWorkspaceConfirmDialog")!;

        // Mount RemoveWorkspaceConfirmDialog FIRST, then BranchesSheet -> dialog must stay ABOVE BranchesSheet!
        vm.IsRemoveWorkspaceConfirmOpen = true;
        vm.IsBranchesSheetOpen = true;

        var branchesIndex = activeHost.Children.IndexOf(branchesSheet);
        var dialogIndex = activeHost.Children.IndexOf(removeDialog);
        Assert.True(branchesIndex >= 0);
        Assert.True(dialogIndex > branchesIndex);
    }

    [AvaloniaFact]
    public void ProjectGroup_quick_chip_and_global_search_hit_open_HostPage_with_group_filter_applied()
    {
        using var phone = new Phone();
        var hostsVm = (HostsViewModel)phone.Top<HostsPage>().DataContext!;
        var groupChip = Assert.Single(hostsVm.WorkspaceQuickChips, c => c.IsGroup);

        // 1. Quick chip click -> HostPage filtered to "g-core".
        groupChip.OpenCommand.Execute(null);
        Phone.Settle();
        var hostVm = (HostViewModel)phone.Top<HostPage>().DataContext!;
        Assert.Equal("g-core", hostVm.SelectedProjectGroupKey);

        // 2. Back to root, then Global Quick Search group hit -> HostPage filtered to "g-core".
        phone.Shell.Back();
        Phone.Settle();
        hostsVm.QuickSearch.Open();
        hostsVm.QuickSearch.Query = "核心产品";
        var groupHit = Assert.Single(hostsVm.QuickSearch.Results, r => r.Title == "核心产品");
        groupHit.OpenCommand.Execute(null);
        Phone.Settle();
        var hostVm2 = (HostViewModel)phone.Top<HostPage>().DataContext!;
        Assert.Equal("g-core", hostVm2.SelectedProjectGroupKey);
    }

    [Fact]
    public void MobileSettings_writes_atomically_without_leaving_temp_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-mobile-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new MobileSettings(dir, "https://octoterm.si");
            settings.Use("https://custom.relay.example");
            settings.LocalOnly = true;

            var reloaded = new MobileSettings(dir, "https://octoterm.si");
            Assert.Equal("https://custom.relay.example", reloaded.Custom);
            Assert.True(reloaded.LocalOnly);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class ClosableProbePage : Border, IClosablePage
    {
        public int ClosedCount { get; private set; }
        public bool WasDetachedWhenClosed { get; private set; }

        public void OnClosed()
        {
            ClosedCount++;
            WasDetachedWhenClosed = Parent is null;
        }
    }

    private sealed class RecordingNavigator : INavigator
    {
        public List<RemoteHost> OpenedHosts { get; } = [];
        public List<(RemoteProject Project, string? Folder)> FilesCalls { get; } = [];
        public List<(RemoteProject Project, string? WorkspacePath)> ChangesCalls { get; } = [];
        public int BackCount { get; private set; }

        public void ShowHost(RemoteHost host) => OpenedHosts.Add(host);
        public void ReplaceHost(RemoteHost host) => OpenedHosts.Add(host);
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) => FilesCalls.Add((project, folder));
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) => ChangesCalls.Add((project, workspacePath));
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() => BackCount++;
    }

    private sealed class StubWorkspace : IRemoteWorkspace
    {
        public StubWorkspace(params RemoteHost[] hosts)
        {
            Hosts = [.. hosts];
        }

        public ObservableCollection<RemoteHost> Hosts { get; }
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public bool FilesSupported { get; set; } = true;
        public bool GitSupported { get; set; } = true;
        public bool AcpInboxSupported { get; set; }
        public IReadOnlyList<RemotePendingApproval> PendingApprovals { get; set; } = [];
        public List<(string WorkspaceId, bool Force)> RemoveCalls { get; } = [];

        public Func<RemoteProject, RemoteBranchWorkspace, Task<RemoteWorkspaceStatus?>>? StatusHandler { get; set; }
        public Func<RemoteProject, RemoteBranchWorkspace, bool, bool, Task>? RemoveHandler { get; set; }
        public Func<RemoteProject, RemoteBranchWorkspace, bool, Task<RemoteWorkspaceFetchResult>>? FetchBackHandler { get; set; }
        public Func<RemoteProject, string?, Task<RemoteChanges>>? ChangesHandler { get; set; }
        public Func<RemoteHost?, Task<RemoteHost?>>? WakeCloudHandler { get; set; }
        public Func<RemotePendingApproval, string, Task>? RespondApprovalHandler { get; set; }
        public Func<RemoteHost, string?, Task<RemoteFolderListing>>? BrowseFolderHandler { get; set; }
        public Func<RemoteHost, string, Task<RemoteProject>>? CreateProjectHandler { get; set; }

        public bool SupportsFiles(RemoteHost host) => FilesSupported;
        public bool SupportsGit(RemoteHost host) => GitSupported;
        public bool SupportsAcpInbox(RemoteHost host) => AcpInboxSupported;

        public Task<RemoteWorkspaceStatus?> GetWorkspaceStatusAsync(RemoteProject project, RemoteBranchWorkspace workspace, CancellationToken cancellationToken = default) =>
            StatusHandler is not null ? StatusHandler(project, workspace) : Task.FromResult<RemoteWorkspaceStatus?>(null);

        public Task RemoveWorkspaceAsync(RemoteProject project, RemoteBranchWorkspace workspace, bool force = false, bool deleteBranch = false, CancellationToken cancellationToken = default)
        {
            RemoveCalls.Add((workspace.Id, force));
            if (RemoveHandler is not null) return RemoveHandler(project, workspace, force, deleteBranch);
            project.Workspaces.Remove(workspace);
            return Task.CompletedTask;
        }

        public Task<RemoteWorkspaceFetchResult> FetchBackWorkspaceAsync(RemoteProject project, RemoteBranchWorkspace workspace, bool commitDirty = true, CancellationToken cancellationToken = default) =>
            FetchBackHandler is not null
                ? FetchBackHandler(project, workspace, commitDirty)
                : Task.FromResult(new RemoteWorkspaceFetchResult(true, "fetched-branch"));

        public Task<RemoteChanges> GetChangesAsync(RemoteProject project, string? workspacePath, CancellationToken cancellationToken = default) =>
            ChangesHandler is not null
                ? ChangesHandler(project, workspacePath)
                : Task.FromResult(new RemoteChanges(true, "main", []));

        public Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default) =>
            WakeCloudHandler is not null ? WakeCloudHandler(host) : Task.FromResult(host);

        public Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            Task.FromResult(PendingApprovals);

        public Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId, CancellationToken cancellationToken = default) =>
            RespondApprovalHandler is not null ? RespondApprovalHandler(approval, optionId) : Task.CompletedTask;

        public Task<RemoteFolderListing> BrowseFolderAsync(RemoteHost host, string? path, CancellationToken cancellationToken = default) =>
            BrowseFolderHandler is not null
                ? BrowseFolderHandler(host, path)
                : Task.FromResult(new RemoteFolderListing("/Users/demo", "/", "/", "/Users/demo", [], []));

        public Task<RemoteProject> CreateProjectAsync(RemoteHost host, string path, CancellationToken cancellationToken = default) =>
            CreateProjectHandler is not null
                ? CreateProjectHandler(host, path)
                : Task.FromResult(new RemoteProject(host, "p-new", "new", path));

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessOutcome.Granted);

        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteSession(project, "s-new", SessionKind.Terminal, "zsh"));

        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
            throw new NotSupportedException();

        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
    }
}
