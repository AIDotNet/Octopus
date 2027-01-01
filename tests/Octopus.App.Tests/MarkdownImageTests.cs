using AwAUI;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Common;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Images;
using Xunit;
using ArcMarkdown = AwA.Arc.Markdown;

namespace Octopus.App.Tests;

public sealed class MarkdownImageTests : IDisposable
{
    // A 1x1 PNG.
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    // Below the test binaries, not the temp folder: temp is always allowed and would hide a missing registration.
    private readonly string _project = Path.Combine(AppContext.BaseDirectory, "markdown-images-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree = Path.Combine(AppContext.BaseDirectory, "markdown-images-wt-" + Guid.NewGuid().ToString("N"));

    public MarkdownImageTests()
    {
        Directory.CreateDirectory(Path.Combine(_project, "design"));
        File.WriteAllBytes(Path.Combine(_project, "design", "key art.png"), Convert.FromBase64String(Png));

        Directory.CreateDirectory(Path.Combine(_project, "docs", "设计"));
        File.WriteAllBytes(Path.Combine(_project, "docs", "设计", "screen.png"), Convert.FromBase64String(Png));

        Directory.CreateDirectory(_worktree);
    }

    public void Dispose()
    {
        if (Directory.Exists(_project))
        {
            Directory.Delete(_project, recursive: true);
        }

        if (Directory.Exists(_worktree))
        {
            Directory.Delete(_worktree, recursive: true);
        }
    }

    [Fact]
    public async Task Relative_picture_in_an_agent_answer_loads_from_the_working_directory()
    {
        using var session = AwTestApp.Fresh();

        var (images, url) = ShowAnswer(session, localSession: true);
        var result = await images.LoadAsync(url, 64, TestContext.Current.CancellationToken);

        Assert.Equal(ImageLoadStatus.Loaded, result.Status);
    }

    [Fact]
    public async Task Answer_from_another_host_does_not_read_files_of_this_machine()
    {
        using var session = AwTestApp.Fresh();
        AwMarkdownImages.AllowDirectory(_project);
        var file = new Uri(Path.Combine(_project, "design", "key art.png")).AbsoluteUri;

        var (images, _) = ShowAnswer(session, localSession: false);
        var result = await images.LoadAsync(file, 64, TestContext.Current.CancellationToken);

        Assert.Equal(ImageLoadStatus.Blocked, result.Status);
    }

    [Fact]
    public async Task Picture_outside_the_allowed_folders_stays_blocked()
    {
        var outside = new Uri(Path.Combine(AppContext.BaseDirectory, "not-registered.png")).AbsoluteUri;

        var result = await AwMarkdownImages.Local.LoadAsync(outside, 64, TestContext.Current.CancellationToken);

        Assert.Equal(ImageLoadStatus.Blocked, result.Status);
    }

    [Fact]
    public void Only_standalone_outside_images_get_links_without_changing_the_saved_answer()
    {
        using var session = AwTestApp.Fresh();
        var services = AwMarkdownServicesFactory.SharedTimeline;
        var inside = Path.Combine(_project, "docs", "设计", "screen.png").Replace('\\', '/');
        var outside = Path.Combine(_worktree, "design", "key art.png").Replace('\\', '/').Replace(" ", "%20", StringComparison.Ordinal);
        AwMarkdownImages.AllowDirectory(_project);
        var unchanged = $"""
            ![inside]({inside})

            ![relative](./design/key%20art.png)

            ![web](https://example.org/photo.png)

            ![share](file://server/share/photo.png)

            ![non-image]({outside}.txt)

            `![inline code]({outside})`

            [![linked]({outside})](https://example.org)

            ```markdown
            ![example]({outside})
            ```
            """;
        var segment = new AwMarkdownSegment { Id = "preview", Text = unchanged };
        Assert.Null(segment.GetImageLinkFallback(services));

        var original = $"{unchanged}\n\n![图一]({outside})\n\n![图二]({outside})\n";
        segment.Text = original;
        var display = segment.GetImageLinkFallback(services);
        Assert.NotNull(display);
        Assert.StartsWith(unchanged, display.Text, StringComparison.Ordinal);
        Assert.Contains($"图一](<{outside}>)", display.Text, StringComparison.Ordinal);
        Assert.Contains($"图二](<{outside}>)", display.Text, StringComparison.Ordinal);
        Assert.Same(original, segment.Text);
        Assert.Same(display, segment.GetImageLinkFallback(services));

        AwMarkdownImages.AllowDirectory(_worktree);
        Assert.Null(segment.GetImageLinkFallback(services));
    }

    [Fact]
    public void Remote_collab_in_a_local_session_keeps_local_pictures_inert()
    {
        using var session = AwTestApp.Fresh();
        var body = $"![preview]({new Uri(Path.Combine(_worktree, "image.png")).AbsoluteUri})";
        var item = new AwTimelineMessageItem
        {
            Id = "remote-collab",
            Kind = AwTimelineItemKind.User,
            Text = $"[Octopus Collab · From @Codex · From device Other · Thread #t_2_a0e3 · Round 1/3]\n{body}",
        };
        Assert.Equal("Other", item.Collab?.FromDevice);
        var row = new AwAgentTimelineMessageRow
        {
            Item = item,
            WorkingDirectory = _project,
            LocalPathActionsEnabled = true,
            OnLinkClicked = _ => Assert.Fail("Remote content must not open local files."),
        };
        using var mounted = session.MountNode(row, new Size(760, 260));
        session.PumpFrames(3);
        var markdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        Assert.Equal(body, markdown.Text);
        Assert.Null(markdown.ImageBaseUri);
        Assert.Empty(Assert.IsType<MarkdownServices>(markdown.Services).Images.Policy.AllowedFileRoots);
    }

    [Fact]
    public void Outside_image_links_respect_path_syntax_and_the_canonical_directory()
    {
        using var session = AwTestApp.Fresh();
        var services = AwMarkdownServicesFactory.SharedTimeline;
        AwMarkdownImages.AllowDirectory(_project);
        var dir = _project.Replace('\\', '/').Replace(" ", "%20", StringComparison.Ordinal);
        var other = _worktree.Replace('\\', '/').Replace(" ", "%20", StringComparison.Ordinal);
        string? Display(string url) => new AwMarkdownSegment { Id = "test", Text = $"![](<{url}>)" }.GetImageLinkFallback(services)?.Text;
        Assert.NotNull(Display($"{dir}/sub/%2e%2e/%2e%2e/outside/photo.png"));
        Assert.Null(Display($"{dir}/sub/../photo.png"));
        Assert.Null(Display("C://outside/photo.png"));
        Assert.Null(Display("//server/share/photo.png"));
        Assert.Null(Display("file://server/share/photo.png"));
        Assert.Null(Display("file:////server/share/photo.png"));
        Assert.Contains(@"my\_photo\_1.png", Assert.IsType<string>(Display($"{other}/my_photo_1.png")), StringComparison.Ordinal);
        Assert.DoesNotContain("?v=", Assert.IsType<string>(Display($"{other}/photo.png?v=1")), StringComparison.Ordinal);
        if (Path.DirectorySeparatorChar == '/')
        {
            Assert.Contains(@"a\b.png", Assert.IsType<string>(Display($@"{other}/a\b.png")), StringComparison.Ordinal);
        }

        var uri = new Uri(Path.Combine(_worktree, "示例 1.png"));
        var name = Assert.IsType<string>(Display(uri.AbsoluteUri));
        Assert.Contains("示例 1.png", name, StringComparison.Ordinal);
        Assert.Contains(uri.AbsoluteUri, name, StringComparison.Ordinal);
        Assert.NotNull(Display(uri.AbsoluteUri.Replace("file:///", "file://localhost/", StringComparison.Ordinal)));
    }

    [Fact]
    public void Completed_local_stream_shows_the_image_action_and_preserves_the_original_stream()
    {
        using var session = AwTestApp.Fresh();
        var services = AwMarkdownServicesFactory.SharedTimeline;
        using var stream = AwMarkdownServicesFactory.CreateStream(services, smooth: false);
        var uri = new Uri(Path.Combine(_worktree, "design", "key art.png"));
        var text = $"![preview]({uri.AbsoluteUri})";
        var item = new AwTimelineMessageItem
        {
            Id = "stream-image",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownStream = stream,
            IsStreaming = true,
            MarkdownText = text,
        };
        stream.Push(text);
        var state = new AwAgentGuiTabState { AgentId = "codex", AgentName = "Codex", WorkingDirectory = _project };
        state.Messages.Add(item);
        using var mounted = session.MountNode(
            new AwAgentTimelineView { State = state, MarkdownServices = services, OnLinkClicked = _ => { } }, new Size(760, 420));
        session.PumpFrames(3);
        ArcMarkdown Body() => Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        Assert.Same(stream, Body().Stream);

        stream.Complete();
        item.IsStreaming = false;
        session.PumpFrames(4);
        Assert.Null(Body().Stream);
        Assert.Contains(uri.AbsoluteUri, Body().Text, StringComparison.Ordinal);
        var local = Assert.IsType<MarkdownServices>(Body().Services);
        Assert.Equal(LinkDecision.Allow, local.Links.Evaluate(uri.AbsoluteUri));
        Assert.Equal(LinkDecision.Block, local.Links.Evaluate(uri.AbsoluteUri + ".png"));
        Assert.Equal(LinkDecision.Block, services.Links.Evaluate(uri.AbsoluteUri));
        Assert.Same(services.Images, local.Images);
        Assert.Equal(LinkDecision.Block, AwMarkdownImages.ForRemoteContent(local).Links.Evaluate(uri.AbsoluteUri));
        Assert.Same(stream, item.MarkdownStream);
        Assert.Equal(text, item.MarkdownText);

        state.LocalPathActionsEnabled = false;
        session.PumpFrames(4);
        Assert.Same(stream, Body().Stream);
        Assert.Equal(LinkDecision.Block, Assert.IsType<MarkdownServices>(Body().Services).Links.Evaluate(uri.AbsoluteUri));
    }

    [Fact]
    public async Task Cjk_local_project_png_loads_across_absolute_relative_and_file_uri_formats()
    {
        using var session = AwTestApp.Fresh();
        var fullPngPath = Path.Combine(_project, "docs", "设计", "screen.png");
        var forwardSlashPath = fullPngPath.Replace('\\', '/');
        var fileUriEncoded = new Uri(fullPngPath).AbsoluteUri;
        var fileUriRawCjk = Uri.UnescapeDataString(fileUriEncoded);
        var relativeRawCjk = "docs/设计/screen.png";
        var relativeEncodedCjk = "docs/%E8%AE%BE%E8%AE%A1/screen.png";
        var percentEncodedAbsUri = fileUriEncoded.Replace("%E8%AE%BE%E8%AE%A1", "%25E8%25AE%25BE%25E8%25AE%25A1", StringComparison.Ordinal);

        var markdownBody = $"""
            ![工作台布局-绝对]({forwardSlashPath})
            ![工作台布局-相对]({relativeRawCjk})
            ![工作台布局-URI]({fileUriRawCjk})
            """;

        var (images, baseUri) = ShowAnswerMarkdown(session, markdownBody, workingDirectory: _project, projectDirectory: _project);
        var ct = TestContext.Current.CancellationToken;

        string[] candidates =
        [
            forwardSlashPath,
            relativeRawCjk,
            relativeEncodedCjk,
            fileUriRawCjk,
            fileUriEncoded,
            percentEncodedAbsUri,
        ];

        foreach (var raw in candidates)
        {
            var resolved = MarkdownServices.ResolveImageUrl(raw, baseUri);
            using var result = await images.LoadAsync(resolved, 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, result.Status);
        }
    }

    [Fact]
    public async Task Streaming_completion_and_detach_load_cjk_local_images_without_blocking()
    {
        using var session = AwTestApp.Fresh();
        var fullPngPath = Path.Combine(_project, "docs", "设计", "screen.png");
        var forwardSlashPath = fullPngPath.Replace('\\', '/');
        var fileUriRawCjk = Uri.UnescapeDataString(new Uri(fullPngPath).AbsoluteUri);

        using var stream = AwMarkdownServicesFactory.CreateStream(AwMarkdownServicesFactory.Shared, smooth: false);
        var assistant = new AwTimelineMessageItem
        {
            Id = "a-stream-504",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "codex",
            MarkdownStream = stream,
            IsStreaming = true,
        };
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = _project,
            ProjectDirectory = _project,
            LocalPathActionsEnabled = true,
        };
        state.Messages.Add(assistant);

        using var mounted = session.MountNode(
            new AwAgentTimelineView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared },
            new Size(760, 420));

