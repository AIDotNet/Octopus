using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using TKCode.Arc.Mobile;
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
            Assert.True(Phone.Until(() => Device.Shell.Top is ConversationPage page && page.DataContext is ConversationViewModel { IsLoaded: true }),
                "the conversation page loads");
            var page = (ConversationPage)Device.Shell.Top!;
            return (page, (ConversationViewModel)page.DataContext!);
        }

        public async ValueTask DisposeAsync()
        {
            Device.Dispose();
            await Studio.DisposeAsync();
            await Relay.DisposeAsync();
        }
    }

    private static void Click(Window window, Control control)
    {
        Point? previous = null;
        Point point = default;
        Assert.True(Phone.Until(() =>
        {
            var candidate = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
            if (candidate is not { } center || !control.IsEffectivelyVisible || !control.IsEffectivelyEnabled ||
                window.InputHitTest(center) is not Visual hit || (hit != control && !hit.GetVisualAncestors().Contains(control)))
            {
                previous = null;
                return false;
            }

            var stable = center == previous;
            previous = point = center;
            return stable;
        }), $"{control.Name ?? control.GetType().Name} never became tappable.");
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Phone.Pump();
    }

    [AvaloniaFact]
    public async Task Snapshot_and_live_prompt_suggestions_render_and_fill_on_tap()
    {
        await using var fixture = await RealConversationFixture.StartAsync(initialSuggestion: "Run the mobile test suite");
        var (page, vm) = fixture.ShowConversation();

        var promptField = page.FindControl<TextArea>("PromptField")!;
        var acceptButton = page.FindControl<Avalonia.Controls.Button>("PromptSuggestionAcceptButton")!;

        Assert.True(Phone.Until(() => vm.ShowPromptSuggestion), "initial suggestion becomes visible");
        Assert.Equal("Run the mobile test suite", vm.EffectiveComposerPlaceholder);
        Assert.Equal("Run the mobile test suite", promptField.PlaceholderText);
        Assert.True(acceptButton.IsVisible);

        // Live replacement from host updates the inline placeholder immediately.
        fixture.HostConversation.PushPromptSuggestion("Add unit tests for prompt suggestions");
        Assert.True(Phone.Until(() => vm.PromptSuggestion == "Add unit tests for prompt suggestions"), "live update arrives");
        Assert.Equal("Add unit tests for prompt suggestions", promptField.PlaceholderText);

        // Tapping the mobile pill fills the draft, moves caret to end, hides the pill, and focuses the input.
        Click(fixture.Device.Window, acceptButton);
        Assert.Equal("Add unit tests for prompt suggestions", vm.PromptText);
        Assert.Equal(vm.PromptText.Length, vm.PromptCaretIndex);
        Assert.False(vm.ShowPromptSuggestion);
        Assert.False(acceptButton.IsVisible);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder), promptField.PlaceholderText);

        // Clearing the draft reveals the suggestion again until the host clears it or a turn starts.
        vm.PromptText = "";
        Assert.True(vm.ShowPromptSuggestion);
        Assert.Equal("Add unit tests for prompt suggestions", promptField.PlaceholderText);

        // Host clearing the suggestion restores the default placeholder.
        fixture.HostConversation.PushPromptSuggestion(null);
        Assert.True(Phone.Until(() => vm.PromptSuggestion is null), "host clear arrives");
        Assert.False(vm.ShowPromptSuggestion);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder), promptField.PlaceholderText);
    }

    [AvaloniaFact]
    public async Task Hardware_tab_accepts_prompt_suggestion_and_expanded_composer_supports_it()
    {
        await using var fixture = await RealConversationFixture.StartAsync(initialSuggestion: "Explain the architecture");
        var (page, vm) = fixture.ShowConversation();

        var promptField = page.FindControl<TextArea>("PromptField")!;
        Assert.True(Phone.Until(() => vm.ShowPromptSuggestion), "suggestion is visible");

        promptField.Focus();
        Phone.Pump();
        fixture.Device.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Phone.Pump();

        Assert.Equal("Explain the architecture", vm.PromptText);
        Assert.Equal("Explain the architecture".Length, promptField.CaretIndex);
        Assert.False(vm.ShowPromptSuggestion);

        // Open expanded composer, clear draft, verify expanded placeholder and accept pill work too.
        vm.OpenExpandedComposerCommand.Execute(null);
        Phone.Pump();
        vm.PromptText = "";
        Phone.Pump();

        var expandedField = page.FindControl<TextArea>("ExpandedPromptField")!;
        var expandedAccept = page.FindControl<Avalonia.Controls.Button>("ExpandedPromptSuggestionAcceptButton")!;
        Assert.True(vm.ShowPromptSuggestion);
        Assert.Equal("Explain the architecture", expandedField.PlaceholderText);
        Assert.True(expandedAccept.IsVisible);

        expandedAccept.Command!.Execute(null);
        Phone.Pump();
        Assert.Equal("Explain the architecture", vm.PromptText);
        Assert.False(vm.ShowPromptSuggestion);
    }

    [AvaloniaFact]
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
}
