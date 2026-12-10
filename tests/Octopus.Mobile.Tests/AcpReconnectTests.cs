using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Conversations;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Issue #316: a broken ACP agent is visible at the composer and comes back by itself.</summary>
public sealed class AcpReconnectTests
{
    [AvaloniaFact]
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

        // The agent's ACP transport dies while the conversation is open.
        studio.Workspace.ConversationOf(gui.Id).Push(new AcpUpdateMessage
        {
            ItemId = gui.Id,
            State = AcpStates.Error,
            ErrorText = "ACP transport closed.",
        });

        // The state reaches the composer, where a long thread cannot scroll it away.
        Assert.True(Phone.Until(() => conversation.ShowComposerReconnect), "the composer should offer reconnect");
        var page = Assert.IsType<ConversationPage>(phone.Shell.Top);
        Assert.True(page.FindControl<Control>("ComposerReconnectButton")!.IsEffectivelyVisible);

        // And the workspace brings the agent back by itself instead of waiting for a manual reload.
        Assert.True(
            Phone.Until(() => studio.Workspace.AttachCalls.Any(call => call.Reconnect), 10_000),
            "the conversation should reattach with reconnect after the transport error");
    }
}
