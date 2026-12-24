using System.Collections.ObjectModel;
using AwAUI;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotGroupApprovalTests
{
    [Fact]
    public void LongApproval_CanBeReadAndAcceptedByTouchOnAShortScreen()
    {
        using var phone = new Phone();
        var host = new RemoteHost("host", "Test computer", HostLink.Lan, isPaired: true);
        var group = new RemoteBotGroup(host, "review", "Report review") { PendingApprovalCount = 2 };
        host.BotGroups.Add(group);
        var longApproval = new RemoteBotGroupApproval
        {
            GroupId = group.Id,
            ApprovalId = "report",
            BotName = "Report bot",
            Title = "Review report --input " + new string('a', 240),
            Detail = string.Join('\n', Enumerable.Range(1, 22).Select(n => $"Report section {n}: inputs and expected output.")),
            WarningMessage = "Check the selected report before continuing.",
            Options = [new("deny", "Cancel review"), new("later", "Review later"), new("allow", "Approve this report", "allow_once")],
        };
        var workspace = new ApprovalWorkspace(group, longApproval);
        var shell = new MobileShell(workspace, phone.Account);
        using var screen = new Screen(shell, 320, 568);
        shell.ShowBotGroup(group);
        var vm = Assert.IsType<BotGroupDetailPage>(shell.Top).Vm;
        Assert.True(Phone.Until(() => screen.Find("ApprovalScroll") is not null && shell.Stack is { IsTransitioning: false }));
        var panel = screen.Get("ApprovalScroll");
        var scroll = panel.Scroller();
        var height = scroll.ViewportSize.Height;
        Assert.True(scroll.MaxOffset.Y > 0);
        Assert.InRange(screen.Get("GroupComposerField").BoundingRect.Bottom, 1, 568);
        screen.Resize(320, 480);
        Assert.True(scroll.ViewportSize.Height > 0 && scroll.ViewportSize.Height < height);
        Assert.NotNull(screen.Find("TranscriptScroll"));
        Assert.InRange(screen.Get("GroupComposerField").BoundingRect.Bottom, 1, 480);
        var title = Assert.Single(panel.TextElements(), t => t.TextContent == longApproval.Title);
        Assert.InRange(title.BoundingRect.Width, 1, scroll.ViewportSize.Width);
        Assert.True(title.BoundingRect.Height > 32);
        var detail = Assert.Single(panel.TextElements(), t => t.TextContent == longApproval.Detail);
        Assert.True(detail.BoundingRect.Height > scroll.ViewportSize.Height);
        var allow = Assert.Single(panel.WithClass("botOptionBtn"), b => b.TextElements().Any(t => t.TextContent == "Approve this report"));
        Assert.False(screen.IsReachable(allow));
        var center = panel.Center();
        var dy = panel.BoundingRect.Height * 0.32f;
        for (var i = 0; i < 60 && !screen.IsReachable(allow); i++)
        {
            screen.Swipe(new Point(center.X, center.Y + dy), new Point(center.X, center.Y - dy));
            scroll.Stop();
        }
        Assert.True(scroll.Offset.Y > 0);
        screen.TapWhenReady(() => allow);
        Assert.True(Phone.Until(() => vm.PendingApprovals.Count == 1, 8_000));
        Assert.Equal((group.Id, "report", "allow"), Assert.Single(workspace.Responses));
        Assert.Equal("other", Assert.Single(vm.PendingApprovals).Approval.ApprovalId);
        Assert.True(vm.HasPendingApprovals);
    }

    private sealed class ApprovalWorkspace(RemoteBotGroup group, RemoteBotGroupApproval longApproval) : IRemoteWorkspace
    {
        private readonly List<RemoteBotGroupApproval> _pending =
        [
            new() { GroupId = group.Id, ApprovalId = "other", BotName = "Editor", Title = "Review summary", Options = [new("skip", "Skip")] },
            longApproval,
        ];

        public List<(string Group, string Approval, string? Option)> Responses { get; } = [];

        public Task<RemoteBotGroupRoomSnapshot> ReadBotGroupRoomAsync(RemoteBotGroup group, string? threadId, long? beforeSequence,
            int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteBotGroupRoomSnapshot(group, threadId, [], [.. _pending], false));

        public Task RespondBotGroupApprovalAsync(RemoteBotGroup group, string approvalId, string? optionId, CancellationToken cancellationToken)
        {
            Responses.Add((group.Id, approvalId, optionId));
            _pending.RemoveAll(a => a.ApprovalId == approvalId);
            group.PendingApprovalCount = _pending.Count;
            return Task.CompletedTask;
        }

        public ObservableCollection<RemoteHost> Hosts { get; } = [group.Host];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => throw new NotSupportedException();
        public Task ReleaseSizeAsync(RemoteSession session) => throw new NotSupportedException();
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
    }
}
