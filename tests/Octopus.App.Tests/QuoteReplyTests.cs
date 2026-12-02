using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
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

    [Theory]
    [InlineData("", 0, "> q\n\n", 5)]
    [InlineData("看这句", 3, "看这句\n> q\n\n", 9)]
    [InlineData("上一行\n", 4, "上一行\n> q\n\n", 9)]
    [InlineData("前后", 1, "前\n> q\n\n后", 7)]
    public void Insert_puts_the_quote_on_its_own_lines_and_the_caret_under_it(string draft, int caret, string expected, int expectedCaret)
    {
        var result = QuoteText.Insert(draft, caret, "> q");

        Assert.Equal(expected, result.Text);
        Assert.Equal(expectedCaret, result.Caret);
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

            // Quote reply: under what is already typed, caret under the quote.
            vm.InputText = "这里不对";
            vm.ComposerCaretIndex = vm.InputText.Length;
            vm.QuoteSelectionCommand.Execute("第一行\n第二行");
            Assert.Equal("这里不对\n> 第一行\n> 第二行\n\n", vm.InputText);
            Assert.Equal(vm.InputText.Length, vm.ComposerCaretIndex);
            vm.QuoteSelectionCommand.Execute("  ");
            Assert.Equal("这里不对\n> 第一行\n> 第二行\n\n", vm.InputText);

            // Side quest: a forked tab under the source, with the quote (and a mention of the source) waiting as a draft.
            var itemsBefore = project.Items.Count;
            await vm.SideQuestCommand.ExecuteAsync("术语 X 是什么意思");
            Assert.Equal(itemsBefore + 1, project.Items.Count);
            var child = project.Items[^1];
            Assert.Equal(source.Id, child.ParentItemId);
            Assert.EndsWith("-fork", child.Launch?.SessionId);
            Assert.Equal(source.Id, child.Launch?.DraftSourceItemId);
            Assert.Equal("> 术语 X 是什么意思\n\n", child.Launch?.DraftText);

            // The composer of the source is left alone.
            Assert.Equal("这里不对\n> 第一行\n> 第二行\n\n", vm.InputText);

            var childView = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, child));
            var childVm = Assert.IsType<AgentGuiTabViewModel>(childView.DataContext);
            childVm.EnsureStarted();
            var mention = Assert.Single(childVm.MentionTokens);
            Assert.Equal("session", mention.Kind);
            Assert.Equal(source.Id, mention.TargetId);
            Assert.Equal(mention.Text + "\n\n> 术语 X 是什么意思\n\n", childVm.InputText);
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
