using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Files.Documents;
using Octopus.App.Services;
using Octopus.App.Tests.Files;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Storage;
using StreamMark.Avalonia.Rendering;
using StreamMark.RaTeX;
using Xunit;

namespace Octopus.App.Tests;

public sealed class MarkdownMathAndPreviewTests
{
    [Fact]
    public void Desktop_markdown_services_share_ratex_plugin()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-ratex-services-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cache = new MarkdownImageCacheService(new StubPaths(tempDir), new InMemorySettingsStore());

            var expected = AgentMarkdownLinks.SharedRaTeXPlugin;
            Assert.Contains(AgentMarkdownLinks.Services.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(AgentMarkdownLinks.DefaultServices.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(cache.AgentServices.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(cache.PreviewServices.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(cache.DefaultServices.Plugins, p => ReferenceEquals(p, expected));

            var layout = RaTeXMathRenderer.Shared.Layout(@"\frac{a+b}{c}", true, out var error);
            Assert.Null(error);
            Assert.NotNull(layout);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Agent_timeline_renders_latex_math_during_streaming_and_after_seal()
    {
        var block = new MarkdownBlockViewModel("$$\n\\frac{1}");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new object[] { block },
        };
        var window = new Window { Width = 800, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Frames.Pump();

            block.Append("{2}\n$$\n");
            await FileTabHarness.WaitUntil(() => timeline.GetVisualDescendants()
                .OfType<MathBlockView>()
                .Any());

            block.Seal();
            await FileTabHarness.WaitUntil(() => timeline.GetVisualDescendants()
                .OfType<MathBlockView>()
                .Any());
        }
        finally
        {
            block.Dispose();
            window.Close();
            Frames.Pump();
        }
    }

    [AvaloniaFact]
    public async Task Markdown_preview_renders_inline_and_block_math_while_preserving_inline_code()
    {
        const string markdown = "Mass-energy: $E=mc^2$.\n\n$$\n\\frac{a+b}{c}\n$$\n\nCode `$x^2$` stays literal.\n";
        using var harness = await FileTabHarness.OpenAsync(markdown);
        harness.Markdown.ViewMode = MarkdownViewerModel.PreviewMode;
        await FileTabHarness.WaitUntil(() => harness.MarkdownView.PreviewView.GetVisualDescendants()
            .OfType<MathBlockView>()
            .Any());

        var mathBlock = Assert.Single(harness.MarkdownView.PreviewView.GetVisualDescendants().OfType<MathBlockView>());
        Assert.True(mathBlock.Bounds.Height > 0);
        Assert.Contains("`$x^2$`", harness.MarkdownView.PreviewView.Text ?? "");
    }

    [AvaloniaFact]
    public void File_tree_context_menu_opens_local_html_in_web_preview_and_disables_non_html_or_remote()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-html-preview-");
        try
        {
            var htmlPath = Path.Combine(tempDir.FullName, "index.html");
            var htmPath = Path.Combine(tempDir.FullName, "report.htm");
            var mdPath = Path.Combine(tempDir.FullName, "notes.md");
            Directory.CreateDirectory(Path.Combine(tempDir.FullName, "sub"));
            File.WriteAllText(htmlPath, "<h1>Hello</h1>");
            File.WriteAllText(htmPath, "<h1>Report</h1>");
            File.WriteAllText(mdPath, "# Notes");

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(tempDir.FullName);

            var tree = AppHost.Get<FileTreeViewModel>();
            tree.Load(tempDir.FullName);

            var htmlNode = Assert.Single(tree.Roots, n => n.Name == "index.html");
            var htmNode = Assert.Single(tree.Roots, n => n.Name == "report.htm");
            var mdNode = Assert.Single(tree.Roots, n => n.Name == "notes.md");
            var dirNode = Assert.Single(tree.Roots, n => n.Name == "sub");

            tree.ContextNode = htmlNode;
            Assert.True(tree.OpenWebPreviewContextCommand.CanExecute(null));
            tree.OpenWebPreviewContextCommand.Execute(null);
            var previewItem = Assert.Single(project.Items);
            Assert.Equal(ProjectItemKind.WebPreview, previewItem.Kind);
            Assert.Equal(Path.GetFullPath(htmlPath), previewItem.PreviewFilePath);

            // Re-invoking on the same HTML file activates the existing preview tab rather than opening a duplicate or source tab.
            tree.OpenWebPreviewContextCommand.Execute(null);
            Assert.Single(project.Items);

            tree.ContextNode = htmNode;
            Assert.True(tree.OpenWebPreviewContextCommand.CanExecute(null));
            tree.OpenWebPreviewContextCommand.Execute(null);
            Assert.Equal(2, project.Items.Count);
            Assert.All(project.Items, item => Assert.Equal(ProjectItemKind.WebPreview, item.Kind));

            tree.ContextNode = mdNode;
            Assert.False(tree.OpenWebPreviewContextCommand.CanExecute(null));

            tree.ContextNode = dirNode;
            Assert.False(tree.OpenWebPreviewContextCommand.CanExecute(null));

            // Remote file trees disable built-in local HTML preview.
            tree.Load(tempDir.FullName, new StubRemoteTreeService());
            tree.ContextNode = new FileNodeViewModel(
                new FileEntry("index.html", "/remote/index.html", IsDirectory: false, IsHidden: false),
                "index.html");
            Assert.False(tree.OpenWebPreviewContextCommand.CanExecute(null));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class StubRemoteTreeService : IFileTreeService
    {
        public IReadOnlyList<FileEntry> List(string directory) => [];
        public IDisposable Watch(string directory, Action<string> onChanged) => NullDisposable.Instance;
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => NullDisposable.Instance;
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onAnyChange, TimeSpan debounce) => NullDisposable.Instance;
        public IDisposable WatchFile(string filePath, Action onChanged, TimeSpan debounce) => NullDisposable.Instance;
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class StubPaths(string root) : IAppPaths
    {
        public string ConfigDirectory => Path.Combine(root, "config");
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string StateDirectory => Path.Combine(root, "state");
    }
}
