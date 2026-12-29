using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Settings;
using Octopus.Storage;
using Xunit;
using Workbench = Octopus.App.Tests.InsetLayoutTests.Workbench;

namespace Octopus.App.Tests;

public sealed class BotGroupComposerTests
{
    [Theory]
    [InlineData(WindowCaptionStyle.MacOS, "zh-CN", "dark")]
    [InlineData(WindowCaptionStyle.Windows, "en-US", "light")]
    [InlineData(WindowCaptionStyle.MacOS, "en-US", "light")]
    [InlineData(WindowCaptionStyle.Windows, "zh-CN", "dark")]
    public void Team_items_and_settings_share_the_first_row_with_the_window_controls(WindowCaptionStyle captions, string language, string theme)
    {
        var previous = AppLangResources.CurrentLanguage;
        try
        {
            using var shell = new Workbench(captions, preset: null, width: 1280, height: 820);
            shell.Runtime.ThemeService.SetTheme(theme);
            AppLangResources.SetLanguage(language);
            OpenGroup(shell, chinese: language == "zh-CN");
            if (!shell.Runtime.LayoutState.ShowSecondarySidebar) shell.Click(Action(shell, "toggle-right-panel"));
            var shot = $"{captions}-{language}";
            shell.Shot($"tabs-{shot}");
            Assert.Null(shell.Find("octopus-right-topbar"));
            var panel = shell.Need("octopus-right-panel").GetBoundingClientRect();
            var bar = shell.Need("bot-group-right-tabs");
            var bounds = bar.GetBoundingClientRect();
            Assert.Equal(panel.Top, bounds.Top, 1);
            Assert.Equal("caption", bar.GetAttribute("data-window-region"));
            Assert.Equal("3", shell.Need("bot-group-tab-overview-count").TextContent);
            var close = Action(shell, "close-right-panel");
            Assert.True(Workbench.HasAncestorAttribute(close, "data-slot", "bot-group-right-tabs"));
            var controls = close.GetBoundingClientRect();
            Assert.InRange(controls.Top, bounds.Top, bounds.Bottom - controls.Height);
            if (captions == WindowCaptionStyle.Windows)
            {
                var buttons = Assert.Single(shell.FindAll("octopus-win-captions")).GetBoundingClientRect();
                Assert.True(controls.Right <= buttons.Left && buttons.Right <= panel.Right);
            }

            var card = shell.Need("group-member-card");
            Assert.InRange(card.GetBoundingClientRect().Top - bounds.Bottom, 0, 16);
            shell.Click(shell.Need("bot-group-tab-items"));
            Assert.Equal("items", shell.Need("bot-group-right-panel").GetAttribute("data-tab"));
            Assert.NotNull(shell.Find("group-items-empty"));
            shell.Shot($"tabs-items-{shot}");
            shell.Click(shell.Need("bot-group-tab-settings"));
            Assert.Equal("true", shell.Need("bot-group-tab-settings").GetAttribute("data-active"));
            Assert.NotNull(shell.Find("group-settings-form"));
            shell.Shot($"tabs-settings-{shot}");
            shell.Click(shell.Need("bot-group-tab-overview"));
            Assert.Equal(3, shell.FindAll(null, "data-action", "group-mention-member").Count);

            var divider = shell.Need("octopus-right-splitter");
            var split = divider.GetBoundingClientRect();
            shell.Drag(divider, new Point(split.Left + 120, split.Top + (split.Height / 2)));
            shell.Shot($"tabs-narrow-{shot}");
            Assert.Equal(220, shell.Need("octopus-right-panel").GetBoundingClientRect().Width, 1);
            AssertTabIndicator(shell, "overview");
            foreach (var key in new[] { "items", "settings", "overview" })
            {
                var tab = shell.Need($"bot-group-tab-{key}");
                var rect = tab.GetBoundingClientRect();
                var right = Action(shell, "close-right-panel").GetBoundingClientRect();
                Assert.True(rect.Right <= right.Left, $"The {key} tab ends at {rect.Right}. Close starts at {right.Left}.");
                shell.Click(tab);
                Assert.Equal(key, shell.Need("bot-group-right-panel").GetAttribute("data-tab"));
                AssertTabIndicator(shell, key);
                if (key == "settings")
                {
                    shell.Shot($"tabs-narrow-settings-{shot}");
                    var directory = shell.Need("group-settings-directory");
                    var path = Assert.Single(Descendants(directory).OfType<InputElement>());
                    Assert.Equal(AppLangResources.Get(AppLangResourceKind.FolderBrowserEditPath), path.Placeholder);
                    Assert.True(shell.Need("group-settings-reply").GetBoundingClientRect().Height > 55);
                }
            }

            divider = shell.Need("octopus-right-splitter");
            split = divider.GetBoundingClientRect();
            shell.Drag(divider, new Point(split.Left - 190, split.Top + (split.Height / 2)));
            AssertTabIndicator(shell, "overview");
            Assert.True(shell.Need("bot-group-tab-overview-label").GetBoundingClientRect().Width > 0);
            shell.Click(Action(shell, "close-right-panel"));
            Assert.Empty(shell.FindAll("bot-group-right-panel"));
        }
        finally
        {
            AppLangResources.SetLanguage(previous);
        }
    }

