using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Explorer;
using Octopus.Core.Common;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ToolImagePreviewTests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [Fact]
    public void Resolver_resolves_read_tool_image_from_primary_path_or_title_and_skips_non_images()
    {
        var existingPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath("/tmp/shots/T1.png"),
            Path.GetFullPath("/tmp/my shots/screen 1.png"),
            Path.GetFullPath("/repo/shots/relative.webp"),
        };
        var probedPaths = new List<string>();
        bool Exists(string p)
        {
            probedPaths.Add(p);
            return existingPaths.Contains(p);
        }

        // 1. PrimaryPath matches image.
        var readWithPrimary = new AwToolCallStep
        {
            Id = "tc-1",
            Kind = "read",
            Title = "Read /tmp/shots/T1.png",
            PrimaryPath = "/tmp/shots/T1.png",
            Status = "done",
        };
        var chip1 = AwToolImageResolver.TryResolvePreviewChip(readWithPrimary, "/repo", localPathActionsEnabled: true, Exists);
        Assert.NotNull(chip1);
        Assert.Equal("T1.png", chip1!.Label);
        Assert.Equal(Path.GetFullPath("/tmp/shots/T1.png"), chip1.FullPath);

        // 2. Title-only with spaces in path.
        var readTitleOnly = new AwToolCallStep
        {
            Id = "tc-2",
            Kind = "read",
            Title = "Read /tmp/my shots/screen 1.png",
            Status = "done",
        };
        var chip2 = AwToolImageResolver.TryResolvePreviewChip(readTitleOnly, "/repo", localPathActionsEnabled: true, Exists);
        Assert.NotNull(chip2);
        Assert.Equal("screen 1.png", chip2!.Label);
        Assert.Equal(Path.GetFullPath("/tmp/my shots/screen 1.png"), chip2.FullPath);

        // 3. Relative path resolved against WorkingDirectory.
        var readRelative = new AwToolCallStep
        {
            Id = "tc-3",
            Kind = "read",
            Title = "Read shots/relative.webp",
            PrimaryPath = "shots/relative.webp",
            Status = "done",
        };
        var chip3 = AwToolImageResolver.TryResolvePreviewChip(readRelative, "/repo", localPathActionsEnabled: true, Exists);
        Assert.NotNull(chip3);
        Assert.Equal("relative.webp", chip3!.Label);
        Assert.Equal(Path.GetFullPath("/repo/shots/relative.webp"), chip3.FullPath);

        // 4. Non-image code file skips filesystem probe completely.
        probedPaths.Clear();
        var readCode = new AwToolCallStep
        {
            Id = "tc-4",
            Kind = "read",
            Title = "Read src/Program.cs",
            PrimaryPath = "src/Program.cs",
            Status = "done",
        };
        Assert.Null(AwToolImageResolver.TryResolvePreviewChip(readCode, "/repo", localPathActionsEnabled: true, Exists));
        Assert.Empty(probedPaths);

        // 5. Missing image file returns null.
        var readMissing = new AwToolCallStep
        {
            Id = "tc-5",
            Kind = "read",
            Title = "Read /tmp/shots/deleted.png",
            PrimaryPath = "/tmp/shots/deleted.png",
            Status = "done",
        };
        Assert.Null(AwToolImageResolver.TryResolvePreviewChip(readMissing, "/repo", localPathActionsEnabled: true, Exists));

        // 6. Search and execute tools mentioning .png are never misclassified as image reads.
        var grepPng = new AwToolCallStep
        {
            Id = "tc-6",
            Kind = "search",
            Title = "Grep T1.png",
            PrimaryPath = "/tmp/shots/T1.png",
            Status = "done",
        };
        Assert.Null(AwToolImageResolver.TryResolvePreviewChip(grepPng, "/repo", localPathActionsEnabled: true, Exists));

        var bashPng = new AwToolCallStep
        {
            Id = "tc-7",
            Kind = "execute",
            Title = "rm /tmp/shots/T1.png",
            CommandPreview = "rm /tmp/shots/T1.png",
            Status = "done",
        };
        Assert.Null(AwToolImageResolver.TryResolvePreviewChip(bashPng, "/repo", localPathActionsEnabled: true, Exists));

        // 7. Remote session (localPathActionsEnabled: false) never probes local paths, except inline materialized images.
        probedPaths.Clear();
        Assert.Null(AwToolImageResolver.TryResolvePreviewChip(readWithPrimary, "/repo", localPathActionsEnabled: false, Exists));
        Assert.Empty(probedPaths);

        var inlineTool = new AwToolCallStep
        {
            Id = "tc-8",
            Kind = "image",
            Title = "Generated image",
            ImagePath = "/tmp/shots/T1.png",
            HasInlineImage = true,
            Status = "done",
        };
        var inlineChip = AwToolImageResolver.TryResolvePreviewChip(inlineTool, "/repo", localPathActionsEnabled: false, Exists);
        Assert.NotNull(inlineChip);
        Assert.Equal("T1.png", inlineChip!.Label);
    }

    [Fact]
    public void Clicking_read_image_tool_step_without_details_opens_image_lightbox()
    {
        using var session = AwTestApp.Fresh();
        var pngPath = Path.Combine(session.Paths.Root, "T1.png");
        File.WriteAllBytes(pngPath, MinimalPngBytes);

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        var readStep = new AwToolCallStep
        {
            Id = "tc-read-img",
            Kind = "read",
            Title = $"Read {pngPath}",
            PrimaryPath = pngPath,
            Status = "done",
            DurationText = "0.4s",
        };
        Assert.False(readStep.HasDetails);

        var assistant = new AwTimelineMessageItem
        {
            Id = "a-read-img",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Claude Code",
        };
        assistant.ToolCalls.Add(readStep);
        assistant.IsWorkGroupExpanded = true;
        tabState.Messages.Add(assistant);

        FilePathReference? openedFile = null;
        var tabView = new AwAgentGuiTabView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnOpenFilePath = file => openedFile = file,
        };

        using var mounted = session.MountNode(tabView, new Size(920, 640));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var stepHeader = FindByAttr(root, "data-slot", "timeline-tool-step-header");
        Assert.NotNull(stepHeader);
        Assert.Equal("true", stepHeader!.GetAttribute("data-image-preview"));
        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));

        // Clicking the Read image step row directly opens the lightbox modal.
        ClickElement(mounted, stepHeader);
        session.PumpFrames(2);

        var lightbox = FindByAttr(root, "data-slot", "image-lightbox");
        Assert.NotNull(lightbox);
        Assert.NotNull(FindFirstElementOfType<ImageElement>(lightbox!));
        var meta = FindByAttr(lightbox, "data-slot", "image-lightbox-meta");
        Assert.NotNull(meta);
        Assert.Contains("1 × 1 · PNG", CollectText(meta!), StringComparison.Ordinal);

        // Clicking close dismisses the lightbox.
        var closeBtn = FindByAttr(lightbox, "data-slot", "image-lightbox-close");
        Assert.NotNull(closeBtn);
        ClickElement(mounted, closeBtn!);
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));

        // Re-open via step row and test "Open file" action in lightbox header.
        stepHeader = FindByAttr(root, "data-slot", "timeline-tool-step-header");
        Assert.NotNull(stepHeader);
        ClickElement(mounted, stepHeader!);
        session.PumpFrames(2);

        var openFileBtn = FindByAttr(root, "data-slot", "image-lightbox-open-file");
        Assert.NotNull(openFileBtn);
        ClickElement(mounted, openFileBtn!);
        session.PumpFrames(2);

        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));
        Assert.NotNull(openedFile);
        Assert.Equal(pngPath, openedFile!.Path);
    }

    [Fact]
    public void Expandable_image_read_tool_supports_inline_preview_button_and_expanded_details_preview()
    {
        using var session = AwTestApp.Fresh();
        var pngPath = Path.Combine(session.Paths.Root, "shot.png");
        File.WriteAllBytes(pngPath, MinimalPngBytes);

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        var readStep = new AwToolCallStep
        {
            Id = "tc-read-details",
            Kind = "read",
            Title = $"Read {pngPath}",
            PrimaryPath = pngPath,
            TerminalOutput = "Image loaded (1x1 PNG)",
            Status = "done",
        };
        Assert.True(readStep.HasDetails);

        var assistant = new AwTimelineMessageItem
        {
            Id = "a-read-details",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Claude Code",
        };
        assistant.ToolCalls.Add(readStep);
        assistant.IsWorkGroupExpanded = true;
        tabState.Messages.Add(assistant);

        var tabView = new AwAgentGuiTabView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(tabView, new Size(920, 640));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        // 1. Clicking the right-side preview button opens the lightbox directly without expanding the step.
        var previewBtn = FindByAttr(root, "data-slot", "timeline-tool-preview-image");
        Assert.NotNull(previewBtn);
        ClickElement(mounted, previewBtn!);
        session.PumpFrames(2);

        Assert.NotNull(FindByAttr(root, "data-slot", "image-lightbox"));
        Assert.Equal("false", FindByAttr(root, "data-slot", "timeline-tool-card")?.GetAttribute("data-expanded"));

        var closeBtn = FindByAttr(root, "data-slot", "image-lightbox-close");
        Assert.NotNull(closeBtn);
        ClickElement(mounted, closeBtn!);
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));

        // 2. Clicking the step header expands details, showing both the action link and thumbnail card.
        var stepHeader = FindByAttr(root, "data-slot", "timeline-tool-step-header");
        Assert.NotNull(stepHeader);
        ClickElement(mounted, stepHeader!);
        session.PumpFrames(2);

        Assert.Equal("true", FindByAttr(root, "data-slot", "timeline-tool-card")?.GetAttribute("data-expanded"));
        var actionLink = FindByAttr(root, "data-slot", "timeline-tool-action-preview-image");
        Assert.NotNull(actionLink);
        Assert.NotNull(FindByAttr(root, "data-slot", "timeline-tool-image-preview"));

        ClickElement(mounted, actionLink!);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "image-lightbox"));
    }

    [Fact]
    public void Remote_session_does_not_enable_local_image_preview_on_tool_step()
    {
        using var session = AwTestApp.Fresh();
        var pngPath = Path.Combine(session.Paths.Root, "remote-secret.png");
        File.WriteAllBytes(pngPath, MinimalPngBytes);

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
            LocalPathActionsEnabled = false,
        };
        var readStep = new AwToolCallStep
        {
            Id = "tc-remote-read",
            Kind = "read",
            Title = $"Read {pngPath}",
            PrimaryPath = pngPath,
            Status = "done",
        };
        var assistant = new AwTimelineMessageItem
        {
            Id = "a-remote-read",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Claude Code",
        };
        assistant.ToolCalls.Add(readStep);
        assistant.IsWorkGroupExpanded = true;
        tabState.Messages.Add(assistant);

        var tabView = new AwAgentGuiTabView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(tabView, new Size(920, 640));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var stepHeader = FindByAttr(root, "data-slot", "timeline-tool-step-header");
        Assert.NotNull(stepHeader);
        Assert.Equal("false", stepHeader!.GetAttribute("data-image-preview"));
        ClickElement(mounted, stepHeader);
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));
    }

    [Fact]
    public void Subagent_panel_opens_image_lightbox_when_clicking_read_image_tool_step()
    {
        using var session = AwTestApp.Fresh();
        var pngPath = Path.Combine(session.Paths.Root, "subagent-shot.png");
        File.WriteAllBytes(pngPath, MinimalPngBytes);

        var panelState = new AwSubagentPanelState();
        panelState.Conversation.WorkingDirectory = session.Paths.Root;
        var readStep = new AwToolCallStep
        {
            Id = "tc-sub-img",
            Kind = "read",
            Title = $"Read {pngPath}",
            PrimaryPath = pngPath,
            Status = "done",
        };
        var assistant = new AwTimelineMessageItem
        {
            Id = "a-sub-img",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Subagent",
        };
        assistant.ToolCalls.Add(readStep);
        assistant.IsWorkGroupExpanded = true;
        panelState.Messages.Add(assistant);

        var panelView = new AwSubagentPanelView { State = panelState };
        using var mounted = session.MountNode(panelView, new Size(460, 640));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        var stepHeader = FindByAttr(root, "data-slot", "timeline-tool-step-header");
        Assert.NotNull(stepHeader);
        Assert.Equal("true", stepHeader!.GetAttribute("data-image-preview"));

        ClickElement(mounted, stepHeader);
        session.PumpFrames(2);

        Assert.NotNull(FindByAttr(root, "data-slot", "image-lightbox"));
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static T? FindFirstElementOfType<T>(Element root) where T : Element
    {
        if (root is T typed)
        {
            return typed;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstElementOfType<T>(child) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        if (root is TextElement textEl && !string.IsNullOrEmpty(textEl.Content))
        {
            return textEl.Content;
        }

        if (root.Children.Count == 0 && !string.IsNullOrEmpty(root.TextContent))
        {
            return root.TextContent;
        }

        var parts = new List<string>();
        foreach (var child in root.Children)
        {
            var t = CollectText(child);
            if (!string.IsNullOrEmpty(t))
            {
                parts.Add(t);
            }
        }

        return string.Join(string.Empty, parts);
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }
}
