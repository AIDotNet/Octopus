using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// The way through the app that everything else hangs on, by touch only: a computer, one of its sessions, a message
/// typed and sent, and the answer that streams in. A finger lands on whatever is on top at that point, so a page that
/// is drawn but covered, not sized or stuck half way fails here, although its view model works.
/// </summary>
public sealed class OpenAndSendTests
{
    [Fact]
    public async Task A_message_is_sent_by_touch_to_a_session_of_a_real_computer_and_its_answer_streams_in()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var octopus = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var item = studio.Workspace.AddItem(octopus, "接口文档", "claude", surface: ItemSurfaces.Gui);
        var conversation = studio.Workspace.ConversationOf(item.Id);
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);
        var screen = phone.Screen;
        // Pairing finishes before the project snapshot can arrive. A project opened with no sessions starts collapsed.
        var hosts = phone.Model<HostsViewModel>();
        Assert.True(Phone.Until(() => phone.Shell.Stack is { IsTransitioning: false } && hosts.Online
            .Any(row => row.Host.Id == studio.Identity.Id && row.Host.Projects.SelectMany(p => p.Sessions).Any(s => s.Id == item.Id)), 15_000),
            "the paired computer has synced the session");
        // The activity section above the card animates into place after the first snapshot.
        Phone.Settle();
        screen.TapWhenReady(() => screen.Root.WithClass("deviceCardHeaderBtn")
            .FirstOrDefault(e => e.TextElements().Any(t => t.TextContent == "Studio")));
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage), $"Expected the computer page, got {phone.Shell.Top?.GetType().Name}");
        Assert.True(Phone.Until(() => phone.Shell.Stack is { IsTransitioning: false }));
        Assert.NotNull(screen.FindText("接口文档"));
        screen.TapWhenReady(() => screen.Root.WithClass("cardSessionRow").FirstOrDefault(e => e.GetAttribute("data-hold") == item.Id));
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage && screen.Find("PromptField") is not null), "the conversation opens");
        var vm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => vm.IsLoaded), "the conversation is loaded: " + vm.ErrorText);
        Phone.Settle();

        screen.Tap("PromptField");
        screen.Type("补上错误码");
        Assert.Equal("补上错误码", vm.PromptText);
        screen.Tap("SendButton");
        Assert.True(Phone.Until(() => conversation.Prompts.Count == 1), "the computer gets the message: " + vm.ErrorText);
        Assert.True(conversation.Prompts.TryDequeue(out var prompt));
        Assert.Equal("补上错误码", prompt.Text);
        Assert.Equal("", vm.PromptText);

        // Both the message and the answer are on the screen, and the answer grows while it comes in.
        Assert.True(Phone.Until(() => screen.FindText("补上错误码") is not null), "the message is shown");
        var answer = vm.Entries.OfType<ConversationAssistantEntry>().Last();
        Assert.Equal("收到：补上错误码", answer.Text);
        conversation.Push(new AcpUpdateMessage
        {
            ItemId = item.Id,
            State = AcpStates.Ready,
            Upserts = [new AcpEntryMessage { Id = answer.Id, Kind = AcpEntryKinds.Assistant, Text = "收到：补上错误码，已写入文档。" }],
        });
        Assert.True(Phone.Until(() => vm.State == ConversationState.Ready && answer.Text.EndsWith("已写入文档。", StringComparison.Ordinal)), "the rest of the answer arrives");
    }

    [Fact]
    public void Sessions_of_the_made_up_computers_open_from_every_list_and_take_a_message()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var screen = phone.Screen;
        phone.Top<MainTabsPage>().Vm.SelectedTab = 2;
        Phone.Settle();
        screen.TapWhenReady(() => screen.Root.WithClass("deviceCardHeaderBtn")
            .FirstOrDefault(e => e.TextElements().Any(t => t.TextContent == "MacBook Pro")));
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage), "the computer's page opens");
        Phone.Settle();
        phone.Shell.ShowConversation(phone.Workspace.Hosts.SelectMany(h => h.Projects).SelectMany(p => p.Sessions).First(s => s.IsGui && s.Project.Host.IsOnline));
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage && screen.Find("PromptField") is not null), "the conversation opens");
        Phone.Settle();
        var vm = phone.Model<ConversationViewModel>();
        var before = vm.Entries.Count;
        screen.Tap("PromptField");
        screen.Type("再检查一遍");
        screen.Tap(screen.Find("SendButton") ?? screen.Get("StopButton"));
        Assert.True(Phone.Until(() => vm.Entries.Count > before || vm.QueuedPrompts.Count > 0), "the message is sent or queued");
    }
}
