using System.Collections.ObjectModel;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobilePresenceAndReconnectTests
{
    [Fact]
    public void PairedHost_OnlineOnRelayWhileConnecting_StaysInOnlineSectionAndShowsConnecting()
    {
        var workspace = new ReconnectSpyWorkspace();
        var host = new RemoteHost("host-1", "MacBook Pro", HostLink.Offline, isPaired: true)
        {
            IsAccountOnline = true,
            IsConnecting = true,
        };
        workspace.Hosts.Add(host);

        var vm = new HostsViewModel(workspace, new DemoAccount(), new NoOpNavigator());

        Assert.Single(vm.Online);
        Assert.Empty(vm.Offline);
        var row = vm.Online[0];
        Assert.False(row.IsDimmed);
        Assert.True(row.CanOpen);
        Assert.True(row.IsConnecting);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.LinkConnecting), row.Summary);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.LinkConnecting), row.PillText);
    }

    [Fact]
    public void PairedHost_OnlineOnRelayWhileDisconnected_TapTriggersReconnect()
    {
        var workspace = new ReconnectSpyWorkspace();
        var host = new RemoteHost("host-2", "Studio Mac", HostLink.Offline, isPaired: true)
        {
            IsAccountOnline = true,
            IsConnecting = false,
        };
        workspace.Hosts.Add(host);

        var vm = new HostsViewModel(workspace, new DemoAccount(), new NoOpNavigator());

        Assert.Single(vm.Online);
        var row = vm.Online[0];
        Assert.False(row.IsDimmed);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.LinkTapToReconnect), row.Summary);

        row.OpenCommand.Execute(null);
        Assert.Equal(["host-2"], workspace.ReconnectedHostIds);
    }

    [Fact]
    public void PairedHost_OfflineOnRelay_RemainsTappableToReconnect()
    {
        var workspace = new ReconnectSpyWorkspace();
        var host = new RemoteHost("host-3", "Work PC", HostLink.Offline, isPaired: true)
        {
            IsAccountOnline = false,
            IsConnecting = false,
        };
        workspace.Hosts.Add(host);

        var vm = new HostsViewModel(workspace, new DemoAccount(), new NoOpNavigator());

        Assert.Empty(vm.Online);
        Assert.Single(vm.Offline);
        var row = vm.Offline[0];
        Assert.True(row.IsDimmed);
        Assert.True(row.CanOpen);

        row.OpenCommand.Execute(null);
        Assert.Equal(["host-3"], workspace.ReconnectedHostIds);
    }

    [Fact]
    public async Task DisconnectAlert_Reconnect_ShowsLoadingUntilHostReconnectFinishes()
    {
        var workspace = new ReconnectSpyWorkspace
        {
            ReconnectHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var host = new RemoteHost("host-4", "Studio Mac", HostLink.Offline, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
        project.Sessions.Add(new RemoteSession(project, "s1", SessionKind.Agent, "Build") { Activity = SessionActivity.Working });
        host.Projects.Add(project);
        workspace.Hosts.Add(host);

        var vm = new HostsViewModel(workspace, new DemoAccount(), new NoOpNavigator());
        var alert = Assert.Single(vm.DisconnectedHostAlerts);
        Assert.False(alert.IsReconnecting);

        var running = alert.ReconnectCommand.ExecuteAsync(null);
        Assert.True(alert.IsReconnecting);
        Assert.False(alert.ReconnectCommand.CanExecute(null));
        Assert.Equal(["host-4"], workspace.ReconnectedHostIds);

        workspace.ReconnectHold.SetResult();
        await running;
        Assert.False(alert.IsReconnecting);
        Assert.True(alert.ReconnectCommand.CanExecute(null));
        Assert.Equal(0, workspace.RefreshCount);
    }

    [Fact]
    public async Task DisconnectAlert_Reconnect_ResetsBusyStateWhenReconnectThrows()
    {
        var workspace = new ReconnectSpyWorkspace
        {
            ReconnectFailure = new IOException("relay unreachable"),
        };
        var host = new RemoteHost("host-5", "Studio Mac", HostLink.Offline, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
        project.Sessions.Add(new RemoteSession(project, "s1", SessionKind.Agent, "Build") { Activity = SessionActivity.Working });
        host.Projects.Add(project);
        workspace.Hosts.Add(host);

        var vm = new HostsViewModel(workspace, new DemoAccount(), new NoOpNavigator());
        var alert = Assert.Single(vm.DisconnectedHostAlerts);

        await Assert.ThrowsAsync<IOException>(() => alert.ReconnectCommand.ExecuteAsync(null));
        Assert.False(alert.IsReconnecting);
        Assert.True(alert.ReconnectCommand.CanExecute(null));
    }

    private sealed class ReconnectSpyWorkspace : IRemoteWorkspace
    {
        private readonly DemoWorkspace _inner = new(localOnly: true);

        public List<string> ReconnectedHostIds { get; } = [];
        public TaskCompletionSource? ReconnectHold { get; set; }
        public Exception? ReconnectFailure { get; set; }
        public int RefreshCount { get; private set; }

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;

        public async Task ReconnectHostAsync(string hostId)
        {
            ReconnectedHostIds.Add(hostId);
            if (ReconnectFailure is { } failure)
            {
                throw failure;
            }
            if (ReconnectHold is { } hold)
            {
                await hold.Task;
            }
        }

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            _inner.AccessWithPasswordAsync(host, password, cancellationToken);

        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            _inner.CreateSessionAsync(project, request, cancellationToken);

        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => _inner.OpenTerminal(session);
        public Task ReplyAsync(RemoteSession session, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendKeysAsync(RemoteSession session, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => _inner.ClaimSizeAsync(session, columns, rows);
        public Task ReleaseSizeAsync(RemoteSession session) => _inner.ReleaseSizeAsync(session);
        public PairingAttempt BeginPairing(RemoteHost host) => _inner.BeginPairing(host);
        public PairingAttempt AddHost(string target) => _inner.AddHost(target);
        public Task RefreshAsync()
        {
            RefreshCount++;
            return Task.CompletedTask;
        }
        public Task RemoveHostAsync(RemoteHost host) => Task.CompletedTask;
        public Task RemoveDeviceAsync(AccountDevice device) => Task.CompletedTask;
    }

    private sealed class NoOpNavigator : INavigator
    {
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() { }
    }
}
