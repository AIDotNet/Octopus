using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class RemoteProjectItemLifecycleTests
{
    [Fact]
    public void Remote_cloud_gui_reattaches_and_catches_up_when_host_skips_a_sequence_after_resync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = RemoteHarness.Create(ct);

        var project = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(project.Id);
        harness.HostWorkspace.SnapshotEntries =
        [
            new AcpEntryMessage { Id = "e0", Kind = AcpEntryKinds.User, Text = "desktop prompt" },
            new AcpEntryMessage { Id = "e1", Kind = AcpEntryKinds.Assistant, Text = "desktop reply" },
        ];

        var attaches = 0;
        harness.HostWorkspace.OnAttachConversationAsync = _ =>
        {
            Interlocked.Increment(ref attaches);
            return Task.CompletedTask;
        };

        var opened = WaitFor(
            harness.Runtime.OpenRemoteItemAsync(project, agentId: "antigravity", title: "Antigravity CLI", cancellationToken: ct),
            TimeSpan.FromSeconds(5),
            ct);
        var remoteView = Assert.IsType<AwRemoteAgentGuiTabView>(opened!.Content);
        var session = remoteView.State.Session;
        WaitUntil(() => session.Messages.Count == 2, TimeSpan.FromSeconds(5), ct);
        var attachesBeforeResync = Volatile.Read(ref attaches);

        // The host skipped a sequence number (HostConnection does this on Resync after the desktop app takes
        // the live conversation back): this client must attach again instead of freezing on the old timeline.
        harness.HostWorkspace.SnapshotEntries =
        [
            new AcpEntryMessage { Id = "e0", Kind = AcpEntryKinds.User, Text = "desktop prompt" },
            new AcpEntryMessage { Id = "e1", Kind = AcpEntryKinds.Assistant, Text = "desktop reply" },
            new AcpEntryMessage { Id = "e2", Kind = AcpEntryKinds.User, Text = "from the phone" },
            new AcpEntryMessage { Id = "e3", Kind = AcpEntryKinds.Assistant, Text = "synced reply" },
        ];
        harness.HostWorkspace.PushAcpUpdate(new AcpUpdateMessage
        {
            ItemId = opened.Id,
            Resync = true,
        });

        WaitUntil(() => Volatile.Read(ref attaches) > attachesBeforeResync, TimeSpan.FromSeconds(5), ct);
        WaitUntil(
            () => session.Messages.Any(static message => string.Equals(message.Text, "synced reply", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5),
            ct);
        Assert.Equal(["e0", "e1", "e2", "e3"], session.Messages.Select(static message => message.Id));
        Assert.Equal("from the phone", session.Messages[2].Text);
        Assert.Equal("synced reply", session.Messages[3].Text);
    }
}
