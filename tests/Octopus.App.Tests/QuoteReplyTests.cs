using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Common.Mentions;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Quote reply and "new session with the selection" (#173): the quote text rules and what the two commands do.</summary>
public sealed class QuoteReplyTests
{
    [Fact]
    public void Format_quotes_every_line_and_keeps_code_fences_and_empty_lines_in_one_block()
    {
        var quote = QuoteText.Format("先说结论:\r\n\r\n```cs\r\nvar x = 1;\r\n```\r\n");

        Assert.Equal("> 先说结论:\n>\n> ```cs\n> var x = 1;\n> ```", quote);
        Assert.Equal("", QuoteText.Format("  \n "));
        Assert.Equal("", QuoteText.Format(null));
    }

    [Fact]
    public void Format_cuts_a_very_long_selection_and_says_so()
    {
        var quote = QuoteText.Format(new string('a', 50), maxChars: 10);

        Assert.Equal("> aaaaaaaaaa\n> " + QuoteText.Ellipsis, quote);
    }

    [Fact]
    public void Compose_puts_each_quote_block_ahead_of_the_prompt()
    {
        Assert.Equal("跟进", QuoteText.Compose([], "跟进"));
        Assert.Equal("> a\n\n跟进", QuoteText.Compose(["a"], "跟进"));
        Assert.Equal("> a\n> b\n\n> c", QuoteText.Compose(["a\nb", "c"], ""));
        Assert.Equal("跟进", QuoteText.Compose([" \n "], "跟进"));
    }

    [Fact]
    public void Preview_collapses_whitespace_and_cuts_a_long_quote()
    {
        Assert.Equal("第一行 第二行", QuoteText.Preview("  第一行\n\n  第二行 "));
        Assert.Equal("abc" + QuoteText.Ellipsis, QuoteText.Preview("abcdef", 3));
    }

    [Fact]
    public void Normalize_trims_outer_blank_lines_and_trailing_spaces_while_keeping_inner_structure()
    {
        Assert.Equal("第一行\n\n  第二行", QuoteText.Normalize("\r\n  \r\n第一行   \r\n\r\n  第二行  \n \n"));
        Assert.Equal("", QuoteText.Normalize("  \r\n\t "));
    }

    [Fact]
    public void Split_round_trips_composed_quotes_and_preserves_non_leading_quotes()
    {
        var composed = QuoteText.Compose(["先说结论:\n\n```cs\nvar x = 1;\n```", "第二段"], "这里逻辑有问题\n> 保留正文中的符号");
        var parsed = QuoteText.Split(composed);

        Assert.True(parsed.HasQuotes);
        Assert.True(parsed.HasBody);
        Assert.Equal(["先说结论:\n\n```cs\nvar x = 1;\n```", "第二段"], parsed.Quotes);
        Assert.Equal("这里逻辑有问题\n> 保留正文中的符号", parsed.Body);

        var quoteOnly = QuoteText.Split(QuoteText.Compose(["仅引用"], ""));
        Assert.True(quoteOnly.HasQuotes);
        Assert.False(quoteOnly.HasBody);
        Assert.Equal(["仅引用"], quoteOnly.Quotes);
        Assert.Equal("", quoteOnly.Body);

        var plain = QuoteText.Split("普通消息\n> 不是开头引用");
        Assert.False(plain.HasQuotes);
        Assert.Equal("普通消息\n> 不是开头引用", plain.Body);
    }

    [Fact]
    public void Excerpt_and_single_line_summary_keep_clean_readable_text()
    {
        Assert.Equal("第一行\n第二行…", QuoteText.Excerpt("第一行\n\n第二行\n第三行", maxLines: 2));
        Assert.Equal("这里需要改", QuoteText.SingleLineSummary(QuoteText.Compose(["第一行\n第二行"], "这里需要改")));
        Assert.Equal("第一行 第二行", QuoteText.SingleLineSummary(QuoteText.Compose(["第一行\n第二行"], "")));
    }

    [Fact]
    public void UserTurnItem_and_ComposerQuoteViewModel_parse_and_expand_quotes_cleanly()
    {
        var longQuote = "line 1\nline 2\nline 3\nline 4";
        var sentPrompt = QuoteText.Compose([longQuote, "second quote"], "这里不对");
        var turn = new UserTurnItem(sentPrompt, onReuse: _ => { });

        Assert.True(turn.HasQuotes);
        Assert.Equal(2, turn.Quotes.Count);
        Assert.Equal(longQuote, turn.Quotes[0].Text);
        Assert.True(turn.Quotes[0].CanExpand);
        Assert.False(turn.Quotes[0].IsExpanded);
        Assert.Equal(turn.Quotes[0].CollapsedText, turn.Quotes[0].DisplayText);
        turn.Quotes[0].ToggleExpandedCommand.Execute(null);
        Assert.True(turn.Quotes[0].IsExpanded);
        Assert.Equal(longQuote, turn.Quotes[0].DisplayText);

        Assert.True(turn.HasBodyText);
        Assert.Equal("这里不对", turn.BodyDisplayText);
        Assert.Equal("这里不对", turn.VisibleText);
        Assert.Equal(sentPrompt, turn.PromptText);
        Assert.Equal(sentPrompt, turn.DisplayText);

        var quoteOnlyTurn = new UserTurnItem(QuoteText.Compose(["仅引用"], ""), onReuse: _ => { });
        Assert.True(quoteOnlyTurn.HasQuotes);
        Assert.False(quoteOnlyTurn.HasBodyText);
        Assert.True(quoteOnlyTurn.CanReuse);

        var shortCard = new ComposerQuoteViewModel("短引用", _ => { });
        Assert.False(shortCard.CanExpand);
        Assert.False(shortCard.HasMeta);

        var multiLineCard = new ComposerQuoteViewModel(longQuote, _ => { });
        Assert.True(multiLineCard.CanExpand);
        Assert.True(multiLineCard.HasMeta);
        Assert.Equal(4, multiLineCard.LineCount);
        multiLineCard.ToggleExpandedCommand.Execute(null);
        Assert.True(multiLineCard.IsExpanded);

        var truncatedCard = new ComposerQuoteViewModel(new string('x', QuoteText.MaxChars + 20), _ => { });
        Assert.True(truncatedCard.IsTruncated);
        Assert.True(truncatedCard.CanExpand);
        Assert.EndsWith(QuoteText.Ellipsis, truncatedCard.FullText);
    }

    [AvaloniaFact, FreshApp]
    public async Task Quote_reply_fills_the_composer_and_a_side_quest_forks_into_a_child_tab_with_the_quote_as_its_draft()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-quote-").FullName;
        Window? window = null;
        try
        {
            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session =>
            {
                session.Initialized = new AcpInitializeResult
                {
                    ProtocolVersion = 1,
                    AgentCapabilities = new() { SessionCapabilities = new() { SupportsFork = true } },
                };
            };
            AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            var project = AppHost.Get<IProjectService>().AddProject(dir, "quote-test");
            var opener = AppHost.Get<IItemOpener>();
            var registry = AppHost.Get<ITabContentRegistry>();

            var source = opener.OpenAgent("opencode")!;
            var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, source));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            window = new Window { Width = 900, Height = 700, Content = view };
            window.Show();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.CanForkSession);

            // Quote reply: a card above the composer; the draft text stays as typed.
            var defaultPlaceholder = vm.EffectiveComposerPlaceholder;
            vm.InputText = "这里不对";
            vm.QuoteSelectionCommand.Execute("第一行\n第二行");
            Assert.Equal("这里不对", vm.InputText);
            var card = Assert.Single(vm.Quotes);
            Assert.Equal("第一行 第二行", card.Preview);
            Assert.Equal("第一行\n第二行", card.CollapsedText);
            Assert.True(vm.HasQuotes);
            Assert.False(vm.HasMultipleQuotes);
            Assert.NotEqual(defaultPlaceholder, vm.EffectiveComposerPlaceholder);

            vm.QuoteSelectionCommand.Execute("  ");
            vm.QuoteSelectionCommand.Execute("第一行\n第二行"); // the same text is not staged twice
            Assert.Single(vm.Quotes);

            vm.QuoteSelectionCommand.Execute("第二条引用");
            Assert.Equal(2, vm.Quotes.Count);
            Assert.True(vm.HasMultipleQuotes);
            vm.ClearQuotesCommand.Execute(null);
            Assert.Empty(vm.Quotes);
            Assert.False(vm.HasQuotes);
            Assert.Equal(defaultPlaceholder, vm.EffectiveComposerPlaceholder);

            // Sending with a quote renders structured quote blocks inside the sent UserTurnItem,
            // and edit-and-resend restores staged quote cards + clean reply body.
            vm.QuoteSelectionCommand.Execute("被引用的句子");
            vm.InputText = "请修改这里";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.Timeline.OfType<UserTurnItem>().Any());
            Dispatcher.UIThread.RunJobs();
            var sentTurn = vm.Timeline.OfType<UserTurnItem>().Last();
            Assert.True(sentTurn.HasQuotes);
            Assert.Equal("被引用的句子", Assert.Single(sentTurn.Quotes).Text);
            Assert.Equal("请修改这里", sentTurn.BodyDisplayText);
            Assert.Equal("> 被引用的句子\n\n请修改这里", sentTurn.PromptText);

            var renderedTexts = view.GetVisualDescendants()
                .OfType<TimelineSelectableTextBlock>()
                .Where(static tb => tb.IsEffectivelyVisible)
                .Select(static tb => tb.Text ?? "")
                .ToList();
            Assert.Contains("被引用的句子", renderedTexts);
            Assert.Contains("请修改这里", renderedTexts);
            Assert.DoesNotContain(renderedTexts, static t => t.StartsWith("> ", StringComparison.Ordinal));

            // QueuedPrompt preserves clean preview + quote count badge metadata.
            var queued = new QueuedPrompt(QuoteText.Compose(["第一段", "第二段"], "排队跟进"), []);
            Assert.True(queued.HasQuotes);
            Assert.Equal(2, queued.QuoteCount);
            Assert.Equal("排队跟进", queued.PreviewText);

            vm.QuoteSelectionCommand.Execute("草稿引用");
            vm.InputText = "草稿正文";
            vm.BeginEditUserTurn(sentTurn);
            Assert.Equal("请修改这里", vm.InputText);
            Assert.Equal("被引用的句子", Assert.Single(vm.Quotes).Text);
            vm.CancelEditTurnCommand.Execute(null);
            Assert.Equal("草稿正文", vm.InputText);
            Assert.Equal("草稿引用", Assert.Single(vm.Quotes).Text);
            vm.ClearQuotesCommand.Execute(null);
            vm.InputText = "这里不对";

            // Side quest: a forked tab under the source, with the quote staged as a card and a mention of the source in the draft.
            var itemsBefore = project.Items.Count;
            await vm.SideQuestCommand.ExecuteAsync("术语 X 是什么意思");
            Assert.Equal(itemsBefore + 1, project.Items.Count);
            var child = project.Items[^1];
            Assert.Equal(source.Id, child.ParentItemId);
            Assert.EndsWith("-fork", child.Launch?.SessionId);
            Assert.Equal(source.Id, child.Launch?.DraftSourceItemId);
            Assert.Equal("> 术语 X 是什么意思\n\n", child.Launch?.DraftText);

            // The composer of the source is left alone.
            Assert.Equal("这里不对", vm.InputText);
            Assert.Empty(vm.Quotes);

            var childView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, child));
            var childVm = Assert.IsType<AgentGuiTabViewModel>(childView.DataContext);
            childVm.EnsureStarted();
            var mention = Assert.Single(childVm.MentionTokens);
            Assert.Equal("session", mention.Kind);
            Assert.Equal(source.Id, mention.TargetId);
            Assert.Equal("术语 X 是什么意思", Assert.Single(childVm.Quotes).Text);
            Assert.Equal(mention.Text + " ", childVm.InputText);
            Assert.Equal(childVm.InputText.Length, childVm.ComposerCaretIndex);
            Assert.Null(child.Launch?.DraftText); // seeded once

            await childView.CloseAsync();
            childVm.Dispose();
            await view.CloseAsync();
            vm.Dispose();
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for headless UI condition.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }
}
