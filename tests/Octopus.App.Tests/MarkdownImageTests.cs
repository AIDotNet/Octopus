using AwAUI;
using Octopus.App.AgentGui;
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

    public MarkdownImageTests()
    {
        Directory.CreateDirectory(Path.Combine(_project, "design"));
        File.WriteAllBytes(Path.Combine(_project, "design", "key art.png"), Convert.FromBase64String(Png));
    }

    public void Dispose() => Directory.Delete(_project, recursive: true);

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

    /// <summary>Shows one answer in a timeline and returns how its view would fetch the picture.</summary>
    private (ImagePipeline Images, string Url) ShowAnswer(AwTestSession session, bool localSession)
    {
        var assistant = new AwTimelineMessageItem { Id = "a1", Kind = AwTimelineItemKind.Assistant, AgentId = "codex" };
        assistant.MarkdownText = "![key art](<./design/key art.png>)";
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = _project,
            LocalPathActionsEnabled = localSession,
        };
        state.Messages.Add(assistant);
        var mounted = session.MountNode(new AwAgentTimelineView { State = state }, new Size(760, 420));
        session.PumpFrames(2);

        var markdown = Assert.Single(Components(mounted.Root.RootElement).OfType<ArcMarkdown>().Distinct());
        var services = Assert.IsType<MarkdownServices>(markdown.Services);
        return (services.Images, MarkdownServices.ResolveImageUrl("./design/key art.png", markdown.ImageBaseUri));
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
}
