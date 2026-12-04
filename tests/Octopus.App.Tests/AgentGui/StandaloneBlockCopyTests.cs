using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Remote.Protocol;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Rendering;
using StreamMark.Avalonia.Selection;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Unit and headless UI tests for Issue #218 (one-click copy on standalone boxes in graphical conversations:
/// code blocks, blockquotes/alerts, tables as TSV + rich HTML, full/partial tool outputs, visual feedback,
/// and focused-box Cmd+C / Ctrl+C fallback without breaking selection priority).
/// </summary>
public sealed class StandaloneBlockCopyTests
{
    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
    }

    private static async Task<MarkdownView> WaitForMarkdownReadyAsync(Window window, AgentTimelineView timeline)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Pump(window);
            var view = timeline.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
            if (view is { Snapshot.Count: > 0, Bounds.Height: > 0 })
            {
                return view;
            }
            Assert.True(DateTime.UtcNow < deadline, "MarkdownView never finished rendering");
            await Task.Delay(20);
        }
    }

    private static AssistantTurnItem CreateAssistantTurn(string id, string markdown)
    {
        var turn = new AssistantTurnItem("opencode", "OpenCode", isReplay: false);
        turn.SyncFromRemote(new AcpEntryMessage
        {
            Id = id,
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = false,
            Blocks = [new AcpBlockMessage { Id = $"{id}-md", Kind = AcpBlockKinds.Markdown, Text = markdown, IsStreaming = false }],
        });
        return turn;
    }

    private static async Task<(string? PlainText, string? Html)> ReadClipboardDualFormatAsync(Window window)
    {
        var clipboard = window.Clipboard!;
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return (null, null);

        string? plain = null;
        string? html = null;
        var htmlFormat = RichClipboardWriter.GetHtmlFormat(RichClipboardWriter.CurrentPlatform);

        foreach (var item in data.Items)
        {
            if (plain is null && item.Formats.Contains(DataFormat.Text))
            {
                plain = await item.TryGetRawAsync(DataFormat.Text) as string;
            }
            if (html is null && item.Formats.Contains(htmlFormat))
            {
                if (await item.TryGetRawAsync(htmlFormat) is byte[] bytes)
                {
                    html = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                }
            }
        }
        return (plain, html);
    }

    [Fact]
    public void Code_block_extraction_returns_raw_code_without_fences_language_or_line_numbers()
    {
        const string markdown = """
            ```csharp src/Program.cs#L10-20
            public static void Main()
            {
                if (true)
                {
                    Console.WriteLine("hello");
                }
            }
            ```
            """;

        var blocks = MarkdownParser.Parse(markdown, MarkdownProfile.Default);
        var codeBlock = Assert.IsType<CodeBlock>(blocks[0]);

        var result = StandaloneBlockCopy.ExtractMarkdownBlock(codeBlock);

        Assert.NotNull(result);
        Assert.Equal(StandaloneBlockKind.Code, result.Kind);
        Assert.Equal("csharp", result.LanguageLabel);
        Assert.Null(result.HtmlFragment);
        Assert.False(result.IsPartial);
        Assert.DoesNotContain("```", result.PlainText);
        Assert.DoesNotContain("src/Program.cs", result.PlainText);
        Assert.Contains("    if (true)\n    {\n        Console.WriteLine(\"hello\");\n    }", result.PlainText);
    }

    [Fact]
    public void Blockquote_and_alert_extraction_strips_all_quote_prefixes_including_nested_quotes()
    {
        const string markdown = """
            > First quoted line with **bold** and `code`.
            >
            > > Nested quote line
            >
            > - Item one
            > - Item two

            > [!NOTE]
            > Important advisory body.
            """;

        var blocks = MarkdownParser.Parse(markdown, MarkdownProfile.Default);
        var quote = Assert.IsType<QuoteBlock>(blocks[0]);
        var alert = Assert.IsType<AlertBlock>(blocks[1]);

        var quoteResult = StandaloneBlockCopy.ExtractQuoteBlock(quote);
        Assert.Equal(StandaloneBlockKind.Quote, quoteResult.Kind);
        Assert.DoesNotContain(">", quoteResult.PlainText);
        Assert.Contains("First quoted line with bold and code.", quoteResult.PlainText);
        Assert.Contains("Nested quote line", quoteResult.PlainText);
        Assert.Contains("- Item one\n- Item two", quoteResult.PlainText);
        Assert.NotNull(quoteResult.HtmlFragment);
        Assert.Contains("<strong>bold</strong>", quoteResult.HtmlFragment);
        Assert.DoesNotContain("&gt;", quoteResult.HtmlFragment);

        var alertResult = StandaloneBlockCopy.ExtractAlertBlock(alert);
        Assert.Equal(StandaloneBlockKind.Quote, alertResult.Kind);
        Assert.DoesNotContain(">", alertResult.PlainText);
        Assert.Contains("Important advisory body.", alertResult.PlainText);
    }

    [Fact]
    public void Table_extraction_produces_spreadsheet_tsv_and_clean_semantic_html_table()
    {
        const string markdown = """
            | Name | Score | Notes |
            | :--- | :---: | ---: |
            | **Alpha** | `98` | Line 1<br>Line 2 |
            | Beta | 100 | [Docs](https://example.com) |
            """;

        var blocks = MarkdownParser.Parse(markdown, MarkdownProfile.Default);
        var table = Assert.IsType<TableBlock>(blocks[0]);

        var result = StandaloneBlockCopy.ExtractTableBlock(table);

        Assert.Equal(StandaloneBlockKind.Table, result.Kind);
        Assert.False(result.IsPartial);
        var lines = result.PlainText.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("Name\tScore\tNotes", lines[0]);
        Assert.Equal("Alpha\t98\tLine 1 Line 2", lines[1]);
        Assert.Equal("Beta\t100\tDocs", lines[2]);

        Assert.NotNull(result.HtmlFragment);
        Assert.Contains("<table style=\"border-collapse: collapse;\">", result.HtmlFragment);
        Assert.Contains("<thead><tr><th style=\"text-align: left;\">Name</th><th style=\"text-align: center;\">Score</th><th style=\"text-align: right;\">Notes</th></tr></thead>", result.HtmlFragment);
        Assert.Contains("<strong>Alpha</strong>", result.HtmlFragment);
        Assert.Contains("<a href=\"https://example.com\">Docs</a>", result.HtmlFragment);
        Assert.DoesNotMatch(new Regex(@"(^|[;\s""])(color|background|background-color)\s*:", RegexOptions.IgnoreCase), result.HtmlFragment);
    }

    [Fact]
    public async Task Tool_output_copy_reads_complete_untruncated_output_from_spill_store_and_detects_partial_fallback()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-copy-spill-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        using var tool = new ToolCallItemViewModel("t-full", spillStore: spill);

        var lines = Enumerable.Range(0, 1200)
            .Select(i => $"ROW-{i:D4}-" + new string('x', 36))
            .ToArray();
        var fullStdout = string.Join("\n", lines);
        Assert.True(fullStdout.Length > ToolCallItemViewModel.MaxOutputChars);

        tool.Apply(new AcpToolCallUpdate
        {
            ToolCallId = "t-full",
            Kind = "execute",
            Status = "completed",
            Command = "dotnet test --verbosity detailed",
            Stdout = fullStdout,
        });

        Assert.True(tool.IsOutputTruncated);
        Assert.False(tool.HasPartialOutputOnly);
        Assert.Contains("chars truncated", tool.Stdout);

        var fullCopy = await tool.ReadFullCopyableOutputAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(fullCopy);
        Assert.Equal(StandaloneBlockKind.ToolOutput, fullCopy.Kind);
        Assert.False(fullCopy.IsPartial);
        Assert.StartsWith("$ dotnet test --verbosity detailed\n", fullCopy.PlainText);
        Assert.Contains("ROW-0000-", fullCopy.PlainText);
        Assert.Contains("ROW-0600-", fullCopy.PlainText);
        Assert.Contains("ROW-1199-", fullCopy.PlainText);
        Assert.DoesNotContain("chars truncated", fullCopy.PlainText);

        // If the temporary spill directory is gone, copying falls back to the retained preview and explicitly flags IsPartial.
        spill.Dispose();
        var partialCopy = await tool.ReadFullCopyableOutputAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(partialCopy);
        Assert.True(partialCopy.IsPartial);
        Assert.Contains("chars truncated", partialCopy.PlainText);
    }

    [Fact]
    public async Task Remote_wire_truncated_tool_output_flags_partial_only()
    {
        using var remoteTool = new ToolCallItemViewModel("t-remote");
        var truncatedWireOutput = "…" + new string('a', AcpLimits.ToolOutputChars - 1);

        remoteTool.SyncFromRemote(new AcpToolMessage
        {
            Id = "t-remote",
            Kind = "execute",
            Status = "completed",
            Command = "cat huge.log",
            Output = truncatedWireOutput,
        });

        Assert.True(remoteTool.HasPartialOutputOnly);
        var result = await remoteTool.ReadFullCopyableOutputAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.True(result.IsPartial);
        Assert.Contains("$ cat huge.log", result.PlainText);
        Assert.Contains(truncatedWireOutput, result.PlainText);
    }

    [AvaloniaFact]
    public async Task Standalone_block_overlay_copies_code_quote_and_table_with_visual_feedback()
    {
        const string markdown = """
            ```python
            def greet(name):
                return f"hi {name}"
            ```

            > Remember to check **edge cases**.
            >
            > > Even nested ones.

            | Key | Value |
            | --- | --- |
            | env | prod |
            | mode | fast |
            """;

        using var assistant = CreateAssistantTurn("a1", markdown);
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 780, Height = 640, Content = timeline };
        window.Show();
        try
        {
            await WaitForMarkdownReadyAsync(window, timeline);

            var overlay = timeline.FindControl<Border>("BlockCopyOverlay")!;
            var overlayButton = timeline.FindControl<BlockCopyButton>("BlockCopyOverlayButton")!;
            var langLabel = timeline.FindControl<TextBlock>("BlockCopyLanguageLabel")!;

            var codeView = timeline.GetVisualDescendants().OfType<CodeBlockView>().Single();
            var quoteView = timeline.GetVisualDescendants().OfType<QuoteBlockView>().First();
            var tableView = timeline.GetVisualDescendants().OfType<TableBlockView>().Single();

            // 1. Code block: shows language name, copies raw code without fences, shows ✓ / Copied feedback.
            timeline.ShowBlockCopyOverlayFor(codeView, forceForCodeBlock: true);
            Pump(window);
            Assert.True(overlay.IsVisible);
            Assert.True(langLabel.IsVisible);
            Assert.Equal("python", langLabel.Text);

            var codeResult = await overlayButton.CopyAsync();
            Assert.NotNull(codeResult);
            Assert.True(overlayButton.IsShowingCopiedFeedback);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiCopied), overlayButton.CurrentLabelText);

            var (codePlain, codeHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("def greet(name):\n    return f\"hi {name}\"", codePlain?.TrimEnd('\n'));
            Assert.Null(codeHtml);

            // 2. Blockquote: copies inner text without '>' prefixes, hides language badge.
            timeline.ShowBlockCopyOverlayFor(quoteView);
            Pump(window);
            Assert.False(langLabel.IsVisible);
            Assert.False(overlayButton.IsShowingCopiedFeedback);

            var quoteResult = await overlayButton.CopyAsync();
            Assert.NotNull(quoteResult);
            Assert.True(overlayButton.IsShowingCopiedFeedback);
            var (quotePlain, quoteHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.NotNull(quotePlain);
            Assert.DoesNotContain(">", quotePlain);
            Assert.Contains("Remember to check edge cases.", quotePlain);
            Assert.Contains("Even nested ones.", quotePlain);
            Assert.NotNull(quoteHtml);
            Assert.Contains("<strong>edge cases</strong>", quoteHtml);

            // 3. Table: writes TSV plain text AND clean semantic <table> HTML.
            timeline.ShowBlockCopyOverlayFor(tableView);
            Pump(window);
            var tableResult = await overlayButton.CopyAsync();
            Assert.NotNull(tableResult);
            Assert.True(overlayButton.IsShowingCopiedFeedback);

            var (tablePlain, tableHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("Key\tValue\nenv\tprod\nmode\tfast", tablePlain);
            Assert.NotNull(tableHtml);
            Assert.Contains("<table style=\"border-collapse: collapse;\">", tableHtml);
            Assert.Contains("<td>prod</td>", tableHtml);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Tool_call_copy_buttons_copy_full_spilled_output_when_collapsed_or_expanded_and_warn_when_partial()
    {
        var spillDir = Path.Combine(Path.GetTempPath(), "octopus-ui-spill-" + Guid.NewGuid().ToString("N"));
        using var spill = new ToolOutputSpillStore(spillDir);
        using var assistant = new AssistantTurnItem("claude", "Claude", isReplay: false, spillStore: spill);

        var fullStdout = string.Join("\n", Enumerable.Range(0, 1200).Select(i => $"LOG-{i:D4}: " + new string('z', 34)));
        assistant.UpsertToolCall(new AcpToolCallUpdate
        {
            ToolCallId = "tc-big",
            Kind = "execute",
            Title = "Run tests",
            Command = "dotnet test",
            Status = "completed",
            Stdout = fullStdout,
        });
        assistant.Complete(showDuration: false);
        assistant.IsWorkExpanded = true;

        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 780, Height = 640, Content = timeline };
        window.Show();
        try
        {
            Pump(window);

            // Collapsed tool row has a hover-revealed BlockCopyButton that copies FULL spilled output.
            var stepCopyBtn = timeline.GetVisualDescendants()
                .OfType<BlockCopyButton>()
                .First(b => b.Classes.Contains("stepQuickCopy"));
            var collapsedResult = await stepCopyBtn.CopyAsync();
            Assert.NotNull(collapsedResult);
            Assert.False(collapsedResult.IsPartial);
            Assert.False(stepCopyBtn.LastCopiedWasPartial);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiCopied), stepCopyBtn.CurrentLabelText);

            var (plain, _) = await ReadClipboardDualFormatAsync(window);
            Assert.NotNull(plain);
            Assert.Contains("LOG-0600:", plain);
            Assert.DoesNotContain("chars truncated", plain);

            // Expand tool detail and verify partial-output feedback when spill file is gone.
            var step = assistant.WorkSteps.Single(s => s.IsTool);
            step.IsExpanded = true;
            Pump(window);

            spill.Dispose();
            var detailCopyBtn = timeline.GetVisualDescendants()
                .OfType<BlockCopyButton>()
                .First(b => !b.Classes.Contains("stepQuickCopy") && ReferenceEquals(b.ToolCall, step.Tool));
            var partialResult = await detailCopyBtn.CopyAsync();
            Assert.NotNull(partialResult);
            Assert.True(partialResult.IsPartial);
            Assert.True(detailCopyBtn.IsShowingCopiedFeedback);
            Assert.True(detailCopyBtn.LastCopiedWasPartial);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiCopiedPartialOutput), detailCopyBtn.CurrentLabelText);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Copy_shortcut_copies_focused_standalone_box_when_no_selection_and_prefers_partial_selection()
    {
        const string markdown = """
            ```bash
            echo "first line"
            echo "second line"
            ```

            | ColA | ColB |
            | --- | --- |
            | 10 | 20 |
            """;

        using var assistant = CreateAssistantTurn("a1", markdown);
        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 780, Height = 640, Content = timeline };
        window.Show();
        try
        {
            var mdView = await WaitForMarkdownReadyAsync(window, timeline);
            var codeView = timeline.GetVisualDescendants().OfType<CodeBlockView>().Single();
            var tableView = timeline.GetVisualDescendants().OfType<TableBlockView>().Single();
            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

            // Click inside CodeBlockView (no drag selection), then press Cmd+C / Ctrl+C -> copies raw code without fences.
            var codePt = codeView.TranslatePoint(new Point(16, codeView.Bounds.Height - 10), window)!.Value;
            window.MouseDown(codePt, MouseButton.Left);
            window.MouseUp(codePt, MouseButton.Left);
            mdView.Selection.Clear();
            mdView.Focus();
            Pump(window);

            window.KeyPressQwerty(PhysicalKey.C, modifier.ToRawInputModifiers());
            Pump(window);

            var (codePlain, codeHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("echo \"first line\"\necho \"second line\"", codePlain?.TrimEnd('\n'));
            Assert.Null(codeHtml);

            // Now select ONLY "first line" inside the code block -> Cmd+C / Ctrl+C MUST copy ONLY the partial selection!
            var codeBlock = Assert.IsType<CodeBlock>(codeView.Block);
            var start = codeBlock.Code.IndexOf("first line", StringComparison.Ordinal);
            mdView.Selection.Set(
                new TextPoint(0, codeBlock.Key, 0, start),
                new TextPoint(0, codeBlock.Key, 0, start + "first line".Length));
            Pump(window);

            window.KeyPressQwerty(PhysicalKey.C, modifier.ToRawInputModifiers());
            Pump(window);

            var (partialPlain, _) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("first line", partialPlain);

            // Click inside TableBlockView (no selection) -> Cmd+C / Ctrl+C copies TSV + HTML table.
            var tablePt = tableView.TranslatePoint(new Point(16, tableView.Bounds.Height - 10), window)!.Value;
            window.MouseDown(tablePt, MouseButton.Left);
            window.MouseUp(tablePt, MouseButton.Left);
            mdView.Selection.Clear();
            mdView.Focus();
            Pump(window);

            window.KeyPressQwerty(PhysicalKey.C, modifier.ToRawInputModifiers());
            Pump(window);

            var (tablePlain, tableHtml) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("ColA\tColB\n10\t20", tablePlain);
            Assert.NotNull(tableHtml);
            Assert.Contains("<table", tableHtml);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Copy_shortcut_inside_focused_tool_output_box_copies_full_tool_output_when_no_selection()
    {
        using var assistant = new AssistantTurnItem("claude", "Claude", isReplay: false);
        assistant.UpsertToolCall(new AcpToolCallUpdate
        {
            ToolCallId = "tc-cmd",
            Kind = "execute",
            Command = "git status --short",
            Status = "completed",
            Stdout = "M src/App.cs\n?? notes.txt",
        });
        assistant.Complete(showDuration: false);
        assistant.IsWorkExpanded = true;
        assistant.WorkSteps.Single(s => s.IsTool).IsExpanded = true;

        var timeline = new AgentTimelineView
        {
            ItemsSource = new ObservableCollection<object> { assistant },
        };
        var window = new Window { Width = 780, Height = 640, Content = timeline };
        window.Show();
        try
        {
            Pump(window);
            var stdoutBlock = timeline.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .First(t => t.Text == "M src/App.cs\n?? notes.txt");
            stdoutBlock.ClearSelection();
            stdoutBlock.Focus();
            Pump(window);

            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.C, modifier.ToRawInputModifiers());
            Pump(window);

            var (plain, _) = await ReadClipboardDualFormatAsync(window);
            Assert.Equal("$ git status --short\nM src/App.cs\n?? notes.txt", plain);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Remote_agent_gui_tab_shares_timeline_with_standalone_block_copy_overlay()
    {
        var remoteView = new RemoteAgentGuiTabView();
        var timeline = remoteView.FindControl<AgentTimelineView>("TimelineView");
        Assert.NotNull(timeline);
        Assert.NotNull(timeline.FindControl<Border>("BlockCopyOverlay"));
        Assert.NotNull(timeline.FindControl<BlockCopyButton>("BlockCopyOverlayButton"));
    }
}
