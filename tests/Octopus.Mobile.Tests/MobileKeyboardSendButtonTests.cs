using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests verifying that tapping mobile buttons (especially composer Send buttons) while a text input
/// has focus and the soft keyboard is open succeeds on the very first tap instead of losing focus and collapsing
/// the keyboard before pointerup arrives.
/// </summary>
public sealed class MobileKeyboardSendButtonTests
{
    private static (ConversationPage Page, ConversationViewModel ViewModel, RemoteSession Session) OpenDemoConversation(Phone phone)
    {
        phone.Workspace.ConversationStep = TimeSpan.FromMilliseconds(40);
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Model() is ConversationViewModel { IsLoaded: true }));
        Assert.True(Phone.Until(() => phone.Shell.Stack is { IsTransitioning: false }));
        Phone.Settle(350);
        var page = phone.Top<ConversationPage>();
        return (page, (ConversationViewModel)page.Model(), gui);
    }

    /// <summary>
    /// Mirrors iOS/Android soft-keyboard safe-area behavior: whenever text input focus opens or dismisses the
    /// soft keyboard, <c>env(safe-area-inset-bottom)</c> updates immediately so controls anchored above the
    /// keyboard shift vertically.
    /// </summary>
    private static IDisposable SimulateSoftKeyboardSafeArea(Screen screen, double keyboardHeight = 320, double baseBottom = 34)
    {
        void Sync() => screen.Window.SendSafeArea(
            new Thickness(0, 44, 0, screen.Window.HeadlessTextInput.IsKeyboardShown ? keyboardHeight : baseBottom));

        void OnFocusChanged(FocusChangedEventArgs _) => Sync();

        screen.Host.Root.FocusManager.FocusChanged += OnFocusChanged;
        Sync();
        Screen.Pump();
        return new ActionDisposable(() => screen.Host.Root.FocusManager.FocusChanged -= OnFocusChanged);
    }

    [Fact]
    public void Conversation_send_button_sends_on_first_tap_while_prompt_is_focused_and_keyboard_is_open()
    {
        using var phone = new Phone();
        var (_, vm, session) = OpenDemoConversation(phone);
        var screen = phone.Screen;
        using var keyboard = SimulateSoftKeyboardSafeArea(screen);

        screen.Tap("PromptField");
        Assert.True(screen.Field("PromptField").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);

        screen.Type("第一下就能发出");
        Assert.Equal("第一下就能发出", vm.PromptText);
        Assert.True(vm.CanSend);
        var sendRectBefore = screen.Get("SendButton").BoundingRect;

        var demo = phone.Workspace.Conversations[session.Id];
        var sentBefore = demo.Sent.Count;

        // First tap on SendButton while keyboard is open must not blur the field on pointerdown or shift the button away.
        screen.Tap("SendButton");

        Assert.True(Phone.Until(() => demo.Sent.Count == sentBefore + 1), "SendButton must trigger on the first tap while keyboard is open.");
        Assert.Equal("第一下就能发出", demo.Sent[^1]);
        Assert.Equal("", vm.PromptText);
        Assert.True(screen.Field("PromptField").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);
        Assert.True(Math.Abs(screen.Get("ComposerBar").BoundingRect.Bottom - sendRectBefore.Bottom) < 20);
    }

    [Fact]
    public void Conversation_send_button_commits_active_ime_composition_before_sending()
    {
        using var phone = new Phone();
        var (_, vm, session) = OpenDemoConversation(phone);
        var screen = phone.Screen;
        using var keyboard = SimulateSoftKeyboardSafeArea(screen);

        screen.Tap("PromptField");
        screen.Type("修复 ");
        screen.Window.HeadlessTextInput.Compose("发送按钮");
        Phone.Pump();
        Assert.True(screen.Field("PromptField").IsComposing);

        var demo = phone.Workspace.Conversations[session.Id];
        var sentBefore = demo.Sent.Count;

        screen.Tap("SendButton");

        Assert.True(Phone.Until(() => demo.Sent.Count == sentBefore + 1));
        Assert.Equal("修复 发送按钮", demo.Sent[^1]);
        Assert.Equal("", vm.PromptText);
    }

    [Fact]
    public void Conversation_composer_overlay_button_opens_sheet_on_first_tap_and_dismisses_keyboard()
    {
        using var phone = new Phone();
        var (_, vm, _) = OpenDemoConversation(phone);
        var screen = phone.Screen;
        using var keyboard = SimulateSoftKeyboardSafeArea(screen);

        screen.Tap("PromptField");
        Assert.True(screen.Field("PromptField").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);

        // Tapping the model trigger above the keyboard must open the sheet on the first tap, then clear focus.
        screen.Tap("ModelEffortTrigger");
        Assert.True(Phone.Until(() => vm.IsComposerSettingsOpen));
        Phone.Pump();
        Assert.False(screen.Field("PromptField").IsFocused);
        Assert.False(screen.Window.HeadlessTextInput.IsKeyboardShown);
    }

    [Fact]
    public void Tapping_outside_controls_still_blurs_prompt_and_dismisses_keyboard()
    {
        using var phone = new Phone();
        OpenDemoConversation(phone);
        var screen = phone.Screen;
        using var keyboard = SimulateSoftKeyboardSafeArea(screen);

        screen.Tap("PromptField");
        Assert.True(screen.Field("PromptField").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);

        // The timeline center may contain a button after platform-dependent font layout. Tap its empty side margin.
        var timeline = screen.Get("TimelineScroll");
        var bounds = timeline.BoundingRect;
        var content = screen.Get("TimelineContentStack").BoundingRect;
        var gutter = new Point((bounds.Left + content.Left) / 2, (bounds.Top + screen.Field("PromptField").BoundingRect.Top) / 2);
        Assert.Same(timeline, screen.Host.Pipeline.HitTest(gutter));
        screen.Tap(gutter);
        Phone.Pump();

        Assert.False(screen.Field("PromptField").IsFocused);
        Assert.False(screen.Window.HeadlessTextInput.IsKeyboardShown);
    }

    [Fact]
    public void Terminal_composer_send_button_sends_on_first_tap_while_keyboard_is_open()
    {
        using var phone = new Phone();
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var terminalSession = station.Projects[0].Sessions.First(session => !session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(terminalSession);
        Assert.True(Phone.Until(() => phone.Shell.Top is TerminalPage && phone.Shell.Stack is { IsTransitioning: false } && phone.Screen.Find("FitAndTypeButton") is not null));
        Phone.Settle(350);

        var screen = phone.Screen;
        var vm = phone.Model<TerminalViewModel>();
        using var keyboard = SimulateSoftKeyboardSafeArea(screen);

        screen.Tap("FitAndTypeButton");
        Assert.True(Phone.Until(() => vm.IsComposing && screen.Find("Composer") is not null));

        screen.Tap("Composer");
        Assert.True(screen.Field("Composer").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);

        screen.Type("ls -la");
        Assert.Equal("ls -la", vm.ComposeText);

        screen.Tap("SendButton");

        Assert.True(Phone.Until(() => vm.ComposeText == ""), "Terminal SendButton must send on the first tap while keyboard is open.");
        Assert.True(screen.Field("Composer").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);
    }

    [Fact]
    public void Bot_group_send_button_sends_on_first_tap_while_keyboard_is_open()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).First();
        phone.Shell.ShowBotGroup(group);
        Assert.True(Phone.Until(() => phone.Shell.Top is BotGroupDetailPage && phone.Shell.Stack is { IsTransitioning: false } && phone.Screen.Find("GroupComposerField") is not null));
        Phone.Settle(350);

        var screen = phone.Screen;
        var vm = phone.Model<BotGroupDetailViewModel>();
        using var keyboard = SimulateSoftKeyboardSafeArea(screen);

        screen.Tap("GroupComposerField");
        Assert.True(screen.Field("GroupComposerField").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);

        screen.Type("群聊一键发送");
        Assert.Equal("群聊一键发送", vm.ComposerText);
        Assert.True(vm.CanSend);

        screen.Tap("GroupSendButton");

        Assert.True(Phone.Until(() => vm.ComposerText == ""), "GroupSendButton must send on the first tap while keyboard is open.");
        Assert.True(screen.Field("GroupComposerField").IsFocused);
        Assert.True(screen.Window.HeadlessTextInput.IsKeyboardShown);
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
