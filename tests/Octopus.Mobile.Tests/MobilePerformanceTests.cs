using System.Collections.ObjectModel;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Performance and reliability invariant tests:
/// shared immutable brush caching, zero visual-tree thrashing across repeated refreshes,
/// and per-host fault isolation during pending approval polling.
/// </summary>
public sealed class MobilePerformanceTests
{
    private sealed class FaultIsolatingWorkspace : IRemoteWorkspace
    {
        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => true;

        public Func<RemoteHost, Task<IReadOnlyList<RemotePendingApproval>>>? ListApprovalsHandler { get; set; }

        public bool SupportsAcpInbox(RemoteHost host) => true;

        public Task<IReadOnlyList<RemotePendingApproval>> ListPendingApprovalsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
            ListApprovalsHandler is not null
                ? ListApprovalsHandler(host)
                : Task.FromResult<IReadOnlyList<RemotePendingApproval>>([]);

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessOutcome.Granted);

        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
            new DemoTerminalFactory(() => new DemoTerminalConnection("ready\r\n$ ", _ => null));

        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task MobileBrushCache_returns_shared_immutable_instances_and_is_thread_safe()
    {
        var b1 = MobileBrushCache.TryParse("#38BDF8");
        var b2 = MobileBrushCache.FromArgb(255, 0x38, 0xBD, 0xF8);
        Assert.NotNull(b1);
        Assert.Same(b1, b2);

        // Constructing from a background thread must never throw Avalonia UI-thread InvalidOperationException.
        var bgBrush = await Task.Run(() => MobileBrushCache.ParseOrDefault("#F59E0B", Colors.Orange));
        Assert.Same(bgBrush, MobileBrushCache.TryParse("#F59E0B"));
    }

    [AvaloniaFact]
    public async Task HostsViewModel_repeated_refreshes_preserve_card_and_chip_references()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var mainTabs = phone.Top<MainTabsPage>();
        var vm = mainTabs.ViewModel;
        await vm.RefreshAsync();
        Phone.Pump();

        var firstOnlineHost = vm.Online.First();
        var initialChips = firstOnlineHost.ProjectChips.ToList();
        var initialFollowUps = vm.TodayFollowUps.ToList();
        var initialBotDecisions = vm.PendingBotWorkItems.ToList();
        Assert.NotEmpty(initialChips);
        Assert.NotEmpty(initialFollowUps);

        // Repeated refreshes when state is unchanged must preserve exact ViewModel object identity (zero UI tree rebuild).
        await vm.RefreshAsync();
        await vm.RefreshPendingApprovalsAsync();
        Phone.Pump();

        Assert.Equal(initialChips.Count, firstOnlineHost.ProjectChips.Count);
        for (var i = 0; i < initialChips.Count; i++)
        {
            Assert.Same(initialChips[i], firstOnlineHost.ProjectChips[i]);
        }
        Assert.Equal(initialFollowUps.Count, vm.TodayFollowUps.Count);
        for (var i = 0; i < initialFollowUps.Count; i++)
        {
            Assert.Same(initialFollowUps[i], vm.TodayFollowUps[i]);
        }
        Assert.Equal(initialBotDecisions.Count, vm.PendingBotWorkItems.Count);
        for (var i = 0; i < initialBotDecisions.Count; i++)
        {
            Assert.Same(initialBotDecisions[i], vm.PendingBotWorkItems[i]);
        }
    }

    [AvaloniaFact]
    public async Task HostsViewModel_RefreshPendingApprovalsAsync_isolates_failing_host()
    {
        var flakyHost = new RemoteHost("h-flaky", "FlakyBox", HostLink.Relay, isPaired: true);
        var healthyHost = new RemoteHost("h-ok", "HealthyMac", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(healthyHost, "p1", "Octopus", "~/code/Octopus");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Worker");
        project.Sessions.Add(session);
        healthyHost.Projects.Add(project);

        var expectedApproval = new RemotePendingApproval(
            healthyHost, session.Id, project.Id, project.Name, session.Title, "claude",
            "e-ok", "permission", "Run unit tests", "dotnet test", null,
            [new RemoteApprovalOption("allow_once", "Allow", "allow_once")]);

        var workspace = new FaultIsolatingWorkspace
        {
            ListApprovalsHandler = host => host.Id == "h-flaky"
                ? Task.FromException<IReadOnlyList<RemotePendingApproval>>(new IOException("relay timeout"))
                : Task.FromResult<IReadOnlyList<RemotePendingApproval>>([expectedApproval]),
        };
        workspace.Hosts.Add(flakyHost);
        workspace.Hosts.Add(healthyHost);

        using var vm = new HostsViewModel(workspace, new DemoAccount(), new MobileShell(workspace, new DemoAccount()));
        await vm.RefreshPendingApprovalsAsync();

        var only = Assert.Single(vm.PendingApprovals);
        Assert.Equal("e-ok", only.Approval.EntryId);
    }
}
