using AwAUI.Platform;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Native ACP composer follow-up prompt suggestions in the phone composer, end to end over the remote protocol.</summary>
public class ConversationPromptSuggestionTests
{
    private sealed class RealConversationFixture : IAsyncDisposable
    {
        private RealConversationFixture(FakeRelay relay, Computer studio, RealPhone device, FakeConversation hostConversation)
        {
            Relay = relay;
            Studio = studio;
            Device = device;
            HostConversation = hostConversation;
        }

        private FakeRelay Relay { get; }
        private Computer Studio { get; }
        public RealPhone Device { get; }
        public FakeConversation HostConversation { get; }

        public static async Task<RealConversationFixture> StartAsync(string? initialSuggestion = null, string initialState = AcpStates.Ready)
        {
            var relay = new FakeRelay();
            var studio = await Computer.StartAsync(relay);
            var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
            var item = studio.Workspace.AddItem(project, "Codex 任务", "codex", surface: ItemSurfaces.Gui);
            var hostConversation = studio.Workspace.ConversationOf(item.Id);
            hostConversation.SetState(initialState);
            hostConversation.SetCommands(
                new AcpSlashCommandMessage { Name = "review", Description = "Review the diff", IsSkill = true });
            hostConversation.SetPromptSuggestion(initialSuggestion);

            var device = new RealPhone(relay);
            device.SignIn(relay);
            device.Pair(studio);
            device.Model<HostsViewModel>().Online.Single().OpenCommand.Execute(null);
            Assert.True(Phone.Until(() => device.Shell.Top is HostPage), "the host page opens");
            return new RealConversationFixture(relay, studio, device, hostConversation);
        }

