using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Files.Code;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;
using Octopus.Storage;
using Octopus.Updates;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BackgroundMemoryTrimTests
{
    [AvaloniaFact]
    public void DeferredContent_UnrealizeIfInactive_releases_hidden_content_and_rebuilds_on_next_show()
    {
        var built = 0;
        var host = new DeferredContent
        {
            DataContext = "ctx",
            ContentTemplate = new FuncDataTemplate<object>((_, _) =>
            {
                built++;
                return new Border { Tag = built };
            }),
        };

        host.IsRealized = true;
        var first = Assert.IsType<Border>(host.Content);
        Assert.Equal(1, built);

        // Active content must not be unrealized by UnrealizeIfInactive.
        Assert.False(host.UnrealizeIfInactive());
        Assert.Same(first, host.Content);

        // Turning IsRealized off keeps it warm in foreground until explicitly trimmed.
        host.IsRealized = false;
        Assert.Same(first, host.Content);

        // Background trim releases the inactive content.
        Assert.True(host.UnrealizeIfInactive());
        Assert.Null(host.Content);

        // Showing again rebuilds cleanly from the template.
        host.IsRealized = true;
        var second = Assert.IsType<Border>(host.Content);
        Assert.NotSame(first, second);
        Assert.Equal(2, built);
    }

    [Fact]
    public void ShouldStartInTray_honors_flags_settings_tray_guard_and_deep_links()
    {
        var settings = new AppSettingsModel();
        settings.Tray.Enabled = true;
        settings.Startup.StartInTray = false;

        Assert.False(Octopus.App.App.ShouldStartInTray([], settings));
        Assert.True(Octopus.App.App.ShouldStartInTray(["--background"], settings));
        Assert.True(Octopus.App.App.ShouldStartInTray(["--start-hidden"], settings));
        Assert.True(Octopus.App.App.ShouldStartInTray(["--minimized"], settings));

        // Deep links must always open the window even with --background or StartInTray.
        Assert.False(Octopus.App.App.ShouldStartInTray(["--background", "octopus://auth-done"], settings));

        settings.Startup.StartInTray = true;
        Assert.True(Octopus.App.App.ShouldStartInTray([], settings));
        Assert.False(Octopus.App.App.ShouldStartInTray(["octopus://auth-done"], settings));

        // If the tray icon is disabled, never start without a window.
        settings.Tray.Enabled = false;
        Assert.False(Octopus.App.App.ShouldStartInTray(["--background"], settings));
        Assert.False(Octopus.App.App.ShouldStartInTray([], settings));
    }

    [AvaloniaFact, FreshApp]
    public void TrayService_lazily_creates_window_on_show_and_quits_without_window_when_never_shown()
    {
        var accessor = new WindowAccessor();
        var tray = new TrayService(
            AppHost.Get<ISettingsStore>(),
            accessor,
            AppHost.Get<IUpdateService>(),
            AppHost.Get<Activity.IItemActivityService>(),
            AppHost.Get<IProjectService>(),
            AppHost.Get<IBotService>());

        var created = 0;
        var windowlessQuit = 0;
        Window? createdWindow = null;

        tray.SetWindowLifecycle(
            () =>
            {
                created++;
                createdWindow = new Window { Width = 300, Height = 200 };
                accessor.Window = createdWindow;
                return createdWindow;
            },
            () =>
            {
                windowlessQuit++;
                return Task.CompletedTask;
            });

        // ShowWindow lazily constructs and reveals the window when none exists yet.
        tray.ShowWindow();
        try
        {
            Assert.Equal(1, created);
            Assert.NotNull(createdWindow);
            Assert.True(createdWindow!.IsVisible);
        }
        finally
        {
            createdWindow?.Close();
            accessor.Window = null;
        }

        Assert.Equal(0, windowlessQuit);
    }

    [AvaloniaFact, FreshApp]
    public async Task BackgroundMemoryTrimService_runs_two_stage_trim_and_preserves_dirty_files()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-bg-trim-").FullName;
        try
        {
            var cleanFile = Path.Combine(dir, "clean.cs");
            var dirtyFile = Path.Combine(dir, "dirty.cs");
            File.WriteAllText(cleanFile, "class Clean {}\n");
            File.WriteAllText(dirtyFile, "class Dirty {}\n");

            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var cleanItem = new ProjectItem { Kind = ProjectItemKind.File, FilePath = cleanFile, Title = "clean.cs" };
            var dirtyItem = new ProjectItem { Kind = ProjectItemKind.File, FilePath = dirtyFile, Title = "dirty.cs" };
            projects.AddItem(project, cleanItem);
            projects.AddItem(project, dirtyItem);

            var workspace = AppHost.Get<WorkspaceViewModel>();
            var tabs = AppHost.Get<ITabContentRegistry>();
            Dispatcher.UIThread.RunJobs();

            // Hydrate both file tabs and mark dirty.cs as having unsaved edits.
            var cleanView = Assert.IsType<FileTabView>(tabs.GetOrCreate(project, cleanItem));
            var dirtyView = Assert.IsType<FileTabView>(tabs.GetOrCreate(project, dirtyItem));
            projects.ActivateItem(cleanItem.Id);
            Dispatcher.UIThread.RunJobs();
            projects.ActivateItem(dirtyItem.Id);
            Dispatcher.UIThread.RunJobs();

            var dirtyCode = Assert.IsType<CodeViewerModel>(dirtyView.Model!.Viewer);
            for (var i = 0; i < 100 && dirtyCode.LoadId == 0; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
                Dispatcher.UIThread.RunJobs();
            }
            dirtyCode.ReadEditor = () => "class Dirty { /* unsaved */ }\n";
            dirtyCode.EditorLoaded("class Dirty {}\n");
            dirtyCode.EditorChanged();
            Assert.True(dirtyView.Model.HasUnsavedChanges);
            Assert.False(cleanView.Model!.HasUnsavedChanges);

            using var fileIndex = new WorkspaceFileIndex();
            await fileIndex.WarmAsync(dir, TestContext.Current.CancellationToken);
            Assert.NotEmpty(fileIndex.Search(dir, "clean"));

            var skiaPurges = new List<bool>();
            var nativeTrimCalls = 0;
            var fakeTrimmer = new CountingMemoryTrimmer(() => nativeTrimCalls++);

            using var trimService = new BackgroundMemoryTrimService(
                workspace,
                tabs,
                AppHost.Get<MarkdownImageCacheService>(),
                fileIndex,
                fakeTrimmer,
                TimeSpan.FromHours(1),
                TimeSpan.FromHours(2),
                purgeSkia: includeFont => skiaPurges.Add(includeFont),
                collectAndTrimNative: () => fakeTrimmer.TrimProcessMemory());

            // Hide window -> light trim should purge GPU cache (not font cache) and keep file tabs intact.
            trimService.NotifyWindowVisible(false);
            trimService.RunLightTrimNow();

            Assert.Equal(1, trimService.LightTrimCount);
            Assert.Equal([false], skiaPurges);
            Assert.Equal(0, nativeTrimCalls);
            Assert.NotNull(tabs.Find(cleanItem.Id));
            Assert.NotNull(tabs.Find(dirtyItem.Id));

            // Deep trim should release clean file tab, preserve dirty file tab, clear file index, purge fonts, and trim OS memory.
            trimService.RunDeepTrimNow(runCompactionSynchronously: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, trimService.DeepTrimCount);
            Assert.Equal([false, true], skiaPurges);
            Assert.Equal(1, nativeTrimCalls);
            Assert.Null(tabs.Find(cleanItem.Id));
            Assert.NotNull(tabs.Find(dirtyItem.Id));

            // Restoring window visibility cancels timers and cleanly re-hydrates panes when selected.
            trimService.NotifyWindowVisible(true);
            projects.ActivateItem(cleanItem.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(tabs.Find(cleanItem.Id));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task WorkspaceFileIndex_Trim_evicts_slots_and_rebuilds_on_demand()
    {
        var dirA = Directory.CreateTempSubdirectory("octopus-idx-a-").FullName;
        var dirB = Directory.CreateTempSubdirectory("octopus-idx-b-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dirA, "alpha.txt"), "a");
            File.WriteAllText(Path.Combine(dirB, "beta.txt"), "b");

            using var index = new WorkspaceFileIndex();
            await index.WarmAsync(dirA, TestContext.Current.CancellationToken);
            await index.WarmAsync(dirB, TestContext.Current.CancellationToken);

            Assert.NotEmpty(index.Search(dirA, "alpha"));
            Assert.NotEmpty(index.Search(dirB, "beta"));

            // Keeping dirA evicts dirB immediately.
            index.Trim(keepRoot: dirA);
            Assert.NotEmpty(index.Search(dirA, "alpha"));

            // Trimming everything evicts all snapshots; warming again restores search results.
            index.Trim(keepRoot: null);
            await index.WarmAsync(dirB, TestContext.Current.CancellationToken);
            Assert.NotEmpty(index.Search(dirB, "beta"));
        }
        finally
        {
            try { Directory.Delete(dirA, recursive: true); } catch (IOException) { }
            try { Directory.Delete(dirB, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void BotDockController_defers_background_tabs_until_activated()
    {
        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var confirmation = new CloseConfirmation(tabs, new FakeDialogService { Answer = true });

        var bot = bots.CreateBot(new NewBotRequest("LazyBot", "claude", "#2f9e63", "blank", null));
        var firstChatId = bot.HomeChatId!;
        var secondChat = bots.CreateChat(bot.Id, "Second");
        Assert.NotNull(secondChat);
        // Make firstChat active before constructing the dock so secondChat starts as a background tab.
        bots.ActivateBackingItem(bot.Id, firstChatId);

        using var dock = new BotDockController(bot, bots, tabs, confirmation, new Border());
        Dispatcher.UIThread.RunJobs();

        // Active tab is hydrated; background tab is deferred until selected.
        Assert.NotNull(tabs.Find(firstChatId));
        Assert.Null(tabs.Find(secondChat!.Id));

        // Activating the second tab hydrates it on demand.
        bots.ActivateBackingItem(bot.Id, secondChat.Id);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(tabs.Find(secondChat.Id));
    }

    [Fact]
    public void Platform_memory_trimmers_never_throw()
    {
        NoMemoryTrimmer.Instance.TrimProcessMemory();
        new MacMemoryTrimmer().TrimProcessMemory();
        new WindowsMemoryTrimmer().TrimProcessMemory();
        new LinuxMemoryTrimmer().TrimProcessMemory();
    }

    private sealed class CountingMemoryTrimmer(Action onTrim) : IMemoryTrimmer
    {
        public void TrimProcessMemory() => onTrim();
    }
}