        var chunk1 = $"![工作台布局](docs/设计/";
        var chunk2 = $"screen.png)\n\n![绝对]({forwardSlashPath})\n\n![URI]({fileUriRawCjk})";
        stream.Push(chunk1);
        assistant.MarkdownText = chunk1;
        session.PumpFrames(2);

        stream.Push(chunk2);
        stream.Complete();
        assistant.MarkdownText = chunk1 + chunk2;
        assistant.IsStreaming = false;
        session.PumpFrames(4);

        var liveMarkdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        var liveServices = Assert.IsType<MarkdownServices>(liveMarkdown.Services);
        var liveBase = liveMarkdown.ImageBaseUri;

        // Simulate stream pruning detaching MarkdownStream so the row switches to static MarkdownText.
        assistant.SetActiveMarkdownStream(null);
        session.PumpFrames(4);

        var staticMarkdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        var staticServices = Assert.IsType<MarkdownServices>(staticMarkdown.Services);
        var staticBase = staticMarkdown.ImageBaseUri;

        var ct = TestContext.Current.CancellationToken;
        foreach (var raw in new[] { "docs/设计/screen.png", forwardSlashPath, fileUriRawCjk })
        {
            using var liveResult = await liveServices.Images.LoadAsync(MarkdownServices.ResolveImageUrl(raw, liveBase), 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, liveResult.Status);

            using var staticResult = await staticServices.Images.LoadAsync(MarkdownServices.ResolveImageUrl(raw, staticBase), 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, staticResult.Status);
        }
    }

    [Fact]
    public async Task Reloaded_saved_history_session_allows_project_and_worktree_cjk_images()
    {
        using var session = AwTestApp.Fresh();
        var fullPngPath = Path.Combine(_project, "docs", "设计", "screen.png");
        var forwardSlashPath = fullPngPath.Replace('\\', '/');
        var fileUriEncoded = new Uri(fullPngPath).AbsoluteUri;
        var fileUriRawCjk = Uri.UnescapeDataString(fileUriEncoded);

        // Tab runs in a worktree whose WorkingDirectory differs from ProjectDirectory; history references
        // images in the main project folder (absolute path and file:/// URI) and relative path when falling back.
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = _worktree,
            ProjectDirectory = _project,
            LocalPathActionsEnabled = true,
        };
        await using var controller = new AwAcpSessionController(state, new UnusedTransportFactory());

        var saved = new AwSavedTimelineDocument
        {
            ItemId = "item-504",
            SavedAt = DateTimeOffset.UtcNow,
            Entries =
            [
                new AwSavedTimelineEntry
                {
                    Kind = "assistant",
                    AgentId = "codex",
                    AgentName = "Codex",
                    Text = $"""
                        ![工作台布局-绝对]({forwardSlashPath})
                        ![工作台布局-URI]({fileUriRawCjk})
                        ![工作台布局-编码URI]({fileUriEncoded})
                        """,
                },
            ],
        };

        var added = controller.HydrateSavedTimeline(saved, replaceExisting: true);
        Assert.Equal(1, added);

        using var mounted = session.MountNode(
            new AwAgentTimelineView { State = state, MarkdownServices = AwMarkdownServicesFactory.Shared },
            new Size(760, 420));
        session.PumpFrames(4);

        var markdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        var services = Assert.IsType<MarkdownServices>(markdown.Services);
        var baseUri = markdown.ImageBaseUri;

        // Also verify when WorkingDirectory is empty on history reload, ProjectDirectory acts as relative base.
        state.WorkingDirectory = string.Empty;
        session.PumpFrames(4);

        var fallbackMarkdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        var fallbackBaseUri = fallbackMarkdown.ImageBaseUri;

        var ct = TestContext.Current.CancellationToken;
        foreach (var raw in new[] { forwardSlashPath, fileUriRawCjk, fileUriEncoded })
        {
            using var result = await services.Images.LoadAsync(MarkdownServices.ResolveImageUrl(raw, baseUri), 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, result.Status);
        }

        var fallbackResolved = MarkdownServices.ResolveImageUrl("docs/设计/screen.png", fallbackBaseUri);
        using var fallbackResult = await services.Images.LoadAsync(fallbackResolved, 64, ct);
        Assert.Equal(ImageLoadStatus.Loaded, fallbackResult.Status);
    }

    [Theory]
    [InlineData(@"D:\Demo\docs\设计\screen.png", @"D:\Demo", true)]
    [InlineData("D:/Demo/docs/设计/screen.png", "D:/Demo/", true)]
    [InlineData(@"d:\demo\docs\设计\screen.png", @"D:\Demo", true)]
    [InlineData(@"\\?\D:\Demo\docs\设计\screen.png", @"D:\Demo", true)]
    [InlineData(@"D:\Demo\docs\设计\screen.png", @"\\?\D:\Demo", true)]
    [InlineData(@"D:\docs\设计\screen.png", @"D:\", true)]
    [InlineData("D:/docs/设计/screen.png", "D:/", true)]
    [InlineData(@"D:\Demo2\docs\设计\screen.png", @"D:\Demo", false)]
    [InlineData(@"C:\Demo\docs\设计\screen.png", @"D:\Demo", false)]
    [InlineData(@"\\server\share\docs\screen.png", @"D:\Demo", false)]
    public void Windows_path_containment_handles_drives_slashes_case_drive_roots_and_extended_prefixes(
        string candidate,
        string root,
        bool expected)
    {
        var actual = AwMarkdownImages.IsPathWithinRoot(candidate, root, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void AllowDirectory_normalizes_whitespace_and_file_uris_and_rejects_relative_or_remote_paths()
    {
        var trimmed = AwMarkdownImages.AllowDirectory($"  {_project}{Path.DirectorySeparatorChar}  ");
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_project)), trimmed);

        var fromFileUri = AwMarkdownImages.AllowDirectory(new Uri(_project).AbsoluteUri);
        Assert.Equal(trimmed, fromFileUri);

        Assert.Null(AwMarkdownImages.AllowDirectory("docs/设计"));
        Assert.Null(AwMarkdownImages.AllowDirectory("file://remote-host/share/docs"));
        Assert.Null(AwMarkdownImages.AllowDirectory("   "));
    }

    /// <summary>Shows one answer in a timeline and returns how its view would fetch the picture.</summary>
    private (ImagePipeline Images, string Url) ShowAnswer(AwTestSession session, bool localSession)
    {
        var (images, baseUri) = ShowAnswerMarkdown(
            session,
            "![key art](<./design/key art.png>)",
            workingDirectory: _project,
            projectDirectory: string.Empty,
            localSession: localSession);
        return (images, MarkdownServices.ResolveImageUrl("./design/key art.png", baseUri));
    }

    private static (ImagePipeline Images, string? BaseUri) ShowAnswerMarkdown(
        AwTestSession session,
        string markdownText,
        string workingDirectory,
        string projectDirectory,
        bool localSession = true)
    {
        var assistant = new AwTimelineMessageItem { Id = "a1", Kind = AwTimelineItemKind.Assistant, AgentId = "codex" };
        assistant.MarkdownText = markdownText;
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = workingDirectory,
            ProjectDirectory = projectDirectory,
            LocalPathActionsEnabled = localSession,
        };
        state.Messages.Add(assistant);
        using var mounted = session.MountNode(new AwAgentTimelineView { State = state }, new Size(760, 420));
        session.PumpFrames(2);

        var markdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        var services = Assert.IsType<MarkdownServices>(markdown.Services);
        return (services.Images, markdown.ImageBaseUri);
    }

    private static IEnumerable<AwAUI.UI.Component> Components(AwAUI.UI.Element element)
    {
        for (var component = element.Owner; component is not null; component = component.ParentComponent)
        {
            yield return component;
        }

        foreach (var child in element.Children)
        {
            foreach (var component in Components(child))
            {
                yield return component;
            }
        }
    }

    private sealed class UnusedTransportFactory : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => throw new NotSupportedException();
    }
}
