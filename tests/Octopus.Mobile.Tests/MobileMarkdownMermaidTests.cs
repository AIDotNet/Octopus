using System.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Remote.Tests;
using StreamMark.Mermaid;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verifies Mermaid diagram rendering across mobile Markdown surfaces: static &amp; streaming
/// <see cref="MobileMarkdownView"/>, narrow phone-width layout + fullscreen overlay, remote Markdown file preview,
/// and graceful source fallback on invalid syntax.
/// </summary>
public sealed class MobileMarkdownMermaidTests
{
    private const string FlowchartMarkdown = """
        # Flow

        ```mermaid
        flowchart TD
            A["Phone"] --> B["Host"]
        ```
        """;

    [Fact]
    public void Mobile_markdown_services_include_shared_mermaid_plugin()
    {
        var defaultServices = MobileMarkdownImagePipeline.Default.Services;
        Assert.Contains(defaultServices.Plugins, p => ReferenceEquals(p, MobileMarkdownImagePipeline.SharedMermaidPlugin));

        using var custom = new MobileMarkdownImagePipeline(workspace: null, diskCacheDirectory: null);
        Assert.Contains(custom.Services.Plugins, p => ReferenceEquals(p, MobileMarkdownImagePipeline.SharedMermaidPlugin));
        Assert.Contains(custom.Services.Plugins, p => p is MermaidPlugin);
    }

    private static Element? FullscreenButton(Screen screen) => screen.Elements().FirstOrDefault(e => e.GetAttribute("title") == "Fullscreen");

    [Fact]
    public void Mobile_markdown_view_renders_mermaid_diagram_within_phone_width_and_opens_fullscreen()
    {
        using var screen = new Screen(new MobileMarkdownView { Markdown = FlowchartMarkdown }, MobileAwApplication.PreviewWidth, 640);
        screen.TapWhenReady(() => FullscreenButton(screen));
        Assert.True(Phone.Until(() => screen.Elements().Any(e => e.GetAttribute("data-mode") == "fullscreen")));
        screen.TapWhenReady(() => screen.Elements().FirstOrDefault(e => e.GetAttribute("title") == "Close"));
        Assert.True(Phone.Until(() => !screen.Elements().Any(e => e.GetAttribute("data-mode") == "fullscreen")));
        var diagram = FullscreenButton(screen)?.Parent?.Parent?.Parent;
        Assert.NotNull(diagram);
        Assert.InRange(diagram.BoundingRect.Width, 1, MobileAwApplication.PreviewWidth);
    }

    [Fact]
    public void Mobile_markdown_view_streams_mermaid_block_and_renders_diagram_when_fence_closes()
    {
        var source = "```mermaid\nsequenceDiagram\n    Alice->>Bob: Hello";
        var streaming = true;
        var stage = new Stage(() => new MobileMarkdownView { Markdown = source, IsStreaming = streaming });
        using var screen = new Screen(stage, MobileAwApplication.PreviewWidth, 640);
        Assert.True(Phone.Until(() => screen.ShowsMarkdown("Hello")));
        Assert.Null(FullscreenButton(screen));
        source += "\n    Bob-->>Alice: Hi\n```\n";
        streaming = false;
        stage.Refresh();
        Assert.True(Phone.Until(() => FullscreenButton(screen) is not null));
    }

    [Fact]
    public void Mobile_markdown_view_keeps_source_readable_for_invalid_mermaid_syntax()
    {
        const string invalid = "this is not valid mermaid syntax @@@";
        using var screen = new Screen(new MobileMarkdownView { Markdown = $"```mermaid\n{invalid}\n```\n" });
        // The new renderer can produce a best-effort diagram even for unrecognized input.
        Assert.True(Phone.Until(() => FullscreenButton(screen) is not null || screen.Shows("Diagram could not be rendered.")));
        if (FullscreenButton(screen) is not null)
        {
            screen.TapWhenReady(() => screen.Elements().FirstOrDefault(e => e.GetAttribute("title") == "Show source"));
            Assert.True(Phone.Until(() => screen.Elements().Any(e => e.GetAttribute("title") == "Show diagram")));
        }
        Assert.True(Phone.Until(() => screen.ShowsMarkdown(invalid)));
    }

    [Fact]
    public async Task Mobile_file_viewer_renders_mermaid_diagram_in_remote_markdown_file_preview()
    {
        await using var relay = new FakeRelay();
        await using var computer = await Computer.StartAsync(relay);
        computer.Workspace.AddProject("App", "/repo/app");
        computer.Workspace.Files["/repo/app/docs/arch.md"] = Encoding.UTF8.GetBytes(FlowchartMarkdown);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(computer);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == computer.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1));

        phone.Shell.ShowFile(host.Projects[0], "/repo/app/docs/arch.md");
        var page = phone.Top<FileViewerPage>();
        var viewer = (FileViewerViewModel)page.Model();
        Assert.True(Phone.Until(() => !viewer.IsLoading && viewer.ShowMarkdownPreview));
        Assert.True(Phone.Until(() => FullscreenButton(phone.Screen) is { } button && phone.Screen.Get("MarkdownPreview").IsInclusiveAncestorOf(button)));
    }
}
