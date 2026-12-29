using Octopus.Core.Bots;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class BotSystemTriggerAndHeaderTests
{
    private const string LookAroundWire =
        "[Octopus scheduled run: look-around]\n"
        + "Look around: check your connected apps, open work items and recent chats for anything new that needs the owner's attention.";

    [Fact]
    public void Scheduled_run_entry_is_a_system_trigger_and_not_a_person_bubble()
    {
        var entry = new ConversationUserEntry("u1")
        {
            Text = LookAroundWire,
        };

        Assert.True(entry.IsSystemTrigger);
        Assert.False(entry.IsPersonMessage);
        Assert.False(entry.IsCollabMessage);
        Assert.True(entry.CanExpandSystemTrigger);
        Assert.False(entry.IsSystemTriggerExpanded);
        Assert.Equal(BotSystemTriggerKind.LookAround, entry.SystemTrigger!.Kind);
        Assert.StartsWith("Look around:", entry.DisplayText, StringComparison.Ordinal);

        entry.ToggleSystemTriggerCommand.Execute(null);
        Assert.True(entry.IsSystemTriggerExpanded);

        entry.Text = BotSystemTriggerEnvelope.AutoCompactPrompt;
        Assert.True(entry.IsSystemTrigger);
        Assert.False(entry.IsPersonMessage);
        Assert.False(entry.CanExpandSystemTrigger);
        Assert.Equal(BotSystemTriggerKind.AutoCompact, entry.SystemTrigger!.Kind);

        entry.Text = "帮我查一下今天的日程";
        Assert.False(entry.IsSystemTrigger);
        Assert.True(entry.IsPersonMessage);
        Assert.Equal("帮我查一下今天的日程", entry.DisplayText);
    }

    [Fact]
    public void Mobile_conversation_renders_system_trigger_as_collapsible_divider_pill()
    {
        var workspace = new DemoWorkspace();
        var session = workspace.Hosts
            .SelectMany(static h => h.Projects)
            .SelectMany(static p => p.Sessions)
            .First(static s => s.IsGui);
        var shell = new MobileShell(workspace, new DemoAccount());
        using var vm = new ConversationViewModel(session, workspace, shell);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        vm.Entries.Clear();
        vm.Entries.Add(new ConversationUserEntry("sys-1") { Text = LookAroundWire });
        Phone.Pump();

        var triggerEntry = screen.Find("SystemTriggerEntry");
        Assert.NotNull(triggerEntry);
        Assert.Equal("LookAround", triggerEntry.GetAttribute("data-trigger-kind"));
        Assert.Equal("false", triggerEntry.GetAttribute("data-expanded"));
        Assert.Null(screen.Find("SystemTriggerDetail"));

        // Expanding on tap reveals the prompt without ever rendering a user bubble.
        var pill = screen.Find("SystemTriggerPill");
        Assert.NotNull(pill);
        screen.Tap(pill);
        Phone.Pump();

        Assert.Equal("true", screen.Find("SystemTriggerEntry")!.GetAttribute("data-expanded"));
        var prompt = screen.Find("SystemTriggerPrompt");
        Assert.NotNull(prompt);
        Assert.StartsWith("Look around:", prompt.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("[Octopus scheduled run:", prompt.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void BotHomePage_floating_header_keeps_bot_avatar_horizontally_centered_despite_asymmetric_actions()
    {
        var workspace = new DemoWorkspace();
        var account = new DemoAccount();
        var shell = new MobileShell(workspace, account, useBotHomeRoot: true);
        using var screen = new Screen(shell, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        Phone.Pump();

        var homePage = Assert.IsType<BotHomePage>(shell.Top);
        var vm = homePage.Vm;
        Assert.True(Phone.Until(() => vm.HasActiveBot && vm.HasActiveSession && vm.ShowChatQuickActions));
        Phone.Pump();

        var topBar = screen.Find("FloatingTopBar");
        var botPill = screen.Find("BotHeaderPill");
        var rightActions = screen.Find("ChatQuickActionsPill");
        Assert.NotNull(topBar);
        Assert.NotNull(botPill);
        Assert.NotNull(rightActions);

        var barRect = topBar.GetBoundingRect();
        var pillRect = botPill.GetBoundingRect();
        var barCenterX = barRect.X + (barRect.Width * 0.5f);
        var pillCenterX = pillRect.X + (pillRect.Width * 0.5f);

        Assert.InRange(Math.Abs(pillCenterX - barCenterX), 0f, 1.5f);
    }
}