    private static void AssertTabIndicator(Workbench shell, string key)
    {
        var indicator = shell.Need("explorer-tab-indicator").GetBoundingClientRect();
        var active = shell.Need($"bot-group-tab-{key}").GetBoundingClientRect();
        // After a drag, text and the absolute indicator can round to adjacent pixels.
        Assert.InRange(Math.Abs(active.Left - indicator.Left), 0, 1);
        Assert.InRange(Math.Abs(active.Right - indicator.Right), 0, 1);
    }

    [Theory]
    [InlineData("zh-CN", "dark", 1280)]
    [InlineData("en-US", "light", 1040)]
    public void Group_uses_one_resizable_team_panel_and_keeps_the_draft_when_toggled(string language, string theme, int width)
    {
        var previous = AppLangResources.CurrentLanguage;
        try
        {
            using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 820, preset: null, width: width);
            shell.Runtime.ThemeService.SetTheme(theme);
            AppLangResources.SetLanguage(language);
            var chinese = language == "zh-CN";
            OpenGroup(shell, chinese);
            if (!shell.Runtime.LayoutState.ShowSecondarySidebar) shell.Click(Action(shell, "toggle-right-panel"));
            shell.Shot($"room-{language}");
            var panel = Assert.Single(shell.FindAll("bot-group-right-panel"));
            Assert.True(Workbench.HasAncestorAttribute(panel, "data-slot", "octopus-right-panel"));
            Assert.Equal(3, shell.FindAll(null, "data-action", "group-mention-member").Count);
            Assert.Null(shell.Find(null, "data-action", "group-toggle-inspector"));
            var room = shell.Need("bot-group-room").GetBoundingClientRect();
            var stream = shell.Need("bot-group-messages").GetBoundingClientRect();
            Assert.Equal(room.Width, stream.Width);
            var input = Editor(shell);
            Assert.True(input.IsMultiline);
            Assert.InRange(input.GetBoundingClientRect().Height, 38, 80);
            AssertToolbarFits(shell);
            shell.Click(input);
            var prefix = chinese ? "请同步今天的进展" : "Please share an update";
            shell.Type(prefix);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotGroupComposerRepliesNone), shell.Need("group-reply-hint").TextContent);
            shell.Click(Action(shell, "group-mention-member"));
            Assert.StartsWith(prefix + " @", input.Value, StringComparison.Ordinal);
            Assert.Contains(input.Value[(prefix.Length + 2)..].TrimEnd(), shell.Need("group-reply-hint").TextContent, StringComparison.Ordinal);
            Assert.True(input.IsFocused);
            var draft = input.Value;
            shell.Click(Action(shell, "close-right-panel"));
            Assert.False(shell.Runtime.LayoutState.ShowSecondarySidebar);
            Assert.Empty(shell.FindAll("bot-group-right-panel"));
            Assert.True(shell.Need("bot-group-messages").GetBoundingClientRect().Width > stream.Width);
            Assert.Equal(draft, Editor(shell).Value);
            AssertToolbarFits(shell);
            shell.Shot($"room-wide-{language}");
            shell.Click(Action(shell, "toggle-right-panel"));
            Assert.Single(shell.FindAll("bot-group-right-panel"));
            Assert.Equal(draft, Editor(shell).Value);
            shell.Click(Action(shell, "toggle-mention-picker"));
            Assert.Equal(3, shell.FindAll(null, "data-action", "mention-member").Count);
            shell.Shot($"room-mentions-{language}");
            shell.Click(shell.FindAll(null, "data-action", "mention-member")[^1]);
            AssertToolbarFits(shell);
            shell.Shot($"room-draft-{language}");
        }
        finally
        {
            AppLangResources.SetLanguage(previous);
        }
    }

    [Fact]
    public void Mention_picker_filters_at_the_caret_and_inserts_one_token_without_discarding_the_suffix()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, width: 1280, height: 820);
        OpenGroup(shell);
        var input = Editor(shell);
        shell.Click(input);
        shell.Type("Please check");
        input.SetSelectionRange(7, 7);
        shell.Type("@des");
        Assert.Single(shell.FindAll(null, "data-action", "mention-member"));
        Assert.Null(shell.Find(null, "data-action", "mention-everyone"));
        shell.Key(PhysicalKey.Enter);
        Assert.Equal("Please @Design check", input.Value);
        Assert.Equal(15, input.SelectionEnd);
        Assert.NotNull(input.HighlightSpans);
        Assert.Single(input.HighlightSpans);
        Assert.Null(shell.Find("group-mention-picker"));
        input.SetSelectionRange(input.Value.Length, input.Value.Length);
        shell.Type(" @");
        Assert.DoesNotContain("@@", Action(shell, "mention-everyone").TextContent, StringComparison.Ordinal);
        shell.Shot("mention-picker");
        shell.Click(Action(shell, "mention-everyone"));
        Assert.Equal("Please @Design check @everyone ", input.Value);
        Assert.Equal(AwBotUiHelpers.Format(AppLangResourceKind.BotGroupComposerRepliesAll, 3), shell.Need("group-reply-hint").TextContent);
        Assert.True(input.IsFocused);
        shell.Click(Action(shell, "toggle-mention-picker"));
        Assert.NotNull(shell.Find("group-mention-picker"));
        shell.Key(PhysicalKey.Escape);
        Assert.Null(shell.Find("group-mention-picker"));
        shell.Type("mail@example.com");
        Assert.Null(shell.Find("group-mention-picker"));
        shell.Type(" @not-a-member");
        Assert.Null(shell.Find("group-mention-picker"));
        shell.Click(Action(shell, "toggle-mention-picker"));
        Assert.NotNull(shell.Find("group-mention-picker"));
        shell.Click(shell.Need("bot-group-messages"));
        Assert.Null(shell.Find("group-mention-picker"));
        Assert.EndsWith("mail@example.com @not-a-member", input.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Mode_and_permission_choices_are_distinct_and_keep_their_effect_on_the_live_group()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, width: 1280, height: 820);
        OpenGroup(shell);
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var service = bridge.GroupService;
        Assert.NotNull(service);
        var permission = shell.Need("group-permission-trigger");
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.PermissionDefault), permission.GetAttribute("aria-label"));
        shell.Click(shell.Need("bot-group-agent-trigger"));
        shell.Shot("mode-picker");
        shell.Click(shell.Need("bot-group-unified-mode-choice", "data-choice-id", "unified:plan"));
        shell.WaitUntil(() => service.CurrentGroup?.PermissionMode == BotGroupPermissionModes.ReadOnly, "Plan must use read-only permissions.");
        shell.Click(shell.Need("group-permission-trigger"));
        Assert.Equal(5, shell.FindAll("group-permission-choice").Count);
        shell.Click(shell.Need("group-permission-choice", "data-permission", BotGroupPermissionModes.Ask));
        shell.WaitUntil(() => service.CurrentGroup?.PermissionMode == BotGroupPermissionModes.Ask, "Ask must override the preset.");
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiModeLabel), shell.Need("bot-group-agent-trigger").GetAttribute("aria-label"));
    }

    [Fact]
    public void Composer_grows_to_a_limit_and_follows_the_modified_enter_setting()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, width: 1280, height: 820);
        AwAppHost.Get<ISettingsStore>().Update(s => s.ComposerSendShortcut = ComposerSendShortcuts.ModEnter);
        OpenGroup(shell);
        var input = Editor(shell);
        shell.Click(input);
        var minHeight = shell.Need("group-composer-input").GetBoundingClientRect().Height;
        shell.Type("first");
        shell.Key(PhysicalKey.Enter);
        shell.Type("second");
        Assert.Equal("first\nsecond", input.Value);
        shell.Type(string.Concat(Enumerable.Repeat("\nanother line", 24)));
        var height = shell.Need("group-composer-input").GetBoundingClientRect().Height;
        Assert.InRange(height, minHeight + 20, 240);
        Assert.True(input.GetBoundingClientRect().Height > height);
        AssertToolbarFits(shell);
    }

    [Fact]
    public void Standalone_room_keeps_its_inspector_and_submits_a_multiline_message_once()
    {
        using var session = AwTestApp.Fresh();
        var group = new AwBotGroupEntry("g", "Room", "", ["bot"], "", 0);
        var room = new AwBotGroupRoomView { Group = group, Members = [new BotDefinition { Id = "bot", Name = "Design" }] };
        using var mounted = session.MountNode(room, new Size(840, 640));
        session.PumpFrames(6);
        var elements = Descendants(mounted.Root.RootElement).ToList();
        Assert.Single(elements, x => x.GetAttribute("data-slot") == "bot-group-right-panel");
        Assert.Single(elements, x => x.GetAttribute("data-action") == "group-toggle-inspector");
        var input = Assert.Single(elements.OfType<InputElement>(), x => x.IsMultiline);
        input.Focus();
        mounted.Window.TypeText("one");
        Key(KeyModifiers.Shift);
        mounted.Window.TypeText("two");
        session.PumpFrames(3);
        Assert.Equal("one\ntwo", input.Value);
        mounted.Window.HeadlessTextInput.Compose("ni");
        Assert.True(input.IsComposing);
        Key(KeyModifiers.None);
        Assert.Equal("one\ntwo", input.Value);
        mounted.Window.HeadlessTextInput.CommitComposition("你");
        session.PumpFrames(2);
        Assert.Equal("one\ntwo你", input.Value);
        Key(KeyModifiers.None);
        Assert.Empty(input.Value);
        Key(KeyModifiers.None);
        var stream = Assert.Single(Descendants(mounted.Root.RootElement), x => x.GetAttribute("data-slot") == "bot-group-messages");
        Assert.Contains("one\ntwo你", Assert.Single(stream.Children).TextContent, StringComparison.Ordinal);

        void Key(KeyModifiers modifiers)
        {
            mounted.Root.Input.DispatchKey(new RawKeyEvent(
                RawKeyEventType.Down, PhysicalKey.Enter, modifiers, false, 0, TimeSpan.FromMilliseconds(10)));
            session.PumpFrames(4);
        }
    }

    [Theory]
    [InlineData(318)]
    [InlineData(648)]
    public void A_working_group_keeps_stop_and_send_in_reach_and_preserves_edits_during_delivery(int width)
    {
        using var session = AwTestApp.Fresh();
        var stopped = 0;
        var delivery = new TaskCompletionSource();
        var sent = new List<string>();
        var composer = new AwBotGroupComposerView
        {
            Members = [new BotDefinition { Id = "bot", Name = "Design" }],
            IsWorking = true,
            CanSetPermission = true,
            OnStop = () => stopped++,
            OnSendAsync = (text, _) =>
            {
                sent.Add(text);
                return delivery.Task;
            },
        };
        using var mounted = session.MountNode(new Div
        {
            Style = "display: flex; flex-direction: column; justify-content: flex-end; width: 100%; height: 100%;"
                + " background-color: var(--arc-background);",
            Children = [composer],
        }, new Size(width, 260));
        session.PumpFrames(6);
        var input = Assert.Single(Descendants(mounted.Root.RootElement).OfType<InputElement>(), x => x.IsMultiline);
        var stop = mounted.FindByAttribute("data-action", "group-stop-active");
        var send = mounted.FindByAttribute("data-action", "group-send");
        var permission = mounted.FindByAttribute("data-slot", "group-permission-trigger");
        Assert.NotNull(stop);
        Assert.NotNull(send);
        Assert.NotNull(permission);
        var stopBox = stop.GetBoundingClientRect();
        var sendBox = send.GetBoundingClientRect();
        Assert.True(permission.GetBoundingClientRect().Right < stopBox.Left && stopBox.Right <= sendBox.Left && sendBox.Right < width);
        mounted.Click(stop);
        Assert.Equal(1, stopped);
        mounted.Click(send);
        Assert.Empty(sent);
        input.Focus();
        mounted.Window.TypeText("@Design please review");
        session.PumpFrames(12);
        Workbench.Capture(mounted.Root.RootElement, $"working-{width}");
        mounted.Click(send);
        Assert.Equal("@Design please review", Assert.Single(sent));
        input.Focus();
        input.SelectAll();
        mounted.Window.TypeText("A follow-up");
        session.PumpFrames(3);
        mounted.Click(send);
        Assert.Single(sent);
        delivery.SetResult();
        session.PumpFrames(6);
        Assert.Equal("A follow-up", input.Value);
        mounted.Click(send);
        Assert.Equal(["@Design please review", "A follow-up"], sent);
        Assert.Empty(input.Value);
    }

    [Theory]
    [InlineData("@测试，", 4, 4, "@测试，@Design ", 12)]
    [InlineData("@测试，请看", 6, 6, "@测试，请看 @Design ", 15)]
    [InlineData("@Test, @de", 10, 10, "@Test, @Design ", 15)]
    [InlineData("@Test.", 6, 6, "@Test. @Design ", 15)]
    [InlineData("@ui-kit", 7, 7, "@Design ", 8)]
    [InlineData("Issue", 5, 5, "Issue @Design ", 14)]
    [InlineData("To @de today", 6, 6, "To @Design today", 11)]
    [InlineData("To Foo today", 3, 7, "To @Design today", 11)]
    [InlineData("user@demo", 9, 9, "user@demo @Design ", 18)]
    public void Mentions_replace_the_current_query_or_selection(string draft, int start, int end, string result, int caret)
    {
        Assert.Equal((result, caret), AwBotGroupMentions.Insert(draft, start, end, "Design"));
    }

    [Fact]
    public void Keyboard_mention_selection_handles_chinese_punctuation_and_keeps_the_caret_ready_for_typing()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, width: 1280, height: 820);
        OpenGroup(shell, chinese: true);
        var input = Editor(shell);
        shell.Click(input);
        shell.Type("@测试，@");
        Assert.Equal(3, shell.FindAll(null, "data-action", "mention-member").Count);
        shell.Key(PhysicalKey.ArrowDown);
        shell.Key(PhysicalKey.Tab);
        Assert.True(input.IsFocused);
        shell.Type("请同步进度");
        Assert.Equal("@测试，@设计助手 请同步进度", input.Value);
        Assert.NotNull(input.HighlightSpans);
        Assert.Equal(2, input.HighlightSpans.Count);
        Assert.Null(shell.Find("group-mention-picker"));
    }

    [Fact]
    public void Draft_reply_hint_and_highlights_follow_the_group_routing_rules()
    {
        BotDefinition[] bots = [new() { Id = "d", Name = "Design" }, new() { Id = "t", Name = "Test" }];
        var mode = new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Bot, BotId = "t" };
        var preview = AwBotGroupMentions.Preview("Use `@Design` and \"@everyone\" as examples", bots, mode);
        Assert.Null(preview.Highlights);
        Assert.Equal(AwBotUiHelpers.Format(AppLangResourceKind.BotGroupComposerRepliesMentions, "Test"), preview.Hint);
        mode.Kind = BotGroupReplyModeKind.All;
        var all = AwBotGroupMentions.Preview("Read @/tmp/file", bots, mode);
        Assert.Null(all.Highlights);
        Assert.Equal(AwBotUiHelpers.Format(AppLangResourceKind.BotGroupComposerRepliesAll, 2), all.Hint);
        var explicitBot = AwBotGroupMentions.Preview("> @Test\n@Design please check", bots, mode);
        Assert.NotNull(explicitBot.Highlights);
        Assert.Single(explicitBot.Highlights);
        Assert.Equal(AwBotUiHelpers.Format(AppLangResourceKind.BotGroupComposerRepliesMentions, "Design"), explicitBot.Hint);
        bots[1].Name = "Design";
        var ambiguous = AwBotGroupMentions.Preview("@Design please check", bots, mode);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.BotGroupComposerErrorAmbiguous), ambiguous.Hint);
    }

    [Fact]
    public void A_rejected_send_preserves_the_editable_draft_and_success_clears_it()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, preset: null);
        AwAppHost.Get<ISettingsStore>().Update(s => s.ComposerSendShortcut = ComposerSendShortcuts.ModEnter);
        OpenGroup(shell);
        var input = Editor(shell);
        shell.Click(input);
        shell.Type("@unlisted please check");
        shell.Click(Action(shell, "group-send"));
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var service = bridge.GroupService;
        Assert.NotNull(service);
        var group = service.CurrentGroup;
        Assert.NotNull(group);
        shell.WaitUntil(() => shell.Find("group-room-error") is not null, "An unknown mention should show the error.");
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.BotGroupComposerErrorUnknown),
            shell.Need("group-room-error").TextContent, StringComparison.Ordinal);
        Assert.Equal("@unlisted please check", input.Value);
        Assert.Empty(service.ReadRoom(group.Id, null).Messages);
        input.Focus();
        input.SelectAll();
        shell.Type("A note for this room");
        shell.Key(PhysicalKey.Enter, KeyModifiers.Control);
        shell.WaitUntil(() => input.Value.Length == 0, "The group accepted the edited draft.");
        Assert.Equal("A note for this room", Assert.Single(service.ReadRoom(group.Id, null).Messages).Text);
        Assert.Null(shell.Find("group-room-error"));
    }

    private static IEnumerable<Element> Descendants(Element root)
    {
        yield return root;
        foreach (var child in root.Children.SelectMany(Descendants)) yield return child;
    }

    private static void AssertToolbarFits(Workbench shell)
    {
        var card = shell.Need("group-composer-card").GetBoundingClientRect();
        var send = Action(shell, "group-send").GetBoundingClientRect();
        var mention = Action(shell, "toggle-mention-picker").GetBoundingClientRect();
        var mode = shell.Need("bot-group-agent-trigger").GetBoundingClientRect();
        var permission = shell.Need("group-permission-trigger").GetBoundingClientRect();
        Assert.True(card.Left < mention.Left && mention.Right <= mode.Left && mode.Right <= permission.Left);
        Assert.True(permission.Right < send.Left && send.Right < card.Right && send.Bottom < card.Bottom);
        Assert.InRange(Math.Abs(mention.Top - send.Top), 0, 3);
        Assert.InRange(Math.Abs(permission.Top - send.Top), 0, 3);
    }

    private static void OpenGroup(Workbench shell, bool chinese = false)
    {
        var bridge = shell.Runtime.BotBridge;
        Assert.NotNull(bridge);
        var bots = new[]
        {
            bridge.CreateBot(Request(chinese ? "测试" : "Testing", "#FF772A")),
            bridge.CreateBot(Request(chinese ? "设计助手" : "Design", "#5B5BD6")),
            bridge.CreateBot(Request(chinese ? "仓库审阅与回归验证助手" : "Review", "#169986")),
        };
        var group = bridge.CreateGroup(new CreateBotGroupRequest(chinese ? "Bot 群组" : "Bot group", [.. bots.Select(b => b.Id)]));
        Assert.NotNull(group);
        shell.Runtime.SidebarState.EnterBotMode();
        shell.Pump(12);
        shell.Click(shell.Need("group-avatar-cluster"));
        Assert.NotNull(shell.Find("bot-group-room"));
    }

    private static NewBotRequest Request(string name, string color) =>
        new(name, "codex", color, "blank", Soul: "", Surface: "gui", Activate: false, LookAroundEnabled: false, TidyUpMemoryEnabled: false);

    private static Element Action(Workbench shell, string action) => shell.Need(null, "data-action", action);

    private static InputElement Editor(Workbench shell) =>
        Assert.IsAssignableFrom<InputElement>(Assert.Single(shell.Need("group-composer-input").Children));
}
