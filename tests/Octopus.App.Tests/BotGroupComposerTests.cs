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
    [Fact]
    public void History_and_session_navigation_stay_with_the_original_member_chat()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 820, preset: null, width: 1280);
        OpenGroup(shell);
        var service = AwAppHost.Get<IBotGroupService>();
        var group = Assert.IsType<BotGroupDefinition>(service.CurrentGroup);
        var member = group.Members[0];
        AwAppHost.Get<IBotGroupStore>().UpdateRoom(group.Id, room =>
        {
            for (var i = 0; i < 63; i++)
            {
                room.Messages.Add(new BotGroupMessage
                {
                    GroupId = group.Id,
                    Sequence = room.NextSequence++,
                    Text = $"Request {i}",
                    Turns = i is 0 or 1 or 62
                        ? [new BotGroupTurn
                        {
                            BotId = member.BotId,
                            ChatId = i == 1 ? "former" : member.ChatId,
                            BotName = "Testing",
                            Reply = $"Response {i}",
                            Status = BotGroupTurnStatus.Completed,
                        }]
                        : [],
                });
            }
        });
        shell.Click(Action(shell, "group-reconcile-turns"));
        shell.WaitUntil(() => shell.Find("group-earlier") is not null, "Only the latest page is rendered.");
        var scroll = shell.Need("bot-group-messages").ScrollController;
        Assert.True(scroll.MaxOffset.Y > 0);
        Assert.InRange(scroll.MaxOffset.Y - scroll.OffsetY, 0, 1);
        Action(shell, "group-turn-inspect").Focus();
        shell.Key(PhysicalKey.Enter);
        Assert.Equal("Response 62", shell.Need("group-details-reply").TextContent);
        shell.Click(shell.Need("group-session-navigation").Children[0]);
        Assert.Equal("Response 0", shell.Need("group-details-reply").TextContent);
        shell.Click(shell.Need("group-session-navigation").Children[^1]);
        Assert.Equal("Response 62", shell.Need("group-details-reply").TextContent);
        shell.Click(Action(shell, "group-details-close"));
        scroll.JumpTo(0, 0);
        shell.Pump(4);
        shell.Click(shell.Need("group-earlier").Children[0]);
        Assert.Null(shell.Find("group-earlier"));
        Assert.Equal(3, shell.FindAll(null, "data-action", "group-turn-inspect").Count);
        Assert.True(scroll.OffsetY < scroll.MaxOffset.Y);
    }

    [Fact]
    public void Delegated_work_and_the_team_panel_open_the_same_record_without_starting_another_run()
    {
        var previous = AppLangResources.CurrentLanguage;
        try
        {
            using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 820, preset: null, width: 1280);
            shell.Runtime.ThemeService.SetTheme("dark");
            AppLangResources.SetLanguage("zh-CN");
            OpenGroup(shell, chinese: true);
            var service = Assert.IsType<BotGroupService>(AwAppHost.Get<IBotGroupService>());
            var group = Assert.IsType<BotGroupDefinition>(service.CurrentGroup);
            var deliveries = 0;
            service.DeliverOverride = (_, _, _, _) =>
            {
                deliveries++;
                return Task.FromResult(true);
            };
            var send = service.SendMessageAsync(group.Id, group.Revision, "@测试 请和设计助手确认首版范围，再帮我汇总。",
                cancellationToken: TestContext.Current.CancellationToken);
            shell.WaitUntil(() => send.IsCompletedSuccessfully, "The coordinator received the request.");
            var lead = Assert.Single(Assert.Single(service.ReadRoom(group.Id).Messages).Turns);
            var dispatch = service.HandleTurnSettledAsync(lead.ChatId, lead.OperationId,
                "我请设计助手核对首版范围。\n/handoff @设计助手 评估首版需要交付的页面", false, null);
            shell.WaitUntil(() => dispatch.IsCompletedSuccessfully, "One task was assigned.");
            var work = Assert.Single(Assert.Single(service.ReadRoom(group.Id).Messages, m => m.IsExplicitAssignment).Turns);
            const string result = "首版需要两个页面。\n建议先完成列表页和详情页，筛选功能可以后续再加。";
            var reply = service.HandleTurnSettledAsync(work.ChatId, work.OperationId, result, false, null);
            shell.WaitUntil(() => reply.IsCompletedSuccessfully, "A completed task requested a summary.");
            var summary = Assert.Single(Assert.Single(service.ReadRoom(group.Id).Messages, m => m.IsCoordinatorSummary).Turns);
            var done = service.HandleTurnSettledAsync(summary.ChatId, summary.OperationId,
                "首版先交付列表页和详情页，筛选功能放到下一版。", false, null);
            shell.WaitUntil(() => done.IsCompletedSuccessfully && shell.Find("group-result-preview") is not null, "The room shows the result.");
            Assert.Equal("首版需要两个页面。", shell.Need("group-result-preview").TextContent);
            Assert.Single(shell.FindAll("group-handoff-source"));
            Assert.Equal(3, shell.FindAll("group-turn-bubble").Count);
            var details = shell.FindAll(null, "data-action", "group-turn-inspect").Single(e => e.GetAttribute("data-operation") == work.OperationId);
            shell.Click(details);
            shell.WaitUntil(() => shell.Find("group-turn-details") is not null, "The subtask opens its own details.");
            Assert.Equal(result, shell.Need("group-details-reply").TextContent);
            shell.Shot("group-handoff");
            shell.Click(Action(shell, "group-details-close"));
            var card = shell.FindAll("group-member-card").Single(c => c.GetAttribute("data-member-id") == work.BotId);
            shell.Click(Descendants(card).Single(e => e.GetAttribute("data-action") == "group-inspect-member"));
            Assert.Equal(work.OperationId, shell.Need("group-turn-details").GetAttribute("data-operation"));
            shell.Click(Action(shell, "group-details-refresh"));
            Assert.Equal(result, shell.Need("group-details-reply").TextContent);
            Assert.Equal(3, deliveries);
        }
        finally
        {
            AppLangResources.SetLanguage(previous);
        }
    }

    [Fact]
    public void Accepted_commands_are_collapsed_but_markdown_examples_and_unassigned_requests_stay_visible()
    {
        var turn = new BotGroupTurn { BotId = "lead", HandedOff = ["worker"] };
        BotDefinition[] members = [new() { Id = "worker", Name = "Worker" }, new() { Id = "qa", Name = "QA" }];
        var reply = "Starting.\n> /handoff @Worker example\n/handoff @Worker task\n/handoff @QA check";
        Assert.Equal("Starting.\n> /handoff @Worker example\n/handoff @QA check", AwBotGroupTimeline.DisplayReply(turn, reply, members));
        turn.HandedOff.Add("qa");
        const string assignment = "@Worker I0-B-002 please start coding.";
        Assert.Equal(assignment, AwBotGroupTimeline.DisplayReply(turn, assignment + "\n/handoff @QA check", members));
        Assert.Equal("Thanks @QA.", AwBotGroupTimeline.DisplayReply(turn, "Thanks @QA.\n/handoff @Worker work\n/handoff @QA check", members));
    }

    [Fact]
    public void A_numbered_task_from_review_appears_in_the_same_room_and_addresses_the_coder_once()
    {
        var previous = AppLangResources.CurrentLanguage;
        try
        {
            using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 860, preset: null, width: 1350);
            shell.Runtime.ThemeService.SetTheme("dark");
            AppLangResources.SetLanguage("zh-CN");
            var bridge = shell.Runtime.BotBridge;
            Assert.NotNull(bridge);
            var planner = bridge.CreateBot(Request("@Planner-GPT", "#7557EC"));
            var coder = bridge.CreateBot(Request("@Coder-DS", "#E87729"));
            var group = Assert.IsType<BotGroupDefinition>(bridge.CreateGroup(new CreateBotGroupRequest("Bot Group", [planner.Id, coder.Id])));
            var service = Assert.IsType<BotGroupService>(bridge.GroupService);
            service.DeliverOverride = static (_, _, _, _) => Task.FromResult(true);
            shell.Runtime.SidebarState.EnterBotMode();
            shell.Pump(12);
            shell.Click(shell.Need("group-avatar-cluster"));
            var input = Editor(shell);
            shell.Click(input);
            shell.Type("@plan");
            var option = Assert.Single(shell.FindAll(null, "data-action", "mention-member"));
            Assert.DoesNotContain("@@", option.TextContent, StringComparison.Ordinal);
            shell.Key(PhysicalKey.Enter);
            Assert.Equal("@Planner-GPT ", input.Value);
            shell.Type("请按顺序完成两项验证，每项完成后复核。");
            shell.Click(Action(shell, "group-send"));
            shell.WaitUntil(() => shell.Find("group-turn-bubble") is not null, "The planner received the request.");

            void Complete(string botId, string reply)
            {
                var turn = Assert.Single(service.ReadRoom(group.Id).Messages.Last().Turns);
                Assert.Equal(botId, turn.BotId);
                var settle = service.HandleTurnSettledAsync(turn.ChatId, turn.OperationId, reply, false, null);
                shell.WaitUntil(() => settle.IsCompletedSuccessfully, "The current task settled.");
                shell.Pump(5);
            }

            Complete(planner.Id, "先检查前置条件。\n/handoff @Coder-DS I0-B-001 核对前置条件");
            Complete(coder.Id, "I0-B-001 已完成，前置条件满足。");
            Complete(planner.Id, "第一项已验收。\n@Coder-DS **I0-B-002 已正式下发，请立即开始编码。**\n\n任务：验证独立构建。");
            Assert.Equal(4, shell.FindAll("group-turn-bubble").Count);
            Assert.Equal(2, shell.FindAll("group-handoff-source").Count);
            Assert.Equal("I0-B-002 验证独立构建。", shell.FindAll("group-task-title").Last().TextContent);
            Assert.Equal("复核", shell.Need("group-review").TextContent);
            Assert.Null(shell.Find("group-summary"));
            Complete(coder.Id, "I0-B-002 已完成，独立构建通过。");
            Complete(planner.Id, "已复核两项结果，前置条件和独立构建均已通过。");
            Assert.Equal("协作汇总", shell.Need("group-summary").TextContent);
            Assert.Single(shell.FindAll("group-review"));
            Assert.Equal(5, shell.FindAll("group-turn-bubble").Count);
            shell.Shot("group-next");
        }
        finally
        {
            AppLangResources.SetLanguage(previous);
        }
    }

    [Fact]
    public void Switching_topics_keeps_separate_drafts()
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 820, preset: null, width: 1280);
        OpenGroup(shell);
        var service = AwAppHost.Get<IBotGroupService>();
        var group = Assert.IsType<BotGroupDefinition>(service.CurrentGroup);
        shell.Click(Editor(shell));
        shell.Type("main draft");
        shell.Click(Action(shell, "group-new-thread"));
        shell.WaitUntil(() => service.CurrentThreadId is not null && Editor(shell).Value.Length == 0, "New topic has an empty draft.");
        var thread = service.CurrentThreadId;
        shell.Click(Editor(shell));
        shell.Type("side draft");
        service.SelectGroup(group.Id);
        shell.WaitUntil(() => Editor(shell).Value == "main draft", "The main room draft was restored.");
        service.SelectGroup(group.Id, thread);
        shell.WaitUntil(() => Editor(shell).Value == "side draft", "The topic draft was restored.");
    }

    [Theory]
    [InlineData(1280, true)]
    [InlineData(1040, false)]
    [InlineData(840, false)]
    public void Details_open_the_exact_turn_inside_the_room_without_losing_the_draft(int width, bool initiallyOpen)
    {
        using var shell = new Workbench(WindowCaptionStyle.MacOS, height: 820, preset: null, width: width);
        OpenGroup(shell, chinese: true);
        var service = AwAppHost.Get<IBotGroupService>();
        var group = Assert.IsType<BotGroupDefinition>(service.CurrentGroup);
        var remote = new BotGroupMemberReference { HostId = "cloud", BotId = "assistant" };
        AwAppHost.Get<IBotGroupStore>().UpdateRoom(group.Id, room =>
        {
            room.Messages.Add(new BotGroupMessage
            {
                GroupId = group.Id,
                Text = "@everyone Hello",
                Sequence = room.NextSequence++,
                Turns =
                [
                    new()
                    {
                        BotId = remote.MemberId, Source = remote, ChatId = "previous-chat", OperationId = "previous",
                        BotName = "Octopus", Reply = "Welcome to the team!", Status = BotGroupTurnStatus.Completed,
                        CompletedAt = DateTimeOffset.UtcNow,
                    },
                    new()
                    {
                        BotId = group.Members[0].BotId, ChatId = group.Members[0].ChatId, OperationId = "current",
                        BotName = "Testing", Reply = "Ready to help.", Status = BotGroupTurnStatus.Completed,
                        CompletedAt = DateTimeOffset.UtcNow,
                    },
                ],
            });
        });
        if (shell.Runtime.LayoutState.ShowSecondarySidebar != initiallyOpen) shell.Click(Action(shell, "toggle-right-panel"));
        shell.Click(Editor(shell));
        shell.Type("unsent");
        shell.Click(Action(shell, "group-reconcile-turns"));
        shell.WaitUntil(() => shell.Find(null, "data-action", "group-turn-inspect") is not null, "Expected turn actions.");
        var initialWidth = shell.Need("bot-group-messages").GetBoundingClientRect().Width;
        shell.Shot($"group-timeline-{width}");
        shell.Click(Action(shell, "group-turn-inspect"));
        shell.WaitUntil(() => shell.Find("group-turn-details") is not null, "Expected the inspection panel.");
        Assert.Equal("previous", shell.Need("group-turn-details").GetAttribute("data-operation"));
        Assert.Equal("Welcome to the team!", shell.Need("group-details-reply").TextContent);
        shell.Shot($"group-inspection-{width}");
        if (width < 900)
        {
            Assert.Equal(initialWidth, shell.Need("bot-group-messages").GetBoundingClientRect().Width);
            Assert.Null(shell.Find("octopus-right-splitter"));
        }
        else
        {
            shell.Click(shell.FindAll(null, "data-action", "group-turn-inspect")[1]);
            Assert.Equal("current", shell.Need("group-turn-details").GetAttribute("data-operation"));
            Assert.Equal("Ready to help.", shell.Need("group-details-reply").TextContent);
        }
        if (initiallyOpen) shell.Click(Action(shell, "group-details-close"));
        else shell.Key(PhysicalKey.Escape);
        shell.WaitUntil(() => shell.Find("group-turn-details") is null, "Closing details returns to the room.");
        Assert.True(Editor(shell).IsFocused);
        Assert.Equal("unsent", Editor(shell).Value);
        Assert.Equal(group.Id, service.CurrentGroup?.Id);
    }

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
                    Assert.NotNull(shell.Find("group-settings-collaboration"));
                    Assert.NotNull(shell.Find("group-settings-handoff"));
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
    [InlineData("@@des", 5, 5, "@Design ", 8)]
    [InlineData("＠des", 4, 4, "@Design ", 8)]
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
        bots[1].IsPaused = true;
        var paused = AwBotUiHelpers.Format(AppLangResourceKind.BotGroupPausedMembers, "Test");
        Assert.Equal(paused, AwBotGroupMentions.Preview("@Test please check", bots, mode).Hint);
        Assert.Equal($"{explicitBot.Hint} · {paused}", AwBotGroupMentions.Preview("@everyone hello", bots, mode).Hint);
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
