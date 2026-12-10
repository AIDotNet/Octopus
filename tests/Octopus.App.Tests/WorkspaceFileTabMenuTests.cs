using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Platform;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WorkspaceFileTabMenuTests
{
    [AvaloniaFact, FreshApp]
    public void FileTabContextMenu_RevealsLocalPathBeforeClose()
    {
        var opener = InstallRecordingOpener();
        var dir = Directory.CreateTempSubdirectory("octopus-file-tab-menu-").FullName;
        var filePath = Path.Combine(dir, "README.md");
        File.WriteAllText(filePath, "# hi\n");
        var window = OpenMainWindow();
        try
        {
            var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "README.md", FilePath = filePath };
            var (_, _, tab) = OpenFileTab(dir, file);
            var menu = OpenTabMenu(window, tab);

            var entries = menu.Items.OfType<MenuEntry>().ToList();
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ExplorerReveal), entries[0].Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), entries[1].Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.CloseItem), entries[2].Header);
            Assert.DoesNotContain(entries, e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.Rename), StringComparison.Ordinal));
            Assert.True(entries[0].IsEnabled);
            Assert.True(entries[1].IsEnabled);

            Click(entries[0]);
            Assert.Equal(filePath, opener.Revealed);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task FileTabContextMenu_CopiesLocalPath()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-file-tab-copy-").FullName;
        var filePath = Path.Combine(dir, "README.md");
        File.WriteAllText(filePath, "# hi\n");
        var window = OpenMainWindow();
        try
        {
            var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "README.md", FilePath = filePath };
            var (_, _, tab) = OpenFileTab(dir, file);
            var menu = OpenTabMenu(window, tab);
            var entries = menu.Items.OfType<MenuEntry>().ToList();
            var copyEntry = Assert.Single(entries, e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), StringComparison.Ordinal));
            Assert.True(copyEntry.IsEnabled);

            await window.Clipboard!.SetTextAsync("");
            Click(copyEntry);
            await WaitForClipboardTextAsync(window, filePath);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task RemoteFileTabContextMenu_CopiesRemotePathAndDisablesReveal()
    {
        var opener = InstallRecordingOpener();
        var dir = Directory.CreateTempSubdirectory("octopus-remote-file-tab-menu-").FullName;
        var localCopy = Path.Combine(dir, "remote-copy.cs");
        File.WriteAllText(localCopy, "class RemoteCopy {}\n");
        const string remotePath = "/home/octopus/src/remote-copy.cs";
        var window = OpenMainWindow();
        try
        {
            var file = new ProjectItem
            {
                Kind = ProjectItemKind.File,
                Title = "remote-copy.cs",
                FilePath = localCopy,
                RemotePath = remotePath,
            };
            var (_, _, tab) = OpenFileTab(dir, file);
            var menu = OpenTabMenu(window, tab);
            var entries = menu.Items.OfType<MenuEntry>().ToList();

            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ExplorerReveal), entries[0].Header);
            Assert.False(entries[0].IsEnabled);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), entries[1].Header);
            Assert.True(entries[1].IsEnabled);

            await window.Clipboard!.SetTextAsync("");
            Click(entries[1]);
            await WaitForClipboardTextAsync(window, remotePath);
            Assert.Null(opener.Revealed);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void NonFileTabContextMenu_DoesNotShowFileActions()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-terminal-tab-menu-").FullName;
        var window = OpenMainWindow();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var terminal = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
            projects.AddItem(project, terminal);
            Frames.Pump();

            var layout = Assert.IsType<DockLayout>(AppHost.Get<WorkspaceViewModel>().CurrentLayout);
            var pane = layout.Workspace.FindPane(terminal.Id)!;
            var menu = OpenTabMenu(window, FindDockTab(layout, pane));
            var entries = menu.Items.OfType<MenuEntry>().ToList();

            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Rename), entries[0].Header);
            Assert.DoesNotContain(entries, e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerReveal), StringComparison.Ordinal));
            Assert.DoesNotContain(entries, e => string.Equals(e.Header as string, AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), StringComparison.Ordinal));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static (DockLayout Layout, DockPane Pane, Control Tab) OpenFileTab(string dir, ProjectItem item)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        projects.AddItem(project, item);
        Frames.Pump();

        var layout = Assert.IsType<DockLayout>(AppHost.Get<WorkspaceViewModel>().CurrentLayout);
        var pane = layout.Workspace.FindPane(item.Id)!;
        return (layout, pane, FindDockTab(layout, pane));
    }

    private static MainWindow OpenMainWindow()
    {
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static RecordingFileOpener InstallRecordingOpener()
    {
        var opener = new RecordingFileOpener();
        var original = AppHost.ConfigureOverrides;
        AppHost.ConfigureOverrides = services =>
        {
            original?.Invoke(services);
            services.Replace(ServiceDescriptor.Singleton<IFileOpener>(opener));
        };
        AppHost.Reset();
        AppHost.Get<ThemeService>().Track();
        AppHost.ConfigureOverrides = original;
        return opener;
    }

    private static Control FindDockTab(DockLayout layout, DockPane pane) =>
        layout.GetVisualDescendants()
            .OfType<Control>()
            .First(c => c.GetType().Name == "DockTab"
                && ReferenceEquals(c.GetType().GetProperty("Pane")?.GetValue(c), pane));

    private static MenuSurface OpenTabMenu(Window window, Control tab)
    {
        var args = new ContextRequestedEventArgs
        {
            RoutedEvent = Control.ContextRequestedEvent,
            Source = tab,
        };
        tab.RaiseEvent(args);
        Frames.Pump();
        Assert.True(args.Handled);
        var menu = window.OwnedWindows
            .SelectMany(w => w.GetVisualDescendants().OfType<MenuSurface>())
            .FirstOrDefault()
            ?? window.GetVisualDescendants().OfType<MenuSurface>().FirstOrDefault();
        Assert.NotNull(menu);
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static void Click(MenuEntry entry)
    {
        Assert.True(entry.Bounds.Width > 0 && entry.Bounds.Height > 0);
        var top = Assert.IsAssignableFrom<WindowBase>(TopLevel.GetTopLevel(entry));
        var point = Avalonia.VisualExtensions.TranslatePoint(
            entry,
            new Point(entry.Bounds.Width / 2, entry.Bounds.Height / 2),
            top)!.Value;
        top.MouseDown(point, MouseButton.Left);
        top.MouseUp(point, MouseButton.Left);
        Frames.Pump();
        Frames.Pump();
    }

    private static async Task WaitForClipboardTextAsync(Window window, string expected)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            Frames.Pump();
            if (string.Equals(await window.Clipboard!.TryGetTextAsync(), expected, StringComparison.Ordinal))
            {
                return;
            }
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());
    }

    private sealed class RecordingFileOpener : IFileOpener
    {
        public string? Revealed { get; private set; }

        public void Open(string path)
        {
        }

        public void Reveal(string path) => Revealed = path;

        public bool OpenUrl(string url) => false;
    }
}
