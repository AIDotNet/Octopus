using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using StreamMark.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentChatTypographyTests
{
    [Fact]
    public void Agent_chat_typography_updates_open_messages_markdown_and_composer_live()
    {
        using var session = AwTestApp.Fresh();
        session.ThemeService.SetFontFamily("Inter");
        session.ThemeService.SetFontSize(16);

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "chat-user",
            Kind = AwTimelineItemKind.User,
            Text = "Hello chat",
        });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "chat-assistant",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Claude",
            MarkdownText = "**Hello**\n\n```ts\nconst answer = 42;\n```\n",
        });
        state.Composer.InputText = string.Join('\n', Enumerable.Range(0, 80).Select(i => $"line {i}"));

        var view = new AwAgentGuiTabView { State = state };
        using var mounted = session.MountNode(view, new Size(920, 1200));
        session.PumpFrames(5);

        var root = mounted.Root.RootElement;
        var baselineUser = FindFirstByClass(
            Assert.IsType<Element>(FindBySlot(root, "timeline-user-body")),
            "aw-user-body-text");
        Assert.NotNull(baselineUser);
        var baselineUserSize = baselineUser!.ComputedStyle!.FontSize;
        var baselineTextarea = Assert.IsType<InputElement>(
            FindFirstInputElement(Assert.IsType<Element>(FindBySlot(root, "composer-input-host"))));
        var baselineTextareaSize = baselineTextarea.ComputedStyle!.FontSize;
        var baselineMarkdownHeight = Assert.IsType<Element>(FindBySlot(root, "timeline-markdown-body")).GetBoundingRect().Height;
        Assert.True(baselineMarkdownHeight > 0);
        var baselineCap = AwComposerState.ComposerHeightForRows(AwComposerState.MaxComposerRows);
        Assert.Equal(284, baselineCap);
        Assert.Equal(20d, AwComposerState.ComposerResizePixelsForChatFontSize(null));

        session.ThemeService.SetAgentChatFontFamily("Noto Sans SC");
        session.ThemeService.SetAgentChatFontSize(20);
        session.PumpFrames(5);

        root = mounted.Root.RootElement;
        var userText = FindFirstByClass(
            Assert.IsType<Element>(FindBySlot(root, "timeline-user-body")),
            "aw-user-body-text");
        Assert.NotNull(userText);
        Assert.InRange(userText!.ComputedStyle!.FontSize, 19.9f, 20.1f);
        Assert.Contains("Noto Sans SC", userText.ComputedStyle.FontFamily.ToString(), StringComparison.Ordinal);

        var markdownHost = Assert.IsType<Element>(FindBySlot(root, "timeline-markdown-body"));
        var markdownView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(markdownHost));
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.Equal(20d, markdown.FontSize);
        Assert.NotNull(markdown.FontFamily);
        Assert.Equal("Noto Sans SC", markdown.FontFamily![0]);
        Assert.NotNull(markdownView.Style);
        Assert.Equal(20d, markdownView.Style!.FontSize);
        Assert.Equal("Noto Sans SC", markdownView.Style.FontFamilies[0]);
        Assert.Contains("JetBrains Mono", markdownView.Style.MonospaceFontFamilies);
        Assert.DoesNotContain("Noto Sans SC", markdownView.Style.MonospaceFontFamilies);
        Assert.True(
            markdownHost.GetBoundingRect().Height > baselineMarkdownHeight,
            $"Expected Markdown layout height to grow from {baselineMarkdownHeight:F1}px, got {markdownHost.GetBoundingRect().Height:F1}px");
        Assert.True(AwComposerState.ComposerResizePixelsForChatFontSize(20) > AwComposerState.ComposerResizePixelsPerRow);

        var inputHost = Assert.IsType<Element>(FindBySlot(root, "composer-input-host"));
        var textarea = Assert.IsType<InputElement>(FindFirstInputElement(inputHost));
        Assert.InRange(textarea.ComputedStyle!.FontSize, 19.9f, 20.1f);
        Assert.Contains("Noto Sans SC", textarea.ComputedStyle.FontFamily.ToString(), StringComparison.Ordinal);
        var scroll = Assert.IsType<Element>(FindBySlot(root, "composer-input-scroll"));
        var newCap = AwComposerState.ComposerHeightForRows(AwComposerState.MaxComposerRows, 20);
        Assert.True(newCap > baselineCap);
        Assert.InRange(scroll.GetBoundingRect().Height, 1f, newCap + 1f);
        Assert.True(
            scroll.GetBoundingRect().Height > baselineCap,
            $"Expected composer scroll viewport to grow beyond {baselineCap}px, got {scroll.GetBoundingRect().Height}");

        session.ThemeService.SetAgentChatFontFamily(null);
        session.ThemeService.SetAgentChatFontSize(null);
        session.PumpFrames(5);

        root = mounted.Root.RootElement;
        var resetUser = FindFirstByClass(
            Assert.IsType<Element>(FindBySlot(root, "timeline-user-body")),
            "aw-user-body-text");
        Assert.NotNull(resetUser);
        Assert.InRange(resetUser!.ComputedStyle!.FontSize, baselineUserSize - 0.1f, baselineUserSize + 0.1f);
        var resetHost = Assert.IsType<Element>(FindBySlot(root, "timeline-markdown-body"));
        var resetView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(resetHost));
        Assert.NotNull(resetView.Style);
        Assert.Equal(AwUiTypography.DefaultAgentChatFontSize, resetView.Style!.FontSize);
        var resetHostComposer = Assert.IsType<Element>(FindBySlot(root, "composer-input-host"));
        var resetTextarea = Assert.IsType<InputElement>(FindFirstInputElement(resetHostComposer));
        Assert.InRange(resetTextarea.ComputedStyle!.FontSize, baselineTextareaSize - 0.1f, baselineTextareaSize + 0.1f);
        Assert.Equal("16px", session.ThemeService.BuildCurrentCssVariables()["--arc-type-base"]);
    }

    [Fact]
    public void BuildAgentChatMarkdownFontFamilies_strips_single_quotes_rejects_invalid_and_caches_spec_families()
    {
        var singleQuoted = AwUiTypography.BuildAgentChatMarkdownFontFamilies("\"Noto Sans SC\"");
        Assert.NotNull(singleQuoted);
        Assert.Equal("Noto Sans SC", singleQuoted![0]);
        Assert.Contains("Noto Sans CJK SC", singleQuoted);

        var singleApostrophe = AwUiTypography.BuildAgentChatMarkdownFontFamilies("'PingFang SC'");
        Assert.NotNull(singleApostrophe);
        Assert.Equal("PingFang SC", singleApostrophe![0]);

        var stack = AwUiTypography.BuildAgentChatMarkdownFontFamilies("\"IBM Plex Sans\", 'Segoe UI', sans-serif");
        Assert.NotNull(stack);
        Assert.Equal("IBM Plex Sans", stack![0]);
        Assert.Equal("Segoe UI", stack[1]);

        Assert.Null(AwUiTypography.BuildAgentChatMarkdownFontFamilies("\"\""));
        Assert.Null(AwUiTypography.BuildAgentChatMarkdownFontFamilies("''"));
        Assert.Null(AwUiTypography.BuildAgentChatMarkdownFontFamilies("\"Unclosed"));
        Assert.Null(AwUiTypography.BuildAgentChatMarkdownFontFamilies("Inter; color: red"));

        var specA = new AwAgentChatTypographySpec("Noto Sans SC", 18);
        var specB = new AwAgentChatTypographySpec("Noto Sans SC", 18);
        Assert.Equal(specA, specB);
        Assert.Same(specA.MarkdownFontFamilies, specA.MarkdownFontFamilies);
    }

    [Fact]
    public void Plan_approval_markdown_inherits_agent_chat_typography()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "plan-msg",
            Kind = AwTimelineItemKind.Approval,
            Approval = new AwApprovalCardState
            {
                Id = "plan-1",
                Kind = AwApprovalKind.Plan,
                Title = "Implementation Plan",
                PlanMarkdown = "## Step 1\n\nUpdate chat typography.",
            },
        });

        using var mounted = session.MountNode(new AwAgentGuiTabView { State = state }, new Size(920, 900));
        session.PumpFrames(5);

        session.ThemeService.SetAgentChatFontFamily("Noto Sans SC");
        session.ThemeService.SetAgentChatFontSize(19);
        session.PumpFrames(5);

        var planHost = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "approval-plan-markdown"));
        var markdownView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(planHost));
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.Equal(19d, markdown.FontSize);
        Assert.NotNull(markdown.FontFamily);
        Assert.Equal("Noto Sans SC", markdown.FontFamily![0]);
    }

    private static T? FindDescendantOwner<T>(Element root) where T : Component
    {
        for (var component = root.Owner; component is not null; component = component.ParentComponent)
        {
            if (component is T match)
            {
                return match;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindDescendantOwner<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindFirstByClass(Element root, string className)
    {
        if (HasClass(root, className))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstByClass(child, className) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindFirstInputElement(Element root)
    {
        if (root is InputElement)
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstInputElement(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static bool HasClass(Element element, string className)
    {
        var raw = element.GetAttribute("class");
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        foreach (var part in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part, className, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
