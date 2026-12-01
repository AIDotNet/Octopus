using System.Text;
using Avalonia.Headless.XUnit;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Files.Code;
using Octopus.App.Files.Documents;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SharedBotFileTests
{
    [Theory]
    [InlineData("/home/bot", "/home/bot/SOUL.md", "SOUL.md")]
    [InlineData("C:\\Bots\\test", "c:/bots/test/MEMORY.md", "MEMORY.md")]
    [InlineData("/home/bot", "/home/other/SOUL.md", null)]
    [InlineData("/home/bot", "/home/bot/notes/SOUL.md", null)]
    [InlineData("/home/bot", "/home/bot/../SOUL.md", null)]
    [InlineData("/home/bot", "/home/bot/soul.md", null)]
    public void Only_the_exact_home_SOUL_and_MEMORY_are_editable(string root, string path, string? expected) =>
        Assert.Equal(expected, SharedBotsViewModel.EditableBotFileName(root, path));

    [AvaloniaTheory]
    [InlineData("settings.cs")]
    [InlineData("SOUL.md")]
    public async Task Read_only_remote_files_use_the_native_viewer_without_enabling_any_editor(string name)
    {
        using var tab = CreateTab(name, Encoding.UTF8.GetBytes("# original\n"), null, readOnly: true);
        await tab.Viewer.LoadAsync();
        Assert.False(tab.CanSave);
        if (tab.Viewer is MarkdownViewerModel markdown)
        {
            Assert.False(markdown.CanEdit);
            Assert.False(markdown.CanEditSource);
            markdown.EditAnywayCommand.Execute(null);
            Assert.False(markdown.IsEditing);
        }
        else
        {
            var code = Assert.IsType<CodeViewerModel>(tab.Viewer);
            Assert.True(code.IsReadOnly);
            Assert.False(code.UseLanguageServer);
        }
        Assert.True(await tab.SaveAsync());
        Assert.Equal("# original\n", File.ReadAllText(tab.Path));
    }

    [AvaloniaFact]
    public async Task Native_editor_keeps_a_conflicted_draft_and_its_original_host_after_switching_Bots()
    {
        byte[] original = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("original\r\n")];
        var expectedReads = new List<byte[]>();
        var savedOnHosts = new List<string>();
        var conflict = true;
        using var writer = new RemoteBotFileCopy("/home/bot/SOUL.md", original, (expected, content, _) =>
        {
            expectedReads.Add(expected.ToArray());
            if (conflict) throw new RemoteException(RemoteMethods.Conflict, "Another device edited this file.");
            savedOnHosts.Add("host-a");
            return Task.CompletedTask;
        });
        var tab = CreateTab("SOUL.md", original, writer, readOnly: false);
        await tab.Viewer.LoadAsync();
        var markdown = Assert.IsType<MarkdownViewerModel>(tab.Viewer);
        markdown.ViewMode = MarkdownViewerModel.SourceMode;
        markdown.SourceLoaded(markdown.SourceViewText);
        markdown.ReadSourceEditor = () => "my draft\n";
        markdown.SourceEditorChanged();
        Assert.True(markdown.HasUnsavedChanges);
        Assert.False(await tab.SaveAsync());
        Assert.True(markdown.HasUnsavedChanges);
        Assert.Equal(original, File.ReadAllBytes(tab.Path));
        Assert.Equal(original, Assert.Single(expectedReads));

        using var shared = new SharedBotsViewModel(AppHost.Get<RemoteClientRuntime>(), AppHost.Get<IProjectService>(),
            AppHost.Get<IBotService>(), AppHost.Get<IDialogService>());
        shared.SelectedBot = new SharedBotRowViewModel("host-a", new BotMessage { Id = "same-bot" });
        var document = new SharedBotFileDocument("host-a", "same-bot", writer.RemotePath, tab, false);
        shared.OpenFiles.Add(document);
        shared.SelectedFile = document;
        shared.SelectedBot = new SharedBotRowViewModel("host-b", new BotMessage { Id = "same-bot" });
        Assert.Null(shared.SelectedFile);
        Assert.Same(document, Assert.Single(shared.OpenFiles));
        Assert.True(document.HasUnsavedChanges);
        conflict = false;
        Assert.True(await document.Model.SaveAsync());
        Assert.Equal("host-a", Assert.Single(savedOnHosts));
        Assert.Equal(original, expectedReads[1]);
        Assert.False(document.HasUnsavedChanges);
    }

    private static FileTabViewModel CreateTab(string name, byte[] bytes, IRemoteFileCopy? writer, bool readOnly)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("octopus-shared-file-").FullName, name);
        File.WriteAllBytes(path, bytes);
        var dialogs = AppHost.Get<IDialogService>();
        var settings = AppHost.Get<ISettingsStore>();
        var context = new FileViewerContext(new FileLocation(path, "/home/bot/", name), null, 13, dialogs,
            Remote: writer, Settings: settings, IsReadOnly: readOnly);
        return new FileTabViewModel(new ProjectItem { Kind = ProjectItemKind.File, FilePath = path, RemotePath = "/home/bot/" + name },
            AppHost.Get<IFileTreeService>(), settings, dialogs: dialogs, viewerContext: context, watchFile: false);
    }
}