        public (ConversationPage Page, ConversationViewModel ViewModel) ShowConversation()
        {
            var host = Device.Model<HostViewModel>().Host;
            Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1), "the host session is listed");
            var session = host.Projects[0].Sessions.Single();
            Device.Shell.ShowSession(session);
            Assert.True(Phone.Until(() => Device.Shell.Top is ConversationPage page && page.Model() is ConversationViewModel { IsLoaded: true }),
                "the conversation page loads");
            var page = (ConversationPage)Device.Shell.Top!;
            return (page, (ConversationViewModel)page.Model());
        }

        public async ValueTask DisposeAsync()
        {
            Device.Dispose();
            await Studio.DisposeAsync();
            await Relay.DisposeAsync();
        }
    }

    [Fact]
    public async Task Prompt_suggestion_hides_when_busy_queued_voice_strip_open_or_invalid()
    {
        await using var fixture = await RealConversationFixture.StartAsync(initialSuggestion: "Check failing tests");
        var (_, vm) = fixture.ShowConversation();

        Assert.True(Phone.Until(() => vm.ShowPromptSuggestion), "suggestion starts visible");

        // Slash strip hides the suggestion (draft becomes non-empty and strip opens).
        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.False(vm.ShowPromptSuggestion);
        vm.PromptText = "";
        vm.PromptCaretIndex = 0;
        Assert.True(vm.ShowPromptSuggestion);

        // Voice mode hides the suggestion.
        vm.Voice.ToggleVoiceModeCommand.Execute(null);
        if (vm.Voice.IsVoiceMode)
        {
            Assert.False(vm.ShowPromptSuggestion);
            vm.Voice.ToggleVoiceModeCommand.Execute(null);
            Assert.True(vm.ShowPromptSuggestion);
        }

        // Working state from host hides the suggestion.
        fixture.HostConversation.Push(new AcpUpdateMessage { ItemId = vm.Session.Id, State = AcpStates.Working });
        Assert.True(Phone.Until(() => vm.IsWorking), "working state arrives");
        Assert.False(vm.ShowPromptSuggestion);

        fixture.HostConversation.Push(new AcpUpdateMessage { ItemId = vm.Session.Id, State = AcpStates.Ready });
        Assert.True(Phone.Until(() => vm.State == ConversationState.Ready), "ready state returns");
        Assert.True(vm.ShowPromptSuggestion);

        // Queued prompt hides the suggestion.
        fixture.HostConversation.Push(new AcpUpdateMessage { ItemId = vm.Session.Id, QueuedCount = 1 });
        Assert.True(Phone.Until(() => vm.HasQueued), "queued count arrives");
        Assert.False(vm.ShowPromptSuggestion);

        fixture.HostConversation.Push(new AcpUpdateMessage { ItemId = vm.Session.Id, QueuedCount = 0 });
        Assert.True(Phone.Until(() => !vm.HasQueued), "queued count clears");
        Assert.True(vm.ShowPromptSuggestion);

        // Sentinel / JSON / blank suggestions are rejected by validation.
        fixture.HostConversation.PushPromptSuggestion("NO_PREDICTION");
        Assert.True(Phone.Until(() => vm.PromptSuggestion is null), "sentinel rejected");
        Assert.False(vm.ShowPromptSuggestion);

        fixture.HostConversation.PushPromptSuggestion("{\"bad\":true}");
        Phone.Pump();
        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        // Accepting and sending clears the local suggestion immediately.
        fixture.HostConversation.PushPromptSuggestion("Ship the fix");
        Assert.True(Phone.Until(() => vm.ShowPromptSuggestion), "valid suggestion restored");
        Assert.True(vm.TryAcceptPromptSuggestion());
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);
    }

    [Fact]
    public async Task Snapshot_and_live_prompt_suggestions_render_and_fill_on_tap()
    {
        await using var fixture = await RealConversationFixture.StartAsync(initialSuggestion: "Run the mobile test suite");
        var (_, vm) = fixture.ShowConversation();
        var screen = fixture.Device.Screen;
        var field = screen.Field("PromptField");

        Assert.True(Phone.Until(() => vm.ShowPromptSuggestion), "initial suggestion becomes visible");
        Assert.Equal("Run the mobile test suite", vm.EffectiveComposerPlaceholder);
        Assert.Equal("Run the mobile test suite", field.Placeholder);
        Assert.NotNull(screen.Find("PromptSuggestionAcceptButton"));

        // Live replacement from host updates the inline placeholder immediately.
        fixture.HostConversation.PushPromptSuggestion("Add unit tests for prompt suggestions");
        Assert.True(Phone.Until(() => vm.PromptSuggestion == "Add unit tests for prompt suggestions"), "live update arrives");
        Phone.Pump();
        Assert.Equal("Add unit tests for prompt suggestions", field.Placeholder);

        // Tapping the mobile pill fills the draft, moves caret to end, hides the pill, and focuses the input.
        screen.TapWhenReady("PromptSuggestionAcceptButton");
        Assert.Equal("Add unit tests for prompt suggestions", vm.PromptText);
        Assert.Equal(vm.PromptText.Length, vm.PromptCaretIndex);
        Assert.False(vm.ShowPromptSuggestion);
        Assert.Null(screen.Find("PromptSuggestionAcceptButton"));
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder), field.Placeholder);

        // Clearing the draft reveals the suggestion again until the host clears it or a turn starts.
        vm.PromptText = "";
        Phone.Pump();
        Assert.True(vm.ShowPromptSuggestion);
        Assert.Equal("Add unit tests for prompt suggestions", field.Placeholder);

        // Host clearing the suggestion restores the default placeholder.
        fixture.HostConversation.PushPromptSuggestion(null);
        Assert.True(Phone.Until(() => vm.PromptSuggestion is null), "host clear arrives");
        Phone.Pump();
        Assert.False(vm.ShowPromptSuggestion);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder), field.Placeholder);
    }

    [Fact]
    public async Task Hardware_tab_accepts_prompt_suggestion_and_expanded_composer_supports_it()
    {
        await using var fixture = await RealConversationFixture.StartAsync(initialSuggestion: "Explain the architecture");
        var (_, vm) = fixture.ShowConversation();
        var screen = fixture.Device.Screen;
        var field = screen.Field("PromptField");
        Assert.True(Phone.Until(() => vm.ShowPromptSuggestion), "suggestion is visible");

        screen.TapWhenReady(() => field);
        screen.Press(PhysicalKey.Tab);
        Assert.Equal("Explain the architecture", vm.PromptText);
        Assert.Equal("Explain the architecture".Length, field.SelectionEnd);
        Assert.False(vm.ShowPromptSuggestion);

        // Open expanded composer, clear draft, verify expanded placeholder and accept pill work too.
        vm.OpenExpandedComposerCommand.Execute(null);
        Phone.Pump();
        vm.PromptText = "";
        Phone.Pump();
        Assert.True(vm.ShowPromptSuggestion);
        Assert.Equal("Explain the architecture", screen.Field("ExpandedPromptField").Placeholder);

        screen.TapWhenReady("ExpandedPromptSuggestionAcceptButton");
        Assert.Equal("Explain the architecture", vm.PromptText);
        Assert.False(vm.ShowPromptSuggestion);
    }
}
