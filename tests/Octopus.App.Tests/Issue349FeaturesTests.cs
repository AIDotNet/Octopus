using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Services;
using Octopus.App.Settings.General;
using Octopus.App.Settings.Terminal;
using Octopus.App.Shell;
using Octopus.App.Tests.Explorer;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Issue #349: desktop task-completion notifications & settings, open file in external app, terminal line height.</summary>
public sealed class Issue349FeaturesTests
{
    [AvaloniaFact]
    public void AgentAttentionNotifier_sends_system_notification_on_task_completion_and_respects_settings()
    {
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var activity = AppHost.Get<IItemActivityService>();
        var tray = AppHost.Get<TrayService>();
        var recorder = new RecordingNotifications();

        using var dir = new ExplorerFixture();
        var project = projects.AddProject(dir.Root, "DemoProj");
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "Claude", AgentId = "claude" };
        projects.AddItem(project, item);

        var window = new Window { Width = 400, Height = 300 };
        var accessor = new FixedWindowAccessor(window);
        var notifier = new AgentAttentionNotifier(activity, projects, accessor, tray, bots: null, detachedWindows: null, settings: settings, systemNotifications: recorder);
        notifier.Start();
        Assert.True(recorder.Initialized);

        // Transition Working -> Idle while window is unfocused (not shown): emits OS notification.
        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportStatus(item.Id, ItemActivity.Idle);
        Assert.Single(recorder.Sent);
        Assert.Equal("DemoProj", recorder.Sent[0].Title);
        Assert.True(recorder.Sent[0].PlaySound);
        Assert.False(string.IsNullOrWhiteSpace(recorder.Sent[0].ActionId));

        // Clicking the OS notification switches back to the target project and item.
        var otherProject = projects.AddProject(dir.Root, "OtherProj");
        var otherItem = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "Codex", AgentId = "codex" };
        projects.AddItem(otherProject, otherItem);
        projects.SetCurrent(otherProject.Id);
        projects.ActivateItem(otherItem.Id);
        Assert.Equal(otherProject.Id, projects.Current?.Id);

        recorder.SimulateClick(recorder.Sent[0].ActionId);
        Assert.Equal(project.Id, projects.Current?.Id);
        Assert.Equal(item.Id, project.ActiveItemId);

        // Cancelled turns must NOT notify.
        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportCancelled(item.Id);
        Assert.Single(recorder.Sent);

        // Turning off NotifyOnTaskComplete via GeneralSettingsViewModel suppresses completion notifications.
        var general = new GeneralSettingsViewModel(settings, AppHost.Get<IAutoStartService>());
        general.NotifyOnTaskComplete = false;
        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportStatus(item.Id, ItemActivity.Idle);
        Assert.Single(recorder.Sent);

        // Re-enable completion, disable sound, verify PlaySound propagates.
        general.NotifyOnTaskComplete = true;
        general.NotifyPlaySound = false;
        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportStatus(item.Id, ItemActivity.Done);
        Assert.Equal(2, recorder.Sent.Count);
        Assert.False(recorder.Sent[1].PlaySound);

        // Disabling SystemNotificationsEnabled suppresses OS notifications.
        general.SystemNotificationsEnabled = false;
        activity.ReportStatus(item.Id, ItemActivity.Working);
        activity.ReportStatus(item.Id, ItemActivity.Idle);
        Assert.Equal(2, recorder.Sent.Count);
    }

    [AvaloniaFact]
    public async Task FileTree_OpenExternalContextCommand_opens_local_files_only()
    {
        using var dir = new ExplorerFixture();
        dir.Write("notes.md", "# Notes");
        dir.Write("sub/a.txt", "a");

        var opener = new RecordingFileOpener();
        var tree = new FileTreeViewModel(new FileTreeService(), opener, new PathComparer(ignoreCase: false), AppHost.Get<IDialogService>());
        tree.Load(dir.Root);
        await tree.ReadAheadIdle;

        var fileNode = tree.Roots.Single(n => n.Name == "notes.md");
        var folderNode = tree.Roots.Single(n => n.Name == "sub");

        tree.ContextNode = folderNode;
        Assert.False(tree.OpenExternalContextCommand.CanExecute(null));

        tree.ContextNode = fileNode;
        Assert.True(tree.OpenExternalContextCommand.CanExecute(null));
        tree.OpenExternalContextCommand.Execute(null);

        Assert.Single(opener.Opened);
        Assert.Equal(fileNode.FullPath, opener.Opened[0]);
    }

    [AvaloniaFact]
    public void Terminal_line_height_setting_clamps_persists_and_applies_to_control()
    {
        var settings = AppHost.Get<ISettingsStore>();
        var vm = new TerminalSettingsViewModel(settings, AppHost.Get<IShellResolver>());
        Assert.Equal(1.0m, vm.LineHeight);

        vm.LineHeight = 1.35m;
        Assert.Equal(1.35, settings.Current.Terminal.LineHeight, precision: 2);

        vm.LineHeight = 9.0m;
        Assert.Equal(TerminalSettings.MaxLineHeight, settings.Current.Terminal.LineHeight, precision: 2);

        var control = new TerminalControl { LineHeight = 1.4 };
        Assert.Equal(1.4, control.LineHeight, precision: 2);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class RecordingNotifications : ISystemNotificationService
    {
        public event EventHandler<string?>? Activated;

        public bool Initialized { get; private set; }

        public List<(string Title, string Body, bool PlaySound, string? ActionId)> Sent { get; } = [];

        public void Initialize() => Initialized = true;

        public void Send(string title, string body, bool playSound = true, string? actionId = null) =>
            Sent.Add((title, body, playSound, actionId));

        public void SimulateClick(string? actionId) => Activated?.Invoke(this, actionId);
    }

    private sealed class FixedWindowAccessor(Window window) : IWindowAccessor
    {
        public TopLevel? Window { get; set; } = window;
    }

    private sealed class RecordingFileOpener : IFileOpener
    {
        public List<string> Opened { get; } = [];
        public void Open(string path) => Opened.Add(path);
        public void Reveal(string path) { }
        public bool OpenUrl(string url) => true;
    }
}
