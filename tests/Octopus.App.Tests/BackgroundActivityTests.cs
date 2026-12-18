using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BackgroundActivityTests
{
    [Fact]
    public void LateCauseAndCompletion_PreserveConcurrentTask()
    {
        var rows = new ObservableCollection<BackgroundActivity>();
        BackgroundActivity.Apply(rows, new("a", "Claude", "Working", null, null));
        BackgroundActivity.Apply(rows, new("b", "Monitor", "Logs", null, null));
        BackgroundActivity.Apply(rows, new("a", null, "Wakeup fired", null, null));
        BackgroundActivity.Apply(rows, new("a", null, null, "completed", null));
        Assert.Equal(2, rows.Count);
        Assert.Equal("Wakeup fired", rows[0].Detail);
        Assert.Equal("completed", rows[0].State);
        Assert.Null(rows[1].State);
        BackgroundActivity.Apply(rows, new("b", null, null, "failed", "Disconnected"));
        Assert.Equal("Disconnected", Assert.Single(rows).Detail);
    }

    [Fact]
    public void StateFlags_ClassifyRunningCompletedStoppedAndFailed()
    {
        var running = new BackgroundActivity("1", "Monitor", "Watching artifact", null, null);
        Assert.True(running.IsRunning);
        Assert.False(running.IsSettled);
        Assert.False(running.IsMuted);
        Assert.True(running.HasTitleAndDetail);

        var stopped = new BackgroundActivity("2", "MCP", "live updates for artifact", "stopped", null);
        Assert.True(stopped.IsStopped);
        Assert.True(stopped.IsSettled);
        Assert.True(stopped.IsMuted);
        Assert.False(stopped.IsFailed);

        var completed = new BackgroundActivity("3", "Sync", "Sync", "completed", null);
        Assert.True(completed.IsCompleted);
        Assert.True(completed.IsSettled);
        Assert.True(completed.IsMuted);
        Assert.False(completed.HasTitleAndDetail);

        var failed = new BackgroundActivity("4", "Monitor", "Connection lost", "failed", null);
        Assert.True(failed.IsFailed);
        Assert.True(failed.IsSettled);
        Assert.False(failed.IsMuted);
        Assert.False(failed.IsRunning);
    }

    [AvaloniaFact, FreshApp]
    public async Task ActivityTray_IntegratesBackgroundActivities_WithMutedStoppedFailedAlertAndDismissClear()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-bg-activity-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var project = AppHost.Get<IProjectService>().AddProject(tempDir);
        FakeAcpSession? session = null;
        fakeFactory.ConfigureNext = s => session = s;

        var item = AppHost.Get<IItemOpener>().OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && session is not null);
            var tray = view.FindControl<Border>("ActivityTray");
            Assert.NotNull(tray);

            // 1. Single running background activity docks into ActivityTray in compact single-item mode.
            session!.Emit(new AcpAsyncTaskEvent("bg-1", "MCP", "live updates for artifact https://claude.ai/artifact/abc", null, null));
            await WaitUntilAsync(() => vm.HasBackgroundActivities);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.HasActivityTray);
            Assert.True(vm.IsSingleBackgroundActivity);
            Assert.False(vm.IsMultiActivityTray);
            Assert.True(vm.ShowSpinnerInActivityHeader);
            Assert.False(vm.IsActivityTrayMuted);
            Assert.False(vm.IsActivityTrayFailedAlert);
            Assert.DoesNotContain("muted", tray.Classes);
            Assert.DoesNotContain("failed", tray.Classes);

            // 2. When stopped, the recent record remains visible but visually weakened (muted).
            session.Emit(new AcpAsyncTaskEvent("bg-1", null, null, "stopped", null));
            await WaitUntilAsync(() => vm.SingleBackgroundActivity is { IsStopped: true });
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.HasActivityTray);
            Assert.True(vm.IsSingleBackgroundActivity);
            Assert.True(vm.IsActivityTrayMuted);
            Assert.True(vm.HasStoppedOnlyActivity);
            Assert.False(vm.HasCompletedActivity);
            Assert.False(vm.IsActivityTrayFailedAlert);
            Assert.Contains("muted", tray.Classes);

            // 3. A failed task highlights the tray with the failed alert state.
            session.Emit(new AcpAsyncTaskEvent("bg-2", "Monitor", "Stream closed", null, null));
            session.Emit(new AcpAsyncTaskEvent("bg-2", null, null, "failed", "Connection reset"));
            await WaitUntilAsync(() => vm.HasFailedBackgroundActivities);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsActivityTrayFailedAlert);
            Assert.True(vm.HasFailedActivity);
            Assert.False(vm.IsActivityTrayMuted);
            Assert.Contains("failed", tray.Classes);
            Assert.DoesNotContain("muted", tray.Classes);

            // 4. Adding concurrent tasks transitions to multi-activity tray with clear-all support.
            session.Emit(new AcpAsyncTaskEvent("bg-3", "Wakeup", "Waiting for timer", null, null));
            session.Emit(new AcpAsyncTaskEvent("bg-4", "Sync", "Watching files", null, null));
            await WaitUntilAsync(() => vm.BackgroundActivities.Count == 2);

            Assert.True(vm.IsMultiActivityTray);
            Assert.True(vm.IsOnlyBackgroundActivities);
            Assert.True(vm.ShowBackgroundActivitiesSectionHeader);

            // Single-item dismiss removes one row and switches back to single-item header.
            var first = vm.BackgroundActivities[0];
            vm.DismissBackgroundActivityCommand.Execute(first);
            Assert.Single(vm.BackgroundActivities);
            Assert.True(vm.IsSingleBackgroundActivity);

            // Clear removes all remaining rows and collapses the tray.
            vm.IsActivityTrayExpanded = true;
            vm.ClearBackgroundActivitiesCommand.Execute(null);
            Assert.Empty(vm.BackgroundActivities);
            Assert.False(vm.HasBackgroundActivities);
            Assert.False(vm.HasActivityTray);
            Assert.False(vm.IsActivityTrayExpanded);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Condition was not met before timeout.");
    }
}
