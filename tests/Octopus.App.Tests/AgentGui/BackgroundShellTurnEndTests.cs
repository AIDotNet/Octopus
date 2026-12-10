using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Issue #314: a background terminal left running when the turn ends must not keep claiming it runs.</summary>
public sealed class BackgroundShellTurnEndTests
{
    [AvaloniaFact]
    public void MarkUnknown_freezes_the_clock_and_says_the_outcome_is_unknown()
    {
        var started = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);
        var shell = new BackgroundBashViewModel("bg-1", "task-1", "npm run dev", "dev server", started);
        Assert.True(shell.IsRunning);

        shell.MarkUnknown(started.AddMinutes(5));
        Assert.False(shell.IsRunning);
        Assert.True(shell.IsUnknown);
        Assert.True(shell.CanStop);
        Assert.Equal(started.AddMinutes(5), shell.EndedAt);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashUnknown), shell.StatusText);

        var frozen = shell.ElapsedText;
        shell.Tick(started.AddMinutes(90));
        Assert.Equal(frozen, shell.ElapsedText);

        // A later update that proves the process alive runs the clock again.
        shell.MarkRunning(started.AddMinutes(91));
        Assert.True(shell.IsRunning);
        Assert.Null(shell.EndedAt);
    }

    [AvaloniaFact]
    public async Task Turn_end_marks_a_still_running_background_shell_unknown()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-bg-shell-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "bg-shell-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (s, prompt, _, _) =>
            {
                // The agent starts a background process and finishes the turn without ever reporting its exit.
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "bg-1",
                    Name = "Bash",
                    Kind = "execute",
                    Title = "npm run dev",
                    Command = "npm run dev",
                    IsBackground = true,
                    BackgroundTaskId = "task-1",
                    Status = "running",
                    Stdout = "running in background",
                }));
                s.Emit(new AcpTextDeltaEvent("assistant", "The dev server is running in the background.", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var item = opener.OpenAgent("opencode")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1100, Height = 760, Content = view };
        window.Show();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            vm.InputText = "start the dev server";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive);

            var shell = Assert.Single(vm.BackgroundShells);
            Assert.False(shell.IsRunning);
            Assert.True(shell.IsUnknown);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashUnknown), shell.StatusText);
            Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashRunning), vm.ActivityTraySummary);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for headless UI condition.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }
}
