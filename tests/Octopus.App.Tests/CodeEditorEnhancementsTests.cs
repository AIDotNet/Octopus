using System.Text.Json;
using Avalonia.Headless.XUnit;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Files.Code;
using Octopus.App.Files.Lsp;
using Octopus.App.Services;
using Octopus.App.Tests.Files;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using TKCode.Arc.Editor;
using Xunit;

namespace Octopus.App.Tests;

public class CodeEditorEnhancementsTests
{
    [Fact]
    public async Task FileTree_locate_expands_ancestors_selects_leaf_and_raises_reveal()
    {
        var tree = new FakeNestedFileTree();
        var model = new FileTreeViewModel(tree, AppHost.Get<IFileOpener>(), new PathComparer(ignoreCase: false), AppHost.Get<IDialogService>());
        await model.LoadAsync("/repo");

        FileNodeViewModel? revealed = null;
        model.RevealNodeRequested += (_, node) => revealed = node;

        Assert.True(model.IsUnderRoot("/repo/src/Core/App.cs"));
        Assert.False(model.IsUnderRoot("/other/src/Core/App.cs"));

        var found = await model.LocateAsync("/repo/src/Core/App.cs", TestContext.Current.CancellationToken);

        Assert.True(found);
        Assert.NotNull(revealed);
        Assert.Equal("/repo/src/Core/App.cs", revealed!.FullPath);
        Assert.Same(revealed, model.SelectedNode);
        var src = Assert.Single(model.Roots, n => n.Name == "src");
        Assert.True(src.IsExpanded);
        var core = Assert.Single(src.Children, n => n.Name == "Core");
        Assert.True(core.IsExpanded);
    }

    [Fact]
    public void ActionHost_ApplyTextEdits_applies_multiple_edits_in_reverse_order_without_shifting_offsets()
    {
        var original = "line one\nline two\nline three\n";
        var uri = new Uri("file:///tmp/sample.cs");
        var edits = new List<CodeEditorInterop.WorkspaceTextEditEntry>
        {
            new(uri, new TextRange(1, 6, 1, 9), "ONE"),
            new(uri, new TextRange(3, 6, 3, 11), "THREE"),
        };

        var updated = CodeEditorActionHostFactory.ApplyTextEdits(original, edits);
        Assert.Equal("line ONE\nline two\nline THREE\n", updated);
    }

    [Theory]
    [InlineData("csharp-ls", true)]
    [InlineData("typescript-language-server", true)]
    [InlineData("pyright-langserver", true)]
    [InlineData("rust-analyzer", true)]
    [InlineData("gopls", true)]
    [InlineData("/usr/bin/bash", false)]
    [InlineData("rm", false)]
    [InlineData("../csharp-ls", false)]
    [InlineData("", false)]
    public void HostLspProcess_allowlist_permits_only_known_language_servers(string executable, bool expected)
    {
        Assert.Equal(expected, HostLspProcess.IsAllowedExecutable(executable));
    }

    [Theory]
    [InlineData("/home/octo/repo/src/App.cs", "file:///home/octo/repo/src/App.cs")]
    [InlineData(@"C:\Users\octo\repo\App.cs", "file:///C:/Users/octo/repo/App.cs")]
    public void LanguageServerManager_builds_valid_remote_file_uris(string remotePath, string expected)
    {
        var uri = LanguageServerManager.BuildRemoteFileUri(remotePath);
        Assert.NotNull(uri);
        Assert.Equal(expected, uri!.AbsoluteUri);
    }

    [Fact]
    public void Lsp_protocol_messages_roundtrip_via_source_generated_context()
    {
        var start = new LspStartMessage
        {
            Channel = 42,
            ServerId = "csharp-ls",
            Executable = "csharp-ls",
            Arguments = ["--stdio"],
            WorkingDirectory = "/home/octo/project",
        };
        var json = JsonSerializer.Serialize(start, RemoteJsonContext.Default.LspStartMessage);
        var back = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.LspStartMessage);
        Assert.NotNull(back);
        Assert.Equal(42u, back!.Channel);
        Assert.Equal("csharp-ls", back.ServerId);
        Assert.Equal(["--stdio"], back.Arguments);

        var result = new LspStartResultMessage { SessionId = "lsp-1", ExecutablePath = "/usr/local/bin/csharp-ls" };
        var resJson = JsonSerializer.Serialize(result, RemoteJsonContext.Default.LspStartResultMessage);
        var resBack = JsonSerializer.Deserialize(resJson, RemoteJsonContext.Default.LspStartResultMessage);
        Assert.NotNull(resBack);
        Assert.Equal("lsp-1", resBack!.SessionId);
        Assert.Equal("/usr/local/bin/csharp-ls", resBack.ExecutablePath);
    }

    [Theory]
    [InlineData("file:///home/octo/repo/src/App.cs", "/home/octo/repo/src/App.cs")]
    [InlineData("file:///home/octo/my%20repo/App.cs", "/home/octo/my repo/App.cs")]
    [InlineData("file:///C:/Users/octo/repo/App.cs", "C:/Users/octo/repo/App.cs")]
    public void ActionHost_ExtractRemotePathFromUri_preserves_posix_and_windows_remote_paths(string uriText, string expected)
    {
        var path = CodeEditorActionHostFactory.ExtractRemotePathFromUri(new Uri(uriText));
        Assert.Equal(expected, path);
    }

    [AvaloniaFact]
    public async Task CodeViewer_sets_editor_model_uri_to_loaded_file_path()
    {
        using var h = await FileTabHarness.OpenAsync("class Program { }\n", "Program.cs");
        var modelUri = CodeEditorInterop.GetModelUri(h.CodeEditor);
        Assert.Equal(new Uri(Path.GetFullPath(h.Path)), modelUri);
    }

    private sealed class FakeNestedFileTree : IFileTreeService
    {
        private readonly Dictionary<string, IReadOnlyList<FileEntry>> _entries = new(StringComparer.Ordinal)
        {
            ["/repo"] = [new FileEntry("src", "/repo/src", IsDirectory: true, IsHidden: false)],
            ["/repo/src"] = [new FileEntry("Core", "/repo/src/Core", IsDirectory: true, IsHidden: false)],
            ["/repo/src/Core"] = [new FileEntry("App.cs", "/repo/src/Core/App.cs", IsDirectory: false, IsHidden: false)],
        };

        public IReadOnlyList<FileEntry> List(string directory) =>
            _entries.TryGetValue(directory, out var list) ? list : [];

        public IDisposable Watch(string root, Action<string> onChanged) => new NoopDisposable();
        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => new NoopDisposable();
        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => new NoopDisposable();
        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => new NoopDisposable();

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }
}
