using Octopus.Mobile.Conversations;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Issue #316: a broken ACP agent is visible at the composer and comes back by itself.</summary>
public sealed class AcpReconnectTests
{
    [Fact]
    public async Task Transport_error_shows_reconnect_at_the_composer_and_reattaches_by_itself()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var gui = studio.Workspace.AddItem(project, "ACP 断线重连", "claude", surface: ItemSurfaces.Gui);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions[0]);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var conversation = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => conversation.IsLoaded));

        var remoteConversation = studio.Workspace.ConversationOf(gui.Id);
        remoteConversation.RecoverOnReconnect = true;
        var reconnectsBefore = studio.Workspace.AttachCalls.Count(call => call.Reconnect);

        // The agent's ACP transport dies while the conversation is open.
        remoteConversation.Push(new AcpUpdateMessage
        {
            ItemId = gui.Id,
            State = AcpStates.Error,
            ErrorText = "ACP transport closed.",
        });

        // The state reaches the composer, where a long thread cannot scroll it away, and the reconnect action replaces
        // Send instead of sitting underneath it.
        Assert.True(Phone.Until(() => conversation.ShowComposerReconnect), "the composer should offer reconnect");
        conversation.PromptText = "retry message";
        Phone.Pump();
        Assert.False(conversation.ShowComposerSend);
        Assert.False(conversation.ShowComposerStop);
        Assert.False(conversation.CanSend);

        var page = Assert.IsType<ConversationPage>(phone.Shell.Top);
        Assert.True(phone.Screen.Find("ComposerReconnectButton") is not null);
        Assert.False(phone.Screen.Find("SendButton") is not null);
        Assert.False(phone.Screen.Find("StopButton") is not null);
        Assert.True(phone.Screen.Find("ErrorBanner") is not null);

        // And the workspace brings the agent back by itself (strictly after the transport error, not counting the initial open).
        Assert.True(
            Phone.Until(() => studio.Workspace.AttachCalls.Count(call => call.Reconnect) > reconnectsBefore, 10_000),
            "the conversation should reattach with reconnect after the transport error");
        Assert.True(Phone.Until(() => conversation.State == ConversationState.Ready), "the recovered conversation should return to Ready");
        Assert.False(conversation.ShowComposerReconnect);
        Assert.True(conversation.ShowComposerSend);
        Assert.False(phone.Screen.Find("ComposerReconnectButton") is not null);
        Assert.True(phone.Screen.Find("SendButton") is not null);
    }
}
