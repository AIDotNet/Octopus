using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Hosts;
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
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().DataContext is ConversationViewModel { IsLoaded: true }));
        var page = phone.Top<ConversationPage>();
        return (page, (ConversationViewModel)page.DataContext!);
    }

    [AvaloniaFact]
    public void Slash_commands_filter_insert_and_send_from_the_mobile_composer()
    {
        using var phone = new Phone();
        var (page, vm) = OpenDemoConversation(phone);
        var strip = page.FindControl<ScrollViewer>("CommandStrip")!;

        Assert.True(vm.Composer.HasCommands);
        Assert.False(vm.IsCommandStripOpen);
        vm.PromptText = "/";
        vm.PromptCaretIndex = 1;
        Assert.True(Phone.Until(() => vm.IsCommandStripOpen && strip.IsVisible));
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

    [AvaloniaFact]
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

        vm.PromptText = "check /review";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.False(vm.IsCommandStripOpen);
        Assert.False(vm.IsMentionStripOpen);
    }

    [AvaloniaFact]
    public async Task Remote_wire_carries_live_skill_commands_and_delivers_the_selected_prompt_exactly()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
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
        var session = host.Projects[0].Sessions.Single();
        phone.Shell.ShowSession(session);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var vm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => vm.IsLoaded && vm.Composer.HasCommands));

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
        Assert.True(Phone.Until(() => hostConversation.Prompts.TryDequeue(out var prompt) && prompt.Text == "/release-notes v1.2"));
    }
}
