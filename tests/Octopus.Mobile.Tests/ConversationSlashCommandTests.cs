using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Slash command and skill discovery in the phone composer, end to end over the remote ACP protocol.</summary>
public class ConversationSlashCommandTests
{
    private static (ConversationPage Page, ConversationViewModel ViewModel) OpenDemoConversation(Phone phone)
    {
        phone.Workspace.ConversationStep = TimeSpan.FromMilliseconds(40);
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Model() is ConversationViewModel { IsLoaded: true }));
        var page = phone.Top<ConversationPage>();
        return (page, (ConversationViewModel)page.Model());
    }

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
        private RealPhone Device { get; }
        public FakeConversation HostConversation { get; }

        public static async Task<RealConversationFixture> StartAsync()
        {
            var relay = new FakeRelay();
            var studio = await Computer.StartAsync(relay);
            var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
            var item = studio.Workspace.AddItem(project, "接口文档", "claude", surface: ItemSurfaces.Gui);
            var hostConversation = studio.Workspace.ConversationOf(item.Id);
            hostConversation.SetCommands(
                new AcpSlashCommandMessage { Name = "review", Description = "Review the diff", InputHint = "[path]", IsSkill = true },
                new AcpSlashCommandMessage { Name = "compact", Description = "Compact context" });

            var device = new RealPhone(relay);
            device.SignIn(relay);
            device.Pair(studio);
            device.Model<HostsViewModel>().Online.Single().OpenCommand.Execute(null);
            Assert.True(Phone.Until(() => device.Shell.Top is HostPage), "the host page opens");
            return new RealConversationFixture(relay, studio, device, hostConversation);
        }

        public ConversationViewModel ShowConversation()
        {
            var host = Device.Model<HostViewModel>().Host;
            Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1), "the host session is listed");
            var session = host.Projects[0].Sessions.Single();
            Device.Shell.ShowSession(session);
            return Device.Model<ConversationViewModel>();
        }

        public async ValueTask DisposeAsync()
        {
            Device.Dispose();
            await Studio.DisposeAsync();
            await Relay.DisposeAsync();
        }
    }

    [Fact]
    public async Task Slash_typed_before_attach_opens_the_strip_when_the_initial_commands_arrive()
    {
        await using var fixture = await RealConversationFixture.StartAsync();
        var vm = fixture.ShowConversation();

        Assert.False(vm.IsLoaded);
        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.False(vm.IsCommandStripOpen);

        Assert.True(Phone.Until(() => vm.IsLoaded && vm.Composer.HasCommands), "the initial command snapshot arrives");
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen), "the slash typed while connecting opens the command strip once commands arrive");
    }

    [Fact]
    public async Task Voice_mode_keeps_composer_updates_from_reopening_the_slash_strip()
    {
        await using var fixture = await RealConversationFixture.StartAsync();
        var vm = fixture.ShowConversation();
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.Composer.HasCommands), "the initial command snapshot arrives");

        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen));
        vm.Voice.ToggleVoiceModeCommand.Execute(null);
        Assert.True(vm.Voice.IsVoiceMode);
        Assert.False(vm.IsCommandStripOpen);

        fixture.HostConversation.PushCommands(
            new AcpSlashCommandMessage { Name = "review", Description = "Review the diff", InputHint = "[path]", IsSkill = true },
            new AcpSlashCommandMessage { Name = "release-notes", Description = "Draft release notes", InputHint = "<version>", IsSkill = true });
        Assert.True(Phone.Until(() => vm.Composer.Commands.Any(command => command.Name == "release-notes")), "the composer update arrives");
        Phone.Pump();
        Assert.False(vm.IsCommandStripOpen);
    }

    [Fact]
    public void Slash_commands_filter_insert_and_send_from_the_mobile_composer()
    {
        using var phone = new Phone();
        var (page, vm) = OpenDemoConversation(phone);

        Assert.True(vm.Composer.HasCommands);
        Assert.False(vm.IsCommandStripOpen);
        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && phone.Screen.Find("CommandStrip") is not null));
        Assert.Contains(vm.CommandSuggestions, command => command.IsSkill && command.InputHint is not null);

        vm.PromptText = "/rev";
        vm.PromptCaretIndex = vm.PromptText.Length;
        var review = Assert.Single(vm.CommandSuggestions);
        Assert.Equal("review", review.Name);
        vm.InsertSlashCommandCommand.Execute(review);
        Assert.Equal("/review ", vm.PromptText);
        Assert.Equal(vm.PromptText.Length, vm.PromptCaretIndex);
        Assert.False(vm.IsCommandStripOpen);

        vm.PromptText += "src/App.cs";
        vm.PromptCaretIndex = vm.PromptText.Length;
        vm.SendCommand.Execute(null);
        var demo = (DemoWorkspace.DemoConversation)vm.Conversation!;
        Assert.True(Phone.Until(() => demo.Sent.Count > 0));
        Assert.Equal("/review src/App.cs", demo.Sent[^1]);
        Assert.False(vm.IsCommandStripOpen);
    }

    [Fact]
    public void Slash_strip_is_mutually_exclusive_with_mentions_and_only_opens_at_the_start()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);

        vm.PromptText = "请 @";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(vm.IsCommandStripOpen);
        Assert.False(vm.IsMentionStripOpen);

        vm.PromptText = "hello @";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.False(vm.IsCommandStripOpen);
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));

        vm.PromptText = "check /compact";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.False(vm.IsCommandStripOpen);
        Assert.False(vm.IsMentionStripOpen);
    }

    [Fact]
    public async Task Remote_wire_carries_live_skill_commands_and_delivers_the_selected_prompt_exactly()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay, advertiseAcpMentions: true);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var item = studio.Workspace.AddItem(project, "接口文档", "claude", surface: ItemSurfaces.Gui);
        var hostConversation = studio.Workspace.ConversationOf(item.Id);
        hostConversation.SetCommands(
            new AcpSlashCommandMessage { Name = "review", Description = "Review the diff", InputHint = "[path]", IsSkill = true },
            new AcpSlashCommandMessage { Name = "compact", Description = "Compact context" });

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);
        phone.Model<HostsViewModel>().Online.Single().OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage));
        var host = phone.Model<HostViewModel>().Host;
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1), "the host session is listed");
        var session = host.Projects[0].Sessions.Single();
        phone.Shell.ShowSession(session);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var vm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.Composer.HasCommands));
        Assert.True(vm.SupportsMentions);

        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && vm.CommandSuggestions.Count == 2));
        hostConversation.PushCommands(new AcpSlashCommandMessage
        {
            Name = "release-notes",
            Description = "Draft release notes",
            InputHint = "<version>",
            IsSkill = true,
        });
        Assert.True(Phone.Until(() => vm.CommandSuggestions.Count == 1 && vm.CommandSuggestions[0].Name == "release-notes"));

        var command = vm.CommandSuggestions.Single();
        vm.InsertSlashCommandCommand.Execute(command);
        vm.PromptText += "v1.2";
        vm.PromptCaretIndex = vm.PromptText.Length;
        vm.SendCommand.Execute(null);
        Assert.True(Phone.Until(() => !hostConversation.Prompts.IsEmpty));
        Assert.True(hostConversation.Prompts.TryDequeue(out var prompt));
        Assert.Equal("/release-notes v1.2", prompt.Text);
        Assert.Null(prompt.Mentions);
    }
    [Fact]
    public void Mobile_composer_inserts_multiple_skills_inline_and_restores_focus()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);
        Assert.NotEmpty(vm.Composer.Commands);

        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen));
        Assert.Contains(vm.CommandSuggestions, c => !c.IsSkill);

        vm.PromptText = "use /rev";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen));
        Assert.All(vm.CommandSuggestions, c => Assert.True(c.IsSkill));
        var focusCount = 0;
        vm.ComposerFocusRequested += () => focusCount++;
        vm.InsertSlashCommandCommand.Execute(vm.CommandSuggestions.First(c => c.Name == "review"));
        Assert.Equal("use /review ", vm.PromptText);
        Assert.Equal(vm.PromptText.Length, vm.PromptCaretIndex);
        Assert.Equal(1, focusCount);

        vm.PromptText += "then /test";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && vm.CommandSuggestions.Any(c => c.Name == "test-skill")));
        vm.InsertSlashCommandCommand.Execute(vm.CommandSuggestions.First(c => c.Name == "test-skill"));
        Assert.Equal("use /review then /test-skill ", vm.PromptText);
        Assert.Equal(2, vm.MentionTokens.Count(t => t.Kind == Octopus.App.Common.Mentions.MentionText.SkillKind));

        vm.PromptText = "open src/foo";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => !vm.IsCommandStripOpen));
    }

    [Fact]
    public void Mobile_codex_dollar_skills_insert_without_a_slash_and_shell_variables_do_not_trigger()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);
        vm.Composer.Commands =
        [
            new ConversationSlashCommand("compact", "Compact context", IsSkill: false, Prefix: "/"),
            new ConversationSlashCommand("review-skill", "Review the change", IsSkill: true, Prefix: "$"),
        ];

        vm.PromptText = "use $rev";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && vm.CommandSuggestions.Any(c => c.Name == "review-skill")));
        Assert.All(vm.CommandSuggestions, c => Assert.True(c.IsSkill));
        vm.InsertSlashCommandCommand.Execute(vm.CommandSuggestions.First(c => c.Name == "review-skill"));
        Assert.Equal("use $review-skill ", vm.PromptText);
        Assert.Contains(vm.MentionTokens, t => t.Text == "$review-skill");

        vm.PromptText = "echo $HOME";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => !vm.IsCommandStripOpen));

        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && vm.CommandSuggestions.Any(c => c.Name == "compact")));
    }

    [Fact]
    public void Mobile_slash_trigger_inside_a_path_does_not_open_the_command_strip()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);

        vm.PromptText = "open /review/file";
        vm.PromptCaretIndex = vm.PromptText.IndexOf("/file", StringComparison.Ordinal);
        Phone.Pump();

        Assert.False(vm.IsCommandStripOpen);
    }

    [Fact]
    public void Mobile_second_skill_inserted_at_mid_prompt_caret_preserves_both_sides_and_both_pills()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);

        vm.PromptText = "use /review and /test-sk then finish";
        vm.PromptCaretIndex = vm.PromptText.IndexOf(" then", StringComparison.Ordinal);
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && vm.CommandSuggestions.Any(c => c.Name == "test-skill")));
        vm.InsertSlashCommandCommand.Execute(vm.CommandSuggestions.First(c => c.Name == "test-skill"));

        Assert.Equal("use /review and /test-skill then finish", vm.PromptText);
        Assert.Equal(2, vm.MentionTokens.Count(t => t.Kind == Octopus.App.Common.Mentions.MentionText.SkillKind));
    }


    /// <summary>Taps the chip of a command in one of the two strips.</summary>
    private static void TapChip(Phone phone, string strip, string command) => phone.Screen.TapWhenReady(() =>
        phone.Screen.WithinFind(strip, "/" + command) is { } label ? Ancestor(label, "optionChip") : null);

    private static Element? Ancestor(Element element, string name)
    {
        var found = element;
        while (found is not null && !found.HasClass(name)) found = found.Parent;
        return found;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tapping_a_command_keeps_the_focus_and_typing_goes_on_behind_it(bool isExpanded)
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);
        if (isExpanded)
        {
            vm.OpenExpandedComposerCommand.Execute(null);
            Phone.Settle(400);
        }
        var field = phone.Screen.Field(isExpanded ? "ExpandedPromptField" : "PromptField");
        phone.Screen.TapWhenReady(() => field);
        phone.Screen.Type("/");
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen));

        TapChip(phone, isExpanded ? "ExpandedCommandStrip" : "CommandStrip", "review");
        Assert.Equal("/review ", vm.PromptText);
        Assert.True(field.IsFocused, "tapping the command chip keeps the composer focused");
        phone.Screen.Type("args");
        Assert.Equal("/review args", field.Value);
        Assert.Equal("/review args", vm.PromptText);
    }

    [Fact]
    public void Mobile_keeps_longer_skill_names_selectable_while_typing_a_shared_prefix()
    {
        using var phone = new Phone();
        var (_, vm) = OpenDemoConversation(phone);
        var field = phone.Screen.Field("PromptField");
        vm.Composer.Commands =
        [
            new("review", "Review", null, true),
            new("review-pr", "Review a pull request", null, true),
        ];
        phone.Screen.TapWhenReady(() => field);
        phone.Screen.Type("/revie");
        TapChip(phone, "CommandStrip", "review");
        Assert.Equal("/review ", field.Value);

        phone.Screen.Type("then /revie and test");
        field.SetSelectionRange("/review then /revie".Length, "/review then /revie".Length);
        Phone.Pump();
        Assert.True(vm.IsCommandStripOpen);

        phone.Screen.Type("w");
        Assert.Equal("/review then /review and test", field.Value);
        Assert.True(vm.IsCommandStripOpen);
        Assert.Equal(0, Assert.Single(vm.MentionSpans).Start);

        TapChip(phone, "CommandStrip", "review-pr");
        Assert.Equal("/review then /review-pr and test", field.Value);
        Assert.Equal(2, vm.MentionSpans.Count);

        field.SetSelectionRange("/review".Length, "/review".Length);
        Phone.Pump();
        Assert.False(vm.IsCommandStripOpen);
        Assert.Equal(2, vm.MentionSpans.Count);

        // Erasing its last letter takes the whole command away.
        phone.Screen.Press(PhysicalKey.Backspace);
        Assert.Equal(" then /review-pr and test", field.Value);
        Assert.Equal(field.Value, vm.PromptText);
        Assert.Single(vm.MentionSpans);
    }
}
